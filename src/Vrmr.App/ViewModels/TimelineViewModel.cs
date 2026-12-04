using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VRMR.App.Services;
using VRMR.App.Viewport;

namespace VRMR.App.ViewModels
{
    /// <summary>What a coverage lane shows.</summary>
    public enum LaneKind { VrcIk, SteamVr }

    /// <summary>Where a kind of data was recorded: a named lane of time spans.</summary>
    public sealed class TimelineLane
    {
        public string Name { get; init; } = "";
        public LaneKind Kind { get; init; }
        public List<double[]> Spans { get; init; } = new();
    }

    /// <summary>What a flag on the timeline marks.</summary>
    public enum FlagKind
    {
        Calibration, VrcCalibration, VrcSetting, AvatarChange, WorldChange, PlayspaceJump, VrcJump, LegacyOrigin
    }

    /// <summary>A moment worth knowing about, drawn as a flag with a tooltip.</summary>
    public sealed class TimelineFlag
    {
        public double Time { get; init; }
        public FlagKind Kind { get; init; }
        public string Label { get; init; } = "";
    }

    /// <summary>Everything the timeline draws besides the edits: computed once per take (and again after a solve) on a worker.</summary>
    public sealed class TimelineData
    {
        public List<TimelineLane> Lanes { get; } = new();

        /// <summary>
        ///     The take's sound: the loudest sample and the RMS level (0..1) in each <see cref="AudioStep" /> seconds, or
        ///     null without sound.
        /// </summary>
        public SoundEnvelope Audio { get; set; }

        /// <summary>The file holding the take's sound, decoded for the zoomed-in waveform; null without sound.</summary>
        public string AudioPath { get; set; }

        /// <summary>How much the waveform is enlarged so the take's loud passages fill the lane (1 to 8).</summary>
        public float AudioScale { get; set; } = 1;

        public double AudioStep { get; } = 0.02;

        /// <summary>Face activity 0..1 per <see cref="FaceStep" /> seconds, or null without face tracking.</summary>
        public float[] FaceActivity { get; set; }

        public double FaceStep { get; } = 0.1;
        public List<TrackerGap> Gaps { get; set; } = new();

        /// <summary>Spans where VRChat was not tracking (calibration mode, avatar reloads).</summary>
        public List<double[]> NotTracking { get; set; } = new();

        /// <summary>Spans where VRChat's jump button lifted the avatar.</summary>
        public List<double[]> JumpSpans { get; set; } = new();

        public List<TimelineFlag> Flags { get; } = new();

        /// <summary>Spans of sample times with no gap longer than <paramref name="gap" /> seconds.</summary>
        public static List<double[]> Coverage(IReadOnlyList<double> t, double gap)
        {
            var res = new List<double[]>();
            if (t == null || t.Count == 0) return res;
            double a = t[0], last = t[0];
            for (int i = 1; i < t.Count; i++)
            {
                if (t[i] - last > gap)
                {
                    res.Add(new[] { a, last });
                    a = t[i];
                }

                last = t[i];
            }

            res.Add(new[] { a, last });
            return res;
        }

        /// <summary>How much the face moved per step, normalised to 0..1 (square root, so quiet parts stay visible).</summary>
        public static float[] FaceActivityOf(Recording r, double step)
        {
            var tracks = r.Params.Where(p =>
                p.Type == ParamType.Float && (p.Name.StartsWith("FT/v2/", StringComparison.Ordinal) ||
                                              p.Name.StartsWith("v2/", StringComparison.Ordinal))).ToList();
            if (tracks.Count == 0) return null;
            int n = (int)(r.Duration / step) + 1;
            float[] a = new float[n];
            foreach (var p in tracks)
                for (int i = 1; i < p.Count; i++)
                {
                    int k = (int)(p.T[i] / step);
                    if (k >= 0 && k < n) a[k] += Math.Abs(p.V[i] - p.V[i - 1]);
                }

            float max = a.Length > 0 ? a.Max() : 0;
            if (max > 0)
                for (int i = 0; i < n; i++)
                    a[i] = (float)Math.Sqrt(a[i] / max);
            return a;
        }

        /// <summary>Builds the data for a take (worker thread).</summary>
        public static TimelineData Build(Recording r)
        {
            var d = new TimelineData();
            d.Lanes.Add(new TimelineLane
                { Name = "VRChat IK", Kind = LaneKind.VrcIk, Spans = Coverage(r.Humr.T, 0.5) });
            var hmd = r.Devices.Where(s => s.DeviceClass == 1).OrderByDescending(s => s.Count).FirstOrDefault();
            d.Lanes.Add(new TimelineLane
            {
                Name = "SteamVR", Kind = LaneKind.SteamVr,
                Spans = hmd != null ? Coverage(hmd.T, 0.3) : new List<double[]>()
            });
            d.FaceActivity = FaceActivityOf(r, d.FaceStep);
            string audio = TakeAudio.Find(r);
            d.Audio = audio != null ? TakeAudio.Envelope(audio, d.AudioStep) : null;
            if (d.Audio != null)
            {
                d.AudioPath = audio;
                d.AudioScale = ScaleOf(d.Audio.Peak);
            }
            d.Gaps = TrackerGaps.For(r).ToList();
            var tl = VrcTimeline.For(r);
            d.NotTracking = tl.NotTracking().Select(s => new[] { s[0] - PoseBuilder.HoldLead, s[1] }).ToList();
            var e = r.Edits;
            if (e.OriginTime > 1e-6)
                d.Flags.Add(new TimelineFlag
                    { Time = e.OriginTime, Kind = FlagKind.LegacyOrigin, Label = "Origin set by an older version" });
            if (e.CalibrationTime >= 0)
                d.Flags.Add(new TimelineFlag
                    { Time = e.CalibrationTime, Kind = FlagKind.Calibration, Label = "Calibration moment" });
            foreach (var ev in r.Events)
            {
                if (ev.Type == "avatar")
                    d.Flags.Add(new TimelineFlag
                    {
                        Time = ev.T, Kind = FlagKind.AvatarChange,
                        Label = "Avatar changed" + (string.IsNullOrEmpty(ev.Text) ? "" : ": " + ev.Text)
                    });
                else if (ev.Type == "world")
                    d.Flags.Add(new TimelineFlag
                    {
                        Time = ev.T, Kind = FlagKind.WorldChange,
                        Label = "World changed" + (string.IsNullOrEmpty(ev.Text) ? "" : ": " + ev.Text)
                    });
            }

            foreach (var c in tl.Calibrations)
                d.Flags.Add(new TimelineFlag
                    { Time = c.Confirm, Kind = FlagKind.VrcCalibration, Label = "VRChat calibration" });
            foreach (var c in tl.Changes)
                d.Flags.Add(new TimelineFlag
                    { Time = c.T, Kind = FlagKind.VrcSetting, Label = "VRChat setting changed: " + c });
            foreach (var j in PlayspaceJumps.For(r).Jumps)
                d.Flags.Add(new TimelineFlag
                {
                    Time = j.After, Kind = FlagKind.PlayspaceJump, Label = $"Playspace jump ({j.Moved * 100:0} cm)"
                });
            foreach (var j in VrcJumps.For(r).Jumps)
            {
                d.JumpSpans.Add(new[] { j.Start, j.End });
                d.Flags.Add(new TimelineFlag
                    { Time = j.Start, Kind = FlagKind.VrcJump, Label = $"VRChat jump ({j.Height * 100:0} cm)" });
            }

            return d;
        }

        /// <summary>The enlargement that brings the loudest peaks, all but the top 0.5 %, to the lane's edge.</summary>
        static float ScaleOf(float[] peaks)
        {
            float[] loud = peaks.Where(p => p > 0).ToArray();
            if (loud.Length == 0) return 1;
            Array.Sort(loud);
            float reference = loud[(int)(0.995 * (loud.Length - 1))];
            return Math.Clamp(1 / reference, 1f, 8f);
        }
    }

    /// <summary>
    ///     The take timeline's state and editing: the visible range, the selection, trims and cuts. The control only draws
    ///     this and forwards the pointer; every edit goes through the take session, a drag being one undo step.
    /// </summary>
    public sealed class TimelineViewModel
    {
        readonly PlaybackClock _clock;
        readonly Action _onContactsReady;
        readonly TakeParts _parts;
        readonly TakeSession _session;
        readonly IUiDispatcher _ui;
        int _dataRun;
        volatile int _detailRun;
        (double Start, double End, int Columns) _detailWanted;
        bool _dragMoved, _dragStart, _pickingPart;
        string _dragPart;
        IDisposable _gesture;

        public TimelineViewModel(TakeSession session, PlaybackClock clock, IUiDispatcher ui, TakeParts parts = null)
        {
            _session = session;
            _clock = clock;
            _ui = ui;
            _parts = parts;
            _onContactsReady = () => _ui.Post(UpdateContacts);
            _session.TakeChanged += OnTakeChanged;
            _session.ClipChanged += RebuildData;
            _session.ClipChanged += UpdateContacts;
            _session.EditsChanged += what =>
            {
                if (what == "trackerGaps" || what == "*" || what == "calibration" || what == "vrcChanges")
                    RebuildData();
                SyncParts();
                FollowSelectedPart();
                Changed?.Invoke();
            };
            if (parts != null) parts.CurrentChanged += () => Changed?.Invoke();
            SyncParts();
            _clock.PlayheadChanged += () => Changed?.Invoke();
        }

        public Recording Take => _session.Take;
        public TimelineData Data { get; private set; }

        /// <summary>The sound decoded for the zoomed-in waveform (<see cref="RequestAudioDetail" />), or null.</summary>
        public SoundDetail AudioDetail { get; private set; }

        /// <summary>The solved clip's foot contacts (the Feet lane), once they are worked out; empty until then.</summary>
        public IReadOnlyList<ContactSpan> Contacts { get; private set; } = Array.Empty<ContactSpan>();
        public double Duration => Take != null ? Math.Max(0.01, Take.Duration) : 1;
        public double Playhead => _clock.Playhead;
        public double? PreviewTime { get; private set; }
        public event Action PreviewChanged;

        public void Preview(double? time)
        {
            double? next = time.HasValue ? Clamp(time.Value) : null;
            if (PreviewTime == next) return;
            PreviewTime = next;
            if (!next.HasValue) _session.ClearPreviewClip();
            PreviewChanged?.Invoke();
        }
        public double TrimIn => Take?.Edits.TrimIn ?? 0;

        /// <summary>The out point in seconds (the take's end when it is not trimmed).</summary>
        public double TrimOut => Take == null ? 1 : Take.Edits.TrimOut < 0 ? Duration : Take.Edits.TrimOut;

        public IReadOnlyList<double[]> Cuts => (IReadOnlyList<double[]>)Take?.Edits.Cuts ?? Array.Empty<double[]>();

        /// <summary>The selected range in source seconds, or -1 for none.</summary>
        public double SelectionStart { get; private set; } = -1;

        public double SelectionEnd { get; private set; } = -1;
        public bool HasSelection => SelectionStart >= 0 && SelectionEnd - SelectionStart >= 0.02;

        /// <summary>The visible range.</summary>
        public double ViewStart { get; private set; }

        public double ViewEnd { get; private set; } = 10;

        /// <summary>True when the take has trims or cuts.</summary>
        public bool HasEdits =>
            Take != null && (Take.Edits.TrimIn > 0 || Take.Edits.TrimOut >= 0 || Take.Edits.Cuts.Count > 0);

        /// <summary>Raised when anything the control draws changed.</summary>
        public event Action Changed;

        /// <summary>The selection changed (the transport enables Cut and Keep by it).</summary>
        public event Action SelectionChanged;

        /// <summary>The user moved the playhead on the timeline.</summary>
        public event Action Scrubbed;

        void OnTakeChanged()
        {
            SelectionStart = SelectionEnd = -1;
            PreviewTime = null;
            Data = null;
            _clock.Playing = false;
            _clock.Playhead = Take?.Edits.TrimIn ?? 0;
            SyncParts();
            if (Take?.Whole != null) FitTrimmed();
            else FitAll();
            RebuildData();
            SelectionChanged?.Invoke();
        }

        /// <summary>
        ///     Asks for the sound between two times (seconds of the sound) decoded into <paramref name="columns" />
        ///     columns; it arrives as <see cref="AudioDetail" /> with <see cref="Changed" />. Asked again while zooming or
        ///     panning, only the last request is decoded.
        /// </summary>
        public void RequestAudioDetail(double start, double end, int columns)
        {
            string path = Data?.AudioPath;
            if (path == null || (start, end, columns) == _detailWanted) return;
            _detailWanted = (start, end, columns);
            int run = ++_detailRun;
            Task.Run(async () =>
            {
                await Task.Delay(40);
                if (run != _detailRun) return;
                SoundDetail detail = null;
                try { detail = TakeAudio.Detail(path, start, end, columns, () => run != _detailRun); }
                catch (Exception ex) { AppLog.Warn("Timeline sound: " + ex.Message); }

                if (detail == null) return;
                _ui.Post(() =>
                {
                    if (run != _detailRun) return;
                    AudioDetail = detail;
                    Changed?.Invoke();
                });
            });
        }

        void RebuildData()
        {
            var take = Take;
            int run = ++_dataRun;
            _detailRun++;
            _detailWanted = default;
            AudioDetail = null;
            if (take == null)
            {
                Data = null;
                Changed?.Invoke();
                return;
            }

            Task.Run(() =>
            {
                TimelineData data = null;
                try { data = TimelineData.Build(take); }
                catch (Exception ex) { AppLog.Warn("Timeline: " + ex.Message); }

                _ui.Post(() =>
                {
                    if (run == _dataRun && Take == take && data != null)
                    {
                        Data = data;
                        Changed?.Invoke();
                    }
                });
            });
        }

        void UpdateContacts()
        {
            var clip = _session.Clip;
            var track = clip == null ? null : ContactTrack.For(clip, _onContactsReady);
            var spans = track?.Spans ?? Array.Empty<ContactSpan>();
            if (ReferenceEquals(spans, Contacts)) return;
            Contacts = spans;
            Changed?.Invoke();
        }

        double Clamp(double t)
        {
            return Math.Max(0, Math.Min(Duration, t));
        }

        public void FitAll()
        {
            ViewStart = 0;
            ViewEnd = Duration;
            Changed?.Invoke();
        }

        /// <summary>Shows the selection, else the selected part, else the kept range, with a little around it.</summary>
        public void FitSelection()
        {
            if (Take == null) return;
            double a = TrimIn, b = TrimOut;
            if (HasSelection)
            {
                a = SelectionStart;
                b = SelectionEnd;
            }
            else
            {
                foreach ((string id, _, double start, double end) in Parts)
                    if (id == SelectedPart)
                    {
                        a = start;
                        b = end;
                    }
            }

            double pad = Math.Max(0.05, (b - a) * 0.04);
            ViewStart = Math.Max(0, a - pad);
            ViewEnd = Math.Min(Duration, b + pad);
            if (ViewEnd - ViewStart < 0.2) ViewEnd = Math.Min(Duration, ViewStart + 0.2);
            Changed?.Invoke();
        }

        /// <summary>Shows the kept range with a little of the take around it (a part opens like this).</summary>
        public void FitTrimmed()
        {
            double a = TrimIn, b = TrimOut, pad = Math.Max(2, (b - a) * 0.04);
            ViewStart = Math.Max(0, a - pad);
            ViewEnd = Math.Min(Duration, b + pad);
            if (ViewEnd - ViewStart < 0.2) FitAll();
            else Changed?.Invoke();
        }

        /// <summary>
        ///     The parts of the take's file, each as (id, name, start, end) in source seconds; the open part with its
        ///     trims as they are now. Kept between edits, so drawing makes no list.
        /// </summary>
        public IReadOnlyList<(string Id, string Name, double Start, double End)> Parts { get; private set; } =
            Array.Empty<(string, string, double, double)>();

        void SyncParts()
        {
            var take = Take;
            Parts = take == null || take.Parts.Count == 0
                ? Array.Empty<(string, string, double, double)>()
                : take.Parts.Select(p => p.Id == take.PartId
                    ? (p.Id, take.Name, TrimIn, TrimOut)
                    : (p.Id, p.Name, p.Start, p.End(take.Duration))).ToList();
        }

        /// <summary>The selected part: the open part, else the one picked on the Parts lane (null: none).</summary>
        public string SelectedPart => _parts?.Selected ?? Take?.PartId;

        /// <summary>The part under the playhead (null: none).</summary>
        public string PlayheadPart => TakeParts.PartAt(Take, Playhead);

        /// <summary>Selects a part: the timeline's selection becomes its range, and Start, End, Loop and Export act on it.</summary>
        public void SelectPart(string id)
        {
            foreach (var p in Parts)
                if (p.Id == id)
                {
                    _pickingPart = true;
                    try { SetSelection(p.Start, p.End); }
                    finally { _pickingPart = false; }

                    _parts?.Select(id);
                    return;
                }
        }

        /// <summary>The selection follows the selected part when its start or end moved.</summary>
        void FollowSelectedPart()
        {
            string id = _parts?.Selected;
            if (id == null || Take?.Whole != null) return;
            foreach (var p in Parts)
                if (p.Id == id && (Math.Abs(p.Start - SelectionStart) > 1e-6 || Math.Abs(p.End - SelectionEnd) > 1e-6))
                {
                    SelectionStart = p.Start;
                    SelectionEnd = p.End;
                    SelectionChanged?.Invoke();
                }
        }

        /// <summary>Zooms about a time; factor below 1 zooms in.</summary>
        public void Zoom(double about, double factor)
        {
            double ns = about - (about - ViewStart) * factor, ne = about + (ViewEnd - about) * factor;
            if (ne - ns < 0.2 || ne - ns > Duration * 4 + 10) return;
            ViewStart = ns;
            ViewEnd = ne;
            Changed?.Invoke();
        }

        public void Pan(double seconds)
        {
            ViewStart -= seconds;
            ViewEnd -= seconds;
            Changed?.Invoke();
        }

        /// <summary>Moves the playhead (pauses playback).</summary>
        public void Scrub(double t)
        {
            if (Take == null) return;
            _clock.Seek(Clamp(t), Duration);
            Scrubbed?.Invoke();
        }

        public void SetSelection(double a, double b)
        {
            if (a < 0 || b < 0) { SelectionStart = SelectionEnd = -1; }
            else
            {
                SelectionStart = Clamp(Math.Min(a, b));
                SelectionEnd = Clamp(Math.Max(a, b));
            }

            if (!_pickingPart && Take?.Whole == null) _parts?.Select(null);
            Changed?.Invoke();
            SelectionChanged?.Invoke();
        }

        public void ClearSelection()
        {
            SetSelection(-1, -1);
        }

        /// <summary>
        ///     The shaded span under a time: a tracker loss or a part (on their lanes), else a stretch where VRChat was not
        ///     tracking.
        /// </summary>
        public double[] SpanAt(double t, bool onLossLane, bool onPartsLane = false)
        {
            if (onPartsLane)
                foreach (var p in Parts)
                    if (t >= p.Start && t <= p.End)
                        return new[] { p.Start, p.End };
            var d = Data;
            if (d == null) return null;
            if (onLossLane)
                foreach (var g in d.Gaps)
                    if (t >= g.A - 0.05 && t <= g.B + 0.05)
                        return new[] { Math.Max(0, g.A), double.IsPositiveInfinity(g.B) ? Duration : g.B };
            foreach (double[] sp in d.NotTracking)
                if (t >= sp[0] && t <= sp[1])
                    return new[] { Math.Max(0, sp[0]), Math.Min(Duration, sp[1]) };
            return null;
        }

        // ---------------------------------------------------------------------------------------- trim drags

        /// <summary>A trim handle was grabbed: the drag is one undo step.</summary>
        public void BeginTrimDrag()
        {
            _gesture?.Dispose();
            _gesture = _session.Gesture();
        }

        public void DragTrimIn(double t)
        {
            double tout = TrimOut;
            _session.Edit("trimIn", e => e.TrimIn = Math.Min(Clamp(t), tout - 0.05), false);
            Preview(TrimIn);
        }

        public void DragTrimOut(double t)
        {
            double tin = TrimIn, dur = Duration;
            _session.Edit("trimOut", e =>
            {
                e.TrimOut = Math.Max(Clamp(t), tin + 0.05);
                if (e.TrimOut >= dur - 1e-3) e.TrimOut = -1;
            }, false);
            Preview(TrimOut);
        }

        public void EndTrimDrag()
        {
            _gesture?.Dispose();
            _gesture = null;
            _session.RequestSolve();
        }

        // ---------------------------------------------------------------------------------------- part edge drags

        /// <summary>A part's start (or end) was grabbed on the Parts lane: the drag is one undo step.</summary>
        public void BeginPartDrag(string id, bool start)
        {
            _gesture?.Dispose();
            _gesture = _session.Gesture();
            _dragPart = id;
            _dragStart = start;
            _dragMoved = false;
        }

        public void DragPartEdge(double t)
        {
            if (_dragPart == null || _parts == null) return;
            t = Clamp(t);
            _dragMoved |= _parts.MoveEdge(_dragPart, _dragStart, t, "partEdge");
            Preview(t);
        }

        /// <summary>The drag ended: the open part solves again, the library lists the new ranges.</summary>
        public void EndPartDrag()
        {
            string id = _dragPart;
            _dragPart = null;
            _gesture?.Dispose();
            _gesture = null;
            if (id == null || !_dragMoved || Take == null) return;
            if (id == Take.PartId) _session.RequestSolve();
            else _session.SetParts(Take.Parts);
        }

        // ---------------------------------------------------------------------------------------- edit commands

        /// <summary>Starts the take, or the open part, at the playhead (its trim); the take's parts stay as they are.</summary>
        public void SetIn()
        {
            if (Take == null) return;
            if (_parts != null)
            {
                _parts.SetEdge(Playhead, true);
                return;
            }

            double t = Playhead, tout = TrimOut;
            _session.Edit("trimIn", e => e.TrimIn = Math.Max(0, Math.Min(t, tout - 0.05)));
        }

        /// <summary>Ends the take, or the open part, at the playhead (its trim); the take's parts stay as they are.</summary>
        public void SetOut()
        {
            if (Take == null) return;
            if (_parts != null)
            {
                _parts.SetEdge(Playhead, false);
                return;
            }

            double t = Playhead, tin = TrimIn;
            _session.Edit("trimOut", e => e.TrimOut = Math.Max(t, tin + 0.05));
        }

        /// <summary>Opens a part for editing: its own trims, settings and solve.</summary>
        public void EditPart(string id)
        {
            if (_parts != null && id != null && id != Take?.PartId) _ = _parts.EditAsync(id);
        }

        /// <summary>Remove the selected range from the take.</summary>
        public bool CutSelection()
        {
            if (Take == null || !HasSelection) return false;
            double a = SelectionStart, b = SelectionEnd;
            _session.Edit("cuts", e => e.Cuts.Add(new[] { a, b }));
            ClearSelection();
            return true;
        }

        /// <summary>Trim to the selected range.</summary>
        public bool KeepSelection()
        {
            if (Take == null || !HasSelection) return false;
            double a = SelectionStart, b = SelectionEnd;
            _session.Edit("trim", e =>
            {
                e.TrimIn = a;
                e.TrimOut = b;
            });
            ClearSelection();
            return true;
        }

        /// <summary>Remove every trim and cut.</summary>
        public void ResetEdits()
        {
            if (Take == null) return;
            _session.Edit("trim", e =>
            {
                e.TrimIn = 0;
                e.TrimOut = -1;
                e.Cuts.Clear();
            });
        }

        /// <summary>Restores the cut under a time; false when there is none.</summary>
        public bool RestoreCutAt(double t)
        {
            if (Take == null) return false;
            double[] cut = Take.Edits.Cuts.FirstOrDefault(c => t >= c[0] && t <= c[1]);
            if (cut == null) return false;
            double a = cut[0], b = cut[1];
            _session.Edit("cuts", e => e.Cuts.RemoveAll(c => c[0] == a && c[1] == b));
            return true;
        }
    }
}
