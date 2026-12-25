using Avalonia.Controls;
using Avalonia.Input;
using ZCode.ViewModels.Shell;

namespace ZCode.App.Views.Shell;

/// <summary>
/// Ctrl+K command center. A plain in-window overlay (never a Flyout or OS popup) wrapping a real
/// <see cref="TextBox"/>, so Windows Chinese IME composition works exactly like elsewhere.
/// </summary>
public partial class CommandPaletteOverlay : UserControl
{
    public CommandPaletteOverlay() => InitializeComponent();

    /// <summary>Focus the search box after the palette becomes visible.</summary>
    public void FocusInput()
    {
        SearchBox.Focus();
        SearchBox.SelectAll();
    }

    private void OnSearchKeyDown(object? sender, KeyEventArgs e)
    {
        if (DataContext is not MainViewModel viewModel) return;
        var palette = viewModel.CommandPalette;
        switch (e.Key)
        {
            case Key.Down:
                palette.Move(1);
                ScrollSelectionIntoView(palette);
                e.Handled = true;
                break;
            case Key.Up:
                palette.Move(-1);
                ScrollSelectionIntoView(palette);
                e.Handled = true;
                break;
            case Key.Enter:
                e.Handled = true;
                _ = palette.ExecuteSelectedAsync();
                break;
            case Key.Escape:
                palette.Close();
                e.Handled = true;
                break;
        }
    }

    private void ScrollSelectionIntoView(CommandPaletteViewModel palette)
    {
        if (palette.SelectedItem is { } selected)
        {
            ResultsList.ScrollIntoView(selected);
        }
    }
}
