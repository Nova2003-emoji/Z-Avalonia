using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ZCode.Domain.Rpc;
using ZCode.Services;

namespace ZCode.ViewModels.Settings;

/// <summary>
/// Minimal skill manager: list user/workspace/plugin skills, read and edit the SKILL.md body,
/// toggle, save and delete. Plugin skills are read-only; hostd rejects any path outside the
/// managed roots, so this view model never sends a raw path.
/// </summary>
public sealed partial class SkillsViewModel : ObservableObject
{
    private readonly ISkillsService? _skills;
    private readonly Func<string?>? _workspace;

    public SkillsViewModel(ISkillsService? skills = null, Func<string?>? workspace = null)
    {
        _skills = skills;
        _workspace = workspace;
        StatusText = skills is null ? "本地服务未就绪（Skills 管理不可用）" : "Skills 未加载";
    }

    public ObservableCollection<SkillRowViewModel> Skills { get; } = [];

    /// <summary>
    /// Optional destructive-action confirmation taking <c>(title, message)</c>. The shell wires it
    /// to a modal window; tests and headless hosts leave it null so destructive calls stay direct.
    /// </summary>
    public Func<string, string, Task<bool>>? ConfirmAsync { get; set; }

    public ObservableCollection<SkillRowViewModel> FilteredSkills { get; } = [];

    [ObservableProperty]
    public partial string SearchQuery { get; set; } = string.Empty;

    partial void OnSearchQueryChanged(string value) => RebuildFilteredSkills();

    public bool IsAvailable => _skills is not null;

    [ObservableProperty]
    public partial SkillRowViewModel? SelectedSkill { get; set; }

    [ObservableProperty]
    public partial string Name { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string Description { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string Body { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsProjectScope { get; set; }

    [ObservableProperty]
    public partial string StatusText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsBusy { get; set; }

    public bool IsSelectedReadOnly => SelectedSkill?.ReadOnly == true;

    [RelayCommand]
    public async Task LoadAsync(CancellationToken ct = default)
    {
        if (_skills is null) return;
        IsBusy = true;
        try
        {
            var result = await _skills.ListAsync(_workspace?.Invoke(), ct);
            Apply(result);
            StatusText = $"{Skills.Count} 个技能";
        }
        catch (Exception ex)
        {
            StatusText = "Skills 加载失败：" + ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    public async Task ReadAsync(SkillRowViewModel? skill, CancellationToken ct = default)
    {
        if (_skills is null) return;
        skill ??= SelectedSkill;
        if (skill is null) return;
        IsBusy = true;
        try
        {
            var read = await _skills.ReadAsync(skill.Id, _workspace?.Invoke(), ct);
            Name = read.Name;
            Description = read.Description;
            Body = read.Content;
            StatusText = $"已读取 {read.Name}（{read.Scope}）";
        }
        catch (Exception ex)
        {
            StatusText = "读取技能失败：" + ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    public async Task SaveAsync(CancellationToken ct = default)
    {
        if (_skills is null) return;
        if (IsSelectedReadOnly)
        {
            StatusText = "插件技能为只读，不能修改";
            return;
        }
        if (string.IsNullOrWhiteSpace(Name))
        {
            StatusText = "请填写技能名称";
            return;
        }
        IsBusy = true;
        try
        {
            var result = await _skills.SaveAsync(new SkillSaveParams
            {
                SkillId = SelectedSkill?.ReadOnly == true ? null : SelectedSkill?.Id,
                Name = Name.Trim(),
                Description = Description,
                Body = Body,
                Scope = IsProjectScope ? "workspace" : "user",
                WorkspacePath = _workspace?.Invoke(),
            }, ct);
            Apply(result);
            SelectedSkill = Skills.FirstOrDefault(skill =>
                string.Equals(skill.Name, Name.Trim(), StringComparison.Ordinal));
            StatusText = "已保存 " + Name.Trim();
        }
        catch (Exception ex)
        {
            StatusText = "保存技能失败：" + ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    public async Task DeleteAsync(SkillRowViewModel? skill, CancellationToken ct = default)
    {
        if (_skills is null) return;
        skill ??= SelectedSkill;
        if (skill is null) return;
        if (skill.ReadOnly)
        {
            StatusText = "插件技能为只读，不能删除";
            return;
        }
        if (ConfirmAsync is { } confirm &&
            !await confirm("删除技能", $"删除技能「{skill.Name}」？此操作无法撤销。").ConfigureAwait(true))
        {
            StatusText = "已取消删除技能";
            return;
        }
        IsBusy = true;
        try
        {
            var result = await _skills.DeleteAsync(skill.Id, _workspace?.Invoke(), ct);
            Apply(result);
            if (SelectedSkill?.Id == skill.Id) SelectedSkill = null;
            StatusText = "已删除 " + skill.Name;
        }
        catch (Exception ex)
        {
            StatusText = "删除技能失败：" + ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    public async Task ToggleAsync(SkillRowViewModel? skill, CancellationToken ct = default)
    {
        if (_skills is null) return;
        skill ??= SelectedSkill;
        if (skill is null) return;
        IsBusy = true;
        try
        {
            var result = await _skills.SetEnabledAsync(skill.Id, !skill.Enabled, _workspace?.Invoke(), ct);
            Apply(result);
            StatusText = $"{skill.Name} → {(!skill.Enabled ? "已启用" : "已停用")}";
        }
        catch (Exception ex)
        {
            StatusText = "切换技能失败：" + ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void Apply(SkillsListResult result)
    {
        Skills.Clear();
        foreach (var skill in result.Skills) Skills.Add(new SkillRowViewModel(skill));
        RebuildFilteredSkills();
        OnPropertyChanged(nameof(IsSelectedReadOnly));
    }

    private void RebuildFilteredSkills()
    {
        FilteredSkills.Clear();
        var query = SearchQuery?.Trim() ?? string.Empty;
        foreach (var skill in Skills)
        {
            if (query.Length == 0 ||
                skill.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                skill.Description.Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                FilteredSkills.Add(skill);
            }
        }
    }

    partial void OnSelectedSkillChanged(SkillRowViewModel? value)
    {
        OnPropertyChanged(nameof(IsSelectedReadOnly));
        if (value is null) return;
        Name = value.Name;
        Description = value.Description;
        Body = value.Body;
        IsProjectScope = value.Scope == "workspace";
    }
}

/// <summary>One discovered skill row.</summary>
public sealed partial class SkillRowViewModel : ObservableObject
{
    public SkillRowViewModel(SkillDto skill)
    {
        Id = skill.Id;
        Name = skill.Name;
        Description = skill.Description;
        Path = skill.Path;
        Scope = skill.Scope;
        Enabled = skill.Enabled;
        ReadOnly = skill.ReadOnly;
        Body = skill.Body;
    }

    public string Id { get; }

    public string Name { get; }

    public string Description { get; }

    public string Path { get; }

    public string Scope { get; }

    [ObservableProperty]
    public partial bool Enabled { get; set; }

    public bool ReadOnly { get; }

    public string Body { get; }

    public string ScopeLabel => Scope switch
    {
        "workspace" => "项目",
        "plugin" => "插件（只读）",
        _ => "用户",
    };

    public string StateLabel => Enabled ? "已启用" : "已停用";

    partial void OnEnabledChanged(bool value) => OnPropertyChanged(nameof(StateLabel));
}
