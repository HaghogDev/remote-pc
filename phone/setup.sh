#!/data/data/com.termux/files/usr/bin/bash
# Встановлення бота в Termux.
#   bash setup.sh         встановити або оновити
#   bash setup.sh --new   ще раз ввести токен і PIN
set -e
SRC="$(cd "$(dirname "$0")" && pwd)"
DST="$HOME/pcbot"

# pkg бере випадкове дзеркало й може натрапити на перевантажене, тому вибираємо самі.
use_mirror() {
  local new="$PREFIX/etc/apt/sources.list.d/main.sources"
  if [ -f "$new" ]; then
    sed -i "s|^[[:space:]]*URIs:.*|URIs: $1|" "$new"
  else
    echo "deb $1 stable main" > "$PREFIX/etc/apt/sources.list"
  fi
  apt-get update -o APT::Update::Error-Mode=any
}

pick_mirror() {
  for mirror in https://packages.termux.dev/apt/termux-main \
                https://packages-cf.termux.dev/apt/termux-main \
                https://grimler.se/termux/termux-main \
                https://nl.mirror.flokinet.net/termux/termux-main; do
    if use_mirror "$mirror"; then return 0; fi
    echo "   $mirror не відповідає, пробую наступне"
  done
  echo "Жодне дзеркало не відповіло. Перевір Wi-Fi."
  return 1
}

export DEBIAN_FRONTEND=noninteractive
KEEP="-o Dpkg::Options::=--force-confdef -o Dpkg::Options::=--force-confold"
ready=""
if ! command -v python >/dev/null; then
  echo "== Встановлюю Python (кілька хвилин)"
  if ! pick_mirror; then exit 1; fi
  ready=1
  apt-get -y $KEEP upgrade
  apt-get -y $KEEP install python
fi
if ! command -v termux-camera-photo >/dev/null; then
  echo "== Встановлюю доступ до камери"
  # без нього бот працює далі, просто не знімає
  { [ -n "$ready" ] || pick_mirror; } && apt-get -y $KEEP install termux-api || echo "   Не вийшло, спробуй setup.sh пізніше"
fi

echo "== Копіюю файли"
mkdir -p "$DST" "$HOME/.termux/boot"
if [ "$SRC" != "$DST" ]; then
  cp "$SRC/bot.py" "$SRC/run.sh" "$SRC/setup.sh" "$DST/"
  if [ -f "$SRC/pc.json" ]; then cp "$SRC/pc.json" "$DST/"; fi
fi
if [ ! -f "$DST/pc.json" ]; then
  echo "Немає файлу pc.json. Спершу запусти install.ps1 на ПК."
  exit 1
fi
chmod 700 "$DST"
chmod 600 "$DST/pc.json"

# зупиняємо попередній запуск, інакше два боти заважали б один одному
pkill -f "pcbot/run.sh" || true
pkill -f "pcbot/bot.py" || true
sleep 1

if [ "$1" = "--new" ] || [ ! -f "$DST/config.json" ]; then
  python "$DST/bot.py" --setup
fi

# у «Завантаженнях» лежав ключ до ПК, там він більше не потрібен
if [ "$SRC" != "$DST" ]; then rm -f "$SRC/pc.json"; fi

echo "== Вмикаю автозапуск"
cat > "$HOME/.termux/boot/pcbot" <<'EOF'
#!/data/data/com.termux/files/usr/bin/bash
exec bash "$HOME/pcbot/run.sh"
EOF
chmod 700 "$HOME/.termux/boot/pcbot"

nohup bash "$DST/run.sh" >/dev/null 2>&1 &
sleep 5
echo
tail -n 3 "$DST/bot.log" 2>/dev/null || true
echo "== Готово. Напиши боту в Telegram: стан"
