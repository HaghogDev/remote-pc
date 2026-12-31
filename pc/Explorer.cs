// Провідник, яким керують з чату: телефон називає папку, ПК відкриває її і повертає знімок вікна.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;

namespace PcBot
{
    static class Browse
    {
        // name шукаємо в папці path; без name просто відкриваємо path; up веде на рівень вище.
        // pin: телефон уже спитав PIN. Без нього доступні лише звичайні папки й звичайні файли.
        public static Reply Go(string path, List<string> names, bool up, bool exact, bool pin)
        {
            if (pin) Program.RequireShell();
            string target;
            try { target = Start(path); }
            catch (UserError)
            {
                // Відкриту папку вже видалили чи від'єднали: звичайні повідомлення боту мають працювати далі.
                if (exact && names.Count > 0) return new Reply().Set("none", true);
                throw;
            }
            if (up)
            {
                target = Path.GetDirectoryName(target.TrimEnd('\\'));
                if (target == null) throw new UserError("вище вже нічого немає, це корінь диска");
            }
            else if (names.Count > 0)
            {
                if (!pin && !Files.Allowed(target)) return new Reply().Set("need_pin", true).Set("inside", true);
                List<string> found = names.Select(n => Match(target, n, exact)).FirstOrDefault(m => m.Count > 0) ?? new List<string>();
                if (found.Count == 0) return new Reply().Set("none", true);
                if (found.Count > 1)
                    return new Reply().Set("path", target).Set("total", found.Count).Set("choices", found.Take(8).Select(f => Path.GetFileName(f)).ToArray());
                target = found[0];
            }
            if (Path.GetExtension(target).ToLowerInvariant() == ".lnk") target = FolderBehind(target);

            if (!pin && !Files.Allowed(target)) return new Reply().Set("need_pin", true);
            if (Directory.Exists(target))
            {
                if (Native.IsLocked()) throw new UserError("екран заблоковано, Провідник не відкрити");
                Reply r = new Reply().Set("path", target);
                int dirs = 0, files = 0;
                foreach (FileSystemInfo i in Entries(target)) if (i is DirectoryInfo) dirs++; else files++;
                r.Set("dirs", dirs).Set("files", files);
                r.Blob = Program.dry ? new byte[] { 1 } : Show(target);
                return r;
            }
            if (!File.Exists(target)) throw new UserError("цього вже немає: " + Path.GetFileName(target));
            if (!pin && Files.Risky(target)) return new Reply().Set("need_pin", true).Set("risky", Path.GetFileName(target));
            Program.Launch(target, null, false);
            return new Reply().Set("file", target).Set("name", Path.GetFileName(target)).Set("size", new FileInfo(target).Length);
        }

        static string Start(string path)
        {
            string known = Files.Known(path);
            if (known != null) return known;
            // Мережеві шляхи не відкриваємо: Windows показала б чужому серверу дані для входу.
            if (path == null || !Regex.IsMatch(path, @"^[A-Za-z]:(\\|$)")) throw new UserError("не знаю такої папки");
            string full = Path.GetFullPath(char.ToUpperInvariant(path[0]) + path.Substring(1) + (path.Length == 2 ? "\\" : ""));
            if (!Directory.Exists(full)) throw new UserError("немає такої папки: " + full);
            return full;
        }

        static IEnumerable<FileSystemInfo> Entries(string dir)
        {
            try
            {
                return new DirectoryInfo(dir).GetFileSystemInfos()
                    .Where(i => (i.Attributes & (FileAttributes.Hidden | FileAttributes.System)) == 0).ToList();
            }
            catch (UnauthorizedAccessException) { throw new UserError("Windows не дає доступу до цієї папки"); }
        }

        static string Plain(string s) { return Regex.Replace(s.ToLowerInvariant().Replace('’', '\'').Replace('ʼ', '\''), @"\s+", " ").Trim(); }

        // Спершу повна назва, потім без розширення, і лише якщо дозволено, частина назви.
        static List<string> Match(string dir, string name, bool exact)
        {
            string want = Plain(name ?? "");
            if (want.Length == 0) return new List<string>();
            List<FileSystemInfo> all = Entries(dir).OrderByDescending(i => i is DirectoryInfo).ThenBy(i => i.Name).ToList();
            List<FileSystemInfo> found = all.Where(i => Plain(i.Name) == want).ToList();
            if (found.Count == 0) found = all.Where(i => i is FileInfo && Plain(Path.GetFileNameWithoutExtension(i.Name)) == want).ToList();
            if (found.Count == 0 && !exact)
            {
                string[] words = want.Split(' ');
                found = all.Where(i => words.All(w => Plain(i.Name).Contains(w))).ToList();
            }
            return found.Select(i => i.FullName).ToList();
        }

        // Ярлик на папку відкриваємо як саму папку, решту ярликів лишаємо як є.
        static string FolderBehind(string link)
        {
            string target = null;
            Sta(delegate
            {
                // Не через WScript.Shell: він не читає ярликів з кирилицею в назві, якщо мова системи не українська.
                dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("Shell.Application"));
                dynamic item = shell.NameSpace(Path.GetDirectoryName(link)).ParseName(Path.GetFileName(link));
                if (item != null && item.IsLink) target = item.GetLink.Path;
            });
            return !string.IsNullOrEmpty(target) && Regex.IsMatch(target, @"^[A-Za-z]:\\") && Directory.Exists(target) ? target : link;
        }

        // ---------------------------------------------------------------- вікно

        static readonly object one = new object();
        static long ours; // вікно, яке відкрив PcBot; чужих вікон Провідника не чіпаємо

        static void Sta(Action body)
        {
            Exception error = null;
            Thread t = Program.NewThread(delegate { try { body(); } catch (Exception e) { error = e; } });
            t.SetApartmentState(ApartmentState.STA);
            t.Start();
            t.Join();
            if (error is UserError) throw error;
            if (error != null) throw new UserError("Провідник не відповів: " + error.Message);
        }

        static List<KeyValuePair<long, object>> Open()
        {
            List<KeyValuePair<long, object>> list = new List<KeyValuePair<long, object>>();
            dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("Shell.Application"));
            foreach (dynamic w in shell.Windows())
            {
                try { if (w != null) list.Add(new KeyValuePair<long, object>((long)w.HWND, (object)w)); }
                catch (Exception) { } // вікно саме закривається
            }
            return list;
        }

        static string Where(object window)
        {
            try { return ((dynamic)window).Document.Folder.Self.Path; }
            catch (Exception) { return null; }
        }

        static bool Same(string a, string b)
        {
            return a != null && string.Equals(a.TrimEnd('\\'), b.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
        }

        static bool WaitFor(Func<bool> ready, int ms)
        {
            for (Stopwatch c = Stopwatch.StartNew(); c.ElapsedMilliseconds < ms; Thread.Sleep(120)) if (ready()) return true;
            return false;
        }

        internal static byte[] Show(string dir)
        {
            byte[] jpeg = null;
            lock (one) Sta(delegate
            {
                bool moved = false;
                long shown = 0;
                List<KeyValuePair<long, object>> now = Open();
                object mine = now.Where(w => w.Key == ours).Select(w => w.Value).FirstOrDefault();
                if (mine != null)
                {
                    try
                    {
                        if (!Same(Where(mine), dir)) ((dynamic)mine).Navigate2(dir);
                        moved = WaitFor(delegate { return Same(Where(mine), dir) && !(bool)((dynamic)mine).Busy; }, 5000);
                    }
                    catch (Exception e) { Program.Log("провідник: " + e.Message); }
                }
                if (!moved)
                {
                    HashSet<long> before = new HashSet<long>(now.Select(w => w.Key));
                    Process.Start("explorer.exe", dir.EndsWith("\\") ? dir : "\"" + dir + "\"").Dispose();
                    long found = 0;
                    WaitFor(delegate
                    {
                        found = Open().Where(w => !before.Contains(w.Key) && Same(Where(w.Value), dir)).Select(w => w.Key).FirstOrDefault();
                        return found != 0;
                    }, 8000);
                    ours = found;
                    // Windows може бути налаштовано відкривати папки вкладкою в уже наявному вікні. Знімаємо його, але своїм не вважаємо.
                    if (found == 0) found = Open().Where(w => Same(Where(w.Value), dir)).Select(w => w.Key).FirstOrDefault();
                    if (found == 0) throw new UserError("вікно Провідника не з'явилося");
                    shown = found;
                    Thread.Sleep(700);
                }
                IntPtr h = new IntPtr(shown != 0 ? shown : ours);
                if (IsIconic(h)) ShowWindow(h, 4); // розгортаємо без забирання фокусу
                if (!Banner.FullscreenInFront())
                {
                    SetWindowPos(h, new IntPtr(-1), 0, 0, 0, 0, 0x13); // піднімаємо наверх, не забираючи фокус
                    SetWindowPos(h, new IntPtr(-2), 0, 0, 0, 0, 0x13);
                }
                Thread.Sleep(600); // значки й мініатюри домальовуються
                jpeg = Capture(h);
            });
            return jpeg;
        }

        public static Reply Close()
        {
            if (ours != 0 && !Program.dry) lock (one) Sta(delegate
            {
                foreach (KeyValuePair<long, object> w in Open().Where(w => w.Key == ours)) ((dynamic)w.Value).Quit();
                ours = 0;
            });
            return new Reply();
        }

        [StructLayout(LayoutKind.Sequential)] struct Rect { public int Left, Top, Right, Bottom; }
        [DllImport("user32.dll")] static extern bool PrintWindow(IntPtr h, IntPtr dc, uint flags);
        [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr h, out Rect r);
        [DllImport("user32.dll")] static extern bool IsIconic(IntPtr h);
        [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr h, int how);
        [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int w, int v, uint flags);
        [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr h, int what, out Rect r, int size);

        // Знімаємо саме вікно, а не екран: видно навіть тоді, коли його перекриває гра.
        static byte[] Capture(IntPtr h)
        {
            Rect full, seen;
            if (!GetWindowRect(h, out full) || full.Right <= full.Left) throw new UserError("вікно Провідника вже закрито");
            if (DwmGetWindowAttribute(h, 9, out seen, 16) != 0) seen = full;
            using (Bitmap all = new Bitmap(full.Right - full.Left, full.Bottom - full.Top, System.Drawing.Imaging.PixelFormat.Format24bppRgb))
            {
                bool ok;
                using (Graphics g = Graphics.FromImage(all))
                {
                    IntPtr dc = g.GetHdc();
                    try { ok = PrintWindow(h, dc, 2); }
                    finally { g.ReleaseHdc(dc); }
                }
                if (!ok) throw new UserError("не вдалося зняти вікно Провідника");
                Rectangle part = Rectangle.FromLTRB(seen.Left - full.Left, seen.Top - full.Top, seen.Right - full.Left, seen.Bottom - full.Top);
                part.Intersect(new Rectangle(Point.Empty, all.Size));
                using (Bitmap cut = all.Clone(part, all.PixelFormat)) return Program.Jpeg(cut);
            }
        }
    }
}
