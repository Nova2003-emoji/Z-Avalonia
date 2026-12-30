using System.Text.Json;
using System.Text.Json.Serialization;

namespace ZCode.Domain.Rpc;

// M6.3 L1 plugin management + workspace trust. Shapes mirror the CLI `plugins/*` schemas as
// forwarded by crates/zcode-hostd/src/methods/{plugins,trust}.rs. Only the fields the Avalonia
// surfaces render are modeled; unknown extra JSON is ignored on purpose.
// Plugin *UI pages* are not emulated (they need a Chromium sandbox): `plugins/overview.capability`
// is passed through so the settings page can say so honestly.

/// <summary>Canonical marketplace IDs and default remote catalog URLs.</summary>
public static class OfficialMarketplaceConstants
{
    public const string ZcodeOfficialId = "zcode-plugins-official";
    public const string ClaudeOfficialId = "claude-plugins-official";
    public const string ZAvaloniaPluginsId = "z-avalonia-plugins";
    public const string NativeClientMarketplaceId = "zcode-client";
    public const string ZcodeOfficialCdnUrl = "https://cdn-zcode.z.ai/zcode/official-plugin/marketplace.json";
    public const string ZAvaloniaPluginsRepoSource = "Nova2003-emoji/Z-Avalonia-Plugins";
    public const string ZAvaloniaPluginsCatalogUrl =
        "https://raw.githubusercontent.com/Nova2003-emoji/Z-Avalonia-Plugins/main/.claude-plugin/marketplace.json";
}

public sealed record PluginsListParams
{
    [JsonPropertyName("workspacePath")] public string? WorkspacePath { get; init; }
    [JsonPropertyName("configScope")] public string? ConfigScope { get; init; }
}

public sealed record PluginWorkspaceTrustDto
{
    /// <summary>`pending` | `trusted`.</summary>
    [JsonPropertyName("state")] public string State { get; init; } = "pending";

    /// <summary>Workspace-relative plugin root; the key the trust command takes.</summary>
    [JsonPropertyName("pluginRoot")] public string PluginRoot { get; init; } = string.Empty;
    [JsonPropertyName("declarationDigest")] public string DeclarationDigest { get; init; } = string.Empty;

    public bool Trusted => string.Equals(State, "trusted", StringComparison.Ordinal);
}

public sealed record PluginInfoDto
{
    [JsonPropertyName("id")] public string Id { get; init; } = string.Empty;
    [JsonPropertyName("name")] public string Name { get; init; } = string.Empty;
    [JsonPropertyName("description")] public string? Description { get; init; }
    [JsonPropertyName("version")] public string? Version { get; init; }
    [JsonPropertyName("enabled")] public bool Enabled { get; init; }
    [JsonPropertyName("source")] public string Source { get; init; } = "official";
    [JsonPropertyName("marketplace")] public string Marketplace { get; init; } = string.Empty;
    [JsonPropertyName("author")] public string? Author { get; init; }
    [JsonPropertyName("authorUrl")] public string? AuthorUrl { get; init; }
    [JsonPropertyName("homepage")] public string? Homepage { get; init; }
    [JsonPropertyName("skillCount")] public int? SkillCount { get; init; }
    [JsonPropertyName("skillRootCount")] public int SkillRootCount { get; init; }
    [JsonPropertyName("commandRootCount")] public int CommandRootCount { get; init; }
    [JsonPropertyName("mcpServerNames")] public string[] McpServerNames { get; init; } = [];
    [JsonPropertyName("rootPath")] public string RootPath { get; init; } = string.Empty;
    [JsonPropertyName("packageStatus")] public string? PackageStatus { get; init; }
    [JsonPropertyName("workspaceTrust")] public PluginWorkspaceTrustDto? WorkspaceTrust { get; init; }
    [JsonPropertyName("components")] public JsonElement[] Components { get; init; } = [];
    [JsonPropertyName("uiSurfaces")] public JsonElement[]? UiSurfaces { get; init; }
    [JsonPropertyName("hookDetails")] public JsonElement[]? HookDetails { get; init; }
}

public sealed record PluginDiagnosticDto
{
    [JsonPropertyName("code")] public string Code { get; init; } = string.Empty;
    [JsonPropertyName("message")] public string Message { get; init; } = string.Empty;
    [JsonPropertyName("severity")] public string? Severity { get; init; }
    [JsonPropertyName("pluginId")] public string? PluginId { get; init; }
}

public sealed record PluginsListResult
{
    [JsonPropertyName("plugins")] public PluginInfoDto[] Plugins { get; init; } = [];
    [JsonPropertyName("diagnostics")] public PluginDiagnosticDto[] Diagnostics { get; init; } = [];
}

public sealed record PluginsOverviewParams
{
    [JsonPropertyName("workspacePath")] public string? WorkspacePath { get; init; }
    [JsonPropertyName("configScope")] public string? ConfigScope { get; init; }
    [JsonPropertyName("includeExtensionSummary")] public bool? IncludeExtensionSummary { get; init; }
}

public sealed record PluginMarketplaceRefreshFailureDto
{
    [JsonPropertyName("code")] public string? Code { get; init; }
    [JsonPropertyName("failedAt")] public string? FailedAt { get; init; }
    [JsonPropertyName("message")] public string? Message { get; init; }
}

public sealed record PluginMarketplaceDto
{
    [JsonPropertyName("id")] public string Id { get; init; } = string.Empty;
    [JsonPropertyName("name")] public string? Name { get; init; }
    [JsonPropertyName("description")] public string? Description { get; init; }
    [JsonPropertyName("pluginCount")] public int? PluginCount { get; init; }
    [JsonPropertyName("isOfficial")] public bool? IsOfficial { get; init; }
    [JsonPropertyName("lastUpdated")] public string? LastUpdated { get; init; }
    [JsonPropertyName("refreshFailure")] public PluginMarketplaceRefreshFailureDto? RefreshFailure { get; init; }
    [JsonPropertyName("source")] public JsonElement Source { get; init; }
}

public sealed record PluginStoreListingDto
{
    [JsonPropertyName("displayName")] public string? DisplayName { get; init; }
    [JsonPropertyName("displayNameI18n")] public Dictionary<string, string>? DisplayNameI18n { get; init; }
    [JsonPropertyName("descriptionI18n")] public Dictionary<string, string>? DescriptionI18n { get; init; }
    [JsonPropertyName("icon")] public string? Icon { get; init; }
    [JsonPropertyName("category")] public string? Category { get; init; }
    [JsonPropertyName("publisherType")] public string? PublisherType { get; init; }
    [JsonPropertyName("author")] public string? Author { get; init; }
    [JsonPropertyName("authorUrl")] public string? AuthorUrl { get; init; }
    [JsonPropertyName("homepage")] public string? Homepage { get; init; }
    [JsonPropertyName("requiresPaidPlan")] public bool? RequiresPaidPlan { get; init; }
    [JsonPropertyName("tags")] public string[]? Tags { get; init; }
    [JsonPropertyName("uiPages")] public JsonElement[]? UiPages { get; init; }
    [JsonPropertyName("uiSurfaces")] public JsonElement[]? UiSurfaces { get; init; }
    [JsonPropertyName("webview")] public JsonElement? Webview { get; init; }
}

public sealed record PluginStoreEntryDto
{
    [JsonPropertyName("id")] public string? Id { get; init; }
    [JsonPropertyName("pluginId")] public string? PluginId { get; init; }
    [JsonPropertyName("name")] public string Name { get; init; } = string.Empty;
    [JsonPropertyName("marketplace")] public string Marketplace { get; init; } = string.Empty;
    [JsonPropertyName("displayName")] public string? DisplayName { get; init; }
    [JsonPropertyName("description")] public string? Description { get; init; }
    [JsonPropertyName("version")] public string? Version { get; init; }
    [JsonPropertyName("category")] public string? Category { get; init; }
    [JsonPropertyName("author")] public string? Author { get; init; }
    [JsonPropertyName("homepage")] public string? Homepage { get; init; }
    [JsonPropertyName("tags")] public string[]? Tags { get; init; }
    [JsonPropertyName("componentTypes")] public string[]? ComponentTypes { get; init; }
    [JsonPropertyName("installed")] public bool? Installed { get; init; }
    [JsonPropertyName("listing")] public PluginStoreListingDto? Listing { get; init; }

    public string ResolvedId =>
        !string.IsNullOrWhiteSpace(PluginId) ? PluginId! :
        !string.IsNullOrWhiteSpace(Id) ? Id! :
        string.IsNullOrWhiteSpace(Marketplace) ? Name : $"{Name}@{Marketplace}";

    public string Label =>
        PickLocalized(Listing?.DisplayNameI18n)
        ?? (!string.IsNullOrWhiteSpace(Listing?.DisplayName) ? Listing!.DisplayName! :
            !string.IsNullOrWhiteSpace(DisplayName) ? DisplayName! : Name);

    public string? ResolvedDescription =>
        PickLocalized(Listing?.DescriptionI18n) ?? Description;

    public string? ResolvedCategory =>
        !string.IsNullOrWhiteSpace(Listing?.Category) ? Listing!.Category : Category;

    public string? ResolvedAuthor =>
        !string.IsNullOrWhiteSpace(Listing?.Author) ? Listing!.Author : Author;

    public string? ResolvedHomepage =>
        !string.IsNullOrWhiteSpace(Listing?.Homepage) ? Listing!.Homepage : Homepage;

    private static string? PickLocalized(Dictionary<string, string>? i18n)
    {
        if (i18n is null || i18n.Count == 0) return null;
        if (i18n.TryGetValue("zh-CN", out var zhCn) && !string.IsNullOrWhiteSpace(zhCn)) return zhCn;
        if (i18n.TryGetValue("zh", out var zh) && !string.IsNullOrWhiteSpace(zh)) return zh;
        if (i18n.TryGetValue("en", out var en) && !string.IsNullOrWhiteSpace(en)) return en;
        foreach (var value in i18n.Values)
        {
            if (!string.IsNullOrWhiteSpace(value)) return value;
        }
        return null;
    }
}

// ── Official CDN & Z-Avalonia marketplace.json catalog DTOs (NativeAOT-safe) ───────────────

public sealed record OfficialMarketplaceOwnerDto
{
    [JsonPropertyName("name")] public string? Name { get; init; }
    [JsonPropertyName("url")] public string? Url { get; init; }
}

public sealed record OfficialMarketplaceMetadataDto
{
    [JsonPropertyName("description")] public string? Description { get; init; }
    [JsonPropertyName("version")] public string? Version { get; init; }
    [JsonPropertyName("pluginRoot")] public string? PluginRoot { get; init; }
    [JsonPropertyName("homepage")] public string? Homepage { get; init; }
}

public sealed record OfficialMarketplacePluginDto
{
    [JsonPropertyName("id")] public string? Id { get; init; }
    [JsonPropertyName("name")] public string Name { get; init; } = string.Empty;
    [JsonPropertyName("displayName")] public string? DisplayName { get; init; }
    [JsonPropertyName("description")] public string? Description { get; init; }
    [JsonPropertyName("version")] public string? Version { get; init; }
    [JsonPropertyName("category")] public string? Category { get; init; }
    [JsonPropertyName("author")] public JsonElement? Author { get; init; }
    [JsonPropertyName("homepage")] public string? Homepage { get; init; }
    [JsonPropertyName("tags")] public string[]? Tags { get; init; }
    [JsonPropertyName("keywords")] public string[]? Keywords { get; init; }
    [JsonPropertyName("componentTypes")] public string[]? ComponentTypes { get; init; }
    [JsonPropertyName("source")] public JsonElement? Source { get; init; }
    [JsonPropertyName("listing")] public PluginStoreListingDto? Listing { get; init; }
    [JsonPropertyName("uiPages")] public JsonElement[]? UiPages { get; init; }
    [JsonPropertyName("uiSurfaces")] public JsonElement[]? UiSurfaces { get; init; }
    [JsonPropertyName("webview")] public JsonElement? Webview { get; init; }
}

public sealed record OfficialMarketplaceCatalogDto
{
    [JsonPropertyName("name")] public string? Name { get; init; }
    [JsonPropertyName("description")] public string? Description { get; init; }
    [JsonPropertyName("owner")] public OfficialMarketplaceOwnerDto? Owner { get; init; }
    [JsonPropertyName("metadata")] public OfficialMarketplaceMetadataDto? Metadata { get; init; }
    [JsonPropertyName("plugins")] public OfficialMarketplacePluginDto[] Plugins { get; init; } = [];
}

public sealed record PluginsCapabilityDto
{
    [JsonPropertyName("supported")] public bool Supported { get; init; } = true;
    [JsonPropertyName("reason")] public string? Reason { get; init; }
    [JsonPropertyName("uiSandboxSupported")] public bool? UiSandboxSupported { get; init; }
}

public sealed record PluginsOverviewResult
{
    [JsonPropertyName("marketplaces")] public PluginMarketplaceDto[] Marketplaces { get; init; } = [];
    [JsonPropertyName("availablePlugins")] public PluginStoreEntryDto[] AvailablePlugins { get; init; } = [];
    [JsonPropertyName("installedPlugins")] public PluginStoreEntryDto[] InstalledPlugins { get; init; } = [];
    [JsonPropertyName("restorableBuiltins")] public PluginStoreEntryDto[] RestorableBuiltins { get; init; } = [];
    [JsonPropertyName("diagnostics")] public PluginDiagnosticDto[] Diagnostics { get; init; } = [];
    [JsonPropertyName("capability")] public PluginsCapabilityDto Capability { get; init; } = new();
}

public sealed record PluginsDescribeParams
{
    [JsonPropertyName("workspacePath")] public string? WorkspacePath { get; init; }
    [JsonPropertyName("pluginName")] public string PluginName { get; init; } = string.Empty;
    [JsonPropertyName("marketplace")] public string Marketplace { get; init; } = string.Empty;
}

public sealed record PluginsDescribeResult
{
    [JsonPropertyName("components")] public JsonElement[] Components { get; init; } = [];
    [JsonPropertyName("diagnostics")] public PluginDiagnosticDto[] Diagnostics { get; init; } = [];
    [JsonPropertyName("metadata")] public JsonElement Metadata { get; init; }
}

public sealed record PluginsInstallParams
{
    [JsonPropertyName("workspacePath")] public string? WorkspacePath { get; init; }
    [JsonPropertyName("pluginName")] public string PluginName { get; init; } = string.Empty;
    [JsonPropertyName("marketplace")] public string Marketplace { get; init; } = string.Empty;
    [JsonPropertyName("scope")] public string? Scope { get; init; }
    [JsonPropertyName("dryRun")] public bool? DryRun { get; init; }
}

public sealed record PluginsInstallResult
{
    [JsonPropertyName("installedPlugins")] public PluginInfoDto[] InstalledPlugins { get; init; } = [];
    [JsonPropertyName("dependencyClosure")] public string[] DependencyClosure { get; init; } = [];
    [JsonPropertyName("diagnostics")] public PluginDiagnosticDto[] Diagnostics { get; init; } = [];
}

public sealed record PluginsUninstallParams
{
    [JsonPropertyName("workspacePath")] public string? WorkspacePath { get; init; }
    [JsonPropertyName("pluginId")] public string? PluginId { get; init; }
    [JsonPropertyName("removeCache")] public bool? RemoveCache { get; init; }
}

public sealed record PluginsUninstallResult
{
    [JsonPropertyName("removedPlugin")] public JsonElement RemovedPlugin { get; init; }
    [JsonPropertyName("diagnostics")] public PluginDiagnosticDto[] Diagnostics { get; init; } = [];
}

public sealed record PluginsUpdateParams
{
    [JsonPropertyName("workspacePath")] public string? WorkspacePath { get; init; }
    [JsonPropertyName("pluginId")] public string? PluginId { get; init; }
    [JsonPropertyName("marketplace")] public string? Marketplace { get; init; }
}

public sealed record PluginsSetEnabledParams
{
    [JsonPropertyName("workspacePath")] public string? WorkspacePath { get; init; }
    [JsonPropertyName("pluginId")] public string PluginId { get; init; } = string.Empty;
    [JsonPropertyName("enabled")] public bool Enabled { get; init; }
    [JsonPropertyName("scope")] public string? Scope { get; init; }
}

public sealed record PluginsSetEnabledResult
{
    [JsonPropertyName("plugin")] public PluginInfoDto? Plugin { get; init; }
    [JsonPropertyName("enabled")] public bool Enabled { get; init; }
}

public sealed record PluginsConfigureParams
{
    [JsonPropertyName("workspacePath")] public string? WorkspacePath { get; init; }
    [JsonPropertyName("pluginId")] public string PluginId { get; init; } = string.Empty;
    [JsonPropertyName("options")] public JsonElement Options { get; init; }
    [JsonPropertyName("scope")] public string? Scope { get; init; }
}

public sealed record PluginsConfigureResult
{
    [JsonPropertyName("pluginId")] public string PluginId { get; init; } = string.Empty;
    [JsonPropertyName("diagnostics")] public PluginDiagnosticDto[] Diagnostics { get; init; } = [];
}

public sealed record PluginsResetConfigParams
{
    [JsonPropertyName("workspacePath")] public string? WorkspacePath { get; init; }
    [JsonPropertyName("pluginId")] public string PluginId { get; init; } = string.Empty;
    [JsonPropertyName("scope")] public string? Scope { get; init; }
}

public sealed record PluginsValidateParams
{
    [JsonPropertyName("workspacePath")] public string? WorkspacePath { get; init; }
    [JsonPropertyName("pluginName")] public string? PluginName { get; init; }
    [JsonPropertyName("marketplace")] public string? Marketplace { get; init; }
    [JsonPropertyName("source")] public string? Source { get; init; }
}

public sealed record PluginsValidateResult
{
    [JsonPropertyName("ok")] public bool Ok { get; init; }
    [JsonPropertyName("diagnostics")] public PluginDiagnosticDto[] Diagnostics { get; init; } = [];
    [JsonPropertyName("compatibility")] public JsonElement Compatibility { get; init; }
}

public sealed record PluginsRestoreBuiltinParams
{
    [JsonPropertyName("workspacePath")] public string? WorkspacePath { get; init; }
    [JsonPropertyName("pluginId")] public string PluginId { get; init; } = string.Empty;
}

public sealed record PluginOperationResult
{
    [JsonPropertyName("pluginId")] public string? PluginId { get; init; }
    [JsonPropertyName("diagnostics")] public PluginDiagnosticDto[] Diagnostics { get; init; } = [];
}

public sealed record PluginsCancelOperationParams
{
    [JsonPropertyName("operationId")] public string OperationId { get; init; } = string.Empty;
}

public sealed record PluginsCancelOperationResult
{
    [JsonPropertyName("operationId")] public string OperationId { get; init; } = string.Empty;
    [JsonPropertyName("cancelled")] public bool Cancelled { get; init; }
}

public sealed record PluginsReferenceCatalogParams
{
    [JsonPropertyName("workspacePath")] public string? WorkspacePath { get; init; }
    [JsonPropertyName("sessionId")] public string? SessionId { get; init; }
}

public sealed record PluginReferenceEntryDto
{
    [JsonPropertyName("pluginId")] public string PluginId { get; init; } = string.Empty;
    [JsonPropertyName("name")] public string Name { get; init; } = string.Empty;
    [JsonPropertyName("marketplace")] public string Marketplace { get; init; } = string.Empty;
    [JsonPropertyName("displayName")] public string? DisplayName { get; init; }
    [JsonPropertyName("description")] public string? Description { get; init; }
    [JsonPropertyName("enabled")] public bool Enabled { get; init; }
    [JsonPropertyName("skillQualifiedNames")] public string[] SkillQualifiedNames { get; init; } = [];
    [JsonPropertyName("mcpServerNames")] public string[] McpServerNames { get; init; } = [];
}

public sealed record PluginsReferenceCatalogResult
{
    [JsonPropertyName("authority")] public string Authority { get; init; } = "workspace";
    [JsonPropertyName("plugins")] public PluginReferenceEntryDto[] Plugins { get; init; } = [];
}

public sealed record PluginsMarketplaceAddParams
{
    [JsonPropertyName("workspacePath")] public string? WorkspacePath { get; init; }
    [JsonPropertyName("source")] public string Source { get; init; } = string.Empty;
    [JsonPropertyName("dryRun")] public bool? DryRun { get; init; }
}

public sealed record PluginsMarketplaceRemoveParams
{
    [JsonPropertyName("workspacePath")] public string? WorkspacePath { get; init; }
    [JsonPropertyName("marketplace")] public string Marketplace { get; init; } = string.Empty;
}

public sealed record PluginsMarketplaceUpdateParams
{
    [JsonPropertyName("workspacePath")] public string? WorkspacePath { get; init; }
    [JsonPropertyName("marketplace")] public string? Marketplace { get; init; }
}

public sealed record PluginsMarketplaceMutationResult
{
    [JsonPropertyName("marketplace")] public PluginMarketplaceDto? Marketplace { get; init; }
    [JsonPropertyName("marketplaces")] public PluginMarketplaceDto[]? Marketplaces { get; init; }
    [JsonPropertyName("diagnostics")] public PluginDiagnosticDto[] Diagnostics { get; init; } = [];
}

public sealed record PluginsWorkspaceTrustParams
{
    [JsonPropertyName("workspacePath")] public string? WorkspacePath { get; init; }
    [JsonPropertyName("pluginRoot")] public string PluginRoot { get; init; } = string.Empty;
    [JsonPropertyName("declarationDigest")] public string DeclarationDigest { get; init; } = string.Empty;
    [JsonPropertyName("trusted")] public bool Trusted { get; init; }
}

// ── Workspace trust review (hooks + MCP) ─────────────────────────────────────────────────────

public sealed record WorkspaceHooksTrustParams
{
    [JsonPropertyName("workspacePath")] public string? WorkspacePath { get; init; }

    /// <summary>`list` | `approve` | `grant`; inferred when omitted.</summary>
    [JsonPropertyName("action")] public string? Action { get; init; }
    [JsonPropertyName("sessionId")] public string? SessionId { get; init; }
    [JsonPropertyName("bundleDigest")] public string? BundleDigest { get; init; }
    [JsonPropertyName("hookDeclarationDigest")] public string? HookDeclarationDigest { get; init; }
    [JsonPropertyName("reviewFlowId")] public string? ReviewFlowId { get; init; }
    [JsonPropertyName("generation")] public long? Generation { get; init; }
    [JsonPropertyName("interactionId")] public string? InteractionId { get; init; }
    [JsonPropertyName("workspaceIdentity")] public string? WorkspaceIdentity { get; init; }
    [JsonPropertyName("taskId")] public string? TaskId { get; init; }
    [JsonPropertyName("runId")] public string? RunId { get; init; }
    [JsonPropertyName("reviewItemIds")] public string[]? ReviewItemIds { get; init; }
}

public sealed record WorkspaceHookAdmissionDto
{
    [JsonPropertyName("pendingCount")] public int PendingCount { get; init; }
    [JsonPropertyName("bundleDigest")] public string? BundleDigest { get; init; }
    [JsonPropertyName("workspaceIdentity")] public string? WorkspaceIdentity { get; init; }

    public bool HasPending => PendingCount > 0;
}

public sealed record WorkspaceHookReviewItemDto
{
    [JsonPropertyName("reviewItemId")] public string ReviewItemId { get; init; } = string.Empty;
    [JsonPropertyName("event")] public string? Event { get; init; }
    [JsonPropertyName("type")] public string? Type { get; init; }
    [JsonPropertyName("displayName")] public string? DisplayName { get; init; }
    [JsonPropertyName("displayCommand")] public string? DisplayCommand { get; init; }
    [JsonPropertyName("sourcePath")] public string? SourcePath { get; init; }
    [JsonPropertyName("trustState")] public string? TrustState { get; init; }
    [JsonPropertyName("resolvedTimeoutMs")] public long? ResolvedTimeoutMs { get; init; }
    [JsonPropertyName("executionMode")] public string? ExecutionMode { get; init; }

    public bool IsPending => TrustState is "pending_trust" or "revoked" or "stale_digest";
}

public sealed record WorkspaceHookReviewDto
{
    [JsonPropertyName("kind")] public string? Kind { get; init; }
    [JsonPropertyName("reviewFlowId")] public string? ReviewFlowId { get; init; }
    [JsonPropertyName("generation")] public long Generation { get; init; }
    [JsonPropertyName("interactionId")] public string? InteractionId { get; init; }
    [JsonPropertyName("sessionId")] public string? SessionId { get; init; }
    [JsonPropertyName("taskId")] public string? TaskId { get; init; }
    [JsonPropertyName("runId")] public string? RunId { get; init; }
    [JsonPropertyName("workspaceIdentity")] public string? WorkspaceIdentity { get; init; }
    [JsonPropertyName("workspaceLabel")] public string? WorkspaceLabel { get; init; }
    [JsonPropertyName("bundleDigest")] public string? BundleDigest { get; init; }
    [JsonPropertyName("warningCode")] public string? WarningCode { get; init; }
    [JsonPropertyName("items")] public WorkspaceHookReviewItemDto[] Items { get; init; } = [];
}

public sealed record WorkspaceHooksTrustResult
{
    /// <summary>`digest-grant` | `review-command` for mutations; null for the list action.</summary>
    [JsonPropertyName("path")] public string? Path { get; init; }
    [JsonPropertyName("accepted")] public bool? Accepted { get; init; }
    [JsonPropertyName("reasonCode")] public string? ReasonCode { get; init; }
    [JsonPropertyName("admission")] public WorkspaceHookAdmissionDto? Admission { get; init; }
    [JsonPropertyName("review")] public WorkspaceHookReviewDto? Review { get; init; }
    [JsonPropertyName("mcpAdmission")] public JsonElement McpAdmission { get; init; }
}

public sealed record WorkspaceMcpTrustParams
{
    [JsonPropertyName("workspacePath")] public string? WorkspacePath { get; init; }

    /// <summary>`list` | `set`; inferred from <c>serverName</c> when omitted.</summary>
    [JsonPropertyName("action")] public string? Action { get; init; }
    [JsonPropertyName("serverName")] public string? ServerName { get; init; }
    [JsonPropertyName("declarationDigest")] public string? DeclarationDigest { get; init; }
    [JsonPropertyName("trusted")] public bool? Trusted { get; init; }
}

public sealed record WorkspaceMcpTrustServerDto
{
    [JsonPropertyName("name")] public string Name { get; init; } = string.Empty;

    /// <summary>`connected` | `untrusted` | `disabled` | `failed` | …</summary>
    [JsonPropertyName("status")] public string? Status { get; init; }
    [JsonPropertyName("transport")] public string? Transport { get; init; }
    [JsonPropertyName("toolCount")] public int ToolCount { get; init; }
    [JsonPropertyName("trusted")] public bool Trusted { get; init; }
    [JsonPropertyName("declarationDigest")] public string? DeclarationDigest { get; init; }
    [JsonPropertyName("display")] public string? Display { get; init; }
    [JsonPropertyName("sourcePaths")] public string[] SourcePaths { get; init; } = [];
    [JsonPropertyName("configuredEnabled")] public bool? ConfiguredEnabled { get; init; }
    [JsonPropertyName("error")] public string? Error { get; init; }

    public bool CanGrant => !string.IsNullOrWhiteSpace(DeclarationDigest);
}

public sealed record WorkspaceMcpTrustResult
{
    [JsonPropertyName("accepted")] public bool? Accepted { get; init; }
    [JsonPropertyName("reasonCode")] public string? ReasonCode { get; init; }
    [JsonPropertyName("servers")] public WorkspaceMcpTrustServerDto[] Servers { get; init; } = [];
    [JsonPropertyName("warnings")] public string[] Warnings { get; init; } = [];
}
