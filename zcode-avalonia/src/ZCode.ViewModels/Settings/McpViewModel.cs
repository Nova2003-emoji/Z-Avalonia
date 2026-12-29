using System.Collections.ObjectModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ZCode.Domain.Json;
using ZCode.Domain.Rpc;
using ZCode.Services;

namespace ZCode.ViewModels.Settings;

/// <summary>
/// Minimal MCP manager: list user/project servers, edit the raw server config object, toggle,
/// save (upsert) and delete. Everything goes through <see cref="IMcpService"/>, so hostd keeps
/// the read-merge-write and this view model never sees a config file path it could write.
/// </summary>
public sealed partial class McpViewModel : ObservableObject
{
    private static readonly string[] KnownTransportFields = ["type", "transport", "command", "args", "env", "url", "headers"];

    private readonly IMcpService? _mcp;
    private readonly Func<string?>? _workspace;
    /// <summary>
    /// Server config keys outside the structured form (<c>disabled</c>, <c>disabledTools</c>,
    /// <c>timeout</c>, <c>cwd</c>…). Round-tripped verbatim so the quick-form never destroys them.
    /// </summary>
    private JsonObject? _preservedExtraFields;
    private bool _syncingFormAndJson;
    private bool _configJsonEditedDirectly;

    public McpViewModel(IMcpService? mcp = null, Func<string?>? workspace = null)
    {
        _mcp = mcp;
        _workspace = workspace;
        StatusText = mcp is null ? "本地服务未就绪（MCP 管理不可用）" : "MCP 未加载";
    }

    public ObservableCollection<McpServerRowViewModel> Servers { get; } = [];

    /// <summary>
    /// Optional destructive-action confirmation taking <c>(title, message)</c>. The shell wires it
    /// to a modal window; tests and headless hosts leave it null so destructive calls stay direct.
    /// </summary>
    public Func<string, string, Task<bool>>? ConfirmAsync { get; set; }

    public ObservableCollection<McpServerRowViewModel> FilteredServers { get; } = [];

    public bool IsAvailable => _mcp is not null;

    public int InstalledCount => Servers.Count;

    public int FilteredCount => FilteredServers.Count;

    public string ScopePillLabel => IsProjectScope ? "项目作用域" : "本机 · 用户";

    [ObservableProperty]
    public partial string SearchQuery { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsEditorOpen { get; set; }

    partial void OnSearchQueryChanged(string value) => RebuildFilteredServers();

    partial void OnIsProjectScopeChanged(bool value) => OnPropertyChanged(nameof(ScopePillLabel));

    [RelayCommand]
    public void OpenNewServerEditor()
    {
        SelectedServer = null;
        Name = string.Empty;
        IsProjectScope = false;
        ResetFormFields();
        IsJsonMode = false;
        IsEditorOpen = true;
    }

    private void ResetFormFields()
    {
        _preservedExtraFields = null;
        _configJsonEditedDirectly = false;
        TransportType = "stdio";
        Command = "npx";
        ArgsText = string.Empty;
        ServerUrl = string.Empty;
        EnvText = string.Empty;
        HeadersText = string.Empty;
        SyncJsonFromForm();
    }

    [RelayCommand]
    public void EditServer(McpServerRowViewModel? server)
    {
        if (server is null) return;
        SelectedServer = server;
        IsEditorOpen = true;
    }

    [RelayCommand]
    public void CancelEditor()
    {
        IsEditorOpen = false;
    }

    [RelayCommand]
    public async Task ToggleServerEnabledAsync(McpServerRowViewModel? server, CancellationToken ct = default)
    {
        await ToggleAsync(server, ct);
    }

    [ObservableProperty]
    public partial McpServerRowViewModel? SelectedServer { get; set; }

    [ObservableProperty]
    public partial string Name { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string ConfigJson { get; set; } = "{\n \"command\": \"npx\",\n \"args\": []\n}";

    partial void OnConfigJsonChanged(string value)
    {
        // Our own form → JSON sync never flips the direct-edit flag.
        if (_syncingFormAndJson)
        {
            _configJsonEditedDirectly = false;
            return;
        }
        // Direct assignment (raw JSON typing, tests, scripted overrides) stays authoritative for
        // SaveAsync without reformatting ConfigJson mid-keystroke; switching to Form Mode parses it.
        _configJsonEditedDirectly = true;
    }

    [ObservableProperty]
    public partial bool IsProjectScope { get; set; }

    /// <summary>Raw JSON editor mode; <c>false</c> shows the structured quick-form.</summary>
    [ObservableProperty]
    public partial bool IsJsonMode { get; set; }

    public bool IsFormMode => !IsJsonMode;

    public LocalizedOption[] TransportTypeOptions { get; } =
    [
        new("stdio", "stdio (本地命令)"),
        new("http", "http (Streamable HTTP)"),
        new("sse", "sse (SSE 端点)"),
    ];

    [ObservableProperty]
    public partial string TransportType { get; set; } = "stdio";

    public bool IsStdioTransport => !string.Equals(TransportType, "http", StringComparison.OrdinalIgnoreCase)
        && !string.Equals(TransportType, "sse", StringComparison.OrdinalIgnoreCase);

    public bool IsRemoteTransport => !IsStdioTransport;

    [ObservableProperty]
    public partial string Command { get; set; } = "npx";

    /// <summary>One argument per line.</summary>
    [ObservableProperty]
    public partial string ArgsText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string ServerUrl { get; set; } = string.Empty;

    /// <summary><c>KEY=VALUE</c> lines for stdio servers.</summary>
    [ObservableProperty]
    public partial string EnvText { get; set; } = string.Empty;

    /// <summary><c>Key: Value</c> lines for http/sse servers.</summary>
    [ObservableProperty]
    public partial string HeadersText { get; set; } = string.Empty;

    partial void OnIsJsonModeChanged(bool value) => OnPropertyChanged(nameof(IsFormMode));

    partial void OnTransportTypeChanged(string value)
    {
        OnPropertyChanged(nameof(IsStdioTransport));
        OnPropertyChanged(nameof(IsRemoteTransport));
        if (!_syncingFormAndJson) SyncJsonFromForm();
    }

    partial void OnCommandChanged(string value) { if (!_syncingFormAndJson) SyncJsonFromForm(); }

    partial void OnArgsTextChanged(string value) { if (!_syncingFormAndJson) SyncJsonFromForm(); }

    partial void OnServerUrlChanged(string value) { if (!_syncingFormAndJson) SyncJsonFromForm(); }

    partial void OnEnvTextChanged(string value) { if (!_syncingFormAndJson) SyncJsonFromForm(); }

    partial void OnHeadersTextChanged(string value) { if (!_syncingFormAndJson) SyncJsonFromForm(); }

    [RelayCommand]
    public void SwitchToFormMode()
    {
        if (!TryParseConfigObject(ConfigJson, out var root, out var error))
        {
            StatusText = "JSON 无效，请先修正后再切换表单：" + error;
            return;
        }

        ApplyStructuredFromJson(root);
        IsJsonMode = false;
        StatusText = "已切换到表单模式";
    }

    [RelayCommand]
    public void SwitchToJsonMode()
    {
        SyncJsonFromForm();
        IsJsonMode = true;
        StatusText = "已切换到原始 JSON 模式";
    }

    /// <summary>Build the config object from the structured form plus preserved extra keys.</summary>
    private JsonObject BuildJsonFromFields()
    {
        var root = _preservedExtraFields?.DeepClone().AsObject() ?? new JsonObject();
        var stdio = IsStdioTransport;
        if (stdio)
        {
            // Only the active transport's keys are written; a stale url/headers pair must not survive.
            root.Remove("url");
            root.Remove("headers");
            root["type"] = "stdio";
            root.Remove("transport");
            root["command"] = Command?.Trim() ?? string.Empty;
            var args = new JsonArray();
            foreach (var arg in SplitLines(ArgsText)) args.Add((JsonNode)JsonValue.Create(arg)!);
            root["args"] = args;
            var env = ParseKeyValueLines(EnvText, separator: '=');
            var envJson = BuildStringObjectNode(env);
            if (env.Count > 0) root["env"] = envJson;
            else root.Remove("env");
        }
        else
        {
            root.Remove("command");
            root.Remove("args");
            root.Remove("env");
            root.Remove("transport");
            root["type"] = TransportType.Trim().ToLowerInvariant();
            root["url"] = ServerUrl?.Trim() ?? string.Empty;
            var headers = ParseKeyValueLines(HeadersText, separator: ':');
            var headersJson = BuildStringObjectNode(headers);
            if (headers.Count > 0) root["headers"] = headersJson;
            else root.Remove("headers");
        }
        return root;
    }

    private void SyncJsonFromForm()
    {
        if (IsJsonMode && _configJsonEditedDirectly) return;
        if (IsJsonMode) return;
        _syncingFormAndJson = true;
        try
        {
            ConfigJson = BuildJsonFromFields().ToJsonString(new JsonSerializerOptions { WriteIndented = true });
        }
        finally
        {
            _syncingFormAndJson = false;
        }
    }

    private void ApplyStructuredFromJson(JsonObject root)
    {
        _preservedExtraFields = null;
        var type = root["type"] is JsonValue tv && tv.TryGetValue<string>(out var typeText)
            ? typeText.Trim().ToLowerInvariant()
            : (root["transport"] is JsonValue trv && trv.TryGetValue<string>(out var trText)
                ? trText.Trim().ToLowerInvariant()
                : (root["url"] is not null ? "http" : "stdio"));

        _syncingFormAndJson = true;
        try
        {
            TransportType = type switch
            {
                "http" or "streamable-http" or "streamable_http" or "streamablehttp" => "http",
                "sse" => "sse",
                _ => "stdio",
            };
            Command = root["command"] is JsonValue cv && cv.TryGetValue<string>(out var command) ? command : "npx";
            ArgsText = JoinArgs(root["args"]);
            ServerUrl = root["url"] is JsonValue uv && uv.TryGetValue<string>(out var url) ? url : string.Empty;
            EnvText = JoinKeyValue(root["env"], separator: '=');
            HeadersText = JoinKeyValue(root["headers"], separator: ':');

            var extras = new JsonObject();
            foreach (var (key, value) in root)
            {
                if (KnownTransportFields.Contains(key, StringComparer.Ordinal)) continue;
                extras[key] = value?.DeepClone();
            }
            _preservedExtraFields = extras.Count > 0 ? extras : null;
            _configJsonEditedDirectly = false;
            ConfigJson = BuildJsonFromFields().ToJsonString(new JsonSerializerOptions { WriteIndented = true });
        }
        finally
        {
            _syncingFormAndJson = false;
        }
    }

    private static IEnumerable<string> SplitLines(string? text) =>
        string.IsNullOrWhiteSpace(text)
            ? []
            : text.Split(['\n', '\r'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static string JoinArgs(JsonNode? argsNode)
    {
        if (argsNode is not JsonArray args) return string.Empty;
        var lines = new List<string>(args.Count);
        foreach (var arg in args)
        {
            if (arg is JsonValue v && v.TryGetValue<string>(out var text) && !string.IsNullOrEmpty(text))
                lines.Add(text);
        }
        return string.Join('\n', lines);
    }

    /// <summary>
    /// Wrap parsed string pairs into a JSON object. Built node-by-node (never by re-parenting an
    /// existing <see cref="JsonObject"/> that already has a parent).
    /// </summary>
    private static JsonObject BuildStringObjectNode(JsonObject pairs)
    {
        var node = new JsonObject();
        foreach (var (key, value) in pairs)
        {
            var text = value is JsonValue v && v.TryGetValue<string>(out var s) ? s : value?.ToJsonString() ?? string.Empty;
            node[key] = text;
        }
        return node;
    }

    private static JsonObject ParseKeyValueLines(string? text, char separator)    {
        var obj = new JsonObject();
        foreach (var line in SplitLines(text))
        {
            var index = line.IndexOf(separator);
            if (index <= 0) continue;
            var key = line[..index].Trim();
            var value = line[(index + 1)..].Trim();
            if (key.Length == 0) continue;
            obj[key] = value;
        }
        return obj;
    }

    private static string JoinKeyValue(JsonNode? node, char separator)
    {
        if (node is not JsonObject obj) return string.Empty;
        var lines = new List<string>(obj.Count);
        foreach (var (key, value) in obj)
        {
            var text = value is JsonValue v && v.TryGetValue<string>(out var s) ? s : value?.ToJsonString() ?? string.Empty;
            lines.Add(separator == '=' ? $"{key}={text}" : $"{key}{separator} {text}");
        }
        return string.Join('\n', lines);
    }

    private static bool TryParseConfigObject(string? json, out JsonObject root, out string error)
    {
        root = new JsonObject();
        error = string.Empty;
        try
        {
            using var document = JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "{}" : json);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                error = "配置必须是 JSON 对象";
                return false;
            }
            root = JsonNode.Parse(document.RootElement.GetRawText()) as JsonObject ?? new JsonObject();
            return true;
        }
        catch (JsonException ex)
        {
            error = ex.Message;
            return false;
        }
    }

    /// <summary>Validate the form and sync it into <see cref="ConfigJson"/> before saving.</summary>
    private bool TryCommitForm()
    {
        var stdio = IsStdioTransport;
        if (stdio)
        {
            if (string.IsNullOrWhiteSpace(Command))
            {
                StatusText = "请填写启动命令（stdio，例如 npx）";
                return false;
            }
        }
        else
        {
            var url = ServerUrl?.Trim() ?? string.Empty;
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)
                || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            {
                StatusText = "请填写有效的 http(s) 服务地址";
                return false;
            }
        }

        _syncingFormAndJson = true;
        try
        {
            ConfigJson = BuildJsonFromFields().ToJsonString(new JsonSerializerOptions { WriteIndented = true });
            _configJsonEditedDirectly = false;
        }
        finally
        {
            _syncingFormAndJson = false;
        }
        return true;
    }

    [ObservableProperty]
    public partial string StatusText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsBusy { get; set; }

    [RelayCommand]
    public async Task LoadAsync(CancellationToken ct = default)
    {
        if (_mcp is null) return;
        IsBusy = true;
        try
        {
            var result = await _mcp.ListAsync(_workspace?.Invoke(), ct);
            Apply(result);
            StatusText = $"{Servers.Count} 个 MCP 服务";
        }
        catch (Exception ex)
        {
            StatusText = "MCP 加载失败：" + ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    public async Task SaveAsync(CancellationToken ct = default)
    {
        if (_mcp is null) return;
        if (string.IsNullOrWhiteSpace(Name))
        {
            StatusText = "请填写服务名称";
            return;
        }
        if (!IsJsonMode && !_configJsonEditedDirectly && !TryCommitForm())
        {
            return;
        }
        JsonElement config;
        try
        {
            using var document = JsonDocument.Parse(string.IsNullOrWhiteSpace(ConfigJson) ? "{}" : ConfigJson);
            config = document.RootElement.Clone();
        }
        catch (JsonException ex)
        {
            StatusText = "JSON 无效：" + ex.Message;
            return;
        }
        if (config.ValueKind != JsonValueKind.Object)
        {
            StatusText = "配置必须是 JSON 对象";
            return;
        }

        IsBusy = true;
        try
        {
            var result = await _mcp.SaveAsync(Name.Trim(), config,
                IsProjectScope ? _workspace?.Invoke() : null, _workspace?.Invoke(), ct);
            Apply(result);
            SelectedServer = Servers.FirstOrDefault(server =>
                string.Equals(server.Name, Name.Trim(), StringComparison.Ordinal));
            StatusText = "已保存 " + Name.Trim();
            IsEditorOpen = false;
        }
        catch (Exception ex)
        {
            StatusText = "MCP 保存失败：" + ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    public async Task DeleteAsync(McpServerRowViewModel? server, CancellationToken ct = default)
    {
        if (_mcp is null) return;
        server ??= SelectedServer;
        if (server is null) return;
        if (ConfirmAsync is { } confirm &&
            !await confirm("删除 MCP 服务", $"删除 MCP 服务「{server.Name}」？此操作无法撤销。").ConfigureAwait(true))
        {
            StatusText = "已取消删除 MCP 服务";
            return;
        }
        IsBusy = true;
        try
        {
            var result = await _mcp.DeleteAsync(server.Name, server.Scope == "project" ? server.ProjectPath : null,
                server.Source, _workspace?.Invoke(), ct);
            Apply(result);
            if (string.Equals(SelectedServer?.Name, server.Name, StringComparison.Ordinal))
            {
                SelectedServer = null;
            }
            StatusText = "已删除 " + server.Name;
        }
        catch (Exception ex)
        {
            StatusText = "MCP 删除失败：" + ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    public async Task ToggleAsync(McpServerRowViewModel? server, CancellationToken ct = default)
    {
        if (_mcp is null) return;
        server ??= SelectedServer;
        if (server is null) return;
        IsBusy = true;
        try
        {
            var result = await _mcp.SetEnabledAsync(server.Name, !server.Enabled,
                server.Scope == "project" ? server.ProjectPath : null, server.Source,
                _workspace?.Invoke(), ct);
            Apply(result);
            StatusText = $"{server.Name} → {(!server.Enabled ? "已启用" : "已停用")}";
        }
        catch (Exception ex)
        {
            StatusText = "MCP 切换失败：" + ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void Apply(McpListResult result)
    {
        Servers.Clear();
        foreach (var server in result.Servers) Servers.Add(new McpServerRowViewModel(server));
        OnPropertyChanged(nameof(InstalledCount));
        RebuildFilteredServers();
    }

    private void RebuildFilteredServers()
    {
        var query = SearchQuery?.Trim() ?? string.Empty;
        FilteredServers.Clear();
        foreach (var server in Servers)
        {
            if (string.IsNullOrEmpty(query)
                || server.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
                || server.TransportSummary.Contains(query, StringComparison.OrdinalIgnoreCase)
                || server.ScopeLabel.Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                FilteredServers.Add(server);
            }
        }
        OnPropertyChanged(nameof(FilteredCount));
    }

    partial void OnSelectedServerChanged(McpServerRowViewModel? value)
    {
        if (value is null) return;
        Name = value.Name;
        IsProjectScope = value.Scope == "project";
        var json = value.Config.ValueKind == JsonValueKind.Undefined
            ? "{}"
            : ZCodeJson.Serialize(value.Config);
        _syncingFormAndJson = true;
        try
        {
            ConfigJson = json;
        }
        finally
        {
            _syncingFormAndJson = false;
        }
        if (TryParseConfigObject(json, out var root, out _))
        {
            ApplyStructuredFromJson(root);
        }
        else
        {
            _preservedExtraFields = null;
            IsJsonMode = true;
        }
    }
}

/// <summary>One MCP server row (bindable toggle/delete buttons).</summary>
public sealed partial class McpServerRowViewModel : ObservableObject
{
    public McpServerRowViewModel(McpServerDto server)
    {
        Name = server.Name;
        Enabled = server.Enabled;
        Scope = server.Scope;
        Source = server.Source;
        Config = server.Config;
        ProjectPath = server.ProjectPath;
        FilePath = server.FilePath;
        ReadOnly = server.ReadOnly;
    }

    public string Name { get; }

    [ObservableProperty]
    public partial bool Enabled { get; set; }

    public string Scope { get; }

    public string Source { get; }

    public JsonElement Config { get; }

    public string? ProjectPath { get; }

    public string FilePath { get; }

    public bool ReadOnly { get; }

    public string ScopeLabel => Scope == "project" ? "项目" : "用户";

    public string StateLabel => Enabled ? "已启用" : "已停用";

    public string ConfigPreview => Config.ValueKind == JsonValueKind.Object
        ? string.Join(", ", Config.EnumerateObject().Select(property => property.Name))
        : "—";

    public bool IsStatusReady => Enabled;

    public string TransportSummary
    {
        get
        {
            if (Config.ValueKind != JsonValueKind.Object) return ScopeLabel;
            if (Config.TryGetProperty("url", out var urlProp) && urlProp.ValueKind == JsonValueKind.String)
            {
                var url = urlProp.GetString() ?? string.Empty;
                var type = Config.TryGetProperty("type", out var tProp) && tProp.ValueKind == JsonValueKind.String
                    ? tProp.GetString() ?? "http"
                    : "http";
                return $"{type} · {url}";
            }
            if (Config.TryGetProperty("command", out var cmdProp) && cmdProp.ValueKind == JsonValueKind.String)
            {
                var cmd = cmdProp.GetString() ?? string.Empty;
                var args = new List<string>();
                if (Config.TryGetProperty("args", out var argsProp) && argsProp.ValueKind == JsonValueKind.Array)
                {
                    foreach (var a in argsProp.EnumerateArray())
                    {
                        if (a.ValueKind == JsonValueKind.String)
                        {
                            var s = a.GetString();
                            if (!string.IsNullOrWhiteSpace(s)) args.Add(s);
                        }
                    }
                }
                return args.Count > 0 ? $"stdio · {cmd} {string.Join(' ', args)}" : $"stdio · {cmd}";
            }
            return $"{ScopeLabel} · {ConfigPreview}";
        }
    }

    partial void OnEnabledChanged(bool value)
    {
        OnPropertyChanged(nameof(StateLabel));
        OnPropertyChanged(nameof(IsStatusReady));
    }
}
