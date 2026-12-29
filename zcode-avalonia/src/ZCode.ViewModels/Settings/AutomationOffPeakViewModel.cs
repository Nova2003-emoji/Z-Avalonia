using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ZCode.Domain.Models;
using ZCode.Domain.Rpc;
using ZCode.Services;

namespace ZCode.ViewModels.Settings;

/// <summary>
/// Automation + Off-Peak management (M6.1). hostd owns storage, scheduling and dispatch; this view
/// model exposes the minimal CRUD/lifecycle surface and never fabricates a remote ticket.
/// <para>
/// Off-peak support is reported honestly: <see cref="OffPeakSupportText"/> explains that ticket
/// issuance needs the Coding Plan service, while local rows can still be listed and edited.
/// </para>
/// </summary>
public sealed partial class AutomationOffPeakViewModel : ObservableObject
{
    private readonly IAutomationOffPeakService? _service;

    [ObservableProperty]
    public partial bool IsAvailable { get; set; }

    [ObservableProperty]
    public partial bool IsBusy { get; set; }

    [ObservableProperty]
    public partial bool IsEditorOpen { get; set; }

    [ObservableProperty]
    public partial bool IsEditingExisting { get; set; }

    [ObservableProperty]
    public partial bool IsRunsPanelOpen { get; set; }

    public int AutomationCount => Automations.Count;

    public int OffPeakCount => OffPeakTasks.Count;

    public bool HasAutomationRunLines => AutomationRunLines.Count > 0;

    public string EditorHeading => IsEditingExisting ? "编辑定时任务" : "新建定时任务";

    public string EditorSubmitLabel => IsEditingExisting ? "保存" : "创建";

    public string RunsPanelTitle => SelectedAutomation is { } row
        ? $"运行记录 · {row.Title}"
        : "运行记录";

    partial void OnIsEditingExistingChanged(bool value)
    {
        OnPropertyChanged(nameof(EditorHeading));
        OnPropertyChanged(nameof(EditorSubmitLabel));
    }

    [RelayCommand]
    public void OpenNewEditor()
    {
        SelectedAutomation = null;
        IsEditingExisting = false;
        Title = string.Empty;
        CronExpr = "0 9 * * *";
        Prompt = string.Empty;
        WorkspacePath = string.Empty;
        ProviderId = string.Empty;
        ModelId = string.Empty;
        SelectedModelChoice = ModelChoiceOption.Default;
        IsEditorOpen = true;
    }

    [RelayCommand]
    public void OpenEditEditor(AutomationRowViewModel? row)
    {
        if (row is null) return;
        SelectedAutomation = row;
        IsEditingExisting = true;
        Title = row.Title;
        CronExpr = row.CronExpr;
        Prompt = row.Prompt;
        WorkspacePath = row.WorkspacePath;
        ProviderId = row.Automation.ModelSelection?.ProviderId ?? string.Empty;
        ModelId = row.Automation.ModelSelection?.ModelId ?? string.Empty;
        IsEditorOpen = true;
    }

    [RelayCommand]
    public void CancelEditor()
    {
        IsEditorOpen = false;
        IsEditingExisting = false;
    }

    [RelayCommand]
    public async Task SubmitEditorAsync()
    {
        if (!IsEditingExisting || SelectedAutomation is not { } row)
        {
            await CreateAsync();
            return;
        }

        if (string.IsNullOrWhiteSpace(Title) || string.IsNullOrWhiteSpace(Prompt))
        {
            StatusText = "保存定时任务需要标题和提示词";
            return;
        }

        if (await SaveCoreAsync(row, Title.Trim(), Prompt.Trim(), CronExpr.Trim(), WorkspacePath.Trim()))
        {
            IsEditorOpen = false;
            IsEditingExisting = false;
        }
    }

    [RelayCommand]
    public async Task ShowRunsForRowAsync(AutomationRowViewModel? row)
    {
        if (row is null) return;
        if (IsRunsPanelOpen && ReferenceEquals(SelectedAutomation, row))
        {
            IsRunsPanelOpen = false;
            return;
        }

        SelectedAutomation = row;
        IsRunsPanelOpen = true;
        await LoadRunsAsync();
    }

    [RelayCommand]
    public void CloseRunsPanel() => IsRunsPanelOpen = false;

    [RelayCommand]
    public async Task RunAutomationRowAsync(AutomationRowViewModel? row)
    {
        if (row is null) return;
        SelectedAutomation = row;
        await RunNowAsync();
    }

    [RelayCommand]
    public async Task ToggleAutomationRowAsync(AutomationRowViewModel? row)
    {
        if (row is null) return;
        SelectedAutomation = row;
        await ToggleAsync();
    }

    [RelayCommand]
    public async Task DeleteAutomationRowAsync(AutomationRowViewModel? row)
    {
        if (row is null) return;
        SelectedAutomation = row;
        await DeleteAsync();
    }

    [ObservableProperty]
    public partial string StatusText { get; set; } = "自动化未加载";

    [ObservableProperty]
    public partial string OffPeakSupportText { get; set; } = "Off-Peak：本地服务未就绪";

    [ObservableProperty]
    public partial string Title { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string CronExpr { get; set; } = "0 9 * * *";

    [ObservableProperty]
    public partial string Prompt { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string WorkspacePath { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string Mode { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string ProviderId { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string ModelId { get; set; } = string.Empty;

    /// <summary>Friendly model dropdown synced from the settings catalog; the first entry follows the workspace.</summary>
    public ObservableCollection<ModelChoiceOption> AvailableModelChoices { get; } = [ModelChoiceOption.Default];

    private ModelChoiceOption? _selectedModelChoice = ModelChoiceOption.Default;
    private bool _syncingModelChoice;

    public ModelChoiceOption? SelectedModelChoice
    {
        get => _selectedModelChoice;
        set
        {
            if (ReferenceEquals(_selectedModelChoice, value)) return;
            _selectedModelChoice = value;
            OnPropertyChanged();
            if (_syncingModelChoice || value is null) return;
            _syncingModelChoice = true;
            try
            {
                ProviderId = value.ProviderId;
                ModelId = value.ModelId;
            }
            finally
            {
                _syncingModelChoice = false;
            }
        }
    }

    partial void OnProviderIdChanged(string value) => SyncModelChoiceFromIds();

    partial void OnModelIdChanged(string value) => SyncModelChoiceFromIds();

    /// <summary>Refresh the dropdown from the settings model catalog (called on every catalog refresh).</summary>
    public void SyncAvailableModels(IEnumerable<ModelDescriptor> models)
    {
        var current = _selectedModelChoice;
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

        var match = FindChoice(ProviderId, ModelId) ?? FindChoice(current?.ProviderId, current?.ModelId);
        _selectedModelChoice = match ?? ModelChoiceOption.Default;
        OnPropertyChanged(nameof(SelectedModelChoice));
    }

    private void SyncModelChoiceFromIds()
    {
        if (_syncingModelChoice) return;
        _syncingModelChoice = true;
        try
        {
            _selectedModelChoice = FindChoice(ProviderId, ModelId) ?? ModelChoiceOption.Default;
            OnPropertyChanged(nameof(SelectedModelChoice));
        }
        finally
        {
            _syncingModelChoice = false;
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
    public partial AutomationRowViewModel? SelectedAutomation { get; set; }

    [ObservableProperty]
    public partial OffPeakRowViewModel? SelectedOffPeak { get; set; }

    [ObservableProperty]
    public partial string OffPeakTitle { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string OffPeakProviderId { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string OffPeakModelId { get; set; } = string.Empty;

    public AutomationOffPeakViewModel(IAutomationOffPeakService? service = null)
    {
        _service = service;
        IsAvailable = service is not null;
        StatusText = service is null ? "本地服务未就绪（自动化不可用）" : "自动化未加载";
        // Keep the count labels truthful after every insert/remove, wherever it happens.
        Automations.CollectionChanged += (_, _) => OnPropertyChanged(nameof(AutomationCount));
        OffPeakTasks.CollectionChanged += (_, _) => OnPropertyChanged(nameof(OffPeakCount));
        AutomationRunLines.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasAutomationRunLines));
    }

    /// <summary>
    /// Optional destructive-action confirmation taking <c>(title, message)</c>. The shell wires it
    /// to a modal window; tests and headless hosts leave it null so destructive calls stay direct.
    /// </summary>
    public Func<string, string, Task<bool>>? ConfirmAsync { get; set; }

    public ObservableCollection<AutomationRowViewModel> Automations { get; } = [];

    public ObservableCollection<OffPeakRowViewModel> OffPeakTasks { get; } = [];

    public ObservableCollection<string> AutomationRunLines { get; } = [];

    [RelayCommand]
    public async Task LoadAsync()
    {
        if (_service is null || IsBusy) return;
        IsBusy = true;
        StatusText = "正在读取定时任务…";
        try
        {
            var listed = await _service.ListAutomationsAsync();
            Automations.Clear();
            foreach (var automation in listed.Automations)
            {
                Automations.Add(new AutomationRowViewModel(automation));
            }

            await LoadOffPeakCoreAsync();
            OnPropertyChanged(nameof(AutomationCount));
            OnPropertyChanged(nameof(OffPeakCount));
            StatusText = $"定时任务 {Automations.Count} 个 · Off-Peak {OffPeakTasks.Count} 个";
        }
        catch (Exception ex)
        {
            StatusText = "自动化读取失败：" + ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>Create the automation described by the editor fields.</summary>
    [RelayCommand]
    public async Task CreateAsync()
    {
        if (_service is null || IsBusy) return;
        if (string.IsNullOrWhiteSpace(Title) || string.IsNullOrWhiteSpace(Prompt))
        {
            StatusText = "新建定时任务需要标题和提示词";
            return;
        }

        IsBusy = true;
        try
        {
            var created = await _service.CreateAutomationAsync(new AutomationSaveParams
            {
                Title = Title.Trim(),
                Prompt = Prompt.Trim(),
                CronExpr = string.IsNullOrWhiteSpace(CronExpr) ? null : CronExpr.Trim(),
                WorkspacePath = string.IsNullOrWhiteSpace(WorkspacePath) ? null : WorkspacePath.Trim(),
                Mode = string.IsNullOrWhiteSpace(Mode) ? null : Mode.Trim(),
                ModelSelection = BuildSelection(ProviderId, ModelId),
            });
            Automations.Insert(0, new AutomationRowViewModel(created));
            SelectedAutomation = Automations[0];
            StatusText = $"已创建 {created.Title}（下次 {AutomationRowViewModel.FormatTime(created.NextRunAt)}）";
            IsEditorOpen = false;
        }
        catch (Exception ex)
        {
            StatusText = "创建失败：" + ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>Persist title/prompt/cron edits on the selected automation.</summary>
    [RelayCommand]
    public async Task SaveAsync()
    {
        if (SelectedAutomation is not { } row) return;
        await SaveCoreAsync(
            row,
            string.IsNullOrWhiteSpace(row.Title) ? row.Automation.Title : row.Title.Trim(),
            string.IsNullOrWhiteSpace(row.Prompt) ? row.Automation.Prompt : row.Prompt.Trim(),
            row.CronExpr?.Trim() ?? string.Empty,
            row.WorkspacePath?.Trim() ?? string.Empty);
    }

    private async Task<bool> SaveCoreAsync(
        AutomationRowViewModel row,
        string title,
        string prompt,
        string cronExpr,
        string workspacePath)
    {
        if (_service is null || IsBusy) return false;
        IsBusy = true;
        try
        {
            var updated = await _service.UpdateAutomationAsync(new AutomationSaveParams
            {
                AutomationId = row.Automation.AutomationId,
                Title = title,
                Prompt = prompt,
                CronExpr = string.IsNullOrWhiteSpace(cronExpr) ? null : cronExpr,
                WorkspacePath = string.IsNullOrWhiteSpace(workspacePath) ? null : workspacePath,
                ModelSelection = BuildSelection(ProviderId, ModelId),
            });
            row.Apply(updated);
            StatusText = $"已保存 {updated.Title}";
            return true;
        }
        catch (Exception ex)
        {
            StatusText = "保存失败：" + ex.Message;
            return false;
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    public Task ToggleAsync() => SetEnabledAsync(SelectedAutomation is { Enabled: true } ? "pause" : "resume");

    [RelayCommand]
    public Task PauseAsync() => SetEnabledAsync("pause");

    [RelayCommand]
    public Task ResumeAsync() => SetEnabledAsync("resume");

    private async Task SetEnabledAsync(string action)
    {
        if (_service is null || IsBusy || SelectedAutomation is not { } row) return;
        IsBusy = true;
        try
        {
            var updated = action == "pause"
                ? await _service.PauseAutomationAsync(row.Automation.AutomationId)
                : await _service.ResumeAutomationAsync(row.Automation.AutomationId);
            row.Apply(updated);
            StatusText = action == "pause" ? "已暂停" : "已恢复";
        }
        catch (Exception ex)
        {
            StatusText = "状态切换失败：" + ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>Manual trigger: hostd claims the run and dispatches it in the background.</summary>
    [RelayCommand]
    public async Task RunNowAsync()
    {
        if (_service is null || IsBusy || SelectedAutomation is not { } row) return;
        IsBusy = true;
        try
        {
            var result = await _service
                .RunAutomationNowAsync(row.Automation.AutomationId);
            StatusText = result.Status == "queued"
                ? $"已排队运行 · {result.RunId}"
                : "已有运行中的回合，未重复触发";
            await RefreshRunsCoreAsync(row);
        }
        catch (Exception ex)
        {
            StatusText = "立即运行失败：" + ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    public async Task LoadRunsAsync()
    {
        if (_service is null || SelectedAutomation is not { } row) return;
        await RefreshRunsCoreAsync(row);
    }

    private async Task RefreshRunsCoreAsync(AutomationRowViewModel row)
    {
        if (_service is null) return;
        try
        {
            var runs = await _service
                .ListAutomationRunsAsync(row.Automation.AutomationId);
            AutomationRunLines.Clear();
            foreach (var run in runs.Runs)
            {
                AutomationRunLines.Add(FormatRunLine(run));
            }
        }
        catch (Exception ex)
        {
            StatusText = "运行历史读取失败：" + ex.Message;
        }
    }

    /// <summary>One localized run-history line, e.g. <c>01-02 09:30 · 定时触发 · 成功 · 已关联会话</c>.</summary>
    public static string FormatRunLine(AutomationRunDto run)
    {
        var time = AutomationRowViewModel.FormatTime(run.CreatedAt);
        var trigger = LocalizeTrigger(run.Trigger);
        var dispatch = LocalizeStatus(run.DispatchStatus);
        var outcome = LocalizeStatus(run.Outcome);

        // Never print "成功/成功" or "成功/—": collapse a duplicate or empty outcome into one status.
        var status = string.IsNullOrEmpty(outcome) || string.Equals(outcome, dispatch, StringComparison.Ordinal)
            ? dispatch
            : $"{dispatch}/{outcome}";

        var parts = new List<string>(4) { time, trigger, status };
        // Internal sess_* ids are debug data: only say the run is linked to a session.
        if (!string.IsNullOrWhiteSpace(run.SessionId)) parts.Add("已关联会话");
        if (!string.IsNullOrWhiteSpace(run.Error)) parts.Add(run.Error.Trim());
        return string.Join(" · ", parts);
    }

    private static string LocalizeTrigger(string? trigger)
    {
        var trimmed = trigger?.Trim() ?? string.Empty;
        return trimmed.ToLowerInvariant() switch
        {
            "schedule" or "cron" => "定时触发",
            "manual" => "手动触发",
            _ => trimmed,
        };
    }

    private static string LocalizeStatus(string? status)
    {
        var trimmed = status?.Trim() ?? string.Empty;
        return trimmed.ToLowerInvariant() switch
        {
            "queued" => "排队中",
            "running" or "in_progress" => "运行中",
            "dispatched" => "已派发",
            "succeeded" or "completed" => "成功",
            "failed" => "失败",
            "dispatch_failed" => "派发失败",
            "paused" => "已暂停",
            "skipped" => "已跳过",
            "cancelled" or "canceled" => "已取消",
            _ => trimmed,
        };
    }

    [RelayCommand]
    public async Task DeleteAsync()
    {
        if (_service is null || IsBusy || SelectedAutomation is not { } row) return;
        if (ConfirmAsync is { } confirm &&
            !await confirm("删除定时任务", $"删除定时任务「{row.Title}」及其运行历史？此操作无法撤销。")
                .ConfigureAwait(true))
        {
            StatusText = "已取消删除定时任务";
            return;
        }
        IsBusy = true;
        try
        {
            var id = row.Automation.AutomationId;
            if (await _service.DeleteAutomationAsync(id))
            {
                Automations.Remove(row);
                SelectedAutomation = Automations.FirstOrDefault();
                AutomationRunLines.Clear();
                StatusText = "已删除定时任务";
            }
            else
            {
                StatusText = "定时任务已不存在";
            }
        }
        catch (Exception ex)
        {
            StatusText = "删除失败：" + ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    // ── Off-peak ────────────────────────────────────────────────────────────────────────────

    [RelayCommand]
    public async Task RefreshOffPeakAsync()
    {
        if (_service is null || IsBusy) return;
        IsBusy = true;
        try
        {
            await LoadOffPeakCoreAsync();
            StatusText = $"Off-Peak {OffPeakTasks.Count} 个";
        }
        catch (Exception ex)
        {
            StatusText = "Off-Peak 读取失败：" + ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task LoadOffPeakCoreAsync()
    {
        if (_service is null) return;
        var listed = await _service.ListOffPeakAsync();
        OffPeakTasks.Clear();
        foreach (var task in listed.Tasks)
        {
            OffPeakTasks.Add(new OffPeakRowViewModel(task));
        }

        var support = listed.Support;
        OffPeakSupportText = support.Supported
            ? "Off-Peak：远程取号可用"
            : "Off-Peak：远程 Coding Plan 取号不可用（本机仅本地管理：" +
              string.Join('/', support.LocalCapabilities) + "）";
    }

    [RelayCommand]
    public async Task SaveOffPeakAsync()
    {
        if (_service is null || IsBusy || SelectedOffPeak is not { } row) return;
        IsBusy = true;
        try
        {
            var selection = BuildSelection(OffPeakProviderId, OffPeakModelId)
                ?? row.Task.ModelSelection;
            var updated = await _service.UpdateOffPeakAsync(new OffPeakUpdateParams
            {
                OffPeakTaskId = row.Task.OffPeakTaskId,
                Title = string.IsNullOrWhiteSpace(OffPeakTitle) ? row.Task.Title : OffPeakTitle.Trim(),
                ModelSelection = selection,
            });
            row.Apply(updated);
            StatusText = $"已保存 Off-Peak 任务 {updated.Title}";
        }
        catch (Exception ex)
        {
            StatusText = "Off-Peak 保存失败：" + ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    public Task PauseOffPeakAsync() => SetOffPeakStateAsync(pause: true);

    [RelayCommand]
    public Task ResumeOffPeakAsync() => SetOffPeakStateAsync(pause: false);

    private async Task SetOffPeakStateAsync(bool pause)
    {
        if (_service is null || IsBusy || SelectedOffPeak is not { } row) return;
        IsBusy = true;
        try
        {
            var id = row.Task.OffPeakTaskId;
            var updated = pause
                ? await _service.PauseOffPeakAsync(id)
                : await _service.ResumeOffPeakAsync(id);
            row.Apply(updated);
            StatusText = pause ? "Off-Peak 已暂停" : "Off-Peak 已恢复排队";
        }
        catch (Exception ex)
        {
            StatusText = "Off-Peak 状态切换失败：" + ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    public async Task DeleteOffPeakAsync()
    {
        if (_service is null || IsBusy || SelectedOffPeak is not { } row) return;
        if (ConfirmAsync is { } confirm &&
            !await confirm("删除 Off-Peak 任务", $"删除 Off-Peak 任务「{row.Task.Title}」？此操作无法撤销。")
                .ConfigureAwait(true))
        {
            StatusText = "已取消删除 Off-Peak 任务";
            return;
        }
        IsBusy = true;
        try
        {
            if (await _service.DeleteOffPeakAsync(row.Task.OffPeakTaskId))
            {
                OffPeakTasks.Remove(row);
                SelectedOffPeak = OffPeakTasks.FirstOrDefault();
                StatusText = "已删除 Off-Peak 任务";
            }
            else
            {
                StatusText = "Off-Peak 任务已不存在";
            }
        }
        catch (Exception ex)
        {
            StatusText = "Off-Peak 删除失败：" + ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    partial void OnSelectedAutomationChanged(AutomationRowViewModel? value)
    {
        AutomationRunLines.Clear();
        OnPropertyChanged(nameof(RunsPanelTitle));
        if (IsEditingExisting)
        {
            IsEditorOpen = false;
            IsEditingExisting = false;
        }
        if (value is null)
        {
            IsRunsPanelOpen = false;
            return;
        }
        StatusText = value.SummaryText;
    }

    partial void OnSelectedOffPeakChanged(OffPeakRowViewModel? value)
    {
        if (value is null) return;
        OffPeakTitle = value.Task.Title;
        OffPeakProviderId = value.Task.ModelSelection?.ProviderId ?? string.Empty;
        OffPeakModelId = value.Task.ModelSelection?.ModelId ?? string.Empty;
    }

    /// <summary>Sync the model dropdown from Off-Peak rows edited elsewhere (same catalog on both).</summary>
    internal void SyncOffPeakModelChoice()
    {
        _syncingModelChoice = true;
        try
        {
            _selectedModelChoice = FindChoice(OffPeakProviderId, OffPeakModelId) ?? ModelChoiceOption.Default;
            OnPropertyChanged(nameof(SelectedModelChoice));
        }
        finally
        {
            _syncingModelChoice = false;
        }
    }

    private static ModelSelectionDto? BuildSelection(string providerId, string modelId)
    {
        if (string.IsNullOrWhiteSpace(providerId) || string.IsNullOrWhiteSpace(modelId)) return null;
        return new ModelSelectionDto
        {
            ProviderId = providerId.Trim(),
            ModelId = modelId.Trim(),
        };
    }
}

/// <summary>List row for one automation.</summary>
public sealed partial class AutomationRowViewModel : ObservableObject
{
    public AutomationRowViewModel(AutomationDto automation)
    {
        Automation = automation;
        Title = automation.Title;
        CronExpr = automation.CronExpr;
        Prompt = automation.Prompt;
        WorkspacePath = automation.WorkspacePath;
    }

    public AutomationDto Automation { get; private set; }

    public string AutomationId => Automation.AutomationId;

    public bool Enabled => Automation.Enabled;

    [ObservableProperty]
    public partial string Title { get; set; }

    [ObservableProperty]
    public partial string CronExpr { get; set; }

    [ObservableProperty]
    public partial string Prompt { get; set; }

    [ObservableProperty]
    public partial string WorkspacePath { get; set; }

    public string SummaryText =>
        $"{Automation.Title} · {Automation.LifecycleStatus} · {Automation.CronExpr} · " +
        $"下次 {FormatTime(Automation.NextRunAt)} · 已运行 {Automation.RunCount} 次";

    public string StatusText => Automation.Enabled ? "启用" : "暂停";

    /// <summary>State-specific toggle button copy (never the ambiguous "暂停/恢复").</summary>
    public string ToggleActionLabel => Automation.Enabled ? "暂停" : "恢复";

    public void Apply(AutomationDto automation)
    {
        Automation = automation;
        Title = automation.Title;
        CronExpr = automation.CronExpr;
        Prompt = automation.Prompt;
        WorkspacePath = automation.WorkspacePath;
        OnPropertyChanged(nameof(Enabled));
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(ToggleActionLabel));
        OnPropertyChanged(nameof(SummaryText));
    }

    public static string FormatTime(long? epochMs) => epochMs is { } value and > 0
        ? DateTimeOffset.FromUnixTimeMilliseconds(value).ToLocalTime().ToString("MM-dd HH:mm")
        : "—";
}

/// <summary>List row for one off-peak task.</summary>
public sealed partial class OffPeakRowViewModel : ObservableObject
{
    public OffPeakRowViewModel(OffPeakTaskDto task) => Task = task;

    public OffPeakTaskDto Task { get; private set; }

    public string OffPeakTaskId => Task.OffPeakTaskId;

    public string Status => Task.Status;

    public string SummaryText =>
        $"{Task.Title} · {Task.Status} · {Task.ModelSelection?.ModelId ?? "无模型"} · " +
        $"{Task.SessionTitle ?? Task.SessionId ?? "未绑定会话"} · {Task.FailureReason ?? "—"}";

    public void Apply(OffPeakTaskDto task)
    {
        Task = task;
        OnPropertyChanged(nameof(Status));
        OnPropertyChanged(nameof(SummaryText));
    }
}
