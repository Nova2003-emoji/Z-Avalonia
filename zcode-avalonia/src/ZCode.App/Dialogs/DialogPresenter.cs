using Avalonia.Controls;
using ZCode.App.Views;
using ZCode.Domain.Models;
using ZCode.Rpc;
using ZCode.Services;
using ZCode.ViewModels.Interaction;

namespace ZCode.App.Dialogs;

/// <summary>
/// Presents interactive prompts as independent windows. This is deliberate: Flyouts and Popups
/// break Chinese IME composition (Phase 1 IME matrix; architecture §6.4 — permission prompts and
/// every text field must live in a real Window/ContentDialog).
/// </summary>
public sealed class DialogPresenter : IInteractionPresenter, IClosableInteractionPresenter
{
    private readonly Func<Window?> _ownerProvider;
    private readonly IRpcLogger _log;
    private Window? _pending;
    private TaskCompletionSource? _pendingInlineWait;

    public DialogPresenter(Func<Window?> ownerProvider, IRpcLogger? logger = null)
    {
        _ownerProvider = ownerProvider ?? throw new ArgumentNullException(nameof(ownerProvider));
        _log = logger ?? NullRpcLogger.Instance;
    }

#if ZCODE_DEV_HARNESS
    /// <summary>
    /// E2E hook: headless runs cannot click a dialog. Only the exact value
    /// <c>ZCODE_E2E_AUTO_APPROVE=allow</c> bypasses the window, and it always answers with the
    /// first "allow" option (or a denial when the prompt only offers deny) so the real
    /// <c>interaction.resolve</c> round-trip still happens.
    /// <para>
    /// Security: this hook is compiled out of production builds (<c>ZCODE_DEV_HARNESS</c>), so a
    /// shipping binary can never have permission prompts bypassed via an environment variable.
    /// </para>
    /// </summary>
    private static readonly bool AutoApprove =
        string.Equals(Environment.GetEnvironmentVariable("ZCODE_E2E_AUTO_APPROVE"), "allow", StringComparison.Ordinal);
#endif

    public async Task<InteractionDecision?> ShowPermissionAsync(PermissionDialogViewModel viewModel,
        CancellationToken ct = default)
    {
#if ZCODE_DEV_HARNESS
        if (AutoApprove)
        {
            var request = viewModel.Request;
            var option = request.Options.FirstOrDefault(o =>
                             o.OptionId.Contains("allow", StringComparison.OrdinalIgnoreCase))
                         ?? request.Options.FirstOrDefault();
            _log.Log(RpcLogLevel.Info, $"e2e auto-approve {request.Id} → {option?.OptionId ?? "(none)"}");
            return option is null ? null : new InteractionDecision(request.Id, request.Kind, option.OptionId);
        }

#endif
        var owner = _ownerProvider();
        var inlineVisible = owner is { IsVisible: true } &&
            owner.DataContext is ZCode.ViewModels.Shell.MainViewModel mainVm &&
            mainVm.IsChatVisible &&
            (string.IsNullOrEmpty(viewModel.Request.SessionId) ||
             string.Equals(viewModel.Request.SessionId, mainVm.Session.SessionId, StringComparison.Ordinal));
        if (inlineVisible)
        {
            // The active chat transcript already renders the non-blocking inline approval card
            // with full command preview; avoid popping a second overlapping OS window on top.
            var wait = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _pendingInlineWait = wait;
            using var reg = ct.Register(() => wait.TrySetResult());
            await wait.Task.ConfigureAwait(true);
            if (ReferenceEquals(_pendingInlineWait, wait)) _pendingInlineWait = null;
            return viewModel.Decision;
        }

        var window = new PermissionWindow(viewModel);
        await ShowAsync(window, ct, modal: false).ConfigureAwait(true);
        return viewModel.Decision;
    }

    public async Task<InteractionDecision?> ShowAskUserAsync(AskUserViewModel viewModel, CancellationToken ct = default)
    {
#if ZCODE_DEV_HARNESS
        if (AutoApprove)
        {
            var request = viewModel.Request;
            var first = request.Options.FirstOrDefault();
            var answers = new Dictionary<string, string>(StringComparer.Ordinal);
            if (request.Questions is { Count: > 0 })
            {
                foreach (var question in request.Questions)
                {
                    answers[question.QuestionId] = question.Options.FirstOrDefault()?.OptionId ?? "ok";
                }
            }
            else
            {
                answers["answer"] = first?.OptionId ?? "ok";
            }

            _log.Log(RpcLogLevel.Info, $"e2e auto-answer {request.Id} → {answers.Count} question(s)");
            return new InteractionDecision(request.Id, request.Kind, first?.OptionId, answers);
        }

#endif
        var window = new AskUserWindow(viewModel);
        await ShowAsync(window, ct, modal: false).ConfigureAwait(true);
        return viewModel.Decision;
    }

    public async Task<string?> ShowRenameAsync(string currentTitle, CancellationToken ct = default)
    {
        var window = new RenameSessionWindow(currentTitle);
        await ShowAsync(window, ct).ConfigureAwait(true);
        return window.Result;
    }

    public async Task<string?> ShowSearchAsync(string initialQuery, CancellationToken ct = default)
    {
        var window = new SearchWindow(initialQuery);
        await ShowAsync(window, ct).ConfigureAwait(true);
        return window.Result;
    }

    public async Task<bool> ConfirmOpenWorkspaceAsync(string path, CancellationToken ct = default)
    {
#if ZCODE_DEV_HARNESS
        if (AutoApprove)
        {
            _log.Log(RpcLogLevel.Info, $"e2e auto-confirm workspace/open {path}");
            return true;
        }

#endif
        var window = new OpenWorkspaceWindow(path);
        await ShowAsync(window, ct).ConfigureAwait(true);
        return window.Accepted;
    }

    public async Task ShowMessageAsync(string title, string message, CancellationToken ct = default)
    {
        var window = BuildMessageWindow(title, message);
        await ShowAsync(window, ct).ConfigureAwait(true);
    }

    /// <summary>
    /// Close the visible permission/AskUser window. The inline transcript card already answered, so
    /// the dialog must not keep the owner blocked (permission windows are non-modal for this).
    /// </summary>
    public void ClosePending()
    {
        var wait = Interlocked.Exchange(ref _pendingInlineWait, null);
        wait?.TrySetResult();

        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            var window = _pending;
            _pending = null;
            if (window?.IsVisible == true) window.Close();
        });
    }

    private async Task ShowAsync(Window window, CancellationToken ct, bool modal = true)
    {
        var owner = _ownerProvider();
        using var registration = ct.Register(() =>
        {
            // Closing on cancel is best-effort; the window may already be gone.
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                if (window.IsVisible) window.Close();
            });
        });

        if (!modal)
        {
            // Permission / AskUser stay independent but non-modal so the in-timeline approval card
            // can answer them (M7.2). Text-input windows keep ShowDialog semantics.
            var closedNonModal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            window.Closed += (_, _) =>
            {
                if (ReferenceEquals(_pending, window)) _pending = null;
                closedNonModal.TrySetResult();
            };
            _pending = window;
            if (owner is { IsVisible: true }) window.Show(owner);
            else window.Show();
            await closedNonModal.Task.ConfigureAwait(true);
            return;
        }

        if (owner is { IsVisible: true } && ReferenceEquals(owner, window) == false)
        {
            await window.ShowDialog(owner).ConfigureAwait(true);
            return;
        }

        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        window.Closed += (_, _) => closed.TrySetResult();
        window.Show();
        await closed.Task.ConfigureAwait(true);
    }

    private static Window BuildMessageWindow(string title, string message)
    {
        var ok = new Button { Content = "确定", HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right };
        var window = new Window
        {
            Title = title,
            Width = 460,
            Height = 200,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new StackPanel
            {
                Margin = new Avalonia.Thickness(20),
                Spacing = 14,
                Children =
                {
                    new TextBlock { Text = title, FontSize = 16, FontWeight = Avalonia.Media.FontWeight.SemiBold },
                    new TextBlock { Text = message, TextWrapping = Avalonia.Media.TextWrapping.Wrap },
                    ok,
                },
            },
        };

        ok.Click += (_, _) => window.Close();
        return window;
    }
}
