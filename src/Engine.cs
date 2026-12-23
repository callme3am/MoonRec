// Движок: один захват и один кодировщик кормят и запись, и повтор. Когда оба выключены, всё выгружается.
using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace MoonRec
{
    static class Log
    {
        static readonly object Gate = new object();
        public static string File_;
        public static void Write(string s)
        {
            try
            {
                lock (Gate)
                {
                    if (File_ == null) return;
                    if (File.Exists(File_) && new FileInfo(File_).Length > 200000) File.Delete(File_);
                    File.AppendAllText(File_, DateTime.Now.ToString("dd.MM HH:mm:ss.fff  ") + s + "\r\n", Encoding.UTF8);
                }
            }
            catch { }
        }
    }

    sealed class Engine
    {
        public const int ReplaySeconds = 300;

        public Action<string> Failed;       // вызывается из рабочего потока
        public string DataDir;
        public string EncoderName = "", Notice;

        readonly object gate = new object(), life = new object();
        Settings used;
        ScreenSource screen; VideoEncoder video; SoundTrack sound;
        Thread thread;
        volatile bool stop;
        Mp4Writer writer; ReplayBuffer replay;
        long startedAt, stopAt, lastVideo, lastAudio;
        Exception broken;
        string shotPath; ManualResetEvent shotDone; Exception shotError;
        int width, height, fps;
        public int Frames, Dropped;

        public bool Recording { get { return writer != null; } }
        public bool Replaying { get { return replay != null; } }
        public bool Active { get { return thread != null; } }
        public TimeSpan Elapsed { get { long s = startedAt; return s == 0 ? TimeSpan.Zero : TimeSpan.FromTicks(Math.Max(0, Clock.Now - s)); } }
        public float SystemPeak { get { var s = sound; return s == null ? 0 : s.SystemPeak; } }
        public float MicPeak { get { var s = sound; return s == null ? 0 : s.MicPeak; } }

        // ---------- включение и выключение ----------

        void Up(Settings s, IntPtr monitor)
        {
            if (thread != null) return;
            used = s.Copy();
            Com.Check(Mf.MFStartup(0x20070, 0), "Видеосистема Windows недоступна");
            stop = false; broken = null; Notice = null; Frames = Dropped = 0; lastVideo = lastAudio = 0;
            try
            {
                screen = new ScreenSource(monitor);
                screen.WaitFirst();
                Size size = screen.DesktopSize;
                double k = Math.Min(1, 4096.0 / Math.Max(size.Width, size.Height));
                width = (int)(size.Width * k) & ~1; height = (int)(size.Height * k) & ~1; fps = used.Fps;
                screen.PreparePool(width, height, 10);
                try { video = new VideoEncoder(screen, width, height, fps, used.Mbit, used.Hevc, used.CpuOnly, OnVideo); }
                catch (Exception e)
                {
                    if (!used.Hevc) throw;
                    Notice = e.Message + ", пишу в H.264"; used.Hevc = false;
                    video = new VideoEncoder(screen, width, height, fps, used.Mbit, false, used.CpuOnly, OnVideo);
                }
                if (!video.Hardware && fps > 30)
                {
                    // процессору тяжело: уменьшаем частоту
                    video.Dispose(); fps = 30;
                    video = new VideoEncoder(screen, width, height, fps, used.Mbit, false, true, OnVideo);
                    Notice = "Видеокарта не умеет сжимать видео, пишу процессором, 30 кадров";
                }
                EncoderName = video.Name;
                long origin = Clock.Now;
                if (used.SystemSound || used.Mic != MicMode.Off)
                    sound = new SoundTrack(origin, used.SystemSound, used.Mic, used.MicKey, OnAudio);
                thread = new Thread(Run) { IsBackground = true, Name = "video", Priority = ThreadPriority.Highest };
                thread.Start();
            }
            catch { Down(); throw; }
        }

        void Down()
        {
            stop = true;
            if (thread != null) thread.Join(5000);
            thread = null;
            if (sound != null) sound.Dispose(); sound = null;
            if (video != null) video.Dispose(); video = null;
            if (screen != null) screen.Dispose(); screen = null;
            Mf.MFShutdown();
        }

        void Run()
        {
            try
            {
                using (var timer = new PreciseTimer())
                {
                    long start = Clock.Now, n = 0;
                    IntPtr frame = IntPtr.Zero;
                    while (!stop)
                    {
                        long due = start + n * 10000000 / fps;
                        timer.WaitUntil(due);
                        if (stop) break;
                        // опоздали больше чем на кадр: пропускаем, а не догоняем
                        long now = Clock.Now, slot = (now - start) * fps / 10000000;
                        if (slot > n + 1) { Dropped += (int)(slot - n); n = slot; due = start + n * 10000000 / fps; }
                        bool changed = screen.Grab(0);
                        if (shotPath != null) TakeShot();
                        if (!video.Full)
                        {
                            if (changed || frame == IntPtr.Zero) frame = screen.Render();
                            video.Submit(frame, due);
                            Frames++;
                        }
                        else { Dropped++; if (changed) frame = IntPtr.Zero; if (video.Error != null) throw video.Error; }
                        if (broken != null) throw broken;
                        if (writer != null && now > guardAt) { guardAt = now + 50000000; Guard(); }
                        n++;
                    }
                }
            }
            catch (Exception e)
            {
                Log.Write("сбой: " + e);
                string text = e is IOException ? "Не удаётся писать на диск: " + e.Message : e.Message;
                ThreadPool.QueueUserWorkItem(delegate { lock (life) Abort(); if (Failed != null) Failed(text); });
            }
        }

        // Раз в пять секунд: не дать экрану уснуть и вовремя заметить, что кончается место
        long guardAt;
        void Guard()
        {
            SetThreadExecutionState(3);
            var w = writer; long free = long.MaxValue;
            try { if (w != null) free = new DriveInfo(Path.GetPathRoot(w.Path)).AvailableFreeSpace; } catch (ArgumentException) { }
            if (free < 300L << 20) throw new IOException("почти не осталось места");
        }
        [DllImport("kernel32.dll")] static extern uint SetThreadExecutionState(uint flags);

        void Abort()
        {
            Mp4Writer w; ReplayBuffer r;
            lock (gate) { w = writer; writer = null; r = replay; replay = null; startedAt = 0; }
            if (w != null) try { w.Close(); } catch (Exception e) { Log.Write("закрытие: " + e.Message); }
            if (r != null) r.Dispose();
            if (thread != null) Down();
        }

        // ---------- потоки сжатых данных ----------

        void OnVideo(byte[] d, int n, long pts, bool key)
        {
            lock (gate)
            {
                try
                {
                    if (replay != null) replay.Add(d, n, pts, key, false);
                    if (writer != null && (stopAt == 0 || pts <= stopAt))
                    {
                        writer.Video(d, n, pts, key);
                        if (startedAt == 0 && writer.StartPts > 0) startedAt = writer.StartPts;
                    }
                }
                catch (Exception e) { broken = e; }
                lastVideo = pts;
            }
        }

        void OnAudio(byte[] d, int n, long pts, bool key)
        {
            lock (gate)
            {
                try
                {
                    if (replay != null) replay.Add(d, n, pts, false, true);
                    if (writer != null && (stopAt == 0 || pts <= stopAt)) writer.Audio(d, n, pts);
                }
                catch (Exception e) { broken = e; }
                lastAudio = pts;
            }
        }

        VideoFormat Format()
        {
            return new VideoFormat { Width = width, Height = height, Fps = fps, Hevc = video.Hevc, Audio = sound != null, ParamSets = video.ParamSets };
        }

        // Наборы параметров приходят с первым кадром
        VideoFormat WaitFormat()
        {
            for (int i = 0; i < 200 && video.ParamSets == null; i++) { if (video.Error != null) throw video.Error; Thread.Sleep(10); }
            if (video.ParamSets == null) throw new InvalidOperationException("Кодировщик молчит");
            return Format();
        }

        // ---------- действия; вызываются по одному из фоновой очереди ----------

        public static string NewFile(string dir, string prefix, string ext)
        {
            Directory.CreateDirectory(dir);
            string name = Path.Combine(dir, prefix + " " + DateTime.Now.ToString("yyyy-MM-dd HH-mm-ss")), path = name + ext;
            for (int i = 2; File.Exists(path); i++) path = name + " (" + i + ")" + ext;
            return path;
        }

        public void StartRecord(Settings s, IntPtr monitor)
        {
            lock (life)
            {
                if (writer != null) return;
                Up(s, monitor);
                try
                {
                    var f = WaitFormat();
                    var w = new Mp4Writer(NewFile(s.Folder, "Запись", ".mp4"), f, Path.Combine(DataDir, "journal.tmp"));
                    lock (gate) { stopAt = 0; startedAt = 0; writer = w; }
                    video.ForceKey();
                }
                catch { if (replay == null) Down(); throw; }
            }
        }

        // Дождаться, пока кодировщики отдадут всё, что было на экране и в колонках до этого момента
        void CatchUp(long end)
        {
            for (int i = 0; i < 100 && broken == null; i++)
            {
                lock (gate) if (lastVideo >= end - 10000000 / fps && (sound == null || lastAudio + 300000 >= end)) break;
                Thread.Sleep(10);
            }
        }

        public string StopRecord()
        {
            lock (life)
            {
                if (writer == null) return null;
                long end = Clock.Now;
                lock (gate) stopAt = end;
                CatchUp(end);
                Mp4Writer w;
                lock (gate) { w = writer; writer = null; startedAt = 0; stopAt = 0; }
                try { return w.Close() ? w.Path : null; }
                finally { if (replay == null) Down(); }
            }
        }

        public void StartReplay(Settings s, IntPtr monitor)
        {
            lock (life)
            {
                if (replay != null) return;
                Up(s, monitor);
                try
                {
                    var r = new ReplayBuffer(Path.Combine(DataDir, "replay"), ReplaySeconds);
                    lock (gate) replay = r;
                    video.ForceKey();
                }
                catch { if (writer == null) Down(); throw; }
            }
        }

        public void StopReplay()
        {
            lock (life)
            {
                ReplayBuffer r;
                lock (gate) { r = replay; replay = null; }
                if (r == null) return;
                r.Dispose();
                if (writer == null) Down();
            }
        }

        public string SaveReplay(string folder)
        {
            Func<string, VideoFormat, bool> build; VideoFormat f;
            lock (life)
            {
                if (replay == null) return null;
                long end = Clock.Now;
                f = WaitFormat();
                CatchUp(end);
                lock (gate) build = replay.Snapshot(end);
            }
            string path = NewFile(folder, "Повтор", ".mp4");
            return build(path, f) ? path : null;
        }

        void TakeShot()
        {
            try { SaveShot(screen, shotPath); } catch (Exception e) { shotError = e; }
            shotPath = null;
            shotDone.Set();
        }

        static void SaveShot(ScreenSource s, string path)
        {
            using (Bitmap b = s.Screenshot()) b.Save(path, ImageFormat.Png);
        }

        public string Screenshot(string folder, IntPtr monitor)
        {
            lock (life)
            {
                string path = NewFile(folder, "Снимок", ".png");
                if (thread != null)
                {
                    using (shotDone = new ManualResetEvent(false))
                    {
                        shotError = null; shotPath = path;
                        if (!shotDone.WaitOne(3000)) { shotPath = null; throw new InvalidOperationException("Экран не ответил"); }
                    }
                    if (shotError != null) throw shotError;
                }
                else using (var s = new ScreenSource(monitor)) { s.WaitFirst(); SaveShot(s, path); }
                return path;
            }
        }
    }
}
