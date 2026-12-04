using System;
using System.Collections.Generic;
using System.Linq;
using VRMR.App.Services;

namespace VRMR.App.Viewport
{
    /// <summary>
    ///     Shows the open take in the 3D view at the playhead: the solved pose, the face, the take's devices and camera, and
    ///     its room. A placement that is not solved in yet (a gizmo drag) is previewed by moving the last solve.
    /// </summary>
    public sealed class TakePresenter
    {
        readonly PlaybackClock _clock;
        readonly Dictionary<string, float> _face = new();
        readonly PoseGuides _guides = new();
        readonly Action _onContactsReady;
        readonly RoomService _rooms;
        readonly TakeSession _session;
        SteamVRRoom _room;
        Recording _roomOf;

        /// <summary>The render model of each role's device, for the clip they were worked out for.</summary>
        Dictionary<string, string> _models = new();

        BakedClip _modelsOf;
        bool _calibrationPose;

        public TakePresenter(TakeSession session, PlaybackClock clock, RoomService rooms)
        {
            _session = session;
            _clock = clock;
            _rooms = rooms;
            _onContactsReady = () => ContactsReady?.Invoke();
        }

        /// <summary>The solved clip's foot contacts were worked out (raised on a worker thread): show the frame again.</summary>
        public event Action ContactsReady;

        /// <summary>The frame last shown (for the overlay and the transport).</summary>
        public int Frame { get; private set; }
        public int LastFrame { get; private set; }

        internal SimulatedBenchmarkDevices BenchmarkDevices { get; set; }

        /// <summary>What the view adds to the last solve: the take's placement now relative to the one it was solved with.</summary>
        public Pose PlacementDelta()
        {
            var r = _session.Take;
            var c = _session.Clip ?? _session.PlayheadClip;
            if (r == null || c == null) return Pose.Identity;
            return r.Edits.Placement * c.Placement.Inverse;
        }

        static bool IsIdentity(Pose p)
        {
            return p.pos.SqrLength < 1e-12f && Math.Abs(Math.Abs(p.rot.w) - 1) < 1e-7f;
        }

        /// <summary>
        ///     Show the calibration moment of the segment at the playhead instead of the solved pose: the avatar's T-pose as
        ///     the trackers were bound to it, and the devices then.
        /// </summary>
        public bool CalibrationPose
        {
            get => _calibrationPose;
            set
            {
                _calibrationPose = value;
                if (!value) ShownCalibration = null;
            }
        }

        /// <summary>The calibration pose the view shows (centered: the avatar's root at the origin, facing +Z), or null.</summary>
        public CalibrationPose ShownCalibration { get; private set; }

        /// <summary>The body tracker picked in the calibration view, or "".</summary>
        public string SelectedTracker { get; set; } = "";

        /// <summary>Tracker moves not solved in yet, by role (view space, avatar metres): a drag, its mirror, a typed offset.</summary>
        public Dictionary<string, Vec3> PreviewOffsets { get; } = new();

        /// <summary>A body tracker of the shown calibration that can be moved (bound, not a head or hand).</summary>
        public static bool IsBodyTracker(CalibrationPose cal, string role)
        {
            return role != "Head" && role != "LeftHand" && role != "RightHand" && cal.Devices.ContainsKey(role) &&
                   !cal.Unused.Contains(role);
        }

        /// <summary>Where a device of the shown calibration is drawn (drag included).</summary>
        public bool CalibrationDevice(string role, out Vec3 pos)
        {
            pos = Vec3.Zero;
            var cal = ShownCalibration;
            if (cal == null || !cal.Devices.TryGetValue(role, out var p)) return false;
            pos = cal.Root.Inverse.TransformPoint(p.pos);
            if (PreviewOffsets.TryGetValue(role, out var d)) pos += d;
            return true;
        }

        /// <summary>The segment's calibration pose at a clip frame, or null.</summary>
        static CalibrationPose CalibrationAt(BakedClip c, int f)
        {
            var cal = c.Calibration;
            if (cal == null) return null;
            var seg = cal.FrameSegment != null && f >= 0 && f < cal.FrameSegment.Length &&
                      cal.FrameSegment[f] >= 0 && cal.FrameSegment[f] < cal.Segments.Count
                ? cal.Segments[cal.FrameSegment[f]]
                : cal;
            return seg.Pose;
        }

        /// <summary>Fills the view with the take at the playhead. Returns false when there is nothing solved to show.</summary>
        public bool Show(IViewport view, double? previewTime = null)
        {
            var timeline = _session.Clip;
            var playheadClip = _session.PlayheadClip;
            var c = timeline ?? playheadClip;
            var r = _session.Take;
            ShownCalibration = null;
            if (c == null || r == null || c.Profile == null) return false;
            var scene = view.Scene;
            scene.PlayArea = null; // the live play area doesn't apply to a replay; the take's own follows below
            int f;
            if (timeline == null) f = 0;
            else if (previewTime is double time)
            {
                f = NearestSourceFrame(c, time);
                if (Math.Abs(c.SourceTime[f] - time) > 1 / c.Fps)
                {
                    _session.RequestPreviewClip();
                    if (_session.PreviewClip != null)
                    {
                        c = _session.PreviewClip;
                        f = NearestSourceFrame(c, time);
                    }
                }
            }
            else if (!_session.ClipIsCurrent) f = NearestSourceFrame(c, _clock.Playhead);
            else f = c.FrameAt(r.Edits.SourceToEdited(_clock.Playhead, r.Duration));

            Frame = f;
            LastFrame = c.Frames - 1;
            if (previewTime == null && playheadClip != null &&
                Math.Abs(playheadClip.SourceTime[0] - _clock.Playhead) < 0.5 / playheadClip.Fps)
            {
                c = playheadClip;
                f = 0;
            }

            if (scene.Profile != c.Profile) scene.SetProfile(c.Profile);
            if (_modelsOf != c)
            {
                _modelsOf = c;
                _models = RenderModels(r, c);
            }

            var calPose = CalibrationPose ? CalibrationAt(c, f) : null;
            ShownCalibration = calPose;
            _face.Clear();
            scene.Markers.Clear();
            if (calPose != null)
            {
                ShowCalibration(scene, c, calPose);
                scene.ClearGuides();
                scene.Overlay = "Calibration pose";
                scene.OverlayRight = "";
                view.SceneChanged();
                return true;
            }

            ShowFrame(scene, c, f);
            string roomNote = ShowRoom(view, c, r, f);
            scene.Overlay = BodySourceText(c.BodySource) + (roomNote.Length > 0 ? "\n" + roomNote : "");
            scene.OverlayRight = "";
            var d = r.Edits.Placement * c.Placement.Inverse;
            if (!IsIdentity(d)) scene.Transform(d);
            var o = view.Options;
            // contacts of the solved clip only: a preview clip is short-lived
            var track = c == _session.Clip && (o.Contacts || o.Balance || o.Path)
                ? ContactTrack.For(c, _onContactsReady)
                : null;
            _guides.ShowTake(scene, o, c, f, d, track);
            scene.InfoFrame = Frame;
            scene.InfoLastFrame = LastFrame;
            scene.InfoFps = c.Fps;
            if (BenchmarkDevices is { } devices) devices.Fill(scene, Clock.Now);
            view.SceneChanged();
            return true;
        }

        /// <summary>
        ///     The avatar in its rest T-pose at the origin facing +Z, and the devices at the calibration moment where they
        ///     were against it.
        /// </summary>
        void ShowCalibration(ViewScene scene, BakedClip c, CalibrationPose cal)
        {
            var p = c.Profile;
            for (int i = 0; i < p.Nodes.Count; i++)
            {
                scene.NodePos[i] = p.RestWorldPos[i] * cal.Scale;
                scene.NodeRot[i] = p.RestWorldRot[i];
            }

            scene.MeshScale = cal.Scale;
            scene.FaceWeights = _face;
            float size = c.Calibration.TrackScale > 0.05f ? c.Calibration.TrackScale : 1f;
            var toView = cal.Root.Inverse;
            foreach (var kv in cal.Devices)
            {
                var pose = toView * kv.Value;
                if (PreviewOffsets.TryGetValue(kv.Key, out var d)) pose = new Pose(pose.pos + d, pose.rot);
                var m = DeviceMarker(kv.Key, pose, size, cal.Unused.Contains(kv.Key));
                m.RenderModel = _models.GetValueOrDefault(kv.Key);
                if (kv.Key == SelectedTracker) m.Tint = MarkerTint.Accent;
                scene.Markers.Add(m);
            }
        }

        static ViewMarker DeviceMarker(string role, Pose pose, float size, bool faded)
        {
            bool hand = role == "LeftHand" || role == "RightHand", head = role == "Head";
            return new ViewMarker
            {
                Pose = pose,
                Size = size,
                NoDropLine = true,
                Faded = faded,
                Tint = head ? MarkerTint.Head :
                    role == "LeftHand" ? MarkerTint.Left :
                    role == "RightHand" ? MarkerTint.Right : MarkerTint.Tracker,
                Kind = head ? MarkerKind.Headset : hand ? MarkerKind.Controller : MarkerKind.Tracker
            };
        }

        /// <summary>The solved pose, face, camera and devices at clip frame f.</summary>
        void ShowFrame(ViewScene scene, BakedClip c, int f)
        {
            c.EvaluateNodes(f, scene.NodePos, scene.NodeRot);
            scene.MeshScale = c.ScaleAt(f);
            foreach (var kv in c.Face) _face[kv.Key] = kv.Value[f];
            scene.FaceWeights = _face;
            if (c.Camera != null && c.CameraValid[f])
                scene.Markers.Add(new ViewMarker
                {
                    Pose = c.Camera[f], Tint = MarkerTint.Camera, Kind = MarkerKind.Camera, Size = 1, Label = "camera"
                });
            // devices as small models at the tracking scale (like VRChat, where the controllers shrink with the avatar)
            float size = c.Calibration != null && c.Calibration.TrackScale > 0.05f ? c.Calibration.TrackScale : 1f;
            foreach (var kv in c.Trackers)
                if (c.TrackerValid[kv.Key][f])
                {
                    var m = DeviceMarker(kv.Key, kv.Value[f], size, false);
                    m.RenderModel = _models.GetValueOrDefault(kv.Key);
                    scene.Markers.Add(m);
                }
        }

        /// <summary>
        ///     The render model of each role's device in a take: the headset, the controllers by hand, and the trackers by
        ///     the body role the solve gave them (kept in the clip, so a solve kept from before still knows them).
        /// </summary>
        static Dictionary<string, string> RenderModels(Recording r, BakedClip clip)
        {
            var models = new Dictionary<string, string>(clip.TrackerModels);
            foreach (var d in r.Devices)
            {
                string model = d.Info.GetStr("renderModel", "");
                if (model.Length == 0) continue;
                string role = d.DeviceClass == 1
                    ? "Head"
                    : d.DeviceClass == 2 && d.ControllerRole == 1
                        ? "LeftHand"
                        : d.DeviceClass == 2 && d.ControllerRole == 2
                            ? "RightHand"
                            : d.BodyRole.Length > 0 ? d.BodyRole : d.AutoBodyRole;
                if (!string.IsNullOrEmpty(role)) models.TryAdd(role, model);
            }

            return models;
        }

        static int NearestSourceFrame(BakedClip clip, double time)
        {
            var samples = clip.SourceTime;
            int index = Array.BinarySearch(samples, time);
            if (index >= 0) return index;
            int next = ~index;
            if (next == 0) return 0;
            if (next == samples.Length) return next - 1;
            return time - samples[next - 1] <= samples[next] - time ? next - 1 : next;
        }

        /// <summary>The body source in the user's words.</summary>
        public static string BodySourceText(string source)
        {
            return source == "humr" ? "VRChat IK" : source == "ik" ? "IK solve" : "No body";
        }

        /// <summary>
        ///     The take's play area and base stations, mapped like its devices at frame f. Takes that recorded their own room
        ///     use it; older ones are shown with the SteamVR room as last seen, but only when the take's headset stayed mostly
        ///     inside that play area. Returns a note for the overlay ("" for the take's own room).
        /// </summary>
        string ShowRoom(IViewport view, BakedClip c, Recording r, int f)
        {
            if (_roomOf != r)
            {
                _roomOf = r;
                lock (r.Sync) _room = SteamVRRoom.From(r);
            }

            var room = _room;
            bool approx = false;
            if (room == null)
            {
                room = _rooms.Known;
                approx = room != null;
            }

            if (room == null || c.Room == null || f < 0 || f >= c.Room.Length || c.RoomScale[f] <= 0) return "";
            bool wanted = view.Options.PlayArea || view.Options.BaseStations;
            if (approx && room.PlayArea != null)
            {
                float fit = _rooms.Fit(r, room);
                if (fit < 0.6f)
                    return wanted
                        ? $"Room not shown: SteamVR's room now doesn't fit this take (headset inside the play area {fit * 100:0}% of the time)"
                        : "";
            }

            var m = c.Room[f];
            float k = c.RoomScale[f];
            var scene = view.Scene;
            if (room.PlayArea != null) scene.PlayArea = room.PlayArea.Select(p => m.TransformPoint(p * k)).ToArray();
            foreach (var s in room.BaseStations)
                scene.Markers.Add(new ViewMarker
                {
                    Pose = new Pose(m.TransformPoint(s.Pose.pos * k), (m.rot * s.Pose.rot).Normalized),
                    Tint = MarkerTint.Station, Kind = MarkerKind.BaseStation,
                    RenderModel = StationModel(s),
                    Size = k, FovL = s.FovL, FovR = s.FovR, FovT = s.FovT, FovB = s.FovB, NoDropLine = true
                });
            return approx && wanted ? "Room: SteamVR's room as it is now (this take didn't record its own)" : "";
        }

        /// <summary>
        ///     A base station's render model: as recorded, else the one SteamVR reported for the same station, else told
        ///     apart by its field of view (2.0 stations see about 160° across, 1.0 stations about 120°).
        /// </summary>
        string StationModel(SteamVRRoom.Station s)
        {
            if (!string.IsNullOrEmpty(s.RenderModel)) return s.RenderModel;
            var known = _rooms.Known;
            if (known != null)
                foreach (var other in known.BaseStations)
                    if (other.Serial == s.Serial && !string.IsNullOrEmpty(other.RenderModel))
                        return other.RenderModel;
            return s.FovL > 0 && s.FovL + s.FovR < 140 ? "lh_basestation_vive" : "lh_basestation_valve_gen2";
        }

        /// <summary>The avatar as the view shows it at the playhead (placement included). False when no body is solved.</summary>
        public bool ShownPose(out Vec3[] positions, out Quat[] rotations, out int frame)
        {
            positions = null;
            rotations = null;
            frame = 0;
            var c = _session.Clip;
            var r = _session.Take;
            if (c == null || r == null || c.Profile == null || c.BodySource == "none") return false;
            frame = c.FrameAt(r.Edits.SourceToEdited(_clock.Playhead, r.Duration));
            int n = c.Profile.Nodes.Count;
            positions = new Vec3[n];
            rotations = new Quat[n];
            c.EvaluateNodes(frame, positions, rotations);
            var d = PlacementDelta();
            for (int i = 0; i < n; i++)
            {
                positions[i] = d.TransformPoint(positions[i]);
                rotations[i] = (d.rot * rotations[i]).Normalized;
            }

            return true;
        }
    }
}
