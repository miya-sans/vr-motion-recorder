using System;
using System.Numerics;
using VRMR.Render.Gl;
using Xunit;

namespace VRMR.Render.Tests
{
    /// <summary>The parts of the 3D view that are plain arithmetic: pacing, the camera, hit tests, the gizmo, mesh packing.</summary>
    public class RenderLogicTests
    {
        static int Ticks(double displayHz, double cap, double seconds)
        {
            var pacer = new FramePacer();
            int ticks = 0;
            for (int i = 0; i < (int)(displayHz * seconds); i++)
                if (pacer.Tick(i / displayHz, cap, out _))
                    ticks++;
            return ticks;
        }

        [Fact]
        public void ThePacerTicksEveryDisplayFrameAtTheDisplayRate()
        {
            Assert.Equal(600, Ticks(60, 60, 10));
        }

        [Theory]
        [InlineData(60, 15)]
        [InlineData(60, 4)]
        [InlineData(144, 60)]
        [InlineData(144, 15)]
        public void ThePacerHoldsACapBelowTheDisplayRate(double displayHz, double cap)
        {
            int ticks = Ticks(displayHz, cap, 10);
            Assert.InRange(ticks, cap * 10 * 0.9, cap * 10 * 1.1);
        }

        [Theory]
        [InlineData(0.008, 0.022, 60)]
        [InlineData(0.008, 0.022, 30)]
        [InlineData(0.004, 0.010, 60)]
        public void ThePacerHoldsTheCapWhenCallbacksComeInUnevenPairs(double shortGap, double longGap, double cap)
        {
            var pacer = new FramePacer();
            int ticks = 0;
            double now = 0;
            for (int i = 0; now < 10; i++)
            {
                if (pacer.Tick(now, cap, out _)) ticks++;
                now += i % 2 == 0 ? shortGap : longGap;
            }

            Assert.InRange(ticks, cap * 10 * 0.9, cap * 10 * 1.05);
        }

        [Fact]
        public void ThePacerDoesNotCatchUpAfterAHitch()
        {
            var pacer = new FramePacer();
            double now = 0;
            for (int i = 0; i < 144; i++, now += 1 / 144.0) pacer.Tick(now, 30, out _);
            now += 0.5;
            int ticks = 0;
            for (int i = 0; i < 144; i++, now += 1 / 144.0)
                if (pacer.Tick(now, 30, out _))
                    ticks++;
            Assert.InRange(ticks, 29, 32);
        }

        [Fact]
        public void ThePacerReportsTheTimeSinceTheLastTick()
        {
            var pacer = new FramePacer();
            double sum = 0;
            for (int i = 0; i < 600; i++)
                if (pacer.Tick(i / 60.0, 15, out double elapsed) && i > 0)
                    sum += elapsed;
            Assert.InRange(sum, 9.8, 10.0);
        }

        static ViewCamera Camera()
        {
            var c = new ViewCamera { Yaw = 35, Pitch = 20, Distance = 3, Target = new Vec3(0.2f, 0.9f, -0.1f) };
            c.SetViewport(800, 500);
            return c;
        }

        [Fact]
        public void TheCameraLooksAtItsTarget()
        {
            var c = Camera();
            Assert.True(c.Project(c.Target, out var s));
            Assert.Equal(400, s.X, 2);
            Assert.Equal(250, s.Y, 2);
            Assert.Equal(3f, c.Depth(c.Target), 4);
        }

        [Fact]
        public void TheRayUnderAProjectedPointPassesThroughIt()
        {
            var c = Camera();
            var p = new Vec3(0.6f, 1.4f, 0.3f);
            Assert.True(c.Project(p, out var s));
            c.Ray(s, out var origin, out var dir);
            var toPoint = p - origin;
            float along = Vec3.Dot(toPoint, dir);
            Assert.True((toPoint - dir * along).Length < 1e-3f);
        }

        [Fact]
        public void AParallelViewKeepsSizesAndMatchesTheGpuMatrix()
        {
            var c = Camera();
            c.Orthographic = true;
            c.LookFrom(0, 0);
            // the target keeps its size on screen; a metre is as wide near as far
            Assert.True(c.Project(c.Target, out var t));
            Assert.Equal(400, t.X, 2);
            Assert.True(c.Project(c.Target + Vec3.Right, out var near));
            Assert.True(c.Project(c.Target + Vec3.Right + Vec3.Forward * 2, out var far));
            Assert.Equal(near.X, far.X, 2);
            Assert.Equal(c.Focal / 3f, Math.Abs(near.X - t.X), 1);

            // rays run along the view, through the point they were cast from
            var p = new Vec3(0.6f, 1.4f, 0.3f);
            Assert.True(c.Project(p, out var s));
            c.Ray(s, out var origin, out var dir);
            Assert.True((dir - c.Forward).Length < 1e-5f);
            var toPoint = p - origin;
            Assert.True((toPoint - dir * Vec3.Dot(toPoint, dir)).Length < 1e-3f);

            // the GPU's matrix lands on the same pixel
            Span<float> m = stackalloc float[16];
            c.ViewProjection(m, 800, 500, 1);
            float cx = m[0] * p.x + m[4] * p.y + m[8] * p.z + m[12];
            float cy = m[1] * p.x + m[5] * p.y + m[9] * p.z + m[13];
            float cz = m[2] * p.x + m[6] * p.y + m[10] * p.z + m[14];
            float w = m[3] * p.x + m[7] * p.y + m[11] * p.z + m[15];
            Assert.Equal(s.X, (cx / w + 1) * 400, 1);
            Assert.Equal(s.Y, (1 - cy / w) * 250, 1);
            Assert.InRange(cz / w, -1f, 1f);
        }

        [Fact]
        public void PointsBehindTheCameraDoNotProject()
        {
            var c = Camera();
            Assert.False(c.Project(c.Eye - c.Forward, out _));
        }

        [Fact]
        public void HitTestsMeasureInPixels()
        {
            Assert.Equal(5f, HitTest.DistanceToSegment(new Vector2(5, 5), new Vector2(0, 0), new Vector2(10, 0)), 4);
            Assert.Equal(5f, HitTest.DistanceToSegment(new Vector2(-3, 4), new Vector2(0, 0), new Vector2(10, 0)), 4);
            Span<Vector2> square = stackalloc Vector2[]
                { new Vector2(0, 0), new Vector2(10, 0), new Vector2(10, 10), new Vector2(0, 10) };
            Assert.True(HitTest.InsidePolygon(new Vector2(5, 5), square));
            Assert.False(HitTest.InsidePolygon(new Vector2(15, 5), square));
            Assert.Equal(2, HitTest.NearestPoint(new Vector2(9, 9), square, 3));
            Assert.Equal(-1, HitTest.NearestPoint(new Vector2(5, 5), square, 3));
        }

        [Fact]
        public void AnAxisDragOfTheGizmoMovesAlongThatAxisOnly()
        {
            var c = Camera();
            var gizmo = new Gizmo { Center = c.Target };
            Assert.True(c.Project(gizmo.Center + gizmo.AxisDir(0) * (gizmo.WorldSize(c) * 0.8f), out var onArrow));
            Assert.Equal(GizmoPart.X, gizmo.Hit(c, onArrow));
            gizmo.Begin(c, GizmoPart.X, onArrow);
            Assert.True(c.Project(gizmo.Center + new Vec3(0.5f, 0.2f, 0), out var there));
            gizmo.Delta(c, there, false, out var move, out var turn);
            gizmo.End();
            Assert.True(Math.Abs(move.x) > 0.05f);
            Assert.Equal(0f, move.y, 5);
            Assert.Equal(0f, move.z, 5);
            Assert.Equal(1f, Math.Abs(turn.w), 5);
        }

        [Fact]
        public void ARingDragOfTheGizmoTurnsAboutItsAxis()
        {
            var c = Camera();
            var gizmo = new Gizmo { Center = c.Target, Rotate = true };
            c.Project(gizmo.Center, out var centre);
            gizmo.Begin(c, GizmoPart.RY, centre + new Vector2(60, 0));
            gizmo.Delta(c, centre + new Vector2(0, 60), false, out var move, out var turn);
            Assert.Equal(90f, Math.Abs(gizmo.Degrees), 1);
            Assert.Equal(0f, move.Length, 5);
            var turned = turn * Vec3.Forward;
            Assert.Equal(0f, turned.y, 4); // about the vertical axis
            Assert.Equal(1f, Math.Abs(turned.x), 3); // a quarter turn
        }

        [Fact]
        public void TheMannequinPacksIntoOneRigidPart()
        {
            var profile = Mannequin.Profile();
            var mesh = MannequinMesh.For(profile);
            var model = MeshModel.Create(mesh);
            Assert.Equal(profile.Nodes.Count, model.NodeCount);
            Assert.Equal(mesh.TriangleCount, model.TriangleCount);
            Assert.Equal(mesh.VertexCount, model.VertexCount);
            Assert.Single(model.Parts);
            Assert.Equal(0, model.FaceChannelCount);
            Assert.True(model.HiddenParts(new[] { Mannequin.Name })[0]);
            Assert.False(model.HiddenParts(new[] { "something else" })[0]);
            Assert.Null(MeshModel.Create((MannequinMesh)null));
        }

        /// <summary>A cube of half size h around the origin: 8 corners, 12 triangles.</summary>
        internal static RigidMesh Cube(float h)
        {
            var mesh = new RigidMesh { Name = "cube", Positions = new Vec3[8], Normals = new Vec3[8] };
            for (int i = 0; i < 8; i++)
            {
                mesh.Positions[i] = new Vec3((i & 1) == 0 ? -h : h, (i & 2) == 0 ? -h : h, (i & 4) == 0 ? -h : h);
                mesh.Normals[i] = mesh.Positions[i].Normalized;
            }

            mesh.Triangles = new[]
            {
                0, 1, 3, 0, 3, 2, 4, 6, 7, 4, 7, 5, 0, 4, 5, 0, 5, 1, 2, 3, 7, 2, 7, 6, 0, 2, 6, 0, 6, 4, 1, 5, 7, 1, 7, 3
            };
            return mesh;
        }

        [Fact]
        public void ADeviceModelPacksOntoOneBone()
        {
            var model = MeshModel.Create(Cube(0.02f));
            Assert.Equal(1, model.NodeCount);
            Assert.Equal(12, model.TriangleCount);
            Assert.Equal(8, model.VertexCount);
            Assert.Single(model.Parts);
            Assert.Null(MeshModel.Create((RigidMesh)null));
            Assert.Null(MeshModel.Create(new RigidMesh()));
        }

        [Fact]
        public void AFrameIsEmptyAgainAfterClear()
        {
            var profile = Mannequin.Profile();
            var frame = new ViewFrame();
            var actor = frame.AddActor(profile, null);
            Assert.Equal(profile.Nodes.Count, actor.NodePos.Length);
            frame.Markers.Add(new Marker { Kind = MarkerKind.Tracker });
            frame.Overlay.Append("text");
            frame.Recording = true;
            actor.Guides.Valid = true;
            frame.Path.Add(Vec3.Zero);
            frame.PathNow = frame.PathTick = 1;
            frame.Footprints.Add(new Footprint());
            frame.InfoFrame = 3;
            Assert.True(frame.HasDevice());
            frame.Clear();
            Assert.Empty(frame.Actors);
            Assert.Empty(frame.Markers);
            Assert.Equal(0, frame.Overlay.Length);
            Assert.False(frame.Recording);
            Assert.False(frame.HasDevice());
            Assert.Empty(frame.Path);
            Assert.Equal(0, frame.PathNow + frame.PathTick);
            Assert.Empty(frame.Footprints);
            Assert.Equal(-1, frame.InfoFrame);
            Assert.False(frame.AddActor(profile, null).Guides.Valid);
        }

        [Fact]
        public void AClickOnAGizmoAxisLooksFromThatSide()
        {
            var camera = new ViewCamera { Yaw = 30, Pitch = 20 };
            camera.SetViewport(800, 600);
            const float top = 70;
            var centre = NavGizmo.Center(camera, top);
            Assert.True(NavGizmo.Over(camera, top, centre));
            Assert.False(NavGizmo.Over(camera, top, new Vector2(400, 300)));
            Assert.Equal(-1, NavGizmo.Hit(camera, top, centre));
            for (int axis = 0; axis < 6; axis++)
            {
                Assert.Equal(axis, NavGizmo.Hit(camera, top, NavGizmo.End(camera, centre, axis, out _)));
                // the view the axis picks looks at the scene from the side the axis points to
                var view = NavGizmo.Preset(axis);
                (float yaw, float pitch) = ViewportControl.PresetAngles(view);
                var look = new ViewCamera();
                look.LookFrom(yaw, pitch);
                var from = (look.Eye - look.Target).Normalized;
                float s = axis % 2 == 0 ? 1 : -1;
                var dir = axis < 2 ? new Vec3(s, 0, 0) : axis < 4 ? new Vec3(0, s, 0) : new Vec3(0, 0, s);
                Assert.True(Vec3.Dot(from, dir) > 0.999f, view + " looks from " + from);
                Assert.Equal(view, NavGizmo.Opposite(NavGizmo.Opposite(view)));
                Assert.NotEqual(view, NavGizmo.Opposite(view));
            }

            Assert.Equal(ViewPreset.Front, NavGizmo.Preset(4));
            Assert.Equal(ViewPreset.Perspective, NavGizmo.Opposite(ViewPreset.Perspective));

            // what a click would pick, which the gizmo names under itself
            Assert.Equal(ViewPreset.Front, NavGizmo.Target(4, true, ViewPreset.Perspective));
            Assert.Equal(ViewPreset.Back, NavGizmo.Target(4, true, ViewPreset.Front));
            Assert.Equal(ViewPreset.Perspective, NavGizmo.Target(-1, true, ViewPreset.Top));
            Assert.Null(NavGizmo.Target(-1, true, ViewPreset.Perspective));
            Assert.Null(NavGizmo.Target(-1, false, ViewPreset.Top));
            Assert.Equal("Right", NavGizmo.ViewName(ViewPreset.Side));
        }

        [Fact]
        public void TheBalanceAreaIsTheHullOfTheSoles()
        {
            Span<Vector2> points = stackalloc Vector2[]
            {
                new(0, 0), new(1, 0.5f), new(2, 0), new(1, 1), new(2, 2), new(0, 2), new(0.5f, 1.5f)
            };
            Span<Vector2> hull = stackalloc Vector2[points.Length * 2];
            int n = SceneBuilder.ConvexHull(points, hull);
            Assert.Equal(4, n);
            Assert.True(SceneBuilder.InsideConvex(hull[..n], new Vector2(1, 1)));
            Assert.False(SceneBuilder.InsideConvex(hull[..n], new Vector2(2.5f, 1)));
        }

        [Fact]
        public void AFrameWithEveryGuideAllocatesNothingOnceWarm()
        {
            var profile = Mannequin.Profile();
            var frame = new ViewFrame();
            var actor = frame.AddActor(profile, null);
            for (int i = 0; i < actor.NodePos.Length; i++)
            {
                actor.NodePos[i] = profile.RestWorldPos[i];
                actor.NodeRot[i] = profile.RestWorldRot[i];
            }

            Vec3 ankleL = profile.HumanRestPos(HumanBones.LeftFoot), ankleR = profile.HumanRestPos(HumanBones.RightFoot);
            actor.Guides = new ActorGuides
            {
                Valid = true,
                CenterOfMass = new Vec3(0, 0.95f, 0),
                Facing = -30,
                Speed = 1.2f,
                Left = new FootGuide
                {
                    Ankle = ankleL,
                    Toe = ankleL + new Vec3(0, -0.05f, 0.14f),
                    Contact = 1,
                    Slide = 0.025f,
                    SlideFrom = ankleL - new Vec3(0, 0, 0.025f)
                },
                Right = new FootGuide { Ankle = ankleR, Toe = ankleR + new Vec3(0, -0.05f, 0.14f), Height = -0.02f }
            };
            for (int i = 0; i < 60; i++) frame.Path.Add(new Vec3(i * 0.02f - 0.6f, 0.9f, 0));
            frame.PathNow = 30;
            frame.PathTick = 15;
            frame.Footprints.Add(new Footprint { Pos = ankleL, Yaw = 10, Alpha = 0.5f });
            frame.InfoFrame = 12;
            frame.InfoLastFrame = 300;
            var ghost = frame.AddActor(profile, null);
            Array.Copy(actor.NodePos, ghost.NodePos, actor.NodePos.Length);
            ghost.Style = ActorStyle.Ghost;
            ghost.FigureColor = new Rgba(150, 150, 160, 110);
            var camera = new ViewCamera { Target = new Vec3(0, 0.9f, 0), Distance = 3 };
            camera.SetViewport(800, 600);
            var toggles = new ViewToggles
            {
                Mesh = true,
                Skeleton = true,
                Contacts = true,
                Balance = true,
                Facing = true,
                Path = true,
                Info = true,
                AxisGizmo = true,
                InfoTop = 36,
                NavTop = 70,
                NavHot = 4,
                NavOver = true,
                Fps = 59.6f
            };
            var builder = new SceneBuilder();
            var draw = new SceneDraw();
            var theme = new ViewportTheme();

            int Build()
            {
                draw.Atlas.BeginFrame();
                draw.Batch.Clear();
                builder.BuildScene(draw, frame, camera, theme, toggles);
                int under = draw.UnderMeshVertices;
                builder.BuildChrome(draw, frame, camera, theme, toggles, false);
                return under;
            }

            Build();
            int floor = Build();
            long before = GC.GetAllocatedBytesForCurrentThread();
            Build();
            Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);

            // the floor guides are drawn under the mesh
            toggles.Contacts = toggles.Balance = toggles.Facing = toggles.Path = false;
            frame.Clear();
            frame.AddActor(profile, null);
            Assert.True(floor > Build() + 100);
            draw.Atlas.Dispose();
        }
    }
}
