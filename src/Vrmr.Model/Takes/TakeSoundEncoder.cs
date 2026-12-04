using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Threading;
using Concentus;

namespace VRMR
{
    /// <summary>
    ///     Encodes a take's sound to Opus (<see cref="TakeSound" />) on its own thread, so the capture thread only queues
    ///     samples. Sound at another rate is resampled to 48 kHz first. <see cref="Dispose" /> encodes what is still
    ///     queued and the last, partly filled packet.
    /// </summary>
    public sealed class TakeSoundEncoder : ISoundSink
    {
        /// <summary>Blocks queued before <see cref="Write" /> waits for the encoder (about 10 s of 10 ms packets).</summary>
        const int QueueLimit = 1000;

        static readonly float[] Zeros = new float[2 * 4800];

        readonly IOpusEncoder _encoder;
        readonly float[] _frame = new float[2 * TakeSound.FrameSize];
        readonly ISoundPacketSink _output;
        readonly byte[] _packet = new byte[1500];
        readonly BlockingCollection<Block> _queue = new(QueueLimit);
        readonly float[] _resampled;
        readonly IResampler _resampler;
        readonly Thread _thread;
        bool _disposed, _failed;
        double _energy;
        int _filled;
        float _peak;

        /// <param name="rate">The rate of the samples written.</param>
        /// <param name="source">What is recorded, as the user picked it.</param>
        public TakeSoundEncoder(int rate, ISoundPacketSink output, string source)
        {
            if (rate <= 0) throw new ArgumentException("Unsupported sound format.");
            Rate = rate;
            _output = output;
            _encoder = TakeSound.NewEncoder();
            if (rate != TakeSound.Rate)
            {
                _resampler = ResamplerFactory.CreateResampler(TakeSound.Channels, rate, TakeSound.Rate, 5, null);
                _resampler.SkipZeroes();
                _resampled = new float[2 * 8192];
            }

            output.DefineSound(new SoundHeader { PreSkip = _encoder.Lookahead, SourceRate = rate, Source = source ?? "" });
            _thread = new Thread(Run) { IsBackground = true, Name = "sound encoder" };
            _thread.Start();
        }

        public int Rate { get; }
        public long Frames { get; private set; }

        public void Write(ReadOnlySpan<float> samples)
        {
            int n = samples.Length - samples.Length % 2;
            if (n == 0) return;
            float[] copy = ArrayPool<float>.Shared.Rent(n);
            samples[..n].CopyTo(copy);
            _queue.Add(new Block(copy, n / 2, 0));
            Frames += n / 2;
        }

        public void WriteSilence(long frames)
        {
            if (frames <= 0) return;
            _queue.Add(new Block(null, 0, frames));
            Frames += frames;
        }

        /// <summary>Nothing to do: packets reach the take as they are encoded.</summary>
        public void Flush() { }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _queue.CompleteAdding();
            _thread.Join();
            _queue.Dispose();
            if (_failed) return;
            if (_resampler != null) Push(Zeros, Math.Min(Zeros.Length / 2, _resampler.InputLatency));
            Append(Zeros, _encoder.Lookahead); // the encoder holds this much back: let the last input out
            if (_filled == 0) return;
            Array.Clear(_frame, 2 * _filled, _frame.Length - 2 * _filled);
            _filled = TakeSound.FrameSize;
            Encode();
        }

        void Run()
        {
            foreach (var b in _queue.GetConsumingEnumerable())
                try
                {
                    if (_failed) continue;
                    if (b.Samples != null) Push(b.Samples, b.Frames);
                    else
                        for (long left = b.Silence; left > 0;)
                        {
                            int n = (int)Math.Min(left, Zeros.Length / 2);
                            Push(Zeros, n);
                            left -= n;
                        }
                }
                catch (Exception ex)
                {
                    _failed = true;
                    AppLog.Warn("Encoding the take's sound: " + ex.Message);
                }
                finally
                {
                    if (b.Samples != null) ArrayPool<float>.Shared.Return(b.Samples);
                }
        }

        /// <summary>Takes interleaved stereo frames at <see cref="Rate" />.</summary>
        void Push(float[] samples, int frames)
        {
            if (_resampler == null)
            {
                Append(samples, frames);
                return;
            }

            for (int at = 0; at < frames;)
            {
                int inLen = frames - at, outLen = _resampled.Length / 2;
                _resampler.ProcessInterleaved(samples.AsSpan(2 * at, 2 * inLen), ref inLen, _resampled, ref outLen);
                Append(_resampled, outLen);
                if (inLen == 0 && outLen == 0) break;
                at += inLen;
            }
        }

        /// <summary>Takes interleaved stereo frames at 48 kHz and encodes each full packet.</summary>
        void Append(float[] samples, int frames)
        {
            for (int i = 0; i < frames;)
            {
                int n = Math.Min(frames - i, TakeSound.FrameSize - _filled);
                for (int k = 0; k < 2 * n; k++)
                {
                    float v = Math.Clamp(samples[2 * i + k], -1f, 1f);
                    _frame[2 * _filled + k] = v;
                    _peak = Math.Max(_peak, Math.Abs(v));
                    _energy += v * v;
                }

                _filled += n;
                i += n;
                if (_filled == TakeSound.FrameSize) Encode();
            }
        }

        void Encode()
        {
            int n = _encoder.Encode(_frame, TakeSound.FrameSize, _packet, _packet.Length);
            double rms = Math.Sqrt(_energy / _frame.Length);
            _output.AppendSound(_packet.AsSpan(0, n), (byte)MathF.Round(_peak * 255), (byte)Math.Round(rms * 255));
            _filled = 0;
            _peak = 0;
            _energy = 0;
        }

        readonly record struct Block(float[] Samples, int Frames, long Silence);
    }
}
