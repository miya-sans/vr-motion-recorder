using System;
using System.IO;
using Concentus;

namespace VRMR
{
    /// <summary>
    ///     Decodes the sound inside a take file (<see cref="TakeSound" />) at any take frame. Reading on from where the last
    ///     read ended continues the decoder; a jump decodes from 240 ms before the target. The file is opened only to read
    ///     a chunk, so the take can be saved meanwhile; a changed file is indexed again.
    /// </summary>
    public sealed class TakeSoundReader : ISoundSource
    {
        /// <summary>Packets decoded before a jump's target: 240 ms, after which the output matches playing through to -70 dB.</summary>
        const int PreRoll = 12;

        readonly IOpusDecoder _decoder = TakeSound.NewDecoder();
        readonly string _path;
        readonly float[] _pcm = new float[2 * TakeSound.FrameSize];
        SoundPayload _chunk, _previousChunk;
        long _decoded = -1;
        bool _decodedOk;
        SoundIndex _index;

        TakeSoundReader(string path, SoundIndex index)
        {
            _path = path;
            _index = index;
        }

        public int Rate => TakeSound.Rate;
        public long Frames => _index.Frames;

        public void Dispose() { }

        /// <summary>The sound inside a take file, or null when it holds none this build decodes.</summary>
        public static TakeSoundReader Open(string path)
        {
            var index = TakeSound.Scan(path);
            return index is { Readable: true } ? new TakeSoundReader(path, index) : null;
        }

        public void Read(long first, float[] stereo, int frames)
        {
            Array.Clear(stereo, 0, frames * 2);
            var h = _index.Header;
            long shift = h.PreSkip - (long)Math.Round(h.Start * TakeSound.Rate);
            for (int i = 0; i < frames;)
            {
                long s = first + i + shift;
                if (s < 0)
                {
                    i += (int)Math.Min(frames - i, -s);
                    continue;
                }

                long p = s / TakeSound.FrameSize;
                if (p >= _index.PacketCount) return;
                int at = (int)(s - p * TakeSound.FrameSize), n = Math.Min(TakeSound.FrameSize - at, frames - i);
                if (Decode(p)) Array.Copy(_pcm, 2 * at, stereo, 2 * i, 2 * n);
                i += n;
            }
        }

        /// <summary>Puts packet <paramref name="p" />'s output in the buffer; false when it is missing or damaged.</summary>
        bool Decode(long p)
        {
            if (p == _decoded) return _decodedOk;
            if (p != _decoded + 1 || !_decodedOk)
            {
                _decoder.ResetState();
                for (long q = Math.Max(0, p - PreRoll); q < p; q++) DecodePacket(q);
            }

            _decoded = p;
            _decodedOk = DecodePacket(p);
            return _decodedOk;
        }

        bool DecodePacket(long p)
        {
            var chunk = ChunkOf(p);
            if (chunk == null) return false;
            try
            {
                return _decoder.Decode(chunk.Packet((int)(p - chunk.First)), _pcm, TakeSound.FrameSize, false) ==
                       TakeSound.FrameSize;
            }
            catch (OpusException)
            {
                _decoder.ResetState();
                return false;
            }
        }

        /// <summary>The chunk holding packet <paramref name="p" />, read from the file when it is not one of the last two.</summary>
        SoundPayload ChunkOf(long p)
        {
            if (Holds(_chunk, p)) return _chunk;
            if (Holds(_previousChunk, p)) return _previousChunk;
            var chunk = Load(p);
            if (chunk == null)
            {
                // the take was saved since it was indexed: its chunks moved
                var index = TakeSound.Scan(_path);
                if (index is not { Readable: true } || index == _index) return null;
                _index = index;
                _chunk = _previousChunk = null;
                chunk = Load(p);
                if (chunk == null) return null;
            }

            _previousChunk = _chunk;
            _chunk = chunk;
            return chunk;
        }

        SoundPayload Load(long p)
        {
            var c = _index.Find(p);
            if (c == null) return null;
            try
            {
                using var fs = TakeSound.OpenRead(_path);
                return fs.Length == _index.Length ? SoundPayload.Read(fs, c) : null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                AppLog.Warn("Reading the take's sound: " + ex.Message);
                return null;
            }
        }

        static bool Holds(SoundPayload c, long p)
        {
            return c != null && p >= c.First && p < c.First + c.Count;
        }
    }
}
