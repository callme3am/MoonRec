// Сжатие видео встроенными кодировщиками Windows: сначала видеокарта, если не вышло — процессор.
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;

namespace MoonRec
{
    delegate void PacketSink(byte[] data, int length, long pts, bool key);

    sealed unsafe class VideoEncoder : IDisposable
    {
        public string Name = "";
        public bool Hardware;
        public readonly bool Hevc;
        public byte[][] ParamSets;      // H.264: SPS, PPS; H.265: VPS, SPS, PPS
        int inFlight;                   // сколько кадров сейчас внутри кодировщика
        // видеокарта держит сами текстуры, поэтому её очередь ограничена; процессору достаётся копия
        public bool Full { get { return Hardware && inFlight >= 8; } }
        public Exception Error;

        readonly ScreenSource source;
        readonly PacketSink sink;
        readonly int width, height, fps;
        readonly object gate = new object();
        readonly Queue<KeyValuePair<IntPtr, long>> waiting = new Queue<KeyValuePair<IntPtr, long>>();
        IntPtr activate, mft, events, codec, manager;
        int inId, outId, outSize, credits;
        bool selfAlloc, stopping;
        Thread pump;
        byte[] raw, packed = new byte[1 << 18];

        public VideoEncoder(ScreenSource source, int width, int height, int fps, int mbit, bool hevc, bool cpuOnly, PacketSink sink)
        {
            this.source = source; this.width = width; this.height = height; this.fps = fps; this.sink = sink; Hevc = hevc;
            var tried = new List<string>();
            for (int pass = cpuOnly ? 1 : 0; pass < 2; pass++)
            {
                if (pass == 1 && hevc) break; // H.265 на процессоре слишком тяжёл
                foreach (IntPtr a in Find(pass == 0, hevc))
                {
                    IntPtr item = a;
                    if (mft != IntPtr.Zero) { Com.Free(ref item); continue; }
                    activate = item;
                    Name = Mf.GetString(activate, Mf.FriendlyName);
                    Hardware = pass == 0;
                    try { Setup(mbit); ready = true; }
                    catch (Exception e) { tried.Add(Name + ": " + e.Message); Close(); }
                }
                if (ready) break;
            }
            foreach (string t in tried) Log.Write("кодировщик не подошёл — " + t);
            if (!ready) throw new InvalidOperationException(hevc ? "H.265 на этом компьютере не работает" : "Не найден кодировщик видео");
            Log.Write("кодировщик: " + Name);
        }
        bool ready;

        List<IntPtr> Find(bool hardware, bool hevc)
        {
            var result = new List<IntPtr>();
            var i = new Mf.Guid2 { A = Mf.Video, B = Mf.Nv12 };
            var o = new Mf.Guid2 { A = Mf.Video, B = hevc ? Mf.Hevc : Mf.H264 };
            IntPtr attrs = IntPtr.Zero, list; int count;
            if (hardware)
            {
                Mf.MFCreateAttributes(out attrs, 1);
                Guid key = Mf.AdapterLuid; long luid = source.Luid;
                Com.Call(attrs, 26, (long)&key, (long)&luid, 8);
            }
            int hr = Mf.MFTEnum2(Mf.CatVideoEncoder, hardware ? 0x44 : 0x43, ref i, ref o, attrs, out list, out count);
            Com.Free(ref attrs);
            if (hr < 0) return result;
            for (int n = 0; n < count; n++) result.Add(Marshal.ReadIntPtr(list, n * 8));
            Marshal.FreeCoTaskMem(list);
            return result;
        }

        void Setup(int mbit)
        {
            Guid iid = Mf.IidTransform; IntPtr p = IntPtr.Zero;
            Com.Check(Com.Call(activate, 33, (long)&iid, (long)&p), "не запускается");
            mft = p;
            if (Hardware)
            {
                Com.Check(Com.Call(mft, 8, (long)&p), "нет настроек");
                Mf.SetInt(p, Mf.AsyncUnlock, 1);
                Com.Free(ref p);
                int token;
                Com.Check(Mf.MFCreateDXGIDeviceManager(out token, out manager), "нет связи с видеокартой");
                Com.Check(Com.Call(manager, 7, (long)source.Device, token), "нет связи с видеокартой");
                Com.Check(Com.Call(mft, 23, 2, (long)manager), "другая видеокарта");
                events = Com.Query(mft, Mf.IidEvents);
                if (events == IntPtr.Zero) throw new InvalidOperationException("нет событий");
            }
            int a = 0, b = 0;
            if (Com.Call(mft, 5, 1, (long)&a, 1, (long)&b) == 0) { inId = a; outId = b; }

            codec = Com.Query(mft, Mf.IidCodecApi);
            int rate = mbit * 1000000;
            Option("1c0608e9-370c-4710-8a58-cb6181c42423", 1);                  // переменный битрейт с потолком
            Option("f7222374-2144-4815-b550-a37f8e12ee52", rate);
            Option("9651eae4-39b9-4ebf-85ef-d7f444ec7465", rate + rate / 2);
            Option("95f31b26-95a4-41aa-9303-246a7fc6eef1", fps * 2);            // опорный кадр каждые 2 секунды
            Option("8d390aac-dc5c-4200-b57f-814d04babab2", 0);
            if (!Hardware) Option("9c27891a-ed7a-40e1-88e8-b22727a024ee", -1, 11); // иначе копит кадры впрок

            IntPtr t;
            Com.Check(Mf.MFCreateMediaType(out t), "нет памяти");
            Common(t, Hevc ? Mf.Hevc : Mf.H264);
            Mf.SetInt(t, Mf.Bitrate, rate);
            Mf.SetInt(t, Mf.Profile, Hevc ? 1 : 100);
            int hr = Com.Call(mft, 16, outId, (long)t, 0);
            Com.Free(ref t);
            Com.Check(hr, "не принял настройки");
            Com.Check(Mf.MFCreateMediaType(out t), "нет памяти");
            Common(t, Mf.Nv12);
            hr = Com.Call(mft, 15, inId, (long)t, 0);
            Com.Free(ref t);
            Com.Check(hr, "не принял формат кадра");

            // часть кодировщиков сбрасывает эти значения при смене формата
            Option("95f31b26-95a4-41aa-9303-246a7fc6eef1", fps * 2);
            ReadOutputInfo();
            Com.Call(mft, 23, 0x10000000, 0);
            Com.Check(Com.Call(mft, 23, 0x10000003, 0), "не начал работу");
            if (Hardware)
            {
                pump = new Thread(Pump) { IsBackground = true, Name = "encoder", Priority = ThreadPriority.AboveNormal };
                pump.Start();
            }
        }

        void Common(IntPtr t, Guid subtype)
        {
            Mf.SetGuid(t, Mf.Major, Mf.Video);
            Mf.SetGuid(t, Mf.Subtype, subtype);
            Mf.SetLong(t, Mf.FrameSize, Mf.Pair(width, height));
            Mf.SetLong(t, Mf.FrameRate, Mf.Pair(fps, 1));
            Mf.SetLong(t, Mf.PixelAspect, Mf.Pair(1, 1));
            Mf.SetInt(t, Mf.Interlace, 2);
            Mf.SetInt(t, Mf.Matrix, 1); Mf.SetInt(t, Mf.Primaries, 2); Mf.SetInt(t, Mf.Transfer, 5); Mf.SetInt(t, Mf.Range, 2);
        }

        void ReadOutputInfo()
        {
            int* info = stackalloc int[3];
            Com.Call(mft, 7, outId, (long)info);
            selfAlloc = (info[0] & 0x300) == 0;
            outSize = info[1];
            IntPtr t = IntPtr.Zero;
            if (Com.Call(mft, 18, outId, (long)&t) >= 0 && t != IntPtr.Zero)
            {
                byte[] head = Mf.GetBlob(t, Mf.SeqHeader);
                Com.Free(ref t);
                if (head != null) Pack(head, head.Length);
            }
        }

        void Option(string id, int value, int type = 19)
        {
            if (codec == IntPtr.Zero) return;
            Guid g = new Guid(id);
            long* v = stackalloc long[3];
            v[0] = type; v[1] = (uint)value; v[2] = 0;
            Com.Call(codec, 9, (long)&g, (long)v);
        }

        public void ForceKey() { lock (gate) if (mft != IntPtr.Zero) Option("398c1b98-8353-475a-9ef2-8f265d260345", 1); }

        public void Submit(IntPtr tex, long pts)
        {
            if (Error != null) throw new InvalidOperationException(Error.Message, Error);
            lock (gate)
            {
                inFlight++;
                if (Hardware) { waiting.Enqueue(new KeyValuePair<IntPtr, long>(tex, pts)); Feed(); }
                else
                {
                    int size = width * height * 3 / 2;
                    IntPtr buf; byte* p; int max, cur;
                    Com.Check(Mf.MFCreateMemoryBuffer(size, out buf), "Не хватило памяти");
                    Com.Call(buf, 3, (long)&p, (long)&max, (long)&cur);
                    source.ReadNv12(tex, p);
                    Com.Call(buf, 4);
                    Com.Call(buf, 6, size);
                    IntPtr s = Mf.Sample(buf, pts, 10000000 / fps);
                    int hr = Com.Call(mft, 24, inId, (long)s, 0);
                    Com.Free(ref s);
                    Com.Check(hr, "Кадр не принят");
                    while (Take()) { }
                }
            }
        }

        void Feed()
        {
            while (credits > 0 && waiting.Count > 0 && !stopping)
            {
                var f = waiting.Dequeue(); credits--;
                Guid iid = Mf.IidTexture2D; IntPtr buf;
                Com.Check(Mf.MFCreateDXGISurfaceBuffer(ref iid, f.Key, 0, false, out buf), "Кадр не передан");
                Com.Call(buf, 6, width * height * 3 / 2);
                IntPtr s = Mf.Sample(buf, f.Value, 10000000 / fps);
                int hr = Com.Call(mft, 24, inId, (long)s, 0);
                Com.Free(ref s);
                Com.Check(hr, "Кадр не принят");
            }
        }

        // Кодировщик видеокарты сам говорит, когда ждёт кадр и когда готов результат
        void Pump()
        {
            try
            {
                while (true)
                {
                    IntPtr e = IntPtr.Zero;
                    Com.Check(Com.Call(events, 3, 0, (long)&e), "Кодировщик остановился");
                    int type = 0, status = 0;
                    Com.Call(e, 33, (long)&type);
                    Com.Call(e, 35, (long)&status);
                    Com.Free(ref e);
                    if (type == 601) lock (gate) { credits++; Feed(); }
                    else if (type == 602) lock (gate) Take();
                    else if (type == 603) return;
                    else if (type == 1) Com.Check(status < 0 ? status : unchecked((int)0x80004005), "Ошибка кодировщика");
                }
            }
            catch (Exception ex) { if (!stopping) Error = ex; }
        }

        bool Take()
        {
            int len; long pts;
            int hr = Mf.Pull(mft, outId, selfAlloc, outSize, ref raw, out len, out pts);
            if (hr == Mf.StreamChange)
            {
                IntPtr t = IntPtr.Zero;
                if (Com.Call(mft, 14, outId, 0, (long)&t) >= 0) { Com.Call(mft, 16, outId, (long)t, 0); Com.Free(ref t); }
                ReadOutputInfo();
                return true;
            }
            if (hr == Mf.NeedMoreInput) return false;
            Com.Check(hr, "Кодировщик не отдал кадр");
            inFlight--;
            if (len == 0) return true;
            bool key; int n = Pack(raw, len, out key);
            if (n > 0 && ParamSets != null && !stopping) sink(packed, n, pts, key);
            return true;
        }

        void Pack(byte[] data, int len) { bool k; Pack(data, len, out k); }

        // Разделители 00 00 01 -> длина блока, как требует MP4. Наборы параметров откладываем отдельно.
        int Pack(byte[] data, int len, out bool key)
        {
            key = false;
            if (packed.Length < len + 1024) packed = new byte[len * 3 / 2 + 1024];
            int o = 0;
            byte[] vps = null, sps = null, pps = null;
            fixed (byte* p = data) fixed (byte* q = packed)
            {
                int start = -1, i = 0;
                while (i <= len)
                {
                    bool mark = i + 2 < len && p[i] == 0 && p[i + 1] == 0 && p[i + 2] == 1;
                    if (!mark && i < len)
                    {
                        // быстрый пропуск: если третий байт больше 1, разделитель не может начаться в ближайших трёх
                        i += i + 2 < len && p[i + 2] > 1 ? 3 : 1;
                        if (i > len) i = len;
                        continue;
                    }
                    if (start >= 0)
                    {
                        int end = i;
                        while (end > start && p[end - 1] == 0) end--;
                        int n = end - start, type = Hevc ? p[start] >> 1 & 63 : p[start] & 31;
                        bool drop = n <= 0 || type == (Hevc ? 35 : 9);
                        if (!drop)
                        {
                            if (type == (Hevc ? 33 : 7)) { sps = Cut(data, start, n); drop = true; }
                            else if (type == (Hevc ? 34 : 8)) { pps = Cut(data, start, n); drop = true; }
                            else if (Hevc && type == 32) { vps = Cut(data, start, n); drop = true; }
                            else if (Hevc ? type >= 16 && type <= 21 : type == 5) key = true;
                        }
                        if (!drop)
                        {
                            if (o + n + 4 > packed.Length) throw new InvalidOperationException("Слишком большой кадр");
                            q[o] = (byte)(n >> 24); q[o + 1] = (byte)(n >> 16); q[o + 2] = (byte)(n >> 8); q[o + 3] = (byte)n;
                            Buffer.BlockCopy(data, start, packed, o + 4, n);
                            o += n + 4;
                        }
                    }
                    if (i >= len) break;
                    i += 3; start = i;
                }
            }
            if (ParamSets == null && sps != null && pps != null && (!Hevc || vps != null))
                ParamSets = Hevc ? new[] { vps, sps, pps } : new[] { sps, pps };
            return o;
        }

        static byte[] Cut(byte[] d, int at, int n) { var r = new byte[n]; Buffer.BlockCopy(d, at, r, 0, n); return r; }

        void Close()
        {
            stopping = true;
            if (mft != IntPtr.Zero)
            {
                Com.Call(mft, 23, 0x10000002, 0);
                if (pump != null)
                {
                    Com.Call(mft, 23, 1, 0);
                    if (!pump.Join(1500)) { Com.Call(activate, 34); pump.Join(1500); }
                }
                Com.Call(mft, 23, 0x10000001, 0);
                if (Hardware) Com.Call(mft, 23, 2, 0);
            }
            if (activate != IntPtr.Zero) Com.Call(activate, 34);
            Com.Free(ref codec); Com.Free(ref events); Com.Free(ref mft); Com.Free(ref activate); Com.Free(ref manager);
            pump = null; stopping = false; credits = 0; inId = outId = 0;
        }

        public void Dispose() { Close(); }
    }
}
