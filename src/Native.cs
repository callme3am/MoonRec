// Тонкая прослойка к системным библиотекам Windows: DXGI, Direct3D 11, Media Foundation.
// Методы COM вызываются по номеру в таблице. Сборка только x64: там любой целый аргумент занимает 8 байт.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security;

namespace MoonRec
{
    static unsafe class Com
    {
        [UnmanagedFunctionPointer(CallingConvention.StdCall), SuppressUnmanagedCodeSecurity] delegate int F0(IntPtr o);
        [UnmanagedFunctionPointer(CallingConvention.StdCall), SuppressUnmanagedCodeSecurity] delegate int F1(IntPtr o, long a);
        [UnmanagedFunctionPointer(CallingConvention.StdCall), SuppressUnmanagedCodeSecurity] delegate int F2(IntPtr o, long a, long b);
        [UnmanagedFunctionPointer(CallingConvention.StdCall), SuppressUnmanagedCodeSecurity] delegate int F3(IntPtr o, long a, long b, long c);
        [UnmanagedFunctionPointer(CallingConvention.StdCall), SuppressUnmanagedCodeSecurity] delegate int F4(IntPtr o, long a, long b, long c, long d);
        [UnmanagedFunctionPointer(CallingConvention.StdCall), SuppressUnmanagedCodeSecurity] delegate int F5(IntPtr o, long a, long b, long c, long d, long e);
        [UnmanagedFunctionPointer(CallingConvention.StdCall), SuppressUnmanagedCodeSecurity] delegate int F6(IntPtr o, long a, long b, long c, long d, long e, long f);

        static class Cache<T> where T : class { [ThreadStatic] public static Dictionary<IntPtr, T> Map; }

        static T Fn<T>(IntPtr o, int slot) where T : class
        {
            if (o == IntPtr.Zero) throw new InvalidOperationException("Обращение к закрытому объекту");
            IntPtr p = (*(IntPtr**)o)[slot];
            var map = Cache<T>.Map ?? (Cache<T>.Map = new Dictionary<IntPtr, T>());
            T f;
            if (!map.TryGetValue(p, out f)) map[p] = f = (T)(object)Marshal.GetDelegateForFunctionPointer(p, typeof(T));
            return f;
        }

        public static int Call(IntPtr o, int s) { return Fn<F0>(o, s)(o); }
        public static int Call(IntPtr o, int s, long a) { return Fn<F1>(o, s)(o, a); }
        public static int Call(IntPtr o, int s, long a, long b) { return Fn<F2>(o, s)(o, a, b); }
        public static int Call(IntPtr o, int s, long a, long b, long c) { return Fn<F3>(o, s)(o, a, b, c); }
        public static int Call(IntPtr o, int s, long a, long b, long c, long d) { return Fn<F4>(o, s)(o, a, b, c, d); }
        public static int Call(IntPtr o, int s, long a, long b, long c, long d, long e) { return Fn<F5>(o, s)(o, a, b, c, d, e); }
        public static int Call(IntPtr o, int s, long a, long b, long c, long d, long e, long f) { return Fn<F6>(o, s)(o, a, b, c, d, e, f); }

        public static void Check(int hr, string what)
        {
            if (hr < 0) throw new COMException(what + string.Format(" (код 0x{0:X8})", hr), hr);
        }

        public static IntPtr Query(IntPtr o, Guid iid)
        {
            IntPtr r = IntPtr.Zero;
            return Call(o, 0, (long)&iid, (long)&r) >= 0 ? r : IntPtr.Zero;
        }

        public static void Free(ref IntPtr o)
        {
            IntPtr p = o; o = IntPtr.Zero;
            if (p != IntPtr.Zero) Call(p, 2);
        }

        public static IntPtr Create(Guid clsid, Guid iid, string what)
        {
            IntPtr r;
            Check(CoCreateInstance(ref clsid, IntPtr.Zero, 1 | 4, ref iid, out r), what);
            return r;
        }

        [DllImport("ole32.dll")] static extern int CoCreateInstance(ref Guid clsid, IntPtr outer, int ctx, ref Guid iid, out IntPtr result);
    }

    static class Clock
    {
        static readonly double Scale = 1e7 / Stopwatch.Frequency;
        // Время в единицах по 100 нс, та же шкала, что у звуковой системы Windows
        public static long Now { get { long t = Stopwatch.GetTimestamp(); return Stopwatch.Frequency == 10000000 ? t : (long)(t * Scale); } }
    }

    // Точный таймер, который не ускоряет системные часы всего компьютера
    sealed class PreciseTimer : IDisposable
    {
        IntPtr handle = CreateWaitableTimerExW(IntPtr.Zero, IntPtr.Zero, 2, 0x1F0003);

        public void WaitUntil(long due)
        {
            long left = due - Clock.Now;
            if (left < 2000) return;
            long rel = -left;
            if (handle != IntPtr.Zero && SetWaitableTimer(handle, ref rel, 0, IntPtr.Zero, IntPtr.Zero, false)) WaitForSingleObject(handle, 1000);
            else System.Threading.Thread.Sleep((int)(left / 10000));
        }

        public void Dispose() { if (handle != IntPtr.Zero) CloseHandle(handle); handle = IntPtr.Zero; }

        [DllImport("kernel32.dll")] static extern IntPtr CreateWaitableTimerExW(IntPtr sec, IntPtr name, int flags, int access);
        [DllImport("kernel32.dll")] static extern bool SetWaitableTimer(IntPtr h, ref long due, int period, IntPtr fn, IntPtr arg, bool resume);
        [DllImport("kernel32.dll")] static extern int WaitForSingleObject(IntPtr h, int ms);
        [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
    }

    static unsafe class Mf
    {
        static Guid FourCC(uint v) { return new Guid(v, 0, 0x10, 0x80, 0, 0, 0xAA, 0, 0x38, 0x9B, 0x71); }

        public static readonly Guid Video = FourCC(0x73646976), Audio = FourCC(0x73647561);
        public static readonly Guid H264 = FourCC(0x34363248), Hevc = FourCC(0x43564548), Nv12 = FourCC(0x3231564E), Aac = FourCC(0x1610), Pcm = FourCC(1);
        public static readonly Guid CatVideoEncoder = new Guid("f79eac7d-e545-4387-bdee-d647d7bde42a");

        public static readonly Guid Major = new Guid("48eba18e-f8c9-4687-bf11-0a74c9f96a8f"), Subtype = new Guid("f7e34c9a-42e8-4714-b74b-cb29d72c35e5");
        public static readonly Guid FrameSize = new Guid("1652c33d-d6b2-4012-b834-72030849a37d"), FrameRate = new Guid("c459a2e8-3d2c-4e44-b132-fee5156c7bb0");
        public static readonly Guid PixelAspect = new Guid("c6376a1e-8d0a-4027-be45-6d9a0ad39bb6"), Interlace = new Guid("e2724bb8-e676-4806-b4b2-a8d6efb44ccd");
        public static readonly Guid Bitrate = new Guid("20332624-fb0d-4d9e-bd0d-cbf6786c102e"), Profile = new Guid("ad76a80b-2d5c-4e0b-b375-64e520137036");
        public static readonly Guid Matrix = new Guid("3e23d450-2c75-4d25-a00e-b91670d12327"), Primaries = new Guid("dbfbe4d7-0740-4ee0-8192-850ab0e21935");
        public static readonly Guid Transfer = new Guid("5fb0fce9-be5c-4935-a811-ec838f8eed93"), Range = new Guid("c21b8ee5-b956-4071-8daf-325edf5cab11");
        public static readonly Guid SeqHeader = new Guid("3c036de7-3ad0-4c9e-9216-ee6d6ac21cb3");
        public static readonly Guid Channels = new Guid("37e48bf5-645e-4c5b-89de-ada9e29b696a"), SampleRate = new Guid("5faeeae7-0290-4c31-9e8a-c534f68d9dba");
        public static readonly Guid Bits = new Guid("f2deb57f-40fa-4764-aa33-ed4f2d1ff669"), BytesPerSec = new Guid("1aab75c8-cfef-451c-ab95-ac034b8e1731");
        public static readonly Guid BlockAlign = new Guid("322de230-9eeb-43bd-ab7a-ff412251541d");
        public static readonly Guid AsyncUnlock = new Guid("e5666d6b-3422-4eb6-a421-da7db1f8e207"), FriendlyName = new Guid("314ffbae-5b41-4c95-9c19-4e7d586face3");
        public static readonly Guid AdapterLuid = new Guid("1d39518c-e220-4da8-a07f-ba172552d6b1");
        public static readonly Guid IidTransform = new Guid("bf94c121-5b05-4e6f-8000-ba598961414d"), IidEvents = new Guid("2cd0bd52-bcd5-4b89-b62c-eadc0c031e7d");
        public static readonly Guid IidCodecApi = new Guid("901db4c7-31ce-41a2-85dc-8fa0bf41b8da"), IidTexture2D = new Guid("6f15aaf2-d208-4e89-9ab4-489535d34f9c");

        public const int NeedMoreInput = unchecked((int)0xC00D6D72), StreamChange = unchecked((int)0xC00D6D61);

        [DllImport("mfplat.dll")] public static extern int MFStartup(int version, int flags);
        [DllImport("mfplat.dll")] public static extern int MFShutdown();
        [DllImport("mfplat.dll")] public static extern int MFCreateMediaType(out IntPtr type);
        [DllImport("mfplat.dll")] public static extern int MFCreateAttributes(out IntPtr attrs, int size);
        [DllImport("mfplat.dll")] public static extern int MFCreateSample(out IntPtr sample);
        [DllImport("mfplat.dll")] public static extern int MFCreateMemoryBuffer(int size, out IntPtr buffer);
        [DllImport("mfplat.dll")] public static extern int MFCreateDXGISurfaceBuffer(ref Guid iid, IntPtr surface, int index, bool bottomUp, out IntPtr buffer);
        [DllImport("mfplat.dll")] public static extern int MFCreateDXGIDeviceManager(out int token, out IntPtr manager);
        [DllImport("mfplat.dll")] public static extern int MFTEnum2(Guid category, int flags, ref Guid2 input, ref Guid2 output, IntPtr attrs, out IntPtr list, out int count);

        [StructLayout(LayoutKind.Sequential)] public struct Guid2 { public Guid A, B; }

        public static void SetInt(IntPtr a, Guid key, int v) { Com.Call(a, 21, (long)&key, v); }
        public static void SetLong(IntPtr a, Guid key, long v) { Com.Call(a, 22, (long)&key, v); }
        public static void SetGuid(IntPtr a, Guid key, Guid v) { Com.Call(a, 24, (long)&key, (long)&v); }
        public static long Pair(int hi, int lo) { return ((long)hi << 32) | (uint)lo; }

        public static byte[] GetBlob(IntPtr a, Guid key)
        {
            int size = 0;
            if (Com.Call(a, 14, (long)&key, (long)&size) < 0 || size == 0) return null;
            var data = new byte[size];
            fixed (byte* p = data) return Com.Call(a, 15, (long)&key, (long)p, size, (long)&size) < 0 ? null : data;
        }

        public static string GetString(IntPtr a, Guid key)
        {
            char* text = stackalloc char[200]; int len = 0;
            return Com.Call(a, 12, (long)&key, (long)text, 200, (long)&len) < 0 ? "" : new string(text, 0, len);
        }

        // Образец с одним буфером; буфер переходит во владение образца
        public static IntPtr Sample(IntPtr buffer, long pts, long duration)
        {
            IntPtr s;
            Com.Check(MFCreateSample(out s), "Не создан образец");
            Com.Call(s, 42, (long)buffer);
            Com.Call(buffer, 2);
            Com.Call(s, 36, pts);
            Com.Call(s, 38, duration);
            return s;
        }

        // Забрать сжатые данные. Возвращает код ProcessOutput.
        public static int Pull(IntPtr mft, int streamId, bool selfAlloc, int size, ref byte[] data, out int len, out long pts)
        {
            len = 0; pts = 0;
            IntPtr sample = IntPtr.Zero;
            if (selfAlloc)
            {
                IntPtr b;
                Com.Check(MFCreateMemoryBuffer(Math.Max(size, 4096), out b), "Не хватило памяти");
                sample = Sample(b, 0, 0);
            }
            long* o = stackalloc long[4]; // MFT_OUTPUT_DATA_BUFFER
            o[0] = streamId; o[1] = (long)sample; o[2] = 0; o[3] = 0;
            int status = 0;
            int hr = Com.Call(mft, 25, 0, 1, (long)o, (long)&status);
            IntPtr events = (IntPtr)o[3];
            Com.Free(ref events);
            sample = (IntPtr)o[1];
            if (hr >= 0 && sample != IntPtr.Zero)
            {
                IntPtr buf = IntPtr.Zero;
                if (Com.Call(sample, 41, (long)&buf) >= 0)
                {
                    byte* p; int max, cur;
                    long t; Com.Call(sample, 35, (long)&t); pts = t;
                    if (Com.Call(buf, 3, (long)&p, (long)&max, (long)&cur) >= 0)
                    {
                        if (data == null || data.Length < cur) data = new byte[Math.Max(cur * 3 / 2, 65536)];
                        Marshal.Copy((IntPtr)p, data, 0, cur);
                        len = cur;
                        Com.Call(buf, 4);
                    }
                    Com.Free(ref buf);
                }
            }
            Com.Free(ref sample);
            return hr;
        }
    }
}
