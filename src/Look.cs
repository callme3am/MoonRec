// Внешний вид: матовое стекло, значок и общие мелочи окон.
using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace MoonRec
{
    static class Look
    {
        public static readonly Color Back = Color.FromArgb(29, 37, 42), Accent = Color.FromArgb(31, 158, 171), Text = Color.FromArgb(236, 241, 243),
            Dim = Color.FromArgb(160, 176, 183), Red = Color.FromArgb(232, 92, 92);

        public static GraphicsPath Round(RectangleF r, float radius)
        {
            float d = Math.Min(radius * 2, Math.Min(r.Width, r.Height));
            var p = new GraphicsPath();
            p.AddArc(r.X, r.Y, d, d, 180, 90); p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90); p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }

        public static void Fill(Graphics g, RectangleF r, float radius, Color c)
        {
            using (var p = Round(r, radius)) using (var b = new SolidBrush(c)) g.FillPath(b, p);
        }

        public static void Quality(Graphics g)
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        }

        // Снимок того, что под окном, сильно размытый и затемнённый. Считается один раз при открытии,
        // дробными числами и с лёгким шумом, поэтому на фоне нет ступенек.
        public static unsafe Bitmap Glass(Rectangle area)
        {
            const int Step = 8, Pad = 4;
            int sw = area.Width / Step + 2 + Pad * 2, sh = area.Height / Step + 2 + Pad * 2;
            var a = new float[sw * sh * 3]; var t = new float[a.Length];
            using (var small = new Bitmap(sw, sh, PixelFormat.Format32bppRgb))
            {
                using (var g = Graphics.FromImage(small))
                {
                    g.Clear(Back);
                    IntPtr to = g.GetHdc(), from = GetDC(IntPtr.Zero);
                    SetStretchBltMode(to, 4);
                    StretchBlt(to, 0, 0, sw, sh, from, area.X - Pad * Step, area.Y - Pad * Step, sw * Step, sh * Step, 0x00CC0020);
                    ReleaseDC(IntPtr.Zero, from); g.ReleaseHdc(to);
                }
                var d = small.LockBits(new Rectangle(0, 0, sw, sh), ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
                for (int y = 0; y < sh; y++) { byte* p = (byte*)d.Scan0 + y * d.Stride; for (int x = 0; x < sw; x++) for (int c = 0; c < 3; c++) a[(y * sw + x) * 3 + c] = p[x * 4 + c]; }
                small.UnlockBits(d);
            }
            for (int pass = 0; pass < 3; pass++) { Blur(a, t, sw, sh, 3, sw * 3, 4); Blur(t, a, sh, sw, sw * 3, 3, 4); }

            var bmp = new Bitmap(area.Width, area.Height, PixelFormat.Format32bppRgb);
            var o = bmp.LockBits(new Rectangle(0, 0, bmp.Width, bmp.Height), ImageLockMode.WriteOnly, PixelFormat.Format32bppRgb);
            float[] tint = { Back.B, Back.G, Back.R };
            uint seed = 2463534242;
            fixed (float* s = a) for (int y = 0; y < bmp.Height; y++)
            {
                byte* q = (byte*)o.Scan0 + y * o.Stride;
                float fy = Pad + (y + 0.5f) / Step - 0.5f; int iy = (int)fy; fy -= iy;
                float light = 7f * (1 - (float)y / bmp.Height);
                for (int x = 0; x < bmp.Width; x++)
                {
                    float fx = Pad + (x + 0.5f) / Step - 0.5f; int ix = (int)fx; fx -= ix;
                    float* p = s + (iy * sw + ix) * 3, r = p + sw * 3;
                    seed ^= seed << 13; seed ^= seed >> 17; seed ^= seed << 5;
                    float n = (seed & 1023) / 1024f;
                    for (int c = 0; c < 3; c++)
                    {
                        float v = (p[c] * (1 - fx) + p[c + 3] * fx) * (1 - fy) + (r[c] * (1 - fx) + r[c + 3] * fx) * fy;
                        q[x * 4 + c] = (byte)Math.Min(255, v * 0.20f + tint[c] * 0.80f + light + n);
                    }
                    q[x * 4 + 3] = 255;
                }
            }
            bmp.UnlockBits(o);
            return bmp;
        }

        static void Blur(float[] src, float[] dst, int n, int lines, int step, int lineStep, int radius)
        {
            float k = 1f / (radius * 2 + 1);
            for (int l = 0; l < lines; l++) for (int c = 0; c < 3; c++)
            {
                int at = l * lineStep + c; float sum = 0;
                for (int i = -radius; i <= radius; i++) sum += src[at + Math.Min(n - 1, Math.Max(0, i)) * step];
                for (int i = 0; i < n; i++)
                {
                    dst[at + i * step] = sum * k;
                    sum += src[at + Math.Min(n - 1, i + radius + 1) * step] - src[at + Math.Max(0, i - radius) * step];
                }
            }
        }

        // ---------- значок ----------

        static GraphicsPath Crescent()
        {
            // белый месяц семейства Moon: большой круг и вырез, сходящиеся в двух кончиках
            var p = new GraphicsPath();
            Arc(p, 796, 609, 518.6, 217.3, 296.5, true);
            Arc(p, 518.6, 217.3, 796, 609, 240.2, false);
            p.CloseFigure();
            return p;
        }

        // Длинная дуга между двумя точками (как команда A в SVG с большим углом)
        static void Arc(GraphicsPath path, double x1, double y1, double x2, double y2, double r, bool sweep)
        {
            double dx = x2 - x1, dy = y2 - y1, len = Math.Sqrt(dx * dx + dy * dy), h = Math.Sqrt(Math.Max(0, r * r - len * len / 4));
            double side = sweep ? 1 : -1; // большая дуга: центр с другой стороны от хорды
            double cx = (x1 + x2) / 2 + side * h * dy / len, cy = (y1 + y2) / 2 - side * h * dx / len;
            double a1 = Math.Atan2(y1 - cy, x1 - cx) * 180 / Math.PI, a2 = Math.Atan2(y2 - cy, x2 - cx) * 180 / Math.PI, turn = a2 - a1;
            if (sweep) while (turn < 0) turn += 360; else while (turn > 0) turn -= 360;
            path.AddArc((float)(cx - r), (float)(cy - r), (float)(2 * r), (float)(2 * r), (float)a1, (float)turn);
        }

        // Месяц в бирюзовом круге; точка записи отличает MoonRec от остальных программ Moon
        public static Bitmap Logo(int size, bool recording)
        {
            int big = Math.Max(size * 4, 256);
            using (var canvas = new Bitmap(big, big))
            {
                using (var g = Graphics.FromImage(canvas))
                {
                    Quality(g);
                    g.ScaleTransform(big / 1024f, big / 1024f);
                    using (var b = new LinearGradientBrush(new Rectangle(0, 0, 1024, 1026), Color.FromArgb(84, 205, 216), Color.FromArgb(18, 112, 130), 90f)) g.FillEllipse(b, 16, 16, 992, 992);
                    using (var m = Crescent()) g.FillPath(Brushes.White, m);
                    using (var b = new SolidBrush(recording ? Red : Color.White))
                    {
                        if (recording) g.FillEllipse(Brushes.White, 540, 210, 350, 350);
                        g.FillEllipse(b, recording ? 580 : 610, recording ? 250 : 290, recording ? 270 : 180, recording ? 270 : 180);
                    }
                }
                var result = new Bitmap(size, size);
                using (var g = Graphics.FromImage(result))
                {
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic; g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    g.DrawImage(canvas, new Rectangle(0, 0, size, size), 0, 0, big, big, GraphicsUnit.Pixel);
                }
                return result;
            }
        }

        // Вызывается при сборке: делает app.ico
        public static void SaveIcon(string file)
        {
            int[] sizes = { 16, 20, 24, 32, 48, 64, 256 };
            using (var fs = File.Create(file)) using (var w = new BinaryWriter(fs)) using (var body = new MemoryStream())
            {
                w.Write((short)0); w.Write((short)1); w.Write((short)sizes.Length);
                foreach (int s in sizes)
                    using (var b = Logo(s, false)) using (var m = new MemoryStream())
                    {
                        b.Save(m, ImageFormat.Png);
                        w.Write((byte)s); w.Write((byte)s); w.Write((short)0); w.Write((short)1); w.Write((short)32);
                        w.Write((int)m.Length); w.Write(6 + 16 * sizes.Length + (int)body.Length);
                        m.WriteTo(body);
                    }
                body.WriteTo(fs);
            }
        }

        public static float ScaleAt(Point p)
        {
            uint x, y;
            return GetDpiForMonitor(MonitorFromPoint(p, 2), 0, out x, out y) == 0 ? x / 96f : 1;
        }

        [DllImport("user32.dll")] public static extern IntPtr MonitorFromPoint(Point p, int flags);
        [DllImport("shcore.dll")] static extern int GetDpiForMonitor(IntPtr m, int kind, out uint x, out uint y);
        [DllImport("user32.dll")] static extern IntPtr GetDC(IntPtr w);
        [DllImport("user32.dll")] static extern int ReleaseDC(IntPtr w, IntPtr dc);
        [DllImport("gdi32.dll")] static extern int SetStretchBltMode(IntPtr dc, int mode);
        [DllImport("gdi32.dll")] static extern bool StretchBlt(IntPtr dc, int x, int y, int w, int h, IntPtr src, int sx, int sy, int sw, int sh, int op);
    }

    // Окно без рамки на матовом стекле. Главную панель видно всем, кто смотрит экран (Discord и другие); сообщения и значок записи скрыты.
    class GlassWindow : Form
    {
        protected float K = 1;          // масштаб экрана
        Bitmap glass;
        readonly bool passive;

        protected GlassWindow(bool passive)
        {
            this.passive = passive;
            FormBorderStyle = FormBorderStyle.None; ShowInTaskbar = false; StartPosition = FormStartPosition.Manual;
            AutoScaleMode = AutoScaleMode.None; BackColor = Look.Back; TopMost = true; Text = "MoonRec";
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint, true);
        }

        protected override bool ShowWithoutActivation { get { return passive; } }
        protected override CreateParams CreateParams
        {
            get { var p = base.CreateParams; p.ExStyle |= 0x80 | 8; if (passive) p.ExStyle |= 0x08000000; return p; }
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            int v = 2; DwmSetWindowAttribute(Handle, 33, ref v, 4);                 // мягкие углы Windows 11
            v = 0x4B4139; DwmSetWindowAttribute(Handle, 34, ref v, 4);              // тихая рамка
            v = 1; DwmSetWindowAttribute(Handle, 20, ref v, 4);
            v = 1; DwmSetWindowAttribute(Handle, 3, ref v, 4);                      // закрываться сразу, без угасания
            if (passive) SetWindowDisplayAffinity(Handle, 0x11);                    // не показывать при захвате экрана
        }

        protected int S(double v) { return (int)Math.Round(v * K); }
        protected Font Face(float px, bool bold) { return new Font(bold ? "Segoe UI Semibold" : "Segoe UI", px * K, FontStyle.Regular, GraphicsUnit.Pixel); }

        protected void Place(Rectangle r) { var old = glass; glass = Look.Glass(r); if (old != null) old.Dispose(); Bounds = r; }

        protected override void OnPaintBackground(PaintEventArgs e)
        {
            if (glass != null) e.Graphics.DrawImageUnscaled(glass, 0, 0); else e.Graphics.Clear(Look.Back);
        }

        protected override void Dispose(bool d) { if (d && glass != null) { glass.Dispose(); glass = null; } base.Dispose(d); }

        [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr w, int attr, ref int v, int size);
        [DllImport("user32.dll")] static extern bool SetWindowDisplayAffinity(IntPtr w, int mode);
    }
}
