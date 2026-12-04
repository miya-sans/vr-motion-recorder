using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace VRMR.App.Services
{
    /// <summary>
    ///     Plays the open take's sound (<see cref="TakeAudio" />) on the default output device while the take plays. The
    ///     sound follows the playhead: drift is taken up by playing up to 0.5 % faster or slower, and a jump (a seek, a
    ///     cut, a loop) moves the sound there. Other speeds play the sound faster or slower, like tape.
    /// </summary>
    public sealed class AudioPlayback : IDisposable
    {
        readonly PlaybackClock _clock;
        readonly TakeSession _session;
        readonly SettingsStore _settings;
        Player _player;

        public AudioPlayback(TakeSession session, PlaybackClock clock, SettingsStore settings)
        {
            _session = session;
            _clock = clock;
            _settings = settings;
            session.TakeChanged += Open;
            session.FileMoved += (_, _) => Open();
            session.SoundChanged += Open;
            clock.PlayheadChanged += Follow;
            clock.StateChanged += Follow;
            settings.Changed += what =>
            {
                if (what == nameof(Settings.PlayAudio) || what == "") Follow();
            };
        }

        /// <summary>The open take has sound.</summary>
        public bool HasAudio => _player != null;

        /// <summary>The file holding the take's sound, or null.</summary>
        public string Path => _player?.Path;

        public void Dispose()
        {
            _player?.Dispose();
            _player = null;
        }

        /// <summary><see cref="HasAudio" /> changed.</summary>
        public event Action Changed;

        void Open()
        {
            string path = AudioSources.Supported ? TakeAudio.Find(_session.Take) : null;
            if (path == _player?.Path) return;
            _player?.Dispose();
            _player = null;
            if (path != null)
            {
                try
                {
                    var sound = TakeAudio.Open(path);
                    if (sound != null) _player = new Player(path, sound);
                    else AppLog.Warn("The take's sound is not in a format this app reads: " + path);
                }
                catch (Exception ex) { AppLog.Warn("Opening the take's sound: " + ex.Message); }
            }

            Changed?.Invoke();
            Follow();
        }

        void Follow()
        {
            var take = _session.Take;
            if (_player == null || take == null) return;
            bool play = _clock.Playing && _settings.Value.PlayAudio;
            _player.Follow(play, _clock.Playhead - take.Edits.AudioOffset, _clock.Speed);
        }

        /// <summary>One sound file and the thread that plays it; the output stream opens on the first play.</summary>
        sealed class Player : IDisposable
        {
            const long BufferDuration = 1_000_000; // 100 ms in 100 ns units

            readonly Lock _lock = new();
            readonly float[] _out = new float[2 * 9600];
            readonly SoundReader _reader;
            readonly ISoundSource _sound;
            readonly Thread _thread;
            readonly AutoResetEvent _wake = new(false);
            bool _play;
            double _speed = 1, _stamp, _target;
            volatile bool _stop;

            public Player(string path, ISoundSource sound)
            {
                Path = path;
                _sound = sound;
                _reader = new SoundReader(sound);
                _thread = new Thread(Run) { IsBackground = true, Name = "audio playback" };
                _thread.SetApartmentState(ApartmentState.MTA);
                _thread.Start();
            }

            public string Path { get; }

            public void Dispose()
            {
                _stop = true;
                _wake.Set();
                _thread.Join(TimeSpan.FromSeconds(2));
                _sound.Dispose();
            }

            /// <summary>Playing or not, and where the sound should be now (sound seconds) at what speed.</summary>
            public void Follow(bool play, double seconds, double speed)
            {
                lock (_lock)
                {
                    _play = play;
                    _target = seconds;
                    _stamp = Clock.Now;
                    _speed = speed;
                }

                _wake.Set();
            }

            void Run()
            {
                while (!_stop)
                {
                    if (!WaitForPlay()) return;
                    try { Play(); }
                    catch (Exception ex)
                    {
                        AppLog.Warn("Playing the take's sound: " + ex.Message);
                        _wake.WaitOne(1000); // the device went away: try again a little later
                    }
                }
            }

            bool WaitForPlay()
            {
                while (!_stop)
                {
                    lock (_lock)
                        if (_play)
                            return true;
                    _wake.WaitOne();
                }

                return false;
            }

            /// <summary>Opens the default output device and plays until playing stops.</summary>
            void Play()
            {
                var client = Wasapi.DeviceClient(null);
                IAudioRenderClient render = null;
                var ready = new AutoResetEvent(false);
                IntPtr format = Wasapi.Format(Wasapi.FormatFloat, _sound.Rate, 2, 32);
                try
                {
                    Wasapi.Check(client.Initialize(Wasapi.ShareModeShared,
                        Wasapi.StreamFlagsEventCallback | Wasapi.StreamFlagsAutoConvertPcm |
                        Wasapi.StreamFlagsSrcDefaultQuality, BufferDuration, 0, format, IntPtr.Zero), "play the sound");
                    Wasapi.Check(client.SetEventHandle(ready.SafeWaitHandle.DangerousGetHandle()), "play the sound");
                    Wasapi.Check(client.GetBufferSize(out uint size), "play the sound");
                    client.GetStreamLatency(out long latency);
                    render = Wasapi.RenderService(client);
                    Stream(client, render, (int)size, latency * 1e-7 * _sound.Rate, ready);
                }
                finally
                {
                    try { client.Stop(); }
                    catch { }

                    if (render != null) Marshal.ReleaseComObject(render);
                    Marshal.ReleaseComObject(client);
                    Marshal.FreeHGlobal(format);
                    ready.Dispose();
                }
            }

            /// <param name="latency">Frames between leaving the buffer and being heard.</param>
            void Stream(IAudioClient client, IAudioRenderClient render, int size, double latency, WaitHandle ready)
            {
                double rate = _sound.Rate;
                var follower = new SoundFollower(rate);
                bool running = false;
                while (!_stop)
                {
                    bool play;
                    double speed, target;
                    lock (_lock)
                    {
                        play = _play;
                        speed = _speed;
                        target = (_target + (Clock.Now - _stamp) * speed) * rate;
                    }

                    if (!play) return;
                    Wasapi.Check(client.GetCurrentPadding(out uint queued), "play the sound");
                    double step = follower.Next(target, (queued + latency) * speed, speed);
                    int free = Math.Min(size - (int)queued, _out.Length / 2);
                    if (free > 0)
                    {
                        Wasapi.Check(render.GetBuffer((uint)free, out IntPtr data), "play the sound");
                        follower.Position = _reader.Fill(follower.Position, step, _out, free);
                        Marshal.Copy(_out, 0, data, 2 * free);
                        render.ReleaseBuffer((uint)free, 0);
                    }

                    if (!running)
                    {
                        Wasapi.Check(client.Start(), "play the sound");
                        running = true;
                    }

                    ready.WaitOne(20);
                }
            }
        }
    }

    /// <summary>
    ///     Keeps a sound's read position in step with a playhead. Drift is taken up by reading up to
    ///     <see cref="MaxAdjust" /> faster or slower; a jump of more than <see cref="JumpSeconds" /> (a seek, a cut, a
    ///     loop) moves the position there.
    /// </summary>
    sealed class SoundFollower
    {
        public const double JumpSeconds = 0.08, MaxAdjust = 0.005;

        readonly double _rate;
        bool _started;

        public SoundFollower(double rate)
        {
            _rate = rate;
        }

        /// <summary>The next sound frame to read.</summary>
        public double Position { get; set; }

        /// <summary>
        ///     The step per output frame for the next block: <paramref name="target" /> is the sound frame the listener
        ///     should hear now, <paramref name="ahead" /> the sound frames already on their way to them (queued and in the
        ///     device's latency).
        /// </summary>
        public double Next(double target, double ahead, double speed)
        {
            double error = target - (Position - ahead);
            if (!_started || Math.Abs(error) > JumpSeconds * _rate)
            {
                Position = target + ahead;
                error = 0;
                _started = true;
            }

            return speed * (1 + Math.Clamp(error / _rate * 0.5, -MaxAdjust, MaxAdjust));
        }
    }

    /// <summary>Reads a sound at any position and step, interpolating between its frames.</summary>
    sealed class SoundReader
    {
        const int CacheFrames = 16384;

        readonly float[] _cache = new float[2 * CacheFrames];
        readonly ISoundSource _sound;
        long _cacheStart = long.MinValue;

        public SoundReader(ISoundSource sound)
        {
            _sound = sound;
        }

        /// <summary>
        ///     Writes <paramref name="frames" /> stereo frames from sound frame <paramref name="pos" /> on, advancing by
        ///     <paramref name="step" /> each; outside the sound is silence. Returns the position after them.
        /// </summary>
        public double Fill(double pos, double step, float[] stereo, int frames)
        {
            long first = (long)Math.Floor(pos), last = (long)Math.Floor(pos + step * frames) + 1;
            if (first < _cacheStart || last >= _cacheStart + CacheFrames)
            {
                _cacheStart = first;
                _sound.Read(first, _cache, CacheFrames);
            }

            for (int i = 0; i < frames; i++)
            {
                long k = (long)Math.Floor(pos);
                float f = (float)(pos - k);
                int c = (int)(k - _cacheStart);
                if (c < 0 || c + 1 >= CacheFrames)
                {
                    stereo[2 * i] = stereo[2 * i + 1] = 0;
                }
                else
                {
                    stereo[2 * i] = _cache[2 * c] + (_cache[2 * c + 2] - _cache[2 * c]) * f;
                    stereo[2 * i + 1] = _cache[2 * c + 1] + (_cache[2 * c + 3] - _cache[2 * c + 1]) * f;
                }

                pos += step;
            }

            return pos;
        }
    }
}
