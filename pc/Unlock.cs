// Розблокування екрана з телефона. Діє, лише якщо власник сам увімкнув його через меню значка.
//
//   PcBot.exe --unlock-setup SID   від адміністратора: питає PIN або пароль, зберігає, створює завдання
//   PcBot.exe --unlock-start       завдання, від імені системи: переходить у сеанс із заблокованим екраном
//   PcBot.exe --unlock-type        від імені системи в цьому сеансі: вводить збережене на екрані входу
//
// Копія програми для завдання лежить у Program Files: звідти її може змінити лише адміністратор.
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace PcBot
{
    static class Unlock
    {
        internal const string TaskName = "PcBot розблокування";
        internal const int Version = 2; // збільшити, коли змінюється щось у «від імені системи»: install.ps1 оновить копію
        const int MaxFails = 2; // після чотирьох хибних PIN Windows починає ставити додаткові запитання

        static string Home { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PcBot"); } }
        static string Exe { get { return Path.Combine(Home, "PcBot.exe"); } }
        static string SecretPath { get { return Path.Combine(Home, "unlock.dat"); } }
        static string ResultPath { get { return Path.Combine(Home, "unlock.txt"); } }
        static string FailsPath { get { return Path.Combine(Home, "unlock.fails"); } }
        static string VersionPath { get { return Path.Combine(Home, "unlock.version"); } }

        // Повертає true, якщо програму запущено лише для розблокування.
        internal static bool Handle(string[] argv)
        {
            if (argv.Length == 0 || !argv[0].StartsWith("--unlock-")) return false;
            if (argv[0] == "--unlock-setup" && argv.Length == 2) UnlockForm.Run(new SecurityIdentifier(argv[1]));
            if (argv[0] == "--unlock-start") Report(Guard(StartInSession));
            if (argv[0] == "--unlock-type") Report(Guard(TypeSecret));
            return true;
        }

        static string Guard(Func<string> body)
        {
            try { return body(); }
            catch (Exception e) { return "error " + e.GetType().Name + ": " + e.Message; }
        }

        static void Report(string result)
        {
            if (result == null) return;
            try { File.WriteAllText(ResultPath, result); }
            catch (UnauthorizedAccessException) { } // запустили не від імені системи
            catch (IOException) { }
        }

        // ------------------------------------------------- звичайний PcBot

        internal static void OpenSetup()
        {
            ProcessStartInfo i = new ProcessStartInfo(Assembly.GetExecutingAssembly().Location,
                "--unlock-setup " + WindowsIdentity.GetCurrent().User.Value);
            i.Verb = "runas";
            try { using (Process.Start(i)) { } }
            catch (Win32Exception e) { if (e.NativeErrorCode != 1223) Program.Log("розблокування: " + e.Message); } // 1223: відмовився
        }

        internal static Reply FromPhone()
        {
            if (Program.dry) { Program.Log("[тест] unlock"); return new Reply(); }
            if (!Locked(-1)) return new Reply().Set("already", true);
            DateTime began = DateTime.UtcNow;
            StartTask();
            for (int i = 0; i < 160; i++)
            {
                Thread.Sleep(250);
                if (!Locked(-1)) return new Reply();
                string result = ResultSince(began);
                if (result != null && result != "ok") throw new UserError(Explain(result));
            }
            throw new UserError("екран не розблокувався");
        }

        static void StartTask()
        {
            try
            {
                dynamic service = Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service"));
                service.Connect();
                service.GetFolder("\\").GetTask(TaskName).Run(null);
            }
            catch (FileNotFoundException)
            {
                throw new UserError("розблокування ще не ввімкнено. На ПК: правою кнопкою на значок PcBot → «Розблокування з телефона»");
            }
        }

        static string ResultSince(DateTime began)
        {
            try
            {
                string text = File.GetLastWriteTimeUtc(ResultPath) >= began ? File.ReadAllText(ResultPath) : "";
                return text.Length > 0 ? text : null;
            }
            catch (IOException) { return null; }
        }

        static string Explain(string result)
        {
            Program.Log("розблокування: " + result);
            if (result == "fails") return "двічі поспіль не вийшло, тому більше не пробую, щоб Windows не заблокувала PIN. Збережи його ще раз: значок PcBot → «Розблокування з телефона»";
            if (result == "wrong") return "Windows не прийняла збережений PIN або пароль. Якщо ти його змінив, збережи новий: значок PcBot → «Розблокування з телефона»";
            if (result == "user") return "на ПК зараз інший користувач";
            return "не вдалося розблокувати екран, подробиці в журналі PcBot на ПК";
        }

        // ------------------------------------------------- від імені системи

        static string StartInSession()
        {
            int session = WTSGetActiveConsoleSessionId();
            if (session < 0 || !Locked(session)) return "open";
            if (!string.Equals(UserOf(session), Load()["user"], StringComparison.OrdinalIgnoreCase)) return "user";
            foreach (string name in new[] { "SeTcbPrivilege", "SeAssignPrimaryTokenPrivilege", "SeIncreaseQuotaPrivilege" }) Enable(name);
            IntPtr own, copy;
            Check(OpenProcessToken(GetCurrentProcess(), 0xF01FF, out own));
            Check(DuplicateTokenEx(own, 0x2000000, IntPtr.Zero, 1, 1, out copy));
            Check(SetTokenInformation(copy, 12, ref session, 4));
            STARTUPINFO si = new STARTUPINFO();
            si.cb = Marshal.SizeOf(si);
            si.lpDesktop = "winsta0\\Winlogon";
            PROCESS_INFORMATION pi;
            Check(CreateProcessAsUser(copy, Exe, new StringBuilder("\"" + Exe + "\" --unlock-type"), IntPtr.Zero, IntPtr.Zero, false,
                0x08000000, IntPtr.Zero, Home, ref si, out pi));
            CloseHandle(pi.hProcess);
            CloseHandle(pi.hThread);
            return null; // результат запише він
        }

        static string TypeSecret()
        {
            string secret = Load()["secret"];
            int session = Process.GetCurrentProcess().SessionId, fails = Fails();
            if (fails >= MaxFails) return "fails";
            SetThreadExecutionState(3); // екран міг згаснути
            // Заставка з годинником ще не є екраном входу: вона на звичайному робочому столі, і прибирає її будь-яка клавіша.
            string seen = Describe(session);
            for (int i = 0; i < 8 && Locked(session) && !AtSignIn(session); i++)
            {
                OnInputDesktop(delegate { if (Locked(session)) Press(0x20); });
                for (int n = 0; n < 6 && !AtSignIn(session); n++) Thread.Sleep(250);
            }
            if (!Locked(session)) return "ok";
            if (!AtSignIn(session)) return "no sign-in screen: " + seen + " -> " + Describe(session);

            string stopped = null;
            OnInputDesktop(delegate
            {
                Thread.Sleep(1500); // поле з'являється з анімацією
                if (AtSignIn(session)) Press(0x20); // екран входу має і власну заставку
                Thread.Sleep(1000);
                for (int i = 0; i < 4 && AtSignIn(session); i++) Press(0x08); // якщо її не було, пробіл потрапив у поле
                Thread.Sleep(200);
                foreach (char c in secret)
                {
                    if (!AtSignIn(session)) { stopped = Locked(session) ? "interrupted: " + Describe(session) : "ok"; return; }
                    if (c >= '0' && c <= '9') Press(c); else TypeChar(c);
                    Thread.Sleep(40);
                }
                Thread.Sleep(300);
                if (AtSignIn(session)) Press(0x0D); // PIN Windows приймає і без Enter
            });
            if (stopped != null) return stopped;
            for (int i = 0; i < 40; i++)
            {
                if (!Locked(session)) { File.Delete(FailsPath); return "ok"; }
                Thread.Sleep(250);
            }
            File.WriteAllText(FailsPath, (fails + 1).ToString());
            return "wrong";
        }

        // Запит «дозволити зміни» теж показується на захищеному екрані, але там вводити нічого не можна.
        static bool AtSignIn(int session)
        {
            if (!Locked(session) || InputDesktop() != "Winlogon") return false;
            Process[] all = Process.GetProcessesByName("LogonUI");
            try { return all.Any(p => p.SessionId == session); }
            finally { foreach (Process p in all) p.Dispose(); }
        }

        static string Describe(int session)
        {
            Process[] all = Process.GetProcesses();
            string[] names = { "LockApp", "LogonUI", "consent" };
            try
            {
                return "locked=" + Locked(session) + " desktop=" + InputDesktop() + " "
                    + string.Join(",", all.Where(p => p.SessionId == session && names.Contains(p.ProcessName)).Select(p => p.ProcessName).ToArray());
            }
            finally { foreach (Process p in all) p.Dispose(); }
        }

        // Натискання йдуть лише з потоку, під'єднаного до робочого столу, який зараз на екрані. Потік має бути новий, без вікон.
        static void OnInputDesktop(Action body)
        {
            Exception failed = null;
            Thread t = new Thread(delegate()
            {
                try
                {
                    IntPtr h = OpenInputDesktop(0, false, 0x10000000);
                    Check(h != IntPtr.Zero);
                    Check(SetThreadDesktop(h));
                    body();
                }
                catch (Exception e) { failed = e; }
            });
            t.Start();
            t.Join();
            if (failed != null) throw failed;
        }

        static string InputDesktop()
        {
            IntPtr h = OpenInputDesktop(0, false, 1);
            if (h == IntPtr.Zero) return "";
            try
            {
                StringBuilder name = new StringBuilder(64);
                int need;
                return GetUserObjectInformation(h, 2, name, 128, out need) ? name.ToString() : "";
            }
            finally { CloseDesktop(h); }
        }

        static int Fails()
        {
            int n;
            return File.Exists(FailsPath) && int.TryParse(File.ReadAllText(FailsPath), out n) ? n : 0;
        }

        static void Press(int key)
        {
            ushort scan = (ushort)MapVirtualKey((uint)key, 0);
            Send((ushort)key, scan, 0);
        }

        // Символом, а не клавішею: розкладка на екрані входу може бути будь-яка.
        static void TypeChar(char c) { Send(0, c, 4); }

        static void Send(ushort key, ushort scan, uint flags)
        {
            INPUT[] both = new INPUT[2];
            for (int i = 0; i < 2; i++)
            {
                both[i].type = 1;
                both[i].vk = key;
                both[i].scan = scan;
                both[i].flags = flags | (i == 1 ? 2u : 0);
            }
            Check(SendInput(2, both, Marshal.SizeOf(typeof(INPUT))) == 2);
        }

        // ------------------------------------------------- налаштування, від адміністратора

        internal static bool Configured { get { return File.Exists(SecretPath); } }

        internal static void Save(SecurityIdentifier sid, string secret)
        {
            Directory.CreateDirectory(Home);
            File.Copy(Assembly.GetExecutingAssembly().Location, Exe, true);
            WriteSecret(SecretPath, NameOf(sid), secret);
            File.Delete(FailsPath);
            File.WriteAllText(VersionPath, Version.ToString());
            Register(sid);
        }

        internal static void Remove()
        {
            dynamic service = Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service"));
            service.Connect();
            try { service.GetFolder("\\").DeleteTask(TaskName, 0); }
            catch (FileNotFoundException) { }
            foreach (string file in new[] { SecretPath, ResultPath, FailsPath, VersionPath, Exe }) File.Delete(file);
            if (Directory.Exists(Home) && !Directory.EnumerateFileSystemEntries(Home).Any()) Directory.Delete(Home);
        }

        // Читати можуть лише система й адміністратори, і вміст ще й зашифровано ключем цього ПК.
        internal static void WriteSecret(string path, string user, string secret)
        {
            FileSecurity acl = new FileSecurity();
            acl.SetAccessRuleProtection(true, false);
            foreach (WellKnownSidType who in new[] { WellKnownSidType.LocalSystemSid, WellKnownSidType.BuiltinAdministratorsSid })
                acl.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(who, null), FileSystemRights.FullControl, AccessControlType.Allow));
            byte[] data = ProtectedData.Protect(Encoding.UTF8.GetBytes(user + "\n" + secret), null, DataProtectionScope.LocalMachine);
            File.Delete(path);
            using (FileStream f = new FileStream(path, FileMode.CreateNew, FileSystemRights.Write, FileShare.None, 4096, FileOptions.None, acl))
                f.Write(data, 0, data.Length);
        }

        internal static Dictionary<string, string> ReadSecret(string path)
        {
            string text = Encoding.UTF8.GetString(ProtectedData.Unprotect(File.ReadAllBytes(path), null, DataProtectionScope.LocalMachine));
            int line = text.IndexOf('\n');
            return new Dictionary<string, string> { { "user", text.Substring(0, line) }, { "secret", text.Substring(line + 1) } };
        }

        static Dictionary<string, string> Load() { return ReadSecret(SecretPath); }

        static void Register(SecurityIdentifier sid)
        {
            dynamic service = Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service"));
            service.Connect();
            dynamic task = service.NewTask(0);
            task.RegistrationInfo.Description = "Розблоковує екран на команду з телефона. Вимкнути: значок PcBot, «Розблокування з телефона».";
            task.Principal.UserId = "S-1-5-18";
            task.Principal.LogonType = 5;
            task.Principal.RunLevel = 1;
            task.Settings.AllowDemandStart = true;
            task.Settings.DisallowStartIfOnBatteries = false;
            task.Settings.StopIfGoingOnBatteries = false;
            task.Settings.ExecutionTimeLimit = "PT1M";
            task.Settings.Priority = 4;
            dynamic action = task.Actions.Create(0);
            action.Path = "\"" + Exe + "\"";
            action.Arguments = "--unlock-start";
            // Запускати може лише власник, змінювати лише адміністратор.
            string access = "D:P(A;;FA;;;SY)(A;;FA;;;BA)(A;;GRGX;;;" + sid.Value + ")";
            service.GetFolder("\\").RegisterTaskDefinition(TaskName, task, 6, "S-1-5-18", null, 5, access);
        }

        internal static string NameOf(SecurityIdentifier sid)
        {
            string full = sid.Translate(typeof(NTAccount)).Value;
            return full.Substring(full.IndexOf('\\') + 1);
        }

        internal static bool IsPassword(string user, string secret)
        {
            IntPtr token;
            if (!LogonUser(user, ".", secret, 2, 0, out token)) return false;
            CloseHandle(token);
            return true;
        }

        // ------------------------------------------------- Windows

        // session -1: той, у якому працює програма.
        internal static bool Locked(int session)
        {
            IntPtr p;
            int size;
            Check(WTSQuerySessionInformation(IntPtr.Zero, session, 25, out p, out size));
            try { return Marshal.ReadInt32(p, 16) == 0; } // SessionFlags: 0 заблоковано, 1 ні
            finally { WTSFreeMemory(p); }
        }

        static string UserOf(int session)
        {
            IntPtr p;
            int size;
            Check(WTSQuerySessionInformation(IntPtr.Zero, session, 5, out p, out size));
            try { return Marshal.PtrToStringUni(p); }
            finally { WTSFreeMemory(p); }
        }

        static void Enable(string privilege)
        {
            IntPtr token;
            Check(OpenProcessToken(GetCurrentProcess(), 0x28, out token));
            TOKEN_PRIVILEGES p = new TOKEN_PRIVILEGES();
            p.Count = 1;
            p.Attributes = 2;
            Check(LookupPrivilegeValue(null, privilege, out p.Luid));
            Check(AdjustTokenPrivileges(token, false, ref p, 0, IntPtr.Zero, IntPtr.Zero));
            CloseHandle(token);
        }

        static void Check(bool ok) { if (!ok) throw new Win32Exception(); }

        [StructLayout(LayoutKind.Explicit, Size = 40)]
        struct INPUT
        {
            [FieldOffset(0)] public uint type;
            [FieldOffset(8)] public ushort vk;
            [FieldOffset(10)] public ushort scan;
            [FieldOffset(12)] public uint flags;
        }

        [StructLayout(LayoutKind.Sequential, Pack = 4)]
        struct TOKEN_PRIVILEGES { public int Count; public long Luid; public int Attributes; }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct STARTUPINFO
        {
            public int cb;
            public string lpReserved, lpDesktop, lpTitle;
            public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
            public short wShowWindow, cbReserved2;
            public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct PROCESS_INFORMATION { public IntPtr hProcess, hThread; public int dwProcessId, dwThreadId; }

        [DllImport("user32.dll", SetLastError = true)] static extern uint SendInput(uint count, INPUT[] input, int size);
        [DllImport("user32.dll")] static extern uint MapVirtualKey(uint code, uint type);
        [DllImport("user32.dll", SetLastError = true)] static extern IntPtr OpenInputDesktop(uint flags, bool inherit, uint access);
        [DllImport("user32.dll", SetLastError = true)] static extern bool SetThreadDesktop(IntPtr h);
        [DllImport("user32.dll")] static extern bool CloseDesktop(IntPtr h);
        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool GetUserObjectInformation(IntPtr h, int index, StringBuilder text, int bytes, out int need);
        [DllImport("kernel32.dll")] static extern uint SetThreadExecutionState(uint flags);
        [DllImport("kernel32.dll")] static extern int WTSGetActiveConsoleSessionId();
        [DllImport("kernel32.dll")] static extern IntPtr GetCurrentProcess();
        [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
        [DllImport("wtsapi32.dll", EntryPoint = "WTSQuerySessionInformationW", SetLastError = true)] static extern bool WTSQuerySessionInformation(IntPtr server, int session, int what, out IntPtr data, out int size);
        [DllImport("wtsapi32.dll")] static extern void WTSFreeMemory(IntPtr p);
        [DllImport("advapi32.dll", SetLastError = true)] static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);
        [DllImport("advapi32.dll", SetLastError = true)] static extern bool DuplicateTokenEx(IntPtr token, uint access, IntPtr attributes, int level, int type, out IntPtr copy);
        [DllImport("advapi32.dll", SetLastError = true)] static extern bool SetTokenInformation(IntPtr token, int what, ref int value, int size);
        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool LookupPrivilegeValue(string system, string name, out long luid);
        [DllImport("advapi32.dll", SetLastError = true)] static extern bool AdjustTokenPrivileges(IntPtr token, bool disableAll, ref TOKEN_PRIVILEGES state, int size, IntPtr old, IntPtr oldSize);
        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool LogonUser(string user, string domain, string password, int type, int provider, out IntPtr token);
        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool CreateProcessAsUser(IntPtr token, string app, StringBuilder command, IntPtr processAttributes, IntPtr threadAttributes, bool inherit,
            uint flags, IntPtr environment, string directory, ref STARTUPINFO si, out PROCESS_INFORMATION pi);
    }

    class UnlockForm : Form
    {
        readonly SecurityIdentifier sid;
        readonly TextBox first = Secret(), second = Secret();

        internal static void Run(SecurityIdentifier sid)
        {
            Native.MakeDpiAware();
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            if (!new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator))
            {
                MessageBox.Show("Для цього потрібні права адміністратора.", "PcBot");
                return;
            }
            Application.Run(new UnlockForm(sid));
        }

        static TextBox Secret()
        {
            TextBox t = new TextBox();
            t.UseSystemPasswordChar = true;
            t.MaxLength = 127;
            t.Dock = DockStyle.Fill;
            return t;
        }

        UnlockForm(SecurityIdentifier sid)
        {
            this.sid = sid;
            Ui.Prepare(this, "PcBot: розблокування з телефона", 480, 275);
            StartPosition = FormStartPosition.CenterScreen;
            MaximizeBox = false;
            Button save = Ui.Button("Зберегти", delegate { Save(); });
            Button off = Ui.Button("Вимкнути розблокування", delegate { Remove(); });
            off.Enabled = Unlock.Configured;
            AcceptButton = save;
            TableLayoutPanel t = Ui.Column(-1,
                Ui.Label("Введи те, чим ти входиш у Windows (" + Unlock.NameOf(sid) + "): PIN або пароль.", false), first,
                Ui.Label("Ще раз:", false), second,
                Ui.Label("Зберігається лише на цьому ПК, зашифрованим. Прочитати його можуть тільки Windows і програми з правами адміністратора.", true),
                Ui.Label("Команда «розблокуй» попросить PIN бота. Після неї ПК відкритий для всіх поряд, доки не напишеш «заблокуй».", true),
                Ui.Row(save, off, Ui.Button("Закрити", delegate { Close(); })));
            t.Padding = new Padding(12, 6, 12, 6);
            Controls.Add(t);
        }

        void Save()
        {
            string secret = first.Text;
            if (secret.Length == 0) { Tell("Поле порожнє."); return; }
            if (secret != second.Text) { Tell("Введене в двох полях різне, спробуй ще раз."); return; }
            bool password = Unlock.IsPassword(Unlock.NameOf(sid), secret);
            if (!password && !secret.All(char.IsDigit) && MessageBox.Show(this,
                "Це не пароль від цього облікового запису. Якщо ти ввів PIN із літерами, натисни «Так».\n\nЗберегти?",
                Text, MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
            try { Unlock.Save(sid, secret); }
            catch (Exception e) { Tell("Не вийшло: " + e.Message); return; }
            Tell((password ? "Пароль правильний, збережено." : "Збережено. PIN наперед перевірити не можна, тож спробуй зараз.")
                + "\n\nПоки ти біля ПК, напиши боту «заблокуй», а потім «розблокуй».");
            Close();
        }

        void Remove()
        {
            try { Unlock.Remove(); }
            catch (Exception e) { Tell("Не вийшло: " + e.Message); return; }
            Tell("Розблокування вимкнено, збережене видалено.");
            Close();
        }

        void Tell(string text) { MessageBox.Show(this, text, Text); }
    }
}
