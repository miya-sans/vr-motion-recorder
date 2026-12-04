using System;
using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace VRMR
{
    /// <summary>
    ///     Writes captured sound into a take's WAV file so that each packet lands at its take time: silence fills the
    ///     stretches where nothing was played, and drift between the sound card's clock and <see cref="Clock" /> is
    ///     corrected once it exceeds <see cref="Tolerance" />.
    /// </summary>
    public sealed class TakeAudioWriter : IDisposable
    {
        /// <summary>Seconds a packet may be off its take time before frames are added or dropped.</summary>
        public const double Tolerance = 0.03;

        /// <summary>The level below which a sample counts as silence.</summary>
        const float Quiet = 1e-4f;

        readonly double _start;
        readonly long _tolerance;
        readonly WavWriter _wav;
        float[] _scaled = new float[4096];
        bool _started;

        /// <param name="start">The <see cref="Clock" /> time of take time 0.</param>
        public TakeAudioWriter(string path, int rate, double start)
        {
            _wav = new WavWriter(path, rate, 2);
            _start = start;
            _tolerance = (long)(Tolerance * rate);
        }

        /// <summary>The volume applied to the sound (1 = as captured).</summary>
        public float Gain { get; set; } = 1;

        /// <summary>True once a sample louder than silence was written.</summary>
        public bool Audible { get; private set; }

        public int Rate => _wav.Rate;
        public long Frames => _wav.Frames;

        public void Dispose()
        {
            _wav.Dispose();
        }

        /// <summary>
        ///     Writes a packet of interleaved stereo samples that started at <paramref name="clockTime" /> on
        ///     <see cref="Clock" /> (NaN: right after the previous packet).
        /// </summary>
        public void Write(float[] stereo, int frames, double clockTime, bool silent)
        {
            int skip = 0;
            if (!double.IsNaN(clockTime))
            {
                long drift = (long)Math.Round((clockTime - _start) * Rate) - _wav.Frames;
                if (!_started || Math.Abs(drift) > _tolerance)
                {
                    if (drift > 0) _wav.WriteSilence(drift);
                    else skip = (int)Math.Min(frames, -drift);
                }
            }

            _started = true;
            int n = frames - skip;
            if (n <= 0) return;
            if (silent || Gain <= 0)
            {
                _wav.WriteSilence(n);
                return;
            }

            if (_scaled.Length < 2 * n) _scaled = new float[2 * n];
            float gain = Gain;
            bool audible = false;
            for (int i = 0; i < 2 * n; i++)
            {
                float v = stereo[2 * skip + i] * gain;
                _scaled[i] = v;
                if (v > Quiet || v < -Quiet) audible = true;
            }

            if (audible) Audible = true;
            _wav.Write(_scaled.AsSpan(0, 2 * n));
        }

        /// <summary>Brings the file's header up to date and writes it to the disk.</summary>
        public void Flush()
        {
            _wav.Flush();
        }
    }

    /// <summary>
    ///     Records an output device's or a program's sound into a take's WAV file while the take records (Windows). The
    ///     capture runs on its own thread; packets are placed on the take's clock by their QPC time stamps.
    /// </summary>
    public sealed class AudioRecording
    {
        const long BufferDuration = 2_000_000; // 200 ms in 100 ns units
        const int ProgramRate = 48000;

        readonly float _gain;
        readonly string _path, _source, _sourceName;
        readonly double _start;
        readonly Thread _thread;
        volatile bool _stop;
        TakeAudioWriter _writer;

        AudioRecording(string source, string sourceName, string path, double start, float gain)
        {
            _source = source ?? "";
            _sourceName = sourceName;
            _path = path;
            _start = start;
            _gain = gain;
            _thread = new Thread(Run) { IsBackground = true, Name = "audio capture", Priority = ThreadPriority.AboveNormal };
            _thread.SetApartmentState(ApartmentState.MTA);
        }

        /// <summary>The capture failed or stopped early (<see cref="Failed" /> was raised).</summary>
        public bool HasFailed { get; private set; }

        /// <summary>What is recorded, as the user picked it.</summary>
        public string SourceName => _sourceName;

        /// <summary>The capture failed or stopped early: what went wrong, in a sentence.</summary>
        public event Action<string> Failed;

        /// <summary>
        ///     Starts recording <paramref name="source" /> (<see cref="Settings.AudioSource" />) into
        ///     <paramref name="path" />, with take time 0 at <paramref name="start" /> on <see cref="Clock" />.
        /// </summary>
        public static AudioRecording Start(string source, string sourceName, string path, double start, float gain,
            Action<string> failed)
        {
            var r = new AudioRecording(source, sourceName, path, start, gain);
            r.Failed += failed;
            r._thread.Start();
            return r;
        }

        /// <summary>
        ///     Stops and closes the file. Returns true when it holds sound; a file with only silence is deleted.
        /// </summary>
        public bool Stop()
        {
            _stop = true;
            _thread.Join(TimeSpan.FromSeconds(6));
            var w = _writer;
            if (w == null) return false;
            lock (w)
            {
                try { w.Dispose(); }
                catch (Exception ex) { AppLog.Warn("Closing the sound file: " + ex.Message); }
            }

            if (w.Audible)
            {
                AppLog.Info($"Sound recorded: {(double)w.Frames / w.Rate:F1} s at {w.Rate} Hz -> {_path}");
                return true;
            }

            try { File.Delete(_path); }
            catch (Exception ex) { AppLog.Warn("Removing the silent sound file: " + ex.Message); }

            AppLog.Info("No sound was played during the take: no sound file kept");
            return false;
        }

        void Run()
        {
            IAudioClient client = null;
            IAudioCaptureClient capture = null;
            var ready = new AutoResetEvent(false);
            try
            {
                client = Open(out var format);
                Wasapi.Check(client.SetEventHandle(ready.SafeWaitHandle.DangerousGetHandle()), "watch the sound");
                capture = Wasapi.CaptureService(client);
                var w = new TakeAudioWriter(_path, format.Rate, _start) { Gain = _gain };
                _writer = w;
                Wasapi.Check(client.Start(), "start recording the sound");
                AppLog.Info($"Recording sound from {_sourceName} ({format.Rate} Hz, {format.Channels} channels)");
                Loop(capture, format, ready, w);
            }
            catch (Exception ex)
            {
                AppLog.Warn("Sound recording: " + ex.Message);
                HasFailed = true;
                try { Failed?.Invoke(ex.Message); }
                catch { }
            }
            finally
            {
                try { client?.Stop(); }
                catch { }

                if (capture != null) Marshal.ReleaseComObject(capture);
                if (client != null) Marshal.ReleaseComObject(client);
                ready.Dispose();
            }
        }

        IAudioClient Open(out Wasapi.SampleFormat format)
        {
            string program = AudioSources.ProgramOf(_source);
            if (program != null)
            {
                if (!AudioSources.ProgramsSupported)
                    throw new InvalidOperationException("Recording one program's sound needs Windows 11.");
                int pid = AudioSources.FindProcess(program);
                if (pid == 0) throw new InvalidOperationException(program + " is not running.");
                var client = Wasapi.ProcessLoopbackClient(pid);
                IntPtr f = Wasapi.Format(Wasapi.FormatPcm, ProgramRate, 2, 16);
                try
                {
                    Initialize(client, f, Wasapi.StreamFlagsAutoConvertPcm | Wasapi.StreamFlagsSrcDefaultQuality);
                    format = Wasapi.ReadFormat(f);
                }
                finally { Marshal.FreeHGlobal(f); }

                return client;
            }

            var device = Wasapi.DeviceClient(AudioSources.DeviceOf(_source));
            Wasapi.Check(device.GetMixFormat(out IntPtr mix), "read the output device's format");
            try
            {
                Initialize(device, mix, 0);
                format = Wasapi.ReadFormat(mix);
            }
            finally { Marshal.FreeCoTaskMem(mix); }

            return device;
        }

        static void Initialize(IAudioClient client, IntPtr format, uint flags)
        {
            Wasapi.Check(client.Initialize(Wasapi.ShareModeShared,
                Wasapi.StreamFlagsLoopback | Wasapi.StreamFlagsEventCallback | flags, BufferDuration, 0, format,
                IntPtr.Zero), "start recording the sound");
        }

        void Loop(IAudioCaptureClient capture, Wasapi.SampleFormat format, WaitHandle ready, TakeAudioWriter w)
        {
            // QPC time stamps in 100 ns units to Clock seconds
            double qpcToClock = Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency - Clock.Now;
            byte[] raw = new byte[format.FrameBytes * 4800];
            float[] stereo = new float[2 * 4800];
            double nextFlush = Clock.Now + 0.5;
            while (!_stop)
            {
                ready.WaitOne(10); // loopback may not signal while nothing plays: look every 10 ms regardless
                while (true)
                {
                    Wasapi.Check(capture.GetNextPacketSize(out uint packet), "read the sound");
                    if (packet == 0) break;
                    Wasapi.Check(capture.GetBuffer(out IntPtr data, out uint frames, out uint flags, out _, out ulong qpc),
                        "read the sound");
                    int n = (int)frames;
                    if (raw.Length < n * format.FrameBytes) raw = new byte[n * format.FrameBytes];
                    if (stereo.Length < 2 * n) stereo = new float[2 * n];
                    bool silent = (flags & Wasapi.BufferFlagsSilent) != 0;
                    if (!silent && n > 0)
                    {
                        Marshal.Copy(data, raw, 0, n * format.FrameBytes);
                        ToStereo(raw, n, format, stereo);
                    }

                    double t = qpc != 0 ? qpc * 1e-7 - qpcToClock : double.NaN;
                    lock (w) w.Write(stereo, n, t, silent);
                    capture.ReleaseBuffer(frames);
                }

                if (Clock.Now < nextFlush) continue;
                nextFlush = Clock.Now + 0.5;
                lock (w) w.Flush();
            }
        }

        /// <summary>Converts frames of the device's format to interleaved stereo floats (the first two channels).</summary>
        public static void ToStereo(byte[] raw, int frames, Wasapi.SampleFormat format, float[] stereo)
        {
            int size = format.BytesPerSample, second = format.Channels > 1 ? size : 0;
            for (int f = 0; f < frames; f++)
            {
                int o = f * format.FrameBytes;
                stereo[2 * f] = Sample(raw, o, size, format.IsFloat);
                stereo[2 * f + 1] = Sample(raw, o + second, size, format.IsFloat);
            }
        }

        static float Sample(byte[] raw, int o, int size, bool isFloat)
        {
            if (isFloat) return BinaryPrimitives.ReadSingleLittleEndian(raw.AsSpan(o));
            return size switch
            {
                2 => BinaryPrimitives.ReadInt16LittleEndian(raw.AsSpan(o)) / 32768f,
                3 => ((raw[o] << 8) | (raw[o + 1] << 16) | (raw[o + 2] << 24)) / 2147483648f,
                4 => BinaryPrimitives.ReadInt32LittleEndian(raw.AsSpan(o)) / 2147483648f,
                _ => 0
            };
        }
    }
}
