using Avalonia.Controls;
using Avalonia.Interactivity;
using ZCode.Controls;
using ZCode.ViewModels.Shell;
using ZCode.ViewModels.Session;

namespace ZCode.App.Views.Shell;

/// <summary>
/// Transcript pane. Owns the virtualized M7.2 card renderer, welcome empty state, and session
/// update subscription so <see cref="MainWindow"/> stays a pure window/dialog/clipboard coordinator.
/// </summary>
public partial class TranscriptView : UserControl
{
    private readonly ArcTranscriptRenderer _renderer = new();
    private MainViewModel? _viewModel;

    public TranscriptView()
    {
        InitializeComponent();
        TranscriptHost.Content = _renderer.View;
        DataContextChanged += (_, _) => Attach();
        DetachedFromVisualTree += (_, _) => Detach();
    }

    /// <summary>Renderer handed to the E2E harness and the window-level clipboard handlers.</summary>
    public ITranscriptRenderer Renderer => _renderer;

    public void DisposeRenderer() => _renderer.Dispose();

    private void Attach()
    {
        var next = DataContext as MainViewModel;
        if (ReferenceEquals(next, _viewModel)) return;
        Detach();
        _viewModel = next;
        if (_viewModel is null) return;
        _viewModel.Session.Cards.Changed += OnCardsChanged;
        var cards = _viewModel.Session.Cards.Cards;
        _renderer.SetCards(cards);
        UpdateWelcomeState(cards.Count);
    }

    private void Detach()
    {
        if (_viewModel is null) return;
        _viewModel.Session.Cards.Changed -= OnCardsChanged;
        _viewModel = null;
    }

    private void OnCardsChanged()
    {
        if (_viewModel is null)
        {
            _renderer.SetCards(Array.Empty<TranscriptCardViewModel>());
            UpdateWelcomeState(0);
            return;
        }

        var cards = _viewModel.Session.Cards.Cards;
        _renderer.SetCards(cards);
        UpdateWelcomeState(cards.Count);
    }

    private void UpdateWelcomeState(int count)
    {
        WelcomePanel.IsVisible = count == 0;
        TranscriptHost.IsVisible = count > 0;
    }

    private void OnStarterPromptClick(object? sender, RoutedEventArgs e)
    {
        if (_viewModel is null) return;
        if ((sender as Control)?.Tag is string prompt && !string.IsNullOrWhiteSpace(prompt))
        {
            _viewModel.Composer.Text = prompt;
            ComposerFocusRequested?.Invoke();
        }
    }

    /// <summary>Raised after a welcome starter prompt fills the composer so the window can focus it.</summary>
    public event Action? ComposerFocusRequested;
}
