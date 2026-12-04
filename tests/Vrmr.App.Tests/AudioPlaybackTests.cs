using System;
using System.Collections.Generic;
using System.IO;
using VRMR.App.Controls;
using VRMR.App.Services;
using Xunit;

namespace VRMR.App.Tests
{
    /// <summary>The take's sound playing with the playhead, simulated: a sound card with its own clock, no device.</summary>
    public class AudioPlaybackTests
    {
        const double Rate = 48000;

        /// <summary>
        ///     Simulates playback: the display moves the playhead about 60 times a second (jittered), the render thread tops
        ///     up a 100 ms buffer every 10 ms, and a sound card whose clock runs <paramref name="drift" /> fast or slow
        ///     plays it. At 12 s the playhead jumps (a seek). Returns the largest gap between the sound heard and the
        ///     playhead, outside the first second and the moment after the jump.
        /// </summary>
        static double WorstGap(double speed, double drift)
        {
            const double step = 0.0005, buffer = 0.1, period = 0.01, frame = 1 / 60.0;
            var follower = new SoundFollower(Rate);
            var queue = new Queue<double>();
            var random = new Random(3);
            double playhead = 3, lastTick = 0, stampPlayhead = playhead, stamp = 0, nextTick = frame, nextRender = 0;
            double played = 0, seekAt = double.MaxValue, worst = 0;
            for (double now = 0; now < 24; now += step)
            {
                if (now >= nextTick)
                {
                    playhead += (now - lastTick) * speed;
                    lastTick = now;
                    if (seekAt == double.MaxValue && now >= 12)
                    {
                        playhead = 30;
                        seekAt = now;
                    }

                    stampPlayhead = playhead;
                    stamp = now;
                    nextTick = now + frame + (random.NextDouble() - 0.5) * 0.004;
                }

                if (now >= nextRender)
                {
                    double target = (stampPlayhead + (now - stamp) * speed) * Rate;
                    double advance = follower.Next(target, queue.Count * speed, speed);
                    double pos = follower.Position;
                    for (int i = (int)(buffer * Rate) - queue.Count; i > 0; i--)
                    {
                        queue.Enqueue(pos);
                        pos += advance;
                    }

                    follower.Position = pos;
                    nextRender = now + period;
                }

                played += step * Rate * (1 + drift);
                while (played >= 1 && queue.Count > 0)
                {
                    played--;
                    double heard = queue.Dequeue() / Rate, should = stampPlayhead + (now - stamp) * speed;
                    bool settled = now > 1 && (now < seekAt || now > seekAt + buffer + 2 * period);
                    if (settled) worst = Math.Max(worst, Math.Abs(heard - should));
                }
            }

            return worst;
        }

        [Theory]
        [InlineData(1, 0)]
        [InlineData(1, 0.001)]
        [InlineData(1, -0.001)]
        [InlineData(2, 0.0005)]
        [InlineData(0.5, -0.0005)]
        public void HeardSoundStaysWithThePlayheadThroughDriftAndASeek(double speed, double drift)
        {
            Assert.InRange(WorstGap(speed, drift), 0, 0.006);
        }

        [Fact]
        public void MeterIntegratesTheMagnitudeAndLetsThePeakFallAfterItsHold()
        {
            var meter = new LevelMeterModel();
            var sine = new SoundLevel(1, 0.5f, (float)Math.Sqrt(0.5), 0, 1000); // full scale left, quiet right
            for (int i = 0; i < 60; i++) meter.Update(sine, 1 / 30.0);
            Assert.Equal(-3.01, meter.Magnitude[0], 1);
            Assert.Equal(0, meter.Peak[0], 3);
            Assert.Equal(-6.02, meter.Peak[1], 1);
            Assert.Equal(LevelMeterModel.Floor, meter.Magnitude[1]);

            // silence: the peak falls 20 dB in 0.85 s, the held peak stays for 2 s, then follows
            for (int i = 0; i < 26; i++) meter.Update(default, 1 / 30.0);
            Assert.InRange(meter.Peak[0], -21, -19);
            Assert.Equal(0, meter.Held[0], 3);
            Assert.InRange(meter.Magnitude[0], -17, -14); // 300 ms integration: e^(-0.87 / 0.3) of the power
            for (int i = 0; i < 40; i++) meter.Update(default, 1 / 30.0);
            Assert.Equal(meter.Peak[0], meter.Held[0], 6);
            meter.Reset();
            Assert.Equal(LevelMeterModel.Floor, meter.Held[0]);
        }

        [Fact]
        public void ReaderInterpolatesAndIsSilentOutsideTheFile()
        {
            using var data = new ScratchData();
            string path = Path.Combine(data.Root, "ramp.wav");
            using (var w = new WavWriter(path, 1000, 2))
            {
                float[] ramp = new float[2 * 100];
                for (int i = 0; i < 100; i++) ramp[2 * i] = ramp[2 * i + 1] = i / 200f;
                w.Write(ramp);
            }

            using var wav = WavFile.Open(path);
            var reader = new SoundReader(wav);
            float[] out4 = new float[8];
            Assert.Equal(14, reader.Fill(10, 1, out4, 4));
            Assert.Equal(10 / 200f, out4[0], 3);
            Assert.Equal(13 / 200f, out4[6], 3);
            Assert.Equal(18, reader.Fill(10, 2, out4, 4));
            Assert.Equal(16 / 200f, out4[6], 3);
            reader.Fill(10.5, 1, out4, 1);
            Assert.Equal(10.5f / 200f, out4[0], 3);
            reader.Fill(-2, 1, out4, 4);
            Assert.Equal(new[] { 0f, 0f, 0f, 0f, 0f, 0f }, out4[..6]);
            Assert.Equal(1 / 200f, out4[6], 3);
        }
    }
}
