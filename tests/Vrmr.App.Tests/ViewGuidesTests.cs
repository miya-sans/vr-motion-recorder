using System;
using System.Threading.Tasks;
using VRMR.App.Viewport;
using VRMR.Render;
using Xunit;

namespace VRMR.App.Tests
{
    /// <summary>What the 3D view's guides show: centre of mass, facing, the feet, contacts and the motion path.</summary>
    public class ViewGuidesTests
    {
        static ViewScene Rest(AvatarProfile p, Vec3 offset = default, float yaw = 0, float scale = 1)
        {
            var scene = new ViewScene();
            scene.SetProfile(p);
            Place(scene, offset, yaw, scale);
            return scene;
        }

        static void Place(ViewScene scene, Vec3 offset, float yaw = 0, float scale = 1)
        {
            var p = scene.Profile;
            var turn = Quat.YawRotation(yaw);
            for (int i = 0; i < p.Nodes.Count; i++)
            {
                scene.NodePos[i] = turn * (p.RestWorldPos[i] * scale) + offset;
                scene.NodeRot[i] = turn * p.RestWorldRot[i];
            }
        }

        /// <summary>The avatar stands for 1 s, jumps 20 cm for 0.5 s and stands again, at 60 fps.</summary>
        static BakedClip StandJumpStand(AvatarProfile p)
        {
            const int n = 150;
            var clip = new BakedClip
            {
                Profile = p,
                Frames = n,
                Fps = 60,
                BodySource = "ik",
                BoneExists = p.HumanExists,
                Hips = new Vec3[n],
                Rot = new Quat[n][]
            };
            var hips = p.HumanRestPos(HumanBones.Hips);
            for (int f = 0; f < n; f++)
            {
                clip.Hips[f] = hips + (f >= 60 && f < 90 ? new Vec3(0, 0.2f, 0) : Vec3.Zero);
                clip.Rot[f] = new Quat[HumanBones.Count];
                for (int b = 0; b < HumanBones.Count; b++) clip.Rot[f][b] = p.HumanRestRot(b);
            }

            return clip;
        }

        [Fact]
        public void TheRestPoseStandsOnTheFloorWithItsCentreOfMassOverTheHips()
        {
            var p = Mannequin.Profile();
            Assert.True(new PoseGuides().Measure(Rest(p), out var g));
            var hips = p.HumanRestPos(HumanBones.Hips);
            Assert.True(g.Valid);
            Assert.InRange(g.CenterOfMass.y, hips.y - 0.15f, hips.y + 0.15f);
            Assert.InRange(g.CenterOfMass.x, hips.x - 0.03f, hips.x + 0.03f);
            Assert.InRange(g.CenterOfMass.z, hips.z - 0.05f, hips.z + 0.05f);
            Assert.InRange(g.Facing, -0.5f, 0.5f);
            Assert.InRange(g.Left.Height, -0.001f, 0.001f);
            Assert.InRange(g.Right.Height, -0.001f, 0.001f);
            Assert.True(float.IsNaN(g.Speed));
        }

        [Fact]
        public void TurningLiftingAndScalingThePoseMovesTheGuides()
        {
            var p = Mannequin.Profile();
            var guides = new PoseGuides();
            Assert.True(guides.Measure(Rest(p, new Vec3(0, 0.1f, 0), 90), out var g));
            Assert.InRange(g.Facing, 89.5f, 90.5f);
            Assert.InRange(g.Left.Height, 0.099f, 0.101f);

            // a bigger avatar still stands on the floor: the feet's rest height grows with it
            Assert.True(guides.Measure(Rest(p, default, 0, 1.3f), out g));
            Assert.InRange(g.Right.Height, -0.001f, 0.001f);

            var none = new ViewScene();
            Assert.False(guides.Measure(none, out g));
            Assert.False(g.Valid);
        }

        [Fact]
        public void ALiveFootIsPlantedWhileLowAndStillShowsItsSlideAndFadesWhenLifted()
        {
            var p = Mannequin.Profile();
            var scene = Rest(p);
            var guides = new PoseGuides();
            var options = new ViewOptions { Contacts = true, Path = true };
            double t = 0;
            for (int i = 0; i < 10; i++, t += 1 / 60.0) guides.ShowLive(scene, options, t);
            Assert.Equal(1, scene.Guides.Left.Contact);
            Assert.Equal(1, scene.Guides.Right.Contact);
            Assert.Equal(0, scene.Guides.Left.Slide, 4);

            // creeping 1.5 cm sideways over half a second is still planted; the slide shows
            for (int i = 1; i <= 30; i++, t += 1 / 60.0)
            {
                Place(scene, new Vec3(0.0005f * i, 0, 0));
                guides.ShowLive(scene, options, t);
            }

            Assert.Equal(1, scene.Guides.Left.Contact);
            Assert.InRange(scene.Guides.Left.Slide, 0.014f, 0.016f);
            Assert.NotEmpty(scene.Path);
            Assert.Equal(scene.Path.Count - 1, scene.PathNow);

            // lifted 10 cm: no longer planted, and the fill is gone a tenth of a second later
            Place(scene, new Vec3(0.015f, 0.1f, 0));
            guides.ShowLive(scene, options, t);
            t += 0.05;
            guides.ShowLive(scene, options, t);
            Assert.InRange(scene.Guides.Left.Contact, 0.4f, 0.6f);
            Assert.Equal(0, scene.Guides.Left.Slide);
            t += 0.1;
            guides.ShowLive(scene, options, t);
            Assert.Equal(0, scene.Guides.Left.Contact);

            // while recording the view shows no guides
            guides.ShowLive(scene, new ViewOptions { Contacts = true, Recording = true }, t + 0.02);
            Assert.False(scene.Guides.Valid);
        }

        [Fact]
        public async Task AContactTrackFollowsTheFeetOfATake()
        {
            var p = Mannequin.Profile();
            var clip = StandJumpStand(p);
            var ready = new TaskCompletionSource();
            var track = ContactTrack.For(clip, () => ready.TrySetResult());
            if (track == null) await ready.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
            track = ContactTrack.For(clip, null);
            Assert.NotNull(track);

            var foot = new FootGuide();
            track.Apply(0, 30, Pose.Identity, ref foot, PoseGuides.FadeSeconds);
            Assert.Equal(1, foot.Contact);
            Assert.Equal(0, foot.Slide, 4);
            foot = default;
            track.Apply(0, 80, Pose.Identity, ref foot, PoseGuides.FadeSeconds);
            Assert.Equal(0, foot.Contact);
            foot = default;
            track.Apply(1, 120, Pose.Identity, ref foot, PoseGuides.FadeSeconds);
            Assert.Equal(1, foot.Contact);
            // on the timeline: each foot stands before and after the jump, without sliding
            Assert.Equal(4, track.Spans.Count);
            Assert.Contains(track.Spans, c => !c.Right && c.Start < 0.05 && c.End > 0.9 && c.End < 1.05 && !c.Slid);
            Assert.Contains(track.Spans, c => c.Right && c.Start > 1.45 && c.End > 2.45);

            var scene = new ViewScene();
            scene.SetProfile(p);
            clip.EvaluateNodes(30, scene.NodePos, scene.NodeRot);
            new PoseGuides().ShowTake(scene, new ViewOptions { Contacts = true, Path = true, Ghosts = true }, clip,
                30, Pose.Identity, track);
            Assert.True(scene.Guides.Valid);
            Assert.Equal(1, scene.Guides.Left.Contact);
            Assert.Equal(0, scene.Guides.Speed, 3);
            // two seconds of path at 30 Hz before the playhead, clipped at the start of the take
            Assert.Equal(15, scene.PathNow);
            Assert.Equal(15, scene.PathTick);
            Assert.NotEmpty(scene.Footprints);
            // ghosts 0.3 s (18 frames) before and after: the jump starts at frame 60, so both stand
            Assert.Equal(2, scene.GhostCount);
            Assert.Equal(scene.NodePos[p.Human[HumanBones.Hips]], scene.GhostPos[0][p.Human[HumanBones.Hips]]);

            new PoseGuides().ShowTake(scene, new ViewOptions(), clip, 30, Pose.Identity, track);
            Assert.False(scene.Guides.Valid);
            Assert.Empty(scene.Path);
        }
    }
}
