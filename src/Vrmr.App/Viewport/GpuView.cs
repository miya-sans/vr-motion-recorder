using System;
using System.Collections.Generic;
using System.Numerics;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using VRMR.Render;

namespace VRMR.App.Viewport
{
    using Key = Avalonia.Input.Key;
    using RenderMarker = Marker;
    using RenderKind = Render.MarkerKind;

    /// <summary>
    ///     The app's 3D view: the render project's GPU control behind the app's <see cref="IViewport" /> seam. It copies the
    ///     <see cref="ViewScene" /> into a render frame whenever the scene changed, loads the avatar's mesh in the background,
    ///     maps the app's theme tokens to the view's colours and lends the placement tool the renderer's gizmo.
    /// </summary>
    public sealed class GpuView : ViewportControl, IViewport
    {
        /// <summary>How many avatar meshes stay loaded (the open take's and the one worn live).</summary>
        const int MeshesKept = 2;

        readonly GizmoTool _gizmoTool;

        readonly List<MeshEntry> _meshes = new();
        IViewportTool _appTool;
        DeviceModels _deviceModels;
        bool[] _hidden;
        MeshModel _hiddenFor;
        IReadOnlyList<string> _hiddenNames;
        long _use;

        public GpuView()
        {
            _gizmoTool = new GizmoTool(this);
            ShowHint = false; // the help sheet (F1) lists the mouse; the corner belongs to the panel buttons
            ActualThemeVariantChanged += (o, e) => ApplyTheme();
        }

        /// <summary>
        ///     The names of an avatar's meshes the user hid (Take → Body → Meshes); asked for every scene change. The
        ///     same list is returned until it changes.
        /// </summary>
        public Func<AvatarProfile, IReadOnlyList<string>> HiddenMeshes { get; set; }

        /// <summary>The host-owned mesh cache used by the preview.</summary>
        public AvatarMeshLoader Meshes { get; set; } = new(SkiaTextureDecoder.Decode);

        /// <summary>The devices' own SteamVR models, or null for simple shapes only.</summary>
        public DeviceModels DeviceModels
        {
            get => _deviceModels;
            set
            {
                _deviceModels?.Loaded -= SceneChanged;
                _deviceModels = value;
                value?.Loaded += SceneChanged;
            }
        }

        public ViewScene Scene { get; } = new();
        public ViewOptions Options { get; } = new();
        public long FramesDrawn => Stats.FramesDrawn;

        IViewportTool IViewport.Tool
        {
            get => _appTool;
            set
            {
                _appTool = value;
                _gizmoTool.Tool = value;
                Tool = value == null ? null : _gizmoTool;
            }
        }

        public bool Project(Vec3 world, out Point screen)
        {
            bool ok = Camera.Project(world, out var s);
            screen = new Point(s.X, s.Y);
            return ok;
        }

        public void Unproject(Point screen, out Vec3 origin, out Vec3 direction)
        {
            Camera.Ray(new Vector2((float)screen.X, (float)screen.Y), out origin, out direction);
        }

        // ------------------------------------------------------------------------------------------ scene -> frame

        /// <summary>Copies the scene and the options into a frame and shows it.</summary>
        public void SceneChanged()
        {
            var s = Scene;
            var o = Options;
            ShowMesh = o.Mesh && !o.Recording;
            ShowSkeleton = o.Skeleton || o.Recording;
            ShowDevices = o.Devices;
            ShowHeadset = o.Headset;
            ShowPlayArea = o.PlayArea;
            ShowBaseStations = o.BaseStations;
            // while recording the view stays light: no guides
            ShowContacts = o.Contacts && !o.Recording;
            ShowBalance = o.Balance && !o.Recording;
            ShowFacing = o.Facing && !o.Recording;
            ShowPath = o.Path && !o.Recording;
            ShowInfo = o.Info && !o.Recording;

            var f = RentFrame();
            var p = s.Profile;
            if (p != null && s.NodePos.Length == p.Nodes.Count)
            {
                var model = ShowMesh ? MeshFor(p) : null;
                var a = f.AddActor(p, model);
                Array.Copy(s.NodePos, a.NodePos, s.NodePos.Length);
                Array.Copy(s.NodeRot, a.NodeRot, s.NodeRot.Length);
                a.Scale = s.MeshScale;
                a.Guides = s.Guides;
                f.Path.AddRange(s.Path);
                f.PathNow = s.PathNow;
                f.PathTick = s.PathTick;
                f.Footprints.AddRange(s.Footprints);
                if (model != null)
                {
                    if (s.FaceWeights != null)
                        foreach (var kv in s.FaceWeights)
                            a.Face.Set(kv.Key, kv.Value);
                    a.HiddenParts = HiddenParts(model, p);
                }

                for (int i = 0; o.Ghosts && !o.Recording && i < s.GhostCount; i++)
                {
                    var ghost = f.AddActor(p, null);
                    Array.Copy(s.GhostPos[i], ghost.NodePos, ghost.NodePos.Length);
                    ghost.Style = ActorStyle.Ghost;
                    ghost.FigureColor = (ViewTheme?.TextDim ?? new Rgba(148, 152, 166)).WithAlpha(110);
                }
            }

            var theme = ViewTheme;
            foreach (var m in s.Markers)
                f.Markers.Add(new RenderMarker
                {
                    Kind = KindOf(m.Kind), Pose = m.Pose, Color = TintColor(m.Tint, theme), Label = m.Label,
                    Faded = m.Faded, Size = m.Size, NoDropLine = m.NoDropLine,
                    Model = m.Kind >= MarkerKind.Headset ? _deviceModels?.For(m.RenderModel) : null,
                    FovLeft = m.FovL, FovRight = m.FovR, FovTop = m.FovT, FovBottom = m.FovB
                });
            if (s.PlayArea != null) f.PlayArea.AddRange(s.PlayArea);
            f.InfoFrame = s.InfoFrame;
            f.InfoLastFrame = s.InfoLastFrame;
            f.Recording = o.Recording;
            Submit(f);
        }

        /// <summary>Raised on the UI thread when an avatar's mesh finished loading (the mesh list in the settings refreshes).</summary>
        public event Action MeshLoaded;

        internal Task PendingSceneMesh
        {
            get
            {
                if (!ShowMesh || Scene.Profile == null) return null;
                foreach (var entry in _meshes)
                    if (entry.Profile == Scene.Profile) return entry.Ready.Task;
                return null;
            }
        }

        protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
        {
            base.OnAttachedToVisualTree(e);
            Camera.SetViewport((float)Math.Max(1, Bounds.Width), (float)Math.Max(1, Bounds.Height));
            ApplyTheme();
        }

        protected override void OnSizeChanged(SizeChangedEventArgs e)
        {
            base.OnSizeChanged(e);
            // tools and tests project points between draws: keep the camera's idea of the view's size current
            Camera.SetViewport((float)Math.Max(1, e.NewSize.Width), (float)Math.Max(1, e.NewSize.Height));
        }

        static RenderKind KindOf(MarkerKind kind)
        {
            return kind switch
            {
                MarkerKind.Camera => RenderKind.Camera,
                MarkerKind.VrcPose => RenderKind.Axes,
                MarkerKind.Headset => RenderKind.Headset,
                MarkerKind.Controller => RenderKind.Controller,
                MarkerKind.Tracker => RenderKind.Tracker,
                MarkerKind.BaseStation => RenderKind.BaseStation,
                _ => RenderKind.Point
            };
        }

        Rgba TintColor(MarkerTint tint, ViewportTheme theme)
        {
            return tint switch
            {
                MarkerTint.Accent => Token("AccentBrush", theme.Text),
                MarkerTint.Head => theme.Text,
                MarkerTint.Left => theme.BoneLeft,
                MarkerTint.Right => theme.BoneRight,
                MarkerTint.Tracker or MarkerTint.Camera => Token("WarningBrush", theme.Text),
                MarkerTint.VrcPose => Token("VrcPoseBrush", theme.Text),
                MarkerTint.Station => Token("StationBrush", theme.TextDim),
                _ => theme.TextDim
            };
        }

        // ------------------------------------------------------------------------------------------ meshes

        /// <summary>The avatar's mesh when it is loaded; otherwise starts loading it and returns null (the bones show meanwhile).</summary>
        MeshModel MeshFor(AvatarProfile profile)
        {
            MeshEntry entry = null;
            foreach (var e in _meshes)
                if (e.Profile == profile)
                {
                    entry = e;
                    break;
                }

            if (entry == null)
            {
                entry = new MeshEntry { Profile = profile };
                _meshes.Add(entry);
                var loading = entry;
                Task.Run(() =>
                {
                    MeshModel model = null;
                    try
                    {
                        // the built-in mannequin has a mesh of its own; every other avatar's comes from its model file
                        var mannequin = MannequinMesh.For(profile);
                        model = mannequin != null
                            ? MeshModel.Create(mannequin)
                            : MeshModel.Create(Meshes.ForProfile(profile));
                    }
                    catch (Exception ex) { AppLog.Warn("Avatar mesh for the 3D view: " + ex.Message); }

                    Dispatcher.UIThread.Post(() =>
                    {
                        loading.Model = model;
                        try
                        {
                            if (!_meshes.Contains(loading))
                            {
                                model?.Dispose();
                                return;
                            }

                            if (Scene.Profile == profile) SceneChanged();
                            MeshLoaded?.Invoke();
                        }
                        finally { loading.Ready.TrySetResult(); }
                    });
                });
            }

            entry.Used = ++_use;
            // forget the meshes of avatars that are not shown any more
            while (_meshes.Count > MeshesKept)
            {
                MeshEntry oldest = null;
                foreach (var e in _meshes)
                    if (e != entry && (oldest == null || e.Used < oldest.Used))
                        oldest = e;
                _meshes.Remove(oldest);
                oldest.Model?.Dispose();
            }

            return entry.Model;
        }

        bool[] HiddenParts(MeshModel model, AvatarProfile profile)
        {
            var names = HiddenMeshes?.Invoke(profile);
            if (names == null || names.Count == 0) return null;
            if (!ReferenceEquals(names, _hiddenNames) || _hiddenFor != model)
            {
                _hiddenNames = names;
                _hiddenFor = model;
                _hidden = model.HiddenParts(names);
            }

            return _hidden;
        }

        // ------------------------------------------------------------------------------------------ theme

        /// <summary>
        ///     A theme colour by its brush key. The colour token behind the brush ("TextBrush" -> "TextColor") is read for
        ///     the current theme variant: a shared brush object does not tell which variant its colour was resolved for.
        /// </summary>
        Rgba Token(string key, Rgba fallback)
        {
            string colorKey = key.EndsWith("Brush", StringComparison.Ordinal)
                ? key.Substring(0, key.Length - 5) + "Color"
                : key;
            if (this.TryFindResource(colorKey, ActualThemeVariant, out object v) && v is Color c)
                return new Rgba(c.R, c.G, c.B, c.A);
            if (this.TryFindResource(key, ActualThemeVariant, out v) && v is ISolidColorBrush solid)
            {
                c = solid.Color;
                return new Rgba(c.R, c.G, c.B, c.A);
            }

            return fallback;
        }

        static Rgba Mix(Rgba a, Rgba b)
        {
            return new Rgba((byte)((a.R + b.R) / 2), (byte)((a.G + b.G) / 2), (byte)((a.B + b.B) / 2));
        }

        /// <summary>Fills the view's colours from the app's theme tokens (again when the theme switches).</summary>
        void ApplyTheme()
        {
            var d = new ViewportTheme();
            var t = new ViewportTheme
            {
                Background = Mix(Token("ViewTopColor", d.Background), Token("ViewBottomColor", d.Background)),
                GridMinor = Token("GridBrush", d.GridMinor),
                GridMajor = Token("BorderBrush", d.GridMajor),
                BoneLeft = Token("LimbLeftBrush", d.BoneLeft),
                BoneRight = Token("LimbRightBrush", d.BoneRight),
                BoneCenter = Token("TextBrush", d.BoneCenter),
                Text = Token("TextBrush", d.Text),
                TextDim = Token("TextSecondaryBrush", d.TextDim),
                TextFaint = Token("TextFaintBrush", d.TextFaint),
                Record = Token("RecordBrush", d.Record),
                GizmoHot = Token("WarningBrush", d.GizmoHot),
                GuideAccent = Token("AccentBrush", d.GuideAccent),
                GuideGood = Token("SuccessBrush", d.GuideGood),
                GuideWarning = Token("WarningBrush", d.GuideWarning),
                GuideAlert = Token("RecordBrush", d.GuideAlert),
                GuidePath = Token("TextSecondaryBrush", d.GuidePath)
            };
            t.OriginX = t.BoneRight.WithAlpha(150);
            t.OriginZ = t.BoneLeft.WithAlpha(150);
            var area = Token("SuccessBrush", d.PlayAreaLine);
            t.PlayAreaLine = area.WithAlpha(150);
            t.PlayAreaFill = area.WithAlpha(22);
            // untextured mesh parts and the secondary bones keep their neutral greys in both themes
            ViewTheme = t;
            if (Scene.Markers.Count > 0) SceneChanged(); // marker colours come from the theme too
        }

        sealed class MeshEntry
        {
            public readonly TaskCompletionSource Ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public MeshModel Model;
            public AvatarProfile Profile;
            public long Used;
        }

        // ------------------------------------------------------------------------------------------ the placement gizmo

        /// <summary>Lends the app's tool (which only knows "a drag moved or turned by this much") the renderer's gizmo.</summary>
        sealed class GizmoTool : Render.IViewportTool
        {
            readonly Gizmo _gizmo = new();
            readonly GpuView _view;

            public IViewportTool Tool;
            GizmoPart _hot;

            public GizmoTool(GpuView view) { _view = view; }

            public bool PointerPressed(ViewportControl view, in ViewPointer e)
            {
                if (e.Button != MouseButton.Left || Tool == null) return false;
                var part = Sync() ? _gizmo.Hit(view.Camera, e.Position) : GizmoPart.None;
                if (part == GizmoPart.None)
                {
                    if (!Tool.Clicked(_view, new Point(e.Position.X, e.Position.Y))) return false;
                    view.RequestFrame();
                    return true;
                }

                _hot = part;
                _gizmo.Begin(view.Camera, part, e.Position);
                Tool.DragStarted();
                return true;
            }

            public void PointerMoved(ViewportControl view, in ViewPointer e)
            {
                if (_gizmo.Active != GizmoPart.None)
                {
                    _gizmo.Delta(view.Camera, e.Position, e.Shift, out var move, out var turn);
                    Tool?.Dragged(move, turn, _gizmo.Degrees);
                    return;
                }

                if (!Sync()) return;
                var hot = _gizmo.Hit(view.Camera, e.Position);
                if (hot == _hot) return;
                _hot = hot;
                _view.Cursor = hot == GizmoPart.None ? Cursor.Default : new Cursor(StandardCursorType.Hand);
                view.RequestFrame();
            }

            public void PointerReleased(ViewportControl view, in ViewPointer e)
            {
                if (_gizmo.Active == GizmoPart.None) return;
                _gizmo.End();
                Tool?.DragEnded();
            }

            public bool KeyDown(ViewportControl view, Key key, KeyModifiers modifiers)
            {
                return Tool != null && Tool.KeyDown(key);
            }

            public void Draw(ViewportControl view, OverlayList overlay)
            {
                var g = Tool?.Gizmo;
                if (g == null) return;
                _gizmo.Center = g.Center; // the tool moves the handle with the drag
                _gizmo.Rotate = g.Rotate;
                var theme = view.ViewTheme ?? new ViewportTheme();
                _gizmo.Draw(view.Camera, overlay, _gizmo.Active != GizmoPart.None ? _gizmo.Active : _hot, theme);
                if (!string.IsNullOrEmpty(g.Status) && view.Camera.Project(g.Center, out var c))
                    overlay.Text(new Vector2(c.X + 14, c.Y + _gizmo.Size * 0.6f), g.Status, theme.Text,
                        theme.OverlaySize);
            }

            bool Sync()
            {
                var g = Tool?.Gizmo;
                if (g == null) return false;
                if (_gizmo.Active == GizmoPart.None) _gizmo.Center = g.Center;
                _gizmo.Rotate = g.Rotate;
                return true;
            }
        }
    }
}
