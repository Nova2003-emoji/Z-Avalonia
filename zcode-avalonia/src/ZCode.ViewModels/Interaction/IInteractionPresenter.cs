using ZCode.Domain.Models;

namespace ZCode.ViewModels.Interaction;

/// <summary>
/// Host-side presentation of interactive prompts. Every implementation must use an independent
/// <c>Window</c> (or ContentDialog) — never a Flyout — because Flyouts break Chinese IME
/// composition (Phase 1 IME matrix, architecture §6.4).
/// </summary>
public interface IInteractionPresenter
{
    Task<InteractionDecision?> ShowPermissionAsync(PermissionDialogViewModel viewModel, CancellationToken ct = default);

    Task<InteractionDecision?> ShowAskUserAsync(AskUserViewModel viewModel, CancellationToken ct = default);

    /// <summary>Rename is text input: independent window, returns the new title or null.</summary>
    Task<string?> ShowRenameAsync(string currentTitle, CancellationToken ct = default);

    /// <summary>In-session search/query input: independent window, returns the query or null.</summary>
    Task<string?> ShowSearchAsync(string initialQuery, CancellationToken ct = default);

    /// <summary>
    /// <c>zcode://workspace/open</c> confirmation: independent window (never a Flyout), returns
    /// true when the user accepts opening the workspace at <paramref name="path"/>.
    /// </summary>
    Task<bool> ConfirmOpenWorkspaceAsync(string path, CancellationToken ct = default);

    Task ShowMessageAsync(string title, string message, CancellationToken ct = default);
}
