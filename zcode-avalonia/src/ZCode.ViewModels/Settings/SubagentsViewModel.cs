using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ZCode.Domain.Models;
using ZCode.Domain.Rpc;
using ZCode.Services;

namespace ZCode.ViewModels.Settings;

/// <summary>
/// Minimal subagent manager. Built-in and plugin agents are read-only for content, but can be
/// enabled/disabled; built-ins also accept a model override. User/workspace agents are created
/// and edited through hostd's audited agent directories.
/// </summary>
public sealed partial class SubagentsViewModel : ObservableObject
{
    private readonly ISubagentsService? _subagents;
    private readonly Func<string?>? _workspace;

    public SubagentsViewModel(ISubagentsService? subagents = null, Func<string?>? workspace = null)
    {
        _subagents = subagents;
        _workspace = workspace;
        StatusText = subagents is null ? "本地服务未就绪（Subagents 管理不可用）" : "Subagents 未加载";
    }

    public ObservableCollection<SubagentRowViewModel> Agents { get; } = [];

    public bool IsAvailable => _subagents is not null;

    [ObservableProperty]
    public partial SubagentRowViewModel? SelectedAgent { get; set; }

    [ObservableProperty]
    public partial string Name { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string Description { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string SystemPrompt { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string ToolsText { get; set; } = "Read, Grep";

    [ObservableProperty]
    public partial bool IsProjectScope { get; set; }

    [ObservableProperty]
    public partial string BuiltInAgentName { get; set; } = "general-purpose";

    [ObservableProperty]
    public partial string BuiltInProviderId { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string BuiltInModelId { get; set; } = string.Empty;

    /// <summary>Friendly dropdown that fills <see cref="BuiltInProviderId"/>/<see cref="BuiltInModelId"/> in one click.</summary>
    public ObservableCollection<ModelChoiceOption> AvailableModelChoices { get; } = [ModelChoiceOption.Default];

    private ModelChoiceOption? _selectedBuiltInModelChoice = ModelChoiceOption.Default;
    private bool _syncingBuiltInModelChoice;

    public ModelChoiceOption? SelectedBuiltInModelChoice
    {
        get => _selectedBuiltInModelChoice;
        set
        {
            if (ReferenceEquals(_selectedBuiltInModelChoice, value)) return;
            _selectedBuiltInModelChoice = value;
            OnPropertyChanged();
            if (_syncingBuiltInModelChoice || value is null) return;
            _syncingBuiltInModelChoice = true;
            try
            {
                BuiltInProviderId = value.ProviderId;
                BuiltInModelId = value.ModelId;
            }
            finally
            {
                _syncingBuiltInModelChoice = false;
            }
        }
    }

    partial void OnBuiltInProviderIdChanged(string value) => SyncBuiltInModelChoiceFromIds();

    partial void OnBuiltInModelIdChanged(string value) => SyncBuiltInModelChoiceFromIds();

    /// <summary>Refresh the dropdown from the settings model catalog (called on every catalog refresh).</summary>
    public void SyncAvailableModels(IEnumerable<ModelDescriptor> models)
    {
        var current = _selectedBuiltInModelChoice;
        AvailableModelChoices.Clear();
        AvailableModelChoices.Add(ModelChoiceOption.Default);
        var seen = new HashSet<(string, string)>();
        foreach (var model in models)
        {
            if (string.IsNullOrWhiteSpace(model.ModelId)) continue;
            var providerId = model.ProviderId ?? string.Empty;
            if (!seen.Add((providerId, model.ModelId))) continue;
            AvailableModelChoices.Add(new ModelChoiceOption(
                model.HasProviderDisplayLabel ? $"{model.DisplayName} · {model.ProviderDisplayLabel}" : model.DisplayName,
                providerId,
                model.ModelId));
        }

        var match = FindChoice(BuiltInProviderId, BuiltInModelId) ?? FindChoice(current?.ProviderId, current?.ModelId);
        _selectedBuiltInModelChoice = match ?? ModelChoiceOption.Default;
        OnPropertyChanged(nameof(SelectedBuiltInModelChoice));
    }

    private void SyncBuiltInModelChoiceFromIds()
    {
        if (_syncingBuiltInModelChoice) return;
        _syncingBuiltInModelChoice = true;
        try
        {
            _selectedBuiltInModelChoice = FindChoice(BuiltInProviderId, BuiltInModelId) ?? ModelChoiceOption.Default;
            OnPropertyChanged(nameof(SelectedBuiltInModelChoice));
        }
        finally
        {
            _syncingBuiltInModelChoice = false;
        }
    }

    private ModelChoiceOption? FindChoice(string? providerId, string? modelId)
    {
        if (string.IsNullOrWhiteSpace(modelId)) return null;
        foreach (var choice in AvailableModelChoices)
        {
            if (!string.Equals(choice.ModelId, modelId, StringComparison.Ordinal)) continue;
            if (string.IsNullOrEmpty(providerId)
                || string.Equals(choice.ProviderId, providerId, StringComparison.Ordinal))
            {
                return choice;
            }
        }
        return null;
    }

    [ObservableProperty]
    public partial string StatusText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsBusy { get; set; }

    public bool IsSelectedEditable => SelectedAgent is { ReadOnly: false, Scope: not "built-in" and not "plugin" };

    [RelayCommand]
    public async Task LoadAsync(CancellationToken ct = default)
    {
        if (_subagents is null) return;
        IsBusy = true;
        try
        {
            var result = await _subagents.ListAsync(_workspace?.Invoke(), ct);
            Agents.Clear();
            foreach (var agent in result.Agents) Agents.Add(new SubagentRowViewModel(agent));
            StatusText = $"{Agents.Count} 个子代理";
        }
        catch (Exception ex)
        {
            StatusText = "Subagents 加载失败：" + ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    public async Task SaveAsync(CancellationToken ct = default)
    {
        if (_subagents is null) return;
        if (!IsSelectedEditable && SelectedAgent is not null)
        {
            StatusText = "内置/插件子代理为只读，不能编辑内容";
            return;
        }
        if (string.IsNullOrWhiteSpace(Name))
        {
            StatusText = "请填写子代理名称";
            return;
        }
        IsBusy = true;
        try
        {
            var editing = IsSelectedEditable ? SelectedAgent : null;
            var result = await _subagents.SaveAsync(new SubagentSaveParams
            {
                AgentId = editing?.Id,
                FilePath = editing?.Path,
                Scope = IsProjectScope ? "workspace" : "user",
                WorkspacePath = _workspace?.Invoke(),
                Config = new SubagentConfigDto
                {
                    Name = Name.Trim(),
                    Description = Description,
                    SystemPrompt = SystemPrompt,
                    Tools = ToolsText.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
                },
            }, ct);
            Agents.Clear();
            foreach (var agent in result.Agents) Agents.Add(new SubagentRowViewModel(agent));
            SelectedAgent = Agents.FirstOrDefault(agent =>
                string.Equals(agent.Name, Name.Trim(), StringComparison.Ordinal));
            StatusText = "已保存 " + Name.Trim();
        }
        catch (Exception ex)
        {
            StatusText = "保存子代理失败：" + ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    public async Task DeleteAsync(SubagentRowViewModel? agent, CancellationToken ct = default)
    {
        if (_subagents is null) return;
        agent ??= SelectedAgent;
        if (agent is null) return;
        if (agent.ReadOnly)
        {
            StatusText = "内置/插件子代理为只读，不能删除";
            return;
        }
        IsBusy = true;
        try
        {
            var result = await _subagents.DeleteAsync(agent.Path, agent.Id, _workspace?.Invoke(), ct);
            Agents.Clear();
            foreach (var row in result.Agents) Agents.Add(new SubagentRowViewModel(row));
            if (SelectedAgent?.Id == agent.Id) SelectedAgent = null;
            StatusText = "已删除 " + agent.Name;
        }
        catch (Exception ex)
        {
            StatusText = "删除子代理失败：" + ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    public async Task ToggleAsync(SubagentRowViewModel? agent, CancellationToken ct = default)
    {
        if (_subagents is null) return;
        agent ??= SelectedAgent;
        if (agent is null) return;
        IsBusy = true;
        try
        {
            var result = await _subagents.SetEnabledAsync(agent.Id, !agent.Enabled, _workspace?.Invoke(), ct);
            Agents.Clear();
            foreach (var row in result.Agents) Agents.Add(new SubagentRowViewModel(row));
            StatusText = $"{agent.Name} → {(!agent.Enabled ? "已启用" : "已停用")}";
        }
        catch (Exception ex)
        {
            StatusText = "切换子代理失败：" + ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    public async Task SetBuiltInModelOverrideAsync(CancellationToken ct = default)
    {
        if (_subagents is null) return;
        if (string.IsNullOrWhiteSpace(BuiltInProviderId) || string.IsNullOrWhiteSpace(BuiltInModelId))
        {
            StatusText = "请填写 providerId 与 modelId";
            return;
        }
        IsBusy = true;
        try
        {
            var selection = ZCode.Domain.Json.ZCodeJson.SerializeToElement(new SubagentModelSelectionDto
            {
                ProviderId = BuiltInProviderId.Trim(),
                ModelId = BuiltInModelId.Trim(),
            });
            var result = await _subagents.SetBuiltInModelOverrideAsync(new SubagentModelOverrideParams
            {
                AgentName = BuiltInAgentName,
                ModelSelection = selection,
                WorkspacePath = _workspace?.Invoke(),
            }, ct);
            Agents.Clear();
            foreach (var row in result.Agents) Agents.Add(new SubagentRowViewModel(row));
            StatusText = $"{BuiltInAgentName} 模型覆盖已保存";
        }
        catch (Exception ex)
        {
            StatusText = "保存模型覆盖失败：" + ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    partial void OnSelectedAgentChanged(SubagentRowViewModel? value)
    {
        OnPropertyChanged(nameof(IsSelectedEditable));
        if (value is null) return;
        Name = value.Name;
        Description = value.Description;
        SystemPrompt = value.SystemPrompt;
        ToolsText = string.Join(", ", value.Tools);
        IsProjectScope = value.Scope == "workspace";
    }
}

/// <summary>One subagent row.</summary>
public sealed partial class SubagentRowViewModel : ObservableObject
{
    public SubagentRowViewModel(SubagentDto agent)
    {
        Id = agent.Id;
        Name = agent.Name;
        Description = agent.Description;
        SystemPrompt = agent.SystemPrompt;
        Path = agent.Path;
        Scope = agent.Scope;
        Source = agent.Source;
        Enabled = agent.Enabled;
        ReadOnly = agent.ReadOnly;
        Tools = agent.Tools;
    }

    public string Id { get; }

    public string Name { get; }

    public string Description { get; }

    public string SystemPrompt { get; }

    public string Path { get; }

    public string Scope { get; }

    public string Source { get; }

    [ObservableProperty]
    public partial bool Enabled { get; set; }

    public bool ReadOnly { get; }

    public string[] Tools { get; }

    public string ScopeLabel => Scope switch
    {
        "workspace" => "项目",
        "built-in" => "内置（只读）",
        "plugin" => "插件（只读）",
        _ => "用户",
    };

    public string StateLabel => Enabled ? "已启用" : "已停用";

    public string ToolsLabel => Tools.Length == 0 ? "—" : string.Join(", ", Tools);

    partial void OnEnabledChanged(bool value) => OnPropertyChanged(nameof(StateLabel));
}
