using System;
using System.Collections.Generic;
using System.Linq;

namespace VRMR
{
    /// <summary>
    ///     Finds the pauses in a take, the stretches where the body hardly moves (standing or sitting around between
    ///     dances), and the parts between them. It reads the raw tracking, so no solve is needed: the SteamVR devices,
    ///     else VRChat's head and wrist poses, else the limbs of VRChat's own IK. Moving with the thumbstick does not count
    ///     as motion: devices are tracked in the play space.
    /// </summary>
    public static class MotionPauses
    {
        /// <summary>Seconds per activity value.</summary>
        public const double Step = 0.1;

        /// <summary>How far an IK bone's rotation counts as moving a point (m per radian).</summary>
        const float BoneReach = 0.3f;

        const double MaxGap = 0.3;

        /// <summary>Faster than this between two steps is a tracking glitch or a playspace jump (m/s).</summary>
        const float MaxSpeed = 6f;

        static readonly int[] HumrBones =
        {
            HumanBones.Head, HumanBones.LeftLowerArm, HumanBones.RightLowerArm, HumanBones.LeftHand,
            HumanBones.RightHand, HumanBones.LeftLowerLeg, HumanBones.RightLowerLeg, HumanBones.LeftFoot,
            HumanBones.RightFoot
        };

        public sealed class Options
        {
            /// <summary>Shorter stretches of motion are dropped: walking to a spot, a gesture (s).</summary>
            public double MinPart = 20;

            /// <summary>Shortest stretch of stillness that separates two parts (s).</summary>
            public double MinPause = 3;

            /// <summary>Stillness kept before and after each part (s).</summary>
            public double Pad = 1;

            /// <summary>The activity is averaged over this window (s).</summary>
            public double Smooth = 1.5;

            /// <summary>Below this mean speed of the tracked points the body is still (m/s).</summary>
            public double StillSpeed = 0.12;
        }

        /// <summary>
        ///     How much the body moves, per <see cref="Step" /> from the take's start: the weighted mean speed of the tracked
        ///     points in m/s, NaN where nothing was tracked. Controllers count half: hands move while talking, too.
        /// </summary>
        public static float[] Activity(Recording rec)
        {
            int n = (int)(rec.Duration / Step) + 1;
            double[] sum = new double[n];
            double[] weight = new double[n];
            var devices = rec.Devices.Where(d => d.Count > 2 && d.DeviceClass is >= 1 and <= 3).ToList();
            if (devices.Count > 0)
                foreach (var d in devices)
                    AddPoints(d, d.DeviceClass == 2 ? 0.5 : 1, sum, weight);
            else
            {
                var vrc = new[] { StreamKind.VrcHead, StreamKind.VrcLeftWrist, StreamKind.VrcRightWrist }
                    .Select(k => rec.Stream(k)).Where(s => s != null && s.Count > 2).ToList();
                if (vrc.Count > 0)
                    foreach (var s in vrc)
                        AddPoints(s, s.Kind == StreamKind.VrcHead ? 1 : 0.5, sum, weight);
                else if (rec.HasHumr) AddHumr(rec.Humr, sum, weight);
            }

            float[] a = new float[n];
            for (int k = 0; k < n; k++) a[k] = weight[k] > 0 ? (float)(sum[k] / weight[k]) : float.NaN;
            return a;
        }

        /// <summary>The speed of one tracked point between step boundaries.</summary>
        static void AddPoints(PoseStream s, double w, double[] sum, double[] weight)
        {
            int n = sum.Length, j = 0;
            var prev = Vec3.Zero;
            bool havePrev = false;
            for (int k = 0; k <= n; k++)
            {
                double t = k * Step;
                while (j + 1 < s.Count && s.T[j + 1] <= t) j++;
                bool ok = PositionAt(s, j, t, out var p);
                if (ok && havePrev && k > 0)
                {
                    float speed = Math.Min(MaxSpeed, (float)(Vec3.Distance(p, prev) / Step));
                    sum[k - 1] += w * speed;
                    weight[k - 1] += w;
                }

                prev = p;
                havePrev = ok;
            }
        }

        static bool PositionAt(PoseStream s, int j, double t, out Vec3 p)
        {
            p = Vec3.Zero;
            if (s.Count == 0 || t < s.T[0] - MaxGap) return false;
            if (j + 1 >= s.Count || t < s.T[j])
            {
                p = s.P[j];
                return Math.Abs(t - s.T[j]) <= MaxGap;
            }

            double t0 = s.T[j], t1 = s.T[j + 1];
            if (t1 - t0 > MaxGap) return false;
            p = Vec3.Lerp(s.P[j], s.P[j + 1], (float)((t - t0) / (t1 - t0)));
            return true;
        }

        /// <summary>VRChat's own IK: the limbs' turn against the hips, and the hips going up and down.</summary>
        static void AddHumr(HumrStream h, double[] sum, double[] weight)
        {
            int n = sum.Length, j = 0;
            var prev = new Quat[HumrBones.Length];
            var now = new Quat[HumrBones.Length];
            float prevY = 0;
            bool havePrev = false;
            for (int k = 0; k <= n; k++)
            {
                double t = k * Step;
                while (j + 1 < h.Count && h.T[j + 1] <= t) j++;
                bool ok = h.Count > 0 && Math.Abs(h.T[j] - t) <= MaxGap;
                if (ok)
                {
                    var rot = h.Rot[j];
                    var hips = rot[HumanBones.Hips].Conjugate;
                    for (int b = 0; b < HumrBones.Length; b++) now[b] = hips * rot[HumrBones[b]];
                    float y = h.Hips[j].y;
                    if (havePrev && k > 0)
                    {
                        double s = Math.Abs(y - prevY);
                        for (int b = 0; b < HumrBones.Length; b++)
                            s += Quat.Angle(prev[b], now[b]) * Math.PI / 180 * BoneReach;
                        sum[k - 1] += Math.Min(MaxSpeed, s / (HumrBones.Length + 1) / Step);
                        weight[k - 1] += 1;
                    }

                    (prev, now) = (now, prev);
                    prevY = y;
                }

                havePrev = ok;
            }
        }

        /// <summary>The activity averaged over a centred window of <paramref name="seconds" />; NaN where nothing was tracked.</summary>
        public static float[] Smoothed(float[] a, double seconds)
        {
            int half = Math.Max(0, (int)Math.Round(seconds / Step / 2));
            float[] res = new float[a.Length];
            double sum = 0;
            int count = 0;
            for (int k = -half; k < a.Length + half; k++)
            {
                int add = k + half, drop = k - half - 1;
                if (add < a.Length && !float.IsNaN(a[add]))
                {
                    sum += a[add];
                    count++;
                }

                if (drop >= 0 && !float.IsNaN(a[drop]))
                {
                    sum -= a[drop];
                    count--;
                }

                if (k >= 0 && k < a.Length) res[k] = count > 0 ? (float)(sum / count) : float.NaN;
            }

            return res;
        }

        /// <summary>The stretches of stillness of at least <see cref="Options.MinPause" />, in source seconds.</summary>
        public static List<double[]> Pauses(float[] activity, Options o)
        {
            float[] smooth = Smoothed(activity, o.Smooth);
            var res = new List<double[]>();
            int start = -1;
            for (int k = 0; k <= smooth.Length; k++)
            {
                bool still = k < smooth.Length && !(smooth[k] >= o.StillSpeed); // nothing tracked counts as still
                if (still && start < 0) start = k;
                else if (!still && start >= 0)
                {
                    if ((k - start) * Step >= o.MinPause) res.Add(new[] { start * Step, k * Step });
                    start = -1;
                }
            }

            return res;
        }

        /// <summary>
        ///     The parts of the take between its pauses, inside its trims, as source-second ranges. Each keeps up to
        ///     <see cref="Options.Pad" /> of the stillness around it; parts shorter than <see cref="Options.MinPart" />
        ///     after the take's cuts are left out.
        /// </summary>
        public static List<double[]> Parts(Recording rec, Options o)
        {
            return Parts(rec.Edits, rec.Duration, Pauses(Activity(rec), o), o);
        }

        public static List<double[]> Parts(EditList edits, double duration, List<double[]> pauses, Options o)
        {
            var res = new List<double[]>();
            var segs = edits.Segments(duration);
            if (segs.Count == 0) return res;
            double lo = segs[0][0], hi = segs[segs.Count - 1][1];
            double from = lo;
            foreach (double[] pause in pauses.Where(p => p[1] > lo && p[0] < hi).Append(new[] { hi, hi }))
            {
                double a = Math.Max(lo, from), b = Math.Min(hi, pause[0]);
                if (b > a)
                {
                    double before = Math.Min(o.Pad, (a - PauseStart(pauses, a)) / 2);
                    double after = Math.Min(o.Pad, (pause[1] - pause[0]) / 2);
                    double pa = Math.Max(lo, a - before), pb = Math.Min(hi, b + after);
                    if (KeptLength(segs, pa, pb) >= o.MinPart) res.Add(new[] { pa, pb });
                }

                from = pause[1];
            }

            return res;
        }

        /// <summary>Where the pause that ends at <paramref name="end" /> starts (or <paramref name="end" /> itself).</summary>
        static double PauseStart(List<double[]> pauses, double end)
        {
            foreach (double[] p in pauses)
                if (Math.Abs(p[1] - end) < 1e-9)
                    return p[0];
            return end;
        }

        static double KeptLength(List<double[]> segs, double a, double b)
        {
            return segs.Sum(s => Math.Max(0, Math.Min(b, s[1]) - Math.Max(a, s[0])));
        }
    }
}
