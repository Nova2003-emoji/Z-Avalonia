using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using ZCode.ViewModels.Shell;

namespace ZCode.App.Views.Shell;

/// <summary>
/// Composer pane. Enter/Tab/arrow handling stays in the view because it must observe the
/// platform IME state; the actions themselves are view-model commands. No Flyout wraps the input,
/// so the Chinese candidate window always anchors to the real TextBox.
/// </summary>
public partial class ComposerView : UserControl
{
    private MainViewModel? ViewModel => DataContext as MainViewModel;

    public ComposerView()
    {
        InitializeComponent();
        // Tunnel: TextBox handles Enter itself (AcceptsReturn) before a bubbling handler runs.
        ComposerBox.AddHandler(KeyDownEvent, OnComposerKeyDown, RoutingStrategies.Tunnel);
        // Soft accent focus ring on the whole card while the user types.
        ComposerBox.GotFocus += (_, _) => ComposerCard.Classes.Add("focused");
        ComposerBox.LostFocus += (_, _) => ComposerCard.Classes.Remove("focused");
    }

    public event EventHandler? AttachmentRequested;

    public bool IsInputFocused => ComposerBox.IsFocused;

    public void FocusInput() => Dispatcher.UIThread.Post(() => ComposerBox.Focus(), DispatcherPriority.Input);

    private async void OnComposerKeyDown(object? sender, KeyEventArgs e)
    {
        var viewModel = ViewModel;
        if (viewModel is null) return;

        // M6.3 inline completion owns these keys while it is open, but never during an IME
        // composition: the preedit must be committed by the IME first (Chinese input safety).
        if (viewModel.Composer.HasCandidates && !viewModel.Composer.IsComposing)
        {
            switch (e.Key)
            {
                case Key.Down:
                    e.Handled = true;
                    viewModel.Composer.MoveCandidateSelection(1);
                    return;
                case Key.Up:
                    e.Handled = true;
                    viewModel.Composer.MoveCandidateSelection(-1);
                    return;
                case Key.Tab:
                    e.Handled = true;
                    viewModel.Composer.TryAcceptSelectedCandidate();
                    return;
                case Key.Enter when !e.KeyModifiers.HasFlag(KeyModifiers.Shift):
                    if (viewModel.Composer.TryAcceptSelectedCandidate())
                    {
                        e.Handled = true;
                        return;
                    }

                    break;
                case Key.Escape:
                    e.Handled = viewModel.Composer.TryDismissCandidates();
                    return;
            }
        }

        if (e.Key != Key.Enter) return;
        if (e.KeyModifiers.HasFlag(KeyModifiers.Shift)) return; // newline handled by TextBox

        // IME guard: while a composition is active Enter must only commit the preedit.
        if (viewModel.Composer.IsComposing)
        {
            e.Handled = true;
            return;
        }

        e.Handled = true;
        viewModel.SendCommand.Execute(null);
        await Task.CompletedTask;
    }

    private void OnAddAttachmentClick(object? sender, RoutedEventArgs e) =>
        AttachmentRequested?.Invoke(this, EventArgs.Empty);
}
