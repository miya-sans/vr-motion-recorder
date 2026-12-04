using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using VRMR.App.Services;
using Xunit;

namespace VRMR.App.Tests
{
    /// <summary>
    ///     Sound through Windows: recording a program, and the take's sound following the playhead, checked by recording
    ///     this test process's own output. They play short beeps, so they run only with VRMR_AUDIO_TESTS=1. With
    ///     VRMR_AUDIO_PROGRAM naming a program that plays music (cloudmusic, Spotify), its sound is recorded into a take
    ///     and played back, and the playback must match the recording.
    /// </summary>
    [Collection("app")]
    public class AudioDeviceTests
    {
        const string SkipReason = "Plays sound: set VRMR_AUDIO_TESTS=1 on a Windows 11 PC with an output device.";
        const int BeepRate = 48000;

        static bool On => AudioSources.ProgramsSupported &&
                          Environment.GetEnvironmentVariable("VRMR_AUDIO_TESTS") == "1";

        /// <summary>This process as a sound to record (the test runner's own executable).</summary>
        static string Self => AudioSources.ProgramPrefix + Process.GetCurrentProcess().ProcessName;

        static Settings RecordingSettings(ScratchData data, string source)
        {
            return new Settings(AppPaths.ForDataRoot(data.Root))
            {
                RecordAudio = true,
                AudioSource = source,
                AudioSourceName = source,
                EnableOpenVR = false,
                EnableHumr = false,
                AutoLinkCalibration = false
            };
        }

        [Fact]
        public void RecordingPutsThisProgramsBeepsAtTheirTakeTimes()
        {
            Assert.SkipUnless(On, SkipReason);
            using var data = new ScratchData();
            using var recorder = new Recorder(RecordingSettings(data, Self));
            string problem = null;
            recorder.AudioFailed += p => problem = p;
            var take = recorder.StartRecording(null);
            double takeStart = Clock.Now - recorder.RecordingTime;
            Thread.Sleep(300);
            double[] beeps = { 0.2, 0.9, 1.6 };
            double played = PlayBeeps(beeps, 2);
            Thread.Sleep(200);
            recorder.StopRecording();

            Assert.Null(problem);
            var onsets = Onsets(TakeAudio.Find(take));
            Assert.Equal(beeps.Length, onsets.Count);
            double[] late = onsets.Select((t, i) => t - (played - takeStart + beeps[i])).ToArray();
            Assert.All(late, d => Assert.InRange(d, -0.005, 0.08)); // the Windows mixer's own delay
            Assert.InRange(late.Max() - late.Min(), 0, 0.01);
        }

        [Fact]
        public void PlaybackFollowsThePlayheadThroughASeekAndALoop()
        {
            Assert.SkipUnless(On, SkipReason);
            using var data = new ScratchData();
            var ui = new ManualDispatcher();
            using var host = data.NewHost(ui);
            // a 4 s take with a beep at every half second past a whole one
            string takePath = Path.Combine(data.Root, "beeps.vrmr");
            using (var w = new WavWriter(TakeAudio.PathFor(takePath), BeepRate, 2))
                w.Write(Beeps(new[] { 0.5, 1.5, 2.5, 3.5 }, 4));
            host.Session.Show(new Recording { Name = "beeps", Duration = 4, FilePath = takePath });
            Assert.True(host.Audio.HasAudio);

            string heard = Path.Combine(data.Root, "heard.wav");
            double start = Clock.Now;
            var capture = AudioRecording.Start(Self, "this test", rate => new WavWriter(heard, rate, 2), start, 1, null);
            var segments = new List<double[]> { new[] { 0.0, 4.0 } };
            var clock = host.Clock;
            clock.Loop = true;
            clock.Playhead = 0;
            clock.Playing = true;
            double last = Clock.Now;
            bool sought = false;
            while (Clock.Now - start < 4.4)
            {
                Thread.Sleep(16);
                double now = Clock.Now;
                clock.Advance(now - last, segments);
                last = now;
                if (sought || now - start < 1) continue;
                sought = true;
                clock.Playhead = 2.4;
            }

            clock.Pause();
            Thread.Sleep(150);
            capture.Stop();

            // 0.5 s; the seek at 1 s to 2.4 s puts 2.5 at 1.1 and 3.5 at 2.1; the loop at 2.6 puts 0.5 at 3.1, 1.5 at 4.1
            double[] expected = { 0.5, 1.1, 2.1, 3.1, 4.1 };
            var onsets = Onsets(heard);
            Assert.Equal(expected.Length, onsets.Count);
            double[] late = onsets.Select((t, i) => t - expected[i]).ToArray();
            Assert.All(late, d => Assert.InRange(d, -0.01, 0.1));
            Assert.InRange(late.Max() - late.Min(), 0, 0.04); // a busy PC can stall the follower by a few frames
        }

        [Fact]
        public void MusicOfAnotherProgramRecordsAndPlaysBackIntact()
        {
            Assert.SkipUnless(On, SkipReason);
            string program = Environment.GetEnvironmentVariable("VRMR_AUDIO_PROGRAM");
            Assert.SkipWhen(string.IsNullOrEmpty(program), "Set VRMR_AUDIO_PROGRAM to a program that plays music.");
            using var data = new ScratchData();
            Recording take;
            using (var recorder = new Recorder(RecordingSettings(data, AudioSources.ProgramPrefix + program)))
            {
                string problem = null;
                recorder.AudioFailed += p => problem = p;
                take = recorder.StartRecording(null);
                Thread.Sleep(4000);
                recorder.StopRecording();
                Assert.True(problem == null, problem + " Is music playing in " + program + "?");
            }

            string recorded = TakeAudio.Find(take);
            Assert.Equal(take.FilePath, recorded);
            using (var sound = TakeAudio.Open(recorded)) Assert.InRange((double)sound.Frames / sound.Rate, 3.5, 4.5);

            // play the take's sound and record what this process plays
            var ui = new ManualDispatcher();
            using var host = data.NewHost(ui);
            host.Session.Show(take);
            Assert.True(host.Audio.HasAudio);
            string heard = Path.Combine(data.Root, "heard.wav");
            double start = Clock.Now;
            var capture = AudioRecording.Start(Self, "this test", rate => new WavWriter(heard, rate, 2), start, 1, null);
            var clock = host.Clock;
            var segments = new List<double[]> { new[] { 0.0, take.Duration } };
            clock.Loop = false;
            clock.Playhead = 0;
            clock.Playing = true;
            double last = Clock.Now;
            while (clock.Playing)
            {
                Thread.Sleep(16);
                double now = Clock.Now;
                clock.Advance(now - last, segments);
                last = now;
            }

            Thread.Sleep(200);
            capture.Stop();

            var windows = Align(recorded, heard, 0.5, 3.5);
            foreach (var (at, lag, match) in windows)
            {
                Assert.InRange(lag, 0, 0.1);
                Assert.True(match > 0.85, $"At {at:0.0} s the played sound matches the recording only by {match:0.00}.");
            }

            // the playback's small speed corrections move the lag a little, never far
            Assert.InRange(windows.Max(w => w.Lag) - windows.Min(w => w.Lag), 0, 0.01);
        }

        // ------------------------------------------------------------------------------------------ helpers

        /// <summary>Interleaved stereo samples: a 100 ms 660 Hz beep at each time, silence between.</summary>
        static float[] Beeps(double[] at, double length)
        {
            float[] s = new float[2 * (int)(length * BeepRate)];
            foreach (double t in at)
                for (int i = (int)(t * BeepRate); i < (int)((t + 0.1) * BeepRate) && i < s.Length / 2; i++)
                    s[2 * i] = s[2 * i + 1] = 0.05f * MathF.Sin(2 * MathF.PI * 660 * i / BeepRate);
            return s;
        }

        /// <summary>Plays beeps on the default output device; returns the <see cref="Clock" /> time playing started.</summary>
        static double PlayBeeps(double[] at, double length)
        {
            float[] sound = Beeps(at, length);
            var client = Wasapi.DeviceClient(null);
            IntPtr format = Wasapi.Format(Wasapi.FormatFloat, BeepRate, 2, 32);
            try
            {
                Wasapi.Check(client.Initialize(Wasapi.ShareModeShared,
                    Wasapi.StreamFlagsAutoConvertPcm | Wasapi.StreamFlagsSrcDefaultQuality, 2_000_000, 0, format,
                    IntPtr.Zero), "play");
                Wasapi.Check(client.GetBufferSize(out uint size), "play");
                var render = Wasapi.RenderService(client);
                int written = 0, total = sound.Length / 2;
                double started = 0;
                while (written < total)
                {
                    client.GetCurrentPadding(out uint queued);
                    int free = Math.Min((int)(size - queued), total - written);
                    if (free > 0)
                    {
                        Wasapi.Check(render.GetBuffer((uint)free, out IntPtr ptr), "play");
                        Marshal.Copy(sound, 2 * written, ptr, 2 * free);
                        render.ReleaseBuffer((uint)free, 0);
                        written += free;
                    }

                    if (started == 0)
                    {
                        started = Clock.Now;
                        client.Start();
                    }

                    Thread.Sleep(10);
                }

                Thread.Sleep(250);
                client.Stop();
                Marshal.ReleaseComObject(render);
                return started;
            }
            finally
            {
                Marshal.ReleaseComObject(client);
                Marshal.FreeHGlobal(format);
            }
        }

        static float[] Mono(string path, out int rate)
        {
            using var sound = TakeAudio.Open(path);
            Assert.NotNull(sound);
            rate = sound.Rate;
            float[] s = new float[2 * sound.Frames];
            sound.Read(0, s, (int)sound.Frames);
            float[] m = new float[sound.Frames];
            for (int i = 0; i < m.Length; i++) m[i] = (s[2 * i] + s[2 * i + 1]) / 2;
            return m;
        }

        /// <summary>The start of each sound after at least 0.2 s of quiet, in seconds from the file's start.</summary>
        static List<double> Onsets(string path)
        {
            float[] m = Mono(path, out int rate);
            var onsets = new List<double>();
            int quiet = rate;
            for (int i = 0; i < m.Length; i++)
            {
                if (Math.Abs(m[i]) < 0.01f)
                {
                    quiet++;
                    continue;
                }

                if (quiet > rate / 5) onsets.Add((double)i / rate);
                quiet = 0;
            }

            return onsets;
        }

        /// <summary>
        ///     Compares <paramref name="heard" /> with <paramref name="recorded" /> in 0.2 s windows every 0.5 s from
        ///     <paramref name="from" /> to <paramref name="to" />: per window, how late the heard sound is (0 to 0.12 s)
        ///     and how well the two match there (normalised correlation).
        /// </summary>
        static List<(double At, double Lag, double Match)> Align(string recorded, string heard, double from, double to)
        {
            float[] a = Mono(recorded, out int rate), b = Mono(heard, out int heardRate);
            Assert.Equal(rate, heardRate);
            var windows = new List<(double, double, double)>();
            for (double at = from; at < to; at += 0.5)
            {
                int start = (int)(at * rate), n = (int)(0.2 * rate);
                double bestLag = 0, best = -1;
                for (int lag = 0; lag < (int)(0.12 * rate); lag++)
                {
                    double ab = 0, aa = 0, bb = 0;
                    for (int i = start; i < start + n && i + lag < b.Length && i < a.Length; i += 2)
                    {
                        ab += a[i] * b[i + lag];
                        aa += a[i] * a[i];
                        bb += b[i + lag] * b[i + lag];
                    }

                    double c = aa > 0 && bb > 0 ? ab / Math.Sqrt(aa * bb) : 0;
                    if (c <= best) continue;
                    best = c;
                    bestLag = (double)lag / rate;
                }

                windows.Add((at, bestLag, best));
            }

            return windows;
        }
    }
}
