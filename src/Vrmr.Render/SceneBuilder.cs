using System;
using System.Globalization;
using System.Numerics;
using System.Text;
using VRMR.Render.Gl;

namespace VRMR.Render
{
    /// <summary>What the view's toggles say right now.</summary>
    struct ViewToggles
    {
        public bool Mesh, Skeleton, Devices, Headset, PlayArea, BaseStations, Hint;

        /// <summary>The guides over the main actor, the view info and the axis gizmo.</summary>
        public bool Contacts, Balance, Facing, Path, Info, AxisGizmo;

        /// <summary>The view preset the info names.</summary>
        public ViewPreset View;

        /// <summary>Frames per second while playing, for the view info; 0 while paused.</summary>
        public float Fps;

        /// <summary>Top edges of the view info and of the axis gizmo, in device-independent pixels.</summary>
        public float InfoTop, NavTop;

        /// <summary>The gizmo axis under the pointer (-1 for none), and whether the pointer is over the gizmo.</summary>
        public int NavHot;

        public bool NavOver;

        /// <summary>True when a marker of this kind is drawn. Cameras, points and axes always are.</summary>
        public readonly bool Shows(MarkerKind kind)
        {
            return kind < MarkerKind.Headset || (kind == MarkerKind.BaseStation
                ? BaseStations
                : Devices && (kind != MarkerKind.Headset || Headset));
        }
    }

    /// <summary>
    ///     Turns a <see cref="ViewFrame" /> into what the renderer draws: the floor grid and play area (under the meshes),
    ///     then bones, figures and device models sorted far to near with a depth fade, then labels and the corner texts.
    ///     Everything but the avatar meshes is projected here and drawn as 2D shapes, so it looks the same at any distance
    ///     and stays visible through the mesh, as in the previous view. Reused every frame; a steady frame allocates nothing.
    /// </summary>
    sealed class SceneBuilder
    {
        /// <summary>
        ///     Line widths the previous view gave in raw pixels were tuned on a 150 % display: this turns them into
        ///     device-independent pixels.
        /// </summary>
        const float Px = 1f / 1.5f;

        const byte Line = 0, Circle = 1, Dot = 2, Quad = 3;

        /// <summary>Grid lines on each side of the camera's target.</summary>
        const int GridLines = 12;

        /// <summary>A planted foot's slide is shown from 1 cm and warns from 2 cm; a foot is under the floor from 1 cm.</summary>
        const float SlideShown = 0.01f, SlideWarn = 0.02f, UnderFloor = 0.01f;

        const int RingPoints = 33;

        static readonly Vec3 BoxLight = new Vec3(0.3f, 0.9f, 0.35f).Normalized;

        /// <summary>Grid spacings in metres and how many lines make a major one; the zoom picks one.</summary>
        static readonly (float Step, int Major)[] GridSteps =
            { (0.1f, 5), (0.25f, 4), (0.5f, 4), (1f, 5), (2.5f, 4), (5f, 4), (10f, 5) };

        readonly StringBuilder _info = new();
        readonly Vector2[] _poly = new Vector2[16];
        readonly Vector2[] _ring = new Vector2[RingPoints];
        readonly char[] _text = new char[32];
        ViewCamera _cam;
        char[] _chars = new char[256];

        /// <summary>One-node poses lent to the device models of a frame (reused, grown as needed).</summary>
        Vec3[][] _devicePos = Array.Empty<Vec3[]>();

        Quat[][] _deviceRot = Array.Empty<Quat[]>();
        int _devicePoses;
        SceneDraw _draw;
        int _count, _gridMajor = 4;
        float _gridStep = 0.5f;

        Item[] _items = new Item[1024];
        double[] _keys = new double[1024];
        int[] _order = new int[1024];
        ViewportTheme _theme;

        /// <summary>
        ///     The scene itself. Afterwards the caller may add tool overlays to the batch, then calls
        ///     <see cref="BuildChrome" />.
        /// </summary>
        public void BuildScene(SceneDraw draw, ViewFrame frame, ViewCamera cam, ViewportTheme theme,
            in ViewToggles toggles)
        {
            _cam = cam;
            _theme = theme;
            _draw = draw;
            _devicePoses = 0;
            var batch = draw.Batch;
            draw.Camera = cam;
            draw.Background = theme.Background;
            draw.Untextured = theme.MeshUntextured;
            draw.Meshes.Clear();
            Grid(batch);
            if (toggles.PlayArea) PlayArea(batch, frame);
            if (toggles.Path) MotionPath(batch, frame);
            var main = frame.Main;
            bool guides = main != null && main.Guides.Valid;
            if (guides) FloorGuides(batch, main, toggles);
            for (int i = 0; i < frame.Actors.Count; i++)
                if (frame.Actors[i].Style == ActorStyle.Ghost)
                    Ghost(batch, frame.Actors[i]);
            draw.UnderMeshVertices = batch.Count;

            _count = 0;
            for (int i = 0; i < frame.Actors.Count; i++)
            {
                var a = frame.Actors[i];
                if (a.Style == ActorStyle.Ghost) continue;
                if (a.Style == ActorStyle.Figure)
                {
                    Figure(a);
                    continue;
                }

                bool mesh = toggles.Mesh && a.MeshUsable;
                if (mesh)
                    draw.Meshes.Add(new MeshDraw
                    {
                        Model = a.Model,
                        NodePos = a.NodePos,
                        NodeRot = a.NodeRot,
                        Scale = a.Scale,
                        Hidden = a.HiddenParts,
                        Face = a.Face
                    });
                if (!mesh || toggles.Skeleton) Skeleton(a, mesh);
            }

            for (int i = 0; i < frame.Markers.Count; i++)
                if (toggles.Shows(frame.Markers[i].Kind))
                    AddMarker(frame.Markers[i]);
            EmitSorted(batch);
            if (guides) GuidesOverMesh(draw, main, toggles);

            for (int i = 0; i < frame.Markers.Count; i++)
                if (toggles.Shows(frame.Markers[i].Kind))
                    Label(draw, frame.Markers[i]);
        }

        /// <summary>
        ///     The texts and frames that sit on top of everything: the empty message, the corner texts, the recording frame,
        ///     the hint.
        /// </summary>
        public void BuildChrome(SceneDraw draw, ViewFrame frame, ViewCamera cam, ViewportTheme theme,
            in ViewToggles toggles, bool pointerOver)
        {
            var batch = draw.Batch;
            var atlas = draw.Atlas;
            float w = cam.Width, h = cam.Height;
            bool noActor = frame.Actors.Count == 0;
            if (noActor && !string.IsNullOrEmpty(frame.EmptyText) && !frame.HasDevice())
            {
                var size = atlas.Measure(frame.EmptyText, theme.EmptySize, batch.Scale);
                atlas.Draw(batch, frame.EmptyText, new Vector2(w * 0.5f, (h - size.Y) * 0.5f), theme.EmptySize,
                    theme.TextDim, TextAlign.Center);
            }

            if (frame.Overlay.Length > 0)
                atlas.Draw(batch, Chars(frame.Overlay), new Vector2(10, 8), theme.OverlaySize, theme.TextDim,
                    TextAlign.Left, true);
            if (frame.OverlayRight.Length > 0)
                atlas.Draw(batch, Chars(frame.OverlayRight), new Vector2(w - 10, 8), theme.OverlaySize, theme.TextDim,
                    TextAlign.Right, true);
            if (toggles.Info) Info(draw, frame, toggles);
            if (toggles.AxisGizmo)
                NavGizmo.Draw(batch, atlas, cam, theme, toggles.NavTop, toggles.View, toggles.NavHot, toggles.NavOver);
            if (frame.Recording)
                batch.RoundRect(new Vector2(2, 2), new Vector2(w - 2, h - 2), 0, Rgba.Transparent,
                    theme.Record.WithAlpha(160), 2f);
            if (toggles.Hint && !string.IsNullOrEmpty(theme.HintText) &&
                (pointerOver || (noActor && frame.Markers.Count == 0)))
            {
                var size = atlas.Measure(theme.HintText, theme.LabelSize, batch.Scale);
                atlas.Draw(batch, theme.HintText, new Vector2(w - 10, h - 6 - size.Y), theme.LabelSize, theme.TextFaint,
                    TextAlign.Right);
            }
        }

        ReadOnlySpan<char> Chars(StringBuilder text)
        {
            if (_chars.Length < text.Length) _chars = new char[Math.Max(text.Length, _chars.Length * 2)];
            text.CopyTo(0, _chars, 0, text.Length);
            return _chars.AsSpan(0, text.Length);
        }

        // ---------------------------------------------------------------- floor

        /// <summary>The floor grid around the camera's target, its spacing following the zoom (0.5 m at a body's length).</summary>
        void Grid(VectorBatch batch)
        {
            var spacing = GridSteps[^1];
            foreach (var s in GridSteps)
                if (s.Step >= _cam.Distance / 9)
                {
                    spacing = s;
                    break;
                }

            _gridStep = spacing.Step;
            _gridMajor = spacing.Major;
            float step = _gridStep, ext = GridLines * step;
            var target = _cam.Target;
            int ix = (int)MathF.Round(target.x / step), iz = (int)MathF.Round(target.z / step);
            float cx = ix * step, cz = iz * step;
            for (int k = -GridLines; k <= GridLines; k++)
            {
                bool major = (ix + k) % _gridMajor == 0;
                FloorLine(batch, new Vec3(cx + k * step, 0, cz - ext), new Vec3(cx + k * step, 0, cz + ext),
                    major ? _theme.GridMajor : _theme.GridMinor, Px);
                major = (iz + k) % _gridMajor == 0;
                FloorLine(batch, new Vec3(cx - ext, 0, cz + k * step), new Vec3(cx + ext, 0, cz + k * step),
                    major ? _theme.GridMajor : _theme.GridMinor, Px);
            }

            // the origin, with an arrow along +Z (forward)
            FloorLine(batch, Vec3.Zero, new Vec3(0.3f, 0, 0), _theme.OriginX, 1.5f * Px);
            FloorLine(batch, Vec3.Zero, new Vec3(0, 0, 0.5f), _theme.OriginZ, 1.5f * Px);
            FloorLine(batch, new Vec3(0, 0, 0.5f), new Vec3(-0.06f, 0, 0.42f), _theme.OriginZ, 1.5f * Px);
            FloorLine(batch, new Vec3(0, 0, 0.5f), new Vec3(0.06f, 0, 0.42f), _theme.OriginZ, 1.5f * Px);
        }

        void FloorLine(VectorBatch batch, Vec3 a, Vec3 b, Rgba color, float width)
        {
            if (_cam.Segment(a, b, out var pa, out var pb, out _)) batch.Line(pa, pb, color, width);
        }

        void PlayArea(VectorBatch batch, ViewFrame frame)
        {
            int n = frame.PlayArea.Count;
            if (n < 3 || n > _poly.Length) return;
            for (int i = 0; i < n; i++)
            {
                var v = frame.PlayArea[i];
                if (!_cam.Project(new Vec3(v.x, 0, v.z), out _poly[i]))
                    return; // a corner behind the camera: no outline
            }

            batch.Polygon(_poly.AsSpan(0, n), _theme.PlayAreaFill);
            for (int i = 0; i < n; i++) batch.Line(_poly[i], _poly[(i + 1) % n], _theme.PlayAreaLine, 1.5f);
        }

        // ---------------------------------------------------------------- guides

        /// <summary>The actor's size against an adult's (hips to head 0.6 m): guide shapes scale with it.</summary>
        static float BodySize(ActorView a)
        {
            var layout = SkeletonLayout.For(a.Profile);
            if (layout.Hips < 0 || layout.Head < 0) return 1f;
            return MathX.Clamp((a.NodePos[layout.Head] - a.NodePos[layout.Hips]).Length / 0.6f, 0.25f, 4f);
        }

        static Vec3 OnFloor(Vec3 p)
        {
            return new Vec3(p.x, 0, p.z);
        }

        static Vec3 Heading(float degrees)
        {
            float r = degrees * MathX.Deg2Rad;
            return new Vec3(MathF.Sin(r), 0, MathF.Cos(r));
        }

        /// <summary>A circle on the floor into <see cref="_ring" />; false when part of it is behind the camera.</summary>
        bool FloorCircle(Vec3 center, float radius)
        {
            return HitTest.WorldCircle(_cam, OnFloor(center), Vec3.Up, radius, _ring);
        }

        /// <summary>Floor points into <see cref="_poly" />; false when one is behind the camera.</summary>
        bool FloorPolygon(ReadOnlySpan<Vec3> points)
        {
            for (int i = 0; i < points.Length; i++)
                if (!_cam.Project(OnFloor(points[i]), out _poly[i]))
                    return false;
            return true;
        }

        void RingOutline(VectorBatch batch, Rgba color, float width, bool dashed)
        {
            for (int i = 1; i < RingPoints; i += dashed ? 2 : 1) batch.Line(_ring[i - 1], _ring[i], color, width);
        }

        /// <summary>Contact rings, balance area and facing arrow: the mesh covers them.</summary>
        void FloorGuides(VectorBatch batch, ActorView a, in ViewToggles t)
        {
            var g = a.Guides;
            float size = BodySize(a);
            if (t.Balance) Balance(batch, g, size);
            if (t.Contacts)
            {
                Foot(batch, g.Left, _theme.BoneLeft, size);
                Foot(batch, g.Right, _theme.BoneRight, size);
            }

            int hips = SkeletonLayout.For(a.Profile).Hips;
            if (t.Facing && hips >= 0) FacingArrow(batch, a.NodePos[hips], g.Facing, size);
        }

        /// <summary>A ring under the foot: filled while planted, dashed while lifted, red below the floor, with its slide.</summary>
        void Foot(VectorBatch batch, in FootGuide f, Rgba limb, float size)
        {
            if (!FloorCircle((f.Ankle + f.Toe) * 0.5f, 0.16f * size)) return;
            bool under = f.Height < -UnderFloor;
            var color = under ? _theme.GuideAlert : limb;
            float on = under ? 1 : MathX.Clamp01(f.Contact);
            if (on > 0) batch.Polygon(_ring, color.WithAlpha((byte)(70 * on)));
            if (on >= 0.5f) RingOutline(batch, color, 1.8f, false);
            else RingOutline(batch, color.WithAlpha(140), 1.2f, true);
            if (!under && f.Slide >= SlideShown)
                FloorLine(batch, OnFloor(f.SlideFrom), OnFloor(f.Ankle),
                    f.Slide >= SlideWarn ? _theme.GuideWarning : _theme.TextDim, 2f);
        }

        /// <summary>An arrow on the floor from below the hips along the facing: a shaft and a head (each convex).</summary>
        void FacingArrow(VectorBatch batch, Vec3 hips, float facing, float size)
        {
            var f = Heading(facing);
            var r = new Vec3(f.z, 0, -f.x);
            var o = OnFloor(hips);
            float length = 0.4f * size, head = 0.11f * size, half = 0.055f * size, shaft = 0.013f * size;
            var neck = o + f * (length - head);
            var color = _theme.GuideAccent.WithAlpha(230);
            Span<Vec3> p = stackalloc Vec3[4];
            p[0] = o - r * shaft;
            p[1] = neck - r * shaft;
            p[2] = neck + r * shaft;
            p[3] = o + r * shaft;
            if (FloorPolygon(p)) batch.Polygon(_poly.AsSpan(0, 4), color);
            p[0] = o + f * length;
            p[1] = neck + r * half;
            p[2] = neck - r * half;
            if (FloorPolygon(p[..3])) batch.Polygon(_poly.AsSpan(0, 3), color);
        }

        /// <summary>The outline of the planted feet, green while the centre of mass is over it and amber when not.</summary>
        void Balance(VectorBatch batch, in ActorGuides g, float size)
        {
            Span<Vector2> points = stackalloc Vector2[8];
            int n = 0;
            AddSole(g.Left, g.Facing, size, points, ref n);
            AddSole(g.Right, g.Facing, size, points, ref n);
            if (n < 3) return;
            Span<Vector2> hull = stackalloc Vector2[16];
            int h = ConvexHull(points[..n], hull);
            if (h < 3) return;
            Span<Vec3> floor = stackalloc Vec3[h];
            for (int i = 0; i < h; i++) floor[i] = new Vec3(hull[i].X, 0, hull[i].Y);
            if (!FloorPolygon(floor)) return;
            var com = new Vector2(g.CenterOfMass.x, g.CenterOfMass.z);
            var color = InsideConvex(hull[..h], com) ? _theme.GuideGood : _theme.GuideWarning;
            batch.Polygon(_poly.AsSpan(0, h), color.WithAlpha(40));
            for (int i = 0; i < h; i++) batch.Line(_poly[i], _poly[(i + 1) % h], color.WithAlpha(200), 1.3f);
        }

        /// <summary>The four corners of a planted foot's sole on the floor (x, z).</summary>
        static void AddSole(in FootGuide f, float facing, float size, Span<Vector2> points, ref int n)
        {
            if (f.Contact < 0.5f) return;
            var along = OnFloor(f.Toe - f.Ankle);
            var dir = along.Length > 0.02f * size ? along.Normalized : Heading(facing);
            var side = new Vec3(dir.z, 0, -dir.x);
            Vec3 heel = OnFloor(f.Ankle) - dir * (0.05f * size), toe = OnFloor(f.Toe);
            Vec3 a = heel + side * (0.045f * size), b = heel - side * (0.045f * size);
            Vec3 c = toe - side * (0.04f * size), d = toe + side * (0.04f * size);
            points[n++] = new Vector2(a.x, a.z);
            points[n++] = new Vector2(b.x, b.z);
            points[n++] = new Vector2(c.x, c.z);
            points[n++] = new Vector2(d.x, d.z);
        }

        static float Cross(Vector2 o, Vector2 a, Vector2 b)
        {
            return (a.X - o.X) * (b.Y - o.Y) - (a.Y - o.Y) * (b.X - o.X);
        }

        /// <summary>The hull's point order: by x, then by y.</summary>
        static bool Before(Vector2 a, Vector2 b)
        {
            return a.X < b.X || (a.X == b.X && a.Y < b.Y);
        }

        /// <summary>
        ///     The convex hull of a few points (monotone chain, sorting the points in place) into hull, which needs room for
        ///     twice as many points; returns the hull's point count.
        /// </summary>
        internal static int ConvexHull(Span<Vector2> points, Span<Vector2> hull)
        {
            for (int i = 1; i < points.Length; i++)
            {
                for (int j = i; j > 0 && Before(points[j], points[j - 1]); j--)
                    (points[j], points[j - 1]) = (points[j - 1], points[j]);
            }

            int k = 0;
            for (int i = 0; i < points.Length; i++)
            {
                while (k >= 2 && Cross(hull[k - 2], hull[k - 1], points[i]) <= 0) k--;
                hull[k++] = points[i];
            }

            for (int i = points.Length - 2, lower = k + 1; i >= 0; i--)
            {
                while (k >= lower && Cross(hull[k - 2], hull[k - 1], points[i]) <= 0) k--;
                hull[k++] = points[i];
            }

            return Math.Max(0, k - 1);
        }

        /// <summary>True when p lies inside a convex polygon given in either winding.</summary>
        internal static bool InsideConvex(ReadOnlySpan<Vector2> polygon, Vector2 p)
        {
            int sign = 0;
            for (int i = 0; i < polygon.Length; i++)
            {
                var a = polygon[i];
                var b = polygon[(i + 1) % polygon.Length];
                float c = (b.X - a.X) * (p.Y - a.Y) - (b.Y - a.Y) * (p.X - a.X);
                if (c == 0) continue;
                if (sign == 0) sign = Math.Sign(c);
                else if (Math.Sign(c) != sign) return false;
            }

            return true;
        }

        /// <summary>The main actor's floor path (solid behind the playhead, dashed ahead), its ticks and footprints.</summary>
        void MotionPath(VectorBatch batch, ViewFrame frame)
        {
            Span<Vec3> sole = stackalloc Vec3[12];
            foreach (var fp in frame.Footprints)
            {
                var f = Heading(fp.Yaw);
                var r = new Vec3(f.z, 0, -f.x);
                var c = fp.Pos + f * 0.06f;
                for (int i = 0; i < sole.Length; i++)
                {
                    float a = i * MathF.PI * 2 / sole.Length;
                    sole[i] = c + f * (MathF.Cos(a) * 0.11f) + r * (MathF.Sin(a) * 0.045f);
                }

                if (FloorPolygon(sole))
                    batch.Polygon(_poly.AsSpan(0, sole.Length),
                        (fp.Right ? _theme.BoneRight : _theme.BoneLeft).WithAlpha((byte)(70 * MathX.Clamp01(fp.Alpha))));
            }

            var path = frame.Path;
            int n = path.Count, now = MathX.Clamp(frame.PathNow, 0, Math.Max(0, n - 1));
            float back = Math.Max(1, now), ahead = Math.Max(1, n - 1 - now);
            for (int i = 1; i < n; i++)
            {
                bool future = i > now;
                if (future && i % 2 == 0) continue; // dashed: every other segment
                float k = future ? (i - now) / ahead : (now - i) / back;
                FloorLine(batch, OnFloor(path[i - 1]), OnFloor(path[i]),
                    _theme.GuidePath.WithAlpha((byte)(210 * (1 - 0.75f * MathX.Clamp01(k)))), future ? 1.4f : 1.8f);
            }

            if (frame.PathTick <= 0) return;
            for (int i = now % frame.PathTick; i < n; i += frame.PathTick)
            {
                if (i == now || !_cam.Project(OnFloor(path[i]), out var s)) continue;
                float k = i > now ? (i - now) / ahead : (now - i) / back;
                batch.Disc(s, 2.4f, _theme.GuidePath.WithAlpha((byte)(220 * (1 - 0.7f * MathX.Clamp01(k)))));
            }
        }

        /// <summary>What shows through the mesh: the feet's slide and depth.</summary>
        void GuidesOverMesh(SceneDraw draw, ActorView a, in ViewToggles t)
        {
            var g = a.Guides;
            if (!t.Contacts) return;
            float size = BodySize(a);
            FootLabel(draw, g.Left, g.Right, size);
            FootLabel(draw, g.Right, g.Left, size);
        }

        /// <summary>
        ///     Beside a foot's ring, on the side away from the other foot: how deep it is below the floor, or how far it slid
        ///     while planted.
        /// </summary>
        void FootLabel(SceneDraw draw, in FootGuide f, in FootGuide other, float bodySize)
        {
            bool under = f.Height < -UnderFloor;
            if (!under && f.Slide < SlideShown) return;
            var centre = OnFloor((f.Ankle + f.Toe) * 0.5f);
            if (!_cam.Project(centre, out var s)) return;
            var away = _cam.Project(OnFloor((other.Ankle + other.Toe) * 0.5f), out var o) ? s - o : Vector2.UnitY;
            away = away.LengthSquared() > 1 ? Vector2.Normalize(away) : Vector2.UnitY;
            var text = Centimetres(under ? f.Height : f.Slide);
            var color = under ? _theme.GuideAlert : f.Slide >= SlideWarn ? _theme.GuideWarning : _theme.TextDim;
            var batch = draw.Batch;
            var size = draw.Atlas.Measure(text, _theme.LabelSize, batch.Scale, true);
            float ring = 0.16f * bodySize * _cam.Scale(Math.Max(0.05f, _cam.Depth(centre)));
            var mid = s + away * (ring + size.X * 0.5f + 8);
            var at = new Vector2(MathF.Floor(mid.X), MathF.Floor(mid.Y - size.Y * 0.5f));
            batch.RoundRect(new Vector2(at.X - size.X * 0.5f - 5, at.Y - 2),
                new Vector2(at.X + size.X * 0.5f + 5, at.Y + size.Y + 2), 4, _theme.Background.WithAlpha(210),
                Rgba.Transparent);
            draw.Atlas.Draw(batch, text, at, _theme.LabelSize, color, TextAlign.Center, true);
        }

        /// <summary>A length in metres as "1.6 cm" or "−1.6 cm", in a reused buffer.</summary>
        ReadOnlySpan<char> Centimetres(float metres)
        {
            var span = _text.AsSpan();
            int n = 0;
            if (metres < 0) span[n++] = '−';
            Math.Abs(metres * 100).TryFormat(span[n..], out int written, "0.0", CultureInfo.InvariantCulture);
            n += written;
            " cm".AsSpan().CopyTo(span[n..]);
            return span[..(n + 3)];
        }

        /// <summary>
        ///     The view info under the corner status: the view's name, the frame and the playback rate, where the main actor
        ///     is, its facing and speed, and the grid spacing.
        /// </summary>
        void Info(SceneDraw draw, ViewFrame frame, in ViewToggles t)
        {
            var batch = draw.Batch;
            var atlas = draw.Atlas;
            var at = new Vector2(10, t.InfoTop);
            string name = NavGizmo.ViewName(t.View);
            atlas.Draw(batch, name, at, _theme.OverlaySize, _theme.Text);
            at.Y += atlas.Measure(name, _theme.OverlaySize, batch.Scale).Y;

            // appended piece by piece: interpolated strings box their numbers until the JIT has optimised them
            const string signed = "+0.00;−0.00;0.00";
            var b = _info;
            b.Clear();
            if (frame.InfoFrame >= 0)
                b.Append("Frame ").Append(frame.InfoFrame).Append(" / ").Append(frame.InfoLastFrame)
                    .Append(t.Fps > 0 ? "   " : "\n");
            if (t.Fps > 0) Number(b, t.Fps, "0").Append(" fps\n");
            var a = frame.Main;
            if (a != null && a.Guides.Valid)
            {
                var g = a.Guides;
                int hips = SkeletonLayout.For(a.Profile).Hips;
                if (hips >= 0)
                {
                    var h = a.NodePos[hips];
                    Number(b.Append("X "), h.x, signed);
                    Number(b.Append("  Z "), h.z, signed).Append(" m   ");
                }

                Number(b.Append("Facing "), g.Facing, "0;−0;0").Append("°\n");
                if (!float.IsNaN(g.Speed)) Number(b, g.Speed, "0.00").Append(" m/s\n");
            }

            Number(b.Append("Grid "), _gridStep, "0.##");
            Number(b.Append(" / "), _gridStep * _gridMajor, "0.##").Append(" m");
            atlas.Draw(batch, Chars(b), at, _theme.OverlaySize, _theme.TextDim, TextAlign.Left, true);
        }

        static StringBuilder Number(StringBuilder b, float value, string format)
        {
            Span<char> digits = stackalloc char[24];
            return value.TryFormat(digits, out int n, format, CultureInfo.InvariantCulture)
                ? b.Append(digits[..n])
                : b;
        }

        // ---------------------------------------------------------------- sorted items

        ref Item Add(byte kind, float depth, Rgba color, float width)
        {
            if (_count == _items.Length)
            {
                Array.Resize(ref _items, _count * 2);
                Array.Resize(ref _keys, _count * 2);
                Array.Resize(ref _order, _count * 2);
            }

            ref var it = ref _items[_count++];
            it.Kind = kind;
            it.Depth = depth;
            it.Color = color;
            it.Width = width;
            return ref it;
        }

        void AddLine(Vec3 a, Vec3 b, Rgba color, float width)
        {
            if (!_cam.Segment(a, b, out var pa, out var pb, out float depth)) return;
            ref var it = ref Add(Line, depth, color, width);
            it.A = pa;
            it.B = pb;
        }

        void AddDot(Vec3 at, float depthBias, float minRadius, float worldRadius, Rgba color)
        {
            var c = _cam.ToCamera(at);
            if (c.z <= ViewCamera.Near) return;
            ref var it = ref Add(Dot, c.z + depthBias, color, Math.Max(minRadius, worldRadius * _cam.Scale(c.z)));
            it.A = _cam.FromCamera(c);
        }

        void EmitSorted(VectorBatch batch)
        {
            // far to near; equal depths keep the order they were added in
            for (int i = 0; i < _count; i++)
            {
                _keys[i] = -(double)_items[i].Depth + i * 1e-12;
                _order[i] = i;
            }

            Array.Sort(_keys, _order, 0, _count);
            var bg = _theme.Background;
            for (int k = 0; k < _count; k++)
            {
                ref var it = ref _items[_order[k]];
                float fog = MathX.Clamp01((it.Depth - 2f) / 12f);
                var c = Rgba.Mix(it.Color, bg, fog * 0.6f);
                switch (it.Kind)
                {
                    case Circle: batch.Ring(it.A, it.Width, c, 1.6f); break;
                    case Dot: batch.Disc(it.A, it.Width, c); break;
                    case Quad:
                        _poly[0] = it.A;
                        _poly[1] = it.B;
                        _poly[2] = it.C;
                        _poly[3] = it.D;
                        batch.Polygon(_poly.AsSpan(0, 4), c);
                        var edge = Rgba.Mix(c, Rgba.Black, 0.35f);
                        batch.Line(it.A, it.B, edge, Px);
                        batch.Line(it.B, it.C, edge, Px);
                        batch.Line(it.C, it.D, edge, Px);
                        batch.Line(it.D, it.A, edge, Px);
                        break;
                    default: batch.Line(it.A, it.B, c, it.Width); break;
                }
            }
        }

        // ---------------------------------------------------------------- skeletons

        void Skeleton(ActorView a, bool overMesh)
        {
            var layout = SkeletonLayout.For(a.Profile);
            var pos = a.NodePos;
            float thin = overMesh ? 0.45f : 1f;
            foreach (var s in layout.Human)
            {
                if (!_cam.Segment(pos[s.From], pos[s.To], out var pa, out var pb, out float d)) continue;
                var color = s.Side == BoneSide.Left ? _theme.BoneLeft :
                    s.Side == BoneSide.Right ? _theme.BoneRight : _theme.BoneCenter;
                float w = thin * MathX.Clamp((s.Finger ? 0.012f : 0.03f) * _cam.Scale(Math.Max(0.1f, d)), 1.2f * Px,
                    (s.Finger ? 4f : 11f) * Px);
                ref var it = ref Add(Line, d, color, w);
                it.A = pa;
                it.B = pb;
            }

            foreach (var s in layout.Secondary)
            {
                if (!_cam.Segment(pos[s.From], pos[s.To], out var pa, out var pb, out float d)) continue;
                ref var it = ref Add(Line, d, _theme.BoneSecondary,
                    MathX.Clamp(0.008f * _cam.Scale(Math.Max(0.1f, d)), Px, 3f * Px));
                it.A = pa;
                it.B = pb;
            }

            if (layout.Head >= 0 && !overMesh)
            {
                var c = _cam.ToCamera(pos[layout.Head] + Vec3.Up * layout.HeadRadius * 0.7f);
                if (c.z > ViewCamera.Near)
                {
                    ref var it = ref Add(Circle, c.z, _theme.BoneCenter, layout.HeadRadius * _cam.Scale(c.z));
                    it.A = _cam.FromCamera(c);
                }
            }
        }

        /// <summary>A faint skeleton drawn straight into the floor pass, so the meshes cover it.</summary>
        void Ghost(VectorBatch batch, ActorView a)
        {
            var layout = SkeletonLayout.For(a.Profile);
            var pos = a.NodePos;
            foreach (var s in layout.Human)
            {
                if (s.Finger || !_cam.Segment(pos[s.From], pos[s.To], out var pa, out var pb, out float d)) continue;
                batch.Line(pa, pb, a.FigureColor, MathX.Clamp(0.02f * _cam.Scale(Math.Max(0.1f, d)), Px, 6f * Px));
            }
        }

        void Figure(ActorView a)
        {
            var layout = SkeletonLayout.For(a.Profile);
            var pos = a.NodePos;
            foreach (var s in layout.Human)
            {
                if (s.Finger || !_cam.Segment(pos[s.From], pos[s.To], out var pa, out var pb, out float d)) continue;
                ref var it = ref Add(Line, d, a.FigureColor,
                    MathX.Clamp(0.025f * _cam.Scale(Math.Max(0.1f, d)), 1.2f * Px, 9f * Px));
                it.A = pa;
                it.B = pb;
            }
        }

        // ---------------------------------------------------------------- markers

        void AddMarker(in Marker m)
        {
            var p = m.Pose.pos;
            if (m.IsDevice)
            {
                AddDevice(m);
                return;
            }

            if (m.Kind == MarkerKind.Point)
            {
                AddDot(p, 0, 2.5f * Px, 0.02f, m.Color);
                return;
            }

            if (m.Kind == MarkerKind.Camera)
            {
                // a small frustum with a tick on its top edge
                Vec3 f = m.Pose.rot * Vec3.Forward, u = m.Pose.rot * Vec3.Up, r = m.Pose.rot * Vec3.Right;
                const float d = 0.18f, w = 0.1f, h = 0.06f;
                var c0 = p + f * d;
                Vec3 k0 = c0 + r * w + u * h, k1 = c0 - r * w + u * h, k2 = c0 - r * w - u * h, k3 = c0 + r * w - u * h;
                float lw = 1.4f * Px;
                AddLine(p, k0, m.Color, lw);
                AddLine(p, k1, m.Color, lw);
                AddLine(p, k2, m.Color, lw);
                AddLine(p, k3, m.Color, lw);
                AddLine(k0, k1, m.Color, lw);
                AddLine(k1, k2, m.Color, lw);
                AddLine(k2, k3, m.Color, lw);
                AddLine(k3, k0, m.Color, lw);
                AddLine(c0 + u * h, c0 + u * (h * 1.8f), m.Color, lw);
                return;
            }

            const float len = 0.07f;
            AddLine(p, p + m.Pose.rot * Vec3.Right * len, _theme.AxisX, 2f * Px);
            AddLine(p, p + m.Pose.rot * Vec3.Up * len, _theme.AxisY, 2f * Px);
            AddLine(p, p + m.Pose.rot * Vec3.Forward * len, _theme.AxisZ, 2f * Px);
            AddDot(p, -0.001f, 2.5f * Px, 0.012f, m.Color);
        }

        /// <summary>
        ///     Queues a device's own model for the depth-tested mesh pass, posed by the marker; false when it has none to show
        ///     (no model, or the device is not tracked and drawn dimmed instead).
        /// </summary>
        bool DeviceModel(in Marker m, float size)
        {
            var model = m.Model;
            if (model == null || model.IsDisposed || model.NodeCount != 1 || m.Faded) return false;
            if (_devicePoses == _devicePos.Length)
            {
                int grown = Math.Max(16, _devicePos.Length * 2);
                Array.Resize(ref _devicePos, grown);
                Array.Resize(ref _deviceRot, grown);
                for (int i = _devicePoses; i < grown; i++)
                {
                    _devicePos[i] = new Vec3[1];
                    _deviceRot[i] = new Quat[1];
                }
            }

            var pos = _devicePos[_devicePoses];
            var rot = _deviceRot[_devicePoses++];
            pos[0] = m.Pose.pos;
            rot[0] = m.Pose.rot;
            _draw.Meshes.Add(new MeshDraw { Model = model, NodePos = pos, NodeRot = rot, Scale = size });
            return true;
        }

        /// <summary>A device's own axes: X red, Y green, Z blue.</summary>
        void DeviceAxes(Vec3 p, Vec3 r, Vec3 u, Vec3 f, float length)
        {
            AddLine(p, p + r * length, _theme.AxisX, 1.6f * Px);
            AddLine(p, p + u * length, _theme.AxisY, 1.6f * Px);
            AddLine(p, p + f * length, _theme.AxisZ, 1.6f * Px);
        }

        /// <summary>
        ///     Headset, controllers, trackers and base stations: their own SteamVR model where one is given, else simple solid
        ///     shapes; trackers and controllers with their axes, each device with a line down to the floor.
        /// </summary>
        void AddDevice(in Marker m)
        {
            var bg = _theme.Background;
            var col = m.Faded ? Rgba.Mix(m.Color, bg, 0.6f) : m.Color;
            var pose = m.Pose;
            var p = pose.pos;
            float sz = m.Size > 0 ? m.Size : 1f;
            Vec3 f = pose.rot * Vec3.Forward, u = pose.rot * Vec3.Up, r = pose.rot * Vec3.Right;
            if (!m.NoDropLine)
            {
                // makes heights readable from any angle
                var floor = new Vec3(p.x, 0, p.z);
                var drop = col.WithAlpha((byte)(m.Faded ? 30 : 60));
                AddLine(p, floor, drop, Px);
                AddLine(floor - Vec3.Right * 0.04f, floor + Vec3.Right * 0.04f, drop, Px);
                AddLine(floor - Vec3.Forward * 0.04f, floor + Vec3.Forward * 0.04f, drop, Px);
            }

            bool model = DeviceModel(m, m.Kind == MarkerKind.BaseStation ? 1f : sz);
            switch (m.Kind)
            {
                case MarkerKind.Headset:
                    if (!model)
                    {
                        AddBox(pose, new Vec3(0, 0, 0.035f), new Vec3(0.085f, 0.048f, 0.04f), col);
                        AddBox(pose, new Vec3(0, 0, 0.077f), new Vec3(0.07f, 0.036f, 0.004f),
                            Rgba.Mix(col, Rgba.Black, 0.55f)); // visor
                    }

                    AddLine(p + f * 0.08f, p + f * 0.3f, col.WithAlpha(110), 1.4f * Px); // view direction
                    break;
                case MarkerKind.Controller:
                    if (!model)
                    {
                        AddBox(pose, Vec3.Zero, new Vec3(0.028f, 0.018f, 0.03f) * sz, col); // head / ring
                        AddBox(pose, new Vec3(0, -0.05f, -0.025f) * sz, new Vec3(0.017f, 0.04f, 0.018f) * sz,
                            Rgba.Mix(col, Rgba.Black, 0.25f)); // grip
                    }

                    DeviceAxes(p, r, u, f, 0.07f * sz);
                    break;
                case MarkerKind.Tracker:
                    if (!model) AddBox(pose, Vec3.Zero, new Vec3(0.024f, 0.024f, 0.024f) * sz, col);
                    DeviceAxes(p, r, u, f, 0.06f * sz);
                    break;
                case MarkerKind.BaseStation:
                    if (!model)
                    {
                        AddBox(pose, new Vec3(0, 0, -0.02f), new Vec3(0.04f, 0.04f, 0.035f), col);
                        AddBox(pose, new Vec3(0, 0, 0.017f), new Vec3(0.033f, 0.033f, 0.003f),
                            Rgba.Mix(col, Rgba.Black, 0.6f)); // front glass
                    }

                    // the tracking field of view: rays along the edges of the frustum
                    float tl = FovTan(m.FovLeft, 75),
                        tr = FovTan(m.FovRight, 75),
                        tt = FovTan(m.FovTop, 55),
                        tb = FovTan(m.FovBottom, 55);
                    var o = p + f * 0.02f;
                    var fov = col.WithAlpha((byte)(m.Faded ? 35 : 70));
                    Vec3 e0 = o + (f - r * tl + u * tt).Normalized * 1.2f,
                        e1 = o + (f + r * tr + u * tt).Normalized * 1.2f;
                    Vec3 e2 = o + (f + r * tr - u * tb).Normalized * 1.2f,
                        e3 = o + (f - r * tl - u * tb).Normalized * 1.2f;
                    AddLine(o, e0, fov, Px);
                    AddLine(o, e1, fov, Px);
                    AddLine(o, e2, fov, Px);
                    AddLine(o, e3, fov, Px);
                    AddLine(e0, e1, fov, Px);
                    AddLine(e1, e2, fov, Px);
                    AddLine(e2, e3, fov, Px);
                    AddLine(e3, e0, fov, Px);
                    AddLine(o, o + f * 1.5f, col.WithAlpha((byte)(m.Faded ? 45 : 90)), Px); // optical axis
                    break;
            }
        }

        static float FovTan(float degrees, float fallback)
        {
            return MathF.Tan(MathX.Clamp(degrees > 0 ? degrees : fallback, 5, 85) * MathX.Deg2Rad);
        }

        /// <summary>A solid shaded box in a device's own frame (+Z forward, +Y up): its faces that look at the camera.</summary>
        void AddBox(Pose pose, Vec3 centre, Vec3 half, Rgba color)
        {
            var q = pose.rot;
            var o = pose.pos;
            Vec3 eye = _cam.Eye, forward = _cam.Forward;
            Span<Vec3> corner = stackalloc Vec3[4];
            Span<float> sign = stackalloc float[3];
            for (int axis = 0; axis < 3; axis++)
            for (int s = -1; s <= 1; s += 2)
            {
                var n = q * (axis == 0 ? new Vec3(s, 0, 0) : axis == 1 ? new Vec3(0, s, 0) : new Vec3(0, 0, s));
                for (int k = 0; k < 4; k++)
                {
                    sign[axis] = s;
                    sign[(axis + 1) % 3] = k == 0 || k == 3 ? -1 : 1;
                    sign[(axis + 2) % 3] = k < 2 ? -1 : 1;
                    corner[k] = o + q * new Vec3(centre.x + sign[0] * half.x, centre.y + sign[1] * half.y,
                        centre.z + sign[2] * half.z);
                }

                var faceCentre = (corner[0] + corner[2]) * 0.5f;
                if (Vec3.Dot(n, _cam.Orthographic ? forward : faceCentre - eye) >= 0) continue; // faces away
                Vec3 c0 = _cam.ToCamera(corner[0]),
                    c1 = _cam.ToCamera(corner[1]),
                    c2 = _cam.ToCamera(corner[2]),
                    c3 = _cam.ToCamera(corner[3]);
                if (c0.z < ViewCamera.Near || c1.z < ViewCamera.Near || c2.z < ViewCamera.Near ||
                    c3.z < ViewCamera.Near) continue;
                float shade = 0.42f + 0.38f * Math.Max(0, Vec3.Dot(n, BoxLight)) +
                              0.2f * Math.Max(0, -Vec3.Dot(n, forward));
                ref var it = ref Add(Quad, (c0.z + c1.z + c2.z + c3.z) * 0.25f,
                    Rgba.Mix(color, Rgba.Black, 1 - MathX.Clamp01(shade)), 0);
                it.A = _cam.FromCamera(c0);
                it.B = _cam.FromCamera(c1);
                it.C = _cam.FromCamera(c2);
                it.D = _cam.FromCamera(c3);
            }
        }

        void Label(SceneDraw draw, in Marker m)
        {
            if (string.IsNullOrEmpty(m.Label) || !_cam.Project(m.Pose.pos, out var s)) return;
            var color = Rgba.Mix(m.Color, _theme.Text, 0.4f);
            if (m.Faded) color = Rgba.Mix(color, _theme.Background, 0.45f);
            draw.Atlas.Draw(draw.Batch, m.Label,
                new Vector2(MathF.Floor(s.X) + 8, MathF.Floor(s.Y) - (m.IsDevice ? 26 : 16)), _theme.LabelSize, color);
        }

        struct Item
        {
            public float Depth, Width;
            public Vector2 A, B, C, D;
            public Rgba Color;
            public byte Kind;
        }
    }
}
