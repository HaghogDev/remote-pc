// PcBot: приймає підписані команди від телефона в домашній мережі й виконує їх на ПК.
// Збирається вбудованим у Windows компілятором (C# 5), тож нічого встановлювати не треба.
//
// У простої програма не робить нічого: один потік спить на AcceptTcpClient, другий на
// черзі повідомлень значка в треї. Таймерів, опитувань, хуків і оверлеїв немає.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;

[assembly: AssemblyTitle("PcBot")]
[assembly: AssemblyProduct("PcBot")]
[assembly: AssemblyDescription("Керування ПК з Telegram через домашній телефон")]
[assembly: AssemblyVersion("1.0.0.0")]

namespace PcBot
{
    class UserError : Exception
    {
        public UserError(string message) : base(message) { }
    }

    class Reply
    {
        public Dictionary<string, object> Data = new Dictionary<string, object>();
        public byte[] Blob = new byte[0];
        public Action After; // виконується вже після того, як відповідь пішла на телефон
        public TcpClient Telegram; // з'єднання, яке після відповіді передаємо телефону

        public Reply Set(string key, object value) { Data[key] = value; return this; }
    }

    static class Program
    {
        const int MaxRequest = 64 * 1024;
        const int MaxUpload = 25 * 1024 * 1024;
        const int PowerDelaySeconds = 30;

        internal static string dir;
        internal static bool dry;
        static byte[] secret;
        static bool allowShell, signIn;
        internal static int port;
        internal static int phonePort;
        internal static Control ui; // через нього потоки просять показати вікно
        static readonly object logLock = new object();
        static readonly SemaphoreSlim slots = new SemaphoreSlim(16);

        [STAThread]
        static int Main(string[] argv)
        {
            if (Unlock.Handle(argv)) return 0;
            dir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
            string bind = "0.0.0.0";
            for (int i = 0; i < argv.Length; i++)
            {
                if (argv[i] == "--dry-run") dry = true;
                else if (argv[i] == "--bind" && i + 1 < argv.Length) bind = argv[++i];
                else if (argv[i] == "--dir" && i + 1 < argv.Length) dir = argv[++i];
            }

            Native.MakeDpiAware();
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            bool first;
            using (new Mutex(true, dry ? "Local\\PcBotTest" + dir.GetHashCode() : "Local\\PcBot", out first))
            {
                if (!first) return 0;
                TcpListener listener;
                try
                {
                    LoadConfig();
                    listener = new TcpListener(IPAddress.Parse(bind), port);
                    listener.ExclusiveAddressUse = true;
                    listener.Start(16);
                }
                catch (Exception e)
                {
                    Log("не запустився: " + e.Message);
                    if (!dry) MessageBox.Show("PcBot не запустився:\n" + e.Message, "PcBot");
                    return 1;
                }

                Log("запущено, порт " + port + (dry ? " (тестовий режим)" : ""));
                ui = new Control();
                IntPtr handle = ui.Handle; // вікно-адресат створюється саме в цьому потоці
                NewThread(delegate { AcceptLoop(listener); }).Start();
                DeviceWindow devices = new DeviceWindow();
                try { OldGsi.Remove(); Sound.CleanUp(); }
                catch (Exception e) { Log("прибирання: " + e.Message); }
                try { Tunnel.Start(ReadConfig()); Usb.Start(ReadConfig()); }
                catch (UserError e) { Log("кабель: " + e.Message); }

                using (NotifyIcon tray = MakeTray())
                {
                    Application.Run();
                    tray.Visible = false;
                    devices.DestroyHandle();
                }
                Log("зупинено");
                return 0;
            }
        }

        // Знижуємо пріоритет потоків, а не процесу: низький пріоритет процесу
        // успадкували б запущені звідси ігри.
        internal static Thread NewThread(ThreadStart body)
        {
            Thread t = new Thread(body);
            t.IsBackground = true;
            t.Priority = ThreadPriority.BelowNormal;
            return t;
        }

        internal static Dictionary<string, object> ReadConfig()
        {
            Dictionary<string, object> c = ReadJson(Path.Combine(dir, "config.json")) as Dictionary<string, object>;
            if (c == null) throw new UserError("config.json має неправильний формат");
            return c;
        }

        internal static void WriteConfig(Dictionary<string, object> c)
        {
            string path = Path.Combine(dir, "config.json"), tmp = path + ".tmp";
            File.WriteAllText(tmp, Json.Pretty(c, 0) + "\r\n", new UTF8Encoding(false));
            File.Replace(tmp, path, null);
        }

        // Усе, що телефон дозволяє лише після PIN, вимикається одним allow_shell.
        internal static void RequireShell()
        {
            if (!allowShell) throw new UserError("дії під PIN вимкнено в config.json на ПК (allow_shell)");
        }

        static void LoadConfig()
        {
            Dictionary<string, object> c = ReadConfig();
            string s = Str(c, "secret");
            if (s == null || s.Length < 32) throw new UserError("у config.json немає ключа secret");
            secret = Encoding.ASCII.GetBytes(s);
            port = Num(c, "port", 8770);
            phonePort = Num(c, "phone_port", 8770);
            Exceptions.Load(c);
            List<string> roots = Strings(c, "file_roots"); // свої папки для «дай файл» замість звичайних
            if (roots.Count > 0) Files.Roots = roots.ToArray();
            allowShell = c.ContainsKey("allow_shell") && c["allow_shell"] is bool && (bool)c["allow_shell"];
            signIn = !c.ContainsKey("sign_in_after_shutdown") || Flag(c, "sign_in_after_shutdown");
        }

        // ---------------------------------------------------------------- трей

        static NotifyIcon MakeTray()
        {
            Bitmap bmp = new Bitmap(32, 32);
            using (Graphics g = Graphics.FromImage(bmp))
            using (Brush back = new SolidBrush(Color.FromArgb(34, 158, 217)))
            using (Pen pen = new Pen(Color.White, 4))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.FillEllipse(back, 0, 0, 31, 31);
                g.DrawArc(pen, 9, 9, 14, 14, -50, 280);
                g.DrawLine(pen, 16, 6, 16, 15);
            }
            ContextMenuStrip menu = new ContextMenuStrip();
            ToolStripItem head = menu.Items.Add("PcBot працює, порт " + port);
            head.Enabled = false;
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Мої команди", null, delegate { OpenEditor(); });
            menu.Items.Add("Винятки", null, delegate { ExceptionsForm.Open(); });
            menu.Items.Add("Розблокування з телефона", null, delegate { Unlock.OpenSetup(); });
            menu.Items.Add("Журнал", null, delegate { OpenInNotepad("log.txt"); });
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Вийти", null, delegate { Application.Exit(); });

            NotifyIcon tray = new NotifyIcon();
            tray.Icon = Icon.FromHandle(bmp.GetHicon());
            tray.Text = "PcBot: керування з Telegram";
            tray.ContextMenuStrip = menu;
            tray.DoubleClick += delegate { OpenEditor(); };
            tray.Visible = !dry;
            return tray;
        }

        static void OpenEditor() { EditorForm.Open(Path.Combine(dir, "commands.json")); }

        internal static void OpenInNotepad(string file)
        {
            try { Process.Start("notepad.exe", "\"" + Path.Combine(dir, file) + "\""); }
            catch (Exception e) { Log("блокнот: " + e.Message); }
        }

        // -------------------------------------------------------------- мережа

        static void AcceptLoop(TcpListener listener)
        {
            while (true)
            {
                TcpClient client;
                try { client = listener.AcceptTcpClient(); }
                catch (SocketException e)
                {
                    Log("мережа: " + e.Message);
                    Thread.Sleep(2000);
                    continue;
                }
                if (!slots.Wait(0)) { client.Close(); continue; }
                NewThread(delegate
                {
                    Action after = null;
                    try { after = Serve(client); }
                    catch (IOException) { }      // телефон від'єднався
                    catch (SocketException) { }
                    catch (Exception e) { Log("помилка: " + e); }
                    finally { client.Close(); slots.Release(); }
                    if (after == null) return;
                    // Звук чи сон тривають довго, тому місце для наступних запитів уже звільнено.
                    Thread.Sleep(700);
                    try { after(); }
                    catch (Exception e) { Log("помилка: " + e); }
                }).Start();
            }
        }

        // ПК дає одноразове число, телефон підписує ним запит спільним ключем.
        // Перехоплений запит повторити не вийде: наступне число буде іншим.
        // Повертає те, що треба зробити вже після відповіді.
        static Action Serve(TcpClient client)
        {
            client.NoDelay = true;
            client.ReceiveTimeout = 5000;
            client.SendTimeout = 20000;
            NetworkStream net = client.GetStream();

            string nonce = RandomHex(16);
            Send(net, Encoding.ASCII.GetBytes("PCBOT1 " + nonce + "\n"));

            BufferedStream input = new BufferedStream(net, 16384);
            string line = ReadLine(input);
            if (line == null) return null;
            int space = line.IndexOf(' ');
            string body = space > 0 ? line.Substring(space + 1) : "";
            if (space <= 0 || !SameText(line.Substring(0, space), Sign(Encoding.UTF8.GetBytes(nonce + "|Q|" + body))))
            {
                Log("відхилено запит без правильного ключа від " + client.Client.RemoteEndPoint);
                return null;
            }

            Reply reply;
            string cmd = "?";
            try
            {
                Dictionary<string, object> req = NewJson().DeserializeObject(body) as Dictionary<string, object>;
                if (req == null) throw new UserError("порожній запит");
                cmd = Str(req, "cmd") ?? "?";
                Phone.Remember(((IPEndPoint)client.Client.RemoteEndPoint).Address);
                byte[] blob = new byte[0];
                int size = Num(req, "size", 0);
                if (size < 0 || size > MaxUpload) throw new UserError("файл завеликий");
                if (size > 0)
                {
                    client.ReceiveTimeout = 20000;
                    blob = ReadExact(input, size);
                    using (SHA256 sha = SHA256.Create())
                        if (!SameText(Hex(sha.ComputeHash(blob)), Str(req, "sha256") ?? "")) throw new UserError("файл пошкодився в дорозі, надішли ще раз");
                }
                IPAddress from = ((IPEndPoint)client.Client.RemoteEndPoint).Address;
                reply = cmd == "telegram" ? new Reply { Telegram = Tunnel.Open(from) } : Handle(cmd, req, blob);
                reply.Set("ok", true);
            }
            catch (UserError e)
            {
                reply = new Reply().Set("ok", false).Set("error", e.Message);
            }
            catch (IOException e)
            {
                Log(cmd + ": " + e.Message);
                reply = new Reply().Set("ok", false).Set("error", e.Message);
            }
            catch (Exception e)
            {
                Log(cmd + ": " + e);
                reply = new Reply().Set("ok", false).Set("error", e.Message);
            }

            reply.Set("size", reply.Blob.Length);
            using (SHA256 sha = SHA256.Create()) reply.Set("sha256", Hex(sha.ComputeHash(reply.Blob)));
            string head = NewJson().Serialize(reply.Data);
            string sig = Sign(Encoding.UTF8.GetBytes(nonce + "|R|" + head));
            try
            {
                Send(net, Encoding.UTF8.GetBytes(sig + " " + head + "\n"));
                if (reply.Blob.Length > 0) Send(net, reply.Blob);
                if (reply.Telegram != null) Tunnel.Relay(client, reply.Telegram);
                else client.Client.Shutdown(SocketShutdown.Send);
            }
            finally { if (reply.Telegram != null) Tunnel.Close(reply.Telegram); }
            return reply.After;
        }

        // Частинами, бо SendTimeout діє на кожну окремо: великий файл повільним Wi-Fi іде довше за нього.
        internal static void Send(NetworkStream net, byte[] data)
        {
            for (int i = 0; i < data.Length; i += 65536) net.Write(data, i, Math.Min(65536, data.Length - i));
        }

        internal static string ReadLine(Stream input)
        {
            using (MemoryStream all = new MemoryStream())
            {
                while (all.Length <= MaxRequest)
                {
                    int b = input.ReadByte();
                    if (b < 0) return null;
                    if (b == '\n') return Encoding.UTF8.GetString(all.ToArray());
                    all.WriteByte((byte)b);
                }
            }
            return null;
        }

        internal static byte[] ReadExact(Stream input, int size)
        {
            byte[] data = new byte[size];
            for (int got = 0; got < size; )
            {
                int n = input.Read(data, got, size - got);
                if (n <= 0) throw new IOException("зв'язок обірвався");
                got += n;
            }
            return data;
        }

        internal static string Sign(byte[] data)
        {
            using (HMACSHA256 h = new HMACSHA256(secret)) return Hex(h.ComputeHash(data));
        }

        internal static bool SameText(string a, string b)
        {
            if (a.Length != b.Length) return false;
            int diff = 0;
            for (int i = 0; i < a.Length; i++) diff |= a[i] ^ b[i];
            return diff == 0;
        }

        internal static string RandomHex(int bytes)
        {
            byte[] b = new byte[bytes];
            using (RandomNumberGenerator r = RandomNumberGenerator.Create()) r.GetBytes(b);
            return Hex(b);
        }

        static string Hex(byte[] b) { return BitConverter.ToString(b).Replace("-", "").ToLowerInvariant(); }

        // ------------------------------------------------------------- команди

        static Reply Handle(string cmd, Dictionary<string, object> a, byte[] blob)
        {
            if (cmd != "ping" && cmd != "list") Log("команда: " + cmd + " " + (Str(a, "id") ?? Str(a, "command") ?? ""));
            Reply skip = Exceptions.Check(cmd, Flag(a, "exact") && Strings(a, "names").Count > 0);
            if (skip != null) return skip;
            switch (cmd)
            {
                case "ping": return new Reply().Set("host", Environment.MachineName);
                case "list": return new Reply().Set("commands", ListCommands());
                case "run": return RunCommand(Str(a, "id"));
                case "status": return Status();
                case "screenshot": return Screenshot(Num(a, "screen", 0));
                case "windows": return new Reply().Set("windows", Windows());
                case "close": return CloseOne(Num(a, "pid", 0), Str(a, "name"), Flag(a, "force"));
                case "close_names": return CloseNames(Strings(a, "names"), Flag(a, "force"));
                case "volume": return Volume(a);
                case "media": Media(Str(a, "key")); return new Reply();
                case "put_file": return Files.Put(Str(a, "name"), blob);
                case "open_saved": return Files.OpenSaved(Str(a, "name"), Flag(a, "pin"));
                case "explore": return Browse.Go(Str(a, "path"), Strings(a, "names"), Flag(a, "up"), Flag(a, "exact"), Flag(a, "pin"));
                case "explore_close": return Browse.Close();
                case "open_url": return Files.OpenUrl(Str(a, "url"));
                case "find_files": return Files.Find(Str(a, "query"), Flag(a, "everywhere"));
                case "get_file": return Files.Get(Str(a, "path"), Flag(a, "everywhere"));
                case "play": return Sound.Play(Str(a, "ext"), blob);
                case "say": return Sound.Say(Str(a, "text"));
                case "show": return Banner.Display(Str(a, "text"));
                case "shell": return Shell(Str(a, "command"));
                case "unlock": return Unlock.FromPhone();
                case "lock":
                case "sleep":
                case "shutdown":
                case "restart":
                case "abort": return Power(cmd);
            }
            throw new UserError("невідома команда " + cmd);
        }

        internal static Reply Power(string action)
        {
            if (action == "lock")
            {
                if (dry) { Log("[тест] lock"); return new Reply(); }
                if (!Native.LockWorkStation()) throw new UserError("Windows не дозволила заблокувати екран");
                return new Reply();
            }
            if (action == "sleep")
            {
                return new Reply { After = delegate
                {
                    if (dry) { Log("[тест] sleep"); return; }
                    if (!Application.SetSuspendState(PowerState.Suspend, false, false)) Log("сон: Windows відмовила");
                } };
            }
            // /g і /sg: під час наступного запуску Windows сама ввійде й одразу заблокує екран.
            // Без цього PcBot не запустився б, доки хтось не введе PIN.
            string how = action == "restart" ? (signIn ? "/g" : "/r") : (signIn ? "/sg" : "/s");
            string args = action == "abort" ? "/a" : how + " /t " + PowerDelaySeconds;
            if (dry) Log("[тест] shutdown.exe " + args);
            else
            {
                ProcessStartInfo i = new ProcessStartInfo(SystemExe("shutdown.exe"), args);
                i.UseShellExecute = false;
                i.CreateNoWindow = true;
                using (Process p = Process.Start(i))
                {
                    p.WaitForExit(5000);
                    if (p.HasExited && p.ExitCode == 1116) throw new UserError("немає чого скасовувати");
                    if (p.HasExited && p.ExitCode == 1190) throw new UserError("ПК уже вимикається або перезавантажується");
                    if (p.HasExited && p.ExitCode != 0) throw new UserError("Windows відмовила, код " + p.ExitCode);
                }
            }
            return new Reply().Set("delay", PowerDelaySeconds);
        }

        internal static List<Dictionary<string, object>> LoadCommands()
        {
            object raw;
            try { raw = ReadJson(Path.Combine(dir, "commands.json")); }
            catch (FileNotFoundException) { throw new UserError("немає файлу commands.json"); }
            catch (ArgumentException e) { throw new UserError("помилка в commands.json: " + e.Message); }
            catch (InvalidOperationException e) { throw new UserError("помилка в commands.json: " + e.Message); }
            object[] items = raw as object[];
            if (items == null) throw new UserError("commands.json має бути списком [ ... ]");
            List<Dictionary<string, object>> list = new List<Dictionary<string, object>>();
            foreach (object o in items)
            {
                Dictionary<string, object> c = o as Dictionary<string, object>;
                if (c == null || Str(c, "id") == null) throw new UserError("у commands.json є команда без id");
                list.Add(c);
            }
            return list;
        }

        static object ListCommands()
        {
            List<object> result = new List<object>();
            foreach (Dictionary<string, object> c in LoadCommands())
            {
                Dictionary<string, object> d = new Dictionary<string, object>();
                d["id"] = Str(c, "id");
                d["title"] = Str(c, "title") ?? Str(c, "id");
                d["words"] = Strings(c, "words");
                d["process"] = Strings(c, "process");
                result.Add(d);
            }
            return result;
        }

        static Reply RunCommand(string id)
        {
            foreach (Dictionary<string, object> c in LoadCommands())
                if (Str(c, "id") == id) return RunSteps(c);
            throw new UserError("немає команди " + id);
        }

        internal static Reply RunSteps(Dictionary<string, object> c)
        {
            string title = Str(c, "title") ?? Str(c, "id");
            object steps;
            if (!c.TryGetValue("steps", out steps) || !(steps is object[])) throw new UserError("у «" + title + "» немає кроків");
            return RunSteps(title, (object[])steps);
        }

        internal static Reply RunSteps(string title, object[] steps)
        {
            Reply reply = new Reply().Set("title", title);
            for (int i = 0; i < steps.Length; i++)
            {
                Dictionary<string, object> s = steps[i] as Dictionary<string, object>;
                if (s == null) throw new UserError("неправильний крок у «" + title + "»");
                if (Str(s, "wait_exit") != null)
                {
                    // Решту кроків виконає окремий потік, коли програма закриється.
                    object[] rest = new object[steps.Length - i - 1];
                    Array.Copy(steps, i + 1, rest, 0, rest.Length);
                    GameWatch.Then(Str(s, "wait_exit"), title, rest);
                    return reply.Set("waiting", Str(s, "wait_exit"));
                }
                Reply r = Step(s);
                if (r != null && r.After != null) reply.After = r.After;
            }
            return reply;
        }

        static Reply Step(Dictionary<string, object> s)
        {
            if (Str(s, "run") != null) Launch(Str(s, "run"), Str(s, "args"));
            else if (Str(s, "close") != null) CloseNames(new List<string> { Str(s, "close") }, false);
            else if (Str(s, "kill") != null) CloseNames(new List<string> { Str(s, "kill") }, true);
            else if (s.ContainsKey("wait")) Thread.Sleep(Math.Max(0, Math.Min(60, Num(s, "wait", 0))) * 1000);
            else if (s.ContainsKey("volume")) Audio.SetLevel(Num(s, "volume", 50), dry);
            else if (Str(s, "media") != null) Media(Str(s, "media"));
            else if (Str(s, "show") != null) Banner.Display(Str(s, "show"));
            else if (Str(s, "power") != null) return Power(Str(s, "power"));
            else throw new UserError("невідомий крок; можна run, close, kill, wait, wait_exit, volume, media, show, power");
            return null;
        }

        internal static void Launch(string target, string args, bool expand = true)
        {
            if (expand) target = Environment.ExpandEnvironmentVariables(target);
            args = Environment.ExpandEnvironmentVariables(args ?? "");
            if (dry) { Log("[тест] запуск " + target + " " + args); return; }
            ProcessStartInfo i = new ProcessStartInfo(target, args);
            i.UseShellExecute = true;
            if (Path.IsPathRooted(target) && File.Exists(target)) i.WorkingDirectory = Path.GetDirectoryName(target);
            try { using (Process.Start(i)) { } }
            catch (System.ComponentModel.Win32Exception e) { throw new UserError("не вдалося запустити " + target + ": " + e.Message); }
        }

        // --------------------------------------------------------------- вікна

        static object Windows()
        {
            List<object> list = new List<object>();
            int self = Process.GetCurrentProcess().Id;
            foreach (Process p in Process.GetProcesses())
            {
                using (p)
                {
                    try
                    {
                        if (p.Id == self || p.MainWindowHandle == IntPtr.Zero || p.MainWindowTitle.Length == 0) continue;
                        if (p.ProcessName == "TextInputHost") continue;
                        Dictionary<string, object> d = new Dictionary<string, object>();
                        d["pid"] = p.Id;
                        d["name"] = p.ProcessName;
                        d["title"] = p.MainWindowTitle;
                        list.Add(d);
                    }
                    catch (InvalidOperationException) { } // щойно закрився
                }
            }
            return list;
        }

        static Reply CloseOne(int pid, string name, bool force)
        {
            Process p;
            try { p = Process.GetProcessById(pid); }
            catch (ArgumentException) { return new Reply().Set("closed", 1).Set("left", 0); }
            using (p)
            {
                // номер процесу міг дістатися вже іншій програмі
                if (!string.Equals(p.ProcessName, name, StringComparison.OrdinalIgnoreCase))
                    throw new UserError("ця програма вже закрита");
                bool done = Close(new List<Process> { p }, force) == 1;
                return new Reply().Set("closed", done ? 1 : 0).Set("left", done ? 0 : 1);
            }
        }

        static Reply CloseNames(List<string> names, bool force)
        {
            int session = Process.GetCurrentProcess().SessionId;
            List<Process> found = new List<Process>();
            foreach (string raw in names)
            {
                string n = raw.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? raw.Substring(0, raw.Length - 4) : raw;
                foreach (Process p in Process.GetProcessesByName(n))
                {
                    if (p.SessionId == session) found.Add(p); else p.Dispose();
                }
            }
            int closed = Close(found, force);
            int left = found.Count - closed;
            foreach (Process p in found) p.Dispose();
            return new Reply().Set("closed", closed).Set("left", left);
        }

        // Процес Провідника малює ще й панель завдань: закриваємо його вікна, а сам він має жити.
        static bool IsShell(Process p) { return p.ProcessName.Equals("explorer", StringComparison.OrdinalIgnoreCase); }

        static int Close(List<Process> list, bool force)
        {
            if (dry) { Log("[тест] закрити " + list.Count + (force ? " примусово" : "")); return list.Count; }
            HashSet<int> ask = new HashSet<int>();
            foreach (Process p in list)
            {
                try { if (force && !IsShell(p)) p.Kill(); else ask.Add(p.Id); }
                catch (InvalidOperationException) { }
                catch (System.ComponentModel.Win32Exception e) { Log("закрити: " + e.Message); }
            }
            if (ask.Count > 0) Native.CloseWindows(ask);
            int closed = 0;
            Stopwatch clock = Stopwatch.StartNew();
            foreach (Process p in list)
            {
                if (IsShell(p)) { closed++; continue; }
                try { if (p.WaitForExit((int)Math.Max(0, 5000 - clock.ElapsedMilliseconds))) closed++; }
                catch (System.ComponentModel.Win32Exception) { }
            }
            return closed;
        }

        // ------------------------------------------------------- стан і екрани

        static Reply Status()
        {
            Native.MEMORYSTATUSEX m = new Native.MEMORYSTATUSEX();
            m.dwLength = (uint)Marshal.SizeOf(typeof(Native.MEMORYSTATUSEX));
            Native.GlobalMemoryStatusEx(ref m);
            DriveInfo disk = new DriveInfo(Path.GetPathRoot(Environment.SystemDirectory));
            Reply r = new Reply();
            r.Set("host", Environment.MachineName);
            r.Set("uptime", (long)(Native.GetTickCount64() / 1000));
            r.Set("cpu", Native.CpuPercent(400));
            r.Set("ram_used", (long)(m.ullTotalPhys - m.ullAvailPhys));
            r.Set("ram_total", (long)m.ullTotalPhys);
            r.Set("disk_free", disk.AvailableFreeSpace);
            r.Set("disk_total", disk.TotalSize);
            r.Set("locked", Native.IsLocked());
            r.Set("active", Native.ActiveTitle());
            try { r.Set("volume", Audio.GetLevel()).Set("muted", Audio.GetMute()); }
            catch (Exception) { r.Set("volume", null); } // немає пристрою звуку
            return r;
        }

        static Reply Screenshot(int index)
        {
            if (Native.IsLocked()) throw new UserError("екран заблоковано, скриншот зробити не можна");
            Screen[] all = Screen.AllScreens;
            if (index == -1) index = Array.IndexOf(all, all.First(s => s.Equals(Screen.FromHandle(Native.Front())))); // де активне вікно
            if (index < 0 || index >= all.Length) throw new UserError("немає такого монітора");
            Rectangle b = all[index].Bounds;
            using (Bitmap bmp = new Bitmap(b.Width, b.Height, PixelFormat.Format24bppRgb))
            {
                using (Graphics g = Graphics.FromImage(bmp)) g.CopyFromScreen(b.Location, Point.Empty, b.Size);
                Reply r = new Reply().Set("screens", all.Length);
                r.Blob = Jpeg(bmp);
                return r;
            }
        }

        internal static byte[] Jpeg(Bitmap bmp)
        {
            using (MemoryStream ms = new MemoryStream())
            using (EncoderParameters ep = new EncoderParameters(1))
            {
                ep.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, 85L);
                bmp.Save(ms, JpegCodec(), ep);
                return ms.ToArray();
            }
        }

        static ImageCodecInfo JpegCodec()
        {
            foreach (ImageCodecInfo c in ImageCodecInfo.GetImageEncoders())
                if (c.FormatID == ImageFormat.Jpeg.Guid) return c;
            throw new UserError("немає кодека JPEG");
        }

        // ---------------------------------------------------------------- звук

        static Reply Volume(Dictionary<string, object> a)
        {
            if (a.ContainsKey("level")) Audio.SetLevel(Num(a, "level", 50), dry);
            else if (a.ContainsKey("change")) Audio.SetLevel(Audio.GetLevel() + Num(a, "change", 0), dry);
            string mute = Str(a, "mute");
            if (mute != null) Audio.SetMute(mute == "toggle" ? !Audio.GetMute() : mute == "on", dry);
            return new Reply().Set("volume", Audio.GetLevel()).Set("muted", Audio.GetMute());
        }

        static void Media(string key)
        {
            byte vk;
            switch (key)
            {
                case "next": vk = 0xB0; break;
                case "prev": vk = 0xB1; break;
                case "playpause": vk = 0xB3; break;
                default: throw new UserError("media буває next, prev або playpause");
            }
            if (dry) { Log("[тест] media " + key); return; }
            Native.keybd_event(vk, 0, 1, UIntPtr.Zero);
            Native.keybd_event(vk, 0, 1 | 2, UIntPtr.Zero);
        }

        // ---------------------------------------------------- довільна команда

        static Reply Shell(string command)
        {
            RequireShell();
            if (string.IsNullOrEmpty(command)) throw new UserError("порожня команда");
            string script = "[Console]::OutputEncoding=[Text.Encoding]::UTF8; $ProgressPreference='SilentlyContinue'; & {\n"
                + command + "\n} *>&1 | Out-String -Width 110";
            ProcessStartInfo i = new ProcessStartInfo(
                Path.Combine(Environment.SystemDirectory, "WindowsPowerShell\\v1.0\\powershell.exe"),
                "-NoLogo -NoProfile -NonInteractive -Command " + Quote(script));
            i.UseShellExecute = false;
            i.CreateNoWindow = true;
            i.RedirectStandardInput = true;
            i.RedirectStandardOutput = true;
            i.RedirectStandardError = true;
            i.StandardOutputEncoding = Encoding.UTF8;
            i.StandardErrorEncoding = Encoding.UTF8;
            i.WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

            StringBuilder text = new StringBuilder();
            DataReceivedEventHandler collect = delegate(object o, DataReceivedEventArgs e)
            {
                if (e.Data == null) return;
                lock (text) if (text.Length < 20000) text.Append(e.Data).Append('\n');
            };
            using (Process p = new Process())
            {
                p.StartInfo = i;
                p.OutputDataReceived += collect;
                p.ErrorDataReceived += collect;
                p.Start();
                p.StandardInput.Close();
                p.BeginOutputReadLine();
                p.BeginErrorReadLine();
                // саме з таймаутом: без нього чекали б і на програми, запущені з команди
                bool finished = p.WaitForExit(60000);
                if (!finished) KillTree(p.Id);
                Thread.Sleep(300);
                lock (text)
                    return new Reply().Set("output", text.ToString().Trim()).Set("timeout", !finished)
                        .Set("code", finished ? p.ExitCode : -1);
            }
        }

        static void KillTree(int pid)
        {
            ProcessStartInfo i = new ProcessStartInfo(SystemExe("taskkill.exe"), "/PID " + pid + " /T /F");
            i.UseShellExecute = false;
            i.CreateNoWindow = true;
            using (Process p = Process.Start(i)) p.WaitForExit(5000);
        }

        // Правила лапок командного рядка Windows (CommandLineToArgvW).
        static string Quote(string s)
        {
            StringBuilder b = new StringBuilder("\"");
            int slashes = 0;
            foreach (char ch in s)
            {
                if (ch == '\\') { slashes++; continue; }
                b.Append('\\', ch == '"' ? slashes * 2 + 1 : slashes);
                slashes = 0;
                b.Append(ch);
            }
            return b.Append('\\', slashes * 2).Append('"').ToString();
        }

        // ------------------------------------------------------------- дрібниці

        static string SystemExe(string name) { return Path.Combine(Environment.SystemDirectory, name); }

        internal static JavaScriptSerializer NewJson()
        {
            JavaScriptSerializer j = new JavaScriptSerializer();
            j.MaxJsonLength = 4 * 1024 * 1024;
            return j;
        }

        static object ReadJson(string path) { return NewJson().DeserializeObject(File.ReadAllText(path, Encoding.UTF8)); }

        internal static string Str(Dictionary<string, object> d, string key)
        {
            object v;
            return d.TryGetValue(key, out v) ? v as string : null;
        }

        internal static int Num(Dictionary<string, object> d, string key, int fallback)
        {
            object v;
            if (!d.TryGetValue(key, out v) || v == null) return fallback;
            try { return Convert.ToInt32(v, CultureInfo.InvariantCulture); }
            catch (Exception) { throw new UserError(key + " має бути числом"); }
        }

        static bool Flag(Dictionary<string, object> d, string key)
        {
            object v;
            return d.TryGetValue(key, out v) && v is bool && (bool)v;
        }

        internal static List<string> Strings(Dictionary<string, object> d, string key)
        {
            List<string> r = new List<string>();
            object v;
            if (d.TryGetValue(key, out v) && v is IEnumerable && !(v is string))
                foreach (object o in (IEnumerable)v) if (o is string) r.Add((string)o);
            return r;
        }

        internal static void Log(string text)
        {
            try
            {
                lock (logLock)
                {
                    string path = Path.Combine(dir, "log.txt");
                    FileInfo f = new FileInfo(path);
                    if (f.Exists && f.Length > 1000000)
                    {
                        File.Delete(path + ".old");
                        File.Move(path, path + ".old");
                    }
                    File.AppendAllText(path, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss ") + text + "\r\n", new UTF8Encoding(false));
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    static class Native
    {
        [StructLayout(LayoutKind.Sequential)]
        public struct MEMORYSTATUSEX
        {
            public uint dwLength, dwMemoryLoad;
            public ulong ullTotalPhys, ullAvailPhys, ullTotalPageFile, ullAvailPageFile, ullTotalVirtual, ullAvailVirtual, ullAvailExtendedVirtual;
        }

        [DllImport("kernel32.dll")] public static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX m);
        [DllImport("kernel32.dll")] public static extern ulong GetTickCount64();
        [DllImport("kernel32.dll")] static extern bool GetSystemTimes(out long idle, out long kernel, out long user);
        [DllImport("user32.dll")] public static extern bool LockWorkStation();
        [DllImport("user32.dll")] public static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extra);
        [DllImport("user32.dll")] static extern IntPtr OpenInputDesktop(uint flags, bool inherit, uint access);
        [DllImport("user32.dll")] static extern bool CloseDesktop(IntPtr h);
        [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr h, StringBuilder s, int max);
        [DllImport("user32.dll")] static extern bool SetProcessDpiAwarenessContext(IntPtr value);
        [DllImport("user32.dll")] static extern bool SetProcessDPIAware();

        // Без цього на масштабованому екрані скриншот вийшов би обрізаним.
        public static void MakeDpiAware()
        {
            try { if (SetProcessDpiAwarenessContext(new IntPtr(-4))) return; }
            catch (EntryPointNotFoundException) { }
            SetProcessDPIAware();
        }

        public static bool IsLocked()
        {
            IntPtr h = OpenInputDesktop(0, false, 0x0100);
            if (h == IntPtr.Zero) return true;
            CloseDesktop(h);
            return false;
        }

        public static IntPtr Front() { return GetForegroundWindow(); }

        delegate bool EnumProc(IntPtr h, IntPtr extra);
        [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc each, IntPtr extra);
        [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
        [DllImport("user32.dll")] static extern IntPtr GetWindow(IntPtr h, uint what);
        [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out int pid);
        [DllImport("user32.dll")] static extern bool PostMessage(IntPtr h, uint msg, IntPtr w, IntPtr l);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr h, StringBuilder s, int max);

        // Просить закритися всі вікна програми, а не лише головне: у браузера їх може бути кілька.
        public static void CloseWindows(HashSet<int> pids)
        {
            string[] shell = { "Progman", "WorkerW", "Shell_TrayWnd", "Shell_SecondaryTrayWnd" };
            EnumWindows(delegate(IntPtr h, IntPtr extra)
            {
                int pid;
                GetWindowThreadProcessId(h, out pid);
                if (!pids.Contains(pid) || !IsWindowVisible(h) || GetWindow(h, 4) != IntPtr.Zero) return true;
                StringBuilder name = new StringBuilder(64);
                GetClassName(h, name, name.Capacity);
                if (!shell.Contains(name.ToString())) PostMessage(h, 0x10, IntPtr.Zero, IntPtr.Zero);
                return true;
            }, IntPtr.Zero);
        }

        public static string ActiveTitle()
        {
            StringBuilder s = new StringBuilder(200);
            GetWindowText(GetForegroundWindow(), s, s.Capacity);
            return s.ToString();
        }

        public static int CpuPercent(int ms)
        {
            long i1, k1, u1, i2, k2, u2;
            GetSystemTimes(out i1, out k1, out u1);
            Thread.Sleep(ms);
            GetSystemTimes(out i2, out k2, out u2);
            long total = (k2 - k1) + (u2 - u1); // kernel вже містить idle
            return total <= 0 ? 0 : (int)Math.Round(100.0 * (total - (i2 - i1)) / total);
        }
    }

    static class Audio
    {
        [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
        class MMDeviceEnumerator { }

        [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IMMDeviceEnumerator
        {
            int EnumAudioEndpoints();
            [PreserveSig] int GetDefaultAudioEndpoint(int flow, int role, out IMMDevice device);
        }

        [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IMMDevice
        {
            [PreserveSig] int Activate(ref Guid iid, int context, IntPtr args, [MarshalAs(UnmanagedType.IUnknown)] out object result);
        }

        [ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IAudioEndpointVolume
        {
            int RegisterControlChangeNotify();
            int UnregisterControlChangeNotify();
            int GetChannelCount();
            int SetMasterVolumeLevel();
            [PreserveSig] int SetMasterVolumeLevelScalar(float level, ref Guid context);
            int GetMasterVolumeLevel();
            [PreserveSig] int GetMasterVolumeLevelScalar(out float level);
            int SetChannelVolumeLevel();
            int SetChannelVolumeLevelScalar();
            int GetChannelVolumeLevel();
            int GetChannelVolumeLevelScalar();
            [PreserveSig] int SetMute([MarshalAs(UnmanagedType.Bool)] bool mute, ref Guid context);
            [PreserveSig] int GetMute([MarshalAs(UnmanagedType.Bool)] out bool mute);
        }

        static IAudioEndpointVolume Open()
        {
            IMMDeviceEnumerator e = (IMMDeviceEnumerator)new MMDeviceEnumerator();
            IMMDevice d;
            if (e.GetDefaultAudioEndpoint(0, 1, out d) != 0) throw new UserError("немає пристрою звуку");
            Guid iid = typeof(IAudioEndpointVolume).GUID;
            object o;
            Marshal.ThrowExceptionForHR(d.Activate(ref iid, 23, IntPtr.Zero, out o));
            return (IAudioEndpointVolume)o;
        }

        public static int GetLevel()
        {
            float v;
            Marshal.ThrowExceptionForHR(Open().GetMasterVolumeLevelScalar(out v));
            return (int)Math.Round(v * 100);
        }

        public static void SetLevel(int percent, bool dry)
        {
            percent = Math.Max(0, Math.Min(100, percent));
            if (dry) return;
            Guid none = Guid.Empty;
            Marshal.ThrowExceptionForHR(Open().SetMasterVolumeLevelScalar(percent / 100f, ref none));
        }

        public static bool GetMute()
        {
            bool m;
            Marshal.ThrowExceptionForHR(Open().GetMute(out m));
            return m;
        }

        public static void SetMute(bool mute, bool dry)
        {
            if (dry) return;
            Guid none = Guid.Empty;
            Marshal.ThrowExceptionForHR(Open().SetMute(mute, ref none));
        }
    }
}
