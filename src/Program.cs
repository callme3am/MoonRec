// Точка входа: трей, горячие клавиши, настройки.
using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: AssemblyTitle("MoonRec")]
[assembly: AssemblyProduct("MoonRec")]
[assembly: AssemblyDescription("MoonRec — запись экрана")]
[assembly: AssemblyVersion("1.0.0.0")]
[assembly: AssemblyFileVersion("1.0.0.0")]

namespace MoonRec
{
    sealed class Settings
    {
        public static readonly int[] FpsList = { 30, 60, 120 }, MbitList = { 10, 20, 35, 50 };
        public int Fps = 60, Mbit = 20, MicKey = 0x14;
        public bool Hevc, SystemSound = true, ShowBadge = true, CpuOnly;
        public MicMode Mic = MicMode.Off;
        public string Folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "MoonRec");
        string file;

        public Settings Copy() { return (Settings)MemberwiseClone(); }

        public static Settings Load(string file)
        {
            var s = new Settings { file = file };
            if (!File.Exists(file)) return s;
            foreach (string line in File.ReadAllLines(file))
            {
                int p = line.IndexOf('='); if (p < 1) continue;
                string k = line.Substring(0, p).Trim(), v = line.Substring(p + 1).Trim(); int n; int.TryParse(v, out n);
                if (k == "fps" && Array.IndexOf(FpsList, n) >= 0) s.Fps = n;
                else if (k == "mbit" && Array.IndexOf(MbitList, n) >= 0) s.Mbit = n;
                else if (k == "hevc") s.Hevc = n == 1;
                else if (k == "sound") s.SystemSound = n == 1;
                else if (k == "mic" && n >= 0 && n <= 2) s.Mic = (MicMode)n;
                else if (k == "mickey" && n > 0 && n < 256) s.MicKey = n;
                else if (k == "badge") s.ShowBadge = n == 1;
                else if (k == "cpu") s.CpuOnly = n == 1;
                else if (k == "folder" && v != "") s.Folder = v;
            }
            return s;
        }

        public void Save()
        {
            if (file == null) return;
            var sb = new StringBuilder();
            sb.AppendLine("fps=" + Fps).AppendLine("mbit=" + Mbit).AppendLine("hevc=" + (Hevc ? 1 : 0)).AppendLine("sound=" + (SystemSound ? 1 : 0))
              .AppendLine("mic=" + (int)Mic).AppendLine("mickey=" + MicKey).AppendLine("badge=" + (ShowBadge ? 1 : 0)).AppendLine("cpu=" + (CpuOnly ? 1 : 0)).AppendLine("folder=" + Folder);
            try { File.WriteAllText(file, sb.ToString(), Encoding.UTF8); } catch (Exception e) { Log.Write("настройки: " + e.Message); }
        }
    }

    sealed class App : NativeWindow
    {
        public readonly Settings Settings; public readonly Engine Engine = new Engine();
        public bool Saving;
        int busy;
        public bool Busy { get { return busy > 0; } }

        readonly SynchronizationContext ui;
        readonly NotifyIcon tray = new NotifyIcon();
        readonly Icon idleIcon, recIcon;
        readonly string[] keyNames = new string[5];
        Task queue = Task.FromResult(0);
        Panel panel; Toast toast; Badge badge;
        DateTime closedAt; bool wasRecording; IntPtr monitor; Point where;

        // 0 запись, 1 снимок, 2 повтор, 3 сохранить повтор, 4 панель
        static readonly int[,] Keys_ = { { 1, 0x78 }, { 1, 0x70 }, { 5, 0x79 }, { 1, 0x79 }, { 1, 0x5A } };
        static readonly string[] KeyText = { "F9", "F1", "F10", "F10", "Z" };

        public App(string dataDir, bool quiet)
        {
            ui = new WindowsFormsSynchronizationContext();
            SynchronizationContext.SetSynchronizationContext(ui);
            Settings = Settings.Load(Path.Combine(dataDir, "settings.ini"));
            Engine.DataDir = dataDir;
            Engine.Failed = text => ui.Post(delegate { Broken(text); }, null);

            CreateHandle(new CreateParams { Parent = (IntPtr)(-3) });
            for (int i = 0; i < 5; i++)
            {
                int mod = Keys_[i, 0], vk = Keys_[i, 1];
                if (RegisterHotKey(Handle, i, mod | 0x4000, vk)) keyNames[i] = ((mod & 4) != 0 ? "Alt+Shift+" : "Alt+") + KeyText[i];
                else if (RegisterHotKey(Handle, i, mod | 2 | 0x4000, vk)) keyNames[i] = ((mod & 4) != 0 ? "Ctrl+Alt+Shift+" : "Ctrl+Alt+") + KeyText[i];
                else keyNames[i] = "";
            }
            Log.Write("клавиши: " + string.Join(", ", keyNames));

            int size = SystemInformation.SmallIconSize.Width;
            idleIcon = MakeIcon(size, false); recIcon = MakeIcon(size, true);
            try { SetPreferredAppMode(2); } catch { }
            tray.Icon = idleIcon; tray.Text = "MoonRec";
            tray.MouseClick += (o, e) => { if (e.Button == MouseButtons.Left) TogglePanel(); };
            var record = new MenuItem("", delegate { ToggleRecord(); });
            var menu = new ContextMenu(new[] {
                record, new MenuItem("Открыть MoonRec", delegate { OpenPanel(); }), new MenuItem("Папка с записями", delegate { OpenFolder(); }),
                new MenuItem("-"), new MenuItem("Выход", delegate { Exit(); }) });
            menu.Popup += delegate { record.Text = Engine.Recording ? "Остановить запись" : "Начать запись"; };
            tray.ContextMenu = menu;
            tray.Visible = true;

            SystemEvents.SessionEnding += delegate { Finish(); };
            SystemEvents.PowerModeChanged += (o, e) => { if (e.Mode == PowerModes.Suspend) Finish(); };
            Recover(dataDir);
            if (!quiet) ui.Post(delegate { OpenPanel(); }, null);
        }

        static Icon MakeIcon(int size, bool rec) { using (var b = Look.Logo(size, rec)) return Icon.FromHandle(b.GetHicon()); }
        public string KeyName(int i) { return keyNames[i]; }
        public static string Time(TimeSpan t) { return t.TotalHours >= 1 ? string.Format("{0}:{1:00}:{2:00}", (int)t.TotalHours, t.Minutes, t.Seconds) : string.Format("{0:00}:{1:00}", t.Minutes, t.Seconds); }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == 0x312)
            {
                switch ((int)m.WParam) { case 0: ToggleRecord(); break; case 1: Screenshot(); break; case 2: ToggleReplay(); break; case 3: SaveReplay(); break; case 4: TogglePanel(); break; }
                return;
            }
            base.WndProc(ref m);
        }

        // Запуск и остановка занимают доли секунды, поэтому идут по очереди вне окна
        void Work(Action job, Action done)
        {
            busy++; Refresh();
            queue = queue.ContinueWith(delegate
            {
                Exception error = null;
                try { job(); } catch (Exception e) { error = e; Log.Write("ошибка: " + e); }
                ui.Post(delegate
                {
                    busy--;
                    if (error != null) Say("Не получилось", error.Message, null); else done();
                    Refresh();
                }, null);
            }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
        }

        void Aim() { where = Cursor.Position; monitor = Look.MonitorFromPoint(where, 2); }

        public void ToggleRecord()
        {
            if (Busy) return;
            if (Engine.Recording) { StopRecord(); return; }
            Aim();
            Settings s = Settings.Copy();
            bool shown = HidePanel();
            Work(delegate { if (shown) Thread.Sleep(100); Engine.StartRecord(s, monitor); }, delegate
            {
                wasRecording = true;
                if (Engine.Notice != null) Say("Запись идёт", Engine.Notice, null);
                else if (!Settings.ShowBadge) Say("Запись идёт", null, null);
                Beep_("Speech On.wav");
            });
        }

        void StopRecord()
        {
            string path = null; wasRecording = false;
            Work(delegate { path = Engine.StopRecord(); }, delegate
            {
                if (path == null) Say("Запись не сохранена", "Ни одного кадра не записано", null); else Saved("Видео сохранено", path);
            });
        }

        public void ToggleReplay()
        {
            if (Busy) return;
            if (Engine.Replaying) { Work(Engine.StopReplay, delegate { Say("Повтор выключен", null, null); }); return; }
            Aim(); Settings s = Settings.Copy();
            Work(delegate { Engine.StartReplay(s, monitor); }, delegate { Say("Повтор включён", Engine.Notice ?? "Сохранить последние 5 минут: " + keyNames[3], null); });
        }

        public void SaveReplay()
        {
            if (Saving) return;
            if (!Engine.Replaying) { Say("Повтор выключен", "Включить: " + keyNames[2], null); return; }
            Saving = true; Refresh();
            string folder = Settings.Folder;
            Task.Run(delegate
            {
                string path = null, error = null;
                try { path = Engine.SaveReplay(folder); } catch (Exception e) { error = e.Message; Log.Write("повтор: " + e); }
                ui.Post(delegate
                {
                    Saving = false; Refresh();
                    if (path != null) Saved("Повтор сохранён", path); else Say("Повтор не сохранён", error ?? "Пока нечего сохранять", null);
                }, null);
            });
        }

        // Панель видна при захвате, поэтому перед снимком и записью убираем её и даём экрану обновиться
        bool HidePanel()
        {
            if (panel == null) return false;
            panel.Close();
            return true;
        }

        public void Screenshot()
        {
            Aim(); string folder = Settings.Folder, path = null;
            if (Busy) return;
            bool shown = HidePanel();
            Work(delegate { if (shown) Thread.Sleep(100); path = Engine.Screenshot(folder, monitor); }, delegate { Saved("Снимок сохранён", path); });
        }

        void Saved(string title, string path)
        {
            Say(title, Path.GetFileName(path), delegate { Process.Start("explorer.exe", "/select,\"" + path + "\""); });
            Beep_("Speech Off.wav");
        }

        void Broken(string text)
        {
            bool again = wasRecording; wasRecording = false;
            Refresh();
            Say(again ? "Запись прервалась, файл сохранён" : "Повтор остановлен", text, null);
        }

        // ---------- окна ----------

        public void Say(string title, string text, Action click)
        {
            if (toast != null) toast.Close();
            var t = toast = new Toast(title, text, click, badge != null);
            t.FormClosed += delegate { if (toast == t) toast = null; };
            t.Show();
        }

        // В полноэкранной игре сообщений не видно, поэтому там отвечаем коротким звуком
        static bool Exclusive() { int s; return SHQueryUserNotificationState(out s) == 0 && s == 3; }
        static void Beep_(string name)
        {
            if (!Exclusive()) return;
            string f = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Media", name);
            if (File.Exists(f)) PlaySoundW(f, IntPtr.Zero, 0x20001 | 2);
        }

        void TogglePanel()
        {
            if (panel != null) panel.Close();
            else if ((DateTime.UtcNow - closedAt).TotalMilliseconds > 250) OpenPanel(); // щелчок по трею сам закрывает панель
        }

        public void OpenPanel()
        {
            if (panel != null) { panel.Activate(); return; }
            if (Exclusive()) { Beep_("Windows Notify.wav"); return; }
            if (toast != null) toast.Close();
            var p = panel = new Panel(this);
            p.FormClosed += delegate { if (panel == p) panel = null; closedAt = DateTime.UtcNow; };
            p.Show(); SetForegroundWindow(p.Handle); p.Activate();
        }

        public void OpenFolder()
        {
            try { Directory.CreateDirectory(Settings.Folder); Process.Start("explorer.exe", "\"" + Settings.Folder + "\""); }
            catch (Exception e) { Say("Папка недоступна", e.Message, null); }
        }

        void Refresh()
        {
            Icon want = Engine.Recording ? recIcon : idleIcon;
            if (tray.Icon != want) { tray.Icon = want; tray.Text = Engine.Recording ? "MoonRec: идёт запись" : "MoonRec"; }
            UpdateBadge();
            if (panel != null) panel.Invalidate();
        }

        public void UpdateBadge()
        {
            bool want = Engine.Recording && Settings.ShowBadge;
            if (want && badge == null) { badge = new Badge(Engine, where); badge.Show(); }
            else if (!want && badge != null) { badge.Close(); badge = null; }
        }

        // ---------- запуск с Windows, выход, восстановление ----------

        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        bool? autostart;
        public bool Autostart
        {
            get
            {
                if (autostart == null) using (var k = Registry.CurrentUser.OpenSubKey(RunKey))
                    autostart = k != null && ((k.GetValue("MoonRec") as string) ?? "").IndexOf(Application.ExecutablePath, StringComparison.OrdinalIgnoreCase) >= 0;
                return autostart.Value;
            }
            set
            {
                using (var k = Registry.CurrentUser.CreateSubKey(RunKey))
                    if (value) k.SetValue("MoonRec", "\"" + Application.ExecutablePath + "\" --tray"); else k.DeleteValue("MoonRec", false);
                autostart = value;
            }
        }

        void Recover(string dir)
        {
            string journal = Path.Combine(dir, "journal.tmp"), replay = Path.Combine(dir, "replay");
            try { if (Directory.Exists(replay)) Directory.Delete(replay, true); } catch { }
            if (!File.Exists(journal)) return;
            string path = null;
            Work(delegate { path = Mp4Writer.Recover(journal); }, delegate { if (path != null) Saved("Прерванная запись спасена", path); });
        }

        void Finish()
        {
            try { queue.Wait(10000); } catch { }
            try { Engine.StopRecord(); Engine.StopReplay(); } catch (Exception e) { Log.Write("выход: " + e); }
        }

        void Exit()
        {
            tray.Visible = false;
            if (panel != null) panel.Close();
            Finish();
            for (int i = 0; i < 5; i++) UnregisterHotKey(Handle, i);
            tray.Dispose();
            Application.Exit();
        }

        [DllImport("user32.dll")] static extern bool RegisterHotKey(IntPtr w, int id, int mod, int vk);
        [DllImport("user32.dll")] static extern bool UnregisterHotKey(IntPtr w, int id);
        [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr w);
        [DllImport("shell32.dll")] static extern int SHQueryUserNotificationState(out int state);
        [DllImport("winmm.dll", CharSet = CharSet.Unicode)] static extern bool PlaySoundW(string name, IntPtr module, int flags);
        [DllImport("uxtheme.dll", EntryPoint = "#135")] static extern int SetPreferredAppMode(int mode);
    }

    static class Program
    {
        [STAThread]
        static void Main(string[] args)
        {
            bool first;
            using (var signal = new EventWaitHandle(false, EventResetMode.AutoReset, "Local\\MoonRec.Show", out first))
            {
                if (!first) { signal.Set(); return; }   // уже запущена: просто открыть панель
                string dir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "data");
                try { Directory.CreateDirectory(dir); File.WriteAllBytes(Path.Combine(dir, "probe"), new byte[0]); File.Delete(Path.Combine(dir, "probe")); }
                catch { dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MoonRec"); Directory.CreateDirectory(dir); }
                Log.File_ = Path.Combine(dir, "log.txt");
                Application.EnableVisualStyles();
                Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
                Application.ThreadException += (o, e) => Log.Write("окно: " + e.Exception);
                AppDomain.CurrentDomain.UnhandledException += (o, e) => Log.Write("сбой программы: " + e.ExceptionObject);
                var app = new App(dir, Array.IndexOf(args, "--tray") >= 0);
                var ui = SynchronizationContext.Current;
                ThreadPool.RegisterWaitForSingleObject(signal, delegate { ui.Post(delegate { app.OpenPanel(); }, null); }, null, -1, false);
                Application.Run();
                GC.KeepAlive(app);
            }
        }
    }
}
