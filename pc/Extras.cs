// Додаткові можливості PcBot. Усе тут або виконується на запит, або спить на очікуванні події:
// опитувань і таймерів у простої немає.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Windows.Media.Core;
using Windows.Media.Playback;

namespace PcBot
{
    // ПК сам повідомляє телефон про подію, щоб телефону не доводилось постійно питати.
    static class Phone
    {
        static string address;
        static readonly int[] retrySeconds = { 0, 5, 15, 60, 180, 600 };

        static string SavedPath { get { return Path.Combine(Program.dir, "phone.txt"); } }

        // Адресу беремо лише із запиту з правильним ключем.
        public static void Remember(IPAddress ip)
        {
            if (IPAddress.IsLoopback(ip)) return; // запит прийшов кабелем, це не адреса телефона
            string s = ip.ToString();
            if (s == address) return;
            address = s;
            try { File.WriteAllText(SavedPath, s); }
            catch (IOException) { }
        }

        public static void Say(string text)
        {
            Program.Log("телефону: " + text.Replace("\n", " / "));
            Dictionary<string, object> body = new Dictionary<string, object>();
            body["id"] = Program.RandomHex(8);
            body["text"] = text;
            string json = Program.NewJson().Serialize(body);
            Program.NewThread(delegate
            {
                foreach (int pause in retrySeconds)
                {
                    Thread.Sleep(pause * 1000);
                    try { if (Send(json)) return; }
                    catch (IOException) { }
                    catch (SocketException) { }
                }
                Program.Log("телефон не відповів, повідомлення не доставлено");
            }).Start();
        }

        static bool Send(string json)
        {
            if (address == null && File.Exists(SavedPath)) address = File.ReadAllText(SavedPath).Trim();
            if (Usb.Ready)
            {
                try { if (Send(json, "127.0.0.1", Usb.pcPort)) return true; }
                catch (IOException) { }
                catch (SocketException) { }
            }
            return !string.IsNullOrEmpty(address) && Send(json, address, Program.phonePort);
        }

        static bool Send(string json, string host, int port)
        {
            using (TcpClient c = new TcpClient())
            {
                IAsyncResult wait = c.BeginConnect(host, port, null, null);
                if (!wait.AsyncWaitHandle.WaitOne(4000)) return false;
                c.EndConnect(wait);
                c.ReceiveTimeout = c.SendTimeout = 5000;
                NetworkStream net = c.GetStream();
                BufferedStream input = new BufferedStream(net);
                string hello = Program.ReadLine(input);
                if (hello == null || !hello.StartsWith("PCBOT1 ")) return false;
                string nonce = hello.Substring(7);
                Program.Send(net, Encoding.UTF8.GetBytes(Program.Sign(Encoding.UTF8.GetBytes(nonce + "|E|" + json)) + " " + json + "\n"));
                string answer = Program.ReadLine(input);
                return answer != null && Program.SameText(answer, Program.Sign(Encoding.UTF8.GetBytes(nonce + "|A|ok")));
            }
        }
    }

    // Кабель до телефона. adb сам повідомляє, коли телефон під'єднали чи від'єднали,
    // тож потік просто спить на читанні. Чужі переадресації не чіпаємо.
    static class Usb
    {
        public static int adbPort = 5037, phoneSide = 8774, pcPort = 8775;
        static string serial, ready, adb;
        static int startPause;
        static readonly AutoResetEvent plugged = new AutoResetEvent(false);

        public static bool Ready { get { return ready != null; } }

        public static void Start(Dictionary<string, object> config)
        {
            serial = Program.Str(config, "phone_usb");
            adb = Program.Str(config, "adb");
            startPause = Program.Num(config, "adb_start_pause", 15);
            adbPort = Program.Num(config, "adb_port", adbPort);
            phoneSide = Program.Num(config, "usb_phone_port", phoneSide);
            pcPort = Program.Num(config, "usb_pc_port", pcPort);
            if (serial == null) return; // телефон ще не під'єднували під час встановлення
            Program.NewThread(Loop).Start();
        }

        // Windows повідомила, що змінився набір пристроїв.
        public static void DevicesChanged() { plugged.Set(); }

        static bool Alive()
        {
            try { using (Connect()) return true; }
            catch (SocketException) { return false; }
        }

        static void StartServer()
        {
            if (adb == null || !File.Exists(adb)) return;
            ProcessStartInfo i = new ProcessStartInfo(adb, "-P " + adbPort + " start-server");
            i.UseShellExecute = false;
            i.CreateNoWindow = true;
            using (Process p = Process.Start(i)) p.WaitForExit(20000);
            Program.Log("кабель: запустив adb");
        }

        static void Loop()
        {
            // Після входу у Windows adb може саме запускати інша програма, даємо їй час.
            if (!Alive()) Thread.Sleep(startPause * 1000);
            while (true)
            {
                try
                {
                    if (!Alive()) StartServer();
                    Track();
                }
                catch (IOException) { }
                catch (SocketException) { }
                catch (System.ComponentModel.Win32Exception e) { Program.Log("кабель: adb не запустився: " + e.Message); }
                catch (UserError e) { Program.Log("кабель: " + e.Message); }
                bool worked = ready != null;
                if (worked) { ready = null; Program.Log("кабель: зв'язок з adb зник, працюю через Wi-Fi"); }
                // Якщо adb просто перезапустили, пробуємо одразу. Інакше прокидаємось, коли щось під'єднали, і зрідка про всяк випадок.
                if (!worked) plugged.WaitOne(TimeSpan.FromMinutes(5));
                Thread.Sleep(4000);
            }
        }

        static TcpClient Connect()
        {
            TcpClient c = new TcpClient();
            try { c.Connect(IPAddress.Loopback, adbPort); return c; }
            catch (SocketException) { c.Close(); throw; }
        }

        static void Ask(TcpClient c, string request)
        {
            byte[] body = Encoding.UTF8.GetBytes(request);
            Program.Send(c.GetStream(), Encoding.UTF8.GetBytes(body.Length.ToString("x4") + request));
            Okay(c.GetStream());
        }

        static void Okay(Stream s)
        {
            if (Encoding.ASCII.GetString(Program.ReadExact(s, 4)) == "OKAY") return;
            throw new UserError(Text(s));
        }

        static string Text(Stream s)
        {
            int size = Convert.ToInt32(Encoding.ASCII.GetString(Program.ReadExact(s, 4)), 16);
            return Encoding.UTF8.GetString(Program.ReadExact(s, size));
        }

        static void Track()
        {
            using (TcpClient c = Connect())
            {
                Ask(c, "host:track-devices");
                while (true)
                {
                    bool here = Text(c.GetStream()).Split('\n').Any(l => l == serial + "\tdevice");
                    if (here && ready == null)
                    {
                        try
                        {
                            Link();
                            ready = serial;
                            Program.Log("кабель: телефон під'єднано, обмін іде через нього");
                        }
                        catch (IOException) { Program.Log("кабель: телефон від'єднався"); }
                        catch (UserError e) { Program.Log("кабель: " + e.Message); }
                    }
                    else if (!here && ready != null)
                    {
                        ready = null;
                        Program.Log("кабель: телефон від'єднано, працюю через Wi-Fi");
                    }
                }
            }
        }

        static void Link()
        {
            using (TcpClient c = Connect())
            {
                c.ReceiveTimeout = 10000;
                Ask(c, "host:transport:" + serial);
                Ask(c, "reverse:forward:tcp:" + phoneSide + ";tcp:" + Program.port); // телефон → ПК
                Okay(c.GetStream());
            }
            using (TcpClient c = Connect())
            {
                c.ReceiveTimeout = 10000;
                Ask(c, "host-serial:" + serial + ":forward:tcp:" + pcPort + ";tcp:" + Program.phonePort); // ПК → телефон
                Okay(c.GetStream());
            }
        }
    }

    // Інтернет для бота через кабель: пропускає телефон до Telegram і більше нікуди.
    // Усередині йде TLS між ботом і Telegram, тож ні токена, ні повідомлень тут не видно.
    static class Tunnel
    {
        const int MaxOpen = 8;
        const int SilenceSeconds = 330; // довше за найдовший запит бота
        static string host = "api.telegram.org";
        static int port = 443;
        static readonly List<TcpClient> open = new List<TcpClient>();
        static bool asleep, told;

        public static void Start(Dictionary<string, object> config)
        {
            if (!Program.dry) return; // іншу адресу можна задати лише в тестах
            host = Program.Str(config, "telegram_host") ?? host;
            port = Program.Num(config, "telegram_port", port);
        }

        public static TcpClient Open(IPAddress from)
        {
            if (!IPAddress.IsLoopback(from)) throw new UserError("інтернет для бота лише через кабель");
            lock (open) if (asleep || open.Count >= MaxOpen) throw new UserError("зараз не можу з'єднати з Telegram");
            TcpClient c = new TcpClient();
            try
            {
                IAsyncResult wait = c.BeginConnect(host, port, null, null);
                if (!wait.AsyncWaitHandle.WaitOne(6000)) throw new UserError("ПК не бачить Telegram");
                c.EndConnect(wait);
                c.NoDelay = true;
                lock (open)
                {
                    if (asleep) throw new UserError("ПК засинає");
                    open.Add(c);
                    if (!told) Program.Log("кабель: бот виходить в інтернет через ПК");
                    told = true;
                }
                return c;
            }
            catch (SocketException) { c.Close(); throw new UserError("ПК не бачить Telegram"); }
            catch (UserError) { c.Close(); throw; }
        }

        // Працює, доки одна зі сторін не закінчить. Поки даних немає, обидва потоки сплять.
        public static void Relay(TcpClient phone, TcpClient telegram)
        {
            phone.ReceiveTimeout = telegram.ReceiveTimeout = SilenceSeconds * 1000;
            telegram.SendTimeout = 60000;
            NetworkStream a = phone.GetStream(), b = telegram.GetStream();
            Thread back = Program.NewThread(delegate
            {
                Pump(b, a);
                // Лише кажемо телефону, що це все: повне закриття могло б обірвати ще не прочитане.
                try { phone.Client.Shutdown(SocketShutdown.Send); }
                catch (SocketException) { }
                catch (ObjectDisposedException) { }
            });
            back.Start();
            Pump(a, b);
            telegram.Close();
            back.Join();
        }

        static void Pump(NetworkStream from, NetworkStream to)
        {
            byte[] data = new byte[16384];
            try
            {
                int n;
                while ((n = from.Read(data, 0, data.Length)) > 0) to.Write(data, 0, n);
            }
            catch (IOException) { }
            catch (ObjectDisposedException) { }
        }

        public static void Close(TcpClient telegram)
        {
            lock (open) open.Remove(telegram);
            telegram.Close();
        }

        // Закриваємо все ще до сну, щоб бот одразу перейшов на Wi-Fi, а не чекав на ПК, який мовчить.
        public static void Sleep(bool now)
        {
            lock (open)
            {
                asleep = now;
                if (now) foreach (TcpClient c in open) c.Close();
            }
        }
    }

    // Невидиме вікно, якому Windows каже про під'єднані пристрої та пробудження.
    class DeviceWindow : NativeWindow
    {
        public DeviceWindow()
        {
            CreateParams p = new CreateParams();
            p.Caption = "PcBot";
            CreateHandle(p);
        }

        protected override void WndProc(ref Message m)
        {
            int power = m.Msg == 0x218 ? (int)m.WParam : 0; // 4: засинаємо, 0x12: прокинулись
            if (power == 4) Tunnel.Sleep(true);
            if (power == 0x12) Tunnel.Sleep(false);
            if (m.Msg == 0x219 || power == 0x12) Usb.DevicesChanged();
            base.WndProc(ref m);
        }
    }

    // Крок «дочекатися, поки програма закриється».
    static class GameWatch
    {
        const uint Synchronize = 0x00100000;
        [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
        [DllImport("kernel32.dll")] static extern uint WaitForSingleObject(IntPtr h, uint ms);
        [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);

        static readonly Dictionary<string, int> latest = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        static int counter;
        public static int StartMinutes = 15, StartPause = 3000;

        public static void Then(string process, string title, object[] rest)
        {
            if (process.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) process = process.Substring(0, process.Length - 4);
            int mine;
            lock (latest) latest[process] = mine = ++counter;
            Program.NewThread(delegate
            {
                try { Watch(process, title, rest, mine); }
                catch (Exception e)
                {
                    Program.Log("очікування " + process + ": " + e);
                    Phone.Say("⚠️ «" + title + "»: " + e.Message);
                }
            }).Start();
        }

        // Повторний запуск того самого сценарію замінює попереднє очікування.
        static bool Replaced(string process, int mine) { lock (latest) return latest[process] != mine; }

        static void Watch(string process, string title, object[] rest, int mine)
        {
            // Лише до старту гри заглядаємо раз на кілька секунд, далі потік просто спить.
            Stopwatch clock = Stopwatch.StartNew();
            int pid;
            while ((pid = Find(process)) == 0)
            {
                if (Replaced(process, mine)) return;
                if (clock.Elapsed.TotalMinutes > StartMinutes)
                {
                    Phone.Say("«" + title + "»: " + process + " так і не запустилась, тож решту кроків я не виконав.");
                    return;
                }
                Thread.Sleep(StartPause);
            }
            clock.Restart();
            while (pid != 0)
            {
                WaitExit(pid);
                Thread.Sleep(StartPause); // деякі програми під час старту перезапускають себе
                pid = Find(process);
            }
            if (Replaced(process, mine)) return;

            Reply r = Program.RunSteps(title, rest);
            Phone.Say("🏁 " + process.ToUpperInvariant() + " закрито. Минуло " + Duration(clock.Elapsed) + ".");
            if (r.After != null) { Thread.Sleep(2000); r.After(); }
        }

        static int Find(string process)
        {
            int session = Process.GetCurrentProcess().SessionId, pid = 0;
            foreach (Process p in Process.GetProcessesByName(process))
                using (p) if (p.SessionId == session) pid = p.Id;
            return pid;
        }

        // Просимо в системи лише право дочекатися завершення: до самої гри доступу немає.
        static void WaitExit(int pid)
        {
            IntPtr h = OpenProcess(Synchronize, false, pid);
            if (h != IntPtr.Zero)
            {
                WaitForSingleObject(h, 0xFFFFFFFF);
                CloseHandle(h);
                return;
            }
            Program.Log("немає права чекати на процес " + pid + ", перевіряю раз на 20 с");
            while (true)
            {
                try { using (Process.GetProcessById(pid)) { } }
                catch (ArgumentException) { return; }
                Thread.Sleep(20000);
            }
        }

        public static string Duration(TimeSpan t)
        {
            int m = (int)Math.Round(t.TotalMinutes);
            return m < 60 ? m + " хв" : m / 60 + " год " + m % 60 + " хв";
        }
    }

    static class Files
    {
        const long MaxSend = 45L * 1024 * 1024; // Telegram приймає від ботів до 50 МБ
        static readonly string[] Skip = { ".lnk", ".url", ".ini", ".tmp", ".crdownload", ".part" };

        [DllImport("shell32.dll")] static extern int SHGetKnownFolderPath(ref Guid id, uint flags, IntPtr token, out IntPtr path);

        static string Downloads()
        {
            Guid id = new Guid("374DE290-123F-4565-9164-39C4925E467B");
            IntPtr p;
            if (SHGetKnownFolderPath(ref id, 0, IntPtr.Zero, out p) != 0)
                return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
            try { return Marshal.PtrToStringUni(p); }
            finally { Marshal.FreeCoTaskMem(p); }
        }

        public static string[] Roots; // лише звідси телефон може щось забрати

        static string[] AllRoots()
        {
            return Roots ?? new[] { Downloads(), Environment.GetFolderPath(Environment.SpecialFolder.Desktop),
                Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), Environment.GetFolderPath(Environment.SpecialFolder.MyVideos) };
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode, Pack = 4)]
        struct FindData
        {
            public uint Attributes;
            public long Created, Read, Written;
            public uint SizeHigh, SizeLow, Tag, Reserved;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string Name;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 14)] public string Short;
        }
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern IntPtr FindFirstFile(string path, out FindData data);
        [DllImport("kernel32.dll")] static extern bool FindClose(IntPtr h);

        // Посилання (junction, symlink) може вести куди завгодно. А от файли й папки OneDrive мають таку саму
        // позначку ReparsePoint, хоч нікуди не ведуть, тому дивимося на її вид.
        static bool IsLink(string path)
        {
            try { if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0) return false; }
            catch (IOException) { return false; } // такого немає, про це скажуть далі
            catch (UnauthorizedAccessException) { return true; }
            FindData d;
            IntPtr h = FindFirstFile(path.TrimEnd('\\'), out d);
            if (h == new IntPtr(-1)) return true;
            FindClose(h);
            return (d.Tag & 0x20000000) != 0;
        }

        // Стандартної папки може не бути (тоді Windows повертає порожній шлях).
        static IEnumerable<string> RealRoots()
        {
            return AllRoots().Where(r => !string.IsNullOrWhiteSpace(r)).Select(r => Path.GetFullPath(r).TrimEnd('\\'));
        }

        public static bool Allowed(string path)
        {
            string full = Path.GetFullPath(path).TrimEnd('\\');
            foreach (string root in RealRoots())
            {
                if (!(full + "\\").StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase)) continue;
                string at = full;
                while (at != null && at.Length > root.Length && !IsLink(at)) at = Path.GetDirectoryName(at);
                if (at == null || at.Length <= root.Length) return true;
            }
            return false;
        }

        public static string Known(string key)
        {
            int i = Array.IndexOf(new[] { "downloads", "desktop", "pictures", "videos" }, key);
            if (i >= 0)
            {
                string known = AllRoots()[Math.Min(i, AllRoots().Length - 1)];
                if (string.IsNullOrWhiteSpace(known)) throw new UserError("на цьому ПК немає такої папки");
                return known;
            }
            return key == "documents" ? Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments) : null;
        }

        static readonly HashSet<string> Plain = new HashSet<string>((".jpg .jpeg .png .gif .webp .bmp .heic .tif .tiff .psd "
            + ".mp4 .mkv .avi .mov .webm .m4v .wmv .mp3 .wav .ogg .oga .opus .flac .m4a .aac "
            + ".pdf .txt .md .csv .log .json .xml .rtf .doc .docx .xls .xlsx .ppt .pptx .odt .ods .odp .epub .fb2 .djvu .zip .rar .7z .dem").Split(' '));

        // Усе, що може щось запустити (програми, скрипти, ярлики, невідоме), відкриваємо лише після PIN.
        public static bool Risky(string path) { return !Plain.Contains(Path.GetExtension(path).ToLowerInvariant()); }

        static string Inbox { get { return Path.Combine(AllRoots()[0], "PcBot"); } }

        public static string CleanName(string name)
        {
            foreach (char c in Path.GetInvalidFileNameChars()) name = (name ?? "").Replace(c, '_');
            name = name.Trim(' ', '.');
            string stem = Path.GetFileNameWithoutExtension(name), ext = Path.GetExtension(name);
            if (stem.Length == 0) stem = "файл";
            if (stem.Length > 100) stem = stem.Substring(0, 100);
            if (ext.Length > 15) ext = "";
            if (System.Text.RegularExpressions.Regex.IsMatch(stem, @"^(con|prn|aux|nul|com\d|lpt\d)(\.|$)",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase)) stem = "_" + stem;
            return stem + ext;
        }

        static readonly object putting = new object();

        public static Reply Put(string name, byte[] data)
        {
            Directory.CreateDirectory(Inbox);
            name = CleanName(name);
            string path = Path.Combine(Inbox, name);
            lock (putting) // фото з альбому приходять одночасно й з однаковою назвою
            {
                for (int i = 2; File.Exists(path); i++)
                    path = Path.Combine(Inbox, Path.GetFileNameWithoutExtension(name) + " (" + i + ")" + Path.GetExtension(name));
                using (FileStream f = new FileStream(path, FileMode.CreateNew)) f.Write(data, 0, data.Length);
            }
            return new Reply().Set("name", Path.GetFileName(path));
        }

        public static Reply OpenSaved(string name, bool pin)
        {
            string path = Path.Combine(Inbox, Path.GetFileName(name ?? "")); // лише назва, без папок
            if (!File.Exists(path)) throw new UserError("цього файлу вже немає");
            if (pin) Program.RequireShell();
            else if (Risky(path)) return new Reply().Set("need_pin", true);
            Program.Launch(path, null, false);
            return new Reply();
        }

        public static Reply OpenUrl(string url)
        {
            Uri u;
            if (!Uri.TryCreate(url, UriKind.Absolute, out u) || (u.Scheme != "http" && u.Scheme != "https"))
                throw new UserError("це не схоже на посилання");
            Program.Launch(u.AbsoluteUri, null, false);
            return new Reply();
        }

        // Пошук усюди: телефон просить його лише після PIN. Папку Windows і приховані пропускаємо.
        static string[] Drives()
        {
            return DriveInfo.GetDrives().Where(d => d.DriveType == DriveType.Fixed && d.IsReady).Select(d => d.RootDirectory.FullName).ToArray();
        }

        public static Reply Find(string query, bool everywhere)
        {
            if (everywhere) Program.RequireShell();
            int depth = everywhere ? 12 : 3, limit = everywhere ? 20000 : 5000;
            string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            string[] words = (query ?? "").ToLowerInvariant().Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            List<FileInfo> found = new List<FileInfo>();
            Stopwatch clock = Stopwatch.StartNew();
            Queue<KeyValuePair<string, int>> dirs = new Queue<KeyValuePair<string, int>>();
            foreach (string root in everywhere ? Drives() : RealRoots()) if (Directory.Exists(root)) dirs.Enqueue(new KeyValuePair<string, int>(root, 0));
            while (dirs.Count > 0 && clock.ElapsedMilliseconds < limit)
            {
                KeyValuePair<string, int> d = dirs.Dequeue();
                try
                {
                    foreach (FileSystemInfo i in new DirectoryInfo(d.Key).EnumerateFileSystemInfos())
                    {
                        if ((i.Attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0) continue;
                        if ((i.Attributes & FileAttributes.ReparsePoint) != 0 && IsLink(i.FullName)) continue;
                        FileInfo f = i as FileInfo;
                        if (f == null) { if (d.Value < depth && !i.FullName.Equals(windows, StringComparison.OrdinalIgnoreCase)) dirs.Enqueue(new KeyValuePair<string, int>(i.FullName, d.Value + 1)); continue; }
                        string low = f.Name.ToLowerInvariant();
                        if ((!everywhere && Skip.Contains(f.Extension.ToLowerInvariant())) || !words.All(w => low.Contains(w))) continue;
                        found.Add(f);
                    }
                }
                catch (UnauthorizedAccessException) { }
                catch (IOException) { }
            }
            List<object> list = new List<object>();
            foreach (FileInfo f in found.OrderByDescending(f => f.LastWriteTimeUtc).Take(8))
            {
                Dictionary<string, object> o = new Dictionary<string, object>();
                o["path"] = f.FullName;
                o["name"] = f.Name;
                o["size"] = f.Length;
                list.Add(o);
            }
            return new Reply().Set("files", list).Set("total", found.Count).Set("partial", dirs.Count > 0);
        }

        public static Reply Get(string path, bool everywhere)
        {
            if (everywhere) Program.RequireShell();
            string full = Path.GetFullPath(path ?? "");
            if (!everywhere && !Allowed(full))
                throw new UserError("цей файл не з дозволених папок");
            FileInfo f = new FileInfo(full);
            if (!f.Exists) throw new UserError("цього файлу вже немає");
            if (f.Length > MaxSend) throw new UserError("файл завеликий: Telegram приймає від ботів до 50 МБ");
            Reply r = new Reply().Set("name", f.Name);
            // Файл може бути відкритий в іншій програмі, читати його це не заважає.
            using (FileStream s = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (MemoryStream all = new MemoryStream())
            {
                s.CopyTo(all);
                r.Blob = all.ToArray();
            }
            return r;
        }
    }

    static class Sound
    {
        static readonly object one = new object();

        static Reply Ready()
        {
            try { return new Reply().Set("muted", Audio.GetMute() || Audio.GetLevel() == 0); }
            catch (Exception) { throw new UserError("на ПК немає пристрою звуку"); }
        }

        // Програє голосове. Відповідь іде одразу, звук після неї.
        public static Reply Play(string ext, byte[] data)
        {
            if (!new[] { "ogg", "wav", "mp3", "m4a" }.Contains(ext)) throw new UserError("такий звук програти не вмію");
            Reply r = Ready();
            r.After = delegate
            {
                string file = Path.Combine(Program.dir, "sound-" + Program.RandomHex(4) + "." + ext);
                File.WriteAllBytes(file, data);
                try { lock (one) PlayFile(file); }
                finally { File.Delete(file); }
            };
            return r;
        }

        static string VoiceDir { get { return Path.Combine(Program.dir, "voice"); } }

        // Після збою чи вимкнення посеред звуку міг лишитися тимчасовий файл.
        public static void CleanUp()
        {
            foreach (string d in new[] { Program.dir, VoiceDir }.Where(Directory.Exists))
                foreach (string file in Directory.GetFiles(d, "sound-*")) File.Delete(file);
        }

        static string Voice()
        {
            if (!File.Exists(Path.Combine(VoiceDir, @"piper\piper.exe"))) return null;
            return Directory.GetFiles(VoiceDir, "*.onnx").FirstOrDefault();
        }

        public static Reply Say(string text)
        {
            text = System.Text.RegularExpressions.Regex.Replace(text ?? "", @"\s+", " ").Trim();
            if (text.Length == 0) throw new UserError("порожній текст");
            if (text.Length > 500) text = text.Substring(0, 500);
            string voice = Voice();
            if (voice == null) throw new UserError("на ПК не встановлено голос");
            Reply r = Ready();
            r.After = delegate
            {
                string file = Path.Combine(VoiceDir, "sound-" + Program.RandomHex(4) + ".wav");
                try
                {
                    lock (one)
                    {
                        Synthesize(voice, text, file);
                        PlayFile(file);
                    }
                }
                finally { File.Delete(file); }
            };
            return r;
        }

        // Озвучування працює 1–3 секунди й завершується. Найнижчий пріоритет: грі процесор дістається першій.
        // До ядер не прив'язуємо: перевірено, що так кадри страждають більше.
        static void Synthesize(string voice, string text, string file)
        {
            // Piper не розуміє кирилиці в шляхах (а вона буває в імені користувача), тому даємо йому відносні.
            ProcessStartInfo i = new ProcessStartInfo(Path.Combine(VoiceDir, @"piper\piper.exe"),
                "--quiet --sentence_silence 0.25 --espeak_data piper/espeak-ng-data --model \"" + Path.GetFileName(voice)
                + "\" --output_file \"" + Path.GetFileName(file) + "\"");
            i.WorkingDirectory = VoiceDir;
            i.UseShellExecute = false;
            i.CreateNoWindow = true;
            i.RedirectStandardInput = true;
            using (Process p = Process.Start(i))
            {
                try { p.PriorityClass = ProcessPriorityClass.Idle; }
                catch (InvalidOperationException) { }
                catch (System.ComponentModel.Win32Exception) { }
                byte[] line = Encoding.UTF8.GetBytes(text + "\n"); // текст іде не параметром, тож нічого не ввімкне
                p.StandardInput.BaseStream.Write(line, 0, line.Length);
                p.StandardInput.Close();
                if (!p.WaitForExit(120000)) { p.Kill(); throw new UserError("озвучування зависло"); }
                if (p.ExitCode != 0 || !File.Exists(file)) throw new UserError("озвучування не спрацювало, код " + p.ExitCode);
            }
        }

        static void PlayFile(string file)
        {
            using (ManualResetEvent done = new ManualResetEvent(false))
            using (MediaPlayer m = new MediaPlayer())
            {
                string error = null;
                m.CommandManager.IsEnabled = false; // не чіпаємо кнопки музики на клавіатурі
                if (Program.dry) m.Volume = 0;
                m.MediaEnded += delegate { done.Set(); };
                m.MediaFailed += delegate(MediaPlayer s, MediaPlayerFailedEventArgs e) { error = e.Error.ToString(); done.Set(); };
                using (MediaSource source = MediaSource.CreateFromUri(new Uri(file)))
                {
                    m.Source = source;
                    m.Play();
                    done.WaitOne(TimeSpan.FromMinutes(5));
                    m.Source = null;
                }
                Program.Log(error == null ? "звук програно" : "звук не програвся: " + error);
            }
        }
    }

    // Великий напис поверх екрана на кілька секунд. Не забирає фокус і пропускає кліки крізь себе.
    class Banner : Form
    {
        [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr h, out Rect r);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr h, StringBuilder s, int max);
        [StructLayout(LayoutKind.Sequential)] struct Rect { public int Left, Top, Right, Bottom; }

        public Banner(string text, Rectangle screen)
        {
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = false;
            TopMost = true;
            BackColor = Color.FromArgb(18, 18, 24);
            Opacity = 0.92;
            int h = screen.Height / 3;
            Bounds = new Rectangle(screen.Left, screen.Top + h, screen.Width, h);
            Label l = new Label();
            l.Text = text;
            l.Dock = DockStyle.Fill;
            l.TextAlign = ContentAlignment.MiddleCenter;
            l.ForeColor = Color.White;
            l.UseMnemonic = false;
            l.Padding = new Padding(h / 10);
            l.Font = Fit(text, new Size(screen.Width - h / 5, h - h / 5));
            Controls.Add(l);
        }

        static Font Fit(string text, Size box)
        {
            for (int px = box.Height / 2; ; px = px * 9 / 10)
            {
                Font f = new Font("Segoe UI", px, FontStyle.Bold, GraphicsUnit.Pixel);
                Size s = TextRenderer.MeasureText(text, f, new Size(box.Width, int.MaxValue), TextFormatFlags.WordBreak);
                if (px <= 18 || (s.Height <= box.Height && s.Width <= box.Width)) return f;
                f.Dispose();
            }
        }

        protected override bool ShowWithoutActivation { get { return true; } }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams p = base.CreateParams;
                p.ExStyle |= 0x08000000 | 0x80 | 0x8 | 0x20; // без фокусу, без Alt+Tab, поверх, крізь кліки
                return p;
            }
        }

        // Якщо на одному моніторі гра на весь екран, показуємо на іншому, щоб не смикнути її.
        static List<Rectangle> Targets()
        {
            List<Rectangle> all = Screen.AllScreens.Select(s => s.Bounds).ToList();
            Rect r;
            StringBuilder cls = new StringBuilder(64);
            IntPtr front = GetForegroundWindow();
            if (all.Count < 2 || !GetWindowRect(front, out r)) return all;
            GetClassName(front, cls, cls.Capacity);
            if (cls.ToString() == "Progman" || cls.ToString() == "WorkerW") return all;
            Rectangle w = Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom);
            List<Rectangle> free = all.Where(s => !w.Contains(s)).ToList();
            return free.Count > 0 ? free : all;
        }

        public static bool FullscreenInFront()
        {
            Rect r;
            StringBuilder cls = new StringBuilder(64);
            IntPtr front = GetForegroundWindow();
            if (!GetWindowRect(front, out r)) return false;
            GetClassName(front, cls, cls.Capacity);
            Rectangle w = Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom);
            return cls.ToString() != "Progman" && cls.ToString() != "WorkerW" && Screen.AllScreens.Any(s => w.Contains(s.Bounds));
        }

        public static Reply Display(string text)
        {
            text = (text ?? "").Trim();
            if (text.Length == 0) throw new UserError("порожній текст");
            if (text.Length > 300) text = text.Substring(0, 300) + "…";
            if (Native.IsLocked()) throw new UserError("екран заблоковано, напис ніхто не побачить");
            if (Program.dry) { Program.Log("[тест] напис " + text); return new Reply(); }
            int ms = Math.Max(6000, Math.Min(20000, text.Length * 110));
            Program.ui.BeginInvoke((Action)delegate
            {
                foreach (Rectangle s in Targets())
                {
                    Banner b = new Banner(text, s);
                    System.Windows.Forms.Timer t = new System.Windows.Forms.Timer();
                    t.Interval = ms;
                    t.Tick += delegate { t.Dispose(); b.Close(); };
                    b.Show();
                    t.Start();
                }
            });
            return new Reply();
        }
    }

    // Рахунок матчів прибрано. Один раз видаляємо файл, який PcBot колись поклав у папку CS2.
    static class OldGsi
    {
        public static void Remove()
        {
            Dictionary<string, object> c = Program.ReadConfig();
            if (!c.ContainsKey("gsi") && !c.ContainsKey("gsi_token")) return;
            string fixedDir = Program.Str(c, "gsi_dir");
            IEnumerable<string> dirs = fixedDir != null ? new[] { fixedDir } : Program.dry ? new string[0]
                : Apps.SteamLibraries().Select(lib => Path.Combine(lib, @"steamapps\common\Counter-Strike Global Offensive\game\csgo\cfg"));
            foreach (string d in dirs)
            {
                string file = Path.Combine(d, "gamestate_integration_pcbot.cfg");
                if (!File.Exists(file)) continue;
                File.Delete(file);
                Program.Log("прибрано " + file);
            }
            foreach (string key in new[] { "gsi", "gsi_token", "gsi_port" }) c.Remove(key);
            Program.WriteConfig(c);
        }
    }
}
