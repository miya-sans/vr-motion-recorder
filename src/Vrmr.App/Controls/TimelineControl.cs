using System;
using System.Collections.Generic;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using VRMR.App.Services;
using VRMR.App.ViewModels;

namespace VRMR.App.Controls
{
    /// <summary>Theme brushes for custom-drawn controls, looked up by token key and cached until the theme changes.</summary>
    public sealed class ThemeBrushes
    {
        readonly Dictionary<string, IBrush> _cache = new();
        readonly Control _owner;

        public ThemeBrushes(Control owner)
        {
            _owner = owner;
            owner.ActualThemeVariantChanged += (o, e) =>
            {
                _cache.Clear();
                owner.InvalidateVisual();
            };
        }

        public IBrush this[string key]
        {
            get
            {
                if (_cache.TryGetValue(key, out var b)) return b;
                b = _owner.TryFindResource(key, _owner.ActualThemeVariant, out object v) && v is IBrush found
                    ? found
                    : Brushes.Gray;
                _cache[key] = b;
                return b;
            }
        }

        /// <summary>A token colour with another opacity.</summary>
        public IBrush Faded(string key, double opacity)
        {
            string k = key + "@" + opacity.ToString(CultureInfo.InvariantCulture);
            if (_cache.TryGetValue(k, out var b)) return b;
            b = this[key] is ISolidColorBrush s ? new SolidColorBrush(s.Color, opacity) : this[key];
            _cache[k] = b;
            return b;
        }
    }

    /// <summary>
    ///     The take timeline in source time: the whole recording with its trims (darkened), cuts (hatched), a selection,
    ///     the playhead, lanes showing where each kind of data exists, tracker losses, the take's parts, face activity
    ///     and flags for the moments worth knowing about. Custom-drawn; it redraws only when its model says something
    ///     changed.
    /// </summary>
    public sealed class TimelineControl : Control
    {
        const double LabelWidth = 96, RightPad = 10, RulerHeight = 22, LaneHeight = 14, HandleGrab = 6;

        /// <summary>The sound lane's height: two lanes, up to this when the timeline has room.</summary>
        const double AudioLaneMax = 64;

        /// <summary>The longest view that shows the decoded waveform instead of the stored levels.</summary>
        const double DetailSeconds = 60;

        public static readonly StyledProperty<TimelineViewModel> ModelProperty =
            AvaloniaProperty.Register<TimelineControl, TimelineViewModel>(nameof(Model));

        static readonly Typeface Face = new("Inter");
        static readonly double[] TickSteps = { 0.1, 0.25, 0.5, 1, 2, 5, 10, 15, 30, 60, 120, 300, 600 };
        readonly ThemeBrushes _brushes;
        Drag _drag;
        TimelineFlag _hoverFlag;
        double _lastX, _pressX, _selectStart;
        double _audioHeight;
        bool _selecting;
        (StreamGeometry Outline, StreamGeometry Body) _wave;
        (object Source, double Start, double End, double Left, double Right, double Y, double H, double Offset) _waveKey;

        static TimelineControl()
        {
            ModelProperty.Changed.AddClassHandler<TimelineControl>((c, e) =>
                c.OnModelChanged(e.OldValue as TimelineViewModel, e.NewValue as TimelineViewModel));
        }

        public TimelineControl()
        {
            _brushes = new ThemeBrushes(this);
            Focusable = true;
            ClipToBounds = true;
            MinHeight = 96;
        }

        public TimelineViewModel Model { get => GetValue(ModelProperty); set => SetValue(ModelProperty, value); }

        /// <summary>Number of times the control drew (tests and the idle measurement).</summary>
        public long FramesDrawn { get; private set; }

        double Left => LabelWidth;
        double Right => Math.Max(LabelWidth + 10, Bounds.Width - RightPad);

        void OnModelChanged(TimelineViewModel old, TimelineViewModel now)
        {
            if (old != null) old.Changed -= InvalidateVisual;
            if (now != null) now.Changed += InvalidateVisual;
            InvalidateVisual();
        }

        double X(double t)
        {
            var m = Model;
            return Left + (t - m.ViewStart) / Math.Max(1e-6, m.ViewEnd - m.ViewStart) * (Right - Left);
        }

        double T(double x)
        {
            var m = Model;
            return m.ViewStart + (x - Left) / Math.Max(1, Right - Left) * (m.ViewEnd - m.ViewStart);
        }

        double LossLaneY(TimelineViewModel m)
        {
            // the coverage lanes and the two foot lanes
            return RulerHeight + 6 + ((m.Data?.Lanes.Count ?? 2) + 2) * LaneHeight;
        }

        /// <summary>The part on the Parts lane under the pointer, or null.</summary>
        string PartUnder(TimelineViewModel m, Point p)
        {
            double y = LossLaneY(m) + LaneHeight, t = T(p.X);
            if (p.Y < y || p.Y >= y + LaneHeight) return null;
            foreach (var part in m.Parts)
                if (t >= part.Start && t <= part.End)
                    return part.Id;
            return null;
        }

        /// <summary>
        ///     The part edge under the pointer on the Parts lane: a start just right of it, an end just left of it, so two
        ///     parts that meet can each be grabbed.
        /// </summary>
        (string Id, bool Start)? PartEdgeAt(TimelineViewModel m, Point p)
        {
            double y = LossLaneY(m) + LaneHeight;
            if (m.Parts.Count == 0 || p.Y < y || p.Y >= y + LaneHeight) return null;
            foreach (var part in m.Parts)
            {
                double xs = X(part.Start), xe = X(part.End);
                if (p.X >= xs - 2 && p.X < xs + HandleGrab) return (part.Id, true);
                if (p.X <= xe + 2 && p.X > xe - HandleGrab) return (part.Id, false);
            }

            return null;
        }

        // ------------------------------------------------------------------------------------------ input

        protected override void OnPointerPressed(PointerPressedEventArgs e)
        {
            base.OnPointerPressed(e);
            var m = Model;
            if (m?.Take == null) return;
            Focus();
            var p = e.GetPosition(this);
            var props = e.GetCurrentPoint(this).Properties;
            _lastX = _pressX = p.X;
            if (props.IsLeftButtonPressed && e.ClickCount == 2 && PartUnder(m, p) is { } open)
            {
                m.EditPart(open);
                e.Handled = true;
                return;
            }

            if (props.IsMiddleButtonPressed) _drag = Drag.Pan;
            else if (props.IsRightButtonPressed)
            {
                if (!m.RestoreCutAt(T(p.X))) _drag = Drag.Pan; // right-click a cut restores it; elsewhere it pans
            }
            else if (props.IsLeftButtonPressed)
            {
                if (PartEdgeAt(m, p) is { } edge)
                {
                    _drag = Drag.PartEdge;
                    m.BeginPartDrag(edge.Id, edge.Start);
                }
                else if (Math.Abs(p.X - X(m.TrimIn)) < HandleGrab)
                {
                    _drag = Drag.TrimIn;
                    m.BeginTrimDrag();
                    m.Preview(m.TrimIn);
                }
                else if (Math.Abs(p.X - X(m.TrimOut)) < HandleGrab)
                {
                    _drag = Drag.TrimOut;
                    m.BeginTrimDrag();
                    m.Preview(m.TrimOut);
                }
                else if ((e.KeyModifiers & KeyModifiers.Shift) != 0 || p.Y > RulerHeight + 4)
                {
                    // a click moves the playhead and keeps the selection; a drag selects anew
                    _drag = Drag.Select;
                    _selecting = false;
                    _selectStart = Math.Clamp(T(p.X), 0, m.Duration);
                    m.Preview(_selectStart);
                }
                else
                {
                    _drag = Drag.Scrub;
                    m.Scrub(T(p.X));
                }
            }

            if (_drag != Drag.None) e.Pointer.Capture(this);
            e.Handled = true;
        }

        protected override void OnPointerMoved(PointerEventArgs e)
        {
            base.OnPointerMoved(e);
            var m = Model;
            if (m?.Take == null) return;
            var p = e.GetPosition(this);
            if (_drag == Drag.None)
            {
                bool onHandle = Math.Abs(p.X - X(m.TrimIn)) < HandleGrab || Math.Abs(p.X - X(m.TrimOut)) < HandleGrab ||
                                PartEdgeAt(m, p) != null;
                Cursor = onHandle ? new Cursor(StandardCursorType.SizeWestEast) : Cursor.Default;
                var flag = FlagAt(m, p);
                if (flag != _hoverFlag)
                {
                    _hoverFlag = flag;
                    ToolTip.SetTip(this, flag?.Label);
                    ToolTip.SetIsOpen(this, flag != null);
                }

                return;
            }

            double t = T(p.X);
            switch (_drag)
            {
                case Drag.Scrub: m.Scrub(t); break;
                case Drag.Select:
                    if (!_selecting && Math.Abs(p.X - _pressX) < 3) break;
                    _selecting = true;
                    t = Math.Clamp(t, 0, m.Duration);
                    m.SetSelection(_selectStart, t);
                    m.Preview(t);
                    break;
                case Drag.TrimIn: m.DragTrimIn(t); break;
                case Drag.TrimOut: m.DragTrimOut(t); break;
                case Drag.PartEdge: m.DragPartEdge(t); break;
                case Drag.Pan: m.Pan((p.X - _lastX) / Math.Max(1, Right - Left) * (m.ViewEnd - m.ViewStart)); break;
            }

            _lastX = p.X;
        }

        protected override void OnPointerReleased(PointerReleasedEventArgs e)
        {
            base.OnPointerReleased(e);
            var m = Model;
            var drag = _drag;
            _drag = Drag.None;
            e.Pointer.Capture(null);
            if (m?.Take == null) return;
            m.Preview(null);
            var p = e.GetPosition(this);
            if (drag == Drag.TrimIn || drag == Drag.TrimOut) m.EndTrimDrag();
            else if (drag == Drag.PartEdge) m.EndPartDrag();
            else if (drag == Drag.Select && !_selecting)
            {
                // a click on a shaded span (a tracking loss, VRChat's calibration mode) selects it, ready for Cut or Keep
                double t = T(p.X), lossY = LossLaneY(m), partsY = lossY + LaneHeight;
                bool onParts = m.Parts.Count > 0 && p.Y >= partsY && p.Y < partsY + LaneHeight;
                double[] span = m.SpanAt(t, p.Y >= lossY && p.Y < partsY, onParts);
                if (span != null && onParts)
                {
                    m.SelectPart(TakeParts.PartAt(m.Take.Whole ?? m.Take, t) ?? m.Take.PartId);
                    m.Scrub(span[0]);
                }
                else if (span != null)
                {
                    m.SetSelection(span[0], span[1]);
                    m.Scrub(span[0]);
                }
                else m.Scrub(t);
            }
        }

        protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
        {
            base.OnPointerCaptureLost(e);
            Model?.Preview(null);
            if (_drag == Drag.TrimIn || _drag == Drag.TrimOut) Model?.EndTrimDrag();
            else if (_drag == Drag.PartEdge) Model?.EndPartDrag();
            _drag = Drag.None;
        }

        protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
        {
            base.OnPointerWheelChanged(e);
            var m = Model;
            if (m?.Take == null) return;
            m.Zoom(T(e.GetPosition(this).X), Math.Pow(0.85, e.Delta.Y));
            e.Handled = true;
        }

        TimelineFlag FlagAt(TimelineViewModel m, Point p)
        {
            var d = m.Data;
            if (d == null || p.Y < RulerHeight - 2 || p.Y > RulerHeight + 12) return null;
            foreach (var f in d.Flags)
                if (p.X >= X(f.Time) - 2 && p.X <= X(f.Time) + 9)
                    return f;
            return null;
        }

        // ------------------------------------------------------------------------------------------ drawing

        string FlagBrush(FlagKind k)
        {
            return k switch
            {
                FlagKind.Calibration or FlagKind.VrcCalibration => "SuccessBrush",
                FlagKind.VrcSetting or FlagKind.VrcJump => "WarningBrush",
                FlagKind.PlayspaceJump => "RecordBrush",
                FlagKind.LegacyOrigin => "AccentBrush",
                _ => "TextSecondaryBrush"
            };
        }

        string LaneBrush(LaneKind k)
        {
            return k == LaneKind.VrcIk ? "SuccessBrush" : "AccentBrush";
        }

        void Text(DrawingContext c, string text, double x, double y, string brush, double size = 11)
        {
            c.DrawText(
                new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, Face, size,
                    _brushes[brush]), new Point(x, y));
        }

        public override void Render(DrawingContext c)
        {
            FramesDrawn++;
            var bounds = new Rect(Bounds.Size);
            c.FillRectangle(_brushes["SurfaceBrush"], bounds);
            var m = Model;
            if (m?.Take == null) return;
            double top = RulerHeight, bottom = bounds.Height - 4, left = Left, right = Right, dur = m.Duration;
            c.FillRectangle(_brushes["BgBrush"], new Rect(left, top, right - left, Math.Max(0, bottom - top)));
            var data = m.Data;

            using (c.PushClip(new Rect(left, 0, right - left + 1, bounds.Height)))
            {
                // ruler
                double span = m.ViewEnd - m.ViewStart, step = 600;
                foreach (double s in TickSteps)
                    if ((right - left) / (span / s) > 70)
                    {
                        step = s;
                        break;
                    }

                var tick = new Pen(_brushes["BorderBrush"]);
                for (double t = Math.Floor(m.ViewStart / step) * step; t <= m.ViewEnd; t += step)
                {
                    double x = Math.Round(X(t)) + 0.5;
                    c.DrawLine(tick, new Point(x, top - 5), new Point(x, bottom));
                    Text(c, TimeText.Format(t, step < 1), x + 3, 4, "TextFaintBrush");
                }

                // coverage lanes
                double y = top + 6;
                if (data != null)
                {
                    foreach (var lane in data.Lanes)
                    {
                        var b = _brushes.Faded(LaneBrush(lane.Kind), 0.6);
                        foreach (double[] sp in lane.Spans)
                            c.FillRectangle(b,
                                new Rect(X(sp[0]), y + 2, Math.Max(1, X(sp[1]) - X(sp[0])), LaneHeight - 4), 2);
                        y += LaneHeight;
                    }

                    // foot contacts of the solve, a lane per foot; a slide of 2 cm or more in amber
                    foreach (var contact in m.Contacts)
                    {
                        double x0 = X(contact.Start), x1 = X(contact.End);
                        if (x1 < left || x0 > right) continue;
                        string brush = contact.Slid
                            ? "WarningBrush"
                            : contact.Right ? "LimbRightBrush" : "LimbLeftBrush";
                        c.FillRectangle(_brushes.Faded(brush, 0.75),
                            new Rect(x0, (contact.Right ? y + LaneHeight : y) + 2, Math.Max(1, x1 - x0), LaneHeight - 4), 2);
                    }

                    y += 2 * LaneHeight;

                    // tracking loss per tracker: repaired in red, kept as recorded in grey
                    foreach (var g in data.Gaps)
                    {
                        double x0 = X(Math.Max(0, g.A)), x1 = X(double.IsPositiveInfinity(g.B) ? dur : g.B);
                        c.FillRectangle(
                            g.Ignored
                                ? _brushes.Faded("TextSecondaryBrush", 0.35)
                                : _brushes.Faded("RecordBrush", 0.75),
                            new Rect(x0, y + 2, Math.Max(2, x1 - x0), LaneHeight - 4), 2);
                    }

                    y += LaneHeight;
                    // the parts of the take, the one being worked on highlighted
                    var parts = m.Parts;
                    if (parts.Count > 0)
                    {
                        // selected: solid; under the playhead: tinted and outlined
                        string selected = m.SelectedPart, under = m.PlayheadPart;
                        foreach (var part in parts)
                        {
                            bool sel = part.Id == selected, here = part.Id == under;
                            double x0 = X(part.Start), x1 = X(part.End);
                            var r = new Rect(x0, y + 2, Math.Max(2, x1 - x0 - 1), LaneHeight - 4);
                            c.FillRectangle(
                                sel ? _brushes.Faded("AccentBrush", 0.85) :
                                here ? _brushes.Faded("AccentBrush", 0.25) : _brushes.Faded("TextSecondaryBrush", 0.35),
                                r, 2);
                            if (here && !sel) c.DrawRectangle(null, new Pen(_brushes["AccentBrush"]), r, 2);
                            if (r.Width > 60)
                                using (c.PushClip(r))
                                    Text(c, part.Name, x0 + 4, y + 1,
                                        sel ? "TextBrush" : here ? "AccentBrush" : "TextSecondaryBrush", 9);
                        }

                        y += LaneHeight;
                    }

                    // the take's sound
                    if (data.Audio != null)
                    {
                        _audioHeight = Math.Clamp(bottom - y - (data.FaceActivity != null ? 24 : 4), 2 * LaneHeight,
                            AudioLaneMax);
                        var (outline, body) = Waveform(m, data, y, _audioHeight);
                        c.DrawGeometry(_brushes.Faded("AccentBrush", 0.4), null, outline);
                        c.DrawGeometry(_brushes.Faded("AccentBrush", 0.9), null, body);
                        y += _audioHeight;
                    }

                    // face activity
                    if (data.FaceActivity != null)
                    {
                        double h = Math.Max(16, bottom - y - 4);
                        var b = _brushes.Faded("WarningBrush", 0.6);
                        for (int i = 0; i < data.FaceActivity.Length; i++)
                        {
                            double x0 = X(i * data.FaceStep), x1 = X((i + 1) * data.FaceStep);
                            if (x1 < left || x0 > right) continue;
                            double hh = data.FaceActivity[i] * h;
                            if (hh > 0.5) c.FillRectangle(b, new Rect(x0, bottom - hh, Math.Max(1, x1 - x0 - 0.5), hh));
                        }
                    }
                }

                // trims and cuts
                var dark = _brushes["ScrimBrush"];
                double xin = X(m.TrimIn), xout = X(m.TrimOut);
                if (xin > X(0)) c.FillRectangle(dark, new Rect(X(0), top, xin - X(0), bottom - top));
                if (X(dur) > xout) c.FillRectangle(dark, new Rect(xout, top, X(dur) - xout, bottom - top));
                var cutFill = _brushes.Faded("RecordBrush", 0.28);
                var cutPen = new Pen(_brushes.Faded("RecordBrush", 0.8));
                foreach (double[] cut in m.Cuts)
                {
                    var r = new Rect(X(cut[0]), top, Math.Max(1, X(cut[1]) - X(cut[0])), bottom - top);
                    c.FillRectangle(cutFill, r);
                    using (c.PushClip(r))
                        for (double hx = r.X - r.Height; hx < r.Right; hx += 7)
                            c.DrawLine(cutPen, new Point(hx, r.Bottom), new Point(hx + r.Height, r.Y));
                }

                if (data != null)
                {
                    // where VRChat was not tracking (calibration mode, avatar reloads)
                    var fill = _brushes.Faded("SuccessBrush", 0.14);
                    var outline = new Pen(_brushes.Faded("SuccessBrush", 0.5)) { DashStyle = DashStyle.Dash };
                    foreach (double[] sp in data.NotTracking)
                    {
                        double x0 = X(sp[0]), x1 = X(sp[1]);
                        var r = new Rect(x0, top, Math.Max(1, x1 - x0), bottom - top - 1);
                        c.DrawRectangle(fill, outline, r);
                        if (x1 - x0 > 110) Text(c, "VRChat calibration", x0 + 4, bottom - 17, "SuccessBrush");
                    }

                    var jump = _brushes.Faded("WarningBrush", 0.25);
                    foreach (double[] j in data.JumpSpans)
                        c.FillRectangle(jump, new Rect(X(j[0]), top, Math.Max(1, X(j[1]) - X(j[0])), 6));
                }

                // selection
                if (m.SelectionStart >= 0 && m.SelectionEnd > m.SelectionStart)
                    c.DrawRectangle(_brushes["AccentSoftBrush"], new Pen(_brushes["AccentBrush"]),
                        new Rect(X(m.SelectionStart), top, X(m.SelectionEnd) - X(m.SelectionStart), bottom - top - 1));
                // trim handles
                var handle = _brushes["WarningBrush"];
                c.FillRectangle(handle, new Rect(xin - 2, top, 4, bottom - top), 2);
                c.FillRectangle(handle, new Rect(xout - 2, top, 4, bottom - top), 2);
                // flags
                if (data != null)
                    foreach (var f in data.Flags)
                    {
                        double x = Math.Round(X(f.Time)) + 0.5;
                        var b = _brushes[FlagBrush(f.Kind)];
                        c.DrawLine(new Pen(b) { DashStyle = DashStyle.Dot }, new Point(x, top), new Point(x, bottom));
                        var flag = new StreamGeometry();
                        using (var g = flag.Open())
                        {
                            g.BeginFigure(new Point(x, top));
                            g.LineTo(new Point(x + 7, top + 4));
                            g.LineTo(new Point(x, top + 8));
                            g.EndFigure(true);
                        }

                        c.DrawGeometry(b, null, flag);
                    }

                // playhead
                double px = X(m.Playhead);
                c.DrawLine(new Pen(_brushes["TextBrush"], 1.5), new Point(px, 0), new Point(px, bottom));
            }

            // lane labels
            double ly = top + 6;
            if (data != null)
            {
                foreach (var lane in data.Lanes)
                {
                    Text(c, lane.Name, 12, ly, "TextSecondaryBrush");
                    ly += LaneHeight;
                }

                Text(c, "L foot", 12, ly, "TextSecondaryBrush");
                ly += LaneHeight;
                Text(c, "R foot", 12, ly, "TextSecondaryBrush");
                ly += LaneHeight;

                Text(c, "Tracking loss", 12, ly, "TextSecondaryBrush");
                ly += LaneHeight;
                if (m.Parts.Count > 0)
                {
                    Text(c, "Parts", 12, ly, "TextSecondaryBrush");
                    ly += LaneHeight;
                }

                if (data.Audio != null)
                {
                    Text(c, "Audio", 12, ly + (_audioHeight - LaneHeight) / 2, "TextSecondaryBrush");
                    ly += _audioHeight;
                }

                if (data.FaceActivity != null) Text(c, "Face", 12, ly, "TextSecondaryBrush");
            }
        }

        /// <summary>
        ///     The sound on its lane as two shapes: a faint outline of the loudest samples and a solid body of the RMS
        ///     level, enlarged by <see cref="TimelineData.AudioScale" />. Zoomed in to a column per stored step or less,
        ///     the sound is decoded and the outline follows the lowest and highest sample of each column; the stored
        ///     levels show until it arrives. Kept until the view, the lane or the sound's timing changes, so playing
        ///     redraws it cheaply.
        /// </summary>
        (StreamGeometry Outline, StreamGeometry Body) Waveform(TimelineViewModel m, TimelineData data, double y, double h)
        {
            double offset = m.Take.Edits.AudioOffset;
            int columns = Math.Max(1, (int)Math.Ceiling(Right - Left));
            double t0 = T(Left) - offset, t1 = T(Left + columns) - offset;
            object source = data.Audio;
            if ((t1 - t0) / columns <= data.AudioStep && t1 - t0 <= DetailSeconds)
            {
                m.RequestAudioDetail(t0, t1, columns);
                var detail = m.AudioDetail;
                if (detail != null && detail.Start == t0 && detail.End == t1 && detail.Min.Length == columns)
                    source = detail;
            }

            var key = (source, m.ViewStart, m.ViewEnd, Left, Right, y, h, offset);
            if (_wave.Outline != null && key == _waveKey) return _wave;
            float[] upper, lower, rms;
            if (source is SoundDetail d)
            {
                upper = d.Max;
                lower = d.Min;
                rms = d.Rms;
            }
            else
            {
                Levels(data.Audio, offset, columns, out upper, out rms);
                lower = Negated(upper);
            }

            double mid = y + h / 2, half = h / 2 - 1;
            _wave = (Shape(Left, mid, half, data.AudioScale, upper, lower, 1),
                Shape(Left, mid, half, data.AudioScale, rms, Negated(rms), 0));
            _waveKey = key;
            return _wave;
        }

        /// <summary>The loudest sample and the RMS level under each pixel column, from the stored levels.</summary>
        void Levels(SoundEnvelope audio, double offset, int columns, out float[] peak, out float[] rms)
        {
            peak = new float[columns];
            rms = new float[columns];
            for (int x = 0; x < columns; x++)
            {
                long k0 = (long)Math.Floor((T(Left + x) - offset) / audio.Step);
                long k1 = Math.Max(k0, (long)Math.Ceiling((T(Left + x + 1) - offset) / audio.Step) - 1);
                double energy = 0;
                int n = 0;
                for (long k = Math.Max(0, k0); k <= k1 && k < audio.Peak.Length; k++)
                {
                    peak[x] = Math.Max(peak[x], audio.Peak[k]);
                    energy += audio.Rms[k] * audio.Rms[k];
                    n++;
                }

                if (n > 0) rms[x] = (float)Math.Sqrt(energy / n);
            }
        }

        static float[] Negated(float[] values)
        {
            float[] r = new float[values.Length];
            for (int i = 0; i < r.Length; i++) r[i] = -values[i];
            return r;
        }

        /// <summary>
        ///     The shape between two curves of sound values (-1..1, upward positive), one point per column, at least
        ///     <paramref name="thinnest" /> pixels thick.
        /// </summary>
        static StreamGeometry Shape(double left, double mid, double half, double scale, float[] upper, float[] lower,
            double thinnest)
        {
            int n = upper.Length;
            double[] top = new double[n], bottom = new double[n];
            for (int x = 0; x < n; x++)
            {
                top[x] = mid - Math.Clamp(upper[x] * scale, -1, 1) * half;
                bottom[x] = mid - Math.Clamp(lower[x] * scale, -1, 1) * half;
                if (bottom[x] - top[x] >= thinnest) continue;
                double centre = (top[x] + bottom[x]) / 2;
                top[x] = centre - thinnest / 2;
                bottom[x] = centre + thinnest / 2;
            }

            var g = new StreamGeometry();
            using (var ctx = g.Open())
            {
                ctx.BeginFigure(new Point(left, top[0]), true);
                for (int x = 0; x < n; x++) ctx.LineTo(new Point(left + x + 0.5, top[x]));
                ctx.LineTo(new Point(left + n, top[n - 1]));
                ctx.LineTo(new Point(left + n, bottom[n - 1]));
                for (int x = n - 1; x >= 0; x--) ctx.LineTo(new Point(left + x + 0.5, bottom[x]));
                ctx.LineTo(new Point(left, bottom[0]));
                ctx.EndFigure(true);
            }

            return g;
        }

        enum Drag { None, Scrub, Select, TrimIn, TrimOut, PartEdge, Pan }
    }
}
