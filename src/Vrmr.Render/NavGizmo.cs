using System;
using System.Numerics;
using VRMR.Render.Gl;

namespace VRMR.Render
{
    /// <summary>
    ///     The axis gizmo in the view's top-right corner. It turns with the camera; a click on an axis looks at the scene
    ///     from that side. Axes are numbered +X, -X, +Y, -Y, +Z, -Z.
    /// </summary>
    static class NavGizmo
    {
        /// <summary>Radius of the backdrop and length of the axes, in device-independent pixels.</summary>
        public const float Radius = 40f;

        /// <summary>The backdrop around the axes, as a part a click can land on (axes are 0 to 5).</summary>
        public const int Backdrop = 6;

        const float Arm = Radius * 0.78f, EndRadius = 8f, Margin = 14f;
        static readonly string[] Letters = { "X", "Y", "Z" };
        static readonly string[] Names = { "Perspective", "Front", "Right", "Top", "Back", "Left", "Bottom" };

        /// <summary>A view's name as the view info and the gizmo's label show it.</summary>
        public static string ViewName(ViewPreset view)
        {
            return Names[MathX.Clamp((int)view, 0, Names.Length - 1)];
        }

        /// <summary>
        ///     The view a click picks: the side of the axis under the pointer (the other side when it is the current view),
        ///     or the perspective view from the backdrop between the axes. Null when the click changes nothing.
        /// </summary>
        public static ViewPreset? Target(int hot, bool over, ViewPreset current)
        {
            if (hot >= 0)
            {
                var view = Preset(hot);
                return view == current ? Opposite(view) : view;
            }

            return over && current != ViewPreset.Perspective ? ViewPreset.Perspective : null;
        }

        /// <summary>The centre on screen, with the backdrop's top edge at top.</summary>
        public static Vector2 Center(ViewCamera camera, float top)
        {
            return new Vector2(camera.Width - Margin - Radius, top + Radius);
        }

        static Vec3 Axis(int axis)
        {
            float s = axis % 2 == 0 ? 1 : -1;
            return axis < 2 ? new Vec3(s, 0, 0) : axis < 4 ? new Vec3(0, s, 0) : new Vec3(0, 0, s);
        }

        /// <summary>Where an axis ends on screen, and its depth (positive: it points away from the viewer).</summary>
        public static Vector2 End(ViewCamera camera, Vector2 center, int axis, out float depth)
        {
            var d = Axis(axis);
            depth = Vec3.Dot(d, camera.Forward);
            return center + new Vector2(Vec3.Dot(d, camera.Right), -Vec3.Dot(d, camera.Up)) * Arm;
        }

        /// <summary>True when p is over the gizmo's backdrop.</summary>
        public static bool Over(ViewCamera camera, float top, Vector2 p)
        {
            return Vector2.Distance(p, Center(camera, top)) <= Radius + 4;
        }

        /// <summary>The axis whose end is under p, the one nearest the viewer when ends overlap; -1 for none.</summary>
        public static int Hit(ViewCamera camera, float top, Vector2 p)
        {
            var c = Center(camera, top);
            int best = -1;
            float bestDepth = float.MaxValue;
            for (int i = 0; i < 6; i++)
            {
                var end = End(camera, c, i, out float depth);
                if (Vector2.Distance(end, p) > EndRadius + 3 || depth >= bestDepth) continue;
                best = i;
                bestDepth = depth;
            }

            return best;
        }

        /// <summary>The view from the side an axis points to: the avatar faces +Z, so +Z is the front.</summary>
        public static ViewPreset Preset(int axis)
        {
            return axis switch
            {
                0 => ViewPreset.Side,
                1 => ViewPreset.Left,
                2 => ViewPreset.Top,
                3 => ViewPreset.Bottom,
                4 => ViewPreset.Front,
                _ => ViewPreset.Back
            };
        }

        /// <summary>The view from the other side.</summary>
        public static ViewPreset Opposite(ViewPreset view)
        {
            return view switch
            {
                ViewPreset.Front => ViewPreset.Back,
                ViewPreset.Back => ViewPreset.Front,
                ViewPreset.Side => ViewPreset.Left,
                ViewPreset.Left => ViewPreset.Side,
                ViewPreset.Top => ViewPreset.Bottom,
                ViewPreset.Bottom => ViewPreset.Top,
                _ => view
            };
        }

        /// <summary>
        ///     Draws the gizmo, far axes first, and under it the name of the view a click would pick. hot is the axis under
        ///     the pointer (-1 for none).
        /// </summary>
        public static void Draw(VectorBatch batch, GlyphAtlas atlas, ViewCamera camera, ViewportTheme theme, float top,
            ViewPreset current, int hot, bool over)
        {
            var c = Center(camera, top);
            if (over) batch.Disc(c, Radius + 4, theme.Text.WithAlpha(22));
            Span<int> order = stackalloc int[6];
            Span<float> depth = stackalloc float[6];
            Span<Vector2> end = stackalloc Vector2[6];
            for (int i = 0; i < 6; i++)
            {
                end[i] = End(camera, c, i, out depth[i]);
                order[i] = i;
            }

            // far to near: the nearer ends cover the farther ones
            for (int i = 1; i < 6; i++)
            {
                for (int j = i; j > 0 && depth[order[j]] > depth[order[j - 1]]; j--)
                    (order[j], order[j - 1]) = (order[j - 1], order[j]);
            }

            foreach (int i in order)
            {
                int axis = i / 2;
                var color = axis == 0 ? theme.GizmoX : axis == 1 ? theme.GizmoY : theme.GizmoZ;
                var p = end[i];
                if (i % 2 == 0)
                {
                    batch.Line(c, p, color, 2f);
                    batch.Disc(p, EndRadius, color);
                    float h = atlas.Measure(Letters[axis], theme.LabelSize, batch.Scale).Y;
                    atlas.Draw(batch, Letters[axis], new Vector2(p.X, p.Y - h * 0.5f), theme.LabelSize,
                        theme.Background, TextAlign.Center);
                }
                else
                {
                    batch.Disc(p, EndRadius - 1, color.WithAlpha((byte)(hot == i ? 150 : 60)));
                    batch.Ring(p, EndRadius - 1, color.WithAlpha(210), 1.3f);
                }

                if (hot == i) batch.Ring(p, EndRadius + 2.5f, theme.Text, 1.5f);
            }

            var next = Target(hot, over, current);
            if (next == null) return;
            string name = ViewName(next.Value);
            var size = atlas.Measure(name, theme.LabelSize, batch.Scale);
            var at = new Vector2(c.X, c.Y + Radius + 8);
            batch.RoundRect(new Vector2(at.X - size.X * 0.5f - 6, at.Y - 2),
                new Vector2(at.X + size.X * 0.5f + 6, at.Y + size.Y + 2), 4, theme.Background.WithAlpha(210),
                Rgba.Transparent);
            atlas.Draw(batch, name, at, theme.LabelSize, theme.Text, TextAlign.Center);
        }
    }
}
