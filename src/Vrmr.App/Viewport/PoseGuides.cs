using System;
using VRMR.Render;

namespace VRMR.App.Viewport
{
    /// <summary>
    ///     Works out what the 3D view's guides show for the avatar in a <see cref="ViewScene" />: centre of mass, facing,
    ///     the feet, contacts, speed and the motion path. A take uses its clip's <see cref="ContactTrack" />; a live pose
    ///     detects contacts frame by frame with the same thresholds. Buffers are reused, so a frame allocates nothing.
    /// </summary>
    public sealed class PoseGuides
    {
        /// <summary>How long a contact's fill fades after the foot lifts, and how far the path reaches each way (s).</summary>
        public const double FadeSeconds = 0.1, PathSeconds = 2;

        /// <summary>Live contacts as Foot lock detects them: a sole within 4 cm of the floor, slower than 0.3 m/s.</summary>
        const float ContactHeight = 0.04f, ContactSpeed = 0.3f;

        /// <summary>A planted foot stays planted up to these multiples of the thresholds (hysteresis, as Foot lock).</summary>
        const float HoldHeight = 1.5f, HoldSpeed = 1.6f;

        /// <summary>Smoothing of live speeds (s), and the live path's sample spacing (s) and capacity.</summary>
        const double SpeedSmoothing = 0.05, TrailStep = 1 / 30.0;

        const int TrailCapacity = 128;

        /// <summary>How far before and after the playhead the ghosts stand (s).</summary>
        public const double GhostSeconds = 0.3;

        readonly Vec3[] _bones = new Vec3[HumanBones.Count];
        readonly LiveFoot[] _feet = new LiveFoot[2];
        readonly Vec3[] _trail = new Vec3[TrailCapacity];
        Quat[] _ghostRot = Array.Empty<Quat>();
        readonly double[] _trailTime = new double[TrailCapacity];
        Vec3 _lastHips;
        double _lastTime = double.NaN;
        float _speed;
        int _trailStart, _trailCount;

        /// <summary>
        ///     The pose's centre of mass, facing, and its feet with their height over the floor; false when the skeleton has
        ///     no hips or feet.
        /// </summary>
        public bool Measure(ViewScene scene, out ActorGuides guides)
        {
            guides = default;
            var p = scene.Profile;
            if (p == null || scene.NodePos.Length != p.Nodes.Count) return false;
            var rig = PoseRig.For(p);
            if (!rig.Exists[HumanBones.Hips] || !rig.Exists[LegIK.Foot[0]] || !rig.Exists[LegIK.Foot[1]]) return false;
            for (int b = 0; b < HumanBones.Count; b++)
                _bones[b] = rig.Exists[b] ? scene.NodePos[p.Human[b]] : Vec3.Zero;
            float scale = LegScale(p, rig);
            guides.Valid = true;
            guides.CenterOfMass = rig.CenterOfMass(_bones);
            guides.Facing = rig.Facing(scene.NodeRot[p.Human[HumanBones.Hips]]);
            guides.Speed = float.NaN;
            guides.Left = Foot(p, rig, 0, scale);
            guides.Right = Foot(p, rig, 1, scale);
            return true;
        }

        /// <summary>The pose's size against the avatar's rest pose, from the shin's length (FK keeps bone lengths).</summary>
        float LegScale(AvatarProfile p, PoseRig rig)
        {
            int shin = LegIK.LowerLeg[0], foot = LegIK.Foot[0];
            if (!rig.Exists[shin]) return 1;
            float rest = (p.HumanRestPos(foot) - p.HumanRestPos(shin)).Length;
            return rest > 1e-4f ? (_bones[foot] - _bones[shin]).Length / rest : 1;
        }

        FootGuide Foot(AvatarProfile p, PoseRig rig, int side, float scale)
        {
            int foot = LegIK.Foot[side], toes = LegIK.Toes[side];
            bool hasToes = rig.Exists[toes];
            var g = new FootGuide { Ankle = _bones[foot], Toe = hasToes ? _bones[toes] : _bones[foot] };
            // the sole's height: how far the ankle and toes are above where they sit in the rest pose
            g.Height = g.Ankle.y - p.HumanRestPos(foot).y * scale;
            if (hasToes) g.Height = Math.Min(g.Height, g.Toe.y - p.HumanRestPos(toes).y * scale);
            return g;
        }

        /// <summary>
        ///     Fills the scene's guides for clip frame f of a take. toView moves clip space into the view (a placement not
        ///     solved in yet). track has the clip's contacts, or is null while they are worked out.
        /// </summary>
        public void ShowTake(ViewScene scene, ViewOptions options, BakedClip clip, int f, Pose toView,
            ContactTrack track)
        {
            scene.ClearGuides();
            if (!options.AnyGuide || clip.BodySource == "none" || !Measure(scene, out var g)) return;
            int a = Math.Max(0, f - 2), b = Math.Min(clip.Frames - 1, f + 2);
            if (b > a && clip.Hips != null)
            {
                var d = clip.Hips[b] - clip.Hips[a];
                g.Speed = MathF.Sqrt(d.x * d.x + d.z * d.z) * clip.Fps / (b - a);
            }

            if (track != null)
            {
                track.Apply(0, f, toView, ref g.Left, FadeSeconds);
                track.Apply(1, f, toView, ref g.Right, FadeSeconds);
            }

            scene.Guides = g;
            if (options.Path) TakePath(scene, clip, f, toView, track);
            if (options.Ghosts) Ghosts(scene, clip, f, toView);
        }

        /// <summary>The avatar GhostSeconds before and after frame f, where the clip reaches.</summary>
        void Ghosts(ViewScene scene, BakedClip clip, int f, Pose toView)
        {
            int n = scene.NodePos.Length, away = Math.Max(1, (int)Math.Round(GhostSeconds * clip.Fps));
            if (_ghostRot.Length != n) _ghostRot = new Quat[n];
            for (int side = -1; side <= 1; side += 2)
            {
                int k = f + side * away;
                if (k < 0 || k >= clip.Frames || scene.GhostCount >= scene.GhostPos.Length) continue;
                var pos = scene.GhostPos[scene.GhostCount++];
                clip.EvaluateNodes(k, pos, _ghostRot);
                for (int i = 0; i < n; i++) pos[i] = toView.TransformPoint(pos[i]);
            }
        }

        /// <summary>The hips' path from PathSeconds before frame f to PathSeconds after it, sampled at about 30 Hz.</summary>
        static void TakePath(ViewScene scene, BakedClip clip, int f, Pose toView, ContactTrack track)
        {
            if (clip.Hips == null) return;
            int step = Math.Max(1, (int)Math.Round(clip.Fps / 30));
            int reach = (int)Math.Round(PathSeconds * clip.Fps);
            int first = f - Math.Min(f, reach) / step * step, last = Math.Min(clip.Frames - 1, f + reach);
            for (int k = first; k <= last; k += step) scene.Path.Add(toView.TransformPoint(clip.Hips[k]));
            scene.PathNow = (f - first) / step;
            scene.PathTick = Math.Max(1, (int)Math.Round(0.5 * clip.Fps / step));
            if (track == null) return;
            foreach (var c in track.Contacts)
            {
                float away = Math.Abs((c.A + c.B) * 0.5f - f);
                if (away > reach) continue;
                float yaw = c.Yaw * MathX.Deg2Rad;
                var heading = toView.rot * new Vec3(MathF.Sin(yaw), 0, MathF.Cos(yaw));
                scene.Footprints.Add(new Footprint
                {
                    Pos = toView.TransformPoint(c.Pin),
                    Yaw = MathF.Atan2(heading.x, heading.z) * MathX.Rad2Deg,
                    Right = c.Side == 1,
                    Alpha = 1 - away / reach
                });
            }
        }

        /// <summary>
        ///     Fills the scene's guides for a live pose at time now (s): contacts with Foot lock's thresholds frame by frame,
        ///     speed, and the last PathSeconds of path.
        /// </summary>
        public void ShowLive(ViewScene scene, ViewOptions options, double now)
        {
            scene.ClearGuides();
            if (!options.AnyGuide || options.Recording || !Measure(scene, out var g))
            {
                ForgetLive();
                return;
            }

            double dt = now - _lastTime;
            if (double.IsNaN(dt) || dt < 0 || dt > 0.5)
            {
                ForgetLive();
                dt = 0;
            }

            var hips = scene.NodePos[scene.Profile.Human[HumanBones.Hips]];
            if (dt > 0) _speed = Smooth(_speed, Ground(hips - _lastHips) / (float)dt, dt);
            _lastHips = hips;
            _lastTime = now;
            g.Speed = _speed;
            Track(ref _feet[0], ref g.Left, dt, now);
            Track(ref _feet[1], ref g.Right, dt, now);
            scene.Guides = g;
            if (options.Path) LivePath(scene, hips, now);
        }

        void ForgetLive()
        {
            _lastTime = double.NaN;
            _speed = 0;
            _feet[0] = _feet[1] = default;
            _trailCount = 0;
        }

        static float Ground(Vec3 v)
        {
            return MathF.Sqrt(v.x * v.x + v.z * v.z);
        }

        static float Smooth(float value, float sample, double dt)
        {
            return value + (sample - value) * (float)(1 - Math.Exp(-dt / SpeedSmoothing));
        }

        /// <summary>One live foot: planted while low and slow, with the hysteresis Foot lock uses.</summary>
        static void Track(ref LiveFoot state, ref FootGuide foot, double dt, double now)
        {
            if (state.Seen && dt > 0) state.Speed = Smooth(state.Speed, Ground(foot.Ankle - state.Last) / (float)dt, dt);
            state.Last = foot.Ankle;
            state.Seen = true;
            bool on = state.On
                ? foot.Height < ContactHeight * HoldHeight && state.Speed < ContactSpeed * HoldSpeed
                : foot.Height < ContactHeight && state.Speed < ContactSpeed;
            if (on && !state.On) state.Touchdown = foot.Ankle;
            if (!on && state.On) state.Lifted = now;
            state.On = on;
            if (on)
            {
                var d = foot.Ankle - state.Touchdown;
                foot.Contact = 1;
                foot.Slide = Ground(d);
                foot.SlideFrom = state.Touchdown;
            }
            else if (state.Lifted > 0)
                foot.Contact = MathX.Clamp01((float)(1 - (now - state.Lifted) / FadeSeconds));
        }

        void LivePath(ViewScene scene, Vec3 hips, double now)
        {
            int newest = (_trailStart + _trailCount - 1) % TrailCapacity;
            if (_trailCount == 0 || now - _trailTime[newest] >= TrailStep)
            {
                if (_trailCount == TrailCapacity)
                {
                    _trailStart = (_trailStart + 1) % TrailCapacity;
                    _trailCount--;
                }

                int at = (_trailStart + _trailCount) % TrailCapacity;
                _trail[at] = hips;
                _trailTime[at] = now;
                _trailCount++;
            }

            while (_trailCount > 1 && now - _trailTime[_trailStart] > PathSeconds)
            {
                _trailStart = (_trailStart + 1) % TrailCapacity;
                _trailCount--;
            }

            for (int i = 0; i < _trailCount; i++) scene.Path.Add(_trail[(_trailStart + i) % TrailCapacity]);
            scene.Path.Add(hips);
            scene.PathNow = scene.Path.Count - 1;
            scene.PathTick = (int)Math.Round(0.5 / TrailStep);
        }

        struct LiveFoot
        {
            public bool Seen, On;
            public Vec3 Last, Touchdown;
            public double Lifted;
            public float Speed;
        }
    }
}
