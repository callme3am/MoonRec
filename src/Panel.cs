// Главная панель, короткие сообщения и значок записи.
using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;

namespace MoonRec
{
    sealed class Panel : GlassWindow
    {
        sealed class Item { public Rectangle R; public Action Do; }

        readonly App app;
        readonly List<Item> items = new List<Item>();
        int hover = -1, focus = -1;
        bool keys, waitKey, modal;
        Font big, normal, small; Bitmap logo;

        public Panel(App app) : base(false)
        {
            this.app = app;
            Screen s = Screen.FromPoint(Cursor.Position);
            K = Look.ScaleAt(Cursor.Position);
            int w = S(460), h = S(526);
            K *= Math.Min(1f, (s.WorkingArea.Height - 20f) / h);
            w = S(460); h = S(526);
            big = Face(17, true); normal = Face(14, false); small = Face(12, false); logo = Look.Logo(S(28), false);
            KeyPreview = true; Cursor = Cursors.Default;
            Place(new Rectangle(s.Bounds.X + (s.Bounds.Width - w) / 2, s.Bounds.Y + (s.Bounds.Height - h) / 2, w, h));
        }

        protected override void Dispose(bool d)
        {
            if (d) { big.Dispose(); normal.Dispose(); small.Dispose(); logo.Dispose(); }
            base.Dispose(d);
        }

        protected override void OnDeactivate(EventArgs e) { base.OnDeactivate(e); if (!modal) Close(); }

        // ---------- рисование ----------

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics; Look.Quality(g);
            items.Clear();
            Settings s = app.Settings; Engine en = app.Engine;
            int x = S(22), w = Width - x * 2, y = S(20);

            g.DrawImage(logo, x, y);
            Write(g, "MoonRec", big, Look.Text, new Rectangle(x + S(38), y, S(120), S(28)), StringAlignment.Near);
            string status = app.Busy ? "Минуту…" : en.Recording ? "Идёт запись" : en.Replaying ? "Повтор включён" : "Готов";
            Write(g, status, small, Look.Dim, new Rectangle(Width / 2, y, Width / 2 - x, S(28)), StringAlignment.Far);
            y += S(44);

            var r = new Rectangle(x, y, w, S(54));
            bool rec = en.Recording;
            int at = Add(r, app.ToggleRecord);
            Look.Fill(g, r, S(12), rec ? Color.FromArgb(at == hover ? 70 : 50, Look.Red) : at == hover ? Color.FromArgb(38, 172, 186) : Look.Accent);
            using (var b = new SolidBrush(rec ? Look.Red : Color.White))
                if (rec) g.FillRectangle(b, x + S(20), y + S(21), S(12), S(12)); else g.FillEllipse(b, x + S(19), y + S(20), S(14), S(14));
            Write(g, rec ? "Остановить  " + App.Time(en.Elapsed) : "Начать запись", big, Color.White, new Rectangle(x + S(46), y, w - S(150), r.Height), StringAlignment.Near);
            Write(g, app.KeyName(0), small, Color.FromArgb(210, 255, 255, 255), new Rectangle(x, y, w - S(18), r.Height), StringAlignment.Far);
            Focus(g, at, r, S(12));
            y += S(66);

            int gap = S(10), tw = (w - gap * 2) / 3;
            Tile(g, new Rectangle(x, y, tw, S(58)), "Повтор 5 минут", en.Replaying ? "Включён" : app.KeyName(2), en.Replaying, true, app.ToggleReplay);
            Tile(g, new Rectangle(x + tw + gap, y, tw, S(58)), app.Saving ? "Сохраняю…" : "Сохранить", app.KeyName(3), false, en.Replaying && !app.Saving, app.SaveReplay);
            Tile(g, new Rectangle(x + (tw + gap) * 2, y, w - (tw + gap) * 2, S(58)), "Снимок экрана", app.KeyName(1), false, true, app.Screenshot);
            y += S(72);

            bool free = !en.Active && !app.Busy;
            Choice(g, ref y, "Кадров в секунду", free, new[] { "30", "60", "120" }, Array.IndexOf(Settings.FpsList, s.Fps), i => s.Fps = Settings.FpsList[i]);
            Choice(g, ref y, "Качество, Мбит/с", free, new[] { "10", "20", "35", "50" }, Array.IndexOf(Settings.MbitList, s.Mbit), i => s.Mbit = Settings.MbitList[i]);
            Choice(g, ref y, "Формат", free, new[] { "H.264", "H.265" }, s.Hevc ? 1 : 0, i => s.Hevc = i == 1);
            Switch(g, ref y, "Звук системы", free, s.SystemSound, () => s.SystemSound = !s.SystemSound);
            string hold = waitKey ? "Нажмите…" : s.Mic == MicMode.Hold ? "Кнопка: " + KeyTitle(s.MicKey) : "По кнопке";
            Choice(g, ref y, "Микрофон", free, new[] { "Выкл", "Вкл", hold }, (int)s.Mic, i => { s.Mic = (MicMode)i; waitKey = i == 2; });
            Switch(g, ref y, "Значок во время записи", true, s.ShowBadge, () => { s.ShowBadge = !s.ShowBadge; app.UpdateBadge(); });
            Switch(g, ref y, "Запускать с Windows", true, app.Autostart, () => app.Autostart = !app.Autostart);

            y += S(6);
            int bw = S(84);
            Write(g, Short(g, s.Folder, w - bw * 2 - S(26)), small, Look.Dim, new Rectangle(x, y, w - bw * 2 - S(20), S(32)), StringAlignment.Near);
            Button(g, new Rectangle(x + w - bw * 2 - S(8), y, bw, S(32)), "Открыть", true, () => { Close(); app.OpenFolder(); });
            Button(g, new Rectangle(x + w - bw, y, bw, S(32)), "Сменить", !en.Recording, PickFolder);
        }

        int Add(Rectangle r, Action act) { items.Add(new Item { R = r, Do = act }); return items.Count - 1; }

        void Focus(Graphics g, int at, Rectangle r, int radius)
        {
            if (!keys || at != focus) return;
            using (var p = Look.Round(new RectangleF(r.X - 2, r.Y - 2, r.Width + 4, r.Height + 4), radius + 2)) using (var pen = new Pen(Color.FromArgb(190, Look.Text), 1.5f * K)) g.DrawPath(pen, p);
        }

        static void Write(Graphics g, string s, Font f, Color c, Rectangle r, StringAlignment a)
        {
            using (var b = new SolidBrush(c)) using (var sf = new StringFormat(StringFormatFlags.NoWrap) { Alignment = a, LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter })
                g.DrawString(s, f, b, r, sf);
        }

        string Short(Graphics g, string path, int width)
        {
            string s = path;
            while (s.Length > 4 && g.MeasureString("…" + s, small).Width > width) s = s.Substring(1);
            return s.Length == path.Length ? s : "…" + s;
        }

        void Tile(Graphics g, Rectangle r, string title, string sub, bool on, bool enabled, Action act)
        {
            int at = enabled ? Add(r, act) : -2;
            Look.Fill(g, r, S(11), on ? Color.FromArgb(at == hover ? 130 : 105, Look.Accent) : Color.FromArgb(at == hover ? 30 : 18, 255, 255, 255));
            Write(g, title, normal, Color.FromArgb(enabled ? 255 : 95, Look.Text), new Rectangle(r.X, r.Y + S(9), r.Width, S(22)), StringAlignment.Center);
            Write(g, sub, small, Color.FromArgb(enabled ? 255 : 95, on ? Look.Text : Look.Dim), new Rectangle(r.X, r.Y + S(30), r.Width, S(18)), StringAlignment.Center);
            Focus(g, at, r, S(11));
        }

        void Button(Graphics g, Rectangle r, string title, bool enabled, Action act)
        {
            int at = enabled ? Add(r, act) : -2;
            Look.Fill(g, r, S(9), Color.FromArgb(at == hover ? 34 : 20, 255, 255, 255));
            Write(g, title, small, Color.FromArgb(enabled ? 255 : 95, Look.Text), r, StringAlignment.Center);
            Focus(g, at, r, S(9));
        }

        void Choice(Graphics g, ref int y, string title, bool enabled, string[] names, int index, Action<int> set)
        {
            int h = S(30), x = S(22), right = Width - x;
            var sizes = new int[names.Length]; int total = 0;
            for (int i = 0; i < names.Length; i++) total += sizes[i] = Math.Max(S(48), (int)g.MeasureString(names[i], small).Width + S(16));
            Write(g, title, normal, Color.FromArgb(enabled ? 255 : 110, Look.Text), new Rectangle(x, y, right - total - x, h), StringAlignment.Near);
            var all = new Rectangle(right - total, y, total, h);
            Look.Fill(g, all, S(9), Color.FromArgb(18, 255, 255, 255));
            int cx = all.X;
            for (int i = 0; i < names.Length; i++)
            {
                int n = i; var r = new Rectangle(cx, y, sizes[i], h); cx += sizes[i];
                int at = enabled ? Add(r, () => set(n)) : -2;
                if (i == index) Look.Fill(g, r, S(9), Color.FromArgb(enabled ? 255 : 110, Look.Accent)); else if (at == hover) Look.Fill(g, r, S(9), Color.FromArgb(18, 255, 255, 255));
                Write(g, names[i], small, Color.FromArgb(enabled ? 255 : 110, i == index ? Color.White : Look.Dim), r, StringAlignment.Center);
                Focus(g, at, r, S(9));
            }
            y += S(38);
        }

        void Switch(Graphics g, ref int y, string title, bool enabled, bool on, Action act)
        {
            int h = S(30), x = S(22); int tw = S(40), th = S(22);
            Write(g, title, normal, Color.FromArgb(enabled ? 255 : 110, Look.Text), new Rectangle(x, y, S(300), h), StringAlignment.Near);
            var row = new Rectangle(x, y, Width - x * 2, h); var t = new Rectangle(Width - x - tw, y + (h - th) / 2, tw, th);
            int at = enabled ? Add(row, act) : -2;
            Look.Fill(g, t, th / 2f, on ? Color.FromArgb(enabled ? 255 : 110, Look.Accent) : Color.FromArgb(at == hover ? 52 : 38, 255, 255, 255));
            float d = th - S(6);
            using (var b = new SolidBrush(Color.FromArgb(enabled ? 255 : 130, 255, 255, 255))) g.FillEllipse(b, on ? t.Right - d - S(3) : t.X + S(3), t.Y + S(3), d, d);
            Focus(g, at, t, th / 2);
            y += S(38);
        }

        // ---------- мышь и клавиатура ----------

        int Hit(Point p) { for (int i = 0; i < items.Count; i++) if (items[i].R.Contains(p)) return i; return -1; }

        void Run(int i)
        {
            if (i < 0 || i >= items.Count) return;
            items[i].Do();
            if (IsDisposed) return;
            app.Settings.Save(); Invalidate();
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            int h = Hit(e.Location);
            if (h != hover) { hover = h; Cursor = h >= 0 ? Cursors.Hand : Cursors.Default; Invalidate(); }
        }
        protected override void OnMouseLeave(EventArgs e) { hover = -1; Invalidate(); }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            keys = false;
            if (waitKey && e.Button != MouseButtons.Left)
            {
                app.Settings.MicKey = e.Button == MouseButtons.Right ? 2 : e.Button == MouseButtons.Middle ? 4 : e.Button == MouseButtons.XButton1 ? 5 : 6;
                waitKey = false; app.Settings.Save(); Invalidate(); return;
            }
            waitKey = false;
            if (e.Button == MouseButtons.Left) Run(Hit(e.Location));
        }

        protected override bool ProcessCmdKey(ref Message m, Keys key)
        {
            Keys k = key & Keys.KeyCode;
            if (waitKey)
            {
                if (k != Keys.Escape) app.Settings.MicKey = (int)(k == Keys.Menu ? Keys.Menu : k);
                waitKey = false; app.Settings.Save(); Invalidate();
                return true;
            }
            if (k == Keys.Escape) { Close(); return true; }
            bool back = k == Keys.Left || k == Keys.Up || k == Keys.Tab && (key & Keys.Shift) != 0;
            if (back || k == Keys.Tab || k == Keys.Right || k == Keys.Down)
            {
                keys = true; focus = items.Count == 0 ? -1 : (focus + (back ? items.Count - 1 + (focus < 0 ? 1 : 0) : 1)) % items.Count;
                Invalidate(); return true;
            }
            if ((k == Keys.Enter || k == Keys.Space) && keys) { Run(focus); return true; }
            return base.ProcessCmdKey(ref m, key);
        }

        static string KeyTitle(int vk)
        {
            switch (vk) { case 2: return "правая"; case 4: return "колесо"; case 5: return "мышь 4"; case 6: return "мышь 5"; }
            var sb = new StringBuilder(40);
            int scan = MapVirtualKeyW(vk, 0) << 16;
            if (vk >= 33 && vk <= 46 || vk == 91 || vk == 92) scan |= 1 << 24;
            return GetKeyNameTextW(scan, sb, 40) > 0 ? sb.ToString() : ((Keys)vk).ToString();
        }

        // Обычное окно Windows для выбора папки
        void PickFolder()
        {
            modal = true;
            try
            {
                string path = Folders.Pick(Handle, app.Settings.Folder);
                if (path != null)
                {
                    try
                    {
                        string probe = Path.Combine(path, "moonrec" + Guid.NewGuid().ToString("N") + ".tmp");
                        File.WriteAllBytes(probe, new byte[1]); File.Delete(probe);
                        app.Settings.Folder = path;
                    }
                    catch { app.Say("Сюда нельзя сохранять", path, null); }
                }
            }
            finally { modal = false; Activate(); }
        }

        [DllImport("user32.dll")] static extern int MapVirtualKeyW(int code, int type);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetKeyNameTextW(int lparam, StringBuilder text, int size);
    }

    static unsafe class Folders
    {
        public static string Pick(IntPtr owner, string current)
        {
            IntPtr d = Com.Create(new Guid("DC1C5A9C-E88A-4dde-A5A1-60F82A20AEF7"), new Guid("d57c7288-d4ad-4768-be02-9d969532d960"), "Окно выбора не открылось");
            try
            {
                Com.Call(d, 9, 0x20 | 0x40);
                Guid iid = new Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe"); IntPtr item;
                if (Directory.Exists(current) && SHCreateItemFromParsingName(current, IntPtr.Zero, ref iid, out item) >= 0) { Com.Call(d, 12, (long)item); Com.Free(ref item); }
                if (Com.Call(d, 3, (long)owner) < 0) return null;
                IntPtr res = IntPtr.Zero, text = IntPtr.Zero;
                if (Com.Call(d, 20, (long)&res) < 0) return null;
                string path = null;
                if (Com.Call(res, 5, 0x80058000L, (long)&text) >= 0) { path = Marshal.PtrToStringUni(text); Marshal.FreeCoTaskMem(text); }
                Com.Free(ref res);
                return path;
            }
            finally { Com.Free(ref d); }
        }
        [DllImport("shell32.dll", CharSet = CharSet.Unicode)] static extern int SHCreateItemFromParsingName(string path, IntPtr ctx, ref Guid iid, out IntPtr item);
    }

    // Короткое сообщение в углу. Само исчезает; щелчок открывает файл в папке.
    sealed class Toast : GlassWindow
    {
        readonly string title, text; readonly Timer timer = new Timer();

        public Toast(string title, string text, Action click, bool below) : base(true)
        {
            this.title = title; this.text = text;
            Rectangle a = Screen.FromPoint(Cursor.Position).WorkingArea;
            K = Look.ScaleAt(Cursor.Position);
            int w = S(330), h = S(text == null ? 46 : 64);
            Place(new Rectangle(a.Right - w - S(16), a.Y + S(below ? 56 : 16), w, h));
            timer.Interval = text == null ? 1800 : 3500;
            timer.Tick += delegate { Close(); };
            timer.Start();
            MouseDown += delegate { Close(); if (click != null) click(); };
            if (click != null) Cursor = Cursors.Hand;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics; Look.Quality(g);
            Look.Fill(g, new RectangleF(S(14), S(15), S(3), Height - S(30)), S(1.5), Look.Accent);
            using (var f = Face(14, true)) using (var f2 = Face(12, false)) using (var b = new SolidBrush(Look.Text)) using (var b2 = new SolidBrush(Look.Dim))
            using (var sf = new StringFormat(StringFormatFlags.NoWrap) { Trimming = StringTrimming.EllipsisCharacter, LineAlignment = StringAlignment.Center })
            {
                int w = Width - S(40);
                g.DrawString(title, f, b, new Rectangle(S(26), S(text == null ? 11 : 10), w, S(24)), sf);
                if (text != null) g.DrawString(text, f2, b2, new Rectangle(S(26), S(33), w, S(20)), sf);
            }
        }

        protected override void Dispose(bool d) { if (d) timer.Dispose(); base.Dispose(d); }
    }

    // Точка и время в углу экрана; мышь проходит насквозь
    sealed class Badge : GlassWindow
    {
        readonly Engine engine; readonly Timer timer = new Timer { Interval = 500 };
        string shown = "";

        public Badge(Engine engine, Point where) : base(true)
        {
            this.engine = engine;
            Rectangle a = Screen.FromPoint(where).WorkingArea;
            K = Look.ScaleAt(where);
            Place(new Rectangle(a.Right - S(82 + 16), a.Y + S(16), S(82), S(30)));
            timer.Tick += delegate { if (App.Time(engine.Elapsed) != shown) Invalidate(); };
            timer.Start();
        }

        protected override CreateParams CreateParams { get { var p = base.CreateParams; p.ExStyle |= 0x80000 | 0x20; return p; } }
        protected override void OnHandleCreated(EventArgs e) { base.OnHandleCreated(e); SetLayeredWindowAttributes(Handle, 0, 225, 2); }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics; Look.Quality(g);
            shown = App.Time(engine.Elapsed);
            using (var b = new SolidBrush(Look.Red)) g.FillEllipse(b, S(13), S(11), S(8), S(8));
            using (var f = Face(12, true)) using (var b = new SolidBrush(Look.Text)) using (var sf = new StringFormat { LineAlignment = StringAlignment.Center })
                g.DrawString(shown, f, b, new Rectangle(S(26), 0, Width - S(26), Height), sf);
        }

        protected override void Dispose(bool d) { if (d) timer.Dispose(); base.Dispose(d); }
        [DllImport("user32.dll")] static extern bool SetLayeredWindowAttributes(IntPtr w, int key, byte alpha, int flags);
    }
}
