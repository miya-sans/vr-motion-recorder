using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Text;

namespace VRMR
{
    /// <summary>
    ///     The user's settings (settings.json in the app data folder, see <see cref="AppPaths" />). The file carries a
    ///     schema version: older files are upgraded when loaded (<see cref="SettingsMigrations" />), and keys this version
    ///     does not know are kept and written back, so two versions of the app can share one file.
    /// </summary>
    public sealed class Settings
    {
        /// <summary>The version of the settings file this code writes.</summary>
        public const int SchemaVersion = 2;

        /// <summary>The recorded sound's volume (1 = as played).</summary>
        public float AudioGain = 1f;

        /// <summary>
        ///     The sound recorded with takes: "" for the default output device, "device:" and an output device's id, or
        ///     "app:" and a program's name.
        /// </summary>
        public string AudioSource = "";

        /// <summary>The name shown for <see cref="AudioSource" /> while it is not available.</summary>
        public string AudioSourceName = "";

        public bool AutoLinkCalibration = true; // new takes use the latest matching calibration snapshot

        /// <summary>The avatar location relative to the project, or an absolute path.</summary>
        public string AvatarLibraryPath = "Avatars";

        public Dictionary<string, string>
            AvatarModelMap = new(); // avtr_ id -> model .meta path (Unity projects; library entries keep their own ids)

        /// <summary>The Blender to open exports in: its executable or its folder ("" = the best one found, see BlenderInstalls).</summary>
        public string BlenderPath = "";

        public CalibrationSettings CalibrationDefaults = new(); // used by clips without their own calibration settings
        public int CalibrationCountdownSeconds = 5; // 0 follows VRChat

        /// <summary>Manual Live tracker assignments keyed by local SteamVR device serial.</summary>
        public ImmutableDictionary<string, string> TrackerRoleOverrides { get; set; } = [];

        public int RecordCountdownSeconds;
        public bool CaptureFingers = true; // SteamVR Skeletal Input (Index finger tracking)

        /// <summary>Library entry used for avatars that match nothing ("" = the most used one, else the built-in mannequin).</summary>
        public string DefaultAvatar = "";

        public bool EnableHumr = true;
        public bool EnableOpenVR = true;

        public bool ExportFbx = true,
            ExportAnim = true,
            ExportFaceAnim = true,
            ExportParamsAnim = true,
            ExportOscJson,
            ExportHumrLog;

        /// <summary>Take export: also / only &lt;take&gt;_armature.fbx (no meshes); a folder per take inside the export folder.</summary>
        public bool ExportFbxArmature, ExportTakeFolders = true;

        public int ExportFps = 60;

        /// <summary>The exports location relative to the project, or an absolute path.</summary>
        public string ExportsPath = "Exports";

        public float EyeYawRange = 30f, EyePitchRange = 20f;

        /// <summary>
        ///     The mesh face shapes are keyed on in Unity animations ("" = the avatar's own face mesh, see
        ///     AvatarLibrary.FaceMeshFor).
        /// </summary>
        public string FaceMeshPath = "";

        public string FaceNaming = "UnifiedExpressions"; // UnifiedExpressions | ARKit | Raw
        public bool FbxIncludeFaceMesh = true, FbxIncludeTrackers, FbxIncludeCamera = true, FbxAvatarMesh = true;
        public bool FollowHumrTakes; // start/stop with HUMR in-world button
        public string HotkeyRecord = "F9";
        public string LastExportDir = "";

        /// <summary>Scene editor: the last scene open, the NLA panel height (unscaled px).</summary>
        public string LastScene = "";

        public int LegacyPort = 9001;
        /// <summary>
        ///     Also listen on <see cref="LegacyPort" /> when VRChat does not find the app through OSCQuery. Off by
        ///     default: face tracking apps such as Cymple own port 9001. Saved under a new key so the old default (on)
        ///     is not carried over.
        /// </summary>
        public bool ListenLegacyPort;
        public int OpenVRRate = 90;

        public bool
            OpenVRUtility = true; // utility app type (required for skeletal input); only connects to a running SteamVR

        /// <summary>
        ///     The meshes left out of the 3D view, per avatar (its library id, else its model file): mesh names. The view
        ///     reads it while drawing: replace the dictionary to change it.
        /// </summary>
        public Dictionary<string, List<string>> PreviewHiddenMeshes = new();

        /// <summary>Play a take's recorded sound with it.</summary>
        public bool PlayAudio = true;

        public bool PreviewMesh = true, PreviewSkeleton; // avatar mesh from its FBX in the 3D view
        public bool PreviewWhileRecording = true;
        /// <summary>The shared root for relative library paths.</summary>
        public string ProjectFolder;

        /// <summary>Record the sound of <see cref="AudioSource" /> next to each new take (<see cref="TakeAudio" />).</summary>
        public bool RecordAudio;

        public string RecordTriggerParam = "VRMR/Record";

        /// <summary>The recordings location relative to the project, or an absolute path.</summary>
        public string RecordingsPath = "Recordings";

        /// <summary>3D view: the axis gizmo in the top-right corner, which picks the side the camera looks from.</summary>
        public bool ShowAxisGizmo = true;

        /// <summary>3D view guides: the outline of the planted feet, tinted by whether the centre of mass is over it.</summary>
        public bool ShowBalance;

        /// <summary>3D view guides: a ring under each foot that fills while it is planted.</summary>
        public bool ShowContacts = true;

        /// <summary>3D view: draw the headset, controllers and trackers.</summary>
        public bool ShowDevices = true;

        /// <summary>3D view guides: an arrow on the floor in the direction the avatar faces.</summary>
        public bool ShowFacing = true;

        /// <summary>The headset's model in the 3D view's devices (off: it covers the avatar's face).</summary>
        public bool ShowHmdModel;

        /// <summary>3D view guides: the avatar's path on the floor, with footprints.</summary>
        public bool ShowMotionPath = true;

        /// <summary>3D view: the SteamVR play area's outline and the base stations (live, and takes that recorded them).</summary>
        public bool ShowPlayArea = true, ShowBaseStations = true;

        /// <summary>3D view: the view's name, the frame, the avatar's position, facing and speed in the top-left corner.</summary>
        public bool ShowViewInfo = true;

        public float Smoothing = 0.25f;
        public List<string> UnityProjects = new();
        public bool UseOscQuery = true;
        public int VrcInputPort = 9000;

        public bool
            WatchCalibrations = true; // save every VRChat full-body calibration as a snapshot (calibration library)


        Dictionary<string, object>
            _loaded; // the file as it was read (after upgrading), for the keys this version does not know

        /// <summary>Default settings for the current paths.</summary>
        public Settings() : this(AppPaths.Current) { }

        /// <summary>Default settings whose folders and file belong to <paramref name="paths" />.</summary>
        public Settings(AppPaths paths)
        {
            Paths = paths ?? throw new ArgumentNullException(nameof(paths));
            ProjectFolder = paths.DocumentsDir;
            if (paths.DataRoot != null) RecordingsPath = ".";
        }

        /// <summary>
        ///     Avatar library: base models (*.vrmavatar.json) the takes are solved onto (AvatarLibrary). Defaults to
        ///     <see cref="AppPaths.AvatarLibraryDir" />.
        /// </summary>
        public string AvatarLibraryDir
        {
            get => ResolveFolder(AvatarLibraryPath);
            set => AvatarLibraryPath = value;
        }

        /// <summary>The resolved exports folder.</summary>
        public string ExportsDir
        {
            get => ResolveFolder(ExportsPath);
            set => ExportsPath = value;
        }

        /// <summary>The resolved recordings folder.</summary>
        public string RecordingsDir
        {
            get => ResolveFolder(RecordingsPath);
            set => RecordingsPath = value;
        }

        /// <summary>The app data folder in use. New code asks <see cref="AppPaths" /> directly.</summary>
        public static string AppDataDir => AppPaths.Current.AppDataDir;

        /// <summary>The settings file in use. New code asks <see cref="AppPaths" /> directly.</summary>
        public static string FilePath => AppPaths.Current.SettingsFile;

        /// <summary>The schema version of the file these settings were loaded from (0 = there was no file).</summary>
        public int LoadedSchema { get; private set; }

        /// <summary>The paths these settings belong to (their file, and the defaults of their folders).</summary>
        public AppPaths Paths { get; }

        /// <summary>The settings of the current paths (<see cref="AppPaths.Current" />); defaults when there is no file yet.</summary>
        public static Settings Load()
        {
            return Load(AppPaths.Current);
        }

        /// <summary>The settings stored under <paramref name="paths" />; defaults when there is no file or it cannot be read.</summary>
        public static Settings Load(AppPaths paths)
        {
            var s = new Settings(paths);
            try
            {
                if (!File.Exists(paths.SettingsFile)) return s;
                var d = Json.ParseObject(File.ReadAllText(paths.SettingsFile, Encoding.UTF8));
                if (d == null) return s;
                s.LoadedSchema = SettingsMigrations.Upgrade(d);
                s._loaded = d;
                s.Read(d);
            }
            catch (Exception ex) { AppLog.Warn("Settings load failed: " + ex.Message); }

            return s;
        }

        void Read(Dictionary<string, object> d)
        {
            // folders: a missing or empty entry means the default location
            ProjectFolder = NonEmpty(d.GetStr("projectFolder"), ProjectFolder);
            RecordingsPath = NonEmpty(d.GetStr("recordingsDir"), d.ContainsKey("projectFolder") ? RecordingsPath : ".");
            AvatarLibraryPath = NonEmpty(d.GetStr("avatarLibraryDir"), AvatarLibraryPath);
            ExportsPath = NonEmpty(d.GetStr("exportsDir"), ExportsPath);
            if (!d.ContainsKey("projectFolder"))
            {
                if (!string.IsNullOrWhiteSpace(d.GetStr("recordingsDir")))
                    RecordingsPath = Path.GetFullPath(RecordingsPath);
                if (!string.IsNullOrWhiteSpace(d.GetStr("avatarLibraryDir")))
                    AvatarLibraryPath = Path.GetFullPath(AvatarLibraryPath);
                if (!string.IsNullOrWhiteSpace(d.GetStr("exportsDir")))
                    ExportsPath = Path.GetFullPath(ExportsPath);
            }
            UnityProjects = ToStrList(d.GetList("unityProjects")) ?? UnityProjects;
            var map = d.GetObj("avatarModelMap");
            if (map != null)
                foreach (var kv in map)
                    if (kv.Value is string v)
                        AvatarModelMap[kv.Key] = v;
            var roles = d.GetObj("trackerRoleOverrides");
            if (roles != null)
                foreach (var kv in roles)
                    if (kv.Value is string role && role.Length > 0)
                        TrackerRoleOverrides = TrackerRoleOverrides.SetItem(kv.Key, role);
            DefaultAvatar = d.GetStr("defaultAvatar", DefaultAvatar);
            UseOscQuery = d.GetBool("useOscQuery", UseOscQuery);
            ListenLegacyPort = d.GetBool("udpFallback", ListenLegacyPort);
            LegacyPort = d.GetInt("legacyPort", LegacyPort);
            VrcInputPort = d.GetInt("vrcInputPort", VrcInputPort);
            EnableOpenVR = d.GetBool("enableOpenVR", EnableOpenVR);
            CaptureFingers = d.GetBool("captureFingers", CaptureFingers);
            OpenVRUtility = d.GetBool("openVRUtility", OpenVRUtility);
            OpenVRRate = d.GetInt("openVRRate", OpenVRRate);
            EnableHumr = d.GetBool("enableHumr", EnableHumr);
            FollowHumrTakes = d.GetBool("followHumrTakes", FollowHumrTakes);
            int calibrationDelay = d.GetInt("calibrationCountdownSeconds", 5);
            CalibrationCountdownSeconds = calibrationDelay is 0 or 1 or 3 or 5 ? calibrationDelay : 5;
            int recordDelay = d.GetInt("recordCountdownSeconds", 0);
            RecordCountdownSeconds = recordDelay is 1 or 3 or 5 ? recordDelay : 0;
            HotkeyRecord = d.GetStr("hotkeyRecord", HotkeyRecord);
            RecordTriggerParam = d.GetStr("recordTriggerParam", RecordTriggerParam);
            PreviewWhileRecording = d.GetBool("previewWhileRecording", PreviewWhileRecording);
            RecordAudio = d.GetBool("recordAudio", RecordAudio);
            AudioSource = d.GetStr("audioSource", AudioSource);
            AudioSourceName = d.GetStr("audioSourceName", AudioSourceName);
            AudioGain = Math.Clamp(d.GetF("audioGain", AudioGain), 0f, 4f);
            PlayAudio = d.GetBool("playAudio", PlayAudio);
            var cal = d.GetObj("calibrationDefaults");
            if (cal != null) CalibrationDefaults = CalibrationSettings.FromJson(cal);
            WatchCalibrations = d.GetBool("watchCalibrations", WatchCalibrations);
            AutoLinkCalibration = d.GetBool("autoLinkCalibration", AutoLinkCalibration);
            ExportFps = d.GetInt("exportFps", ExportFps);
            FaceMeshPath = d.GetStr("faceMeshPath", FaceMeshPath);
            FaceNaming = d.GetStr("faceNaming", FaceNaming);
            ExportFbx = d.GetBool("exportFbx", ExportFbx);
            ExportAnim = d.GetBool("exportAnim", ExportAnim);
            ExportFaceAnim = d.GetBool("exportFaceAnim", ExportFaceAnim);
            ExportParamsAnim = d.GetBool("exportParamsAnim", ExportParamsAnim);
            ExportOscJson = d.GetBool("exportOscJson", ExportOscJson);
            ExportHumrLog = d.GetBool("exportHumrLog", ExportHumrLog);
            FbxIncludeFaceMesh = d.GetBool("fbxFaceMesh", FbxIncludeFaceMesh);
            FbxIncludeTrackers = d.GetBool("fbxTrackers", FbxIncludeTrackers);
            FbxIncludeCamera = d.GetBool("fbxCamera", FbxIncludeCamera);
            FbxAvatarMesh = d.GetBool("fbxAvatarMesh", FbxAvatarMesh);
            LastExportDir = d.GetStr("lastExportDir", LastExportDir);
            ExportFbxArmature = d.GetBool("exportFbxArmature", ExportFbxArmature);
            ExportTakeFolders = d.GetBool("exportTakeFolders", ExportTakeFolders);
            EyeYawRange = d.GetF("eyeYawRange", EyeYawRange);
            EyePitchRange = d.GetF("eyePitchRange", EyePitchRange);
            Smoothing = d.GetF("smoothing", Smoothing);
            BlenderPath = d.GetStr("blenderPath", BlenderPath);
            PreviewMesh = d.GetBool("previewMesh", PreviewMesh);
            PreviewSkeleton = d.GetBool("previewSkeleton", PreviewSkeleton);
            var hidden = d.GetObj("previewHiddenMeshes");
            if (hidden != null)
                foreach (var kv in hidden)
                    if (ToStrList(kv.Value as List<object>) is { Count: > 0 } names)
                        PreviewHiddenMeshes[kv.Key] = names;
            ShowDevices = d.GetBool("showDevices", ShowDevices);
            ShowHmdModel = d.GetBool("showHmdModel", ShowHmdModel);
            ShowPlayArea = d.GetBool("showPlayArea", ShowPlayArea);
            ShowBaseStations = d.GetBool("showBaseStations", ShowBaseStations);
            ShowContacts = d.GetBool("showContacts", ShowContacts);
            ShowBalance = d.GetBool("showBalance", ShowBalance);
            ShowFacing = d.GetBool("showFacing", ShowFacing);
            ShowMotionPath = d.GetBool("showMotionPath", ShowMotionPath);
            ShowViewInfo = d.GetBool("showViewInfo", ShowViewInfo);
            ShowAxisGizmo = d.GetBool("showAxisGizmo", ShowAxisGizmo);
            LastScene = d.GetStr("lastScene", LastScene);
        }

        static string NonEmpty(string value, string fallback)
        {
            return string.IsNullOrWhiteSpace(value) ? fallback : value;
        }

        /// <summary>Resolves a library location against the project folder.</summary>
        public string ResolveFolder(string folder)
        {
            return Path.GetFullPath(Path.Combine(ProjectFolder, folder));
        }

        static List<string> ToStrList(List<object> l)
        {
            if (l == null) return null;
            var r = new List<string>();
            foreach (object o in l)
                if (o is string s)
                    r.Add(s);
            return r;
        }

        /// <summary>The file's content: the schema version, every key of the loaded file, then this version's values over them.</summary>
        public Dictionary<string, object> ToJson()
        {
            var d = new Dictionary<string, object> { ["schema"] = Math.Max(SchemaVersion, LoadedSchema) };
            if (_loaded != null)
                foreach (var kv in _loaded)
                    if (kv.Key != "schema")
                        d[kv.Key] = kv.Value;

            d["projectFolder"] = ProjectFolder;
            d["recordingsDir"] = RecordingsPath;
            d["avatarLibraryDir"] = AvatarLibraryPath;
            d["exportsDir"] = ExportsPath;
            d["unityProjects"] = new List<object>(UnityProjects);
            var map = new Dictionary<string, object>();
            foreach (var kv in AvatarModelMap) map[kv.Key] = kv.Value;
            d["avatarModelMap"] = map;
            d["defaultAvatar"] = DefaultAvatar;
            d["useOscQuery"] = UseOscQuery;
            d["udpFallback"] = ListenLegacyPort;
            d["legacyPort"] = LegacyPort;
            d["vrcInputPort"] = VrcInputPort;
            d["enableOpenVR"] = EnableOpenVR;
            d["captureFingers"] = CaptureFingers;
            d["openVRUtility"] = OpenVRUtility;
            d["openVRRate"] = OpenVRRate;
            d["enableHumr"] = EnableHumr;
            d["followHumrTakes"] = FollowHumrTakes;
            d["calibrationCountdownSeconds"] = CalibrationCountdownSeconds;
            d["recordCountdownSeconds"] = RecordCountdownSeconds;
            d["hotkeyRecord"] = HotkeyRecord;
            d["recordTriggerParam"] = RecordTriggerParam;
            d["previewWhileRecording"] = PreviewWhileRecording;
            d["recordAudio"] = RecordAudio;
            d["audioSource"] = AudioSource;
            d["audioSourceName"] = AudioSourceName;
            d["audioGain"] = (double)AudioGain;
            d["playAudio"] = PlayAudio;
            d["calibrationDefaults"] = CalibrationDefaults.ToJson();
            var roles = new Dictionary<string, object>();
            foreach (var kv in TrackerRoleOverrides) roles[kv.Key] = kv.Value;
            d["trackerRoleOverrides"] = roles;
            d["watchCalibrations"] = WatchCalibrations;
            d["autoLinkCalibration"] = AutoLinkCalibration;
            d["exportFps"] = ExportFps;
            d["faceMeshPath"] = FaceMeshPath;
            d["faceNaming"] = FaceNaming;
            d["exportFbx"] = ExportFbx;
            d["exportAnim"] = ExportAnim;
            d["exportFaceAnim"] = ExportFaceAnim;
            d["exportParamsAnim"] = ExportParamsAnim;
            d["exportOscJson"] = ExportOscJson;
            d["exportHumrLog"] = ExportHumrLog;
            d["fbxFaceMesh"] = FbxIncludeFaceMesh;
            d["fbxTrackers"] = FbxIncludeTrackers;
            d["fbxCamera"] = FbxIncludeCamera;
            d["fbxAvatarMesh"] = FbxAvatarMesh;
            d["lastExportDir"] = LastExportDir;
            d["exportFbxArmature"] = ExportFbxArmature;
            d["exportTakeFolders"] = ExportTakeFolders;
            d["eyeYawRange"] = (double)EyeYawRange;
            d["eyePitchRange"] = (double)EyePitchRange;
            d["smoothing"] = (double)Smoothing;
            d["blenderPath"] = BlenderPath;
            d["previewMesh"] = PreviewMesh;
            d["previewSkeleton"] = PreviewSkeleton;
            d["previewHiddenMeshes"] = PreviewHiddenMeshes.Where(kv => kv.Value.Count > 0)
                .ToDictionary(kv => kv.Key, kv => (object)new List<object>(kv.Value));
            d["showDevices"] = ShowDevices;
            d["showHmdModel"] = ShowHmdModel;
            d["showPlayArea"] = ShowPlayArea;
            d["showBaseStations"] = ShowBaseStations;
            d["showContacts"] = ShowContacts;
            d["showBalance"] = ShowBalance;
            d["showFacing"] = ShowFacing;
            d["showMotionPath"] = ShowMotionPath;
            d["showViewInfo"] = ShowViewInfo;
            d["showAxisGizmo"] = ShowAxisGizmo;
            d["lastScene"] = LastScene;
            return d;
        }

        /// <summary>Writes the settings to the file of the paths they belong to. A failure is logged, not thrown.</summary>
        public void Save()
        {
            try
            {
                Directory.CreateDirectory(Paths.AppDataDir);
                // written next to the file and moved over it, so a crash cannot leave half a settings file
                string tmp = Paths.SettingsFile + ".tmp";
                File.WriteAllText(tmp, Json.Serialize(ToJson(), true), Encoding.UTF8);
                File.Move(tmp, Paths.SettingsFile, true);
            }
            catch (Exception ex) { AppLog.Warn("Settings save failed: " + ex.Message); }
        }

        /// <summary>What the environment probe needs to know about these settings.</summary>
        public ProbeOptions ProbeOptions()
        {
            return new ProbeOptions
            {
                BlenderPath = BlenderPath ?? "", RecordingsDir = RecordingsDir, AvatarLibraryDir = AvatarLibraryDir,
                ExportsDir = ExportsDir, UnityProjects = new List<string>(UnityProjects)
            };
        }
    }

    /// <summary>
    ///     Upgrades a settings file read by an older version. Each step takes the parsed file from one schema version to
    ///     the next and is safe to run again on a file that was already upgraded (another version of the app may write
    ///     the file back without the schema number).
    /// </summary>
    public static class SettingsMigrations
    {
        /// <summary>
        ///     Upgrades <paramref name="file" /> in place to <see cref="Settings.SchemaVersion" />. Returns the version it
        ///     had.
        /// </summary>
        public static int Upgrade(Dictionary<string, object> file)
        {
            int from = Math.Max(1, file.GetInt("schema", 1)); // files from before the schema number are version 1
            if (from < 2) ToVersion2(file);
            file["schema"] = Math.Max(from, Settings.SchemaVersion);
            return from;
        }

        /// <summary>Version 2: calibration settings as one object with the current defaults; the face mesh found per avatar.</summary>
        static void ToVersion2(Dictionary<string, object> d)
        {
            // the user's eye height used to be a setting of its own
            float eye = d.GetF("realEyeHeight");
            if (d.GetObj("calibrationDefaults") == null && eye > 0.3f)
                d["calibrationDefaults"] = new CalibrationSettings
                    { Height = CalHeightMode.EyeHeight, HeightValue = eye }.ToJson();
            d.Remove("realEyeHeight");
            // defaults that were never changed from the first version's (measured height, lock both) follow the current
            // defaults: VRChat's User Real Height, and the head locked to the headset like the hands to the controllers
            var first = new CalibrationSettings { Height = CalHeightMode.Measure, Lock = CalLock.Both };
            var cal = d.GetObj("calibrationDefaults");
            if (cal != null && CalibrationSettings.FromJson(cal).SameAs(first)) d.Remove("calibrationDefaults");
            // the face mesh used to default to the most common mesh name; empty now means "the avatar's own face mesh"
            if (d.GetStr("faceMeshPath", "") == "Body") d["faceMeshPath"] = "";
        }
    }
}
