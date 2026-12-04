using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using Concentus;
using Concentus.Enums;

namespace VRMR
{
    /// <summary>
    ///     A take's sound inside its file: an <c>AUDH</c> chunk (JSON <see cref="SoundHeader" />) and <c>AUDP</c> chunks of
    ///     Opus packets, 20 ms each at 48 kHz stereo. <c>AUDP</c>: i64 index of the first packet, i32 count, count × u16
    ///     packet lengths, count × u8 peaks (the loudest input sample of each packet, 0..255), count × u8 RMS levels, then
    ///     the packets. A chunk without the RMS table (the first version) reads with half the peak. Output sample s of the
    ///     decoder is at take time <see cref="SoundHeader.Start" /> + (s − <see cref="SoundHeader.PreSkip" />) / 48000, and
    ///     the levels of packet k cover take times from Start + k × 0.02 s.
    /// </summary>
    public static class TakeSound
    {
        public const int Rate = 48000, Channels = 2, FrameSize = 960, Bitrate = 96000;

        /// <summary>Packets per <c>AUDP</c> chunk when a take is saved (10 s).</summary>
        const int SavedChunkPackets = 500;

        /// <summary>The most packets a take's sound can hold (48 hours): a damaged chunk claiming more is skipped.</summary>
        const long MaxPackets = 48L * 3600 * Rate / FrameSize;

        public static readonly uint AUDH = Tag("AUDH"), AUDP = Tag("AUDP");

        static readonly Lock CacheLock = new();
        static SoundIndex _index;
        static string _indexKey;

        /// <summary>Seconds of sound in one packet.</summary>
        public static double PacketSeconds => (double)FrameSize / Rate;

        static uint Tag(string s)
        {
            return (uint)(s[0] | (s[1] << 8) | (s[2] << 16) | (s[3] << 24));
        }

        /// <summary>An Opus encoder with the settings of a take's sound.</summary>
        public static IOpusEncoder NewEncoder()
        {
            // the managed codec only: no probing for an opus library on the system
            OpusCodecFactory.AttemptToUseNativeLibrary = false;
            var e = OpusCodecFactory.CreateEncoder(Rate, Channels, OpusApplication.OPUS_APPLICATION_AUDIO);
            e.Bitrate = Bitrate;
            e.Complexity = 10;
            e.UseVBR = true;
            e.UseConstrainedVBR = false;
            return e;
        }

        public static IOpusDecoder NewDecoder()
        {
            OpusCodecFactory.AttemptToUseNativeLibrary = false;
            return OpusCodecFactory.CreateDecoder(Rate, Channels);
        }

        internal static FileStream OpenRead(string path)
        {
            return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16);
        }

        /// <summary>
        ///     Where the sound in a take file is, or null when the file holds none. Check <see cref="SoundIndex.Readable" />
        ///     before decoding it. The last file's index is kept until the file changes.
        /// </summary>
        public static SoundIndex Scan(string path)
        {
            if (string.IsNullOrEmpty(path)) return null;
            try
            {
                var info = new FileInfo(path);
                if (!info.Exists) return null;
                string key = path + "|" + info.Length + "|" + info.LastWriteTimeUtc.Ticks;
                lock (CacheLock)
                    if (key == _indexKey)
                        return _index;
                var index = ReadIndex(path, info.Length, info.LastWriteTimeUtc);
                lock (CacheLock)
                {
                    _indexKey = key;
                    _index = index;
                }

                return index;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                AppLog.Warn("Reading the take's sound: " + ex.Message);
                return null;
            }
        }

        static SoundIndex ReadIndex(string path, long length, DateTime written)
        {
            using var fs = OpenRead(path);
            using var r = new BinaryReader(fs);
            if (length < 8 || Encoding.ASCII.GetString(r.ReadBytes(4)) != "VRMR") return null;
            fs.Position = 8;
            byte[] header = null;
            var chunks = new List<SoundIndex.Chunk>();
            var peaks = new List<byte>();
            var rms = new List<byte>();
            while (fs.Position + 8 <= length)
            {
                uint tag = r.ReadUInt32();
                int len = r.ReadInt32();
                long at = fs.Position;
                if (len < 0 || at + len > length || tag == RecordingIO.END) break;
                if (tag == AUDH && header == null) header = r.ReadBytes(len);
                else if (tag == AUDP && len >= 12)
                {
                    long first = r.ReadInt64();
                    int count = r.ReadInt32();
                    if (first >= 0 && count > 0 && first + count <= MaxPackets && 12 + 3L * count <= len)
                    {
                        long bytes = 0;
                        for (int k = 0; k < count; k++) bytes += r.ReadUInt16();
                        int tables = SoundPayload.Tables(len, count, bytes);
                        if (tables > 0)
                        {
                            byte[] p = r.ReadBytes(count);
                            byte[] q = tables > 1 ? r.ReadBytes(count) : null;
                            while (peaks.Count < first + count)
                            {
                                peaks.Add(0);
                                rms.Add(0);
                            }

                            for (int k = 0; k < count; k++)
                            {
                                peaks[(int)(first + k)] = p[k];
                                rms[(int)(first + k)] = q?[k] ?? (byte)(p[k] / 2);
                            }

                            chunks.Add(new SoundIndex.Chunk(at, len, first, count));
                        }
                    }
                }

                fs.Position = at + len;
            }

            if (header == null || chunks.Count == 0) return null;
            chunks.Sort((a, b) => a.First.CompareTo(b.First));
            return new SoundIndex(path, length, written, header, chunks, peaks.ToArray(), rms.ToArray());
        }

        /// <summary>
        ///     The loudest sample and the RMS level (0..1) in each <paramref name="step" /> seconds of take time, from the
        ///     packets' levels (nothing is decoded).
        /// </summary>
        public static SoundEnvelope Envelope(SoundIndex index, double step)
        {
            double d = PacketSeconds, start = Math.Max(0, index.Header?.Start ?? 0);
            int n = (int)Math.Ceiling((start + index.Peaks.Length * d) / step - 1e-9);
            float[] peaks = new float[n], rms = new float[n];
            double[] energy = new double[n];
            int[] packets = new int[n];
            for (int k = 0; k < index.Peaks.Length; k++)
            {
                int j0 = (int)Math.Floor((start + k * d) / step + 1e-9);
                if (j0 >= n) break;
                int j1 = Math.Min(n - 1, (int)Math.Ceiling((start + (k + 1) * d) / step - 1e-9) - 1);
                float p = index.Peaks[k] / 255f, q = index.Rms[k] / 255f;
                for (int j = j0; j <= j1; j++)
                {
                    peaks[j] = Math.Max(peaks[j], p);
                    energy[j] += q * q;
                    packets[j]++;
                }
            }

            for (int j = 0; j < n; j++)
                if (packets[j] > 0)
                    rms[j] = (float)Math.Sqrt(energy[j] / packets[j]);
            return new SoundEnvelope(step, peaks, rms);
        }

        /// <summary>
        ///     Writes a take's sound while it is saved: <see cref="Recording.PendingSound" /> when set, else the sound of
        ///     <paramref name="source" /> (the file being replaced) as it is, regrouped into 10 s chunks. Nothing when
        ///     <see cref="Recording.DropSound" /> is set.
        /// </summary>
        internal static void Write(BinaryWriter w, Recording rec, string source)
        {
            if (rec.DropSound) return;
            var chunk = new SoundChunkWriter();
            if (rec.PendingSound != null)
            {
                var pending = rec.PendingSound;
                if (pending.Header == null || pending.Packets.Count == 0) return;
                RecordingIO.WriteJsonChunk(w, AUDH, pending.Header.ToJson());
                for (int k = 0; k < pending.Packets.Count; k++)
                {
                    if (chunk.Count == SavedChunkPackets) chunk.WriteTo(w);
                    chunk.Add(k, pending.Packets[k], pending.Peaks[k], pending.Rms[k]);
                }

                chunk.WriteTo(w);
                return;
            }

            var index = Scan(source);
            if (index == null) return;
            RecordingIO.WriteChunk(w, AUDH, index.HeaderJson, index.HeaderJson.Length);
            using var fs = OpenRead(source);
            long next = 0;
            foreach (var c in index.Chunks)
            {
                var payload = SoundPayload.Read(fs, c);
                if (payload == null) continue;
                for (int k = 0; k < payload.Count; k++)
                {
                    long n = payload.First + k;
                    if (n < next) continue;
                    if (chunk.Count == SavedChunkPackets || (chunk.Count > 0 && n != next)) chunk.WriteTo(w);
                    chunk.Add(n, payload.Packet(k), payload.Peak(k), payload.Rms(k));
                    next = n + 1;
                }
            }

            chunk.WriteTo(w);
        }
    }

    /// <summary>What a take's sound is (the <c>AUDH</c> chunk).</summary>
    public sealed class SoundHeader
    {
        public int Bitrate = TakeSound.Bitrate, Channels = TakeSound.Channels, FrameSize = TakeSound.FrameSize,
            Rate = TakeSound.Rate;

        public string Codec = "opus";

        /// <summary>Decoder output samples before the first one of the sound (the encoder's lookahead).</summary>
        public int PreSkip;

        /// <summary>What was recorded, as the user picked it.</summary>
        public string Source = "";

        /// <summary>The rate of the sound before it was resampled to 48 kHz.</summary>
        public int SourceRate = TakeSound.Rate;

        /// <summary>The take time of the sound's first sample (0 for a recorded take).</summary>
        public double Start;

        /// <summary>True when this build decodes the sound.</summary>
        public bool Readable => Codec == "opus" && Rate == TakeSound.Rate && Channels == TakeSound.Channels &&
                                FrameSize == TakeSound.FrameSize && PreSkip >= 0;

        public Dictionary<string, object> ToJson()
        {
            return new Dictionary<string, object>
            {
                ["codec"] = Codec,
                ["rate"] = Rate,
                ["channels"] = Channels,
                ["frame"] = FrameSize,
                ["preSkip"] = PreSkip,
                ["start"] = Start,
                ["bitrate"] = Bitrate,
                ["sourceRate"] = SourceRate,
                ["source"] = Source
            };
        }

        /// <summary>A header from its chunk, or null when it is damaged.</summary>
        public static SoundHeader Parse(byte[] json)
        {
            Dictionary<string, object> d;
            try { d = Json.ParseObject(Encoding.UTF8.GetString(json)); }
            catch (FormatException) { return null; }

            if (d == null) return null;
            return new SoundHeader
            {
                Codec = d.GetStr("codec", ""),
                Rate = d.GetInt("rate"),
                Channels = d.GetInt("channels"),
                FrameSize = d.GetInt("frame"),
                PreSkip = d.GetInt("preSkip"),
                Start = d.GetNum("start"),
                Bitrate = d.GetInt("bitrate"),
                SourceRate = d.GetInt("sourceRate"),
                Source = d.GetStr("source", "")
            };
        }
    }

    /// <summary>Where a take file's sound is: its header, its packet chunks and the levels of every packet.</summary>
    public sealed class SoundIndex
    {
        internal SoundIndex(string path, long length, DateTime written, byte[] headerJson, List<Chunk> chunks,
            byte[] peaks, byte[] rms)
        {
            Path = path;
            Length = length;
            Written = written;
            HeaderJson = headerJson;
            Header = SoundHeader.Parse(headerJson);
            Chunks = chunks;
            Peaks = peaks;
            Rms = rms;
        }

        public string Path { get; }
        public long Length { get; }
        public DateTime Written { get; }

        /// <summary>The <c>AUDH</c> chunk as stored, kept as it is when the take is saved again.</summary>
        public byte[] HeaderJson { get; }

        /// <summary>The header, or null when it is damaged.</summary>
        public SoundHeader Header { get; }

        public IReadOnlyList<Chunk> Chunks { get; }

        /// <summary>The peak of every packet (0..255), by packet index.</summary>
        public byte[] Peaks { get; }

        /// <summary>The RMS level of every packet (0..255), by packet index.</summary>
        public byte[] Rms { get; }

        /// <summary>This build decodes the sound (a newer one may store it differently).</summary>
        public bool Readable => Header?.Readable == true;

        /// <summary>Packets from index 0 to the last one in the file.</summary>
        public long PacketCount => Peaks.Length;

        /// <summary>Frames from take time 0 to the end of the sound.</summary>
        public long Frames => Header == null
            ? 0
            : Math.Max(0,
                (long)Math.Round(Header.Start * TakeSound.Rate) + PacketCount * TakeSound.FrameSize - Header.PreSkip);

        /// <summary>The chunk holding packet <paramref name="packet" />, or null.</summary>
        public Chunk Find(long packet)
        {
            int lo = 0, hi = Chunks.Count - 1;
            while (lo <= hi)
            {
                int mid = (lo + hi) / 2;
                var c = Chunks[mid];
                if (packet < c.First) hi = mid - 1;
                else if (packet >= c.First + c.Count) lo = mid + 1;
                else return c;
            }

            return null;
        }

        /// <param name="Offset">Where the chunk's payload starts in the file.</param>
        public sealed record Chunk(long Offset, int Length, long First, int Count);
    }

    /// <summary>One <c>AUDP</c> chunk's packets, read from a take file.</summary>
    sealed class SoundPayload
    {
        readonly byte[] _data;
        readonly int[] _offsets;
        readonly int _tables;

        SoundPayload(byte[] data, long first, int count, int tables)
        {
            _data = data;
            First = first;
            Count = count;
            _tables = tables;
            _offsets = new int[count + 1];
            _offsets[0] = 12 + (2 + tables) * count;
            for (int k = 0; k < count; k++) _offsets[k + 1] = _offsets[k] + BitConverter.ToUInt16(data, 12 + 2 * k);
        }

        public long First { get; }
        public int Count { get; }

        /// <summary>
        ///     The bytes per packet after the lengths in a chunk of <paramref name="length" /> bytes whose packets hold
        ///     <paramref name="packetBytes" />: 1 (peaks), 2 (peaks and RMS) or more; 0 when the sizes do not add up.
        /// </summary>
        public static int Tables(int length, int count, long packetBytes)
        {
            long rest = length - 12 - 2L * count - packetBytes;
            return rest >= count && rest % count == 0 ? (int)(rest / count) : 0;
        }

        /// <summary>The chunk's payload, or null when the file no longer holds that chunk there.</summary>
        public static SoundPayload Read(FileStream fs, SoundIndex.Chunk c)
        {
            if (c.Offset + c.Length > fs.Length) return null;
            byte[] data = new byte[c.Length];
            fs.Position = c.Offset;
            fs.ReadExactly(data);
            if (BitConverter.ToInt64(data, 0) != c.First || BitConverter.ToInt32(data, 8) != c.Count) return null;
            long bytes = 0;
            for (int k = 0; k < c.Count; k++) bytes += BitConverter.ToUInt16(data, 12 + 2 * k);
            int tables = Tables(c.Length, c.Count, bytes);
            return tables > 0 ? new SoundPayload(data, c.First, c.Count, tables) : null;
        }

        public ReadOnlySpan<byte> Packet(int k)
        {
            return _data.AsSpan(_offsets[k], _offsets[k + 1] - _offsets[k]);
        }

        public byte Peak(int k)
        {
            return _data[12 + 2 * Count + k];
        }

        public byte Rms(int k)
        {
            return _tables > 1 ? _data[12 + 3 * Count + k] : (byte)(Peak(k) / 2);
        }
    }

    /// <summary>Collects consecutive packets into one <c>AUDP</c> chunk.</summary>
    sealed class SoundChunkWriter
    {
        readonly MemoryStream _data = new();
        readonly List<ushort> _lengths = new();
        readonly List<byte> _peaks = new();
        readonly List<byte> _rms = new();

        public long First { get; private set; }
        public int Count => _lengths.Count;

        /// <summary>Adds packet <paramref name="index" />, which follows the ones already added.</summary>
        public void Add(long index, ReadOnlySpan<byte> packet, byte peak, byte rms)
        {
            if (Count == 0) First = index;
            _lengths.Add((ushort)packet.Length);
            _peaks.Add(peak);
            _rms.Add(rms);
            _data.Write(packet);
        }

        /// <summary>Writes the chunk and starts an empty one; nothing when no packet was added.</summary>
        public void WriteTo(BinaryWriter w)
        {
            if (Count == 0) return;
            w.Write(TakeSound.AUDP);
            w.Write(12 + 4 * Count + (int)_data.Length);
            w.Write(First);
            w.Write(Count);
            foreach (ushort l in _lengths) w.Write(l);
            foreach (byte p in _peaks) w.Write(p);
            foreach (byte q in _rms) w.Write(q);
            w.Write(_data.GetBuffer(), 0, (int)_data.Length);
            _lengths.Clear();
            _peaks.Clear();
            _rms.Clear();
            _data.SetLength(0);
        }
    }

    /// <summary>Receives a take's sound as it is encoded.</summary>
    public interface ISoundPacketSink
    {
        /// <summary>The sound's header, before its first packet.</summary>
        void DefineSound(SoundHeader header);

        /// <summary>The next packet with the loudest sample and the RMS level (0..255) of its input.</summary>
        void AppendSound(ReadOnlySpan<byte> packet, byte peak, byte rms);
    }

    /// <summary>A take's sound held in memory, such as a sound file about to be embedded in its take.</summary>
    public sealed class SoundPackets : ISoundPacketSink
    {
        public SoundHeader Header { get; private set; }
        public List<byte[]> Packets { get; } = new();
        public List<byte> Peaks { get; } = new();
        public List<byte> Rms { get; } = new();

        public void DefineSound(SoundHeader header)
        {
            Header = header;
        }

        public void AppendSound(ReadOnlySpan<byte> packet, byte peak, byte rms)
        {
            Packets.Add(packet.ToArray());
            Peaks.Add(peak);
            Rms.Add(rms);
        }
    }
}
