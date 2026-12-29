using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ZCode.ViewModels.Session;
using ZCode.ViewModels.Shell;

namespace ZCode.App.Views.Shell;

/// <summary>
/// Composer pane. Enter/Tab/arrow handling stays in the view because it must observe the
/// platform IME state; the actions themselves are view-model commands. No Flyout wraps the input,
/// so the Chinese candidate window always anchors to the real TextBox.
/// </summary>
public partial class ComposerView : UserControl
{
    private MainViewModel? _attachedViewModel;
    private TextPresenter? _textPresenter;
    private bool _syncingCaret;

    private MainViewModel? ViewModel => DataContext as MainViewModel;

    public ComposerView()
    {
        InitializeComponent();
        // Tunnel: TextBox handles Enter itself (AcceptsReturn) before a bubbling handler runs.
        ComposerBox.AddHandler(KeyDownEvent, OnComposerKeyDown, RoutingStrategies.Tunnel);
        ComposerBox.TemplateApplied += OnComposerTemplateApplied;
        ComposerBox.PropertyChanged += OnComposerBoxPropertyChanged;
        // Soft accent focus ring on the whole card while the user types.
        ComposerBox.GotFocus += (_, _) => ComposerCard.Classes.Add("focused");
        ComposerBox.LostFocus += (_, _) =>
        {
            ComposerCard.Classes.Remove("focused");
            if (ViewModel is { } vm && string.IsNullOrEmpty(_textPresenter?.PreeditText))
            {
                vm.Composer.IsComposing = false;
            }
        };
        DataContextChanged += (_, _) => AttachViewModel();
        AttachedToVisualTree += (_, _) =>
        {
            AttachViewModel();
            if (_textPresenter is null)
            {
                HookTextPresenter(ComposerBox.FindDescendantOfType<TextPresenter>());
            }
        };
        DetachedFromVisualTree += (_, _) =>
        {
            DetachViewModel();
            UnhookTextPresenter();
        };
    }

    public event EventHandler? AttachmentRequested;

    public bool IsInputFocused => ComposerBox.IsFocused;

    public void FocusInput() => Dispatcher.UIThread.Post(() => ComposerBox.Focus(), DispatcherPriority.Input);

    private void AttachViewModel()
    {
        var next = DataContext as MainViewModel;
        if (ReferenceEquals(next, _attachedViewModel)) return;
        DetachViewModel();
        _attachedViewModel = next;
        if (_attachedViewModel is not null)
        {
            _attachedViewModel.Composer.CaretMoveRequested += OnCaretMoveRequested;
            _attachedViewModel.Composer.IsComposing = !string.IsNullOrEmpty(_textPresenter?.PreeditText);
        }
    }

    private void DetachViewModel()
    {
        if (_attachedViewModel is null) return;
        _attachedViewModel.Composer.CaretMoveRequested -= OnCaretMoveRequested;
        _attachedViewModel = null;
    }

    private void OnComposerTemplateApplied(object? sender, TemplateAppliedEventArgs e) =>
        HookTextPresenter(e.NameScope.Find<TextPresenter>("PART_TextPresenter"));

    private void HookTextPresenter(TextPresenter? presenter)
    {
        if (ReferenceEquals(presenter, _textPresenter)) return;
        UnhookTextPresenter();
        _textPresenter = presenter;
        if (_textPresenter is not null)
        {
            _textPresenter.PropertyChanged += OnTextPresenterPropertyChanged;
            if (ViewModel is { } vm)
            {
                vm.Composer.IsComposing = !string.IsNullOrEmpty(_textPresenter.PreeditText);
            }
        }
    }

    private void UnhookTextPresenter()
    {
        if (_textPresenter is null) return;
        _textPresenter.PropertyChanged -= OnTextPresenterPropertyChanged;
        _textPresenter = null;
    }

    private void OnTextPresenterPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property != TextPresenter.PreeditTextProperty) return;
        if (ViewModel is not { } vm) return;
        vm.Composer.IsComposing = !string.IsNullOrEmpty(e.NewValue as string);
    }

    private void OnComposerBoxPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (_syncingCaret || e.Property != TextBox.CaretIndexProperty) return;
        if (ViewModel is not { } vm) return;
        vm.Composer.UpdateCaretIndex(ComposerBox.CaretIndex);
    }

    private void OnCaretMoveRequested(int caretIndex)
    {
        void Apply()
        {
            _syncingCaret = true;
            try
            {
                var len = ComposerBox.Text?.Length ?? 0;
                ComposerBox.CaretIndex = Math.Clamp(caretIndex, 0, len);
                ComposerBox.Focus();
            }
            finally
            {
                _syncingCaret = false;
            }
        }

        if (Dispatcher.UIThread.CheckAccess()) Apply();
        else Dispatcher.UIThread.Post(Apply, DispatcherPriority.Input);
    }

    private void OnCandidateListTapped(object? sender, TappedEventArgs e)
    {
        if (ViewModel is not { } viewModel || !viewModel.Composer.HasCandidates) return;
        if ((e.Source as Control)?.DataContext is ComposerCandidateViewModel candidate
            && viewModel.Composer.TryAcceptCandidate(candidate))
        {
            e.Handled = true;
            FocusInput();
        }
    }

    private void OnComposerKeyDown(object? sender, KeyEventArgs e)
    {
        var viewModel = ViewModel;
        if (viewModel is null) return;

        var composing = viewModel.Composer.IsComposing || !string.IsNullOrEmpty(_textPresenter?.PreeditText);
        if (composing != viewModel.Composer.IsComposing)
        {
            viewModel.Composer.IsComposing = composing;
        }

        // M6.3 inline completion owns these keys while it is open, but never during an IME
        // composition: the preedit must be committed by the IME first (Chinese input safety).
        if (viewModel.Composer.HasCandidates && !composing)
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
        if (composing)
        {
            e.Handled = true;
            return;
        }

        e.Handled = true;
        viewModel.SendCommand.Execute(null);
    }

    private void OnAddAttachmentClick(object? sender, RoutedEventArgs e) =>
        AttachmentRequested?.Invoke(this, EventArgs.Empty);
}
