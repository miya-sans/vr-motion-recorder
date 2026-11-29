using System;
using CommunityToolkit.Mvvm.ComponentModel;
using VRMR.App.Composition;

namespace VRMR.App.ViewModels
{
    /// <summary>Settings → View: the theme.</summary>
    public partial class SettingsViewOptionsViewModel : ObservableObject
    {
        /// <summary>The theme names as <c>ui-state.json</c> stores them, in the order of the switch.</summary>
        public static readonly string[] Themes = { "dark", "light", "system" };

        readonly AppHost _host;

        [ObservableProperty] int _themeIndex;

        public SettingsViewOptionsViewModel(AppHost host)
        {
            _host = host;
            _themeIndex = Math.Max(0, Array.IndexOf(Themes, host.UiState.GetString("theme", "dark")));
        }

        /// <summary>Applies a theme ("dark", "light", "system") to the running app; set by the view.</summary>
        public Action<string> ApplyTheme { get; set; }

        partial void OnThemeIndexChanged(int value)
        {
            if (value < 0 || value >= Themes.Length) return;
            _host.UiState.Set("theme", Themes[value]);
            ApplyTheme?.Invoke(Themes[value]);
        }
    }
}
