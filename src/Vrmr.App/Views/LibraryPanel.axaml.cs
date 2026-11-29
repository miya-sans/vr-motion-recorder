using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using VRMR.App.ViewModels;

namespace VRMR.App.Views
{
    using Key = Avalonia.Input.Key;

    /// <summary>The library panel on the left.</summary>
    public partial class LibraryPanel : UserControl
    {
        public LibraryPanel()
        {
            InitializeComponent();
        }

        LibraryViewModel Model => DataContext as LibraryViewModel;

        /// <summary>Puts the keyboard focus into the search box (Ctrl+F).</summary>
        public void FocusSearch()
        {
            var box = this.FindControl<TextBox>("SearchBox");
            box?.Focus();
            box?.SelectAll();
        }

        void OnNameDoubleTapped(object sender, TappedEventArgs e)
        {
            if (sender is not Control { DataContext: TakeItemViewModel item }) return;
            Model?.RenameCommand.Execute(item);
            e.Handled = true;
        }

        void OnRenamePropertyChanged(object sender, AvaloniaPropertyChangedEventArgs e)
        {
            if (e.Property != IsVisibleProperty || sender is not TextBox { IsVisible: true } box) return;
            Dispatcher.UIThread.Post(() =>
            {
                box.Focus();
                box.SelectAll();
            });
        }

        void OnRenameKeyDown(object sender, KeyEventArgs e)
        {
            if (sender is not Control { DataContext: TakeItemViewModel item }) return;
            if (e.Key == Key.Enter) _ = Model?.CommitRenameAsync(item);
            else if (e.Key == Key.Escape) item.IsRenaming = false;
            else return;
            e.Handled = true;
        }

        void OnRenameLostFocus(object sender, RoutedEventArgs e)
        {
            if (sender is Control { DataContext: TakeItemViewModel item }) _ = Model?.CommitRenameAsync(item);
        }
    }
}
