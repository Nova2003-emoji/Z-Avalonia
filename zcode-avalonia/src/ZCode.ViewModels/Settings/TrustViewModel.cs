using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ZCode.Domain.Rpc;
using ZCode.Services;

namespace ZCode.ViewModels.Settings;

/// <summary>
/// Workspace trust review (M6.3). Two independent sections, both fed by hostd:
/// <list type="bullet">
/// <item>hooks — the agent's pending <c>workspaceHookReview</c> (event, command, source path,
///   timeout) plus the bundle digest; approving answers the review flow, and a digest-pair grant
///   covers a bundle the caller already reviewed;</item>
/// <item>MCP — every configured server with its <c>declarationDigest</c> and trust state; granting
///   or revoking forwards <c>workspace/mcp/trust</c>.</item>
/// </list>
/// Presented in a standalone Window (zero Flyout: the review list contains long commands and must
/// not host any input inside a popup).
/// </summary>
public sealed partial class TrustViewModel : ObservableObject
{
    private readonly IWorkspaceTrustService? _trust;
    private readonly Func<string?> _sessionId;
    private readonly Func<string?> _workspace;

    public TrustViewModel(IWorkspaceTrustService? trust, Func<string?> sessionId,
        Func<string?>? workspace = null)
    {
        _trust = trust;
        _sessionId = sessionId ?? throw new ArgumentNullException(nameof(sessionId));
        _workspace = workspace ?? (() => null);
        StatusText = trust is null ? "未连接 hostd（信任审核不可用）" : "信任状态未加载";
        HooksStatusText = "Hook 审核未加载";
        McpStatusText = "MCP 信任未加载";
    }

    public ObservableCollection<HookReviewItemViewModel> HookItems { get; } = [];

    public ObservableCollection<McpTrustRowViewModel> McpServers { get; } = [];

    [ObservableProperty]
    public partial McpTrustRowViewModel? SelectedMcpServer { get; set; }

    [ObservableProperty]
    public partial bool HasHookReview { get; set; }

    [ObservableProperty]
    public partial string BundleDigest { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string HookDeclarationDigest { get; set; } = string.Empty;

    [ObservableProperty]
    public partial int PendingHookCount { get; set; }

    [ObservableProperty]
    public partial string HooksStatusText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string McpStatusText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string StatusText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsBusy { get; set; }

    public bool CanApproveHooks => HasHookReview && HookItems.Any(item => item.IsSelected) && !IsBusy;

    public bool CanGrantDigest => !IsBusy
        && HookDeclarationDigest.Trim().Length == 64
        && BundleDigest.Trim().Length == 64;

    [RelayCommand]
    public async Task LoadAsync(CancellationToken ct = default)
    {
        if (_trust is null) return;
        IsBusy = true;
        try
        {
            await LoadHooksAsync(ct).ConfigureAwait(true);
            await LoadMcpAsync(ct).ConfigureAwait(true);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    public async Task LoadHooksAsync(CancellationToken ct = default)
    {
        if (_trust is null) return;
        try
        {
            var result = await _trust.ListHooksAsync(_sessionId(), ct).ConfigureAwait(true);
            ApplyHooks(result);
        }
        catch (Exception ex)
        {
            HooksStatusText = "Hook 审核读取失败：" + ex.Message;
        }
    }

    [RelayCommand]
    public async Task LoadMcpAsync(CancellationToken ct = default)
    {
        if (_trust is null) return;
        try
        {
            var result = await _trust.ListMcpAsync(ct).ConfigureAwait(true);
            ApplyMcp(result);
        }
        catch (Exception ex)
        {
            McpStatusText = "MCP 信任读取失败：" + ex.Message;
        }
    }

    /// <summary>Answer the agent's pending hook review with the selected items.</summary>
    [RelayCommand]
    public async Task ApproveHooksAsync(CancellationToken ct = default)
    {
        if (_trust is null) return;
        if (_sessionId() is not { Length: > 0 } sessionId)
        {
            StatusText = "没有活动会话，无法审批 Hook 审核流";
            return;
        }
        var selected = HookItems.Where(item => item.IsSelected).Select(item => item.ReviewItemId).ToArray();
        if (selected.Length == 0)
        {
            StatusText = "请至少勾选一个 Hook";
            return;
        }

        IsBusy = true;
        try
        {
            var result = await _trust.ApproveHooksAsync(sessionId, selected, ct).ConfigureAwait(true);
            StatusText = result.Accepted == true
                ? $"已信任 {selected.Length} 个 Hook（{result.Path}）"
                : $"审批被拒绝：{result.ReasonCode ?? "unknown"}";
            await LoadHooksAsync(ct).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            StatusText = "Hook 审批失败：" + ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>Grant a hook bundle by digest pair (already reviewed elsewhere).</summary>
    [RelayCommand]
    public async Task GrantDigestAsync(CancellationToken ct = default)
    {
        if (_trust is null) return;
        IsBusy = true;
        try
        {
            var result = await _trust.GrantHookDigestsAsync(BundleDigest.Trim(),
                HookDeclarationDigest.Trim(), ct).ConfigureAwait(true);
            StatusText = result.Accepted == true
                ? "已按摘要信任 Hook 包"
                : $"摘要授权被拒绝：{result.ReasonCode ?? "unknown"}";
        }
        catch (Exception ex)
        {
            StatusText = "摘要授权失败：" + ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>Grant or revoke one server's MCP declaration trust.</summary>
    public async Task SetMcpTrustAsync(McpTrustRowViewModel row, bool trusted,
        CancellationToken ct = default)
    {
        if (_trust is null || row is null) return;
        if (row.DeclarationDigest is not { Length: 64 })
        {
            StatusText = $"{row.Name} 没有可用的声明摘要";
            return;
        }

        IsBusy = true;
        try
        {
            var result = await _trust.SetMcpTrustAsync(row.Name, row.DeclarationDigest, trusted, ct)
                .ConfigureAwait(true);
            StatusText = result.Accepted == true
                ? $"{row.Name} → {(trusted ? "已信任" : "已撤销信任")}"
                : $"{row.Name} 信任变更被拒绝：{result.ReasonCode ?? "unknown"}";
            await LoadMcpAsync(ct).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            StatusText = $"{row.Name} 信任变更失败：{ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    public void ApplyHooks(WorkspaceHooksTrustResult result)
    {
        HookItems.Clear();
        BundleDigest = result.Admission?.BundleDigest
                       ?? result.Review?.BundleDigest
                       ?? string.Empty;
        PendingHookCount = result.Admission?.PendingCount ?? 0;
        if (result.Review is { } review)
        {
            HasHookReview = true;
            foreach (var item in review.Items)
            {
                HookItems.Add(new HookReviewItemViewModel(item, review, this));
            }
            HooksStatusText = $"{PendingHookCount} 个待信任 · 审核流 {review.ReviewFlowId} · {review.WorkspaceLabel}";
        }
        else
        {
            HasHookReview = false;
            HooksStatusText = PendingHookCount > 0
                ? $"{PendingHookCount} 个 Hook 待信任（当前会话没有审核流，可用摘要授权）"
                : "没有待信任的 Hook";
        }

        OnPropertyChanged(nameof(CanApproveHooks));
        OnPropertyChanged(nameof(CanGrantDigest));
    }

    public void ApplyMcp(WorkspaceMcpTrustResult result)
    {
        McpServers.Clear();
        foreach (var server in result.Servers)
        {
            McpServers.Add(new McpTrustRowViewModel(server));
        }

        McpStatusText = McpServers.Count == 0
            ? "没有配置 MCP 服务"
            : $"{McpServers.Count(server => server.Trusted)}/{McpServers.Count} 个已信任"
              + (result.Warnings.Length > 0 ? $" · {result.Warnings.Length} 条提示" : string.Empty);
    }

    partial void OnHookDeclarationDigestChanged(string value) =>
        OnPropertyChanged(nameof(CanGrantDigest));

    partial void OnBundleDigestChanged(string value) => OnPropertyChanged(nameof(CanGrantDigest));

    partial void OnHasHookReviewChanged(bool value) => OnPropertyChanged(nameof(CanApproveHooks));

    partial void OnIsBusyChanged(bool value)
    {
        OnPropertyChanged(nameof(CanApproveHooks));
        OnPropertyChanged(nameof(CanGrantDigest));
    }

    /// <summary>Re-evaluate the approve button after a checkbox changed.</summary>
    public void NotifySelectionChanged() => OnPropertyChanged(nameof(CanApproveHooks));
}

/// <summary>One reviewed hook declaration.</summary>
public sealed partial class HookReviewItemViewModel : ObservableObject
{
    private readonly TrustViewModel? _owner;

    public HookReviewItemViewModel(WorkspaceHookReviewItemDto item, WorkspaceHookReviewDto review,
        TrustViewModel? owner = null)
    {
        ReviewItemId = item.ReviewItemId;
        Event = item.Event ?? "—";
        Type = item.Type ?? "command";
        DisplayName = string.IsNullOrWhiteSpace(item.DisplayName) ? item.ReviewItemId : item.DisplayName!;
        DisplayCommand = item.DisplayCommand ?? string.Empty;
        SourcePath = item.SourcePath ?? string.Empty;
        TrustState = item.TrustState ?? "pending_trust";
        ExecutionMode = item.ExecutionMode ?? "foreground";
        ReviewFlowId = review.ReviewFlowId ?? string.Empty;
        // Owner is wired only AFTER the initial selection, so construction cannot fire
        // OnIsSelectedChanged → NotifySelectionChanged on the parent while it is still building.
        IsSelected = IsPending;
        _owner = owner;
    }

    public string ReviewItemId { get; }

    public string Event { get; }

    public string Type { get; }

    public string DisplayName { get; }

    public string DisplayCommand { get; }

    public string SourcePath { get; }

    public string TrustState { get; }

    public string ExecutionMode { get; }

    public string ReviewFlowId { get; }

    public bool IsPending => TrustState is "pending_trust" or "revoked" or "stale_digest";

    [ObservableProperty]
    public partial bool IsSelected { get; set; }

    public string Subtitle => $"{Event} · {Type} · {ExecutionMode} · {SourcePath}";

    public string TrustLabel => IsPending ? "待信任" : "已信任";

    partial void OnIsSelectedChanged(bool value) => _owner?.NotifySelectionChanged();
}

/// <summary>One MCP server trust row.</summary>
public sealed partial class McpTrustRowViewModel : ObservableObject
{
    public McpTrustRowViewModel(WorkspaceMcpTrustServerDto server)
    {
        Name = server.Name;
        Status = server.Status ?? "unknown";
        Transport = server.Transport ?? "stdio";
        ToolCount = server.ToolCount;
        Trusted = server.Trusted;
        DeclarationDigest = server.DeclarationDigest;
        SourcePaths = server.SourcePaths;
        Error = server.Error;
    }

    public string Name { get; }

    public string Status { get; }

    public string Transport { get; }

    public int ToolCount { get; }

    public bool Trusted { get; }

    public string? DeclarationDigest { get; }

    public string[] SourcePaths { get; }

    public string? Error { get; }

    public bool CanGrant => DeclarationDigest is { Length: 64 };

    public string TrustLabel => Trusted ? "已信任" : "未信任";

    public string Subtitle => $"{Status} · {Transport} · {ToolCount} 个工具"
        + (SourcePaths.Length > 0 ? $" · {SourcePaths[0]}" : string.Empty)
        + (string.IsNullOrEmpty(Error) ? string.Empty : $" · {Error}");
}
