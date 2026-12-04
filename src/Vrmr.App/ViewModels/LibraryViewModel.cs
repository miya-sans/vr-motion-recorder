using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using VRMR.App.Composition;
using VRMR.App.Services;

namespace VRMR.App.ViewModels
{
    /// <summary>One row of the takes list: a take, or one of its parts under it.</summary>
    public partial class TakeItemViewModel : ObservableObject
    {
        [ObservableProperty] bool _isOpen;

        /// <summary>The name is being edited in the row.</summary>
        [ObservableProperty] bool _isRenaming;

        /// <summary>The name typed while renaming.</summary>
        [ObservableProperty] string _editName = "";

        /// <summary>A part row: the part under the playhead of its open take.</summary>
        [ObservableProperty] bool _isPlayheadPart;

        /// <summary>A part row: the selected part (open, or picked on the timeline's Parts lane).</summary>
        [ObservableProperty] bool _isSelectedPart;

        /// <summary>The name shown (the open take shows its unsaved name with a dot).</summary>
        [ObservableProperty] string _name;

        [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasParts), nameof(PartsLabel), nameof(PartsFolded))]
        int _partCount;

        /// <summary>A take with parts: they are listed under it while this is on.</summary>
        [ObservableProperty] [NotifyPropertyChangedFor(nameof(PartsFolded))]
        bool _partsShown;

        public TakeItemViewModel(TakeInfo info, RecordingIO.PartSummary part = null)
        {
            Info = info;
            Part = part;
            _name = part?.Name ?? info.Name;
        }

        public TakeInfo Info { get; private set; }

        /// <summary>The part this row lists, or null for a take.</summary>
        public RecordingIO.PartSummary Part { get; private set; }

        public string Path => Info.Path;
        public string PartId => Part?.Id;
        public bool IsPart => Part != null;
        public bool HasParts => PartCount > 0;
        public bool PartsFolded => HasParts && !PartsShown;
        public string PartsLabel => PartCount == 1 ? "1 part" : PartCount + " parts";

        public string Length => TimeText.Format(Part?.Duration ?? Info.Duration, false);
        public string Date => Info.Modified.ToString("yyyy-MM-dd HH:mm");

        /// <summary>Second line: avatar · world; for a part, where it is in the take.</summary>
        public string Subtitle => IsPart
            ? $"{TimeText.Format(Part.Start, false)} – {TimeText.Format(Part.End, false)}"
            : Info.Unreadable
                ? "Cannot be read as a take"
                : Info.Avatar + (string.IsNullOrEmpty(Info.World)
                    ? ""
                    : (Info.Avatar.Length > 0 ? "  ·  " : "") + Info.World);

        public bool HasFace => !IsPart && Info.HasFace;
        public bool HasFingers => !IsPart && Info.HasFingers;
        public bool HasVrcIk => !IsPart && Info.HasVrcIk;
        public bool HasSound => !IsPart && Info.HasSound;

        /// <summary>No SteamVR devices: there is nothing for the IK solve.</summary>
        public bool NoDevices => !IsPart && !Info.HasDevices && !Info.Unreadable;

        public bool Unreadable => Info.Unreadable;

        /// <summary>The whole story for the tooltip.</summary>
        public string Tip
        {
            get
            {
                if (IsPart) return $"{Part.Name}\n{Subtitle} of {Info.Name} · {Length}";
                var data = new List<string>();
                if (Info.HasDevices) data.Add("SteamVR devices");
                if (Info.HasVrcIk) data.Add("VRChat's own IK");
                if (Info.HasFace) data.Add("face tracking");
                if (Info.HasFingers) data.Add("finger tracking");
                if (Info.HasSound) data.Add("sound");
                return $"{Info.Name}\n{Date} · {Length}" + (Info.Avatar.Length > 0 ? "\nAvatar: " + Info.Avatar : "") +
                       (Info.World.Length > 0 ? "\nWorld: " + Info.World : "")
                       + (data.Count > 0 ? "\nContains: " + string.Join(", ", data) : "");
            }
        }

        /// <summary>The take's name: what a screen reader says for its row in the list.</summary>
        public override string ToString()
        {
            return Name ?? "";
        }

        public void Update(TakeInfo info, RecordingIO.PartSummary part)
        {
            Info = info;
            Part = part;
            OnPropertyChanged(string.Empty);
        }

        public static string Key(string path, string part)
        {
            return (path ?? "").ToUpperInvariant() + "|" + part;
        }
    }

    /// <summary>
    ///     The library panel: the takes, newest first, each with its parts under it, with search, open, delete and
    ///     reveal.
    /// </summary>
    public partial class LibraryViewModel : ObservableObject
    {
        readonly HashSet<string> _folded = new(StringComparer.OrdinalIgnoreCase);
        readonly AppHost _host;
        readonly TakeLibrary _library;
        readonly TakeSession _session;
        [ObservableProperty] string _countText = "";
        [ObservableProperty] bool _isEmpty;
        [ObservableProperty] bool _isLoading = true;
        [ObservableProperty] bool _noMatches;

        [ObservableProperty] string _search = "";
        [ObservableProperty] TakeItemViewModel _selected;
        bool _syncingSelection;

        public LibraryViewModel(AppHost host)
        {
            _host = host;
            _library = host.Library;
            _session = host.Session;
            _library.Changed += Rebuild;
            _session.TakeChanged += Rebuild;
            _session.DirtyChanged += SyncOpen;
            _session.EditsChanged += what =>
            {
                if (what == "parts" || what == "partName" || what == "*") Rebuild();
            };
            host.Parts.CurrentChanged += SyncCurrent;
            _library.Refresh();
        }

        public ObservableCollection<TakeItemViewModel> Items { get; } = new();

        /// <summary>Asks the view to confirm a deletion (the one dialog: it cannot be undone from inside the app).</summary>
        public Func<string, Task<bool>> ConfirmDelete { get; set; }

        /// <summary>Asks the view to confirm removing a part of a take.</summary>
        public Func<string, Task<bool>> ConfirmRemovePart { get; set; }

        /// <summary>Asks the view where to save a copy: the suggested file name and folder; null when cancelled.</summary>
        public Func<string, string, Task<string>> PickCopyPath { get; set; }

        /// <summary>Asks the view for a take file to open.</summary>
        public Func<Task<string>> PickFile { get; set; }

        /// <summary>The recordings folder, for the empty state.</summary>
        public string Folder => _library.Folder;

        partial void OnSearchChanged(string value)
        {
            Rebuild();
        }

        partial void OnSelectedChanged(TakeItemViewModel value)
        {
            if (_syncingSelection || value == null || value.Unreadable) return;
            if (_host.Recording.IsRecording) return;
            _ = _session.OpenAsync(value.Path, false, value.PartId);
        }

        void Rebuild()
        {
            var all = _library.Items;
            var shown = TakeLibrary.Filter(all, Search).ToList();
            var byKey = Items.ToDictionary(i => TakeItemViewModel.Key(i.Path, i.PartId));
            var take = _session.Take;
            _syncingSelection = true;
            try
            {
                string selectedKey = Selected != null ? TakeItemViewModel.Key(Selected.Path, Selected.PartId) :
                    take?.FilePath != null ? TakeItemViewModel.Key(take.FilePath, take.PartId) : null;
                Items.Clear();
                foreach (var info in shown)
                {
                    var parts = PartsOf(info);
                    var row = Row(byKey, info, null);
                    row.PartCount = parts.Count;
                    row.PartsShown = parts.Count > 0 && (!_folded.Contains(info.Path) || Search.Length > 0);
                    Items.Add(row);
                    if (row.PartsShown)
                        foreach (var p in TakeLibrary.FilterParts(info, parts, Search))
                            Items.Add(Row(byKey, info, p));
                }

                Selected = selectedKey == null
                    ? null
                    : Items.FirstOrDefault(i => TakeItemViewModel.Key(i.Path, i.PartId) == selectedKey);
            }
            finally { _syncingSelection = false; }

            IsLoading = _library.Loading;
            IsEmpty = !IsLoading && all.Count == 0;
            NoMatches = !IsLoading && all.Count > 0 && shown.Count == 0;
            CountText = all.Count == 0 ? "" :
                shown.Count == all.Count ? all.Count == 1 ? "1 take" : all.Count + " takes" :
                $"{shown.Count} of {all.Count}";
            SyncOpen();
        }

        static TakeItemViewModel Row(Dictionary<string, TakeItemViewModel> known, TakeInfo info,
            RecordingIO.PartSummary part)
        {
            if (!known.TryGetValue(TakeItemViewModel.Key(info.Path, part?.Id), out var vm))
                return new TakeItemViewModel(info, part);
            vm.Update(info, part);
            return vm;
        }

        /// <summary>
        ///     A take's parts: as its file lists them, or as they are now for the open take. A single part is the take
        ///     itself, so it is not listed.
        /// </summary>
        IReadOnlyList<RecordingIO.PartSummary> PartsOf(TakeInfo info)
        {
            var take = _session.Take;
            if (take?.FilePath == null || !string.Equals(take.FilePath, info.Path, StringComparison.OrdinalIgnoreCase))
                return info.Parts.Count < 2 ? Array.Empty<RecordingIO.PartSummary>() : info.Parts;
            if (take.Parts.Count < 2) return Array.Empty<RecordingIO.PartSummary>();
            return take.Parts.Select(p => RecordingIO.PartSummary.Of(
                p.Id == take.PartId ? new TakePart { Id = p.Id, Name = take.Name, Edits = take.Edits } : p,
                take.Duration)).ToList();
        }

        void SyncOpen()
        {
            var take = _session.Take;
            foreach (var i in Items)
            {
                bool open = take?.FilePath != null && i.PartId == take.PartId &&
                            string.Equals(i.Path, take.FilePath, StringComparison.OrdinalIgnoreCase);
                i.IsOpen = open;
                i.Name = (open ? take.Name : i.Part?.Name ?? i.Info.Name) + (open && _session.Dirty ? " •" : "");
            }

            // Live (no take open) leaves nothing selected, so clicking any take opens it
            if (take == null && Selected != null && !_session.Opening)
            {
                _syncingSelection = true;
                try { Selected = null; }
                finally { _syncingSelection = false; }
            }
            else if (take?.FilePath != null && (Selected == null || Selected.PartId != take.PartId ||
                                                !string.Equals(Selected.Path, take.FilePath,
                                                    StringComparison.OrdinalIgnoreCase)))
            {
                _syncingSelection = true;
                try
                {
                    Selected = Items.FirstOrDefault(i => i.PartId == take.PartId &&
                                                         string.Equals(i.Path, take.FilePath,
                                                             StringComparison.OrdinalIgnoreCase));
                }
                finally { _syncingSelection = false; }
            }

            SyncCurrent();
        }

        void SyncCurrent()
        {
            var take = _session.Take;
            var parts = _host.Parts;
            foreach (var i in Items)
            {
                bool mine = i.IsPart && take?.FilePath != null &&
                            string.Equals(i.Path, take.FilePath, StringComparison.OrdinalIgnoreCase);
                i.IsSelectedPart = mine && i.PartId == parts.Selected;
                i.IsPlayheadPart = mine && i.PartId == parts.UnderPlayhead;
            }
        }

        /// <summary>Starts editing a take's or a part's name in its row (double-click, or Rename in its menu).</summary>
        [RelayCommand]
        void Rename(TakeItemViewModel item)
        {
            item ??= Selected;
            if (item == null || item.Unreadable) return;
            var take = _session.Take;
            bool open = take?.FilePath != null && item.PartId == take.PartId &&
                        string.Equals(item.Path, take.FilePath, StringComparison.OrdinalIgnoreCase);
            item.EditName = open ? take.Name : item.Part?.Name ?? item.Info.Name;
            item.IsRenaming = true;
        }

        /// <summary>Gives the row's take or part the name typed (Enter, or leaving the box).</summary>
        public async Task CommitRenameAsync(TakeItemViewModel item)
        {
            if (item == null || !item.IsRenaming) return;
            item.IsRenaming = false;
            string name = (item.EditName ?? "").Trim();
            if (name.Length == 0 || name == (item.Part?.Name ?? item.Info.Name)) return;
            if (item.IsPart) await _host.Parts.RenameAsync(item.Path, item.PartId, name);
            else await RenameTakeAsync(item.Path, name);
        }

        async Task RenameTakeAsync(string path, string name)
        {
            var take = _session.Take;
            if (take?.FilePath != null && string.Equals(take.FilePath, path, StringComparison.OrdinalIgnoreCase))
            {
                if (take.Whole != null)
                {
                    _host.Status.Info("Open the whole take to rename it, or rename it on the Take tab.");
                    return;
                }

                _session.SetName(name);
                await _session.SaveAsync(); // the file follows the name
                return;
            }

            try
            {
                await Task.Run(() =>
                {
                    var rec = RecordingIO.Load(path);
                    rec.Name = name;
                    RecordingIO.Save(rec, path);
                    TakeFiles.MoveToName(path, name);
                });
                _library.Refresh();
            }
            catch (Exception ex)
            {
                AppLog.Error("Rename take: " + ex);
                _host.Status.Notify($"Could not rename the take: {ex.Message}", StatusKind.Error);
            }
        }

        /// <summary>Folds or unfolds the parts under a take.</summary>
        [RelayCommand]
        void ToggleParts(TakeItemViewModel item)
        {
            if (item == null || item.IsPart) return;
            if (!_folded.Remove(item.Path)) _folded.Add(item.Path);
            Rebuild();
        }

        [RelayCommand]
        void ClearSearch()
        {
            Search = "";
        }

        [RelayCommand]
        void OpenFolder()
        {
            _library.OpenFolder();
        }

        [RelayCommand]
        void Refresh()
        {
            _library.Refresh();
        }

        [RelayCommand]
        async Task OpenFile()
        {
            if (PickFile == null) return;
            string path = await PickFile();
            if (path != null) await _session.OpenAsync(path);
        }

        [RelayCommand]
        void Reveal(TakeItemViewModel item)
        {
            item ??= Selected;
            if (item != null) FileActions.Reveal(item.Path);
        }

        [RelayCommand]
        async Task Delete(TakeItemViewModel item)
        {
            item ??= Selected;
            if (item == null) return;
            if (item.IsPart)
            {
                string name = item.Part.Name;
                if (ConfirmRemovePart != null && !await ConfirmRemovePart(name)) return;
                if (await _host.Parts.RemoveAsync(item.Path, item.PartId)) _host.Status.Info($"Removed the part {name}");
                return;
            }

            if (ConfirmDelete != null && !await ConfirmDelete(item.Info.Name)) return;
            try
            {
                bool open = _session.Take?.FilePath != null && string.Equals(_session.Take.FilePath, item.Path,
                    StringComparison.OrdinalIgnoreCase);
                if (open) _session.Close();
                _library.Delete(item.Path);
                _host.Status.Info($"Moved {item.Info.Name} to the Recycle Bin");
            }
            catch (Exception ex)
            {
                _host.Status.Show(new Toast
                {
                    Text = $"Could not delete {item.Info.Name}: {ex.Message}. It may be open in another program.",
                    Kind = StatusKind.Error, Duration = TimeSpan.FromSeconds(8)
                });
            }
        }

        /// <summary>
        ///     Splits a take's sound off: saves a copy with only the motion where the user picks, and the sound next to it
        ///     as a WAV file of the same name. The take stays as it is.
        /// </summary>
        [RelayCommand]
        async Task SplitSound(TakeItemViewModel item)
        {
            item ??= Selected;
            if (item == null || !item.HasSound || PickCopyPath == null) return;
            string path = await PickCopyPath(Path.GetFileNameWithoutExtension(item.Path) + " (split).vrmr",
                Path.GetDirectoryName(item.Path));
            if (path == null) return;
            bool overwrites = File.Exists(path) && !SameFile(path, item.Path);
            if (!overwrites && (File.Exists(path) || File.Exists(TakeAudio.PathFor(path))))
            {
                _host.Status.Notify("Pick another name for the copy: a file of that name is in the way.",
                    StatusKind.Error);
                return;
            }

            try
            {
                var take = _session.Take;
                var open = take?.FilePath != null && SameFile(take.FilePath, item.Path) ? take.ForFile() : null;
                string sound = await Task.Run(() => TakeAudio.SplitSound(open ?? RecordingIO.Load(item.Path), path));
                _library.Refresh();
                if (sound == null) _host.Status.Notify("The take has no sound to split off.", StatusKind.Error);
                else _host.Status.Info($"Saved {Path.GetFileName(path)} and its sound {Path.GetFileName(sound)}");
            }
            catch (Exception ex)
            {
                AppLog.Error("Split sound: " + ex);
                _host.Status.Notify($"Could not split the sound off: {ex.Message}", StatusKind.Error);
            }
        }

        static bool SameFile(string a, string b)
        {
            return string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>Selects the next or previous take in the list (keyboard).</summary>
        public void Move(int delta)
        {
            if (Items.Count == 0) return;
            int i = Selected == null ? -1 : Items.IndexOf(Selected);
            i = Math.Max(0, Math.Min(Items.Count - 1, i + delta));
            Selected = Items[i];
        }
    }
}
