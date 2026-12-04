using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using VRMR.App.Services;

namespace VRMR.App.ViewModels
{
    /// <summary>A sound in the picker: an output device or a program.</summary>
    public sealed class AudioSourceItem
    {
        public string Id { get; init; } = "";
        public string Name { get; init; } = "";

        /// <summary>A program's window title (its tooltip).</summary>
        public string Detail { get; init; }

        public bool IsProgram { get; init; }

        /// <summary>The saved choice, which is not available now (a program that is closed, a device unplugged).</summary>
        public bool Missing { get; init; }
    }

    /// <summary>
    ///     The sound recorded with new takes, next to the record button: on or off, the output device or program it comes
    ///     from, and its volume.
    /// </summary>
    public partial class RecordAudioViewModel : ObservableObject
    {
        readonly SettingsStore _settings;
        bool _listing;
        [ObservableProperty] bool _refreshing;
        [ObservableProperty] AudioSourceItem _selected;

        public RecordAudioViewModel(SettingsStore settings, bool captureOn)
        {
            _settings = settings;
            Available = captureOn && AudioSources.Supported;
            Sources.Add(Saved(false));
            _selected = Sources[0];
        }

        /// <summary>Sound can be recorded here (Windows, with the live sources on).</summary>
        public bool Available { get; }

        public ObservableCollection<AudioSourceItem> Sources { get; } = new();

        /// <summary>New takes record the sound.</summary>
        public bool Enabled
        {
            get => _settings.Value.RecordAudio;
            set
            {
                if (value == Enabled) return;
                _settings.Update(nameof(Settings.RecordAudio), s => s.RecordAudio = value);
                OnPropertyChanged();
                OnPropertyChanged(nameof(Tip));
            }
        }

        /// <summary>The recording volume in percent.</summary>
        public double Volume
        {
            get => Math.Round(_settings.Value.AudioGain * 100);
            set
            {
                float gain = (float)Math.Clamp(Math.Round(value) / 100, 0, 2);
                if (gain == _settings.Value.AudioGain) return;
                _settings.Update(nameof(Settings.AudioGain), s => s.AudioGain = gain);
                OnPropertyChanged();
                OnPropertyChanged(nameof(VolumeText));
            }
        }

        public string VolumeText => $"{Volume:0} %";

        public string Tip => Enabled
            ? "Records the sound of " + (Selected?.Name ?? "the default output device") + " with each take"
            : "Record sound with each take";

        partial void OnSelectedChanged(AudioSourceItem value)
        {
            OnPropertyChanged(nameof(Tip));
            if (value == null || _listing || value.Id == _settings.Value.AudioSource) return;
            _settings.Update(nameof(Settings.AudioSource), s =>
            {
                s.AudioSource = value.Id;
                s.AudioSourceName = value.Id.Length == 0 ? "" : value.Name;
            });
        }

        /// <summary>Lists the output devices and the programs with a window again.</summary>
        [RelayCommand]
        async Task Refresh()
        {
            if (!Available || Refreshing) return;
            Refreshing = true;
            try
            {
                var found = await Task.Run(AudioSources.List);
                _listing = true;
                Sources.Clear();
                foreach (var s in found)
                    Sources.Add(new AudioSourceItem
                    {
                        Id = s.Id,
                        Name = s.Name,
                        Detail = s.Detail.Length > 0 ? s.Detail : null,
                        IsProgram = s.IsProgram
                    });
                string saved = _settings.Value.AudioSource;
                var pick = Sources.FirstOrDefault(s => s.Id == saved);
                if (pick == null)
                {
                    pick = Saved(true);
                    Sources.Insert(1, pick);
                }

                Selected = pick;
            }
            catch (Exception ex) { AppLog.Warn("Listing sounds: " + ex.Message); }
            finally
            {
                _listing = false;
                Refreshing = false;
            }
        }

        AudioSourceItem Saved(bool missing)
        {
            var s = _settings.Value;
            return s.AudioSource.Length == 0
                ? new AudioSourceItem { Name = "Default output device" }
                : new AudioSourceItem
                {
                    Id = s.AudioSource,
                    Name = s.AudioSourceName.Length > 0 ? s.AudioSourceName : s.AudioSource,
                    IsProgram = AudioSources.ProgramOf(s.AudioSource) != null,
                    Missing = missing
                };
        }
    }
}
