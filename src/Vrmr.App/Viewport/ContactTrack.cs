using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;

namespace VRMR.App.Viewport
{
    /// <summary>
    ///     The feet's contacts in a solved clip, found as the Foot lock cleanup finds them (<see cref="FootLock.Detect" />)
    ///     but without splitting a slow slide into small steps, so the view can show how far a planted foot slid. Worked out
    ///     once per clip in the background.
    /// </summary>
    public sealed class ContactTrack
    {
        /// <summary>How far a planted foot may creep before a contact is split into steps: only a real shuffle or pivot is.</summary>
        const float SplitRadius = 0.15f;

        static readonly ConditionalWeakTable<BakedClip, Task<ContactTrack>> Jobs = new();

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

            for (int i = 0; i < Contacts.Count; i++)
            {
                var c = Contacts[i];
                for (int f = Math.Max(0, c.A); f <= Math.Min(n - 1, c.B); f++) _contact[c.Side][f] = i;
            }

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

        public float Fps { get; }

        /// <summary>
        ///     The clip's track when it is ready; otherwise starts working it out (once per clip) and returns null. ready is
        ///     called on a worker thread when the first request for the clip finishes.
        /// </summary>
        public static ContactTrack For(BakedClip clip, Action ready)
        {
            if (clip?.Profile == null || clip.Frames < 3 || clip.Hips == null || clip.Rot == null) return null;
            if (!Jobs.TryGetValue(clip, out var job))
            {
                job = Start(clip, ready);
                Jobs.AddOrUpdate(clip, job);
            }

            return job.IsCompletedSuccessfully ? job.Result : null;
        }

        static Task<ContactTrack> Start(BakedClip clip, Action ready)
        {
            var job = Task.Run(() =>
            {
                try { return new ContactTrack(clip); }
                catch (Exception ex)
                {
                    AppLog.Warn("Foot contacts for the 3D view: " + ex.Message);
                    return null;
                }
            });
            if (ready != null) job.ContinueWith(_ => ready(), TaskScheduler.Default);
            return job;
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
    }
}
