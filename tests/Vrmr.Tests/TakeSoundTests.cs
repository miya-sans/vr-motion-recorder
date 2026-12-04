using System;
using System.IO;
using System.Linq;
using Xunit;

namespace VRMR.Tests
{
    public class TakeSoundTests
    {
        static readonly double[] BurstTimes = { 0.5, 1.25, 2.0 };

        /// <summary>Interleaved stereo: a 50 ms 1 kHz burst at each time, silence between.</summary>
        static float[] Bursts(int rate, double seconds, double[] at)
        {
            float[] s = new float[2 * (int)(seconds * rate)];
            foreach (double t in at)
                for (int i = (int)Math.Round(t * rate); i < (int)((t + 0.05) * rate) && i < s.Length / 2; i++)
                    s[2 * i] = s[2 * i + 1] = 0.5f * MathF.Sin(2 * MathF.PI * 1000 * (i - (float)(t * rate)) / rate);
            return s;
        }

        /// <summary>Interleaved stereo with something in every band: chords, a beat and noise.</summary>
        static float[] Music(int rate, double seconds)
        {
            var random = new Random(3);
            float[] s = new float[2 * (int)(seconds * rate)];
            for (int i = 0; i < s.Length / 2; i++)
            {
                double t = (double)i / rate, beat = t * 2 % 1;
                double v = 0.2 * Math.Sin(2 * Math.PI * 220 * t) + 0.1 * Math.Sin(2 * Math.PI * 330 * t) +
                           0.3 * Math.Sin(2 * Math.PI * 60 * t) * Math.Exp(-beat * 10);
                s[2 * i] = (float)(v + 0.05 * (random.NextDouble() - 0.5));
                s[2 * i + 1] = (float)(v * 0.8 + 0.05 * (random.NextDouble() - 0.5));
            }

            return s;
        }

        /// <summary>Records a take with a parameter and <paramref name="sound" /> at <paramref name="rate" />.</summary>
        static string Record(TempDir tmp, int rate, float[] sound, string name = "take.vrmr")
        {
            string path = tmp.File(name);
            var rec = new Recording { Name = "take" };
            var param = rec.GetOrAddParam("Volume", ParamType.Float);
            using (var writer = new RecordingWriter(rec, path))
            {
                for (int i = 0; i < 100; i++) writer.AppendParam(param, i * 0.02, i / 100f);
                using var encoder = new TakeSoundEncoder(rate, writer, "test");
                for (int f = 0; f < sound.Length / 2; f += rate / 100)
                    encoder.Write(sound.AsSpan(2 * f, 2 * Math.Min(rate / 100, sound.Length / 2 - f)));
            }

            return path;
        }

        static float[] ReadAll(string path)
        {
            using var sound = TakeAudio.Open(path);
            Assert.NotNull(sound);
            float[] s = new float[2 * sound.Frames];
            sound.Read(0, s, (int)sound.Frames);
            return s;
        }

        /// <summary>Where each burst starts: the first sample above half the loudest after 0.2 s of quiet.</summary>
        static double[] Onsets(float[] s, int rate)
        {
            float peak = s.Max(Math.Abs);
            var onsets = new System.Collections.Generic.List<double>();
            int quiet = rate;
            for (int i = 0; i < s.Length / 2; i++)
            {
                if (Math.Abs(s[2 * i]) < 0.5f * peak)
                {
                    quiet++;
                    continue;
                }

                if (quiet > rate / 5) onsets.Add((double)i / rate);
                quiet = 0;
            }

            return onsets.ToArray();
        }

        static void AssertOnsets(float[] s, double[] times)
        {
            double[] onsets = Onsets(s, TakeSound.Rate);
            Assert.Equal(times.Length, onsets.Length);
            for (int i = 0; i < onsets.Length; i++)
                Assert.InRange(onsets[i] - times[i], 0, 0.0015); // half the amplitude is 30° into the burst
        }

        [Theory]
        [InlineData(48000)]
        [InlineData(44100)]
        public void SoundInsideTheTakeKeepsItsTakeTimes(int rate)
        {
            using var tmp = new TempDir();
            string path = Record(tmp, rate, Bursts(rate, 2.5, BurstTimes));

            var take = RecordingIO.Load(path);
            Assert.Equal(path, TakeAudio.Find(take));
            Assert.Equal(100, take.Params.Single(p => p.Name == "Volume").Count);
            float[] s = ReadAll(path);
            Assert.InRange(s.Length / 2.0 / TakeSound.Rate, 2.5, 2.55);
            AssertOnsets(s, BurstTimes);
            Assert.Equal(rate, TakeSound.Scan(path).Header.SourceRate);
        }

        [Fact]
        public void SavingCarriesTheSoundOverInTenSecondChunks()
        {
            using var tmp = new TempDir();
            string path = Record(tmp, TakeSound.Rate, Music(TakeSound.Rate, 25));
            var streamed = TakeSound.Scan(path);
            float[] before = ReadAll(path);

            RecordingIO.Save(RecordingIO.Load(path), path);

            var saved = TakeSound.Scan(path);
            Assert.Equal(streamed.PacketCount, saved.PacketCount);
            Assert.Equal(new[] { 500, 500, 251 }, saved.Chunks.Select(c => c.Count)); // and the encoder's lookahead
            Assert.Equal(streamed.Peaks, saved.Peaks);
            Assert.Equal(before, ReadAll(path));
            Assert.Equal(100, RecordingIO.Load(path).Params.Single(p => p.Name == "Volume").Count);
        }

        [Fact]
        public void TakeWhereNothingPlayedKeepsNoSound()
        {
            using var tmp = new TempDir();
            string path = Record(tmp, TakeSound.Rate, new float[2 * TakeSound.Rate]);
            var take = RecordingIO.Load(path);
            take.DropSound = true;
            RecordingIO.Save(take, path);

            Assert.Null(TakeSound.Scan(path));
            Assert.Null(TakeAudio.Find(RecordingIO.Load(path)));
            Assert.False(take.DropSound);
        }

        [Fact]
        public void SplittingTheSoundLeavesAMotionCopyAndAWavFileBesideIt()
        {
            using var tmp = new TempDir();
            string path = Record(tmp, TakeSound.Rate, Bursts(TakeSound.Rate, 2.5, BurstTimes));
            Assert.True(RecordingIO.ReadSummary(path).HasSound);

            string copy = tmp.File("split.vrmr");
            string wav = TakeAudio.SplitSound(RecordingIO.Load(path), copy);

            Assert.Equal(tmp.File("split.wav"), wav);
            Assert.False(RecordingIO.ReadSummary(copy).HasSound);
            var motion = RecordingIO.Load(copy);
            Assert.Equal("split", motion.Name);
            Assert.Equal(100, motion.Params.Single(p => p.Name == "Volume").Count);
            Assert.Equal(wav, TakeAudio.Find(motion)); // played with the copy, as a sound file of the same name
            using (var sound = WavFile.Open(wav))
                Assert.InRange((double)sound.Frames / sound.Rate, 2.5, 2.55);
            AssertOnsets(ReadAll(wav), BurstTimes);
            Assert.True(TakeSound.Scan(path).Readable);

            // a take whose sound is a WAV file already: the file is copied as it is
            string again = tmp.File("again.vrmr");
            Assert.Equal(tmp.File("again.wav"), TakeAudio.SplitSound(motion, again));
            Assert.Equal(File.ReadAllBytes(wav), File.ReadAllBytes(tmp.File("again.wav")));
        }

        [Fact]
        public void TakeCutShortKeepsItsSoundUpToItsLastWholeChunk()
        {
            using var tmp = new TempDir();
            string path = Record(tmp, TakeSound.Rate, Music(TakeSound.Rate, 25));
            RecordingIO.Save(RecordingIO.Load(path), path);
            var whole = TakeSound.Scan(path);
            var last = whole.Chunks[^1];
            using (var f = new FileStream(path, FileMode.Open, FileAccess.Write))
                f.SetLength(last.Offset + last.Length / 2);

            var cut = TakeSound.Scan(path);
            Assert.Equal(whole.Chunks.Count - 1, cut.Chunks.Count);
            Assert.Equal(last.First, cut.PacketCount);
            Assert.Equal(100, RecordingIO.Load(path).Params.Single(p => p.Name == "Volume").Count);
            float[] s = ReadAll(path);
            Assert.Equal(cut.Frames, s.Length / 2);
        }

        [Fact]
        public void JumpsDecodeCloseToPlayingThrough()
        {
            using var tmp = new TempDir();
            string path = Record(tmp, TakeSound.Rate, Music(TakeSound.Rate, 4));
            float[] through = ReadAll(path);
            using var sound = TakeAudio.Open(path);
            var random = new Random(5);
            float[] part = new float[2 * 1000];
            double worst = 0;
            for (int k = 0; k < 40; k++)
            {
                long first = random.Next(0, (int)sound.Frames - 1000);
                sound.Read(first, part, 1000);
                for (int i = 0; i < part.Length; i++)
                    worst = Math.Max(worst, Math.Abs(part[i] - through[2 * first + i]));
            }

            Assert.InRange(worst, 0, 0.002);
        }

        [Fact]
        public void LevelsComeFromThePacketsWithoutDecoding()
        {
            using var tmp = new TempDir();
            string path = Record(tmp, TakeSound.Rate, Bursts(TakeSound.Rate, 2.5, BurstTimes));

            var fine = TakeAudio.Envelope(path, TakeSound.PacketSeconds);
            Assert.Equal(126, fine.Peak.Length);
            Assert.InRange(fine.Peak[25], 0.45f, 0.51f);
            Assert.InRange(fine.Peak[26], 0.45f, 0.51f);
            Assert.InRange(fine.Rms[26], 0.34f, 0.37f); // a full packet of the burst: 0.5 / √2
            Assert.Equal(0f, fine.Peak[24]);
            Assert.Equal(0f, fine.Rms[28]);
            var coarse = TakeAudio.Envelope(path, 0.1);
            Assert.Equal(26, coarse.Peak.Length);
            Assert.Equal(Enumerable.Range(0, 26).Select(j => j is 5 or 12 or 20),
                coarse.Peak.Select(v => v > 0.4f));
        }

        [Fact]
        public void DetailFollowsTheDecodedSamples()
        {
            using var tmp = new TempDir();
            string path = Record(tmp, TakeSound.Rate, Bursts(TakeSound.Rate, 2.5, BurstTimes));

            var detail = TakeAudio.Detail(path, 0.4, 0.6, 100, null);
            Assert.Equal(0f, detail.Max[10], 2); // 0.42 s: before the burst
            Assert.InRange(detail.Max[60], 0.45f, 0.52f); // 0.52 s: in it, a whole period per column
            Assert.InRange(detail.Min[60], -0.52f, -0.45f);
            Assert.InRange(detail.Rms[60], 0.33f, 0.38f);
            Assert.Null(TakeAudio.Detail(path, 0.4, 0.6, 100, () => true));
        }

        [Fact]
        public void ChunksWithoutTheRmsTableReadWithHalfThePeak()
        {
            using var tmp = new TempDir();
            string path = tmp.File("first.vrmr");
            using (var w = new BinaryWriter(File.Create(path)))
            {
                RecordingIO.WriteHeader(w);
                RecordingIO.WriteJsonChunk(w, TakeSound.AUDH, new SoundHeader { PreSkip = 312 }.ToJson());
                byte[] payload = { 0, 0, 0, 0, 0, 0, 0, 0, 2, 0, 0, 0, 1, 0, 2, 0, 10, 40, 7, 8, 9 };
                RecordingIO.WriteChunk(w, TakeSound.AUDP, payload, payload.Length);
                w.Write(RecordingIO.END);
                w.Write(0);
            }

            Assert.Equal(new byte[] { 5, 20 }, TakeSound.Scan(path).Rms);
            RecordingIO.Save(RecordingIO.Load(path), path);
            var saved = TakeSound.Scan(path);
            Assert.Equal(new byte[] { 10, 40 }, saved.Peaks);
            Assert.Equal(new byte[] { 5, 20 }, saved.Rms);
        }

        [Fact]
        public void ReaderFollowsTheTakeThroughASave()
        {
            using var tmp = new TempDir();
            double[] times = { 0.5, 12, 22 };
            string path = Record(tmp, TakeSound.Rate, Bursts(TakeSound.Rate, 25, times));
            RecordingIO.Save(RecordingIO.Load(path), path);
            using var sound = TakeAudio.Open(path);
            float[] s = new float[2 * 4800];
            sound.Read(0, s, 4800);

            // the saved take's chunks move: its metadata grows
            var take = RecordingIO.Load(path);
            take.Notes = new string('n', 1000);
            RecordingIO.Save(take, path);

            float[] all = new float[2 * sound.Frames];
            sound.Read(0, all, (int)sound.Frames);
            AssertOnsets(all, times);
        }

        [Fact]
        public void SoundFileIsPutInsideItsTake()
        {
            using var tmp = new TempDir();
            string path = Record(tmp, TakeSound.Rate, Array.Empty<float>());
            var take = RecordingIO.Load(path);
            take.DropSound = true;
            RecordingIO.Save(take, path);
            string wav = TakeAudio.PathFor(path);
            using (var w = new WavWriter(wav, 44100, 2)) w.Write(Bursts(44100, 2.5, BurstTimes));
            Assert.Equal(wav, TakeAudio.Find(take));

            Assert.True(TakeAudio.EmbedSoundFile(take));
            RecordingIO.Save(take, path);

            Assert.Equal(path, TakeAudio.Find(RecordingIO.Load(path)));
            AssertOnsets(ReadAll(path), BurstTimes);
            Assert.True(File.Exists(wav));
            Assert.False(TakeAudio.EmbedSoundFile(RecordingIO.Load(path)));
        }

        [Fact]
        public void SoundInAFormatThisBuildDoesNotReadIsKeptWhenSaved()
        {
            using var tmp = new TempDir();
            string path = tmp.File("newer.vrmr");
            byte[][] packets = { new byte[] { 1, 2, 3 }, new byte[] { 4, 5 } };
            using (var writer = new RecordingWriter(new Recording { Name = "newer" }, path))
            {
                writer.DefineSound(new SoundHeader { Codec = "flac" });
                writer.AppendSound(packets[0], 10, 5);
                writer.AppendSound(packets[1], 20, 15);
            }

            var take = RecordingIO.Load(path);
            Assert.Null(TakeAudio.Find(take));
            Assert.Null(TakeAudio.Open(path));
            byte[] header = TakeSound.Scan(path).HeaderJson;

            RecordingIO.Save(take, path);

            var saved = TakeSound.Scan(path);
            Assert.False(saved.Readable);
            Assert.Equal(header, saved.HeaderJson);
            Assert.Equal(new byte[] { 10, 20 }, saved.Peaks);
            Assert.Equal(new byte[] { 5, 15 }, saved.Rms);
            var c = saved.Chunks.Single();
            byte[] file = File.ReadAllBytes(path);
            Assert.Equal(new byte[] { 3, 0, 2, 0, 10, 20, 5, 15, 1, 2, 3, 4, 5 },
                file.AsSpan((int)c.Offset + 12, 13).ToArray());
        }
    }
}
