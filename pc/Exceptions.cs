// Винятки: поки запущено обраний процес (наприклад, гру), вибрані команди з телефона не виконуються.
// Процеси перевіряємо лише тоді, коли надійшла така команда, у простої нічого не працює.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;

namespace PcBot
{
    class ExceptionGroup
    {
        public string Key, Title, Reason;
        public string[] Commands;
    }

    static class Exceptions
    {
        public static readonly ExceptionGroup[] Groups =
        {
            new ExceptionGroup { Key = "run", Title = "Запуск програм, сценаріїв, файлів і посилань", Reason = "нічого не запускаю",
                Commands = new[] { "run", "open_saved", "open_url" } },
            new ExceptionGroup { Key = "screenshot", Title = "Скриншоти", Reason = "скриншотів не роблю", Commands = new[] { "screenshot" } },
            new ExceptionGroup { Key = "explore", Title = "Провідник", Reason = "Провідник не відкриваю", Commands = new[] { "explore" } },
        };

        // Списки замінюємо цілком, тому їх можна читати з будь-якого потоку.
        static volatile string[] processes = new string[0], blocked = new string[0];

        public static string[] Processes { get { return processes; } }
        public static string[] Blocked { get { return blocked; } }

        public static void Load(Dictionary<string, object> config)
        {
            processes = Program.Strings(config, "exception_processes").Select(Clean).Where(p => p.Length > 0).ToArray();
            blocked = config.ContainsKey("exception_blocks") ? Program.Strings(config, "exception_blocks").ToArray()
                : Groups.Select(g => g.Key).ToArray();
        }

        public static void Save(IEnumerable<string> names, IEnumerable<string> keys)
        {
            string[] p = names.Select(Clean).Where(n => n.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(), b = keys.ToArray();
            Dictionary<string, object> c = Program.ReadConfig();
            c["exception_processes"] = p;
            c["exception_blocks"] = b;
            Program.WriteConfig(c);
            processes = p;
            blocked = b;
        }

        public static string Clean(string name)
        {
            name = (name ?? "").Trim();
            return name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? name.Substring(0, name.Length - 4) : name;
        }

        // null, якщо команду можна виконувати.
        public static Reply Check(string cmd, bool lookup)
        {
            if (processes.Length == 0) return null;
            ExceptionGroup g = Groups.FirstOrDefault(x => x.Commands.Contains(cmd));
            if (g == null || !blocked.Contains(g.Key)) return null;
            string running = processes.FirstOrDefault(Running);
            if (running == null) return null;
            // Бот лише приміряє, чи звичайне повідомлення не є назвою папки: хай іде своїм шляхом.
            if (lookup) return new Reply().Set("none", true);
            throw new UserError("Зараз запущено " + running + ", тому " + g.Reason + ". Змінити: значок PcBot біля годинника → «Винятки».");
        }

        static bool Running(string name)
        {
            Process[] all = Process.GetProcessesByName(name);
            foreach (Process p in all) p.Dispose();
            return all.Length > 0;
        }
    }

    class ExceptionsForm : Form
    {
        static ExceptionsForm open;
        readonly ListBox list = new ListBox();
        readonly CheckBox[] boxes;

        public static void Open()
        {
            if (open != null) { open.WindowState = FormWindowState.Normal; open.Activate(); return; }
            open = new ExceptionsForm();
            open.FormClosed += delegate { open = null; };
            open.Show();
            open.Activate();
        }

        public ExceptionsForm()
        {
            Ui.Prepare(this, "PcBot: винятки", 460, 420);
            MinimumSize = new Size(400, 380);
            MaximizeBox = false;
            list.Dock = DockStyle.Fill;
            list.IntegralHeight = false;
            list.Items.AddRange(Exceptions.Processes);
            list.KeyDown += delegate(object s, KeyEventArgs e) { if (e.KeyCode == Keys.Delete) RemoveSelected(); };

            boxes = Exceptions.Groups.Select(g =>
            {
                CheckBox b = new CheckBox();
                b.Text = g.Title;
                b.Tag = g.Key;
                b.AutoSize = true;
                b.Checked = Exceptions.Blocked.Contains(g.Key);
                b.CheckedChanged += delegate { Apply(); };
                return b;
            }).ToArray();

            Button close = Ui.Button("Закрити", delegate { Close(); });
            List<Control> rows = new List<Control>
            {
                Ui.Label("Поки запущено хоч одну з цих програм:", false), list,
                Ui.Row(Ui.Button("＋ Додати програму", delegate { Add(Ui.AskProcess(this, "Додати виняток", null)); }),
                    Ui.Button("Прибрати", delegate { RemoveSelected(); })),
                Ui.Label("не виконувати з телефона:", false)
            };
            rows.AddRange(boxes);
            rows.Add(Ui.Label("Зміни діють одразу. Решта команд працює завжди.", true));
            rows.Add(Ui.Row(close));
            TableLayoutPanel t = Ui.Column(1, rows.ToArray());
            t.Padding = new Padding(12, 6, 12, 6);
            Controls.Add(t);
        }

        internal void Add(string name)
        {
            name = Exceptions.Clean(name);
            if (name.Length == 0) return;
            int old = list.FindStringExact(name);
            if (old >= 0) { list.SelectedIndex = old; return; }
            list.SelectedIndex = list.Items.Add(name);
            Apply();
        }

        internal void RemoveSelected()
        {
            int i = list.SelectedIndex;
            if (i < 0) return;
            list.Items.RemoveAt(i);
            if (list.Items.Count > 0) list.SelectedIndex = Math.Min(i, list.Items.Count - 1);
            Apply();
        }

        void Apply()
        {
            try { Exceptions.Save(list.Items.Cast<string>(), boxes.Where(b => b.Checked).Select(b => (string)b.Tag)); }
            catch (Exception e) { MessageBox.Show(this, "Не вдалося зберегти: " + e.Message, "PcBot"); }
        }
    }
}
