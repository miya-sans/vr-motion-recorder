using System;
using System.Buffers.Binary;
using System.IO;
using System.Text;
using System.Threading;

namespace VRMR
{
    /// <summary>
    ///     The sound recorded with a take: inside the take file (<see cref="TakeSound" />), or for takes recorded before
    ///     that, a 16-bit PCM WAV file next to the take file with the same name and a .wav extension. Its first sample is
    ///     at take time 0, so take times read it directly (after <see cref="EditList.AudioOffset" />).
    /// </summary>
    public static class TakeAudio
    {
        static readonly Lock CacheLock = new();
        static string _peaksKey;
        static float[] _peaks;

        /// <summary>The .wav sound file an earlier version kept next to a take file (it may not exist).</summary>
        public static string PathFor(string takePath)
        {
            return string.IsNullOrEmpty(takePath) ? null : Path.ChangeExtension(takePath, ".wav");
        }

        /// <summary>
        ///     The file holding the take's sound: the take file when the sound is inside it, else its .wav sound file when
        ///     there is one, else null.
        /// </summary>
        public static string Find(Recording take)
        {
            string path = (take?.Whole ?? take)?.FilePath;
            if (TakeSound.Scan(path) is { Readable: true }) return path;
            string wav = PathFor(path);
            return wav != null && File.Exists(wav) ? wav : null;
        }

        /// <summary>Opens the sound in a file <see cref="Find" /> returned, or returns null when it cannot be read.</summary>
        public static ISoundSource Open(string path)
        {
            return IsWav(path) ? WavFile.Open(path) : TakeSoundReader.Open(path);
        }

        static bool IsWav(string path)
        {
            return string.Equals(Path.GetExtension(path), ".wav", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        ///     The loudest sample (0..1) in each <paramref name="step" /> seconds of the sound in a file
        ///     <see cref="Find" /> returned, or null when it cannot be read. The last file's peaks are kept, so a take's
        ///     timeline asks again cheaply.
        /// </summary>
        public static float[] Peaks(string path, double step)
        {
            try
            {
                var info = new FileInfo(path);
                if (!info.Exists) return null;
                string key = path + "|" + info.Length + "|" + info.LastWriteTimeUtc.Ticks + "|" + step;
                lock (CacheLock)
                    if (key == _peaksKey)
                        return _peaks;
                float[] peaks;
                if (IsWav(path))
                {
                    using var wav = WavFile.Open(path);
                    if (wav == null) return null;
                    peaks = wav.Peaks(step);
                }
                else
                {
                    var index = TakeSound.Scan(path);
                    if (index == null) return null;
                    peaks = TakeSound.Peaks(index, step);
                }

                lock (CacheLock)
                {
                    _peaksKey = key;
                    _peaks = peaks;
                }

                return peaks;
            }
            catch (Exception ex)
            {
                AppLog.Warn("Reading the take's sound: " + ex.Message);
                return null;
            }
        }

        /// <summary>
        ///     Encodes the take's .wav sound file into <see cref="Recording.PendingSound" />, so the next save puts it
        ///     inside the take. False when there is no such file or the take already holds its sound. The .wav file stays.
        /// </summary>
        public static bool EmbedSoundFile(Recording take)
        {
            string path = take.FilePath, wavPath = PathFor(path);
            if (wavPath == null || !File.Exists(wavPath) || TakeSound.Scan(path) != null) return false;
            using var wav = WavFile.Open(wavPath);
            if (wav == null) return false;
            var packets = new SoundPackets();
            using (var encoder = new TakeSoundEncoder(wav.Rate, packets, Path.GetFileName(wavPath)))
            {
                float[] block = new float[2 * 4800];
                for (long f = 0; f < wav.Frames; f += block.Length / 2)
                {
                    int n = (int)Math.Min(block.Length / 2, wav.Frames - f);
                    wav.Read(f, block, n);
                    encoder.Write(block.AsSpan(0, 2 * n));
                }
            }

            take.PendingSound = packets;
            return true;
        }

        /// <summary>
        ///     Saves a take file without the sound inside it, so it can be shared without it. Its .wav sound file, if any,
        ///     is left to the caller.
        /// </summary>
        public static void RemoveSound(string takePath)
        {
            var take = RecordingIO.Load(takePath);
            take.DropSound = true;
            RecordingIO.Save(take, takePath);
        }
    }

    /// <summary>Receives a take's sound as interleaved stereo samples in -1..1.</summary>
    public interface ISoundSink : IDisposable
    {
        /// <summary>Frames per second of the samples written.</summary>
        int Rate { get; }

        /// <summary>Frames written so far (one sample per channel each).</summary>
        long Frames { get; }

        /// <summary>Writes interleaved stereo samples, a whole number of frames.</summary>
        void Write(ReadOnlySpan<float> samples);

        void WriteSilence(long frames);

        /// <summary>Makes what was written so far survive a crash.</summary>
        void Flush();
    }

    /// <summary>A take's sound that can be read at any frame, as stereo.</summary>
    public interface ISoundSource : IDisposable
    {
        int Rate { get; }

        /// <summary>Frames from take time 0 to the end of the sound.</summary>
        long Frames { get; }

        /// <summary>
        ///     Reads <paramref name="frames" /> frames from <paramref name="first" /> into <paramref name="stereo" /> as
        ///     interleaved left and right samples; frames outside the sound are silence.
        /// </summary>
        void Read(long first, float[] stereo, int frames);
    }

    /// <summary>
    ///     Writes a 16-bit PCM WAV file as it grows. The header's sizes are brought up to date by <see cref="Flush" />, and
    ///     a file cut short by a crash still reads (<see cref="WavFile" /> trusts the file's length).
    /// </summary>
    public sealed class WavWriter : ISoundSink
    {
        const int HeaderSize = 44;
        readonly byte[] _bytes = new byte[16384];
        readonly FileStream _file;

        public WavWriter(string path, int rate, int channels)
        {
            if (rate <= 0 || channels <= 0) throw new ArgumentException("Unsupported sound format.");
            Rate = rate;
            Channels = channels;
            _file = new FileStream(path, FileMode.Create, FileAccess.ReadWrite, FileShare.Read, 1 << 16);
            _file.Write(Header(rate, channels, 0));
        }

        public int Rate { get; }
        public int Channels { get; }

        /// <summary>Frames written so far (one sample per channel each).</summary>
        public long Frames { get; private set; }

        public void Dispose()
        {
            try { Flush(); }
            finally { _file.Dispose(); }
        }

        /// <summary>Writes interleaved samples in -1..1 (clipped), a whole number of frames.</summary>
        public void Write(ReadOnlySpan<float> samples)
        {
            int n = samples.Length - samples.Length % Channels;
            for (int i = 0; i < n;)
            {
                int count = Math.Min(n - i, _bytes.Length / 2);
                for (int k = 0; k < count; k++)
                    BinaryPrimitives.WriteInt16LittleEndian(_bytes.AsSpan(2 * k), ToPcm(samples[i + k]));
                _file.Write(_bytes, 0, 2 * count);
                i += count;
            }

            Frames += n / Channels;
        }

        /// <summary>Writes silence.</summary>
        public void WriteSilence(long frames)
        {
            if (frames <= 0) return;
            Array.Clear(_bytes);
            long left = frames * Channels * 2;
            while (left > 0)
            {
                int count = (int)Math.Min(left, _bytes.Length);
                _file.Write(_bytes, 0, count);
                left -= count;
            }

            Frames += frames;
        }

        /// <summary>Brings the header's sizes up to date and writes everything to the disk.</summary>
        public void Flush()
        {
            long end = _file.Position;
            long data = Frames * Channels * 2;
            Span<byte> size = stackalloc byte[4];
            _file.Position = 4;
            BinaryPrimitives.WriteUInt32LittleEndian(size, (uint)Math.Min(uint.MaxValue, data + HeaderSize - 8));
            _file.Write(size);
            _file.Position = 40;
            BinaryPrimitives.WriteUInt32LittleEndian(size, (uint)Math.Min(uint.MaxValue, data));
            _file.Write(size);
            _file.Position = end;
            _file.Flush();
        }

        static short ToPcm(float v)
        {
            float s = v * 32767f;
            return (short)(s >= 32767f ? 32767 : s <= -32768f ? -32768 : MathF.Round(s));
        }

        static byte[] Header(int rate, int channels, uint data)
        {
            byte[] h = new byte[HeaderSize];
            Encoding.ASCII.GetBytes("RIFF").CopyTo(h, 0);
            BinaryPrimitives.WriteUInt32LittleEndian(h.AsSpan(4), data + HeaderSize - 8);
            Encoding.ASCII.GetBytes("WAVEfmt ").CopyTo(h, 8);
            BinaryPrimitives.WriteUInt32LittleEndian(h.AsSpan(16), 16);
            BinaryPrimitives.WriteUInt16LittleEndian(h.AsSpan(20), 1);
            BinaryPrimitives.WriteUInt16LittleEndian(h.AsSpan(22), (ushort)channels);
            BinaryPrimitives.WriteUInt32LittleEndian(h.AsSpan(24), (uint)rate);
            BinaryPrimitives.WriteUInt32LittleEndian(h.AsSpan(28), (uint)(rate * channels * 2));
            BinaryPrimitives.WriteUInt16LittleEndian(h.AsSpan(32), (ushort)(channels * 2));
            BinaryPrimitives.WriteUInt16LittleEndian(h.AsSpan(34), 16);
            Encoding.ASCII.GetBytes("data").CopyTo(h, 36);
            BinaryPrimitives.WriteUInt32LittleEndian(h.AsSpan(40), data);
            return h;
        }
    }

    /// <summary>
    ///     Reads a WAV file of 16-bit PCM or 32-bit float samples, mono or stereo, as stereo floats. A data size that is
    ///     missing or past the end (a file still being written, or cut short) is taken from the file's length.
    /// </summary>
    public sealed class WavFile : ISoundSource
    {
        readonly byte[] _bytes = new byte[32768];
        readonly long _dataStart;
        readonly FileStream _file;
        readonly bool _float;
        readonly int _frameBytes;

        WavFile(FileStream file, int rate, int channels, bool isFloat, long dataStart, long dataBytes)
        {
            _file = file;
            Rate = rate;
            Channels = channels;
            _float = isFloat;
            _frameBytes = channels * (isFloat ? 4 : 2);
            _dataStart = dataStart;
            Frames = dataBytes / _frameBytes;
        }

        public int Rate { get; }
        public int Channels { get; }
        public long Frames { get; }
        public double Duration => (double)Frames / Rate;

        public void Dispose()
        {
            _file.Dispose();
        }

        /// <summary>Opens a sound file, or returns null when it is not a WAV file this class reads.</summary>
        public static WavFile Open(string path)
        {
            var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
                1 << 16);
            try
            {
                var wav = Parse(file);
                if (wav == null) file.Dispose();
                return wav;
            }
            catch
            {
                file.Dispose();
                throw;
            }
        }

        static WavFile Parse(FileStream file)
        {
            Span<byte> head = stackalloc byte[12];
            if (file.Read(head) < 12 || Encoding.ASCII.GetString(head[..4]) != "RIFF" ||
                Encoding.ASCII.GetString(head[8..12]) != "WAVE") return null;
            int rate = 0, channels = 0, bits = 0, tag = 0;
            Span<byte> chunk = stackalloc byte[8];
            Span<byte> fmt = stackalloc byte[40];
            while (file.Read(chunk) == 8)
            {
                string id = Encoding.ASCII.GetString(chunk[..4]);
                long size = BinaryPrimitives.ReadUInt32LittleEndian(chunk[4..]);
                long next = file.Position + size + (size & 1);
                if (id == "fmt ")
                {
                    int n = file.Read(fmt[..(int)Math.Min(size, fmt.Length)]);
                    if (n < 16) return null;
                    tag = BinaryPrimitives.ReadUInt16LittleEndian(fmt);
                    channels = BinaryPrimitives.ReadUInt16LittleEndian(fmt[2..]);
                    rate = (int)BinaryPrimitives.ReadUInt32LittleEndian(fmt[4..]);
                    bits = BinaryPrimitives.ReadUInt16LittleEndian(fmt[14..]);
                    // WAVE_FORMAT_EXTENSIBLE: the sub-format's first two bytes are the format tag
                    if (tag == 0xFFFE && n >= 26) tag = BinaryPrimitives.ReadUInt16LittleEndian(fmt[24..]);
                }
                else if (id == "data")
                {
                    bool isFloat = tag == 3 && bits == 32;
                    if (!(tag == 1 && bits == 16) && !isFloat) return null;
                    if (rate <= 0 || channels is < 1 or > 2) return null;
                    long start = file.Position, left = file.Length - start;
                    long bytes = size == 0 || size > left ? left : size;
                    return new WavFile(file, rate, channels, isFloat, start, bytes);
                }

                file.Position = next;
            }

            return null;
        }

        /// <summary>
        ///     Reads <paramref name="frames" /> frames from <paramref name="first" /> into <paramref name="stereo" /> as
        ///     interleaved left and right samples; frames outside the file are silence.
        /// </summary>
        public void Read(long first, float[] stereo, int frames)
        {
            Array.Clear(stereo, 0, frames * 2);
            long from = Math.Max(0, first), to = Math.Min(Frames, first + frames);
            if (to <= from) return;
            _file.Position = _dataStart + from * _frameBytes;
            int at = (int)(from - first);
            long left = to - from;
            while (left > 0)
            {
                int count = (int)Math.Min(left, _bytes.Length / _frameBytes);
                int got = ReadFully(count * _frameBytes) / _frameBytes;
                if (got == 0) return;
                Decode(_bytes, got, stereo, at);
                at += got;
                left -= got;
            }
        }

        int ReadFully(int bytes)
        {
            int total = 0;
            while (total < bytes)
            {
                int n = _file.Read(_bytes, total, bytes - total);
                if (n == 0) break;
                total += n;
            }

            return total;
        }

        void Decode(byte[] src, int frames, float[] stereo, int at)
        {
            for (int f = 0; f < frames; f++)
            {
                int o = f * _frameBytes;
                float l = Sample(src, o), r = Channels > 1 ? Sample(src, o + _frameBytes / 2) : l;
                stereo[2 * (at + f)] = l;
                stereo[2 * (at + f) + 1] = r;
            }
        }

        float Sample(byte[] src, int offset)
        {
            return _float
                ? BinaryPrimitives.ReadSingleLittleEndian(src.AsSpan(offset))
                : BinaryPrimitives.ReadInt16LittleEndian(src.AsSpan(offset)) / 32768f;
        }

        /// <summary>The loudest sample (0..1) in each <paramref name="step" /> seconds.</summary>
        public float[] Peaks(double step)
        {
            int per = Math.Max(1, (int)Math.Round(step * Rate));
            float[] peaks = new float[(int)((Frames + per - 1) / per)];
            float[] block = new float[per * 2 * Math.Max(1, 8192 / per)];
            int blockFrames = block.Length / 2;
            for (long f = 0; f < Frames; f += blockFrames)
            {
                Read(f, block, blockFrames);
                int n = (int)Math.Min(blockFrames, Frames - f);
                for (int i = 0; i < n; i++)
                {
                    float a = Math.Max(Math.Abs(block[2 * i]), Math.Abs(block[2 * i + 1]));
                    long k = (f + i) / per;
                    if (a > peaks[k]) peaks[k] = Math.Min(1f, a);
                }
            }

            return peaks;
        }
    }
}
