using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Numerics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.OpenGL;
using Avalonia.OpenGL.Controls;
using Avalonia.Rendering;
using Silk.NET.OpenGL;
using VRMR.Render.Gl;

namespace VRMR.Render
{
    /// <summary>A frame of the 3D view as pixels: RGBA, 8 bits per channel, top row first.</summary>
    public sealed class ViewportImage
    {
        public byte[] Rgba;
        public int Width, Height;
    }

    /// <summary>
    ///     The 3D view: avatars (GPU-skinned mesh and skeleton), devices, the floor and tool overlays, drawn with OpenGL ES
    ///     inside Avalonia's compositor. It draws only when something changed: a submitted frame, the camera, a toggle, a
    ///     tool, its size. Paused means no frames and no CPU. See the Renderer API in docs/dev/app-platform.md.
    /// </summary>
    public class ViewportControl : OpenGlControlBase, ICustomHitTest
    {
        /// <summary>
        ///     Degrees of orbit per device pixel of drag, and metres of pan per pixel and metre of distance: the previous
        ///     view's feel.
        /// </summary>
        const float OrbitYaw = 0.4f, OrbitPitch = 0.3f, PanRate = 0.0016f;

        const double ZoomStep = 0.88;

        /// <summary>How long a change of view eases, in seconds (the app's MotionFast).</summary>
        const double ViewEase = 0.12;

        public static readonly StyledProperty<bool> ShowMeshProperty =
            AvaloniaProperty.Register<ViewportControl, bool>(nameof(ShowMesh), true);

        public static readonly StyledProperty<bool> ShowSkeletonProperty =
            AvaloniaProperty.Register<ViewportControl, bool>(nameof(ShowSkeleton), true);

        public static readonly StyledProperty<bool> ShowDevicesProperty =
            AvaloniaProperty.Register<ViewportControl, bool>(nameof(ShowDevices), true);

        public static readonly StyledProperty<bool> ShowHeadsetProperty =
            AvaloniaProperty.Register<ViewportControl, bool>(nameof(ShowHeadset));

        public static readonly StyledProperty<bool> ShowPlayAreaProperty =
            AvaloniaProperty.Register<ViewportControl, bool>(nameof(ShowPlayArea), true);

        public static readonly StyledProperty<bool> ShowBaseStationsProperty =
            AvaloniaProperty.Register<ViewportControl, bool>(nameof(ShowBaseStations), true);

        public static readonly StyledProperty<bool> ShowHintProperty =
            AvaloniaProperty.Register<ViewportControl, bool>(nameof(ShowHint), true);

        public static readonly StyledProperty<bool> FollowProperty =
            AvaloniaProperty.Register<ViewportControl, bool>(nameof(Follow), true);

        public static readonly StyledProperty<bool> ShowContactsProperty =
            AvaloniaProperty.Register<ViewportControl, bool>(nameof(ShowContacts));

        public static readonly StyledProperty<bool> ShowBalanceProperty =
            AvaloniaProperty.Register<ViewportControl, bool>(nameof(ShowBalance));

        public static readonly StyledProperty<bool> ShowFacingProperty =
            AvaloniaProperty.Register<ViewportControl, bool>(nameof(ShowFacing));

        public static readonly StyledProperty<bool> ShowPathProperty =
            AvaloniaProperty.Register<ViewportControl, bool>(nameof(ShowPath));

        public static readonly StyledProperty<bool> ShowInfoProperty =
            AvaloniaProperty.Register<ViewportControl, bool>(nameof(ShowInfo));

        public static readonly StyledProperty<bool> ShowAxisGizmoProperty =
            AvaloniaProperty.Register<ViewportControl, bool>(nameof(ShowAxisGizmo), true);

        public static readonly StyledProperty<double> InfoTopProperty =
            AvaloniaProperty.Register<ViewportControl, double>(nameof(InfoTop), 8.0);

        public static readonly StyledProperty<double> AxisGizmoTopProperty =
            AvaloniaProperty.Register<ViewportControl, double>(nameof(AxisGizmoTop), 8.0);

        public static readonly StyledProperty<int> MsaaProperty =
            AvaloniaProperty.Register<ViewportControl, int>(nameof(Msaa));

        public static readonly StyledProperty<double> FrameCapProperty =
            AvaloniaProperty.Register<ViewportControl, double>(nameof(FrameCap), 60.0);

        public static readonly StyledProperty<bool> AnimatingProperty =
            AvaloniaProperty.Register<ViewportControl, bool>(nameof(Animating));

        public static readonly StyledProperty<ViewportTheme> ViewThemeProperty =
            AvaloniaProperty.Register<ViewportControl, ViewportTheme>(nameof(ViewTheme));

        readonly SceneBuilder _builder = new();
        readonly Stopwatch _clock = Stopwatch.StartNew();
        readonly ViewportTheme _defaultTheme = new();

        readonly SceneDraw _draw = new();
        readonly Action<TimeSpan> _onDisplayFrame;
        readonly OverlayList _overlay = new();
        readonly FramePacer _pacer = new();
        readonly Stack<ViewFrame> _pool = new();
        Action<ViewportImage> _capture;
        Drag _drag;
        Ease _ease;
        /// <summary>Where a pan put the camera's target beside the followed actor, along the floor.</summary>
        Vec3 _followOffset;

        Vector2 _last, _pressedAt;

        /// <summary>Frames drawn per second while animating, smoothed; 0 while paused.</summary>
        double _fps;

        double _lastDrawTime = double.NaN;

        /// <summary>
        ///     The axis gizmo's axis under the pointer, and the axis or backdrop pressed (a click picks a view); -1 for
        ///     none.
        /// </summary>
        int _navHot = -1, _navPressed = -1;

        bool _navOver, _pointerOver, _displayFrameQueued, _settling, _tickFailed;
        SceneRenderer _renderer;
        IViewportTool _tool;
        TopLevel _top;

        public ViewportControl()
        {
            Focusable = true;
            ClipToBounds = true;
            _onDisplayFrame = OnDisplayFrame;
        }

        // ---------------------------------------------------------------- view state

        /// <summary>Draw the avatars' meshes.</summary>
        public bool ShowMesh { get => GetValue(ShowMeshProperty); set => SetValue(ShowMeshProperty, value); }

        /// <summary>Draw the bones over the mesh (without a mesh the bones are always drawn).</summary>
        public bool ShowSkeleton
        {
            get => GetValue(ShowSkeletonProperty);
            set => SetValue(ShowSkeletonProperty, value);
        }

        /// <summary>Draw the headset, controllers and trackers.</summary>
        public bool ShowDevices { get => GetValue(ShowDevicesProperty); set => SetValue(ShowDevicesProperty, value); }

        /// <summary>Draw the headset's model among the devices (off by default: it covers the avatar's face).</summary>
        public bool ShowHeadset { get => GetValue(ShowHeadsetProperty); set => SetValue(ShowHeadsetProperty, value); }

        /// <summary>Draw the play area's outline on the floor.</summary>
        public bool ShowPlayArea
        {
            get => GetValue(ShowPlayAreaProperty);
            set => SetValue(ShowPlayAreaProperty, value);
        }

        /// <summary>Draw the base stations with their field of view.</summary>
        public bool ShowBaseStations
        {
            get => GetValue(ShowBaseStationsProperty);
            set => SetValue(ShowBaseStationsProperty, value);
        }

        /// <summary>Show the mouse hint while the pointer is over the view or the view is empty.</summary>
        public bool ShowHint { get => GetValue(ShowHintProperty); set => SetValue(ShowHintProperty, value); }

        /// <summary>
        ///     Keep the camera's target over the main actor's hips (on by default). A pan shifts the view beside the actor
        ///     and keeps following; framing centres it again.
        /// </summary>
        public bool Follow { get => GetValue(FollowProperty); set => SetValue(FollowProperty, value); }

        /// <summary>Guides of the main actor: a ring under each foot, filled while it is planted (<see cref="ActorGuides" />).</summary>
        public bool ShowContacts
        {
            get => GetValue(ShowContactsProperty);
            set => SetValue(ShowContactsProperty, value);
        }

        /// <summary>The outline of the planted feet, tinted by whether the main actor's centre of mass is over it.</summary>
        public bool ShowBalance
        {
            get => GetValue(ShowBalanceProperty);
            set => SetValue(ShowBalanceProperty, value);
        }

        /// <summary>An arrow on the floor in the direction the main actor faces.</summary>
        public bool ShowFacing { get => GetValue(ShowFacingProperty); set => SetValue(ShowFacingProperty, value); }

        /// <summary>The frame's motion path and footprints (<see cref="ViewFrame.Path" />).</summary>
        public bool ShowPath { get => GetValue(ShowPathProperty); set => SetValue(ShowPathProperty, value); }

        /// <summary>The view info: the view's name, the frame, the main actor's position, facing and speed, the grid.</summary>
        public bool ShowInfo { get => GetValue(ShowInfoProperty); set => SetValue(ShowInfoProperty, value); }

        /// <summary>The axis gizmo in the top-right corner: a click on an axis looks from that side.</summary>
        public bool ShowAxisGizmo
        {
            get => GetValue(ShowAxisGizmoProperty);
            set => SetValue(ShowAxisGizmoProperty, value);
        }

        /// <summary>Top of the view info, in device-independent pixels (below what the host puts in that corner).</summary>
        public double InfoTop { get => GetValue(InfoTopProperty); set => SetValue(InfoTopProperty, value); }

        /// <summary>Top of the axis gizmo, in device-independent pixels (below what the host puts in that corner).</summary>
        public double AxisGizmoTop
        {
            get => GetValue(AxisGizmoTopProperty);
            set => SetValue(AxisGizmoTopProperty, value);
        }

        /// <summary>Multisampling of the mesh: 0 (off, the default: the preview shares the GPU with VR), 2, 4 or 8.</summary>
        public int Msaa { get => GetValue(MsaaProperty); set => SetValue(MsaaProperty, value); }

        /// <summary>Frames per second while <see cref="Animating" /> (the app lowers it while recording).</summary>
        public double FrameCap { get => GetValue(FrameCapProperty); set => SetValue(FrameCapProperty, value); }

        /// <summary>
        ///     While true the view raises <see cref="FrameTick" /> once per display frame, limited by <see cref="FrameCap" />.
        ///     Set it while playing or showing live devices; clear it when paused. No tick happens while it is false.
        /// </summary>
        public bool Animating { get => GetValue(AnimatingProperty); set => SetValue(AnimatingProperty, value); }

        /// <summary>
        ///     Every colour and the font of the view; null for the built-in dark theme. After changing fields of the same
        ///     instance call <see cref="RequestFrame" />.
        /// </summary>
        public ViewportTheme ViewTheme
        {
            get => GetValue(ViewThemeProperty);
            set => SetValue(ViewThemeProperty, value);
        }

        /// <summary>The orbit camera. After changing it from code call <see cref="RequestFrame" />.</summary>
        public ViewCamera Camera { get; } = new();

        /// <summary>Frame counters.</summary>
        public ViewportStats Stats { get; } = new();

        /// <summary>The frame on screen. Read-only: tools use it for picking.</summary>
        public ViewFrame Frame { get; private set; } = new();

        /// <summary>Requests an on-screen redraw when a frame is submitted.</summary>
        public bool RedrawOnSubmit { get; set; } = true;

        /// <summary>The active tool: it gets pointer and key events before the camera and draws over the scene. Null for none.</summary>
        public IViewportTool Tool
        {
            get => _tool;
            set
            {
                if (_tool == value) return;
                _tool = value;
                if (_drag == Drag.Tool) _drag = Drag.None;
                RequestFrame();
            }
        }

        ViewportTheme ThemeNow => ViewTheme ?? _defaultTheme;

        // ---------------------------------------------------------------- input

        bool ICustomHitTest.HitTest(Point point)
        {
            return true;
            // the whole rectangle takes the pointer, though Avalonia draws nothing here itself
        }

        /// <summary>
        ///     Raised on the UI thread before a paced frame, with the time since the previous tick: advance the playhead and
        ///     submit here.
        /// </summary>
        public event Action<TimeSpan> FrameTick;

        /// <summary>Raised after the user or <see cref="FrameAll" /> moved the camera.</summary>
        public event Action CameraChanged;

        /// <summary>Draws over the scene for every frame, without taking input.</summary>
        public event Action<ViewportControl, OverlayList> DrawOverlay;

        // ---------------------------------------------------------------- frames

        /// <summary>A cleared frame to fill and <see cref="Submit" />. Frames are recycled, so steady playback allocates nothing.</summary>
        public ViewFrame RentFrame()
        {
            var f = _pool.Count > 0 ? _pool.Pop() : new ViewFrame();
            f.Clear();
            return f;
        }

        /// <summary>Shows a frame and requests a draw. The frame belongs to the view from here on.</summary>
        public void Submit(ViewFrame frame)
        {
            if (frame == null) throw new ArgumentNullException(nameof(frame));
            if (frame != Frame)
            {
                if (_pool.Count < 4) _pool.Push(Frame);
                Frame = frame;
            }

            if (RedrawOnSubmit) RequestFrame();
        }

        /// <summary>Redraws once.</summary>
        public void RequestFrame()
        {
            RequestNextFrameRendering();
        }

        /// <summary>Captures the next drawn frame (and requests one). The callback runs on the UI thread.</summary>
        public void Capture(Action<ViewportImage> done)
        {
            _capture = done ?? throw new ArgumentNullException(nameof(done));
            RequestFrame();
        }

        protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
        {
            base.OnPropertyChanged(change);
            var p = change.Property;
            if (p == AnimatingProperty)
            {
                if (Animating)
                {
                    _pacer.Reset();
                    QueueDisplayFrame();
                }
            }
            else if (p == ShowMeshProperty || p == ShowSkeletonProperty || p == ShowDevicesProperty ||
                     p == ShowHeadsetProperty || p == ShowPlayAreaProperty
                     || p == ShowBaseStationsProperty || p == ShowHintProperty || p == FollowProperty ||
                     p == MsaaProperty || p == ViewThemeProperty || p == ShowContactsProperty ||
                     p == ShowBalanceProperty || p == ShowFacingProperty ||
                     p == ShowPathProperty || p == ShowInfoProperty || p == ShowAxisGizmoProperty ||
                     p == InfoTopProperty || p == AxisGizmoTopProperty)
                RequestFrame();
        }

        protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
        {
            base.OnAttachedToVisualTree(e);
            _top = TopLevel.GetTopLevel(this);
            if (Animating || _settling) QueueDisplayFrame();
        }

        protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
        {
            _top = null;
            _displayFrameQueued = false;
            base.OnDetachedFromVisualTree(e);
        }

        // ---------------------------------------------------------------- pacing

        void QueueDisplayFrame()
        {
            if (_displayFrameQueued || _top == null) return;
            _displayFrameQueued = true;
            _top.RequestAnimationFrame(_onDisplayFrame);
        }

        void OnDisplayFrame(TimeSpan _)
        {
            _displayFrameQueued = false;
            if (_top == null) return;
            if (Animating)
            {
                if (_pacer.Tick(_clock.Elapsed.TotalSeconds, FrameCap, out double elapsed))
                {
                    try { FrameTick?.Invoke(TimeSpan.FromSeconds(elapsed)); }
                    catch (Exception ex)
                    {
                        if (!_tickFailed)
                        {
                            _tickFailed = true;
                            AppLog.Error("3D view frame tick: " + ex);
                        }
                    }

                    if (_settling) RequestFrame();
                }
            }
            else if (_settling) RequestFrame();

            if (Animating || _settling) QueueDisplayFrame();
        }

        // ---------------------------------------------------------------- drawing

        protected override void OnOpenGlInit(GlInterface gl)
        {
            try
            {
                _renderer = new SceneRenderer(GL.GetApi(gl.GetProcAddress));
                _draw.Atlas.Dirty = true;
                Stats.GlVersion = _renderer.Version;
                Stats.Adapter = _renderer.Adapter;
            }
            catch (Exception ex)
            {
                _renderer = null;
                AppLog.Error("3D view: OpenGL could not be set up: " + ex.Message);
            }
        }

        protected override void OnOpenGlDeinit(GlInterface gl)
        {
            try { _renderer?.Dispose(); }
            catch (Exception ex) { AppLog.Warn("3D view: freeing OpenGL objects: " + ex.Message); }

            _renderer = null;
        }

        protected override void OnOpenGlLost()
        {
            _renderer = null;
            // the context is gone and its objects with it
        }

        protected override void OnOpenGlRender(GlInterface gl, int fb)
        {
            if (_renderer == null) return;
            long allocated = GC.GetAllocatedBytesForCurrentThread(), started = Stopwatch.GetTimestamp();
            double scaling = _top?.RenderScaling ?? 1.0;
            int width = Math.Max(1, (int)(Bounds.Width * scaling)),
                height = Math.Max(1, (int)(Bounds.Height * scaling));
            double now = _clock.Elapsed.TotalSeconds;
            MeasureFps(now);
            var theme = ThemeNow;
            var toggles = new ViewToggles
            {
                Fps = (float)_fps,
                Mesh = ShowMesh,
                Skeleton = ShowSkeleton,
                Devices = ShowDevices,
                Headset = ShowHeadset,
                PlayArea = ShowPlayArea,
                BaseStations = ShowBaseStations,
                Hint = ShowHint,
                Contacts = ShowContacts,
                Balance = ShowBalance,
                Facing = ShowFacing,
                Path = ShowPath,
                Info = ShowInfo,
                AxisGizmo = ShowAxisGizmo,
                View = View,
                InfoTop = (float)InfoTop,
                NavTop = (float)AxisGizmoTop,
                NavHot = _navHot,
                NavOver = _navOver
            };

            Camera.SetViewport((float)Bounds.Width, (float)Bounds.Height);
            bool more = FollowMainActor(now);
            bool easing = BeginEase(now);
            more |= easing;
            _draw.Atlas.SetFamily(theme.FontFamily);
            more |= _draw.Atlas.BeginFrame();
            _draw.Batch.Clear();
            _draw.Batch.Scale = _draw.Scale = (float)scaling;
            _draw.Msaa = Msaa;
            _builder.BuildScene(_draw, Frame, Camera, theme, toggles);
            _overlay.Bind(_draw.Batch, _draw.Atlas, Camera);
            try
            {
                DrawOverlay?.Invoke(this, _overlay);
                _tool?.Draw(this, _overlay);
            }
            catch (Exception ex) { AppLog.Error("3D view overlay: " + ex.Message); }

            _builder.BuildChrome(_draw, Frame, Camera, theme, toggles, _pointerOver);
            _renderer.Render(_draw, width, height, (uint)fb, false);
            if (easing) EndEase();

            if (_capture != null)
            {
                var done = _capture;
                _capture = null;
                var image = new ViewportImage { Width = width, Height = height, Rgba = new byte[width * height * 4] };
                _renderer.ReadPixels(image.Rgba);
                gl.BindFramebuffer((int)FramebufferTarget.Framebuffer, fb);
                done(image);
            }

            Stats.FramesDrawn++;
            Stats.Triangles = _renderer.LastTriangles;
            Stats.LastFrameGapMs = double.IsNaN(_lastDrawTime) ? 0 : (now - _lastDrawTime) * 1000.0;
            _lastDrawTime = now;
            Stats.LastFrameCpuMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            Stats.LastFrameAllocatedBytes = GC.GetAllocatedBytesForCurrentThread() - allocated;

            _settling = more;
            if (more) QueueDisplayFrame();
        }

        /// <summary>The playback rate for the view info: frames per second while animating, over about half a second.</summary>
        void MeasureFps(double now)
        {
            double gap = now - _lastDrawTime;
            if (!Animating) _fps = 0;
            else if (gap > 0 && gap < 0.5)
                _fps = _fps <= 0 ? 1 / gap : _fps + (1 / gap - _fps) * (1 - Math.Exp(-gap / 0.5));
        }

        /// <summary>
        ///     Eases the camera's target towards the main actor's hips (on the floor plane), as the previous view did on each
        ///     of its paints. Returns true while it has not arrived, so a paused view keeps drawing until it has.
        /// </summary>
        bool FollowMainActor(double now)
        {
            if (!Follow) return false;
            var actor = Frame.Main;
            if (actor == null) return false;
            int hips = SkeletonLayout.For(actor.Profile).Hips;
            if (hips < 0) return false;
            var h = actor.NodePos[hips];
            var target = Camera.Target;
            var goal = new Vec3(h.x + _followOffset.x, target.y, h.z + _followOffset.z);
            float off = (goal - target).Length;
            if (off < 1e-4f) return false;
            // 15 % of the way per 60 Hz frame, whatever the real frame time
            double dt = double.IsNaN(_lastDrawTime) ? 1.0 / 60 : Math.Min(0.1, Math.Max(0, now - _lastDrawTime));
            float k = 1f - (float)Math.Pow(0.85, dt * 60.0);
            if (off * (1f - k) < 0.001f)
            {
                Camera.Target = goal;
                return false;
            }

            Camera.Target = Vec3.Lerp(target, goal, k);
            return true;
        }

        // ---------------------------------------------------------------- camera

        /// <summary>Perspective (orbit), or a parallel view from the front, the right or the top.</summary>
        public ViewPreset View { get; private set; }

        /// <summary>The view preset changed (picked, or left by orbiting).</summary>
        public event Action ViewChanged;

        float _perspYaw, _perspPitch;

        /// <summary>
        ///     Switches to a view: Front looks along -Z (at the front of an avatar facing +Z), Side at its right side, Top
        ///     straight down with forward up; Back, Left and Bottom from the opposite sides. Perspective goes back to the
        ///     orbit angle used before.
        /// </summary>
        public void SetView(ViewPreset view)
        {
            if (view == View) return;
            // the change eases from where the camera looks on screen now, also in the middle of another one
            ShownAngles(_clock.Elapsed.TotalSeconds, out float fromYaw, out float fromPitch, out bool fromOrtho);
            if (View == ViewPreset.Perspective)
            {
                _perspYaw = Camera.Yaw;
                _perspPitch = Camera.Pitch;
            }

            View = view;
            Camera.Orthographic = view != ViewPreset.Perspective;
            if (view == ViewPreset.Perspective) Camera.LookFrom(_perspYaw, _perspPitch);
            else
            {
                (float yaw, float pitch) = PresetAngles(view);
                Camera.LookFrom(yaw, pitch);
            }

            float turn = ((Camera.Yaw - fromYaw) % 360 + 540) % 360 - 180;
            _ease = new Ease
            {
                Active = _top != null,
                Start = _clock.Elapsed.TotalSeconds,
                FromYaw = fromYaw,
                FromPitch = fromPitch,
                ToYaw = fromYaw + turn,
                ToPitch = Camera.Pitch,
                FromOrtho = fromOrtho
            };
            ViewChanged?.Invoke();
            OnCameraChanged();
        }

        /// <summary>How far an ease has come at a time: 0 to 1 eased in and out, or -1 when none is running.</summary>
        float EaseAt(double now)
        {
            if (!_ease.Active) return -1;
            double k = (now - _ease.Start) / ViewEase;
            if (k < 0 || k >= 1) return -1;
            return (float)(k * k * (3 - 2 * k));
        }

        /// <summary>Where the camera looks on screen at a time: on the way of a running ease, else its own angles.</summary>
        void ShownAngles(double now, out float yaw, out float pitch, out bool orthographic)
        {
            float t = EaseAt(now);
            if (t < 0)
            {
                yaw = Camera.Yaw;
                pitch = Camera.Pitch;
                orthographic = Camera.Orthographic;
                return;
            }

            yaw = _ease.FromYaw + (_ease.ToYaw - _ease.FromYaw) * t;
            pitch = _ease.FromPitch + (_ease.ToPitch - _ease.FromPitch) * t;
            orthographic = _ease.FromOrtho && Camera.Orthographic;
        }

        /// <summary>
        ///     While a change of view eases, turns the camera to where it is on the way for this draw (perspective unless
        ///     both ends are parallel). The camera keeps its real angles between draws: <see cref="EndEase" /> puts them back.
        ///     False when nothing eases.
        /// </summary>
        bool BeginEase(double now)
        {
            if (EaseAt(now) < 0)
            {
                _ease.Active = false;
                return false;
            }

            _ease.SavedYaw = Camera.Yaw;
            _ease.SavedPitch = Camera.Pitch;
            _ease.SavedOrtho = Camera.Orthographic;
            ShownAngles(now, out float yaw, out float pitch, out bool orthographic);
            Camera.LookFrom(yaw, pitch);
            Camera.Orthographic = orthographic;
            return true;
        }

        void EndEase()
        {
            Camera.LookFrom(_ease.SavedYaw, _ease.SavedPitch);
            Camera.Orthographic = _ease.SavedOrtho;
        }

        /// <summary>Heading and elevation in degrees a parallel view looks from (Top with forward up).</summary>
        internal static (float yaw, float pitch) PresetAngles(ViewPreset view)
        {
            return view switch
            {
                ViewPreset.Side => (90, 0),
                ViewPreset.Top => (180, 90),
                ViewPreset.Back => (180, 0),
                ViewPreset.Left => (-90, 0),
                ViewPreset.Bottom => (0, -90),
                _ => (0, 0)
            };
        }

        /// <summary>Frames the main actor and follows it again, or frames every device when there is no actor.</summary>
        public void FrameAll()
        {
            var actor = Frame.Main;
            var layout = actor == null ? null : SkeletonLayout.For(actor.Profile);
            if (layout != null && layout.Hips >= 0)
            {
                var h = actor.NodePos[layout.Hips];
                Camera.Target = new Vec3(h.x, Math.Max(0.4f, layout.EyeHeight * 0.55f), h.z);
                Camera.Distance = Math.Max(1.2f, layout.EyeHeight * 2.6f);
                _followOffset = Vec3.Zero;
                Follow = true;
                OnCameraChanged();
            }
            else FrameDevices();
        }

        /// <summary>Tracks which part of the axis gizmo the pointer is over; true while it is over the gizmo.</summary>
        bool HoverAxisGizmo(Vector2 p)
        {
            bool over = ShowAxisGizmo && NavGizmo.Over(Camera, (float)AxisGizmoTop, p);
            int hot = over ? NavGizmo.Hit(Camera, (float)AxisGizmoTop, p) : -1;
            if (over == _navOver && hot == _navHot) return over;
            if ((hot >= 0) != (_navHot >= 0)) Cursor = hot >= 0 ? new Cursor(StandardCursorType.Hand) : Cursor.Default;
            _navOver = over;
            _navHot = hot;
            RequestFrame();
            return over;
        }

        /// <summary>
        ///     Frames every SteamVR device shown (the headset even with its model off) and the play area. False when there is
        ///     nothing to frame.
        /// </summary>
        public bool FrameDevices()
        {
            var toggles = new ViewToggles
                { Devices = ShowDevices, Headset = ShowHeadset, BaseStations = ShowBaseStations };
            bool any = false;
            Vec3 lo = default, hi = default;

            void Add(Vec3 p)
            {
                if (!any)
                {
                    lo = hi = p;
                    any = true;
                    return;
                }

                lo = new Vec3(Math.Min(lo.x, p.x), Math.Min(lo.y, p.y), Math.Min(lo.z, p.z));
                hi = new Vec3(Math.Max(hi.x, p.x), Math.Max(hi.y, p.y), Math.Max(hi.z, p.z));
            }

            foreach (var m in Frame.Markers)
                if (m.IsDevice && (toggles.Shows(m.Kind) || m.Kind == MarkerKind.Headset))
                    Add(m.Pose.pos);
            if (ShowPlayArea)
                foreach (var p in Frame.PlayArea)
                    Add(p);
            if (!any) return false;
            var c = (lo + hi) * 0.5f;
            float extent = Math.Max(Math.Max(hi.x - lo.x, hi.z - lo.z), hi.y);
            Camera.Target = new Vec3(c.x, Math.Max(0.6f, c.y * 0.8f), c.z);
            Camera.Distance = MathX.Clamp(extent * 1.5f + 1.2f, 2.5f, 25f);
            if (View == ViewPreset.Perspective) Camera.Pitch = Math.Max(Camera.Pitch, 20);
            Follow = false;
            OnCameraChanged();
            return true;
        }

        void OnCameraChanged()
        {
            RequestFrame();
            CameraChanged?.Invoke();
        }

        /// <summary>
        ///     Index in <see cref="ViewFrame.Markers" /> of the shown marker nearest to a screen point within radius pixels,
        ///     or -1.
        /// </summary>
        public int PickMarker(Vector2 screen, float radius)
        {
            var toggles = new ViewToggles
                { Devices = ShowDevices, Headset = ShowHeadset, BaseStations = ShowBaseStations };
            int best = -1;
            float bestD = radius * radius;
            for (int i = 0; i < Frame.Markers.Count; i++)
            {
                var m = Frame.Markers[i];
                if (!toggles.Shows(m.Kind) || !Camera.Project(m.Pose.pos, out var s)) continue;
                float d = Vector2.DistanceSquared(s, screen);
                if (d <= bestD)
                {
                    bestD = d;
                    best = i;
                }
            }

            return best;
        }

        ViewPointer Pointer(PointerEventArgs e, MouseButton button, int clicks = 0)
        {
            var p = e.GetPosition(this);
            return new ViewPointer(new Vector2((float)p.X, (float)p.Y), button, e.KeyModifiers, clicks);
        }

        protected override void OnPointerPressed(PointerPressedEventArgs e)
        {
            base.OnPointerPressed(e);
            Focus();
            if (_drag != Drag.None) return; // a second button during a drag
            var button = e.GetCurrentPoint(this).Properties.PointerUpdateKind.GetMouseButton();
            var ev = Pointer(e, button, e.ClickCount);
            if (button == MouseButton.Left && ShowAxisGizmo && NavGizmo.Over(Camera, (float)AxisGizmoTop, ev.Position))
            {
                // the gizmo comes before tools: a click on an axis picks a view, on the backdrop the perspective
                // view; a drag on it orbits
                int axis = NavGizmo.Hit(Camera, (float)AxisGizmoTop, ev.Position);
                _navPressed = axis >= 0 ? axis : NavGizmo.Backdrop;
                _drag = Drag.Orbit;
                _last = _pressedAt = ev.Position;
                e.Pointer.Capture(this);
                e.Handled = true;
                return;
            }

            if (_tool != null && _tool.PointerPressed(this, ev))
            {
                _drag = Drag.Tool;
                e.Pointer.Capture(this);
                e.Handled = true;
                RequestFrame();
                return;
            }

            if (button == MouseButton.Left && e.ClickCount == 2)
            {
                FrameAll();
                e.Handled = true;
                return;
            }

            if (button != MouseButton.Left && button != MouseButton.Right && button != MouseButton.Middle) return;
            _drag = button == MouseButton.Left ? Drag.Orbit : Drag.Pan;
            _last = ev.Position;
            e.Pointer.Capture(this);
            e.Handled = true;
        }

        protected override void OnPointerMoved(PointerEventArgs e)
        {
            base.OnPointerMoved(e);
            var ev = Pointer(e, MouseButton.None);
            if (_drag == Drag.None && HoverAxisGizmo(ev.Position)) return;
            if (_drag == Drag.Tool || (_drag == Drag.None && _tool != null))
            {
                _tool?.PointerMoved(this, ev);
                if (_drag == Drag.Tool) RequestFrame();
                return;
            }

            if (_drag == Drag.None) return;
            if (_navPressed >= 0)
            {
                // a click on the gizmo until the pointer has really moved
                if (Vector2.Distance(ev.Position, _pressedAt) < 4) return;
                _navPressed = -1;
            }
            // the previous view measured drags in device pixels: keep its feel at any display scaling
            float scaling = (float)(_top?.RenderScaling ?? 1.0);
            float dx = (ev.Position.X - _last.X) * scaling, dy = (ev.Position.Y - _last.Y) * scaling;
            _last = ev.Position;
            if (_drag == Drag.Orbit)
            {
                _ease.Active = false;
                if (View != ViewPreset.Perspective)
                {
                    // orbiting leaves the parallel view where it is
                    View = ViewPreset.Perspective;
                    Camera.Orthographic = false;
                    Camera.Pitch = Math.Min(Camera.Pitch, 85f); // back inside the orbit's range after Top
                    ViewChanged?.Invoke();
                }

                Camera.Yaw += dx * OrbitYaw;
                Camera.Pitch += dy * OrbitPitch;
            }
            else
            {
                float k = Camera.Distance * PanRate;
                var moved = Camera.Up * (dy * k) - Camera.Right * (dx * k);
                Camera.Target = Camera.Target + moved;
                // following goes on, keeping the actor where the pan put it
                _followOffset += new Vec3(moved.x, 0, moved.z);
            }

            OnCameraChanged();
        }

        protected override void OnPointerReleased(PointerReleasedEventArgs e)
        {
            base.OnPointerReleased(e);
            int pressed = _navPressed;
            _navPressed = -1;
            EndDrag(e, e.InitialPressMouseButton);
            e.Pointer.Capture(null);
            var next = pressed < 0 ? null : NavGizmo.Target(pressed == NavGizmo.Backdrop ? -1 : pressed, true, View);
            if (next != null) SetView(next.Value);
        }

        protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
        {
            base.OnPointerCaptureLost(e);
            _navPressed = -1;
            if (_drag == Drag.Tool)
            {
                _drag = Drag.None;
                _tool?.PointerReleased(this, new ViewPointer(_last, MouseButton.None, KeyModifiers.None));
                RequestFrame();
            }

            _drag = Drag.None;
        }

        void EndDrag(PointerEventArgs e, MouseButton button)
        {
            var drag = _drag;
            _drag = Drag.None;
            if (drag != Drag.Tool) return;
            _tool?.PointerReleased(this, Pointer(e, button));
            RequestFrame();
        }

        protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
        {
            base.OnPointerWheelChanged(e);
            if (e.Delta.Y == 0) return;
            Camera.Distance *= (float)Math.Pow(ZoomStep, e.Delta.Y);
            e.Handled = true;
            OnCameraChanged();
        }

        protected override void OnPointerEntered(PointerEventArgs e)
        {
            base.OnPointerEntered(e);
            _pointerOver = true;
            if (ShowHint) RequestFrame();
        }

        protected override void OnPointerExited(PointerEventArgs e)
        {
            base.OnPointerExited(e);
            _pointerOver = false;
            if (_navOver || _navHot >= 0)
            {
                if (_navHot >= 0) Cursor = Cursor.Default;
                _navOver = false;
                _navHot = -1;
                RequestFrame();
            }

            if (ShowHint) RequestFrame();
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (_tool != null && _tool.KeyDown(this, e.Key, e.KeyModifiers))
            {
                e.Handled = true;
                RequestFrame();
                return;
            }

            base.OnKeyDown(e);
        }

        enum Drag { None, Orbit, Pan, Tool }

        /// <summary>A change of view easing on screen, and the camera's real angles while a draw shows it on the way.</summary>
        struct Ease
        {
            public bool Active, FromOrtho, SavedOrtho;
            public double Start;
            public float FromYaw, FromPitch, ToYaw, ToPitch, SavedYaw, SavedPitch;
        }
    }

    /// <summary>How the 3D view looks at the scene: Side is the right side; Back, Left and Bottom come from the axis gizmo.</summary>
    public enum ViewPreset { Perspective, Front, Side, Top, Back, Left, Bottom }
}
