using System;
using System.IO;
using System.Linq;
using Xunit;

namespace VRMR.Tests
{
    public class TakeAudioTests
    {
        const int Rate = 1000;

        static float[] Tone(int frames, float level)
        {
            float[] s = new float[2 * frames];
            for (int i = 0; i < frames; i++)
            {
                s[2 * i] = level;
                s[2 * i + 1] = -level;
            }

            return s;
        }

        static float[] ReadAll(string path, out int rate)
        {
            using var wav = WavFile.Open(path);
            Assert.NotNull(wav);
            rate = wav.Rate;
            float[] s = new float[2 * wav.Frames];
            wav.Read(0, s, (int)wav.Frames);
            return s;
        }

        [Fact]
        public void SoundFileSitsNextToTheTakeWithItsName()
        {
            string take = Path.Combine("Recordings", "2026-12-04_10-00-00.vrmr");
            Assert.Equal(Path.Combine("Recordings", "2026-12-04_10-00-00.wav"), TakeAudio.PathFor(take));
            Assert.Null(TakeAudio.PathFor(null));
        }

        [Fact]
        public void WrittenSamplesReadBackAsStereo()
        {
            using var tmp = new TempDir();
            string path = tmp.File("a.wav");
            using (var w = new WavWriter(path, 48000, 2))
            {
                w.Write(new[] { 0.5f, -0.25f, 1.5f, -1.5f });
                w.WriteSilence(3);
            }

            float[] s = ReadAll(path, out int rate);
            Assert.Equal(48000, rate);
            Assert.Equal(10, s.Length);
            Assert.Equal(0.5f, s[0], 3);
            Assert.Equal(-0.25f, s[1], 3);
            Assert.Equal(1f, s[2], 3); // clipped
            Assert.Equal(-1f, s[3], 3);
            Assert.All(s[4..], v => Assert.Equal(0f, v));
        }

        [Fact]
        public void FileWithoutDataSizeReadsToItsEnd()
        {
            using var tmp = new TempDir();
            string path = tmp.File("crash.wav");
            using (var w = new WavWriter(path, Rate, 2))
                w.Write(Tone(150, 0.5f));
            // a recording cut short before its header was first brought up to date
            using (var f = new FileStream(path, FileMode.Open, FileAccess.Write))
            {
                f.Position = 40;
                f.Write(BitConverter.GetBytes(0u));
            }

            using var wav = WavFile.Open(path);
            Assert.Equal(150, wav.Frames);
        }

        [Fact]
        public void PacketsLandAtTheirTakeTime()
        {
            using var tmp = new TempDir();
            string path = tmp.File("take.wav");
            const double start = 100;
            using (var w = new TakeAudioWriter(new WavWriter(path, Rate, 2), start))
            {
                // the first packet starts 0.2 s into the take: silence before it
                w.Write(Tone(100, 0.5f), 100, start + 0.2, false);
                // nothing played for 0.5 s (loopback sends no packets): the gap is filled
                w.Write(Tone(100, 0.5f), 100, start + 0.8, false);
                Assert.True(w.Audible);
            }

            float[] s = ReadAll(path, out _);
            Assert.Equal(2 * 900, s.Length);
            Assert.Equal(0f, s[2 * 199]);
            Assert.Equal(0.5f, s[2 * 200], 3);
            Assert.Equal(0f, s[2 * 300]);
            Assert.Equal(0.5f, s[2 * 800], 3);
        }

        [Fact]
        public void PacketBeforeTheTakeStartIsCut()
        {
            using var tmp = new TempDir();
            string path = tmp.File("early.wav");
            const double start = 10;
            using (var w = new TakeAudioWriter(new WavWriter(path, Rate, 2), start))
                w.Write(Tone(100, 0.5f), 100, start - 0.04, false);
            using var wav = WavFile.Open(path);
            Assert.Equal(60, wav.Frames);
        }

        [Fact]
        public void SmallJitterIsKeptAndDriftPastTheToleranceIsCorrected()
        {
            using var tmp = new TempDir();
            string path = tmp.File("drift.wav");
            using (var w = new TakeAudioWriter(new WavWriter(path, Rate, 2), 0))
            {
                w.Write(Tone(100, 0.5f), 100, 0, false);
                // 5 ms late: within the tolerance, written straight after
                w.Write(Tone(100, 0.5f), 100, 0.105, false);
                Assert.Equal(200, w.Frames);
                // the sound card's clock ran fast: this packet starts 50 ms before the frames already written end
                w.Write(Tone(100, 0.5f), 100, 0.15, false);
                Assert.Equal(250, w.Frames);
                // NaN time: straight after the previous packet
                w.Write(Tone(10, 0.5f), 10, double.NaN, false);
                Assert.Equal(260, w.Frames);
            }
        }

        /// <summary>
        ///     A simulated loopback capture: a sound card whose clock runs at <paramref name="cardSpeed" /> against the
        ///     take's sends 10 ms packets with time stamps jittered by up to 2 ms. Nothing plays from 20 to 25 s (no
        ///     packets come), and 30 to 31 s arrives as silent packets. The music has a click at every even second.
        /// </summary>
        [Theory]
        [InlineData(1.0)]
        [InlineData(1.001)]
        [InlineData(0.999)]
        public void SimulatedLoopbackKeepsTheMusicOnTheTakeClock(double cardSpeed)
        {
            const int rate = 8000, packet = rate / 100;
            const double start = 50, length = 59;
            using var tmp = new TempDir();
            string path = tmp.File("sim.wav");
            var random = new Random(7);
            float[] buffer = new float[2 * packet];
            using (var w = new TakeAudioWriter(new WavWriter(path, rate, 2), start))
                for (long k = 0; ; k += packet)
                {
                    double t = k / (rate * cardSpeed);
                    if (t > length) break;
                    if (t >= 20 && t < 25) continue;
                    for (int i = 0; i < packet; i++)
                    {
                        double ti = (k + i) / (rate * cardSpeed);
                        float v = ti % 2 < 0.005 ? 0.8f : 0.01f * (float)Math.Sin(ti * 2 * Math.PI * 220);
                        buffer[2 * i] = buffer[2 * i + 1] = v;
                    }

                    w.Write(buffer, packet, start + t + (random.NextDouble() - 0.5) * 0.004, t >= 30 && t < 31);
                }

            float[] s = ReadAll(path, out _);
            var clicks = new System.Collections.Generic.List<double>();
            for (int i = 0; i < s.Length / 2; i++)
                if (s[2 * i] > 0.5f && (clicks.Count == 0 || (double)i / rate - clicks[^1] > 0.5))
                    clicks.Add((double)i / rate);
            var expected = new System.Collections.Generic.List<double>();
            for (double t = 0; t <= length; t += 2)
                if (t is not (>= 20 and < 25) and not (>= 30 and < 31))
                    expected.Add(t);
            Assert.Equal(expected.Count, clicks.Count);
            for (int i = 0; i < expected.Count; i++)
                Assert.InRange(clicks[i] - expected[i], -TakeAudioWriter.Tolerance - 0.005,
                    TakeAudioWriter.Tolerance + 0.005);
            Assert.InRange(s.Length / 2.0 / rate, length - 0.05, length + 0.05);
        }

        [Fact]
        public void SilentPacketsAndZeroGainAreNotAudible()
        {
            using var tmp = new TempDir();
            using var w = new TakeAudioWriter(new WavWriter(tmp.File("quiet.wav"), Rate, 2), 0) { Gain = 1 };
            w.Write(Tone(100, 0.5f), 100, 0, true);
            w.Write(Tone(100, 0f), 100, 0.1, false);
            Assert.False(w.Audible);
            w.Gain = 0;
            w.Write(Tone(100, 0.5f), 100, 0.2, false);
            Assert.False(w.Audible);
            Assert.Equal(300, w.Frames);
        }

        [Fact]
        public void LevelsAreMeasuredAfterTheVolumeAndStartAgainWhenRead()
        {
            var levels = new SoundLevels();
            Assert.Equal(0, levels.Take().Frames);
            levels.Add(Tone(100, 0.5f), 100, 0.5f, false);
            levels.Add(Tone(100, 0.5f), 100, 1, true);
            var level = levels.Take();
            Assert.Equal(200, level.Frames);
            Assert.Equal(0.25f, level.PeakLeft, 4);
            Assert.Equal(0.25f, level.PeakRight, 4);
            Assert.Equal(Math.Sqrt(0.25 * 0.25 / 2), level.RmsLeft, 4); // half of it silent
            Assert.Equal(0, levels.Take().Frames);
        }

        [Fact]
        public void EnvelopeHoldsTheLoudestSampleAndTheRmsOfEachStep()
        {
            using var tmp = new TempDir();
            string path = tmp.File("peaks.wav");
            using (var w = new WavWriter(path, Rate, 2))
            {
                w.Write(Tone(100, 0.25f));
                w.WriteSilence(100);
                w.Write(new[] { 0f, 0.75f });
            }

            var envelope = TakeAudio.Envelope(path, 0.1);
            Assert.Equal(new[] { 0.25f, 0f, 0.75f }, envelope.Peak.Select(v => MathF.Round(v, 3)));
            Assert.Equal(new[] { 0.25f, 0f, 0.53f }, envelope.Rms.Select(v => MathF.Round(v, 2)));
        }

        [Fact]
        public void StereoConversionTakesTheFirstTwoChannels()
        {
            // 6-channel 32-bit float and 24-bit PCM frames
            byte[] raw = new byte[6 * 4];
            BitConverter.GetBytes(0.5f).CopyTo(raw, 0);
            BitConverter.GetBytes(-0.25f).CopyTo(raw, 4);
            BitConverter.GetBytes(1f).CopyTo(raw, 8);
            float[] stereo = new float[2];
            AudioRecording.ToStereo(raw, 1, new Wasapi.SampleFormat(48000, 6, 4, true), stereo);
            Assert.Equal(new[] { 0.5f, -0.25f }, stereo);

            byte[] pcm24 = { 0x00, 0x00, 0x40, 0x00, 0x00, 0xC0 }; // +0.5, -0.5
            AudioRecording.ToStereo(pcm24, 1, new Wasapi.SampleFormat(48000, 2, 3, false), stereo);
            Assert.Equal(0.5f, stereo[0], 4);
            Assert.Equal(-0.5f, stereo[1], 4);
        }

        [Fact]
        public void AudioOffsetAndSettingsRoundTrip()
        {
            var e = EditList.FromJson(Json.ParseObject(Json.Serialize(new EditList { AudioOffset = 0.125 }.ToJson())));
            Assert.Equal(0.125, e.AudioOffset);

            using var tmp = new TempDir();
            var paths = AppPaths.ForDataRoot(tmp.Path);
            new Settings(paths)
            {
                RecordAudio = true,
                AudioSource = "app:Spotify",
                AudioSourceName = "Spotify",
                AudioGain = 1.5f,
                PlayAudio = false
            }.Save();
            var s = Settings.Load(paths);
            Assert.True(s.RecordAudio);
            Assert.Equal("app:Spotify", s.AudioSource);
            Assert.Equal("Spotify", s.AudioSourceName);
            Assert.Equal(1.5f, s.AudioGain);
            Assert.False(s.PlayAudio);
            Assert.Equal("Spotify", AudioSources.ProgramOf(s.AudioSource));
            Assert.Null(AudioSources.DeviceOf(s.AudioSource));
        }
    }
}
