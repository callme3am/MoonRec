// Захват экрана целиком на видеокарте: снимок рабочего стола -> курсор -> перевод в NV12 для кодировщика.
using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text;

namespace MoonRec
{
    sealed unsafe class ScreenSource : IDisposable
    {
        const int Bgra = 87, NV12 = 103;
        const int WaitTimeout = unchecked((int)0x887A0027);

        public IntPtr Device;
        public long Luid;
        public int OutWidth, OutHeight;

        readonly IntPtr monitor;
        IntPtr context, output, dup, desk, work, workTarget, vdev, vctx, venum, vproc, deskView, workView;
        IntPtr[] pool = new IntPtr[0], poolViews = new IntPtr[0];
        IntPtr cursorVs, cursorPs, cursorBlend, invertBlend, cursorTex, cursorView, invertTex, invertView;
        int next, width, height, rotation = 1;
        Rectangle bounds;
        long retryAt;
        bool haveImage, fresh;

        IntPtr cursorHandle; int cursorX, cursorY, cursorW, cursorH, hotX, hotY; bool cursorOn, cursorReady, cursorInvert;

        public ScreenSource(IntPtr monitor)
        {
            this.monitor = monitor;
            try { Open(); } catch { Dispose(); throw; }
        }

        void Open()
        {
            Guid iidFactory = new Guid("770aae78-f26f-4dba-a829-253c83d1b387");
            IntPtr factory, adapter = IntPtr.Zero;
            Com.Check(CreateDXGIFactory1(ref iidFactory, out factory), "Графическая система недоступна");
            try
            {
                for (int i = 0; output == IntPtr.Zero; i++)
                {
                    if (Com.Call(factory, 12, i, (long)&adapter) < 0) { adapter = IntPtr.Zero; break; }
                    for (int j = 0; ; j++)
                    {
                        IntPtr o = IntPtr.Zero;
                        if (Com.Call(adapter, 7, j, (long)&o) < 0) break;
                        byte* d = stackalloc byte[96];
                        Com.Call(o, 7, (long)d);
                        if (*(IntPtr*)(d + 88) == monitor)
                        {
                            output = Com.Query(o, new Guid("00cddea8-939b-4b83-a340-a685226666cc"));
                            Com.Free(ref o);
                            break;
                        }
                        Com.Free(ref o);
                    }
                    if (output == IntPtr.Zero) Com.Free(ref adapter);
                }
                if (output == IntPtr.Zero) throw new InvalidOperationException("Экран для записи не найден");

                byte* info = stackalloc byte[304];
                Com.Call(adapter, 8, (long)info);
                Luid = *(long*)(info + 296);

                IntPtr dev, ctx; int level;
                Com.Check(D3D11CreateDevice(adapter, 0, IntPtr.Zero, 0x20 | 0x800, IntPtr.Zero, 0, 7, out dev, out level, out ctx), "Видеокарта недоступна");
                Device = dev; context = ctx;
            }
            finally { Com.Free(ref adapter); Com.Free(ref factory); }

            IntPtr mt = Com.Query(Device, new Guid("9B7E4E00-342C-4106-A19F-4F2704F689F0"));
            if (mt != IntPtr.Zero) { Com.Call(mt, 5, 1); Com.Free(ref mt); }
            // запись не должна ждать в очереди за тяжёлой игрой
            IntPtr dxgi = Com.Query(Device, new Guid("54ec77fa-1377-44e6-8c32-88fd5f44c84c"));
            if (dxgi != IntPtr.Zero) { Com.Call(dxgi, 10, 7); Com.Free(ref dxgi); }

            vdev = Com.Query(Device, new Guid("10EC4D5B-975A-4689-B9E4-D0AAC30FE333"));
            vctx = Com.Query(context, new Guid("61F21C45-3C0E-4a74-9CEA-67100D9AD5E4"));
            if (vdev == IntPtr.Zero || vctx == IntPtr.Zero) throw new InvalidOperationException("Видеокарта не умеет обрабатывать видео");
            BuildCursorShaders();
            Duplicate();
            if (dup == IntPtr.Zero) throw new InvalidOperationException("Windows сейчас не даёт захватить экран");
        }

        // Подключиться к экрану. На экране блокировки и в запросах прав Windows временно отказывает, тогда пробуем позже.
        void Duplicate()
        {
            Com.Free(ref dup);
            IntPtr d = IntPtr.Zero;
            int hr = Com.Call(output, 22, (long)Device, (long)&d);
            retryAt = Clock.Now + 2500000;
            if (hr < 0) { Log.Write("захват: отказ 0x" + hr.ToString("X8")); return; }
            dup = d;
            byte* desc = stackalloc byte[40];
            Com.Call(dup, 7, (long)desc);
            rotation = Math.Max(1, *(int*)(desc + 28));
            byte* od = stackalloc byte[96];
            Com.Call(output, 7, (long)od);
            int* r = (int*)(od + 64);
            bounds = Rectangle.FromLTRB(r[0], r[1], r[2], r[3]);
            fresh = true;
        }

        // Новая картинка или сдвиг курсора? wait — сколько мс можно подождать.
        public bool Grab(int wait)
        {
            bool changed = false;
            if (dup == IntPtr.Zero) { if (Clock.Now < retryAt) return false; Duplicate(); if (dup == IntPtr.Zero) return false; }
            byte* info = stackalloc byte[48];
            IntPtr res = IntPtr.Zero;
            int hr = Com.Call(dup, 8, wait, (long)info, (long)&res);
            if (hr >= 0)
            {
                // первый кадр после подключения бывает пустым: признак — нет времени показа
                if (res != IntPtr.Zero && (*(long*)info != 0 || !haveImage))
                {
                    IntPtr tex = Com.Query(res, Mf.IidTexture2D);
                    int* td = stackalloc int[11];
                    Com.Call(tex, 10, (long)td);
                    if (desk == IntPtr.Zero || td[0] != width || td[1] != height) BuildSurfaces(td[0], td[1]);
                    Com.Call(context, 47, (long)desk, (long)tex);
                    Com.Free(ref tex);
                    haveImage = true; changed = true;
                    if (*(long*)info != 0) fresh = false;
                }
                Com.Free(ref res);
                Com.Call(dup, 14);
            }
            else if (hr != WaitTimeout)
            {
                int removed = Com.Call(Device, 39);
                if (removed < 0) throw new InvalidOperationException("Видеокарта перезапустилась");
                Duplicate();
            }
            return UpdateCursor() | changed;
        }

        // Дождаться первой настоящей картинки
        public void WaitFirst()
        {
            for (int i = 0; i < 15 && (fresh || !haveImage); i++) Grab(40);
            if (!haveImage) throw new InvalidOperationException("Экран не отдал ни одного кадра");
        }

        IntPtr Texture(int w, int h, int format, int usage, int bind, int cpu)
        {
            int* d = stackalloc int[11];
            d[0] = w; d[1] = h; d[2] = 1; d[3] = 1; d[4] = format; d[5] = 1; d[6] = 0; d[7] = usage; d[8] = bind; d[9] = cpu; d[10] = 0;
            IntPtr t = IntPtr.Zero;
            Com.Check(Com.Call(Device, 5, (long)d, 0, (long)&t), "Не хватило памяти видеокарты");
            return t;
        }

        public void PreparePool(int outW, int outH, int count)
        {
            OutWidth = outW; OutHeight = outH;
            pool = new IntPtr[count];
            for (int i = 0; i < count; i++) pool[i] = Texture(outW, outH, NV12, 0, 32, 0);
            BuildProcessor();
        }

        public Size DesktopSize { get { return rotation == 2 || rotation == 4 ? new Size(height, width) : new Size(width, height); } }

        void BuildSurfaces(int w, int h)
        {
            FreeSurfaces();
            width = w; height = h;
            desk = Texture(w, h, Bgra, 0, 8 | 32, 0);
            work = Texture(w, h, Bgra, 0, 8 | 32, 0);
            IntPtr v = IntPtr.Zero;
            Com.Check(Com.Call(Device, 9, (long)work, 0, (long)&v), "Не создана поверхность");
            workTarget = v;
            if (pool.Length > 0) BuildProcessor();
        }

        void BuildProcessor()
        {
            FreeProcessor();
            int* c = stackalloc int[10];
            c[0] = 0; c[1] = 60; c[2] = 1; c[3] = width; c[4] = height; c[5] = 60; c[6] = 1; c[7] = OutWidth; c[8] = OutHeight; c[9] = 0;
            IntPtr p = IntPtr.Zero;
            Com.Check(Com.Call(vdev, 10, (long)c, (long)&p), "Обработчик видео не создан"); venum = p;
            Com.Check(Com.Call(vdev, 4, (long)venum, 0, (long)&p), "Обработчик видео не создан"); vproc = p;
            int* d = stackalloc int[4];
            d[0] = 0; d[1] = 1; d[2] = 0; d[3] = 0;
            Com.Check(Com.Call(vdev, 8, (long)desk, (long)venum, (long)d, (long)&p), "Вход обработчика"); deskView = p;
            Com.Check(Com.Call(vdev, 8, (long)work, (long)venum, (long)d, (long)&p), "Вход обработчика"); workView = p;
            poolViews = new IntPtr[pool.Length];
            d[0] = 1; d[1] = 0;
            for (int i = 0; i < pool.Length; i++)
            {
                Com.Check(Com.Call(vdev, 9, (long)pool[i], (long)venum, (long)d, (long)&p), "Выход обработчика");
                poolViews[i] = p;
            }
            int cs = 0; Com.Call(vctx, 28, (long)vproc, 0, (long)&cs);        // вход: обычный RGB 0..255
            cs = 4 | 1 << 4; Com.Call(vctx, 15, (long)vproc, (long)&cs);      // выход: BT.709, 16..235
            Com.Call(vctx, 37, (long)vproc, 0, 0);                             // без «улучшений» драйвера
            if (rotation > 1) Com.Call(vctx, 63, (long)vproc, 0, 1, rotation - 1);
            // если пропорции экрана поменялись на ходу — вписать с полями
            Size s = DesktopSize;
            double k = Math.Min((double)OutWidth / s.Width, (double)OutHeight / s.Height);
            int w = (int)Math.Round(s.Width * k) & ~1, h = (int)Math.Round(s.Height * k) & ~1;
            int* r = stackalloc int[4];
            r[0] = (OutWidth - w) / 2 & ~1; r[1] = (OutHeight - h) / 2 & ~1; r[2] = r[0] + w; r[3] = r[1] + h;
            Com.Call(vctx, 31, (long)vproc, 0, 1, (long)r);
        }

        // Собрать кадр NV12. Возвращает текстуру, она живёт, пока очередь не пройдёт по кругу.
        public IntPtr Render()
        {
            IntPtr view = deskView;
            if (cursorOn && cursorReady && rotation == 1)
            {
                Com.Call(context, 47, (long)work, (long)desk);
                DrawCursor();
                view = workView;
            }
            next = (next + 1) % pool.Length;
            long* s = stackalloc long[9];
            for (int i = 0; i < 9; i++) s[i] = 0;
            *(int*)s = 1;
            s[4] = (long)view;
            Com.Check(Com.Call(vctx, 53, (long)vproc, (long)poolViews[next], 0, 1, (long)s), "Кадр не обработан");
            return pool[next];
        }

        // ---------- курсор ----------

        bool UpdateCursor()
        {
            CursorInfo ci = new CursorInfo(); ci.Size = sizeof(CursorInfo);
            bool on = GetCursorInfo(ref ci) && (ci.Flags & 1) != 0 && ci.Handle != IntPtr.Zero;
            int x = ci.X - bounds.X, y = ci.Y - bounds.Y;
            if (on && ci.Handle != cursorHandle) { cursorHandle = ci.Handle; cursorReady = LoadCursor(ci.Handle); }
            on = on && x - hotX < bounds.Width && y - hotY < bounds.Height && x - hotX + cursorW > 0 && y - hotY + cursorH > 0;
            bool changed = on != cursorOn || on && (x != cursorX || y != cursorY);
            cursorOn = on; cursorX = x; cursorY = y;
            return changed;
        }

        // Рисуем курсор на чёрном и на белом: по разнице видно прозрачность и точки, которые инвертируют фон
        bool LoadCursor(IntPtr h)
        {
            Com.Free(ref cursorView); Com.Free(ref cursorTex); Com.Free(ref invertView); Com.Free(ref invertTex);
            IconInfo ii;
            if (!GetIconInfo(h, out ii)) return false;
            int* bm = stackalloc int[8];
            bool ok = GetObjectW(ii.Color != IntPtr.Zero ? ii.Color : ii.Mask, 32, (IntPtr)bm) != 0;
            int w = bm[1], ht = ii.Color != IntPtr.Zero ? bm[2] : bm[2] / 2;
            if (ii.Color != IntPtr.Zero) DeleteObject(ii.Color);
            if (ii.Mask != IntPtr.Zero) DeleteObject(ii.Mask);
            if (!ok || w <= 0 || ht <= 0 || w > 512 || ht > 512) return false;
            cursorW = w; cursorH = ht; hotX = ii.HotX; hotY = ii.HotY;

            var normal = new int[w * ht]; var invert = new int[w * ht];
            cursorInvert = false;
            int* bi = stackalloc int[10];
            for (int i = 0; i < 10; i++) bi[i] = 0;
            bi[0] = 40; bi[1] = w; bi[2] = -ht; bi[3] = 1 | 32 << 16;
            IntPtr bits, dc = CreateCompatibleDC(IntPtr.Zero), bmp = CreateDIBSection(dc, (IntPtr)bi, 0, out bits, IntPtr.Zero, 0);
            if (bmp == IntPtr.Zero) { DeleteDC(dc); return false; }
            IntPtr old = SelectObject(dc, bmp);
            int n = w * ht;
            uint* px = (uint*)bits;
            var black = new uint[n];
            for (int i = 0; i < n; i++) px[i] = 0;
            DrawIconEx(dc, 0, 0, h, w, ht, 0, IntPtr.Zero, 3); GdiFlush();
            for (int i = 0; i < n; i++) { black[i] = px[i] & 0xFFFFFF; px[i] = 0xFFFFFF; }
            DrawIconEx(dc, 0, 0, h, w, ht, 0, IntPtr.Zero, 3); GdiFlush();
            for (int i = 0; i < n; i++)
            {
                int bg = (int)(black[i] >> 8 & 255), wg = (int)(px[i] >> 8 & 255);
                if (wg < bg) { invert[i] = -1; cursorInvert = true; }
                else normal[i] = (int)((uint)(255 - (wg - bg)) << 24 | black[i]);
            }
            SelectObject(dc, old); DeleteObject(bmp); DeleteDC(dc);
            cursorTex = CursorTexture(normal, w, ht, out cursorView);
            if (cursorInvert) invertTex = CursorTexture(invert, w, ht, out invertView);
            return true;
        }

        IntPtr CursorTexture(int[] data, int w, int h, out IntPtr view)
        {
            IntPtr t = Texture(w, h, Bgra, 0, 8, 0), v = IntPtr.Zero;
            fixed (int* p = data) Com.Call(context, 48, (long)t, 0, 0, (long)p, w * 4, 0);
            Com.Check(Com.Call(Device, 7, (long)t, 0, (long)&v), "Курсор не создан");
            view = v;
            return t;
        }

        void DrawCursor()
        {
            float* vp = stackalloc float[6];
            vp[0] = cursorX - hotX; vp[1] = cursorY - hotY; vp[2] = cursorW; vp[3] = cursorH; vp[4] = 0; vp[5] = 1;
            IntPtr rt = workTarget, view = cursorView, none = IntPtr.Zero;
            Com.Call(context, 44, 1, (long)vp);
            Com.Call(context, 33, 1, (long)&rt, 0);
            Com.Call(context, 24, 5);
            Com.Call(context, 11, (long)cursorVs, 0, 0);
            Com.Call(context, 9, (long)cursorPs, 0, 0);
            Com.Call(context, 8, 0, 1, (long)&view);
            Com.Call(context, 35, (long)cursorBlend, 0, 0xFFFFFFFFL);
            Com.Call(context, 13, 4, 0);
            if (cursorInvert)
            {
                view = invertView;
                Com.Call(context, 8, 0, 1, (long)&view);
                Com.Call(context, 35, (long)invertBlend, 0, 0xFFFFFFFFL);
                Com.Call(context, 13, 4, 0);
            }
            Com.Call(context, 8, 0, 1, (long)&none);
            Com.Call(context, 33, 1, (long)&none, 0);
        }

        const string Shader =
            "Texture2D t:register(t0);struct V{float4 p:SV_Position;float2 u:T;};" +
            "V vs(uint i:SV_VertexID){V o;o.u=float2(i&1,i>>1);o.p=float4(o.u.x*2-1,1-o.u.y*2,0,1);return o;}" +
            "float4 ps(V v):SV_Target{uint w,h;t.GetDimensions(w,h);return t.Load(int3(v.u*float2(w,h),0));}";

        void BuildCursorShaders()
        {
            IntPtr s = IntPtr.Zero;
            IntPtr b = Compile("vs", "vs_4_0");
            Com.Check(Com.Call(Device, 12, BlobPtr(b), BlobSize(b), 0, (long)&s), "Шейдер"); cursorVs = s; Com.Free(ref b);
            b = Compile("ps", "ps_4_0");
            Com.Check(Com.Call(Device, 15, BlobPtr(b), BlobSize(b), 0, (long)&s), "Шейдер"); cursorPs = s; Com.Free(ref b);
            cursorBlend = Blend(2, 6);   // цвет с прозрачностью
            invertBlend = Blend(10, 4);  // инверсия фона
        }

        IntPtr Blend(int src, int dst)
        {
            int* d = stackalloc int[66];
            for (int i = 0; i < 66; i++) d[i] = 0;
            for (int i = 0; i < 8; i++) { int* r = d + 2 + i * 8; r[0] = 1; r[1] = src; r[2] = dst; r[3] = 1; r[4] = 2; r[5] = 1; r[6] = 1; r[7] = 7; }
            IntPtr b = IntPtr.Zero;
            Com.Check(Com.Call(Device, 20, (long)d, (long)&b), "Смешивание");
            return b;
        }

        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate long PtrFn(IntPtr o);
        static long BlobCall(IntPtr b, int slot) { return ((PtrFn)Marshal.GetDelegateForFunctionPointer((*(IntPtr**)b)[slot], typeof(PtrFn)))(b); }
        static long BlobPtr(IntPtr b) { return BlobCall(b, 3); }
        static long BlobSize(IntPtr b) { return BlobCall(b, 4); }

        static IntPtr Compile(string entry, string target)
        {
            byte[] src = Encoding.ASCII.GetBytes(Shader);
            IntPtr blob, err;
            int hr = D3DCompile(src, (IntPtr)src.Length, null, IntPtr.Zero, IntPtr.Zero, entry, target, 0x8000, 0, out blob, out err);
            Com.Free(ref err);
            Com.Check(hr, "Шейдер не собран");
            return blob;
        }

        // ---------- чтение в память: снимок экрана и запасной путь через процессор ----------

        public Bitmap Screenshot()
        {
            IntPtr st = Texture(width, height, Bgra, 3, 0, 0x20000);
            try
            {
                Com.Call(context, 47, (long)st, (long)desk);
                long* m = stackalloc long[2];
                Com.Check(Com.Call(context, 14, (long)st, 0, 1, 0, (long)m), "Снимок не прочитан");
                var bmp = new Bitmap(width, height, PixelFormat.Format32bppRgb);
                var d = bmp.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.WriteOnly, PixelFormat.Format32bppRgb);
                int pitch = *(int*)(m + 1);
                for (int y = 0; y < height; y++) CopyMemory((IntPtr)((long)d.Scan0 + (long)y * d.Stride), (IntPtr)(m[0] + (long)y * pitch), (IntPtr)(width * 4));
                bmp.UnlockBits(d);
                Com.Call(context, 15, (long)st, 0);
                if (rotation == 2) bmp.RotateFlip(RotateFlipType.Rotate90FlipNone);
                else if (rotation == 3) bmp.RotateFlip(RotateFlipType.Rotate180FlipNone);
                else if (rotation == 4) bmp.RotateFlip(RotateFlipType.Rotate270FlipNone);
                return bmp;
            }
            finally { Com.Free(ref st); }
        }

        IntPtr staging;
        public void ReadNv12(IntPtr tex, byte* dst)
        {
            if (staging == IntPtr.Zero) staging = Texture(OutWidth, OutHeight, NV12, 3, 0, 0x20000);
            Com.Call(context, 47, (long)staging, (long)tex);
            long* m = stackalloc long[2];
            Com.Check(Com.Call(context, 14, (long)staging, 0, 1, 0, (long)m), "Кадр не прочитан");
            int pitch = *(int*)(m + 1), rows = OutHeight * 3 / 2;
            for (int y = 0; y < rows; y++) CopyMemory((IntPtr)(dst + (long)y * OutWidth), (IntPtr)(m[0] + (long)y * pitch), (IntPtr)OutWidth);
            Com.Call(context, 15, (long)staging, 0);
        }

        // ---------- уборка ----------

        void FreeProcessor()
        {
            for (int i = 0; i < poolViews.Length; i++) Com.Free(ref poolViews[i]);
            poolViews = new IntPtr[0];
            Com.Free(ref deskView); Com.Free(ref workView); Com.Free(ref vproc); Com.Free(ref venum);
        }

        void FreeSurfaces()
        {
            FreeProcessor();
            Com.Free(ref workTarget); Com.Free(ref work); Com.Free(ref desk);
        }

        public void Dispose()
        {
            FreeSurfaces();
            for (int i = 0; i < pool.Length; i++) Com.Free(ref pool[i]);
            Com.Free(ref staging);
            Com.Free(ref cursorView); Com.Free(ref cursorTex); Com.Free(ref invertView); Com.Free(ref invertTex);
            Com.Free(ref cursorVs); Com.Free(ref cursorPs); Com.Free(ref cursorBlend); Com.Free(ref invertBlend);
            Com.Free(ref dup); Com.Free(ref output); Com.Free(ref vctx); Com.Free(ref vdev);
            if (context != IntPtr.Zero) { Com.Call(context, 110); Com.Call(context, 111); }
            Com.Free(ref context); Com.Free(ref Device);
        }

        [StructLayout(LayoutKind.Sequential)] struct CursorInfo { public int Size, Flags; public IntPtr Handle; public int X, Y; }
        [StructLayout(LayoutKind.Sequential)] struct IconInfo { public int Icon, HotX, HotY; public IntPtr Mask, Color; }

        [DllImport("dxgi.dll")] static extern int CreateDXGIFactory1(ref Guid iid, out IntPtr factory);
        [DllImport("d3d11.dll")] static extern int D3D11CreateDevice(IntPtr adapter, int type, IntPtr module, int flags, IntPtr levels, int count, int sdk, out IntPtr device, out int level, out IntPtr context);
        [DllImport("d3dcompiler_47.dll", CharSet = CharSet.Ansi)] static extern int D3DCompile(byte[] src, IntPtr len, string name, IntPtr defs, IntPtr inc, string entry, string target, int f1, int f2, out IntPtr code, out IntPtr errors);
        [DllImport("user32.dll")] static extern bool GetCursorInfo(ref CursorInfo ci);
        [DllImport("user32.dll")] static extern bool GetIconInfo(IntPtr icon, out IconInfo info);
        [DllImport("user32.dll")] static extern bool DrawIconEx(IntPtr dc, int x, int y, IntPtr icon, int w, int h, int step, IntPtr brush, int flags);
        [DllImport("gdi32.dll")] static extern int GetObjectW(IntPtr h, int size, IntPtr data);
        [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr h);
        [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleDC(IntPtr dc);
        [DllImport("gdi32.dll")] static extern bool DeleteDC(IntPtr dc);
        [DllImport("gdi32.dll")] static extern IntPtr SelectObject(IntPtr dc, IntPtr h);
        [DllImport("gdi32.dll")] static extern IntPtr CreateDIBSection(IntPtr dc, IntPtr info, int usage, out IntPtr bits, IntPtr section, int offset);
        [DllImport("gdi32.dll")] static extern bool GdiFlush();
        [DllImport("kernel32.dll", EntryPoint = "RtlMoveMemory")] static extern void CopyMemory(IntPtr dst, IntPtr src, IntPtr len);
    }
}
