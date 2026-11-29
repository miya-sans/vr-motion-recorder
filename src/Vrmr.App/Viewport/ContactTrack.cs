using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;

namespace VRMR.App.Viewport
{
    /// <summary>A foot contact on the take's timeline, in source seconds.</summary>
    public readonly record struct ContactSpan(double Start, double End, bool Right, bool Slid);

    /// <summary>
    ///     The feet's contacts in a solved clip, found as the Foot lock cleanup finds them (<see cref="FootLock.Detect" />)
    ///     but without splitting a slow slide into small steps, so the view can show how far a planted foot slid. Worked out
    ///     once per clip in the background.
    /// </summary>
    public sealed class ContactTrack
    {
        /// <summary>A planted foot that moves this far along the floor (m) counts as sliding.</summary>
        public const float SlideWarning = 0.02f;

        /// <summary>How far a planted foot may creep before a contact is split into steps: only a real shuffle or pivot is.</summary>
        const float SplitRadius = 0.15f;

        static readonly ConditionalWeakTable<BakedClip, Job> Jobs = new();

        /// <summary>Clip-space ankle position per foot (0 left, 1 right) and frame.</summary>
        readonly Vec3[][] _ankle = new Vec3[2][];

        /// <summary>Per foot and frame: the index in <see cref="Contacts" /> of the contact holding it, or -1.</summary>
        readonly int[][] _contact = new int[2][];

        /// <summary>Per foot and frame: frames since its last contact ended (int.MaxValue before the first one).</summary>
        readonly int[][] _sinceEnd = new int[2][];

        ContactTrack(BakedClip clip)
        {
            Fps = clip.Fps;
            int n = clip.Frames;
            var rig = PoseRig.For(clip.Profile);
            var frames = PoseFrames.OfClip(rig, clip);
            Contacts = FootLock.Detect(frames, new FootLockOptions { Radius = SplitRadius });
            for (int s = 0; s < 2; s++)
            {
                _ankle[s] = new Vec3[n];
                _contact[s] = new int[n];
                _sinceEnd[s] = new int[n];
                Array.Fill(_contact[s], -1);
            }

            for (int f = 0; f < n; f++)
            {
                var pos = frames.Fk(f, out _);
                _ankle[0][f] = pos[LegIK.Foot[0]];
                _ankle[1][f] = pos[LegIK.Foot[1]];
            }

            var spans = new List<ContactSpan>();
            for (int i = 0; i < Contacts.Count; i++)
            {
                var c = Contacts[i];
                int a = Math.Max(0, c.A), b = Math.Min(n - 1, c.B);
                float slide = 0;
                for (int f = a; f <= b; f++)
                {
                    _contact[c.Side][f] = i;
                    slide = Math.Max(slide, Ground(_ankle[c.Side][f] - _ankle[c.Side][a]));
                }

                AddSpans(spans, clip, a, b, c.Side == 1, slide >= SlideWarning);
            }

            Spans = spans;
            for (int s = 0; s < 2; s++)
            {
                int since = int.MaxValue;
                for (int f = 0; f < n; f++)
                {
                    if (_contact[s][f] >= 0) since = 0;
                    else if (since != int.MaxValue) since++;
                    _sinceEnd[s][f] = since;
                }
            }
        }

        /// <summary>Every contact of both feet.</summary>
        public List<FootContact> Contacts { get; }

        /// <summary>The contacts on the take's timeline (split where the clip skips a cut).</summary>
        public IReadOnlyList<ContactSpan> Spans { get; }

        public float Fps { get; }

        static float Ground(Vec3 v)
        {
            return MathF.Sqrt(v.x * v.x + v.z * v.z);
        }

        /// <summary>Clip frames a to b as source-time spans, split where the clip jumps over a cut.</summary>
        static void AddSpans(List<ContactSpan> spans, BakedClip clip, int a, int b, bool right, bool slid)
        {
            double Time(int f)
            {
                return clip.SourceTime != null && f < clip.SourceTime.Length ? clip.SourceTime[f] : f / (double)clip.Fps;
            }

            double gap = 2.5 / clip.Fps;
            int start = a;
            for (int f = a + 1; f <= b + 1; f++)
            {
                if (f <= b && Time(f) - Time(f - 1) <= gap) continue;
                spans.Add(new ContactSpan(Time(start), Time(f - 1) + 1 / (double)clip.Fps, right, slid));
                start = f;
            }
        }

        /// <summary>
        ///     The clip's track when it is ready; otherwise starts working it out (once per clip) and returns null. Each
        ///     distinct ready callback is called once, on a worker thread, when the track is ready.
        /// </summary>
        public static ContactTrack For(BakedClip clip, Action ready)
        {
            if (clip?.Profile == null || clip.Frames < 3 || clip.Hips == null || clip.Rot == null) return null;
            if (!Jobs.TryGetValue(clip, out var job))
            {
                job = new Job();
                Jobs.AddOrUpdate(clip, job);
                job.Start(clip);
            }

            lock (job)
            {
                if (job.Done) return job.Track;
                if (ready != null && !job.Waiting.Contains(ready)) job.Waiting.Add(ready);
                return null;
            }
        }

        /// <summary>
        ///     Sets a foot's contact and slide at clip frame f. toView moves clip space into the view (a placement not solved
        ///     in yet); the foot's ankle is already in view space.
        /// </summary>
        public void Apply(int side, int f, Pose toView, ref Render.FootGuide foot, double fadeSeconds)
        {
            if (f < 0 || f >= _contact[side].Length) return;
            int i = _contact[side][f];
            if (i < 0)
            {
                int since = _sinceEnd[side][f];
                float fade = Math.Max(1f, (float)(fadeSeconds * Fps));
                foot.Contact = since == int.MaxValue ? 0 : MathX.Clamp01(1 - since / fade);
                return;
            }

            var d = _ankle[side][f] - _ankle[side][Contacts[i].A];
            d = new Vec3(d.x, 0, d.z);
            foot.Contact = 1;
            foot.Slide = d.Length;
            foot.SlideFrom = foot.Ankle - toView.rot * d;
        }

        /// <summary>The background work for one clip and who waits for it.</summary>
        sealed class Job
        {
            public readonly List<Action> Waiting = new();
            public bool Done;
            public ContactTrack Track;

            public void Start(BakedClip clip)
            {
                Task.Run(() =>
                {
                    ContactTrack track = null;
                    try { track = new ContactTrack(clip); }
                    catch (Exception ex) { AppLog.Warn("Foot contacts for the 3D view: " + ex.Message); }

                    Action[] waiting;
                    lock (this)
                    {
                        Track = track;
                        Done = true;
                        waiting = Waiting.ToArray();
                        Waiting.Clear();
                    }

                    foreach (var ready in waiting) ready();
                });
            }
        }
    }
}
