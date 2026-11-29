using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using VRMR.App.Composition;
using VRMR.App.Services;

namespace VRMR.App.ViewModels
{
    /// <summary>One mesh of the avatar on screen: ticked while it is shown.</summary>
    public partial class MeshRowViewModel : ObservableObject
    {
        readonly Action<MeshRowViewModel> _changed;
        bool _quiet;
        [ObservableProperty] bool _shown;

        public MeshRowViewModel(AvatarMeshPart part, bool shown, Action<MeshRowViewModel> changed)
        {
            Name = part.Name;
            Kind = part.Kind;
            _shown = shown;
            _changed = changed;
            Tip = $"{part.Name}: {part.Kind.ToString().ToLowerInvariant()}, {part.Triangles:N0} triangles";
        }

        public string Name { get; }
        public MeshKind Kind { get; }
        public string Tip { get; }

        /// <summary>Shows a change made elsewhere (undo) without passing it on.</summary>
        public void Show(bool shown)
        {
            _quiet = true;
            try { Shown = shown; }
            finally { _quiet = false; }
        }

        partial void OnShownChanged(bool value)
        {
            if (!_quiet) _changed(this);
        }
    }

    /// <summary>
    ///     Take → Body → Meshes: which meshes of the avatar on screen the 3D view leaves out (an outfit piece, say),
    ///     kept per avatar for the whole app. Hair, Clothes, Underwear and Kemono show or hide every mesh of that kind at
    ///     once.
    ///     Each change is an undo step of the open take. The list is read only while the section is open and on screen:
    ///     reading a model the view has not loaded yet takes a moment.
    /// </summary>
    public partial class AvatarMeshesViewModel : ObservableObject
    {
        readonly AppHost _host;
        bool _syncing, _visible;
        [ObservableProperty] bool _anyHidden;
        [ObservableProperty] bool _expanded;
        [ObservableProperty] bool _hasMeshes;
        AvatarMeshList _list = new();
        AvatarProfile _listed;
        int _load;
        [ObservableProperty] string _meshInfo = "";
        [ObservableProperty] string _summary = "";

        public AvatarMeshesViewModel(AppHost host)
        {
            _host = host;
            host.Session.ClipChanged += () =>
            {
                if (Active) LoadMeshes();
            };
            host.SettingsStore.Changed += what =>
            {
                if (what == nameof(Settings.PreviewHiddenMeshes) || what == "") SyncShown();
            };
        }

        public ObservableCollection<MeshRowViewModel> Meshes { get; } = new();

        /// <summary>Completes when the latest mesh request has updated the list.</summary>
        internal Task MeshLoad { get; private set; } = Task.CompletedTask;

        bool Active => _visible && Expanded;

        public bool HasHair => Meshes.Any(m => m.Kind == MeshKind.Hair);
        public bool HasClothes => Meshes.Any(m => m.Kind == MeshKind.Clothes);
        public bool HasUnderwear => Meshes.Any(m => m.Kind == MeshKind.Underwear);
        public bool HasKemono => Meshes.Any(m => m.Kind == MeshKind.Kemono);

        /// <summary>No hair mesh is hidden; off hides them all.</summary>
        public bool HairShown { get => KindShown(MeshKind.Hair); set => ShowKind(MeshKind.Hair, value); }

        /// <summary>No clothes mesh is hidden; off hides them all.</summary>
        public bool ClothesShown { get => KindShown(MeshKind.Clothes); set => ShowKind(MeshKind.Clothes, value); }

        /// <summary>No underwear mesh is hidden; off hides them all.</summary>
        public bool UnderwearShown { get => KindShown(MeshKind.Underwear); set => ShowKind(MeshKind.Underwear, value); }

        /// <summary>No kemono part (ears, tail, horns, wings) is hidden; off hides them all.</summary>
        public bool KemonoShown { get => KindShown(MeshKind.Kemono); set => ShowKind(MeshKind.Kemono, value); }

        /// <summary>The meshes of a kind, for the toggle's tooltip.</summary>
        public string HairTip => KindTip(MeshKind.Hair, "hair");

        public string ClothesTip => KindTip(MeshKind.Clothes, "clothes");

        public string UnderwearTip => KindTip(MeshKind.Underwear, "underwear");
        public string KemonoTip => KindTip(MeshKind.Kemono, "kemono parts");

        partial void OnExpandedChanged(bool value)
        {
            if (Active) LoadMeshes();
        }

        /// <summary>The inspector became visible or hidden.</summary>
        public void SetVisible(bool visible)
        {
            _visible = visible;
            if (Active) LoadMeshes();
        }

        void LoadMeshes()
        {
            var profile = _host.Session.Clip?.Profile;
            if (profile != null && profile == _listed) return;
            MeshLoad = LoadMeshesAsync(profile);
        }

        async Task LoadMeshesAsync(AvatarProfile profile)
        {
            _listed = profile;
            int load = ++_load;
            if (profile != null && Meshes.Count == 0) MeshInfo = "Reading the avatar's meshes…";
            var list = await _host.AvatarService.LoadMeshesAsync(profile);
            if (load != _load) return; // another take was opened meanwhile
            var hidden = _host.AvatarService.HiddenMeshes(profile);
            _syncing = true;
            try
            {
                Meshes.Clear();
                foreach (var part in list.Parts)
                    Meshes.Add(new MeshRowViewModel(part, !hidden.Contains(part.Name), OnMeshToggled));
            }
            finally { _syncing = false; }

            HasMeshes = Meshes.Count > 0;
            _list = list;
            OnPropertyChanged(nameof(HasHair));
            OnPropertyChanged(nameof(HasClothes));
            OnPropertyChanged(nameof(HasUnderwear));
            OnPropertyChanged(nameof(HasKemono));
            OnPropertyChanged(nameof(HairTip));
            OnPropertyChanged(nameof(ClothesTip));
            OnPropertyChanged(nameof(UnderwearTip));
            OnPropertyChanged(nameof(KemonoTip));
            ShowInfo();
        }

        void OnMeshToggled(MeshRowViewModel row)
        {
            if (!_syncing) Hide(new[] { row.Name }, !row.Shown);
        }

        /// <summary>Hides or shows meshes of the avatar listed; an undo step of the open take.</summary>
        void Hide(IReadOnlyList<string> names, bool hidden)
        {
            if (_listed == null || names.Count == 0) return;
            if (_host.AvatarService.SetMeshesHidden(_listed, names, hidden)) _host.Session.CommitAppState("meshes");
        }

        /// <summary>The ticks follow the setting (it changes on undo and redo too).</summary>
        void SyncShown()
        {
            if (_listed == null) return;
            var hidden = _host.AvatarService.HiddenMeshes(_listed);
            _syncing = true;
            try
            {
                foreach (var m in Meshes) m.Show(!hidden.Contains(m.Name));
            }
            finally { _syncing = false; }

            ShowInfo();
        }

        bool KindShown(MeshKind kind)
        {
            return Meshes.Where(m => m.Kind == kind).All(m => m.Shown);
        }

        void ShowKind(MeshKind kind, bool shown)
        {
            Hide(Meshes.Where(m => m.Kind == kind).Select(m => m.Name).ToList(), !shown);
            OnPropertyChanged(KindProperty(kind));
        }

        string KindTip(MeshKind kind, string what)
        {
            var names = Meshes.Where(m => m.Kind == kind).Select(m => m.Name).ToList();
            return names.Count == 0 ? "" : $"Show or hide the avatar's {what}: {string.Join(", ", names)}";
        }

        static string KindProperty(MeshKind kind)
        {
            return kind == MeshKind.Hair ? nameof(HairShown) :
                kind == MeshKind.Clothes ? nameof(ClothesShown) :
                kind == MeshKind.Underwear ? nameof(UnderwearShown) : nameof(KemonoShown);
        }

        void ShowInfo()
        {
            int shown = Meshes.Count(m => m.Shown);
            AnyHidden = shown < Meshes.Count;
            Summary = AnyHidden ? $"{Meshes.Count - shown} hidden" : "";
            MeshInfo = Meshes.Count == 0
                ? _list.Note
                : $"{_list.File}: {shown} of {Meshes.Count} meshes shown, {_list.Triangles:N0} triangles in all";
            OnPropertyChanged(nameof(HairShown));
            OnPropertyChanged(nameof(ClothesShown));
            OnPropertyChanged(nameof(UnderwearShown));
            OnPropertyChanged(nameof(KemonoShown));
        }

        [RelayCommand]
        void ShowAllMeshes()
        {
            Hide(Meshes.Where(m => !m.Shown).Select(m => m.Name).ToList(), false);
        }
    }
}
