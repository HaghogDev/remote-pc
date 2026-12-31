// Вікно «Мої команди»: створює кнопки бота без ручного редагування commands.json.
// Існує лише тоді, коли відкрите; після закриття нічого не лишається працювати.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Forms;
using Microsoft.Win32;

namespace PcBot
{
    class AppItem
    {
        public string Name, Run, Args, Process;
        public bool Game;
        public override string ToString() { return (Game ? "🎮 " : "") + Name; }
    }

    static class Ui
    {
        public static readonly Font Font = new Font("Segoe UI", 9.75f);

        public static void Prepare(Form f, string title, int width, int height)
        {
            f.AutoScaleDimensions = new SizeF(96, 96);
            f.AutoScaleMode = AutoScaleMode.Dpi;
            f.Font = Font;
            f.Text = title;
            f.ClientSize = new Size(width, height);
            f.StartPosition = FormStartPosition.CenterScreen;
        }

        public static Button Button(string text, EventHandler click)
        {
            Button b = new Button();
            b.Text = text;
            b.AutoSize = true;
            b.AutoSizeMode = AutoSizeMode.GrowAndShrink;
            b.Padding = new Padding(6, 2, 6, 2);
            b.Margin = new Padding(0, 0, 6, 6);
            if (click != null) b.Click += click;
            return b;
        }

        public static Label Label(string text, bool hint)
        {
            Label l = new Label();
            l.Text = text;
            l.AutoSize = true;
            l.Margin = new Padding(0, hint ? 0 : 8, 0, hint ? 4 : 3);
            if (hint) l.ForeColor = SystemColors.GrayText;
            return l;
        }

        public static FlowLayoutPanel Row(params Control[] items)
        {
            FlowLayoutPanel p = new FlowLayoutPanel();
            p.AutoSize = true;
            p.AutoSizeMode = AutoSizeMode.GrowAndShrink;
            p.Dock = DockStyle.Fill;
            p.Margin = new Padding(0, 6, 0, 0);
            p.Controls.AddRange(items);
            return p;
        }

        public static TableLayoutPanel Column(int fillRow, params Control[] items)
        {
            TableLayoutPanel t = new TableLayoutPanel();
            t.Dock = DockStyle.Fill;
            t.ColumnCount = 1;
            t.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            t.RowCount = items.Length;
            for (int i = 0; i < items.Length; i++)
            {
                t.RowStyles.Add(i == fillRow ? new RowStyle(SizeType.Percent, 100) : new RowStyle(SizeType.AutoSize));
                t.Controls.Add(items[i], 0, i);
            }
            return t;
        }

        // Маленьке вікно з одним полем. Повертає null, якщо натиснули «Скасувати».
        public static object Ask(IWin32Window owner, string title, string question, Control field, Func<object> value)
        {
            using (Form f = new Form())
            {
                Prepare(f, title, 420, 130);
                f.StartPosition = FormStartPosition.CenterParent;
                f.FormBorderStyle = FormBorderStyle.FixedDialog;
                f.MinimizeBox = f.MaximizeBox = f.ShowInTaskbar = false;
                field.Dock = DockStyle.Fill;
                Button ok = Button("Готово", null), cancel = Button("Скасувати", null);
                ok.DialogResult = DialogResult.OK;
                cancel.DialogResult = DialogResult.Cancel;
                TableLayoutPanel t = Column(-1, Label(question, false), field, Row(ok, cancel));
                t.Padding = new Padding(12);
                f.Controls.Add(t);
                f.AcceptButton = ok;
                f.CancelButton = cancel;
                return f.ShowDialog(owner) == DialogResult.OK ? value() : null;
            }
        }

        public static string AskText(IWin32Window owner, string title, string question, string text)
        {
            TextBox box = new TextBox();
            box.Text = text ?? "";
            string s = Ask(owner, title, question, box, delegate { return box.Text.Trim(); }) as string;
            return string.IsNullOrEmpty(s) ? null : s;
        }

        public static int? AskNumber(IWin32Window owner, string title, string question, int value, int min, int max)
        {
            NumericUpDown box = new NumericUpDown();
            box.Minimum = min;
            box.Maximum = max;
            box.Value = Math.Max(min, Math.Min(max, value));
            object r = Ask(owner, title, question, box, delegate { return (int)box.Value; });
            return r == null ? (int?)null : (int)r;
        }

        public static string AskProcess(IWin32Window owner, string title, string text)
        {
            ComboBox box = new ComboBox();
            box.Items.AddRange(Apps.RunningNames());
            box.Text = text ?? "";
            string s = Ask(owner, title, "Яку програму? Вибери з відкритих або впиши назву процесу", box,
                delegate { return box.Text.Trim(); }) as string;
            return string.IsNullOrEmpty(s) ? null : s;
        }
    }

    static class Apps
    {
        public static object[] RunningNames()
        {
            SortedSet<string> names = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (Process p in Process.GetProcesses())
            {
                using (p)
                {
                    try { if (p.MainWindowHandle != IntPtr.Zero && p.MainWindowTitle.Length > 0) names.Add(p.ProcessName); }
                    catch (InvalidOperationException) { } // щойно закрився
                }
            }
            return names.Cast<object>().ToArray();
        }

        public static List<AppItem> All()
        {
            List<AppItem> all = new List<AppItem>();
            try { all.AddRange(SteamGames()); }
            catch (Exception e) { Program.Log("список Steam: " + e.Message); }
            HashSet<string> games = new HashSet<string>(all.Select(a => a.Name), StringComparer.OrdinalIgnoreCase);
            try { all.AddRange(StartMenu().Where(a => !games.Contains(a.Name))); }
            catch (Exception e) { Program.Log("список програм: " + e.Message); }
            return all.OrderBy(a => a.Game ? 0 : 1).ThenBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        }

        // Те саме, що показує меню «Пуск», разом із програмами з Microsoft Store.
        static List<AppItem> StartMenu()
        {
            List<AppItem> list = new List<AppItem>();
            dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("Shell.Application"));
            foreach (dynamic item in shell.NameSpace("shell:AppsFolder").Items())
            {
                string name = item.Name, id = item.Path;
                if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(id)) continue;
                if (id.StartsWith("http", StringComparison.OrdinalIgnoreCase)) continue;
                if (Regex.IsMatch(name, "uninstall|видалити|деінстал|удалить", RegexOptions.IgnoreCase)) continue;
                AppItem a = new AppItem();
                a.Name = name;
                a.Run = "explorer.exe";
                a.Args = "\"shell:AppsFolder\\" + id + "\"";
                if (id.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                    a.Process = id.Substring(id.LastIndexOf('\\') + 1, id.Length - id.LastIndexOf('\\') - 5);
                list.Add(a);
            }
            return list;
        }

        public static IEnumerable<string> SteamLibraries()
        {
            HashSet<string> libraries = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string root = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Valve\Steam", "SteamPath", null) as string;
            if (root == null) return libraries;
            libraries.Add(Path.GetFullPath(root));
            string index = Path.Combine(root, "steamapps\\libraryfolders.vdf");
            if (File.Exists(index))
                foreach (Match m in Regex.Matches(File.ReadAllText(index), "\"path\"\\s+\"([^\"]+)\""))
                    libraries.Add(Path.GetFullPath(m.Groups[1].Value.Replace("\\\\", "\\")));
            return libraries;
        }

        static List<AppItem> SteamGames()
        {
            List<AppItem> list = new List<AppItem>();
            foreach (string lib in SteamLibraries())
            {
                string apps = Path.Combine(lib, "steamapps");
                if (!Directory.Exists(apps)) continue;
                foreach (string file in Directory.GetFiles(apps, "appmanifest_*.acf"))
                {
                    string text = File.ReadAllText(file);
                    Match id = Regex.Match(text, "\"appid\"\\s+\"(\\d+)\""), name = Regex.Match(text, "\"name\"\\s+\"([^\"]+)\"");
                    if (!id.Success || !name.Success || id.Groups[1].Value == "228980") continue; // службовий пакет Steam
                    AppItem a = new AppItem();
                    a.Name = name.Groups[1].Value;
                    a.Run = "steam://rungameid/" + id.Groups[1].Value;
                    a.Game = true;
                    if (id.Groups[1].Value == "730") a.Process = "cs2";
                    list.Add(a);
                }
            }
            return list;
        }
    }

    // Список ігор і програм із пошуком.
    class AppPicker : Form
    {
        readonly List<AppItem> all;
        readonly TextBox search = new TextBox();
        readonly ListBox list = new ListBox();
        public AppItem Picked;

        public AppPicker(List<AppItem> items)
        {
            all = items;
            Ui.Prepare(this, "Що запускати?", 460, 520);
            StartPosition = FormStartPosition.CenterParent;
            MinimizeBox = MaximizeBox = ShowInTaskbar = false;
            search.Dock = list.Dock = DockStyle.Fill;
            list.IntegralHeight = false;
            search.TextChanged += delegate { Fill(); };
            list.DoubleClick += delegate { Take(); };
            Button ok = Ui.Button("Вибрати", delegate { Take(); });
            Button file = Ui.Button("Інший файл…", delegate { Browse(); });
            Button cancel = Ui.Button("Скасувати", null);
            cancel.DialogResult = DialogResult.Cancel;
            TableLayoutPanel t = Ui.Column(2, Ui.Label("Пошук", false), search, list, Ui.Row(ok, file, cancel));
            t.Padding = new Padding(12);
            Controls.Add(t);
            AcceptButton = ok;
            CancelButton = cancel;
            Fill();
        }

        void Fill()
        {
            string q = search.Text.Trim();
            list.BeginUpdate();
            list.Items.Clear();
            foreach (AppItem a in all)
                if (a.Name.IndexOf(q, StringComparison.CurrentCultureIgnoreCase) >= 0) list.Items.Add(a);
            if (list.Items.Count > 0) list.SelectedIndex = 0;
            list.EndUpdate();
        }

        void Take()
        {
            Picked = list.SelectedItem as AppItem;
            if (Picked != null) DialogResult = DialogResult.OK;
        }

        void Browse()
        {
            using (OpenFileDialog d = new OpenFileDialog())
            {
                d.Title = "Вибери програму або файл";
                d.Filter = "Програми|*.exe;*.lnk;*.bat;*.cmd;*.url|Усі файли|*.*";
                d.DereferenceLinks = false;
                if (d.ShowDialog(this) != DialogResult.OK) return;
                Picked = new AppItem();
                Picked.Name = Path.GetFileNameWithoutExtension(d.FileName);
                Picked.Run = d.FileName;
                if (d.FileName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) Picked.Process = Picked.Name;
                DialogResult = DialogResult.OK;
            }
        }
    }

    class EditorForm : Form
    {
        static EditorForm open;

        readonly string path;
        List<Dictionary<string, object>> commands;
        readonly ListBox list = new ListBox();
        readonly TextBox title = new TextBox();
        readonly TextBox words = new TextBox();
        readonly ComboBox process = new ComboBox();
        readonly ListBox steps = new ListBox();
        readonly Panel right = new Panel();
        readonly Button save;
        bool loading, dirty;

        public static void Open(string file)
        {
            if (open != null) { open.WindowState = FormWindowState.Normal; open.Activate(); return; }
            List<Dictionary<string, object>> commands;
            try { commands = Program.LoadCommands(); }
            catch (Exception e)
            {
                // Зламаний файл не перезаписуємо: у ньому можуть бути команди користувача.
                MessageBox.Show(e.Message + "\n\nЗараз відкрию файл у блокноті, щоб його можна було виправити.", "PcBot");
                Program.OpenInNotepad("commands.json");
                return;
            }
            open = new EditorForm(file, commands);
            open.FormClosed += delegate { open = null; };
            open.Show();
            open.Activate();
        }

        public EditorForm(string file, List<Dictionary<string, object>> items)
        {
            path = file;
            commands = items;
            Ui.Prepare(this, "PcBot: мої команди", 820, 560);
            MinimumSize = new Size(700, 480);

            list.Dock = title.Dock = words.Dock = process.Dock = steps.Dock = right.Dock = DockStyle.Fill;
            list.IntegralHeight = steps.IntegralHeight = false;
            list.SelectedIndexChanged += delegate { if (!loading) ShowCommand(); };
            title.TextChanged += delegate { if (!loading) { Current["title"] = title.Text; RefreshName(); Changed(); } };
            words.TextChanged += delegate { if (!loading) { Current["words"] = Split(words.Text); Changed(); } };
            process.TextChanged += delegate { if (!loading) { Current["process"] = Split(process.Text); Changed(); } };
            process.DropDown += delegate { process.Items.Clear(); process.Items.AddRange(Apps.RunningNames()); };
            steps.DoubleClick += delegate { EditStep(); };

            TableLayoutPanel left = Ui.Column(1,
                Ui.Label("Кнопки в боті", false), list,
                Ui.Row(Ui.Button("＋ Програма чи гра", delegate { AddApp(); }), Ui.Button("＋ Сценарій", delegate { AddEmpty(); })),
                Ui.Row(Ui.Button("▲", delegate { MoveCommand(-1); }), Ui.Button("▼", delegate { MoveCommand(1); }),
                    Ui.Button("Видалити", delegate { RemoveCommand(); })));

            Button add = Ui.Button("＋ Додати крок ▾", null);
            ContextMenuStrip menu = StepMenu();
            add.Click += delegate { menu.Show(add, new Point(0, add.Height)); };

            right.Controls.Add(Ui.Column(8,
                Ui.Label("Назва кнопки", false), title,
                Ui.Label("Як ще її називати в чаті, через кому (наприклад: кс, контра)", false), words,
                Ui.Label("Що закривати на «закрий …»", false), process,
                Ui.Label("Що робити, по черзі", false), Ui.Label("Подвійний клік змінює крок", true), steps,
                Ui.Row(add, Ui.Button("▲", delegate { MoveStep(-1); }), Ui.Button("▼", delegate { MoveStep(1); }),
                    Ui.Button("Прибрати", delegate { RemoveStep(); }), Ui.Button("▶ Спробувати", delegate { Try(); }))));

            save = Ui.Button("Зберегти", delegate { Save(); });
            save.Enabled = false;

            TableLayoutPanel body = new TableLayoutPanel();
            body.Dock = DockStyle.Fill;
            body.Padding = new Padding(12, 6, 12, 6);
            body.ColumnCount = 2;
            body.RowCount = 2;
            body.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 40));
            body.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 60));
            body.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            body.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            left.Margin = new Padding(0, 0, 12, 0);
            body.Controls.Add(left, 0, 0);
            body.Controls.Add(right, 1, 0);
            FlowLayoutPanel bottom = Ui.Row(Ui.Button("Закрити", delegate { Close(); }), save);
            bottom.FlowDirection = FlowDirection.RightToLeft;
            body.Controls.Add(bottom, 0, 1);
            body.SetColumnSpan(bottom, 2);
            Controls.Add(body);

            FormClosing += OnClosingForm;
            FillList(0);
        }

        // ------------------------------------------------------------ список

        Dictionary<string, object> Current { get { return commands[list.SelectedIndex]; } }

        static string TitleOf(Dictionary<string, object> c)
        {
            string t = Program.Str(c, "title");
            return string.IsNullOrWhiteSpace(t) ? "(без назви)" : t;
        }

        void FillList(int select)
        {
            loading = true;
            list.Items.Clear();
            foreach (Dictionary<string, object> c in commands) list.Items.Add(TitleOf(c));
            if (commands.Count > 0) list.SelectedIndex = Math.Max(0, Math.Min(select, commands.Count - 1));
            loading = false;
            ShowCommand();
        }

        void RefreshName()
        {
            loading = true;
            list.Items[list.SelectedIndex] = TitleOf(Current);
            loading = false;
        }

        void ShowCommand()
        {
            right.Visible = list.SelectedIndex >= 0;
            if (!right.Visible) return;
            loading = true;
            title.Text = Program.Str(Current, "title") ?? Program.Str(Current, "id");
            words.Text = string.Join(", ", Program.Strings(Current, "words"));
            process.Text = string.Join(", ", Program.Strings(Current, "process"));
            loading = false;
            FillSteps(0);
        }

        void Changed() { dirty = true; save.Enabled = true; }

        static object[] Split(string text)
        {
            return text.Split(',').Select(w => w.Trim()).Where(w => w.Length > 0).Cast<object>().ToArray();
        }

        public void Add(string name, string proc, params object[] firstSteps)
        {
            Dictionary<string, object> c = new Dictionary<string, object>();
            c["id"] = "c" + Guid.NewGuid().ToString("N").Substring(0, 10);
            c["title"] = name;
            c["words"] = new object[0];
            c["process"] = proc == null ? new object[0] : new object[] { proc };
            c["steps"] = firstSteps;
            commands.Add(c);
            FillList(commands.Count - 1);
            Changed();
        }

        void AddApp()
        {
            AppItem a = PickApp();
            if (a != null) Add(a.ToString(), a.Process, RunStep(a));
        }

        void AddEmpty()
        {
            Add("Новий сценарій", null);
            title.Focus();
            title.SelectAll();
        }

        void RemoveCommand()
        {
            int i = list.SelectedIndex;
            if (i < 0) return;
            if (MessageBox.Show(this, "Видалити «" + TitleOf(Current) + "»?", "PcBot", MessageBoxButtons.YesNo) != DialogResult.Yes) return;
            commands.RemoveAt(i);
            FillList(i);
            Changed();
        }

        void MoveCommand(int by)
        {
            int i = list.SelectedIndex, to = i + by;
            if (i < 0 || to < 0 || to >= commands.Count) return;
            Dictionary<string, object> c = commands[i];
            commands.RemoveAt(i);
            commands.Insert(to, c);
            FillList(to);
            Changed();
        }

        // ------------------------------------------------------------- кроки

        List<object> Steps()
        {
            object o;
            return Current.TryGetValue("steps", out o) && o is object[] ? new List<object>((object[])o) : new List<object>();
        }

        void SetSteps(List<object> s, int select)
        {
            Current["steps"] = s.ToArray();
            FillSteps(select);
            Changed();
        }

        void FillSteps(int select)
        {
            steps.Items.Clear();
            int n = 1;
            foreach (object o in Steps()) steps.Items.Add(n++ + ". " + Describe(o as Dictionary<string, object>));
            if (steps.Items.Count > 0) steps.SelectedIndex = Math.Max(0, Math.Min(select, steps.Items.Count - 1));
        }

        static readonly string[,] Media = { { "playpause", "Музика: пауза або грати" }, { "next", "Музика: наступний трек" }, { "prev", "Музика: попередній трек" } };
        static readonly string[,] Powers = { { "sleep", "Приспати ПК" }, { "lock", "Заблокувати екран" }, { "shutdown", "Вимкнути ПК" }, { "restart", "Перезавантажити ПК" } };

        static string NameIn(string[,] table, string key)
        {
            for (int i = 0; i < table.GetLength(0); i++) if (table[i, 0] == key) return table[i, 1];
            return key;
        }

        public static string Describe(Dictionary<string, object> s)
        {
            if (s == null) return "(незрозумілий крок)";
            if (Program.Str(s, "run") != null)
                return "Запустити: " + (Program.Str(s, "name") ?? (Program.Str(s, "run") + " " + Program.Str(s, "args")).Trim());
            if (Program.Str(s, "close") != null) return "Закрити: " + Program.Str(s, "close");
            if (Program.Str(s, "kill") != null) return "Закрити примусово: " + Program.Str(s, "kill");
            if (s.ContainsKey("wait")) return "Зачекати " + s["wait"] + " с";
            if (Program.Str(s, "wait_exit") != null) return "Дочекатися, поки закриється: " + Program.Str(s, "wait_exit");
            if (Program.Str(s, "show") != null) return "Показати напис: " + Program.Str(s, "show");
            if (s.ContainsKey("volume")) return "Гучність " + s["volume"] + "%";
            if (Program.Str(s, "media") != null) return NameIn(Media, Program.Str(s, "media"));
            if (Program.Str(s, "power") != null) return NameIn(Powers, Program.Str(s, "power"));
            return "(незрозумілий крок)";
        }

        static Dictionary<string, object> One(string key, object value)
        {
            Dictionary<string, object> d = new Dictionary<string, object>();
            d[key] = value;
            return d;
        }

        public static Dictionary<string, object> RunStep(AppItem a)
        {
            Dictionary<string, object> d = One("run", a.Run);
            if (!string.IsNullOrEmpty(a.Args)) d["args"] = a.Args;
            d["name"] = a.Name;
            return d;
        }

        AppItem PickApp()
        {
            Cursor = Cursors.WaitCursor;
            List<AppItem> all = Apps.All();
            Cursor = Cursors.Default;
            using (AppPicker p = new AppPicker(all)) return p.ShowDialog(this) == DialogResult.OK ? p.Picked : null;
        }

        ContextMenuStrip StepMenu()
        {
            ContextMenuStrip m = new ContextMenuStrip();
            m.Font = Ui.Font;
            m.Items.Add("Запустити програму чи гру…", null, delegate { AddStep(AskApp()); });
            m.Items.Add("Відкрити сайт, файл або папку…", null, delegate { AddStep(AskOpen(null)); });
            m.Items.Add("Закрити програму…", null, delegate { AddStep(AskClose("close", null)); });
            m.Items.Add("Закрити примусово…", null, delegate { AddStep(AskClose("kill", null)); });
            m.Items.Add(new ToolStripSeparator());
            m.Items.Add("Зачекати…", null, delegate { AddStep(AskWait(5)); });
            m.Items.Add("Дочекатися, поки гра закриється…", null, delegate { AddStep(AskWaitExit(FirstProcess())); });
            m.Items.Add("Показати напис на екрані…", null, delegate { AddStep(AskShow(null)); });
            m.Items.Add("Гучність…", null, delegate { AddStep(AskVolume(50)); });
            m.Items.Add(new ToolStripSeparator());
            for (int i = 0; i < Media.GetLength(0); i++) AddFixed(m, "media", Media[i, 0], Media[i, 1]);
            m.Items.Add(new ToolStripSeparator());
            for (int i = 0; i < Powers.GetLength(0); i++) AddFixed(m, "power", Powers[i, 0], Powers[i, 1]);
            return m;
        }

        void AddFixed(ContextMenuStrip m, string key, string value, string text)
        {
            m.Items.Add(text, null, delegate { AddStep(One(key, value)); });
        }

        Dictionary<string, object> AskApp()
        {
            AppItem a = PickApp();
            return a == null ? null : RunStep(a);
        }

        Dictionary<string, object> AskOpen(string old)
        {
            string s = Ui.AskText(this, "Відкрити", "Адреса сайту або шлях до файлу чи папки", old);
            if (s == null) return null;
            if (!s.Contains("://") && Regex.IsMatch(s, @"^[\w-]+(\.[\w-]+)+(/\S*)?$") && !File.Exists(s)
                && !Regex.IsMatch(s, @"\.(exe|bat|cmd|lnk)$", RegexOptions.IgnoreCase)) s = "https://" + s;
            return One("run", s);
        }

        Dictionary<string, object> AskClose(string key, string old)
        {
            string s = Ui.AskProcess(this, "Закрити програму", old);
            return s == null ? null : One(key, s);
        }

        Dictionary<string, object> AskWait(int old)
        {
            int? n = Ui.AskNumber(this, "Зачекати", "Скільки секунд?", old, 1, 60);
            return n == null ? null : One("wait", n.Value);
        }

        string FirstProcess() { return Program.Strings(Current, "process").FirstOrDefault(); }

        Dictionary<string, object> AskWaitExit(string old)
        {
            string s = Ui.AskProcess(this, "Дочекатися закриття", old);
            return s == null ? null : One("wait_exit", s);
        }

        Dictionary<string, object> AskShow(string old)
        {
            string s = Ui.AskText(this, "Напис на екрані", "Що написати?", old);
            return s == null ? null : One("show", s);
        }

        Dictionary<string, object> AskVolume(int old)
        {
            int? n = Ui.AskNumber(this, "Гучність", "Скільки відсотків?", old, 0, 100);
            return n == null ? null : One("volume", n.Value);
        }

        public void AddStep(Dictionary<string, object> step)
        {
            if (step == null || list.SelectedIndex < 0) return;
            List<object> s = Steps();
            s.Add(step);
            SetSteps(s, s.Count - 1);
        }

        void EditStep()
        {
            int i = steps.SelectedIndex;
            if (i < 0) return;
            List<object> all = Steps();
            Dictionary<string, object> s = all[i] as Dictionary<string, object>, changed = null;
            if (s == null) return;
            if (Program.Str(s, "name") != null) changed = AskApp();
            else if (Program.Str(s, "run") != null)
            {
                changed = AskOpen(Program.Str(s, "run"));
                if (changed != null && Program.Str(s, "args") != null) changed["args"] = s["args"];
            }
            else if (Program.Str(s, "close") != null) changed = AskClose("close", Program.Str(s, "close"));
            else if (Program.Str(s, "kill") != null) changed = AskClose("kill", Program.Str(s, "kill"));
            else if (Program.Str(s, "wait_exit") != null) changed = AskWaitExit(Program.Str(s, "wait_exit"));
            else if (Program.Str(s, "show") != null) changed = AskShow(Program.Str(s, "show"));
            else if (s.ContainsKey("wait")) changed = AskWait(Program.Num(s, "wait", 5));
            else if (s.ContainsKey("volume")) changed = AskVolume(Program.Num(s, "volume", 50));
            if (changed == null) return;
            all[i] = changed;
            SetSteps(all, i);
        }

        void RemoveStep()
        {
            int i = steps.SelectedIndex;
            if (i < 0) return;
            List<object> s = Steps();
            s.RemoveAt(i);
            SetSteps(s, i);
        }

        void MoveStep(int by)
        {
            int i = steps.SelectedIndex, to = i + by;
            List<object> s = Steps();
            if (i < 0 || to < 0 || to >= s.Count) return;
            object o = s[i];
            s.RemoveAt(i);
            s.Insert(to, o);
            SetSteps(s, to);
        }

        void Try()
        {
            Dictionary<string, object> c = Current;
            if (Steps().Any(o => o is Dictionary<string, object> && Program.Str((Dictionary<string, object>)o, "power") != null)
                && MessageBox.Show(this, "Ця команда присипляє, блокує або вимикає ПК. Справді виконати зараз?", "PcBot",
                    MessageBoxButtons.YesNo) != DialogResult.Yes) return;
            Program.NewThread(delegate
            {
                try
                {
                    Reply r = Program.RunSteps(c);
                    if (r.After != null) r.After();
                }
                catch (Exception e) { MessageBox.Show(e.Message, "PcBot"); }
            }).Start();
        }

        // -------------------------------------------------------- збереження

        public bool Save()
        {
            for (int i = 0; i < commands.Count; i++)
            {
                object s;
                string problem = string.IsNullOrWhiteSpace(Program.Str(commands[i], "title")) ? "Дай кнопці назву."
                    : !commands[i].TryGetValue("steps", out s) || !(s is object[]) || ((object[])s).Length == 0
                        ? "У «" + TitleOf(commands[i]) + "» немає жодного кроку. Додай, що вона має робити." : null;
                if (problem == null) continue;
                list.SelectedIndex = i;
                MessageBox.Show(this, problem, "PcBot");
                return false;
            }
            try
            {
                string tmp = path + ".tmp";
                File.WriteAllText(tmp, Json.Pretty(commands.Cast<object>().ToArray(), 0) + "\r\n", new UTF8Encoding(false));
                if (File.Exists(path)) File.Replace(tmp, path, path + ".bak");
                else File.Move(tmp, path);
            }
            catch (Exception e)
            {
                MessageBox.Show(this, "Не вдалося зберегти: " + e.Message, "PcBot");
                return false;
            }
            dirty = save.Enabled = false;
            return true;
        }

        void OnClosingForm(object sender, FormClosingEventArgs e)
        {
            if (!dirty) return;
            DialogResult r = MessageBox.Show(this, "Зберегти зміни?", "PcBot", MessageBoxButtons.YesNoCancel);
            if (r == DialogResult.Cancel || (r == DialogResult.Yes && !Save())) e.Cancel = true;
        }
    }

    // JavaScriptSerializer пише все одним рядком, а файл має лишатися читабельним.
    static class Json
    {
        public static string Pretty(object value, int depth)
        {
            string pad = new string(' ', depth * 2 + 2), end = "\r\n" + new string(' ', depth * 2);
            Dictionary<string, object> d = value as Dictionary<string, object>;
            if (d != null)
                return d.Count == 0 ? "{}" : "{\r\n" + string.Join(",\r\n",
                    d.Select(p => pad + Quote(p.Key) + ": " + Pretty(p.Value, depth + 1))) + end + "}";
            object[] a = value as object[];
            if (a != null)
                return a.Length == 0 ? "[]" : "[\r\n" + string.Join(",\r\n", a.Select(v => pad + Pretty(v, depth + 1))) + end + "]";
            if (value == null) return "null";
            if (value is bool) return (bool)value ? "true" : "false";
            if (value is string) return Quote((string)value);
            return Convert.ToString(value, CultureInfo.InvariantCulture);
        }

        static string Quote(string s)
        {
            StringBuilder b = new StringBuilder("\"");
            foreach (char ch in s)
            {
                if (ch == '"' || ch == '\\') b.Append('\\').Append(ch);
                else if (ch < ' ') b.Append("\\u").Append(((int)ch).ToString("x4"));
                else b.Append(ch);
            }
            return b.Append('"').ToString();
        }
    }
}
