using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using VRMR.App.Controls;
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
    ///     from, and its volume, with a live level meter while its menu is open.
    /// </summary>
    public partial class RecordAudioViewModel : ObservableObject
    {
        readonly SettingsStore _settings;
        readonly IUiDispatcher _ui;
        double _lastReading;
        bool _listing;
        [ObservableProperty] string _meterProblem = "";
        AudioRecording _monitor;
        IDisposable _readings;
        [ObservableProperty] bool _refreshing;
        [ObservableProperty] AudioSourceItem _selected;

        public RecordAudioViewModel(SettingsStore settings, IUiDispatcher ui, bool captureOn)
        {
            _settings = settings;
            _ui = ui;
            Available = captureOn && AudioSources.Supported;
            Sources.Add(Saved(false));
            _selected = Sources[0];
        }

        /// <summary>Sound can be recorded here (Windows, with the live sources on).</summary>
        public bool Available { get; }

        public ObservableCollection<AudioSourceItem> Sources { get; } = new();

        /// <summary>The live levels of the chosen sound, after the volume, while the meter runs.</summary>
        public LevelMeterModel Meter { get; } = new();

        /// <summary>The meter shows a problem instead of levels.</summary>
        public bool HasMeterProblem => MeterProblem.Length > 0;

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
                _monitor?.Gain = gain;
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
            if (_readings != null) StartMeter();
        }

        partial void OnMeterProblemChanged(string value)
        {
            OnPropertyChanged(nameof(HasMeterProblem));
        }

        /// <summary>Starts capturing the chosen sound for the meter only (the menu opened, or the sound changed).</summary>
        public void StartMeter()
        {
            if (!Available) return;
            StopMeter();
            var s = _settings.Value;
            MeterProblem = "";
            var monitor = AudioRecording.Monitor(s.AudioSource, s.AudioSourceName, s.AudioGain,
                problem => _ui.Post(() => MeterProblem = problem));
            _monitor = monitor;
            _lastReading = Clock.Now;
            _readings = _ui.Every(TimeSpan.FromMilliseconds(33), () =>
            {
                double now = Clock.Now;
                Meter.Update(monitor.Levels.Take(), now - _lastReading);
                _lastReading = now;
            });
        }

        /// <summary>Stops the meter's capture (the menu closed).</summary>
        public void StopMeter()
        {
            _readings?.Dispose();
            _readings = null;
            var monitor = _monitor;
            _monitor = null;
            if (monitor != null) Task.Run(monitor.Stop); // waits for the capture thread
            Meter.Reset();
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
