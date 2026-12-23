// Звук: система и микрофон сводятся в одну дорожку AAC. Всё идёт в одном потоке, 50 раз в секунду.
using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace MoonRec
{
    enum MicMode { Off, On, Hold }

    // Один источник WASAPI. Отсчёты кладутся в кольцо по общей шкале времени, тишина получается сама собой.
    sealed unsafe class SoundInput : IDisposable
    {
        const int Ring = 48000 * 2;
        public readonly float[] Data = new float[Ring * 2];
        public readonly bool Mic;
        public float Peak;
        IntPtr client, capture;
        string deviceId;
        long origin, nextIndex = -1, retryAt, checkAt;
        bool reported;

        public SoundInput(bool mic, long origin) { Mic = mic; this.origin = origin; }

        static IntPtr DefaultDevice(bool mic, out string id)
        {
            id = null;
            IntPtr en = Com.Create(new Guid("BCDE0395-E52F-467C-8E3D-C4579291692E"), new Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), "Звук недоступен"), dev = IntPtr.Zero, text = IntPtr.Zero;
            int hr = Com.Call(en, 4, mic ? 1 : 0, 0, (long)&dev);
            Com.Free(ref en);
            if (hr < 0) return IntPtr.Zero;
            if (Com.Call(dev, 5, (long)&text) >= 0) { id = Marshal.PtrToStringUni(text); Marshal.FreeCoTaskMem(text); }
            return dev;
        }

        void Open()
        {
            IntPtr dev = DefaultDevice(Mic, out deviceId), p = IntPtr.Zero;
            if (dev == IntPtr.Zero) throw new InvalidOperationException(Mic ? "микрофон не найден" : "нет устройства вывода");
            try
            {
                Guid iid = new Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2");
                Com.Check(Com.Call(dev, 3, (long)&iid, 23, 0, (long)&p), "устройство занято"); client = p;
                // просим у Windows сразу нужный вид: 48 кГц, стерео, float
                byte* f = stackalloc byte[18];
                *(short*)f = 3; *(short*)(f + 2) = 2; *(int*)(f + 4) = 48000; *(int*)(f + 8) = 48000 * 8; *(short*)(f + 12) = 8; *(short*)(f + 14) = 32; *(short*)(f + 16) = 0;
                long flags = 0x80000000L | 0x08000000L | (Mic ? 0 : 0x00020000L);
                Com.Check(Com.Call(client, 3, 0, flags, 2000000, 0, (long)f, 0), "формат не принят");
                iid = new Guid("C8ADBD64-E71E-48a0-A4DE-185C395CD317");
                Com.Check(Com.Call(client, 14, (long)&iid, (long)&p), "захват недоступен"); capture = p;
                Com.Check(Com.Call(client, 10), "не запускается");
                nextIndex = -1; reported = false;
            }
            finally { Com.Free(ref dev); }
        }

        void Close()
        {
            if (client != IntPtr.Zero) Com.Call(client, 11);
            Com.Free(ref capture); Com.Free(ref client);
        }

        public void Pump(long now)
        {
            if (client == IntPtr.Zero)
            {
                if (now < retryAt) return;
                retryAt = now + 10000000;
                try { Open(); }
                catch (Exception e) { Close(); if (!reported) Log.Write((Mic ? "микрофон: " : "звук системы: ") + e.Message); reported = true; return; }
            }
            // наушники подключили или сменили устройство по умолчанию — переходим на новое
            if (now > checkAt)
            {
                checkAt = now + 20000000;
                string id; IntPtr d = DefaultDevice(Mic, out id); Com.Free(ref d);
                if (id != null && id != deviceId) { Close(); retryAt = 0; return; }
            }
            while (true)
            {
                byte* data; int frames = 0, flags = 0; long devPos = 0, time = 0;
                int hr = Com.Call(capture, 3, (long)&data, (long)&frames, (long)&flags, (long)&devPos, (long)&time);
                if (hr < 0) { Close(); retryAt = now + 3000000; return; }
                if (hr != 0 || frames == 0) return;
                Put((flags & 2) != 0 ? null : (float*)data, frames, (flags & 4) != 0 || time == 0 ? now - frames * 10000000L / 48000 : time);
                Com.Call(capture, 4, frames);
            }
        }

        void Put(float* src, int n, long time)
        {
            long index = (time - origin) * 48 / 10000;
            int step = 0;
            if (nextIndex < 0 || Math.Abs(index - nextIndex) > 2400) nextIndex = index;      // начало или разрыв
            else if (n > 100 && index - nextIndex > 96) step = 1;                            // часы звуковой карты чуть расходятся
            else if (n > 100 && index - nextIndex < -96) step = -1;                          // с системными: тянем на один отсчёт
            int m = n + step;
            float peak = 0;
            for (int i = 0; i < m; i++, nextIndex++)
            {
                if (nextIndex < 0) continue;
                int at = (int)(nextIndex % Ring) * 2;
                float l = 0, r = 0;
                if (src != null)
                {
                    if (step == 0) { l = src[i * 2]; r = src[i * 2 + 1]; }
                    else
                    {
                        float x = (float)i * (n - 1) / (m - 1); int k = Math.Min((int)x, n - 2); x -= k;
                        l = src[k * 2] * (1 - x) + src[k * 2 + 2] * x; r = src[k * 2 + 1] * (1 - x) + src[k * 2 + 3] * x;
                    }
                }
                Data[at] = l; Data[at + 1] = r;
                if (l > peak) peak = l; else if (-l > peak) peak = -l;
            }
            if (peak > Peak) Peak = peak;
        }

        // Прибавить кусок шкалы к смеси и очистить место за собой
        public void Mix(long index, float[] mix, int frames, bool audible)
        {
            for (int i = 0; i < frames; i++)
            {
                int at = (int)((index + i) % Ring) * 2;
                if (audible) { mix[i * 2] += Data[at]; mix[i * 2 + 1] += Data[at + 1]; }
                Data[at] = 0; Data[at + 1] = 0;
            }
        }

        public void Dispose() { Close(); }
    }

    sealed unsafe class SoundTrack : IDisposable
    {
        const int Block = 1024;         // столько отсчётов в одном блоке AAC
        const long Delay = 1200000;     // ждём 120 мс, пока звуковая система отдаст всё
        readonly long origin;
        readonly SoundInput system, mic;
        readonly MicMode mode;
        readonly int holdKey;
        readonly PacketSink sink;
        readonly Thread thread;
        volatile bool stop;
        IntPtr aac;
        byte[] raw;
        long done, packets;
        float gain;

        public SoundTrack(long origin, bool withSystem, MicMode mode, int holdKey, PacketSink sink)
        {
            this.origin = origin; this.mode = mode; this.holdKey = holdKey; this.sink = sink;
            if (withSystem) system = new SoundInput(false, origin);
            if (mode != MicMode.Off) mic = new SoundInput(true, origin);
            OpenAac();
            thread = new Thread(Run) { IsBackground = true, Name = "sound", Priority = ThreadPriority.AboveNormal };
            thread.Start();
        }

        public float SystemPeak { get { return system == null ? 0 : system.Peak; } }
        public float MicPeak { get { return mic == null ? 0 : mic.Peak; } }

        void OpenAac()
        {
            aac = Com.Create(new Guid("93AF0C51-2275-45d2-A35B-F2BA21CAED00"), Mf.IidTransform, "В Windows нет кодировщика звука");
            IntPtr t;
            Mf.MFCreateMediaType(out t); Base(t, Mf.Pcm);
            Mf.SetInt(t, Mf.BlockAlign, 4); Mf.SetInt(t, Mf.BytesPerSec, 192000);
            int hr = Com.Call(aac, 15, 0, (long)t, 0); Com.Free(ref t);
            Com.Check(hr, "Звук не принят");
            Mf.MFCreateMediaType(out t); Base(t, Mf.Aac);
            Mf.SetInt(t, Mf.BytesPerSec, 24000);
            hr = Com.Call(aac, 16, 0, (long)t, 0); Com.Free(ref t);
            Com.Check(hr, "Звук не принят");
            Com.Call(aac, 23, 0x10000000, 0); Com.Call(aac, 23, 0x10000003, 0);
        }

        static void Base(IntPtr t, Guid subtype)
        {
            Mf.SetGuid(t, Mf.Major, Mf.Audio); Mf.SetGuid(t, Mf.Subtype, subtype);
            Mf.SetInt(t, Mf.Channels, 2); Mf.SetInt(t, Mf.SampleRate, 48000); Mf.SetInt(t, Mf.Bits, 16);
        }

        void Run()
        {
            var mix = new float[Block * 2];
            bool warned = false;
            while (!stop)
            {
                try
                {
                    long now = Clock.Now;
                    if (system != null) system.Pump(now);
                    if (mic != null) mic.Pump(now);
                    long ready = (now - Delay - origin) * 48 / 10000;
                    while (done + Block <= ready && !stop)
                    {
                        Array.Clear(mix, 0, mix.Length);
                        if (system != null) system.Mix(done, mix, Block, true);
                        if (mic != null)
                        {
                            // «по кнопке»: громкость меняется плавно, без щелчков
                            bool open = mode == MicMode.On || (GetAsyncKeyState(holdKey) & 0x8000) != 0;
                            if (mode == MicMode.On) mic.Mix(done, mix, Block, true);
                            else
                            {
                                float target = open ? 1 : 0, was = gain;
                                if (was != 0 || target != 0)
                                {
                                    var voice = new float[Block * 2];
                                    mic.Mix(done, voice, Block, true);
                                    for (int i = 0; i < Block; i++)
                                    {
                                        float g = was + (target - was) * i / Block;
                                        mix[i * 2] += voice[i * 2] * g; mix[i * 2 + 1] += voice[i * 2 + 1] * g;
                                    }
                                }
                                else mic.Mix(done, mix, Block, false);
                                gain = target;
                            }
                        }
                        Encode(mix);
                        done += Block;
                    }
                }
                catch (Exception e) { if (!warned) Log.Write("звук: " + e); warned = true; }
                Thread.Sleep(20);
            }
        }

        void Encode(float[] mix)
        {
            IntPtr buf; short* p; int max, cur;
            Com.Check(Mf.MFCreateMemoryBuffer(Block * 4, out buf), "Не хватило памяти");
            Com.Call(buf, 3, (long)&p, (long)&max, (long)&cur);
            for (int i = 0; i < Block * 2; i++)
            {
                float v = mix[i];
                p[i] = (short)(v >= 1 ? 32767 : v <= -1 ? -32767 : v * 32767f);
            }
            Com.Call(buf, 4); Com.Call(buf, 6, Block * 4);
            IntPtr s = Mf.Sample(buf, done * 10000 / 48, Block * 10000L / 48);
            int hr = Com.Call(aac, 24, 0, (long)s, 0);
            Com.Free(ref s);
            Com.Check(hr, "Звук не принят");
            int len; long pts;
            while ((hr = Mf.Pull(aac, 0, true, 8192, ref raw, out len, out pts)) >= 0)
            {
                if (len > 0) sink(raw, len, origin + packets * Block * 10000L / 48, true);
                packets++;
            }
            if (hr != Mf.NeedMoreInput) Com.Check(hr, "Звук не сжат");
        }

        public void Dispose()
        {
            stop = true;
            thread.Join(2000);
            if (system != null) system.Dispose();
            if (mic != null) mic.Dispose();
            Com.Free(ref aac);
        }

        [DllImport("user32.dll")] static extern short GetAsyncKeyState(int key);
    }
}
