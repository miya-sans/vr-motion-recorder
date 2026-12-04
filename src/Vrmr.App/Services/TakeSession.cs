using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace VRMR.App.Services
{
    /// <summary>Where the solve of the open take stands.</summary>
    public enum SolveState
    {
        /// <summary>No take, or nothing to solve.</summary>
        None,

        /// <summary>An edit arrived; the solve starts once edits pause.</summary>
        Waiting,
        Solving,

        /// <summary>The clip shows the take as it is now.</summary>
        Done,
        Failed
    }

    /// <summary>
    ///     The open take: loading it, the list of edits, undo and redo, saving, and the background solve that turns it
    ///     into a clip. Edits never touch the raw data and never block: each one swaps in a new edit list and the solve
    ///     follows a moment later on a worker, cancelling the one before.
    /// </summary>
    public sealed class TakeSession : IDisposable
    {
        /// <summary>Wait after the last edit before solving again.</summary>
        public static readonly TimeSpan SolveDelay = TimeSpan.FromMilliseconds(350);

        /// <summary>How much memory the solves kept for going back to them may take (estimated).</summary>
        public const long SolveCacheBytes = 384L << 20;

        readonly AvatarLibrary _avatars;

        readonly SettingsStore _settings;

        /// <summary>Finished solves by what they were solved from, the most recent last.</summary>
        readonly List<(string Key, BakedClip Clip, long Ms)> _solved = new();

        readonly Debouncer _solveSoon;
        readonly List<TaskCompletionSource<bool>> _solveWaiters = new();
        readonly StatusService _status;
        readonly IUiDispatcher _ui;
        int _editVersion, _solvedVersion = -1, _solveRun, _openRun;
        volatile float _progress;
        int _progressPosted;
        bool _previewPlaying;
        Action<double> _queuePlayhead;
        bool _restoring;

        /// <summary>The whole take's name when it was opened or last saved: a new name moves its file.</summary>
        string _savedName;

        CancellationTokenSource _previewCancel;
        CancellationTokenSource _solveCancel;

        public TakeSession(SettingsStore settings, AvatarLibrary avatars, IUiDispatcher ui, StatusService status,
            Func<double> now = null)
        {
            _settings = settings;
            _avatars = avatars;
            _ui = ui;
            _status = status;
            History = new EditHistory(now);
            _solveSoon = new Debouncer(ui, SolveDelay, StartSolve);
            _settings.Changed += OnSettingsChanged;
        }

        /// <summary>The open take, or null.</summary>
        public Recording Take { get; private set; }

        /// <summary>The last finished solve of the open take (it may be one edit behind while <see cref="Solve" /> is not Done).</summary>
        public BakedClip Clip { get; private set; }

        /// <summary>Edits not saved yet.</summary>
        public bool Dirty { get; private set; }

        /// <summary>The take had no skeleton of its own: the base model its avatar matches in the library was used.</summary>
        public bool AutoProfile { get; private set; }

        /// <summary>True while a take is being read from disk.</summary>
        public bool Opening { get; private set; }

        public SolveState Solve { get; private set; }

        /// <summary>0..1 while solving.</summary>
        public float SolveProgress => _progress;

        /// <summary>Why the last solve failed, in the solver's words.</summary>
        public string SolveError { get; private set; }

        /// <summary>How long the last solve took.</summary>
        public long SolveMilliseconds { get; private set; }

        /// <summary>True when <see cref="Clip" /> reflects every edit made so far.</summary>
        public bool ClipIsCurrent =>
            Take != null && Clip != null && Solve == SolveState.Done && _solvedVersion == _editVersion;

        public EditHistory History { get; }

        /// <summary>
        ///     App state outside the take that undo and redo cover too (the meshes hidden in the 3D view): read for each
        ///     undo step.
        /// </summary>
        public Func<Dictionary<string, object>> AppState { get; set; }

        /// <summary>Puts back the <see cref="AppState" /> of an undo step.</summary>
        public Action<Dictionary<string, object>> RestoreAppState { get; set; }

        internal Func<Task> PendingPreviewMesh { get; set; }
        internal BakedClip PlayheadClip { get; private set; }
        internal Func<double> PreviewSourceTime { get; set; }

        public void Dispose()
        {
            _settings.Changed -= OnSettingsChanged;
            ClearPreviewClip();
            CancelSolve();
            _solveSoon.Dispose();
            CompleteWaiters(false);
        }

        /// <summary>Another take was opened, or the take was closed.</summary>
        public event Action TakeChanged;

        /// <summary>The edits changed; the argument names what ("*" after undo, redo or revert).</summary>
        public event Action<string> EditsChanged;

        /// <summary>The take's file moved to follow its new name: the old path, then the new one.</summary>
        public event Action<string, string> FileMoved;

        /// <summary>The take's sound was removed (<see cref="RemoveSoundAsync" />).</summary>
        public event Action SoundChanged;

        /// <summary>The solve state or its progress changed.</summary>
        public event Action SolveChanged;

        /// <summary>A new solve arrived in <see cref="Clip" /> (or it was cleared).</summary>
        public event Action ClipChanged;

        /// <summary><see cref="Dirty" /> or the take's name changed.</summary>
        public event Action DirtyChanged;

        // ------------------------------------------------------------------------------------------ open / close

        /// <summary>
        ///     Opens a take file in the background, or one of its parts; edits of the take open before are saved first.
        ///     Returns false when it could not be read.
        /// </summary>
        public async Task<bool> OpenAsync(string path, bool force = false, string part = null)
        {
            if (!force && IsOpen(path, part)) return true;
            if (!force) await SaveIfDirtyAsync();
            if (!force && !Dirty && Take?.FilePath != null &&
                string.Equals(Take.FilePath, path, StringComparison.OrdinalIgnoreCase))
            {
                // the whole take or another part of it is open and saved: its recording is already here
                ++_openRun;
                var whole = Take.ForFile();
                Show(part != null ? whole.PartView(part) ?? whole : whole);
                return true;
            }

            int run = ++_openRun;
            Opening = true;
            SolveChanged?.Invoke();
            Recording rec = null;
            string error = null;
            try { rec = await Task.Run(() => RecordingIO.Load(path)); }
            catch (Exception ex)
            {
                error = ex.Message;
                AppLog.Error("Open take: " + ex);
            }

            if (run != _openRun) return false; // a newer open won
            Opening = false;
            if (rec == null)
            {
                SolveChanged?.Invoke();
                _status.Show(new Toast
                {
                    Text =
                        $"Could not open {Path.GetFileName(path)}: {error}. The file may be damaged or still being written.",
                    Kind = StatusKind.Error, Duration = TimeSpan.FromSeconds(8)
                });
                return false;
            }

            if (TakeParts.Collapse(rec)) part = null; // a take is never split into one part
            if (part != null)
            {
                var view = rec.PartView(part);
                if (view == null)
                    _status.Info($"That part of {rec.Name} is gone: the whole take is open.");
                rec = view ?? rec;
            }

            Show(rec);
            return true;
        }

        /// <summary>True when the take in this file (or the part of it, null for the whole take) is the open one.</summary>
        public bool IsOpen(string path, string part = null)
        {
            return Take?.FilePath != null && Take.PartId == part &&
                   string.Equals(Take.FilePath, path, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>Makes a take in memory the open one (a take that was just recorded, or one a test built).</summary>
        public void Show(Recording rec)
        {
            CancelSolve();
            _solveSoon.Cancel();
            CompleteWaiters(false);
            ClearPreviewClip();
            Take = rec;
            _savedName = rec?.Name;
            Clip = null;
            Dirty = false;
            Opening = false;
            AutoProfile = rec != null && rec.Profile == null;
            if (AutoProfile)
                rec.Profile = _avatars.MatchTake(rec).Entry?.Profile(); // the base model the take's avatar matches
            _editVersion++;
            _solvedVersion = -1;
            History.Reset(Snapshot());
            Solve = SolveState.None;
            SolveError = null;
            TakeChanged?.Invoke();
            ClipChanged?.Invoke();
            DirtyChanged?.Invoke();
            if (rec != null) RequestSolve(true);
            else SolveChanged?.Invoke();
        }

        /// <summary>Closes the take (after it was deleted, say).</summary>
        public void Close()
        {
            Show(null);
        }

        // ------------------------------------------------------------------------------------------ edits

        /// <summary>
        ///     Changes the take's edit list. The change is applied to a copy that then replaces the list, so a solve that is
        ///     running never sees a half-made edit. <paramref name="what" /> names the field for undo merging and listeners.
        ///     With <paramref name="solve" /> false the solve is left for a later edit (the moves of a drag).
        /// </summary>
        public void Edit(string what, Action<EditList> change, bool solve = true)
        {
            var rec = Take;
            if (rec == null) return;
            var next = CloneEdits(rec.Edits);
            change(next);
            rec.Edits = next;
            AfterEdit(what, solve);
        }

        /// <summary>Changes something on the take outside its edit list (tracker roles, its skeleton).</summary>
        public void EditTake(string what, Action<Recording> change, bool solve = true)
        {
            var rec = Take;
            if (rec == null) return;
            change(rec);
            AfterEdit(what, solve);
        }

        void AfterEdit(string what, bool solve)
        {
            _editVersion++;
            SetDirty(true);
            if (!_restoring) History.Commit(Snapshot(), what);
            EditsChanged?.Invoke(what);
            if (solve) RequestSolve();
            else if (Solve == SolveState.Done)
            {
                Solve = SolveState.Waiting;
                SolveChanged?.Invoke();
            }
        }

        /// <summary>A copy of an edit list that can be changed without touching the original (the linked calibration is shared).</summary>
        public static EditList CloneEdits(EditList e)
        {
            return e.Clone();
        }

        /// <summary>
        ///     Everything edited until the result is disposed is one undo step (a drag on the timeline, in the view or on a
        ///     value).
        /// </summary>
        public IDisposable Gesture()
        {
            return History.Gesture();
        }

        /// <summary>
        ///     Replaces the take's parts (a part view's: its whole take's). The solve does not change; the step can be
        ///     undone. <paramref name="what" /> is what listeners hear ("partEdge" while a part's edge is dragged).
        /// </summary>
        public void SetParts(List<TakePart> parts, string what = "parts")
        {
            var rec = Take;
            if (rec == null) return;
            rec.Parts = parts;
            SetDirty(true);
            if (!_restoring) History.Commit(Snapshot(), what == "partEdge" ? "parts" : what);
            EditsChanged?.Invoke(what);
        }

        /// <summary>The <see cref="AppState" /> changed (a mesh was hidden): an undo step of the open take.</summary>
        public void CommitAppState(string what)
        {
            if (Take != null && !_restoring) History.Commit(Snapshot(), what);
        }

        /// <summary>The take's name (shown in the library, used for export file names).</summary>
        public void SetName(string name)
        {
            if (Take == null || Take.Name == name) return;
            Take.Name = name ?? "";
            SetDirty(true, true);
        }

        public void SetNotes(string notes)
        {
            if (Take == null || Take.Notes == notes) return;
            Take.Notes = notes ?? "";
            SetDirty(true);
        }

        void SetDirty(bool dirty, bool force = false)
        {
            if (Dirty == dirty && !force) return;
            Dirty = dirty;
            DirtyChanged?.Invoke();
        }

        // ------------------------------------------------------------------------------------------ undo / redo

        string Snapshot()
        {
            var rec = Take;
            if (rec == null) return null;
            return Json.Serialize(new Dictionary<string, object>
            {
                ["edits"] = rec.Edits.ToJson(),
                ["roles"] = rec.Streams.Select(s => (object)s.BodyRole).ToList(),
                ["parts"] = rec.Parts.Select(p => (object)p.ToJson()).ToList(),
                ["app"] = AppState?.Invoke()
            });
        }

        public void Undo()
        {
            Restore(History.Undo(Snapshot()));
        }

        public void Redo()
        {
            Restore(History.Redo());
        }

        void Restore(string json)
        {
            var rec = Take;
            if (json == null || rec == null) return;
            var d = Json.ParseObject(json);
            _restoring = true;
            try
            {
                var restoredParts = TakePart.ListFromJson(d.GetList("parts"));
                bool partsChanged = !SameParts(rec.Parts, restoredParts);
                if (partsChanged) rec.Parts = restoredParts;
                var app = d.GetObj("app");
                if (app != null && RestoreAppState != null && Json.Serialize(app) != Json.Serialize(AppState?.Invoke()))
                    RestoreAppState(app);
                if (SolveInputsSame(rec, d))
                {
                    // parts and app state are not solved from: no solve
                    if (!partsChanged) return;
                    SetDirty(true);
                    EditsChanged?.Invoke("parts");
                    return;
                }

                var old = rec.Edits.Snapshot;
                var edits = EditList.FromJson(d.GetObj("edits"));
                if (old != null && edits.Snapshot != null && edits.Snapshot.Id == old.Id) edits.Snapshot = old;
                rec.Edits = edits;
                var roles = d.GetList("roles");
                if (roles != null)
                    for (int i = 0; i < rec.Streams.Count && i < roles.Count; i++)
                    {
                        string v = roles[i] as string ?? "";
                        if (rec.Streams[i].BodyRole != v)
                            rec.Streams[i].BodyRole = v; // only real changes (no empty "bodyRole" keys)
                    }

                TrackerGaps.Invalidate(rec);
                AfterEdit("*", true);
            }
            finally { _restoring = false; }
        }

        static bool SameParts(List<TakePart> a, List<TakePart> b)
        {
            return Json.Serialize(a.Select(p => (object)p.ToJson()).ToList()) ==
                   Json.Serialize(b.Select(p => (object)p.ToJson()).ToList());
        }

        /// <summary>The restored step changes nothing the solve reads: the edits and tracker roles are as they are now.</summary>
        static bool SolveInputsSame(Recording rec, Dictionary<string, object> d)
        {
            var roles = d.GetList("roles");
            return Json.Serialize(rec.Edits.ToJson()) == Json.Serialize(d.GetObj("edits")) && roles != null &&
                   roles.Count == rec.Streams.Count &&
                   rec.Streams.Select((s, i) => s.BodyRole == (roles[i] as string ?? "")).All(x => x);
        }

        // ------------------------------------------------------------------------------------------ save / revert

        /// <summary>
        ///     Saves the edits into the take file in the background (the raw data is written back unchanged). A part is
        ///     saved into its whole take's file.
        /// </summary>
        public async Task<bool> SaveAsync()
        {
            var rec = Take;
            if (rec == null) return false;
            string path = rec.FilePath ?? Path.Combine(_settings.Value.RecordingsDir,
                DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss") + ".vrmr");
            SetDirty(false);
            var file = rec.ForFile();
            bool rename = rec.Whole == null && rec.FilePath != null && rec.Name != _savedName;
            try
            {
                string moved = await Task.Run(() =>
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(path));
                    RecordingIO.Save(file, path);
                    return rename ? MoveToName(path, rec.Name) : path;
                });
                rec.FilePath = moved;
                if (Take == rec) _savedName = rec.Name;
                Moved(path, moved);
                _status.Info($"Saved {rec.Name}");
                return true;
            }
            catch (Exception ex)
            {
                if (Take == rec) SetDirty(true);
                AppLog.Error("Save take: " + ex);
                _status.Show(new Toast
                {
                    Text = $"Could not save {rec.Name}: {ex.Message}. Check that the recordings folder can be written.",
                    Kind = StatusKind.Error, Duration = TimeSpan.FromSeconds(8)
                });
                return false;
            }
        }

        /// <summary>Saves when there are unsaved edits.</summary>
        public Task SaveIfDirtyAsync()
        {
            return Dirty ? SaveAsync() : Task.CompletedTask;
        }

        /// <summary>On exit: saves unsaved edits and waits for the file.</summary>
        public void SaveIfDirtyNow()
        {
            var rec = Take;
            if (rec == null || !Dirty || rec.FilePath == null) return;
            try
            {
                RecordingIO.Save(rec.ForFile(), rec.FilePath);
                Dirty = false;
                if (rec.Whole != null || rec.Name == _savedName) return;
                string path = rec.FilePath;
                rec.FilePath = MoveToName(path, rec.Name);
                _savedName = rec.Name;
                Moved(path, rec.FilePath);
            }
            catch (Exception ex) { AppLog.Error("Save take on exit: " + ex); }
        }

        /// <summary>
        ///     Saves the open take without its sound (and with its unsaved edits), and moves the .wav sound file of an
        ///     earlier version to the Recycle Bin.
        /// </summary>
        public async Task<bool> RemoveSoundAsync()
        {
            var rec = Take;
            if (rec?.FilePath == null) return false;
            var whole = rec.Whole ?? rec;
            whole.DropSound = true;
            bool saved = await SaveAsync();
            whole.DropSound = false;
            if (!saved) return false;
            try { FileActions.Recycle(TakeAudio.PathFor(rec.FilePath)); }
            finally { SoundChanged?.Invoke(); }

            return true;
        }

        /// <summary>Moves a saved take's file to its name; a file that cannot move (open elsewhere) stays.</summary>
        static string MoveToName(string path, string name)
        {
            try { return TakeFiles.MoveToName(path, name); }
            catch (Exception ex)
            {
                AppLog.Warn("Renaming the take's file: " + ex.Message);
                return path;
            }
        }

        /// <summary>The take's file moved: the kept solves follow it, and listeners hear.</summary>
        void Moved(string from, string to)
        {
            if (string.Equals(from, to, StringComparison.Ordinal)) return;
            AppLog.Info($"Take file renamed: {Path.GetFileName(from)} -> {Path.GetFileName(to)}");
            string a = Json.Serialize(from), b = Json.Serialize(to);
            for (int i = 0; i < _solved.Count; i++)
                _solved[i] = (_solved[i].Key.Replace(a, b, StringComparison.Ordinal), _solved[i].Clip, _solved[i].Ms);
            FileMoved?.Invoke(from, to);
        }

        /// <summary>Reloads the take as it was last saved.</summary>
        public Task<bool> RevertAsync()
        {
            return Take?.FilePath != null ? OpenAsync(Take.FilePath, true, Take.PartId) : Task.FromResult(false);
        }

        // ------------------------------------------------------------------------------------------ solve

        /// <summary>The options of the solve: app settings plus the take's own calibration settings (else the defaults).</summary>
        public BakeOptions MakeBakeOptions()
        {
            var s = _settings.Value;
            return new BakeOptions
            {
                Fps = s.ExportFps,
                FaceNaming = s.FaceNaming == "ARKit" ? FaceMapping.Naming.ARKit : FaceMapping.Naming.UnifiedExpressions,
                EyeYaw = s.EyeYawRange, EyePitch = s.EyePitchRange, Smoothing = s.Smoothing,
                Calibration = (Take?.Edits.Calib ?? s.CalibrationDefaults).Clone()
            };
        }

        void OnSettingsChanged(string what)
        {
            if (Take == null) return;
            switch (what)
            {
                case nameof(Settings.ExportFps):
                case nameof(Settings.FaceNaming):
                case nameof(Settings.Smoothing):
                case nameof(Settings.EyeYawRange):
                case nameof(Settings.EyePitchRange):
                    _editVersion++;
                    RequestSolve();
                    break;
                case nameof(Settings.CalibrationDefaults):
                    if (Take.Edits.Calib == null)
                    {
                        _editVersion++;
                        RequestSolve();
                    }

                    break;
            }
        }

        /// <summary>Solves again: after the usual pause, or right away (also when the take was solved like this before).</summary>
        public void RequestSolve(bool now = false)
        {
            if (Take == null) return;
            CancelSolve(); // free the solver for the newer state
            Solve = SolveState.Waiting;
            _progress = 0;
            SolveChanged?.Invoke();
            if (now || Solved(SolveKey(Take, MakeBakeOptions())) >= 0)
            {
                _solveSoon.Cancel();
                StartSolve();
            }
            else _solveSoon.Trigger();
        }

        /// <summary>Completes with true once the clip reflects every edit, false when that solve failed or the take changed.</summary>
        public Task<bool> WhenSolved()
        {
            if (Take == null) return Task.FromResult(false);
            if (ClipIsCurrent) return Task.FromResult(true);
            var tcs = new TaskCompletionSource<bool>();
            _solveWaiters.Add(tcs);
            if (Solve != SolveState.Solving) RequestSolve(true);
            return tcs.Task;
        }

        void CancelSolve()
        {
            _solveCancel?.Cancel();
            _solveCancel = null;
            _queuePlayhead = null;
            PlayheadClip = null;
        }

        internal void RequestPlayheadPreview(double time, bool playing)
        {
            _previewPlaying = playing;
            var rec = Take;
            if (rec == null || _queuePlayhead == null) return;
            _queuePlayhead(playing && Clip != null ? double.NaN : Math.Clamp(time, 0, rec.Duration));
        }

        void StartSolve()
        {
            var rec = Take;
            if (rec == null) return;
            CancelSolve();
            var cancel = _solveCancel = new CancellationTokenSource();
            var token = cancel.Token;
            int run = ++_solveRun, version = _editVersion;
            var options = MakeBakeOptions();
            string key = SolveKey(rec, options);
            int known = Solved(key);
            if (known >= 0)
            {
                var (_, clip, ms) = _solved[known];
                FinishSolve(rec, run, version, clip, null, ms, key);
                return;
            }

            bool previewIk = !_previewPlaying && Clip != null && (Clip.BodySource == "ik" || rec.Edits.BodySource == "ik" ||
                rec.Edits.BodySource == "auto" && (rec.HasOpenVR || rec.HasVrcPoses));
            bool firstSolve = Clip == null;
            double? playhead = firstSolve
                ? PreviewSourceTime?.Invoke() ?? rec.Edits.TrimIn
                : previewIk ? PreviewSourceTime?.Invoke() : null;
            if (playhead.HasValue) playhead = Math.Clamp(playhead.Value, 0, rec.Duration);
            double pendingTime = double.NaN;
            _queuePlayhead = time => Interlocked.Exchange(ref pendingTime, time);
            var previewOptions = MakeBakeOptions();
            previewOptions.SourceRange = new double[2];
            Solve = SolveState.Solving;
            _progress = 0;
            SolveError = null;
            SolveChanged?.Invoke();
            StartWorker(playhead.HasValue);

            void StartWorker(bool preview, AvatarProfile target = null)
            {
                var thread = new Thread(() => Bake(preview, target))
                {
                    IsBackground = true,
                    Name = "take solve",
                    Priority = ThreadPriority.BelowNormal
                };
                thread.Start();
            }

            void Bake(bool preview, AvatarProfile target)
            {
                BakedClip clip = null;
                string error = null;
                var sw = Stopwatch.StartNew();
                try
                {
                    target ??= _avatars.TargetFor(rec, out _);
                    lock (TakeCache.SolveLock)
                    {
                        lock (rec.Sync)
                        {
                            token.ThrowIfCancellationRequested();
                            sw.Restart();
                            if (preview)
                            {
                                double time = Interlocked.Exchange(ref pendingTime, double.NaN);
                                clip = BakePreview(target, double.IsNaN(time) ? playhead.Value : time);
                            }
                            else
                            {
                                options.SolveCheckpoint = SolvePendingFrame;
                                SolvePendingFrame();
                                clip = PoseBuilder.Bake(rec, target, options, f =>
                                {
                                    SolvePendingFrame();
                                    ReportProgress(f, run);
                                });
                            }
                        }
                    }
                }
                catch (OperationCanceledException) { return; }
                catch (Exception ex)
                {
                    error = ex.Message;
                    if (preview) AppLog.Warn("Playhead solve: " + ex.Message);
                    else AppLog.Error("Solve: " + ex);
                }

                long ms = sw.ElapsedMilliseconds;
                _ui.Post(() =>
                {
                    if (token.IsCancellationRequested) return;
                    if (!preview)
                    {
                        FinishSolve(rec, run, version, clip, error, ms, key);
                        return;
                    }

                    if (clip != null && version == _editVersion)
                    {
                        PlayheadClip = clip;
                        PreviewClipReady?.Invoke();
                    }

                    var mesh = firstSolve && PlayheadClip != null ? PendingPreviewMesh?.Invoke() : null;
                    _ = StartFullBakeAsync(mesh, clip?.Profile ?? target);
                });

                void SolvePendingFrame()
                {
                    token.ThrowIfCancellationRequested();
                    double time = Interlocked.Exchange(ref pendingTime, double.NaN);
                    if (double.IsNaN(time)) return;

                    try
                    {
                        var frame = BakePreview(target, time);
                        _ui.Post(() =>
                        {
                            if (token.IsCancellationRequested || version != _editVersion ||
                                Solve != SolveState.Solving) return;
                            if (_previewPlaying && Clip != null) return;
                            if (!_previewPlaying && PreviewSourceTime?.Invoke() is double current &&
                                Math.Abs(current - time) >= 0.5 / frame.Fps) return;
                            PlayheadClip = frame;
                            PreviewClipReady?.Invoke();
                        });
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        AppLog.Warn("Playhead solve: " + ex.Message);
                    }
                }
            }

            BakedClip BakePreview(AvatarProfile target, double time)
            {
                previewOptions.SourceRange[0] = time;
                previewOptions.SourceRange[1] = time;
                return PoseBuilder.Bake(rec, target, previewOptions, _ => token.ThrowIfCancellationRequested());
            }

            async Task StartFullBakeAsync(Task mesh, AvatarProfile target)
            {
                try
                {
                    if (mesh != null) await mesh.WaitAsync(token).ConfigureAwait(false);
                    if (!token.IsCancellationRequested) StartWorker(false, target);
                }
                catch (OperationCanceledException) { }
            }
        }

        /// <summary>Untrimmed poses for a timeline drag that reaches outside the solved clip.</summary>
        public BakedClip PreviewClip { get; private set; }

        public event Action PreviewClipReady;

        public void RequestPreviewClip()
        {
            var rec = Take;
            var target = Clip?.Profile;
            if (rec == null || target == null || _previewCancel != null) return;
            var cancel = _previewCancel = new CancellationTokenSource();
            var token = cancel.Token;
            var options = MakeBakeOptions();
            options.SourceRange = [0, rec.Duration];
            Task.Run(() =>
            {
                BakedClip preview;
                try
                {
                    lock (TakeCache.SolveLock)
                    lock (rec.Sync)
                    {
                        token.ThrowIfCancellationRequested();
                        preview = PoseBuilder.Bake(rec, target, options, _ => token.ThrowIfCancellationRequested());
                    }
                }
                catch (OperationCanceledException) { return; }
                catch (Exception ex)
                {
                    AppLog.Warn("Timeline pose preview: " + ex.Message);
                    return;
                }

                _ui.Post(() =>
                {
                    if (_previewCancel != cancel) return;
                    PreviewClip = preview;
                    PreviewClipReady?.Invoke();
                });
            });
        }

        public void ClearPreviewClip()
        {
            _previewCancel?.Cancel();
            _previewCancel = null;
            PreviewClip = null;
        }

        void ReportProgress(float f, int run)
        {
            _progress = f;
            if (Interlocked.Exchange(ref _progressPosted, 1) == 1) return;
            _ui.Post(() =>
            {
                _progressPosted = 0;
                if (run == _solveRun && Solve == SolveState.Solving) SolveChanged?.Invoke();
            });
        }

        void FinishSolve(Recording rec, int run, int version, BakedClip clip, string error, long ms, string key)
        {
            if (run != _solveRun || Take != rec) return; // a newer solve or another take took over
            _queuePlayhead = null;
            PlayheadClip = null;
            SolveMilliseconds = ms;
            if (clip != null)
            {
                ClearPreviewClip();
                Clip = clip;
                _solvedVersion = version;
                bool current = version == _editVersion;
                if (current) Remember(key, clip, ms);
                Solve = current ? SolveState.Done : SolveState.Waiting;
                _progress = 1;
                ClipChanged?.Invoke();
                SolveChanged?.Invoke();
                if (current) CompleteWaiters(true);
            }
            else
            {
                Solve = SolveState.Failed;
                SolveError = error;
                SolveChanged?.Invoke();
                CompleteWaiters(false);
            }
        }

        // ------------------------------------------------------------------------------------------ solves kept

        /// <summary>
        ///     Everything a solve is made from: the recording, its edits and tracker roles, the skeleton and the solve
        ///     options. Two equal keys give the same clip.
        /// </summary>
        static string SolveKey(Recording rec, BakeOptions o)
        {
            var whole = rec.Whole ?? rec;
            string skeleton = rec.Profile == null ? "" : Json.Serialize(rec.Profile.ToJson());
            var edits = rec.Edits.ToJson();
            edits.Remove("audioOffset"); // the sound is not solved
            return Json.Serialize(new Dictionary<string, object>
            {
                ["take"] = rec.FilePath ?? "memory:" + RuntimeHelpers.GetHashCode(whole),
                ["data"] = new List<object>
                {
                    rec.Duration, rec.Streams.Sum(st => st.Count), rec.Params.Sum(pt => pt.Count), rec.Humr.Count,
                    rec.Hands[0].Count + rec.Hands[1].Count
                },
                ["extra"] = rec.Extra,
                ["edits"] = edits,
                ["roles"] = rec.Streams.Select(st => (object)st.BodyRole).ToList(),
                ["profile"] = skeleton.Length + ":" + skeleton.GetHashCode(),
                ["options"] = new List<object>
                {
                    (double)o.Fps, o.FaceNaming.ToString(), (double)o.EyeYaw, (double)o.EyePitch, (double)o.Smoothing,
                    o.Calibration?.ToJson()
                }
            });
        }

        int Solved(string key)
        {
            return _solved.FindIndex(c => c.Key == key);
        }

        /// <summary>Keeps a finished solve; the oldest go once the kept ones would take too much memory.</summary>
        void Remember(string key, BakedClip clip, long ms)
        {
            int known = Solved(key);
            if (known >= 0) _solved.RemoveAt(known);
            _solved.Add((key, clip, ms));
            while (_solved.Count > 1 && _solved.Sum(c => SizeOf(c.Clip)) > SolveCacheBytes) _solved.RemoveAt(0);
        }

        static long SizeOf(BakedClip c)
        {
            return (long)c.Frames * (HumanBones.Count * 16 + 64 + (c.Trackers.Count + 2) * 32 +
                                     (c.Face.Count + c.ParamValues.Count) * 4);
        }

        /// <summary>
        ///     Drops the kept solves (the avatar library changed: a take may now be solved onto another skeleton). The
        ///     clip on screen stays.
        /// </summary>
        public void ForgetSolves()
        {
            _solved.Clear();
        }

        void CompleteWaiters(bool ok)
        {
            if (_solveWaiters.Count == 0) return;
            var waiters = _solveWaiters.ToArray();
            _solveWaiters.Clear();
            foreach (var w in waiters) w.TrySetResult(ok);
        }
    }
}
