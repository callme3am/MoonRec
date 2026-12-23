// Запись MP4 и буфер повтора. Рядом с записью ведётся журнал кадров: если компьютер выключится,
// при следующем запуске файл дописывается и открывается как обычно.
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace MoonRec
{
    sealed class VideoFormat
    {
        public int Width, Height, Fps;
        public bool Hevc, Audio;
        public byte[][] ParamSets;
    }

    sealed class Mp4Writer
    {
        const int Scale = 60000;            // делится на 30, 60 и 120 без остатка
        public const int AacDelay = 1024;   // кодировщик AAC задерживает звук на один блок

        sealed class Track
        {
            public List<int> Sizes = new List<int>(), Keys = new List<int>(), ChunkCount = new List<int>();
            public List<long> Chunks = new List<long>(), Times = new List<long>();
            public long First = -1;
            public int Count;
        }

        public readonly string Path;
        public long StartPts = -1, LastVideo;
        public long Bytes { get { return pos; } }
        readonly VideoFormat format;
        readonly Track video = new Track(), audio = new Track();
        readonly FileStream file;
        BinaryWriter journal; readonly string journalPath;
        Track last;
        long pos, mdat, flushAt;

        public Mp4Writer(string path, VideoFormat format, string journalPath)
        {
            Path = path; this.format = format; this.journalPath = journalPath;
            file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 1 << 18);
            var head = new Box();
            int f = head.Open("ftyp");
            head.Text("isom").U32(0x200).Text("isom").Text("iso2").Text(format.Hevc ? "hvc1" : "avc1").Text("mp41");
            head.Close(f);
            mdat = head.Length;
            head.U32(1).Text("mdat").U64(0);
            file.Write(head.Data, 0, head.Length);
            pos = head.Length;
        }

        // Восстановление: файл уже на диске, добавляем только оглавление
        Mp4Writer(string path, VideoFormat format, FileStream file, long mdat, long pos)
        {
            Path = path; this.format = format; this.file = file; this.mdat = mdat; this.pos = pos;
        }

        void OpenJournal()
        {
            if (journalPath == null) return;
            journal = new BinaryWriter(new FileStream(journalPath, FileMode.Create, FileAccess.Write, FileShare.Read, 1 << 14));
            journal.Write(Path); journal.Write(format.Width); journal.Write(format.Height); journal.Write(format.Fps);
            journal.Write(format.Hevc); journal.Write(format.Audio); journal.Write(mdat); journal.Write(pos);
            journal.Write(format.ParamSets.Length);
            foreach (byte[] p in format.ParamSets) { journal.Write(p.Length); journal.Write(p); }
        }

        public void Video(byte[] d, int n, long pts, bool key)
        {
            if (StartPts < 0)
            {
                if (!key) return;
                StartPts = pts;
                OpenJournal();
            }
            LastVideo = pts;
            Add(video, d, n, pts, key);
            if (journal != null && pts > flushAt)
            {
                flushAt = pts + 10000000;
                file.Flush(); journal.Flush();
            }
        }

        public void Audio(byte[] d, int n, long pts)
        {
            if (StartPts < 0 || pts + 1024 * 10000000L / 48000 <= StartPts) return;
            Add(audio, d, n, pts, true);
        }

        void Add(Track t, byte[] d, int n, long pts, bool key)
        {
            file.Write(d, 0, n);
            Note(t, n, pts, key);
            if (journal != null) { journal.Write((byte)((t == audio ? 2 : 0) | (key ? 1 : 0))); journal.Write(n); journal.Write(pts); }
        }

        void Note(Track t, int n, long pts, bool key)
        {
            if (t.First < 0) t.First = pts;
            if (last != t) { t.Chunks.Add(pos); t.ChunkCount.Add(0); last = t; }
            t.ChunkCount[t.ChunkCount.Count - 1]++;
            t.Sizes.Add(n); t.Count++;
            if (t == video) { t.Times.Add((pts - StartPts) * Scale / 100000 + 50); if (key) t.Keys.Add(t.Count); }
            pos += n;
        }

        // true — файл готов, false — записывать было нечего
        public bool Close()
        {
            bool ok = video.Count > 0;
            if (ok) Finish();
            file.Dispose();
            if (journal != null) { journal.Dispose(); journal = null; }
            if (!ok) File.Delete(Path);
            if (journalPath != null && File.Exists(journalPath)) File.Delete(journalPath);
            return ok;
        }

        void Finish()
        {
            long size = pos - mdat;
            byte[] moov = Moov();
            file.Write(moov, 0, moov.Length);
            file.Flush();
            file.Position = mdat + 8;
            var b = new Box(); b.U64(size);
            file.Write(b.Data, 0, 8);
            file.Flush(true);
        }

        byte[] Moov()
        {
            // длительности кадров в тиках 1/60000 с
            var delta = new int[video.Count];
            long lastTick = 0, end = 0;
            for (int i = 0; i < video.Count; i++)
            {
                long t = video.Times[i] / 100;
                if (i > 0) delta[i - 1] = (int)Math.Max(1, t - lastTick);
                lastTick = t;
            }
            delta[video.Count - 1] = Scale / format.Fps;
            foreach (int d in delta) end += d;
            long audioLen = audio.Count * 1024L;
            long movie = Math.Max(end, 0);

            var b = new Box();
            int moov = b.Open("moov");
            int m = b.Open("mvhd");
            b.U32(0).U32(0).U32(0).U32(Scale).U32((uint)movie).U32(0x10000).U16(0x100).Zero(10).Identity().Zero(24).U32(3);
            b.Close(m);

            // видео
            int trak = b.Open("trak");
            TrackHead(b, 1, movie, false);
            int mdia = MediaHead(b, Scale, end, "vide", "VideoHandler");
            int minf = b.Open("minf");
            m = b.Open("vmhd"); b.U32(1).Zero(8); b.Close(m);
            DataRef(b);
            int stbl = b.Open("stbl");
            m = b.Open("stsd"); b.U32(0).U32(1);
            int e = b.Open(format.Hevc ? "hvc1" : "avc1");
            b.Zero(6).U16(1).Zero(16).U16(format.Width).U16(format.Height).U32(0x480000).U32(0x480000).U32(0).U16(1).Zero(32).U16(24).U16(0xFFFF);
            if (format.Hevc) HevcConfig(b); else AvcConfig(b);
            int c = b.Open("colr"); b.Text("nclx").U16(1).U16(1).U16(1).U8(0); b.Close(c);
            b.Close(e); b.Close(m);
            m = b.Open("stts"); b.U32(0);
            int at = b.Length, runs = 0; b.U32(0);
            for (int i = 0; i < delta.Length; )
            {
                int j = i; while (j < delta.Length && delta[j] == delta[i]) j++;
                b.U32((uint)(j - i)).U32((uint)delta[i]); runs++; i = j;
            }
            b.Patch(at, (uint)runs); b.Close(m);
            m = b.Open("stss"); b.U32(0).U32((uint)video.Keys.Count);
            foreach (int k in video.Keys) b.U32((uint)k);
            b.Close(m);
            Tables(b, video);
            b.Close(stbl); b.Close(minf); b.Close(mdia); b.Close(trak);

            // звук
            if (audio.Count > 0)
            {
                trak = b.Open("trak");
                TrackHead(b, 2, movie, true);
                int edts = b.Open("edts"); m = b.Open("elst");
                long lead = (long)Math.Round((StartPts - audio.First) * 48000 / 1e7);   // сколько звука лежит раньше первого кадра
                long gap = lead < 0 ? -lead * Scale / 48000 : 0;
                long from = Math.Max(0, lead) + AacDelay;
                long play = Math.Min(movie - gap, (audioLen - from) * Scale / 48000);
                b.U32(0).U32(gap > 0 ? 2u : 1u);
                if (gap > 0) b.U32((uint)gap).U32(0xFFFFFFFF).U32(0x10000);
                b.U32((uint)Math.Max(0, play)).U32((uint)from).U32(0x10000);
                b.Close(m); b.Close(edts);
                mdia = MediaHead(b, 48000, audioLen, "soun", "SoundHandler");
                minf = b.Open("minf");
                m = b.Open("smhd"); b.U32(0).U32(0); b.Close(m);
                DataRef(b);
                stbl = b.Open("stbl");
                m = b.Open("stsd"); b.U32(0).U32(1);
                e = b.Open("mp4a");
                b.Zero(6).U16(1).Zero(8).U16(2).U16(16).U32(0).U32(48000u << 16);
                c = b.Open("esds");
                b.U32(0).U8(3).U8(25).U16(2).U8(0).U8(4).U8(17).U8(0x40).U8(0x15).Zero(3).U32(192000).U32(192000).U8(5).U8(2).U8(0x11).U8(0x90).U8(6).U8(1).U8(2);
                b.Close(c); b.Close(e); b.Close(m);
                m = b.Open("stts"); b.U32(0).U32(1).U32((uint)audio.Count).U32(1024); b.Close(m);
                Tables(b, audio);
                b.Close(stbl); b.Close(minf); b.Close(mdia); b.Close(trak);
            }
            b.Close(moov);
            var r = new byte[b.Length];
            Buffer.BlockCopy(b.Data, 0, r, 0, r.Length);
            return r;
        }

        void TrackHead(Box b, int id, long duration, bool sound)
        {
            int m = b.Open("tkhd");
            b.U32(3).U32(0).U32(0).U32((uint)id).U32(0).U32((uint)duration).Zero(8).U16(0).U16(0).U16(sound ? 0x100 : 0).U16(0).Identity();
            b.U32(sound ? 0 : (uint)format.Width << 16).U32(sound ? 0 : (uint)format.Height << 16);
            b.Close(m);
        }

        static int MediaHead(Box b, int scale, long duration, string kind, string name)
        {
            int mdia = b.Open("mdia");
            int m = b.Open("mdhd");
            b.U32(1 << 24).U64(0).U64(0).U32((uint)scale).U64(duration).U16(0x55C4).U16(0);
            b.Close(m);
            m = b.Open("hdlr"); b.U32(0).U32(0).Text(kind).Zero(12).Text(name).U8(0); b.Close(m);
            return mdia;
        }

        static void DataRef(Box b)
        {
            int d = b.Open("dinf"), r = b.Open("dref"); b.U32(0).U32(1);
            int u = b.Open("url "); b.U32(1); b.Close(u); b.Close(r); b.Close(d);
        }

        static void Tables(Box b, Track t)
        {
            int m = b.Open("stsc"); b.U32(0);
            int at = b.Length, runs = 0; b.U32(0);
            for (int i = 0; i < t.ChunkCount.Count; i++)
                if (i == 0 || t.ChunkCount[i] != t.ChunkCount[i - 1]) { b.U32((uint)i + 1).U32((uint)t.ChunkCount[i]).U32(1); runs++; }
            b.Patch(at, (uint)runs); b.Close(m);
            m = b.Open("stsz"); b.U32(0).U32(0).U32((uint)t.Count);
            foreach (int s in t.Sizes) b.U32((uint)s);
            b.Close(m);
            m = b.Open("co64"); b.U32(0).U32((uint)t.Chunks.Count);
            foreach (long o in t.Chunks) b.U64(o);
            b.Close(m);
        }

        void AvcConfig(Box b)
        {
            byte[] s = format.ParamSets[0], p = format.ParamSets[1];
            int m = b.Open("avcC");
            b.U8(1).U8(s[1]).U8(s[2]).U8(s[3]).U8(0xFF).U8(0xE1).U16(s.Length).Raw(s).U8(1).U16(p.Length).Raw(p);
            if (s[1] >= 100) b.U8(0xFD).U8(0xF8).U8(0xF8).U8(0);
            b.Close(m);
        }

        void HevcConfig(Box b)
        {
            // заголовок SPS без вставных байтов 03
            byte[] s = format.ParamSets[1]; var r = new List<byte>();
            for (int i = 2, z = 0; i < s.Length && r.Count < 13; i++)
            {
                if (z >= 2 && s[i] == 3) { z = 0; continue; }
                z = s[i] == 0 ? z + 1 : 0;
                r.Add(s[i]);
            }
            int m = b.Open("hvcC");
            b.U8(1);
            for (int i = 1; i <= 12; i++) b.U8(r[i]);
            b.U16(0xF000).U8(0xFC).U8(0xFD).U8(0xF8).U8(0xF8).U16(0).U8(((r[0] >> 1 & 7) + 1) << 3 | (r[0] & 1) << 2 | 3).U8(3);
            for (int i = 0; i < 3; i++) b.U8(0x80 | (32 + i)).U16(1).U16(format.ParamSets[i].Length).Raw(format.ParamSets[i]);
            b.Close(m);
        }

        // Дописать запись, оборванную выключением или сбоем. Возвращает путь к файлу или null.
        public static string Recover(string journalPath)
        {
            Mp4Writer w = null;
            using (var r = new BinaryReader(File.OpenRead(journalPath)))
            {
                string path = r.ReadString();
                var f = new VideoFormat { Width = r.ReadInt32(), Height = r.ReadInt32(), Fps = r.ReadInt32(), Hevc = r.ReadBoolean(), Audio = r.ReadBoolean() };
                long mdat = r.ReadInt64(), pos = r.ReadInt64();
                f.ParamSets = new byte[r.ReadInt32()][];
                for (int i = 0; i < f.ParamSets.Length; i++) f.ParamSets[i] = r.ReadBytes(r.ReadInt32());
                if (File.Exists(path))
                {
                    var fs = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
                    w = new Mp4Writer(path, f, fs, mdat, pos);
                    long length = fs.Length;
                    while (r.BaseStream.Length - r.BaseStream.Position >= 13)
                    {
                        byte kind = r.ReadByte(); int n = r.ReadInt32(); long pts = r.ReadInt64();
                        if (n <= 0 || w.pos + n > length) break;
                        if (w.StartPts < 0) w.StartPts = pts;
                        w.Note((kind & 2) != 0 ? w.audio : w.video, n, pts, (kind & 1) != 0);
                    }
                    fs.SetLength(w.pos);
                    fs.Position = w.pos;
                }
            }
            bool ok = w != null && w.Close();
            File.Delete(journalPath);
            return ok ? w.Path : null;
        }

        // Сборщик двоичных блоков MP4
        sealed class Box
        {
            public byte[] Data = new byte[4096]; public int Length;
            void Need(int n) { if (Length + n > Data.Length) Array.Resize(ref Data, Math.Max(Data.Length * 2, Length + n)); }
            public Box U8(int v) { Need(1); Data[Length++] = (byte)v; return this; }
            public Box U16(int v) { return U8(v >> 8).U8(v); }
            public Box U32(uint v) { Need(4); Patch(Length, v); Length += 4; return this; }
            public Box U64(long v) { return U32((uint)(v >> 32)).U32((uint)v); }
            public Box Zero(int n) { Need(n); Length += n; return this; }
            public Box Raw(byte[] d) { Need(d.Length); Buffer.BlockCopy(d, 0, Data, Length, d.Length); Length += d.Length; return this; }
            public Box Text(string s) { return Raw(Encoding.ASCII.GetBytes(s)); }
            public Box Identity() { return U32(0x10000).Zero(12).U32(0x10000).Zero(12).U32(0x40000000); }
            public void Patch(int at, uint v) { Data[at] = (byte)(v >> 24); Data[at + 1] = (byte)(v >> 16); Data[at + 2] = (byte)(v >> 8); Data[at + 3] = (byte)v; }
            public int Open(string name) { int at = Length; U32(0).Text(name); return at; }
            public void Close(int at) { Patch(at, (uint)(Length - at)); }
        }
    }

    // Последние минуты в сжатом виде. Лежат во временных файлах, а не в памяти; старые куски удаляются сами.
    sealed class ReplayBuffer : IDisposable
    {
        struct Entry { public long Offset, Pts; public int Size; public bool Key, Audio; }

        sealed class Part
        {
            public FileStream File; public string Path; public long Length; public int Users = 1;
            public List<Entry> Items = new List<Entry>();
            public void Release() { if (System.Threading.Interlocked.Decrement(ref Users) == 0) File.Dispose(); }
        }

        readonly string dir; readonly long span;
        readonly List<Part> parts = new List<Part>();
        int number;

        public ReplayBuffer(string dir, int seconds)
        {
            this.dir = dir; span = seconds * 10000000L;
            Directory.CreateDirectory(dir);
        }

        public void Add(byte[] d, int n, long pts, bool key, bool audio)
        {
            Part p = parts.Count > 0 ? parts[parts.Count - 1] : null;
            if (p == null ? key && !audio : key && !audio && pts - p.Items[0].Pts > 200000000)
            {
                p = new Part { Path = System.IO.Path.Combine(dir, "part" + number++ + ".tmp") };
                p.File = new FileStream(p.Path, FileMode.Create, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete, 1 << 16, FileOptions.DeleteOnClose);
                System.IO.File.SetAttributes(p.Path, FileAttributes.Temporary | FileAttributes.NotContentIndexed);
                parts.Add(p);
                while (parts.Count > 1 && parts[1].Items.Count > 0 && parts[1].Items[0].Pts < pts - span) { parts[0].Release(); parts.RemoveAt(0); }
            }
            if (p == null) return;
            p.File.Write(d, 0, n);
            p.Items.Add(new Entry { Offset = p.Length, Pts = pts, Size = n, Key = key, Audio = audio });
            p.Length += n;
        }

        // Снимок буфера; сама сборка файла идёт потом, не мешая записи
        public Func<string, VideoFormat, bool> Snapshot(long now)
        {
            var list = new List<KeyValuePair<Part, Entry[]>>();
            foreach (Part p in parts)
            {
                p.File.Flush();
                System.Threading.Interlocked.Increment(ref p.Users);
                list.Add(new KeyValuePair<Part, Entry[]>(p, p.Items.ToArray()));
            }
            long from = now - span;
            return delegate(string path, VideoFormat format)
            {
                try
                {
                    long start = long.MaxValue;
                    foreach (var p in list) foreach (Entry e in p.Value) if (e.Key && !e.Audio && (start == long.MaxValue || e.Pts <= from)) start = e.Pts;
                    if (start == long.MaxValue) return false;
                    var w = new Mp4Writer(path, format, null);
                    var buf = new byte[1 << 18];
                    try
                    {
                        foreach (var p in list)
                            using (var f = new FileStream(p.Key.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16))
                            {
                                foreach (Entry e in p.Value)
                                {
                                    if (e.Pts > now || e.Pts < start && !e.Audio) continue;
                                    if (buf.Length < e.Size) buf = new byte[e.Size * 3 / 2];
                                    if (f.Position != e.Offset) f.Position = e.Offset;
                                    for (int got = 0; got < e.Size; ) { int r = f.Read(buf, got, e.Size - got); if (r <= 0) throw new EndOfStreamException(); got += r; }
                                    if (e.Audio) w.Audio(buf, e.Size, e.Pts); else w.Video(buf, e.Size, e.Pts, e.Key);
                                }
                            }
                    }
                    catch { w.Close(); File.Delete(path); throw; }
                    return w.Close();
                }
                finally { foreach (var p in list) p.Key.Release(); }
            };
        }

        public void Dispose() { foreach (Part p in parts) p.Release(); parts.Clear(); }
    }
}
