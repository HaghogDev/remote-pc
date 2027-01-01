#!/usr/bin/env python3
"""Telegram-бот для домашнього телефона (Termux). Вмикає ПК по мережі й передає йому команди.

Потрібен лише Python, без додаткових бібліотек.
    python bot.py --setup    перше налаштування
    python bot.py            робота
"""
import getpass
import hashlib
import hmac
import html
import http.client
import ipaddress
import json
import os
import re
import secrets
import shutil
import socket
import ssl
import subprocess
import sys
import threading
import time
import urllib.error
import urllib.parse
import urllib.request
from concurrent.futures import ThreadPoolExecutor, TimeoutError as FutureTimeout
from datetime import datetime, timedelta
from email.utils import parsedate_to_datetime
from pathlib import Path

DIR = Path(os.environ.get("PCBOT_DIR") or Path(__file__).resolve().parent)
CONFIG = DIR / "config.json"
PC_FILE = DIR / "pc.json"
STATE = DIR / "state.json"
API = os.environ.get("PCBOT_API", "https://api.telegram.org")

STALE_SECONDS = 90          # старіші повідомлення не виконуємо: раптом телефон був без мережі
CONFIRM_SECONDS = 120       # скільки діє кнопка «Так, вимкнути»
WAKE_SECONDS = 150          # скільки чекаємо, поки ПК увімкнеться
NETWORK_SECONDS = 600       # скільки чекаємо, поки на телефон повернеться Wi-Fi
UNLOCK_SECONDS = 300        # скільки діє введений PIN
LIST_PAUSE = 2              # пауза між командами, надісланими через кому
BROWSE_SECONDS = 900        # скільки після останнього кроку назви папок ведуть далі
OPEN_SECONDS = 3            # пауза перед скриншотом відкритого файлу
CAMERA_SECONDS = 40         # зйомка зазвичай триває кілька секунд
MAX_TIMERS = 20
WARN_SECONDS = 300          # за скільки попереджати, що таймер вимкне або присипить ПК
LATE_SECONDS = 600          # таймер, що запізнився більше, не виконуємо
DOWNLOAD_LIMIT = 20_000_000 # більших файлів Telegram ботам не віддає
CABLE_RETRY = 30             # скільки не пробуємо шлях через ПК після невдачі
DIRECT_SECONDS = 5          # скільки перевіряємо, чи дійде бот до Telegram без ПК
PIN_TRIES = 5
PIN_BLOCK_SECONDS = 900

EXIT_STOP = 3               # run.sh не перезапускає бота з цим кодом


def log(*parts):
    print(time.strftime("%Y-%m-%d %H:%M:%S"), *parts, flush=True)


def read_json(path, default=None):
    try:
        return json.loads(path.read_text(encoding="utf-8"))
    except FileNotFoundError:
        return default


def write_json(path, data):
    tmp = path.with_suffix(".tmp")
    tmp.write_text(json.dumps(data, ensure_ascii=False, indent=2), encoding="utf-8")
    os.chmod(tmp, 0o600)
    os.replace(tmp, path)


# ------------------------------------------------------------------- Telegram

class NoNetwork(OSError):
    """Telegram так і не став доступним, писати користувачеві нікуди."""


class TgError(Exception):
    def __init__(self, code, text, retry_after=0):
        super().__init__(f"{code}: {text}")
        self.code, self.retry_after = code, retry_after


class CableConnection(http.client.HTTPSConnection):
    """З'єднання з Telegram через кабель та інтернет ПК, а коли так не виходить, звичайне через Wi-Fi."""

    def __init__(self, host, tg, context, **kw):
        super().__init__(host, context=context, **kw)
        self.tg, self.tls = tg, context

    def connect(self):
        sock = self.tg.pc.telegram_socket()
        if sock:
            try:
                sock.settimeout(10)
                # Сертифікат Telegram перевіряємо тут, тож ПК бачить лише зашифроване.
                self.sock = self.tls.wrap_socket(sock, server_hostname=self.host)
                self.sock.settimeout(self.timeout)
                return self.tg.went(True)
            except OSError as e:
                sock.close()
                self.tg.pc.cable_after = time.monotonic() + CABLE_RETRY
                log("Telegram через кабель:", type(e).__name__)
        super().connect()
        self.tg.went(False)


class CableHandler(urllib.request.HTTPSHandler):
    def __init__(self, tg):
        self.tg, self.tls = tg, ssl.create_default_context()
        super().__init__(context=self.tls)

    def https_open(self, req):
        return self.do_open(CableConnection, req, tg=self.tg, context=self.tls)


class Telegram:
    def __init__(self, token, pc=None):
        self.base = f"{API}/bot{token}/"
        self.pc = pc
        self.by_cable = None     # чи через ПК пішло останнє з'єднання
        self.open = urllib.request.build_opener(CableHandler(self)).open if pc else urllib.request.urlopen
        self.clock_shift = 0.0   # наскільки годинник Telegram випереджає годинник телефона

    def now(self):
        return time.time() + self.clock_shift

    def went(self, by_cable):
        if by_cable != self.by_cable:
            log("інтернет:", "через кабель і ПК" if by_cable else "через Wi-Fi")
        self.by_cable = by_cable

    def direct(self):
        """Чи доступний Telegram без ПК."""
        url = urllib.parse.urlsplit(API)
        try:
            socket.create_connection((url.hostname, url.port or 443), timeout=DIRECT_SECONDS).close()
            return True
        except OSError:
            return False

    def call(self, method, timeout=20, **params):
        body = json.dumps(params).encode()
        return self._post(method, body, "application/json", timeout)

    def updates(self, offset, wait=25):
        """Чекає на нові повідомлення до wait секунд, не навантажуючи телефон."""
        body = {"offset": offset, "timeout": wait, "allowed_updates": ["message", "callback_query"]}
        return self._post("getUpdates", json.dumps(body).encode(), "application/json", wait + 10)

    def upload(self, method, field, chat, name, data, caption="", markup=None):
        mark = secrets.token_hex(16)
        body = b""
        fields = [("chat_id", str(chat)), ("caption", caption)]
        if markup:
            fields.append(("reply_markup", json.dumps(markup)))
        for key, value in fields:
            body += (f'--{mark}\r\nContent-Disposition: form-data; name="{key}"\r\n\r\n{value}\r\n').encode()
        name = re.sub(r'["\r\n]', "_", name)
        body += (f'--{mark}\r\nContent-Disposition: form-data; name="{field}"; filename="{name}"\r\n'
                 "Content-Type: application/octet-stream\r\n\r\n").encode()
        body = b"".join((body, data, f"\r\n--{mark}--\r\n".encode()))
        return self._post(method, body, f"multipart/form-data; boundary={mark}", 300)

    def photo(self, chat, jpeg, caption, markup=None):
        return self.upload("sendPhoto", "photo", chat, "screen.jpg", jpeg, caption, markup)

    def download(self, file_id):
        path = self.call("getFile", file_id=file_id)["file_path"]
        try:
            with self.open(self.base.replace("/bot", "/file/bot", 1) + path, timeout=120) as r:
                data = r.read(DOWNLOAD_LIMIT + 1_000_000)
                if r.length:  # зв'язок обірвався посередині, а read про це мовчить
                    raise ConnectionError("файл завантажився не повністю")
                return data
        except http.client.HTTPException as e:
            raise ConnectionError(type(e).__name__) from None

    def _post(self, method, body, ctype, timeout):
        req = urllib.request.Request(self.base + method, body, {"Content-Type": ctype})
        try:
            with self.open(req, timeout=timeout) as r:
                self._sync(r.headers.get("Date"))
                return json.load(r)["result"]
        except (http.client.HTTPException, ValueError, KeyError, TypeError) as e:
            # Обірвана відповідь або чужа сторінка замість Telegram: це збій мережі, а не помилка бота.
            raise ConnectionError(type(e).__name__) from None
        except urllib.error.HTTPError as e:
            try:
                info = json.loads(e.read())
            except (ValueError, OSError, http.client.HTTPException):
                info = {}
            raise TgError(e.code, info.get("description", "помилка"),
                          info.get("parameters", {}).get("retry_after", 0)) from None

    def _sync(self, date):
        if date:
            self.clock_shift = parsedate_to_datetime(date).timestamp() - time.time()


# ------------------------------------------------------------------------- ПК

class PcOffline(Exception):
    pass


class PcError(Exception):
    pass


class Pc:
    def __init__(self, conf, state):
        self.mac = bytes.fromhex(re.sub(r"[^0-9a-fA-F]", "", conf["mac"]))
        if len(self.mac) != 6:
            raise ValueError("неправильна MAC-адреса в pc.json")
        self.port = int(conf["port"])
        self.usb_port = int(conf.get("usb_port", 8774))
        self.by_cable = False  # чи пройшов останній запит кабелем
        self.cable_after = 0.0  # раніше цього часу шлях до Telegram через ПК не пробуємо
        self.key = conf["secret"].encode()
        self.broadcast = conf.get("broadcast", "255.255.255.255")
        self.home_ip = conf["ip"]
        self.home = ipaddress.ip_network(f"{self.home_ip}/{conf.get('prefix', 24)}", strict=False)
        self.state = state
        self.last_scan = 0.0
        self.lock = threading.Lock()

    @property
    def ip(self):
        return self.state.get("pc_ip") or self.home_ip

    def at_home(self):
        """Чи телефон зараз у домашній мережі, а не без Wi-Fi чи на мобільному інтернеті."""
        with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as s:
            try:
                s.connect((self.home_ip, 9))  # для UDP це лише вибір маршруту, нічого не надсилається
                return ipaddress.ip_address(s.getsockname()[0]) in self.home
            except OSError:
                return False

    def wake(self):
        """Надсилає сигнал увімкнення. False, якщо телефон зараз без домашнього Wi-Fi."""
        if not self.at_home():
            return False
        packet = b"\xff" * 6 + self.mac * 16
        sent = 0
        with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as s:
            s.setsockopt(socket.SOL_SOCKET, socket.SO_BROADCAST, 1)
            for _ in range(3):  # на слабкому Wi-Fi окремі пакети губляться
                for address in (self.broadcast, "255.255.255.255", self.ip):
                    for port in (9, 7):
                        try:
                            s.sendto(packet, (address, port))
                            sent += 1
                        except OSError:
                            pass
                time.sleep(0.2)
        return sent > 0

    def alive(self):
        try:
            self.ask("ping", timeout=5)
            return True
        except PcOffline:
            return False

    def ask(self, cmd, timeout=30, blob=b"", **args):
        """Повертає (відповідь, двійкові дані). Кидає PcOffline або PcError."""
        try:
            # Кабель має перевагу. Без нього цей порт на телефоні закритий, і відмова приходить миттєво.
            answer = self._talk("127.0.0.1", cmd, args, timeout, connect=1.0, blob=blob, port=self.usb_port)
            self.by_cable = True
            return answer
        except PcOffline:
            self.by_cable = False
        try:
            return self._talk(self.ip, cmd, args, timeout, blob=blob)
        except PcOffline:
            found = self._find()
            if not found:
                raise
            return self._talk(found, cmd, args, timeout, blob=blob)

    def telegram_socket(self):
        """З'єднання з Telegram через кабель та інтернет ПК. None, якщо такого шляху зараз немає."""
        if time.monotonic() < self.cable_after:
            return None
        try:
            sock = socket.create_connection(("127.0.0.1", self.usb_port), timeout=1)
        except OSError:
            return None  # кабелю немає
        try:
            sock.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)
            sock.settimeout(2.5)
            with sock.makefile("rb", 0) as f:  # без буфера: далі цим сокетом говоритиме вже Telegram
                hello = f.readline(200).split()
                if len(hello) == 2 and hello[0] == b"PCBOT1":
                    body = b'{"cmd": "telegram"}'
                    sock.sendall(self._sign(hello[1], b"|Q|", body) + b" " + body + b"\n")
                    sock.settimeout(10)
                    sig, _, head = f.readline(20000).rstrip(b"\n").partition(b" ")
                    if hmac.compare_digest(sig, self._sign(hello[1], b"|R|", head)) and json.loads(head)["ok"]:
                        return sock
        except (OSError, ValueError, KeyError):
            pass  # ПК спить, а кабель лишився під'єднаним
        sock.close()
        self.cable_after = time.monotonic() + CABLE_RETRY
        return None

    def _find(self):
        """Роутер міг дати ПК іншу адресу: шукаємо його в домашній мережі за ключем."""
        with self.lock:
            if time.monotonic() - self.last_scan < 60 and self.last_scan:
                return None
            self.last_scan = time.monotonic()
            prefix = self.home_ip.rsplit(".", 1)[0]
            others = [f"{prefix}.{n}" for n in range(1, 255) if f"{prefix}.{n}" != self.ip]

            def probe(ip):
                try:
                    self._talk(ip, "ping", {}, 3, connect=1.0)
                    return ip
                except (PcOffline, PcError):
                    return None

            with ThreadPoolExecutor(48) as pool:
                found = next((ip for ip in pool.map(probe, others) if ip), None)
            if found:
                log("ПК тепер має адресу", found)
                self.state.set("pc_ip", found)
            return found

    def _sign(self, nonce, side, data):
        return hmac.new(self.key, nonce + side + data, hashlib.sha256).hexdigest().encode()

    def _talk(self, ip, cmd, args, timeout, connect=2.5, blob=b"", port=None):
        try:
            sock = socket.create_connection((ip, port or self.port), timeout=connect)
        except OSError:
            raise PcOffline() from None
        try:
            with sock, sock.makefile("rb") as f:
                sock.settimeout(2.5 if port else 5)
                try:
                    hello = f.readline(200).split()
                except OSError:  # команда ще не пішла: ПК спить, а кабель лишився під'єднаним
                    raise PcOffline() from None
                if len(hello) != 2 or hello[0] != b"PCBOT1":
                    raise PcOffline()
                nonce = hello[1]
                extra = {"size": len(blob), "sha256": hashlib.sha256(blob).hexdigest()} if blob else {}
                body = json.dumps({"cmd": cmd, **args, **extra}).encode()
                sock.settimeout(60 if blob else 5)
                sock.sendall(self._sign(nonce, b"|Q|", body) + b" " + body + b"\n" + blob)
                sock.settimeout(timeout)
                line = f.readline(8_000_000).rstrip(b"\n")
                if not line:
                    raise PcError("ПК не прийняв ключ. Запусти на ПК install.ps1 ще раз і повтори setup.sh на телефоні.")
                sig, _, head = line.partition(b" ")
                if not hmac.compare_digest(sig, self._sign(nonce, b"|R|", head)):
                    raise PcError("Відповідь не від твого ПК, я її відкинув.")
                data = json.loads(head)
                blob = f.read(data["size"])
        except OSError as e:
            # Команда вже могла піти на ПК, тож повторювати її не можна.
            raise PcError("Зв'язок із ПК обірвався, не знаю, чи команда виконалась.") from e
        if hashlib.sha256(blob).hexdigest() != data["sha256"]:
            raise PcError("Дані від ПК пошкоджені, спробуй ще раз.")
        if not data["ok"]:
            raise PcError(data.get("error") or "невідома помилка")
        return data, blob


class EventServer:
    """Приймає повідомлення, які ПК надсилає сам, наприклад що гру закрито."""

    def __init__(self, pc, port, on_text):
        self.pc, self.on_text = pc, on_text
        self.seen = []
        self.sock = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
        if os.name != "nt":
            self.sock.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
        self.sock.bind(("0.0.0.0" if os.environ.get("PCBOT_API") is None else "127.0.0.1", port))
        self.sock.listen(4)
        threading.Thread(target=self.loop, daemon=True).start()

    def loop(self):
        while True:
            try:
                client, _ = self.sock.accept()
            except OSError:
                time.sleep(1)
                continue
            try:
                with client:
                    self.receive(client)
            except (OSError, ValueError, KeyError):
                pass

    def receive(self, client):
        client.settimeout(5)
        nonce = secrets.token_hex(16).encode()
        client.sendall(b"PCBOT1 " + nonce + b"\n")
        with client.makefile("rb") as f:
            sig, _, body = f.readline(20000).rstrip(b"\n").partition(b" ")
        if not hmac.compare_digest(sig, self.pc._sign(nonce, b"|E|", body)):
            return log("відхилено подію без правильного ключа")
        event = json.loads(body)
        client.sendall(self.pc._sign(nonce, b"|A|", b"ok") + b"\n")
        if event["id"] not in self.seen:  # ПК міг не почути відповідь і надіслати ще раз
            self.seen = [*self.seen[-30:], event["id"]]
            self.on_text(str(event["text"])[:3000])


class State:
    def __init__(self, path):
        self.path, self.lock = path, threading.Lock()
        try:
            self.data = read_json(path, {})
        except ValueError:
            self.data = {}

    def get(self, key):
        return self.data.get(key)

    def set(self, key, value):
        with self.lock:
            if self.data.get(key) != value:
                self.data[key] = value
                write_json(self.path, self.data)


# ----------------------------------------------------------- розуміння тексту

FILLER = {"пк", "комп", "компа", "компютер", "комп'ютер", "будь", "ласка", "мій", "мені", "pc", "і", "а", "на"}


def words_of(text):
    text = text.lower().replace("’", "'").replace("ʼ", "'").replace("`", "'")
    return re.findall(r"[\w'+-]+", text)


def understand(text):
    """Перетворює звичайний текст на (дія, аргумент) або None."""
    words = words_of(text)
    if not words:
        return None
    first, rest = words[0], [w for w in words[1:] if w not in FILLER]
    tail = " ".join(rest)

    def starts(*options):
        return first.startswith(options)

    sound = bool(rest) and rest[0].startswith(("звук", "гучн"))
    number = next((int(w) for w in words if w.isdecimal()), None)

    if starts("увімк", "ввімк", "включ", "вруб", "розбуд", "збуд"):
        if sound:
            return "unmute", None
        return ("run", tail) if rest else ("wake", None)
    if starts("вимк", "виключ", "вируб"):
        if sound:
            return "mute", None
        return ("close", tail) if rest else ("ask", "shutdown")
    if starts("перезавант", "ребут", "рестарт"):
        return ("ask", "restart") if not rest else None
    if first in ("сон", "спати", "спать", "засни", "засинай", "заснути") or starts("присп", "присип", "усип"):
        return "power", "sleep"
    if starts("розблок", "разблок", "відблок", "анлок", "unlock"):
        return "unlock", None
    if starts("заблок", "блокуй", "лок"):
        return "power", "lock"
    if starts("скрін", "скрин"):
        return "screen", None
    if starts("запуст", "запуск", "відкри", "стартуй"):
        return ("run", tail) if rest else ("apps", None)
    if starts("закри"):
        return ("close", tail) if rest else ("windows", None)
    if starts("тихіше", "тихше"):
        return "change", -10
    if starts("гучніше", "голосніше"):
        return "change", 10
    if starts("гучн", "звук", "громк"):
        return ("volume", min(100, number)) if number is not None else ("sound", None)
    if starts("пауз", "грай", "плей"):
        return "media", "playpause"
    if starts("наступн", "далі"):
        return "media", "next"
    if starts("попередн"):
        return "media", "prev"
    if starts("стан", "статус"):
        return "status", None
    if starts("програм", "команд"):
        return "apps", None
    if starts("вікн"):
        return "windows", None
    if starts("живлен"):
        return "power_menu", None
    if starts("скасу", "відмін"):
        return "power", "abort"
    if starts("довідк", "допом"):
        return "help", None
    return None


HOUR, MINUTE = r"(?:год\w*|час\w*|г|h)", r"(?:хв\w*|мін\w*|мин\w*|м|min|m)"
IN = re.compile(r"\bчерез\s+(?:(?P<half>пів\s?години|пів\s?годинки|полчаса)|(?P<h15>півтори\s+години|полтора\s+часа)"
                rf"|(?:(?P<h>\d+(?:[.,]\d+)?)\s*)?{HOUR}\b(?:\s*(?:і|та|и)?\s*(?P<hm>\d+)\s*{MINUTE}\b)?"
                rf"|(?:(?P<m>\d+)\s*)?{MINUTE}\b|(?P<s>\d+)\s*(?:сек\w*|с|s)\b)", re.I)
AT = re.compile(r"(?:\b(?P<prep>о|об|в|у|на)\s+)?(?<![\w.:,])(?P<h>[01]?\d|2[0-3])(?P<sep>[:.])(?P<m>[0-5]\d)\b(?![.:]\d)(?!\s*(?:год|хв|%))"
                r"(?:\s+(?P<part1>ранку|вечора|дня|ночі)\b)?"
                r"|\b(?:о|об)\s+(?P<h2>[01]?\d|2[0-3])\b(?:\s+годин[іу])?(?:\s+(?P<part>ранку|вечора|дня|ночі)\b)?", re.I)
DAILY = re.compile(r"\b(?:щодня|щоденно|кожен день|кожного дня)\b", re.I)
TOMORROW = re.compile(r"\bзавтра\b", re.I)


def find_time(text, now):
    """Знаходить у тексті час. Повертає (коли, чи щодня, текст без часу) або None."""
    moment = datetime.fromtimestamp(now)
    m = IN.search(text)
    if m:
        if m["half"]:
            seconds = 1800
        elif m["h15"]:
            seconds = 5400
        elif m["s"]:
            seconds = int(m["s"])
        elif m["m"] or re.search(rf"через\s+{MINUTE}$", m[0], re.I):
            seconds = int(m["m"] or 1) * 60
        else:
            seconds = float((m["h"] or "1").replace(",", ".")) * 3600 + int(m["hm"] or 0) * 60
        return now + seconds, False, cut(text, m)
    # «python 3.12» і «звіт 21.05» це не час: з крапкою він має стояти на початку, після «о» або поруч із «щодня»
    m = next((m for m in AT.finditer(text) if m["sep"] != "." or m["prep"] or not m.start() or DAILY.search(text)), None)
    # «скажи вечеря о 19:00» треба сказати зараз, а «о 19:00 скажи вечеря» і «нагадай … о 19:00» це таймери
    if not m or "://" in text or re.match(r"(скажи|озвуч|покажи|напиши|((дай|скинь|надішли)\s+)?(мені\s+)?файл\w*)\b", text, re.I):
        return None
    hour, minute = int(m["h"] or m["h2"]), int(m["m"] or 0)
    part = (m["part1"] or m["part"] or "").lower()
    if part in ("вечора", "дня") and hour < 12:
        hour += 12
    if part == "ночі" and hour == 12:
        hour = 0
    due = moment.replace(hour=hour, minute=minute, second=0, microsecond=0)
    if TOMORROW.search(text) or due <= moment:
        due += timedelta(days=1)
    rest = TOMORROW.sub(" ", DAILY.sub(" ", cut(text, m)))
    return due.timestamp(), bool(DAILY.search(text)), " ".join(rest.split()).strip(" ,.")


def cut(text, m):
    return " ".join((text[:m.start()] + " " + text[m.end():]).split()).strip(" ,.")


def when(due, now):
    """Час для людини: «о 23:30» або «завтра о 08:00»."""
    d, today = datetime.fromtimestamp(due), datetime.fromtimestamp(now).date()
    day = {0: "", 1: "завтра "}.get((d.date() - today).days, d.strftime("%d.%m "))
    return f"{day}о {d:%H:%M}"


PLACES = {"робочий стіл": "desktop", "робочого столу": "desktop", "провідник": "desktop", "завантаження": "downloads",
          "зображення": "pictures", "картинки": "pictures", "відео": "videos", "документи": "documents"}
EXPLORE = re.compile(r"(?P<verb>(?:відкрий|відкрити|покажи|открой|зайди\s+(?:в|на|у))\s+)?(?:папку\s+)?"
                     r"(?:(?P<place>" + "|".join(PLACES) + r")|диск\s+(?P<disk>[a-zсдефг]))\W*", re.I)


def understand_place(text):
    """«відкрий робочий стіл», «провідник», «диск D» → що відкрити в Провіднику."""
    m = EXPLORE.fullmatch(text.strip())
    if not m:
        return None
    if m["disk"]:
        return dict(zip("сдефг", "cdefg")).get(m["disk"].lower(), m["disk"].lower()) + ":"
    place = m["place"].lower()
    if not m["verb"] and place in ("відео", "зображення", "картинки", "документи"):
        return None
    return PLACES[place]


CAMERA = re.compile(r"\W*(?:(?:покажи|скинь|дай|зроби|сфоткай|сфотографуй|фото|знімок)\s+)*(?:з\s+)?(?:(?:передн|задн|фронтальн)\w*\s+)?"
                    r"(?:камер\w*|кімнат\w*|селфі|що\s+(?:вдома|в\s+кімнаті))\W*", re.I)


def understand_words(text):
    """Дії, де важливий сам текст: сказати, показати, знайти файл, відкрити посилання."""
    text = text.strip()
    if re.fullmatch(r"https?://\S+", text, re.I):
        return "url", text
    place = understand_place(text)
    if place:
        return "explore", place
    if re.fullmatch(r"(?:зроби|дай|скинь|надішли)\s+(?:мені\s+)?(?:скрін|скрин)\w*\W*", text, re.I):
        return "screen", None
    if CAMERA.fullmatch(text):
        return "camera", int(bool(re.search(r"передн|селфі|фронтал", text, re.I)))
    m = re.match(r"(скажи|озвуч)\s+(.+)", text, re.I | re.S)
    if m:
        return "speak", m[2]
    m = re.match(r"(покажи|напиши)\s+(?:на\s+екрані\s+)?(.+)", text, re.I | re.S)
    if m:
        plain = m[2].strip().lower()
        if m[1].lower() == "покажи" and plain in ("екран", "скрін", "скрин", "скріншот", "скриншот"):
            return "screen", None
        simple_action = understand(plain) if m[1].lower() == "покажи" else None
        return simple_action if simple_action and simple_action[0] in ("status", "windows", "apps", "sound") else ("show", m[2])
    m = re.match(r"(?:дай|скинь|надішли)\s+(?:мені\s+)?(?:файли?\b\s*)?(.*)|файли?\b\s*(.*)", text, re.I | re.S)
    if m:
        return "files", (m[1] or m[2] or "").strip()
    if re.match(r"(таймер|розклад)", text, re.I):
        return "timers", None
    return None


SLASH = {
    "timers": "timers",
    "start": "help", "help": "help", "on": "wake", "status": "status", "apps": "apps",
    "windows": "windows", "screen": "screen", "sound": "sound",
}
SLASH_POWER = {"sleep": ("power", "sleep"), "lock": ("power", "lock"), "cancel": ("power", "abort"),
               "off": ("ask", "shutdown"), "restart": ("ask", "restart")}


def parse(text):
    text = text.strip()
    if not text.startswith("/"):
        return understand_words(text) or understand(text)
    name, _, arg = text[1:].partition(" ")
    name, arg = name.split("@")[0].lower(), arg.strip()
    if name == "explorer":
        return "explore", "desktop"
    if name == "camera":
        return "camera", 0
    if name in SLASH:
        return SLASH[name], None
    if name in SLASH_POWER:
        return SLASH_POWER[name]
    if name == "run":
        return ("run", arg) if arg else ("apps", None)
    if name == "close":
        return ("close", arg) if arg else ("windows", None)
    if name == "vol":
        return ("volume", min(100, int(arg))) if arg.isdigit() else ("sound", None)
    if name == "files":
        return "files", arg
    if name == "cmd":
        return "shell", arg
    return None


def simple(name):
    """Назва без емодзі та регістру; 1280x960, 1280х960 і 1280×960 вважаємо однаковими."""
    return " ".join(words_of(re.sub(r"(?<=\d)\s*[xх×*]\s*(?=\d)", "x", name.lower())))


def match(commands, query, loose=True):
    """Шукає команди за назвою, id або словами. loose=False: лише точна назва чи її початок від 3 літер."""
    q = simple(query)
    if not q:
        return []
    tests = [lambda n: n == q]
    if loose or len(q) >= 3:
        tests.append(lambda n: n.startswith(q))
    if loose:
        tests.append(lambda n: q in n)
    for test in tests:
        found = [c for c in commands if any(test(simple(n)) for n in [c["id"], c["title"], *c["words"]])]
        if found:
            return found
    return []


def related(commands, text):
    """«рез розтягнутий» → кнопка зі словом «розтяг». Лише для списків, де намір зрозумілий із сусідніх команд."""
    words = simple(text).split()
    return [c for c in commands if any(len(n) >= 5 and any(w.startswith(n) for w in words) for n in map(simple, c["words"]))]


SEPARATOR = re.compile(r"\s*[,;\n]+\s*(?:(?:і|й|та|а|потім|тоді)\s+)*|\s+(?P<and>(?:а\s+)?(?:і|й|та|потім)(?:\s+потім)?)\s+", re.I)
WHOLE_TEXT = {"speak", "show", "url", "files"}  # кома після них належить самому тексту


def split_list(text, is_name):
    """«розтяг, кс і заблокуй» → ["розтяг", "кс", "заблокуй"]. is_name каже, чи це точна назва кнопки."""
    parts, start = [], 0
    for m in SEPARATOR.finditer(text):
        part, after = text[start:m.start()], SEPARATOR.split(text[m.end():], maxsplit=1)[0]
        action = parse(part)
        if action and action[0] in WHOLE_TEXT:
            break
        # «закрий хром і стім» це одна команда, а «запусти кс і заблокуй» дві
        if m["and"] and not parse(after) and (action and action[0] == "close" or not is_name(after)):
            continue
        parts.append(part)
        start = m.end()
    parts.append(text[start:])
    result = []
    for part in (p.strip(" .!") for p in parts):
        if all(w in FILLER for w in words_of(part)):  # «звук 40, будь ласка»
            continue
        closing = result and (parse(result[-1]) or [""])[0] == "close"
        result.append("закрий " + part if closing and not parse(part) else part)
    return result


# ------------------------------------------------------------------------ бот

HELP = """Пиши звичайними словами або тисни кнопки.

<b>Живлення:</b> увімкни пк, вимкни пк, перезавантаж, сон, заблокуй, розблокуй (через PIN), скасуй
<b>Програми:</b> просто назва (кс, хром), закрий хром, програми, вікна
<b>Звук:</b> звук 40, тихіше, гучніше, вимкни звук, пауза, далі
<b>Таймери:</b> сон через 40 хв, вимкни пк о 23:30, щодня о 8:00 увімкни пк, нагадай через 20 хв про чай, таймери
<b>Файли:</b> надішли мені файл або фото, і я покладу його на ПК. Посилання відкрию в браузері. Навпаки: дай файл назва, а з усіх дисків через PIN: дай файл всюди назва
<b>Провідник:</b> відкрий робочий стіл (або завантаження, документи, диск D), далі пиши назву папки чи файлу, а щоб вийти з папки: назад. Кожен крок приходить скриншотом
<b>Голос і екран:</b> скажи вечеря готова, покажи я скоро буду. Голосове програю на ПК
<b>Камера старого телефона:</b> покажи кімнату, передня камера
<b>Інше:</b> скриншот, стан
<b>Кілька команд разом:</b> увімкни пк, кс і заблокуй

<b>Будь-яка команда PowerShell:</b> /cmd Get-Date
Бот попросить PIN і запам'ятає його на 5 хвилин.

Свої кнопки додаються на ПК: значок PcBot біля годинника, «Мої команди»."""

MENU = {
    "keyboard": [["🔌 Увімкнути", "📊 Стан"], ["🚀 Програми", "🪟 Вікна"],
                 ["📸 Скриншот", "📷 Камера"], ["🔊 Звук", "⏻ Живлення"], ["❓ Довідка"]],
    "resize_keyboard": True, "is_persistent": True,
}
ASK = {"shutdown": ("Вимкнути ПК? Незбережене в програмах пропаде.", "Так, вимкнути"),
       "restart": ("Перезавантажити ПК? Незбережене в програмах пропаде.", "Так, перезавантажити")}
NO_WAKE = {"ask", "power", "close", "media", "mute", "unmute", "volume", "change"}  # заради цього ПК не будимо
DONE = {"lock": "🔒 Заблоковано.", "sleep": "🌙 ПК засинає.", "abort": "Скасовано, ПК працює далі."}
CUT_OFF = ("⚠️ Wi-Fi на телефоні зараз не працює, інтернет у мене лише через ПК. Без нього я замовкну "
           "й не зможу його ввімкнути, доки Wi-Fi не повернеться.")
OFFLINE = "ПК не відповідає: він вимкнений, спить або стоїть на екрані входу Windows."


def buttons(*rows):
    return {"inline_keyboard": [[{"text": t, "callback_data": d} for t, d in row] for row in rows]}


def size(n):
    return f"{n / 2**20:.1f} МБ" if n >= 2**20 else f"{max(1, n // 1024)} КБ"


def gib(n):
    return f"{n / 2**30:.0f}"


class Bot:
    def __init__(self, conf, pc_conf):
        self.owner = conf["owner"]
        self.pin = conf["pin"]
        self.state = State(STATE)
        self.pc = Pc(pc_conf, self.state)
        self.tg = Telegram(conf["token"], self.pc)
        self.pool = ThreadPoolExecutor(16)  # відповіді можуть довго чекати на мережу
        self.windows, self.windows_id = [], 0
        self.unlocked_until = self.blocked_until = 0.0
        self.pin_fails = 0
        self.pending = None          # (що зробити, коли запитали PIN)
        self.waking = threading.Lock()
        self.camera = threading.Lock()
        self.uploads = threading.Semaphore(2)     # альбом із десяти фото не має зайняти весь зв'язок із ПК
        self.place, self.place_until = None, 0.0  # папка, відкрита в Провіднику
        self.place_locked = False                 # чи відкрито її через PIN
        self.choices, self.choices_id = [], 0
        self.files, self.files_id = [], 0
        self.files_query, self.files_everywhere = "", False
        self.saved, self.unclosed = {}, {}
        self.timers = list(self.state.get("timers") or [])
        self.timers_changed = threading.Condition()
        self.events = EventServer(self.pc, int(pc_conf.get("phone_port", 8770)),
                                  lambda text: self.pool.submit(self.guard, self.say, text))

    # --- відправлення

    def say(self, text, markup=None, parse_html=False):
        params = {"chat_id": self.owner, "text": text}
        if markup:
            params["reply_markup"] = markup
        if parse_html:
            params["parse_mode"] = "HTML"
        return self.deliver(lambda: self.tg.call("sendMessage", **params))

    def deliver(self, send):
        """Відповідь не губиться, якщо Wi-Fi зник: чекаємо на мережу й пробуємо ще."""
        end, pause = time.monotonic() + NETWORK_SECONDS, 2
        while True:
            try:
                return send()
            except TgError as e:
                if e.code != 429 and e.code < 500:
                    raise
                wait = max(e.retry_after, pause)
            except OSError:
                wait = pause
            if time.monotonic() + wait > end:
                raise NoNetwork("немає мережі")
            time.sleep(wait)
            pause = min(pause * 2, 10)

    # --- прийом

    def run(self):
        # Таймерам інтернет не потрібен, тож вони починають працювати ще до зв'язку з Telegram.
        threading.Thread(target=self.timer_loop, daemon=True).start()
        pause, ready = 1, False
        while True:
            try:
                if not ready:
                    self.introduce()
                    ready = True
                updates = self.tg.updates(self.state.get("offset") or 0)
                pause = 1
            except TgError as e:
                if e.code in (401, 404):
                    log("Telegram не прийняв токен. Запусти: python bot.py --setup")
                    sys.exit(EXIT_STOP)
                log("Telegram:", e)
                time.sleep(max(e.retry_after, 5))
                continue
            except OSError as e:
                log("немає зв'язку з Telegram:", type(e).__name__)
                time.sleep(pause)
                pause = min(pause * 2, 15)
                continue
            self.receive(updates)

    def introduce(self):
        me = self.tg.call("getMe")
        log("бот @" + me["username"], "працює")
        self.tg.call("setMyCommands", commands=[
            {"command": c, "description": d} for c, d in (
                ("on", "Увімкнути ПК"), ("off", "Вимкнути ПК"), ("sleep", "Приспати ПК"),
                ("restart", "Перезавантажити ПК"), ("lock", "Заблокувати екран"),
                ("status", "Стан ПК"), ("apps", "Програми"), ("windows", "Відкриті вікна"),
                ("screen", "Скриншот"), ("camera", "Камера телефона"), ("sound", "Звук"), ("cmd", "Команда PowerShell"),
                ("timers", "Таймери"), ("files", "Файл із ПК"), ("explorer", "Провідник"), ("help", "Довідка"))])

    def receive(self, updates):
        skipped = 0
        for u in updates:
            # Спершу запам'ятовуємо, потім виконуємо: після збою команда не повториться.
            self.state.set("offset", u["update_id"] + 1)
            query, message = u.get("callback_query"), u.get("message")
            source = query or message
            if not source or source.get("from", {}).get("id") != self.owner:
                continue
            if message and message["chat"].get("type") != "private":
                continue
            if message and self.tg.now() - message["date"] > STALE_SECONDS:
                skipped += 1
                continue
            self.pool.submit(self.guard, self.on_button if query else self.on_message, source)
        if skipped:
            self.pool.submit(self.guard, self.say, f"Був без зв'язку, тож старих повідомлень не виконую: {skipped}. "
                                                   "Напиши ще раз, якщо треба.")

    def guard(self, action, arg):
        try:
            try:
                action(arg)
            except PcOffline:
                self.say(OFFLINE, buttons([("🔌 Увімкнути", "wake")]))
            except PcError as e:
                self.say(f"⚠️ {e}")
            except NoNetwork:
                raise
            except TgError as e:
                log("Telegram:", e)
                self.say(f"⚠️ Telegram не прийняв відповідь ({e}).")
            except OSError as e:
                log("мережа:", type(e).__name__)
                self.say("⚠️ Зв'язок обірвався, спробуй ще раз.")
            except Exception as e:  # помилка в одній команді не має зупиняти бота
                log("помилка:", type(e).__name__, e)
                self.say("⚠️ Щось пішло не так. Подробиці: tail ~/pcbot/bot.log у Termux.")
        except (TgError, OSError) as e:
            log("не вдалося відповісти:", e if isinstance(e, TgError) else type(e).__name__)

    def on_message(self, m):
        text = (m.get("text") or "").strip()
        if self.pending and re.fullmatch(r"\d{4,8}", text):
            return self.on_pin(m, text)
        self.pending = None
        if not text:
            return self.on_file(m)
        if self.browse_text(text):
            return
        if self.exact_name(text):
            return self.perform(text)
        timed = None if text.startswith("/") else find_time(text, time.time())
        if timed:
            return self.add_timer(*timed)
        if not self.perform(text) and not self.browse_text(text, exact=False):
            self.say("Не зрозумів. Ось що я вмію:\n\n" + HELP, MENU, True)

    def exact_name(self, text):
        return bool(simple(text)) and any(simple(text) in map(simple, [c["title"], *c["words"]])
                                          for c in self.state.get("commands") or [])

    def perform(self, text, by_timer=False):
        """Виконує текст. False, якщо його не зрозуміло."""
        if not text.startswith("/") and not self.exact_name(text):
            steps, unknown = self.plan(text)
            if unknown:
                self.say(f"Не зрозумів «{unknown}», тому нічого зі списку не виконував. Назви кнопок: програми")
                return True
            if steps:
                # PIN питаємо один раз на початку, щоб список не зупинився посередині.
                start = lambda: self.run_list(steps, by_timer)
                self.with_pin(start) if any(s[1][0] == "unlock" for s in steps) else start()
                return True
        action = parse(text)
        # Назва кнопки сама по собі теж запускає її, і точна назва важливіша за слова бота.
        if not text.startswith("/") and simple(text) and (not action or self.exact_name(text)):
            found = self.by_name(text)
            if len(found) == 1:
                self.launch(found[0]["id"])
                return True
            if found:
                self.do_apps(None, found)
                return True
        if not action:
            return False
        if by_timer and action[0] in ("ask", "power"):  # підтвердити нікому, але лишаються 30 секунд на «Скасувати»
            self.power(action[1])
            return True
        self.do(*action)
        return True

    def plan(self, text):
        """Розбирає кілька команд в одному повідомленні: ([(текст, дія)], незрозуміла частина)."""
        parts = split_list(text, self.exact_name)
        if len(parts) < 2:
            return [], None
        try:
            commands = self.commands()
        except PcOffline:  # список може починатися з «увімкни пк»
            commands = self.state.get("commands") or []
        steps, unknown = [], None
        for part in parts:
            action = parse(part)
            if not action or action[0] == "run" or self.exact_name(part):
                name = action[1] if action and action[0] == "run" and not self.exact_name(part) else part
                found = match(commands, name, loose=bool(action)) or related(commands, name)
                action = ("launch", found[0]["id"]) if len(found) == 1 else None
            if action:
                steps.append((part, action))
            else:
                unknown = unknown or part
        return (steps, unknown) if steps else ([], None)

    def run_list(self, steps, by_timer=False):
        for i, (part, (kind, arg)) in enumerate(steps):
            if i:
                time.sleep(LIST_PAUSE)
            try:
                if kind == "launch":
                    done = self.launch(arg)
                elif kind == "unlock":
                    done = self.unlock()
                elif by_timer and kind in ("ask", "power"):
                    done = self.power(arg)
                else:
                    done = self.do(kind, arg)
            except (PcOffline, PcError):
                if i:
                    self.say(f"Зупинився на «{part}».")
                raise
            if done is False:
                return self.say(f"Зупинився на «{part}», далі не виконував.") if i + 1 < len(steps) else None

    def unlock(self):
        r, _ = self.pc.ask("unlock", timeout=45)
        self.say("Екран і так розблоковано." if r.get("already") else "🔓 Розблоковано. Коли закінчиш, напиши: заблокуй")

    def do_unlock(self, _):
        self.with_pin(self.unlock)

    # --- Провідник

    def do_explore(self, place):
        self.browse(place)

    def browse_text(self, text, exact=True):
        """Поки відкрито Провідник, назва папки чи файлу веде далі. False, якщо тут такого немає."""
        if not self.place or time.monotonic() > self.place_until or text.startswith("/"):
            return False
        low = text.lower().strip(" .!")
        try:
            if low in ("назад", "вгору", "вище", "вийди"):
                self.browse(self.place, up=True)
                return True
            if re.fullmatch(r"закрий\s+(провідник|папку|папки)", low):
                self.close_explorer()
                return True
            short = re.sub(r"^(?:(?:відкрий|відкрити|открой|зайди\s+(?:в|у|на))\s+)?(?:(?:папку|папка|файл)\s+)?", "", text, flags=re.I)
            names = [text, short] if short and short != text else [text]
            unlocked = time.monotonic() < self.unlocked_until
            found = self.browse(self.place, names, exact=exact, quiet=True, pin=unlocked and self.place_locked)
            if found is None:  # папка під PIN, а він уже не діє; команди бота його не потребують
                if parse(text) or self.exact_name(text):
                    return False
                place = self.place
                self.with_pin(lambda: self.browse(place, names, pin=True))
            return found is not False
        except PcOffline:  # ПК заснув: хай повідомлення піде звичайним шляхом, це може бути «увімкни»
            self.place = None
            return False

    def close_explorer(self):
        self.place = None
        self.pc.ask("explore_close")
        self.say("Закрив Провідник.")

    def browse(self, path, names=(), up=False, exact=False, quiet=False, pin=False):
        r, jpeg = self.pc.ask("explore", timeout=40, path=path, names=list(names), up=up, exact=exact, pin=pin)
        if r.get("need_pin"):
            if quiet and r.get("inside"):
                return None
            if r.get("risky"):
                self.say(f"«{r['risky']}» може щось запустити на ПК, тому потрібен PIN.")
            self.with_pin(lambda: self.browse(path, names, up, exact, pin=True))
            return True
        if r.get("none"):
            if not quiet:
                self.say("Тут такого немає.")
            return not quiet
        self.place_until = time.monotonic() + BROWSE_SECONDS
        if r.get("choices"):
            self.choices, self.choices_id = [(r["path"], n) for n in r["choices"]], self.choices_id + 1
            more = f" (показую 8 із {r['total']})" if r["total"] > len(r["choices"]) else ""
            self.say(f"Таких кілька{more}:", buttons(*([(n[:50], f"br:{self.choices_id}.{i}")] for i, n in enumerate(r["choices"]))))
        elif r.get("file"):
            self.choices, self.choices_id = [r["file"]], self.choices_id + 1
            time.sleep(OPEN_SECONDS)  # програма має встигнути показати файл
            markup = buttons([("📎 Надіслати сюди", f"brf:{self.choices_id}")])
            try:
                _, jpeg = self.pc.ask("screenshot", screen=-1)
            except PcError as e:
                self.say(f"Відкрив {r['name']}, але скриншот не вийшов: {e}", markup)
                return True
            self.deliver(lambda: self.tg.photo(self.owner, jpeg, f"Відкрив {r['name']} ({size(r['size'])})", markup))
        else:
            self.place, self.place_locked = r["path"], pin
            caption = f"📁 {r['path'][-700:]}\nПапок: {r['dirs']}, файлів: {r['files']}. Напиши назву, щоб відкрити."
            self.deliver(lambda: self.tg.photo(self.owner, jpeg, caption, buttons([("⬆️ Назад", "brup"), ("✖ Закрити", "brx")])))
        return True

    # --- файли, голос, екран

    def on_file(self, m):
        doc = m.get("document") or m.get("video") or m.get("audio") or m.get("animation") or m.get("video_note")
        voice = m.get("voice")
        if m.get("photo"):
            doc = {**m["photo"][-1], "file_name": time.strftime("фото %Y-%m-%d %H-%M-%S.jpg")}
        item = voice or doc
        if not item:
            return self.say("Такого я не вмію: надішли текст, файл, фото або голосове.")
        if (item.get("file_size") or 0) > DOWNLOAD_LIMIT:
            return self.say("Telegram віддає ботам файли лише до 20 МБ, а цей більший.")
        with self.uploads:
            self.pc.ask("ping", timeout=5)  # спершу переконуємось, що є куди передавати
            try:
                data = self.tg.download(item["file_id"])
            except (TgError, OSError) as e:
                log("файл із Telegram:", type(e).__name__)
                data = None
            if data and voice:
                r, _ = self.pc.ask("play", timeout=60, blob=data, ext="ogg")
            elif data:
                name = doc.get("file_name") or time.strftime("аудіо %Y-%m-%d %H-%M-%S.mp3" if m.get("audio") else "відео %Y-%m-%d %H-%M-%S.mp4")
                r, _ = self.pc.ask("put_file", timeout=60, blob=data, name=name)
        if not data:
            return self.say("Не вдалося забрати це з Telegram, надішли ще раз.")
        if voice:
            return self.say("🔈 Звучить на ПК, але звук там вимкнено." if r["muted"] else "🔊 Звучить на ПК.")
        key = secrets.token_hex(4)
        self.saved = dict([*self.saved.items()][-30:] + [(key, r["name"])])
        if re.match(r"відкр", m.get("caption") or "", re.I):
            return self.open_saved(r["name"], f"Збережено й відкрито: {r['name']}")
        self.say(f"Збережено на ПК: Завантаження\\PcBot\\{r['name']}", buttons([("Відкрити на ПК", "saved:" + key)]))

    def open_saved(self, name, done, pin=False):
        r, _ = self.pc.ask("open_saved", name=name, pin=pin)
        if r.get("need_pin"):
            self.say(f"«{name}» може щось запустити на ПК, тому потрібен PIN.")
            return self.with_pin(lambda: self.open_saved(name, done, pin=True))
        self.say(done)

    def do_speak(self, text):
        r, _ = self.pc.ask("say", text=text)
        self.say("🔈 Кажу на ПК, але звук там вимкнено." if r["muted"] else "🔊 Кажу на ПК.")

    def do_camera(self, which):
        """which: 0 — задня камера телефона, 1 — передня."""
        program = shutil.which("termux-camera-photo")
        if not program:
            return self.say("Камеру ще не налаштовано. Запусти setup.sh у Termux ще раз.")
        shot = DIR / f"camera-{secrets.token_hex(4)}.jpg"
        jpeg = b""
        try:
            with self.camera:  # дві зйомки водночас камера не вміє
                subprocess.run([program, "-c", str(which), str(shot)], check=True, timeout=CAMERA_SECONDS,
                               stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
            jpeg = shot.read_bytes()
        except (subprocess.SubprocessError, OSError) as e:
            log("камера:", type(e).__name__)
        finally:
            shot.unlink(missing_ok=True)
        if not jpeg:
            return self.say("Не вдалося зняти. Можливо, камеру зараз тримає інша програма або Termux:API не має дозволу на камеру.",
                            buttons([("Спробувати ще", f"cam:{which}")]))
        caption = time.strftime("Передня камера, %H:%M" if which else "Камера, %H:%M")
        markup = buttons([("🔄 Ще раз", f"cam:{which}"), ("Задня камера" if which else "Передня камера", f"cam:{1 - which}")])
        self.deliver(lambda: self.tg.upload("sendPhoto", "photo", self.owner, "camera.jpg", jpeg, caption, markup))

    def do_show(self, text):
        self.pc.ask("show", text=text)
        self.say("Показую на екрані.")

    def do_url(self, url):
        self.pc.ask("open_url", url=url)
        self.say("Відкрив на ПК.")

    def do_files(self, query):
        m = re.match(r"(?:всюди|скрізь|усюди)\b\s*(.*)", query, re.I | re.S)
        if m:
            return self.find_everywhere(m[1])
        self.list_files(query, False)

    def find_everywhere(self, query):
        if not query:
            return self.say("Напиши назву, наприклад: дай файл всюди договір")
        self.with_pin(lambda: self.list_files(query, True))

    def list_files(self, query, everywhere):
        if everywhere:
            self.say("Шукаю на всіх дисках, до 20 секунд…")
        r, _ = self.pc.ask("find_files", timeout=60, query=query, everywhere=everywhere)
        self.files, self.files_id = r["files"], self.files_id + 1
        self.files_query, self.files_everywhere = query, everywhere
        rows = [[(f"{f['name'][:40]} · {size(f['size'])}", f"file:{self.files_id}.{i}")] for i, f in enumerate(r["files"])]
        if query and not everywhere:
            rows.append([("🔒 Шукати всюди (PIN)", f"wide:{self.files_id}")])
        late = "\nУсі диски переглянути не встиг, уточни назву, якщо потрібного немає." if everywhere and r.get("partial") else ""
        if not r["files"]:
            where = "на дисках ПК" if everywhere else "в Завантаженнях, на Робочому столі, у Зображеннях і Відео"
            return self.say(f"Не знайшов «{query}» {where}." + late, buttons(*rows) if rows else None)
        more = f" (показую 8 найновіших із {r['total']})" if r["total"] > len(r["files"]) else ""
        paths = "".join(f"\n{i}. {f['path']}" for i, f in enumerate(r["files"], 1)) if everywhere else ""
        self.say(("Останні файли" if not query else "Знайшов") + more + ":" + paths + late, buttons(*rows))

    def send_file(self, arg):
        listing, _, index = arg.partition(".")
        if listing != str(self.files_id) or int(index) >= len(self.files):
            return self.say("Цей список застарів, пошукай ще раз.")
        path, everywhere = self.files[int(index)]["path"], self.files_everywhere

        def send():
            r, data = self.pc.ask("get_file", timeout=120, path=path, everywhere=everywhere)
            self.deliver(lambda: self.tg.upload("sendDocument", "document", self.owner, r["name"], data))
        self.with_pin(send) if everywhere else send()

    def give_file(self, path):
        """Надсилає в чат відкритий файл. Поза звичайними папками просить PIN."""
        def send(everywhere):
            r, data = self.pc.ask("get_file", timeout=120, path=path, everywhere=everywhere)
            self.deliver(lambda: self.tg.upload("sendDocument", "document", self.owner, r["name"], data))
        try:
            send(False)
        except PcError as e:
            if "дозволених" not in str(e):
                raise
            self.with_pin(lambda: send(True))

    # --- таймери

    def save_timers(self):
        self.timers.sort(key=lambda t: t["due"])
        self.state.set("timers", [dict(t) for t in self.timers])
        self.timers_changed.notify()

    def add_timer(self, due, daily, text):
        if not text:
            return self.say("А що зробити в цей час? Наприклад: сон через 40 хв")
        reminder = re.match(r"нагадай(?:\s+мені)?(?:\s+про)?\s*(.*)", text, re.I | re.S)
        if text.startswith("/"):
            return self.say("Команди зі скісною рискою таймером не запускаю.")
        steps, unknown = ([], None) if reminder or self.exact_name(text) else self.plan(text)
        if unknown:
            return self.say(f"Час зрозумів, а що таке «{unknown}», ні.")
        if not reminder and (parse(text) or [""])[0] == "unlock" or any(s[1][0] == "unlock" for s in steps):
            return self.say("Розблоковувати за таймером не вмію: для цього щоразу потрібен PIN.")
        if not reminder and not steps and not self.exact_name(text) and not parse(text) and not self.by_name(text):
            return self.say(f"Час зрозумів, а що таке «{text}», ні. Приклади: сон через 40 хв, о 20:00 грати")
        now = time.time()
        if due - now > 7 * 86400:
            return self.say("Задалеко: таймер можна поставити щонайбільше на тиждень.")
        if len(self.timers) >= MAX_TIMERS:
            return self.say("Уже 20 таймерів. Прибери зайві: таймери")
        with self.timers_changed:
            t = {"id": secrets.token_hex(3), "due": due, "daily": daily, "text": text,
                 "warned": due - now < WARN_SECONDS * 2}
            self.timers.append(t)
            self.save_timers()
        self.say(f"⏰ {'Щодня' if daily else 'Гаразд,'} {when(due, now)}: {text}", buttons([("Скасувати", "tdel:" + t["id"])]))

    def do_timers(self, _):
        now = time.time()
        with self.timers_changed:
            items = list(self.timers)
        if not items:
            return self.say("Таймерів немає. Приклад: сон через 40 хв")
        self.say("Таймери. Натисни, щоб прибрати:", buttons(*(
            [(f"✖ {'щодня ' if t['daily'] else ''}{when(t['due'], now)}: {t['text'][:30]}", "tdel:" + t["id"])] for t in items)))

    def change_timer(self, timer_id, delay=None):
        with self.timers_changed:
            t = next((t for t in self.timers if t["id"] == timer_id), None)
            if t and delay:
                t["due"] += delay
                t["warned"] = False
                if t["daily"]:  # відкладаємо лише цей раз, завтра знову у звичний час
                    t["shift"] = t.get("shift", 0) + delay
            elif t:
                self.timers.remove(t)
            self.save_timers()
        if not t:
            return self.say("Цього таймера вже немає.")
        self.say(f"⏰ Перенесено: {when(t['due'], time.time())}, {t['text']}" if delay else f"Прибрано: {t['text']}")

    @staticmethod
    def next_day(t, now):
        """Переносить щоденний таймер на наступний раз у його звичний час."""
        day = datetime.fromtimestamp(t["due"] - t.pop("shift", 0)) + timedelta(days=1)
        while day.timestamp() <= now:
            day += timedelta(days=1)
        t["due"], t["warned"] = day.timestamp(), False

    def skip_timer(self, timer_id):
        now = time.time()
        with self.timers_changed:
            t = next((t for t in self.timers if t["id"] == timer_id and t["daily"]), None)
            if t:
                self.next_day(t, now)
                self.save_timers()
        self.say(f"Цього разу пропускаю. Далі {when(t['due'], now)}: {t['text']}" if t else "Цього таймера вже немає.")

    def timer_loop(self):
        while True:
            try:
                self.timer_step()
            except Exception as e:  # без цього один збій назавжди зупинив би всі таймери
                log("таймери:", type(e).__name__, e)
                time.sleep(5)

    def timer_step(self):
        fire, warn = [], []
        with self.timers_changed:
            now = time.time()
            for t in list(self.timers):
                if t["due"] <= now:
                    fire.append(dict(t))
                    if t["daily"]:
                        self.next_day(t, now)
                    else:
                        self.timers.remove(t)
                elif not t["warned"] and t["due"] - now <= WARN_SECONDS:
                    t["warned"] = True
                    if parse(t["text"]) in (("ask", "shutdown"), ("ask", "restart"), ("power", "sleep")):
                        warn.append(dict(t))
            if fire or warn:
                try:
                    self.save_timers()  # спершу записуємо, потім виконуємо: після збою не повториться
                except OSError as e:  # пам'ять телефона переповнена, але сам таймер має спрацювати
                    log("таймери не записано:", type(e).__name__)
            else:
                ahead = [t["due"] - (0 if t["warned"] else WARN_SECONDS) - now for t in self.timers]
                self.timers_changed.wait(max(0.2, min([60, *ahead])) if ahead else None)
        for t in fire:
            self.pool.submit(self.guard, self.fire, t)
        for t in warn:
            self.pool.submit(self.guard, self.warn, t)

    def warn(self, t):
        self.say(f"⏰ Через {max(1, round((t['due'] - time.time()) / 60))} хв: {t['text']}",
                 buttons([("Ще 30 хв", "tadd:" + t["id"]),
                          ("Не сьогодні", "tskip:" + t["id"]) if t["daily"] else ("Скасувати", "tdel:" + t["id"])]))

    def fire(self, t):
        if time.time() - t["due"] > LATE_SECONDS:
            return self.say(f"⏰ Телефон був вимкнений і пропустив таймер {when(t['due'], time.time())}: {t['text']}")
        reminder = re.match(r"нагадай(?:\s+мені)?(?:\s+про)?\s*(.*)", t["text"], re.I | re.S)
        if reminder:
            return self.say("⏰ Нагадую: " + (reminder[1] or "час!"))
        # Дія не має чекати на Telegram: удома вона спрацює і без інтернету.
        self.pool.submit(self.guard, self.say, "⏰ За таймером: " + t["text"])
        try:
            self.perform(t["text"], by_timer=True)
        except PcOffline:
            if (parse(t["text"]) or [""])[0] in NO_WAKE and not self.exact_name(t["text"]):
                return self.say("ПК уже спить або вимкнений.")
            if self.wake_and_wait()[0] is None:
                raise
            self.perform(t["text"], by_timer=True)

    def on_button(self, q):
        data = q.get("data") or ""
        try:
            self.tg.call("answerCallbackQuery", callback_query_id=q["id"])
        except TgError:
            return  # натискання застаріло, поки телефон був без мережі
        message = q.get("message") or {}
        kind, _, arg = data.partition(":")
        if kind == "yes":
            try:
                self.tg.call("editMessageReplyMarkup", chat_id=self.owner, message_id=message["message_id"])
            except TgError:
                return  # кнопок уже немає: натиснули двічі
            if self.tg.now() - message.get("date", 0) > CONFIRM_SECONDS:
                return self.say("Ця кнопка вже застаріла, повтори команду.")
            return self.power(arg)
        if kind == "no":
            return self.tg.call("editMessageText", chat_id=self.owner, message_id=message["message_id"],
                                text="Гаразд, нічого не роблю.")
        if kind == "id":
            return self.launch(arg)
        if kind in ("win", "kill"):
            return self.close_window(arg, kind == "kill")
        if kind in ("brup", "brx") and not self.place:
            return self.say("Провідник уже закрито. Напиши: відкрий робочий стіл")
        if kind == "brup":
            return self.browse(self.place, up=True)
        if kind == "brx":
            return self.close_explorer()
        if kind in ("br", "brf"):
            listing, _, index = arg.partition(".")
            if listing != str(self.choices_id) or int(index or 0) >= len(self.choices):
                return self.say("Цей список застарів, напиши назву ще раз.")
            chosen = self.choices[int(index or 0)]
            if kind == "br":
                return self.browse(chosen[0], [chosen[1]], exact=True)
            return self.give_file(chosen)
        if kind == "cam":
            return self.do_camera(int(arg == "1"))
        if kind == "file":
            return self.send_file(arg)
        if kind == "wide":
            if arg != str(self.files_id):
                return self.say("Цей список застарів, пошукай ще раз.")
            return self.find_everywhere(self.files_query)
        if kind == "saved":
            if arg not in self.saved:
                return self.say("Не пам'ятаю цей файл, він у папці Завантаження\\PcBot.")
            return self.open_saved(self.saved[arg], "Відкрив на ПК.")
        if kind == "tdel":
            return self.change_timer(arg)
        if kind == "tskip":
            return self.skip_timer(arg)
        if kind == "killn":
            if arg not in self.unclosed:
                return self.say("Ця кнопка вже застаріла, повтори команду.")
            return self.close_names(self.unclosed.pop(arg), True)
        if kind == "tadd":
            return self.change_timer(arg, 1800)
        if kind == "change":
            return self.do("change", int(arg))
        if kind in ("wake", "ask", "power", "media", "mute", "unmute", "windows", "screen"):
            return self.do(kind, arg or None)

    # --- дії

    def do(self, action, arg=None):
        return getattr(self, "do_" + action)(arg)

    def do_help(self, _):
        self.say(HELP, MENU, True)

    def do_wake(self, _):
        if self.pc.alive():
            return self.say("ПК уже ввімкнений.", MENU)
        if not self.waking.acquire(blocking=False):
            self.say("Уже вмикаю, зачекай.")
            return False
        try:
            # Вмикаємо окремо від листування: сигнал має піти, навіть якщо Telegram не відповідає.
            waking = self.pool.submit(self.wake_and_wait)
            self.say("🔌 Вмикаю ПК, чекаю на нього…")
            seconds, sent = waking.result()
            if seconds is not None:
                self.say(f"✅ ПК готовий, {seconds:.0f} с.", MENU)
            elif sent:
                self.say("Сигнал надіслано, але програма на ПК не відповіла. Якщо ПК щойно вмикався після повного "
                         "вимкнення, він, мабуть, чекає на вхід у Windows: PcBot стартує лише після нього.")
            else:
                self.say("Не зміг увімкнути ПК: телефон був без домашнього Wi-Fi. Спробуй ще раз.",
                         buttons([("🔌 Увімкнути", "wake")]))
            return seconds is not None
        finally:
            self.waking.release()

    def wake_and_wait(self):
        """Повертає (за скільки секунд ПК відповів або None, чи вдалося надіслати сигнал)."""
        begin, first_sent, trouble = time.monotonic(), None, None
        while True:
            now = time.monotonic()
            if first_sent is None and now - begin > NETWORK_SECONDS:
                return None, False
            if first_sent is not None and now - first_sent > WAKE_SECONDS:
                if trouble:
                    raise trouble
                return None, True
            if self.pc.wake() and first_sent is None:
                first_sent = now
            time.sleep(3)
            try:
                if first_sent is not None and self.pc.alive():
                    return time.monotonic() - begin, True
            except PcError as e:  # ПК саме вмикається, і зв'язок ще рветься
                trouble = e

    def do_status(self, _):
        s, _blob = self.pc.ask("status")
        h, m = divmod(s["uptime"] // 60, 60)
        lines = [f"<b>{html.escape(s['host'])}</b>, працює {h} год {m} хв",
                 f"Процесор: {s['cpu']}%",
                 f"Пам'ять: {gib(s['ram_used'])} з {gib(s['ram_total'])} ГБ",
                 f"Диск C: вільно {gib(s['disk_free'])} з {gib(s['disk_total'])} ГБ"]
        if s.get("volume") is not None:
            lines.append(f"Звук: {s['volume']}%" + (", вимкнено" if s["muted"] else ""))
        lines.append("Зв'язок: " + ("кабель" if self.pc.by_cable else "Wi-Fi"))
        lines.append("Інтернет бота: " + ("через ПК" if self.tg.by_cable else "Wi-Fi телефона"))
        if s["locked"]:
            lines.append("Екран заблоковано")
        elif s["active"]:
            lines.append("Зараз відкрито: " + html.escape(s["active"]))
        self.say("\n".join(lines), MENU, True)

    def commands(self):
        commands = self.pc.ask("list")[0]["commands"]
        self.state.set("commands", commands)
        return commands

    def by_name(self, text):
        try:
            return match(self.commands(), text, loose=False)
        except PcOffline:
            if match(self.state.get("commands") or [], text, loose=False):
                raise
            return []  # це не назва програми, тож про вимкнений ПК говорити недоречно

    def do_apps(self, _, commands=None):
        items = [(c["title"], "id:" + c["id"]) for c in commands or self.commands()]
        items = [i for i in items if len(i[1].encode()) <= 64]
        if not items:
            return self.say("Список порожній. Додай команди в commands.json на ПК.")
        self.say("Що запустити?", buttons(*(items[i:i + 2] for i in range(0, min(len(items), 60), 2))))

    def do_run(self, query):
        found = match(self.commands(), query)
        if len(found) == 1:
            return self.launch(found[0]["id"])
        if found:
            return self.do_apps(None, found)
        self.say(f"Не знаю, що таке «{query}». Додай це в commands.json на ПК або вибери зі списку: /apps")

    def launch(self, command_id):
        r, _ = self.pc.ask("run", timeout=180, id=command_id)
        self.say(f"Виконано: {r['title']}" + (f". Решту зроблю, коли закриється {r['waiting']}." if r.get("waiting") else ""))

    def do_windows(self, _):
        items = self.pc.ask("windows")[0]["windows"][:30]
        if not items:
            return self.say("Відкритих вікон немає.")
        self.windows, self.windows_id = items, self.windows_id + 1
        rows = [[(f"✖ {w['title'][:45]}", f"win:{self.windows_id}.{i}")] for i, w in enumerate(items)]
        self.say("Натисни, щоб закрити:", buttons(*rows))

    def close_window(self, arg, force):
        listing, _, index = arg.partition(".")
        if listing != str(self.windows_id) or int(index) >= len(self.windows):
            return self.say("Цей список застарів, відкрий новий: /windows")
        w = self.windows[int(index)]
        r, _ = self.pc.ask("close", pid=w["pid"], name=w["name"], force=force)
        if r["left"]:
            return self.say(f"{w['name']} не закрився, можливо, питає про збереження.",
                            buttons([("Закрити примусово", f"kill:{arg}")]))
        self.say(f"Закрито: {w['name']}")

    def do_close(self, query):
        found = [c for c in match(self.commands(), query) if c["process"]]
        names = found[0]["process"] if len(found) == 1 else None
        if not names:
            q = query.lower()
            windows = self.pc.ask("windows")[0]["windows"]
            hits = sorted({w["name"] for w in windows if q in w["name"].lower() or q in w["title"].lower()})
            if len(hits) != 1:
                self.say(f"Не знайшов одного вікна «{query}», вибери сам." if windows else "Відкритих вікон немає.")
                return self.do_windows(None) if windows else None
            names = hits
        self.close_names(names)

    def close_names(self, names, force=False):
        r, _ = self.pc.ask("close_names", names=names, force=force)
        if not r["closed"] and not r["left"]:
            return self.say(f"{names[0]} і так не запущено.")
        if not r["left"] or force:
            return self.say(f"Закрито: {names[0]}" if not r["left"] else f"Windows не дала закрити {names[0]}.")
        key = secrets.token_hex(4)
        self.unclosed = dict([*self.unclosed.items()][-10:] + [(key, names)])
        self.say(f"{names[0]} ще працює: питає про збереження або згорнувся в трей.",
                 buttons([("Закрити примусово", "killn:" + key)]))

    def do_screen(self, _):
        index, total = 0, 1
        while index < total:
            r, jpeg = self.pc.ask("screenshot", screen=index)
            total = r["screens"]
            caption = f"Монітор {index + 1}" if total > 1 else "Екран"
            self.deliver(lambda: self.tg.photo(self.owner, jpeg, caption))
            index += 1

    def show_sound(self, r):
        text = f"🔊 Звук: {r['volume']}%" + (" (вимкнено)" if r["muted"] else "")
        self.say(text, buttons(
            [("➖ 10", "change:-10"), ("➕ 10", "change:10"),
             ("🔈 Увімкнути", "unmute") if r["muted"] else ("🔇 Вимкнути", "mute")],
            [("⏮", "media:prev"), ("⏯", "media:playpause"), ("⏭", "media:next")]))

    def do_sound(self, _):
        self.show_sound(self.pc.ask("volume")[0])

    def do_volume(self, level):
        self.show_sound(self.pc.ask("volume", level=level)[0])

    def do_change(self, by):
        self.show_sound(self.pc.ask("volume", change=by)[0])

    def do_mute(self, _):
        self.show_sound(self.pc.ask("volume", mute="on")[0])

    def do_unmute(self, _):
        self.show_sound(self.pc.ask("volume", mute="off")[0])

    def do_media(self, key):
        self.pc.ask("media", key=key)

    def do_power_menu(self, _):
        self.say("Що зробити з ПК?", buttons(
            [("🔌 Увімкнути", "wake"), ("🌙 Сон", "power:sleep")],
            [("🔒 Заблокувати", "power:lock"), ("🔄 Перезавантажити", "ask:restart")],
            [("⏻ Вимкнути", "ask:shutdown")]))

    def cut_off(self):
        """Чи лишиться бот без інтернету, коли ПК засне."""
        if not self.tg.by_cable:
            return False
        try:
            return not self.pool.submit(self.tg.direct).result(DIRECT_SECONDS + 1)
        except FutureTimeout:
            return True

    def do_ask(self, action):
        question, yes = ASK[action]
        if self.cut_off():
            question += "\n\n" + CUT_OFF
        self.say(question, buttons([(yes, "yes:" + action), ("Ні", "no")]))

    def do_power(self, action):
        if action == "sleep" and self.cut_off():
            return self.say("Приспати ПК?\n\n" + CUT_OFF, buttons([("Так, приспати", "yes:sleep"), ("Ні", "no")]))
        self.power(action)

    def power(self, action):
        r, _ = self.pc.ask(action)
        if action in DONE:
            return self.say(DONE[action])
        verb = "вимкнеться" if action == "shutdown" else "перезавантажиться"
        self.say(f"ПК {verb} за {r['delay']} с.", buttons([("Скасувати", "power:abort")]))

    # --- довільні команди під PIN

    def do_shell(self, command):
        if not command:
            return self.say("Напиши команду після /cmd, наприклад: /cmd Get-Date")
        self.with_pin(lambda: self.shell(command))

    def with_pin(self, action):
        """Виконує дію одразу, якщо PIN нещодавно введено, інакше спершу питає його."""
        now = time.monotonic()
        if now < self.unlocked_until:
            return action()
        if now < self.blocked_until:
            return self.say(f"PIN заблоковано ще на {(self.blocked_until - now) / 60:.0f} хв.")
        self.pending = (action, now)
        self.say("Введи PIN. Я одразу видалю це повідомлення.")

    def on_pin(self, m, pin):
        action, asked = self.pending
        self.pending = None
        try:
            self.tg.call("deleteMessage", chat_id=self.owner, message_id=m["message_id"])
        except (TgError, OSError):
            self.say("Не зміг видалити повідомлення з PIN, видали його сам.")
        now = time.monotonic()
        if now < self.blocked_until or now - asked > CONFIRM_SECONDS:
            return self.say("Надто пізно, повтори команду.")
        if not hmac.compare_digest(hash_pin(pin, self.pin["salt"]), self.pin["hash"]):
            self.pin_fails += 1
            if self.pin_fails >= PIN_TRIES:
                self.pin_fails, self.blocked_until = 0, now + PIN_BLOCK_SECONDS
                return self.say("Забагато спроб. PIN заблоковано на 15 хвилин.")
            return self.say("PIN неправильний. Повтори команду.")
        self.pin_fails, self.unlocked_until = 0, now + UNLOCK_SECONDS
        action()

    def shell(self, command):
        r, _ = self.pc.ask("shell", timeout=90, command=command)
        out = r["output"] or "(без тексту)"
        cut = out[:3500]
        note = "\n…обрізано" if len(out) > 3500 else ""
        note += "\nЗупинено: працювала довше за хвилину." if r["timeout"] else ""
        self.say(f"<pre>{html.escape(cut)}</pre>{note}", None, True)


# -------------------------------------------------------------- налаштування

def hash_pin(pin, salt):
    return hashlib.pbkdf2_hmac("sha256", pin.encode(), bytes.fromhex(salt), 200_000).hex()


def setup():
    pc_conf = read_json(PC_FILE)
    if not pc_conf:
        sys.exit("Немає pc.json. Спершу запусти install.ps1 на ПК.")
    pc = Pc(pc_conf, State(STATE))

    print("\n1) Встав токен від @BotFather і натисни Enter (він не показується на екрані).")
    while True:
        token = getpass.getpass("Токен: ").strip()
        tg = Telegram(token, pc)
        if not re.fullmatch(r"\d+:[\w-]{30,}", token):
            print("Це не схоже на токен. Він виглядає як 123456:ABC...")
            continue
        try:
            me = tg.call("getMe")
            break
        except TgError:
            print("Telegram не прийняв цей токен, спробуй ще раз.")
        except OSError as e:
            print("Немає зв'язку з Telegram:", e)

    code = f"{secrets.randbelow(900000) + 100000}"
    print(f"\n2) Відкрий у Telegram свого бота @{me['username']}, натисни Start і надішли йому код: {code}")
    owner, offset = None, 0
    while not owner:
        try:
            for u in tg.updates(offset, wait=10):
                offset = u["update_id"] + 1
                m = u.get("message") or {}
                if m.get("chat", {}).get("type") == "private" and (m.get("text") or "").strip() == code:
                    owner = m["from"]["id"]
        except (TgError, OSError) as e:
            print("Чекаю на зв'язок…", type(e).__name__)
            time.sleep(3)
    print("Готово, бот слухатиме лише тебе.")

    print("\n3) Придумай PIN із 4-8 цифр. Бот питатиме його для /cmd, запуску програм із файлів і чужих папок.")
    while True:
        pin = getpass.getpass("PIN: ").strip()
        if re.fullmatch(r"\d{4,8}", pin) and pin == getpass.getpass("Ще раз: ").strip():
            break
        print("Має бути 4-8 цифр, однаково обидва рази.")

    salt = secrets.token_hex(16)
    write_json(CONFIG, {"token": token, "owner": owner, "pin": {"salt": salt, "hash": hash_pin(pin, salt)}})
    state = State(STATE)
    state.set("offset", offset)

    print("\n4) Перевіряю зв'язок із ПК…")
    try:
        r, _ = Pc(pc_conf, state).ask("ping", timeout=5)
        print(f"ПК {r['host']} відповідає.")
    except PcOffline:
        print("ПК поки не відповідає. Перевір, чи телефон у домашньому Wi-Fi і чи запущено PcBot на ПК.")
    except PcError as e:
        print(e)
    tg.call("sendMessage", chat_id=owner, text="Налаштовано ✅\n\n" + HELP, parse_mode="HTML", reply_markup=MENU)


def only_one():
    """Два боти з одним токеном заважали б один одному."""
    try:
        import fcntl
    except ImportError:
        return None  # Windows, лише для перевірки
    f = open(DIR / "lock", "w")
    try:
        fcntl.flock(f, fcntl.LOCK_EX | fcntl.LOCK_NB)
    except OSError:
        log("бот уже працює")
        sys.exit(EXIT_STOP)
    return f


def main():
    if "--setup" in sys.argv:
        return setup()
    conf, pc_conf = read_json(CONFIG), read_json(PC_FILE)
    if not conf or not pc_conf:
        print("Спершу налаштуй: python bot.py --setup")
        sys.exit(EXIT_STOP)
    keep = only_one()
    Bot(conf, pc_conf).run()
    del keep


if __name__ == "__main__":
    try:
        main()
    except KeyboardInterrupt:
        pass
