using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Xunit;

namespace VRMR.Tests
{
    /// <summary>Pauses between dances found in the raw tracking, the parts between them, and parts in the take file.</summary>
    public class MotionPausesTests
    {
        /// <summary>
        ///     A headset, two controllers and a hips tracker: standing still, dancing, still, dancing, still, a short wave,
        ///     still. Seconds of each stretch, in order.
        /// </summary>
        public static Recording DanceSession(params (double seconds, bool dancing)[] script)
        {
            var rec = new Recording { Name = "Session" };
            var devices = new[]
            {
                rec.AddStream(StreamKind.OpenVRDevice, "hmd", Info("S-HMD", 1)),
                rec.AddStream(StreamKind.OpenVRDevice, "left", Info("S-L", 2)),
                rec.AddStream(StreamKind.OpenVRDevice, "right", Info("S-R", 2)),
                rec.AddStream(StreamKind.OpenVRDevice, "hips", Info("S-HIPS", 3))
            };
            var home = new[] { new Vec3(0, 1.6f, 0), new Vec3(-0.3f, 1f, 0.2f), new Vec3(0.3f, 1f, 0.2f), new Vec3(0, 0.95f, 0) };
            double start = 0;
            foreach (var (seconds, dancing) in script)
            {
                for (int i = 0; i < (int)(seconds * 90); i++)
                {
                    double t = start + i / 90.0;
                    for (int d = 0; d < devices.Length; d++)
                    {
                        // dancing: everything swings by tens of centimetres; still: a centimetre of sway
                        float a = dancing ? (d == 0 || d == 3 ? 0.12f : 0.35f) : 0.01f;
                        double f = dancing ? 1.6 : 0.2;
                        var offset = new Vec3((float)Math.Sin(t * f * 2 * Math.PI + d) * a,
                            (float)Math.Cos(t * f * 2 * Math.PI + d) * a * 0.5f, 0);
                        devices[d].Add(t, home[d] + offset, Quat.Identity);
                    }
                }

                start += seconds;
            }

            rec.RecomputeDuration();
            return rec;
        }

        static Dictionary<string, object> Info(string serial, int deviceClass)
        {
            return new Dictionary<string, object> { ["serial"] = serial, ["class"] = deviceClass };
        }

        static Recording Standard()
        {
            return DanceSession((10, false), (30, true), (6, false), (34, true), (5, false), (5, true), (10, false));
        }

        [Fact]
        public void TheDancesBetweenPausesAreTheParts()
        {
            var rec = Standard();
            float[] a = MotionPauses.Activity(rec);
            Assert.True(a[(int)(25 / MotionPauses.Step)] > 0.5f, "dancing reads as motion");
            Assert.True(a[(int)(5 / MotionPauses.Step)] < 0.05f, "standing reads as still");

            var parts = MotionPauses.Parts(rec, new MotionPauses.Options());
            Assert.Equal(2, parts.Count); // the 5 s wave is too short to be a part
            Assert.InRange(parts[0][0], 8, 10);
            Assert.InRange(parts[0][1], 40, 42);
            Assert.InRange(parts[1][0], 44, 46);
            Assert.InRange(parts[1][1], 80, 82);
        }

        [Fact]
        public void APauseShorterThanTheSettingKeepsTheDanceWhole()
        {
            var rec = DanceSession((5, false), (30, true), (2.5, false), (30, true), (5, false));
            Assert.Single(MotionPauses.Parts(rec, new MotionPauses.Options { MinPause = 3 }));
            Assert.Equal(2, MotionPauses.Parts(rec, new MotionPauses.Options { MinPause = 0.5 }).Count);
        }

        [Fact]
        public void NothingTrackedCountsAsStill()
        {
            var rec = DanceSession((30, true), (30, true));
            foreach (var s in rec.Streams)
                for (int i = s.Count - 1; i >= 0; i--)
                    if (s.T[i] > 28 && s.T[i] < 34)
                    {
                        s.T.RemoveAt(i);
                        s.P.RemoveAt(i);
                        s.R.RemoveAt(i);
                    }

            float[] a = MotionPauses.Activity(rec);
            Assert.True(float.IsNaN(a[(int)(31 / MotionPauses.Step)]));
            Assert.Equal(2, MotionPauses.Parts(rec, new MotionPauses.Options()).Count);
        }

        [Fact]
        public void PartsStayInsideTheTrimsAndCountOnlyWhatIsKept()
        {
            var rec = Standard();
            rec.Edits.TrimIn = 20;
            var parts = MotionPauses.Parts(rec, new MotionPauses.Options());
            Assert.Equal(20, parts[0][0], 6);

            // a cut leaves the second dance shorter than a part may be
            rec.Edits.TrimIn = 0;
            rec.Edits.Cuts.Add(new[] { 50.0, 75.0 });
            parts = MotionPauses.Parts(rec, new MotionPauses.Options());
            Assert.Single(parts);
        }

        [Fact]
        public void PartsAreSavedInTheTakeAndListedInItsSummary()
        {
            using var dir = new TempDir();
            var rec = Standard();
            rec.Edits.FaceOffset = 0.25;
            var edits = rec.Edits.Clone();
            edits.TrimIn = 9;
            edits.TrimOut = 41;
            rec.Parts = new List<TakePart> { new() { Id = "a1", Name = "First dance", Notes = "nice", Edits = edits } };
            string path = Path.Combine(dir.Path, "session.vrmr");
            RecordingIO.Save(rec, path);

            var back = RecordingIO.Load(path);
            var part = Assert.Single(back.Parts);
            Assert.Equal("First dance", part.Name);
            Assert.Equal("nice", part.Notes);
            Assert.Equal(9, part.Edits.TrimIn, 6);
            Assert.Equal(0.25, part.Edits.FaceOffset, 6);
            Assert.Equal(0, back.Edits.TrimIn, 6);

            var summary = RecordingIO.ReadSummary(path);
            var listed = Assert.Single(summary.Parts);
            Assert.Equal("a1", listed.Id);
            Assert.Equal(9, listed.Start, 6);
            Assert.Equal(41, listed.End, 6);
            Assert.Equal(32, listed.Duration, 3);
        }

        [Fact]
        public void SplitsMadeWhileRecordingBecomeParts()
        {
            var edits = new EditList { FaceOffset = 0.1 };
            var parts = TakePart.SplitAt(edits, new[] { 40.0, 10.0, 10.5, 99.6 }, 100, "Rec");
            Assert.Equal(new[] { "Rec Part 1", "Rec Part 2", "Rec Part 3" }, parts.Select(p => p.Name).ToArray());
            Assert.Equal(new[] { 0.0, 10.0, 40.0 }, parts.Select(p => p.Start).ToArray()); // 10.5 and 99.6 are too close
            Assert.Equal(new[] { 10.0, 40.0, 100.0 }, parts.Select(p => p.End(100)).ToArray());
            Assert.All(parts, p => Assert.Equal(0.1, p.Edits.FaceOffset, 6));
            Assert.Empty(TakePart.SplitAt(edits, new[] { 0.5 }, 100, "Rec")); // never one part
        }

        [Fact]
        public void BeingOffTheGroundForMinutesIsNoJump()
        {
            var rec = DanceSession((60, false));
            var grounded = rec.GetOrAddParam("Grounded", ParamType.Bool);
            grounded.Add(0, 1);
            grounded.Add(10, 0); // VRChat says "in the air" and never sends Grounded again
            var vy = rec.GetOrAddParam("VelocityY", ParamType.Float);
            vy.Add(10, 2.5f);
            vy.Add(10.2f, -1f);
            vy.Add(10.4f, 0);
            var jump = Assert.Single(VrcJumps.Detect(rec, null).Jumps);
            Assert.InRange(jump.Start, 9.8, 10);
            Assert.InRange(jump.End, 10.4, 10.6); // where VelocityY came to rest, not the end of the take

            grounded.Add(20, 1);
            grounded.Add(30, 0); // and without VelocityY
            rec.Params.Remove(vy);
            rec.ParamByName.Remove("VelocityY");
            var last = VrcJumps.Detect(rec, null).Jumps.Last();
            Assert.InRange(last.End, 30 + VrcJumps.MaxAir, 30 + VrcJumps.MaxAir + 0.2);
        }

        [Fact]
        public void APartViewEditsItsPartAndLeavesTheWholeTakeAlone()
        {
            var rec = Standard();
            var edits = rec.Edits.Clone();
            edits.TrimIn = 9;
            rec.Parts = new List<TakePart> { new() { Id = "a1", Name = "First", Edits = edits } };
            Assert.Null(rec.PartView("missing"));

            var view = rec.PartView("a1");
            Assert.Same(rec, view.Whole);
            Assert.Same(rec.Streams, view.Streams);
            Assert.Equal("First", view.Name);
            view.Name = "Renamed";
            view.Edits = view.Edits.Clone();
            view.Edits.TrimOut = 30;

            var file = view.ForFile();
            Assert.Null(file.Whole);
            Assert.Equal("Session", file.Name);
            Assert.Equal(-1, file.Edits.TrimOut);
            Assert.Equal("Renamed", file.Parts[0].Name);
            Assert.Equal(30, file.Parts[0].Edits.TrimOut, 6);
            Assert.Equal("First", rec.Parts[0].Name); // the whole take's own list is untouched until it is opened again
        }
    }
}
