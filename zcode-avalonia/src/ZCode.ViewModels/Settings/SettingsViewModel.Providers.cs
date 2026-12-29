using System.Collections.ObjectModel;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ZCode.Domain.Json;
using ZCode.Domain.Models;
using ZCode.Domain.Rpc;
using ZCode.Services;
using ZCode.ViewModels.Shell;

namespace ZCode.ViewModels.Settings;

public sealed partial class SettingsViewModel : ObservableObject, IDisposable
{
    [RelayCommand]
    public async Task FetchProviderModelsAsync(CancellationToken ct = default)
    {
        IsFetchModelsPickerOpen = true;
        if (_settingsProvider is null)
        {
            ProviderModelListText = "本地服务未就绪（无法拉取模型列表）";
            return;
        }

        var providerId = SelectedManagedProvider?.ProviderId;
        var baseUrl = string.IsNullOrWhiteSpace(ProviderBaseUrl) ? null : ProviderBaseUrl.Trim();
        if (string.IsNullOrEmpty(providerId) && string.IsNullOrEmpty(baseUrl))
        {
            ProviderModelListText = "请选择 Provider，或填写 Base URL 后再拉取";
            return;
        }

        IsBusy = true;
        ProviderModelListText = "正在拉取模型列表…";
        try
        {
            var result = await _settingsProvider.ListModelsAsync(new ProviderListModelsParams
            {
                ProviderId = providerId,
                BaseUrl = providerId is null ? baseUrl : null,
                ApiKey = string.IsNullOrWhiteSpace(ProviderApiKey) ? null : ProviderApiKey,
                ApiType = string.IsNullOrWhiteSpace(ProviderApiType) ? "openai-chat-completions" : ProviderApiType,
            }, ct).ConfigureAwait(true);

            var selected = new HashSet<string>(ParseModelIds(ProviderModelId), StringComparer.OrdinalIgnoreCase);
            _syncingProviderModels = true;
            try
            {
                ProviderModels.Clear();
                SelectableProviderModels.Clear();
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var rawModel in result.Models)
                {
                    if (string.IsNullOrWhiteSpace(rawModel)) continue;
                    var model = rawModel.Trim();
                    if (!seen.Add(model)) continue;
                    ProviderModels.Add(model);
                    SelectableProviderModels.Add(new SelectableProviderModelViewModel(
                        model,
                        selected.Contains(model),
                        OnSelectableProviderModelToggled));
                }
            }
            finally
            {
                _syncingProviderModels = false;
            }
            RebuildFilteredProviderModels();
            NotifyProviderModelSelectionSummary();
            ProviderModelListText = ProviderModels.Count == 0
                ? $"未返回模型（{result.BaseUrl}）"
                : $"已拉取 {ProviderModels.Count} 个模型 · {result.BaseUrl}";
        }
        catch (Exception ex)
        {
            ProviderModelListText = "拉取模型列表失败：" + ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    public async Task LoadManagedProvidersAsync(CancellationToken ct = default)
    {
        if (_settingsProvider is null)
        {
            ProviderStatusText = "本地服务未就绪（Provider 管理不可用）";
            return;
        }
        try
        {
            var result = await _settingsProvider.ListProvidersAsync(ct: ct);
            ManagedProviders.Clear();
            foreach (var provider in result.Providers)
            {
                ManagedProviders.Add(new ProviderRowViewModel(provider));
            }
            ProviderStatusText = $"{ManagedProviders.Count} 个 Provider · revision {result.Revision}";
        }
        catch (Exception ex)
        {
            Error = ex.Message;
            ProviderStatusText = "读取 Provider 失败：" + ex.Message;
        }
    }

    partial void OnSelectedProviderModelChanged(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return;
        var model = value.Trim();
        var existing = ParseModelIds(ProviderModelId);
        if (existing.Any(m => string.Equals(m, model, StringComparison.OrdinalIgnoreCase))) return;
        existing.Add(model);
        ProviderModelId = string.Join(", ", existing);
    }

    partial void OnProviderStatusTextChanged(string value) =>
        OnPropertyChanged(nameof(HasProviderStatus));

    partial void OnSelectedProviderEnabledChanged(bool value)
    {
        if (_syncingSelectedProviderEnabled) return;
        var provider = SelectedManagedProvider;
        if (provider is null || _settingsProvider is null) return;
        if (provider.Enabled == value) return;
        _ = SetManagedProviderEnabledAsync(provider, value);
    }

    partial void OnProviderModelIdChanged(string value)
    {
        if (!_syncingProviderModels)
        {
            SyncProviderModelCheckboxesFromText();
            SyncProviderModelRowsFromText();
        }
        NotifyProviderModelSelectionSummary();
    }

    partial void OnProviderModelSearchQueryChanged(string value) => RebuildFilteredProviderModels();

    private void OnSelectableProviderModelToggled(SelectableProviderModelViewModel item, bool isSelected)
    {
        if (_syncingProviderModels) return;
        _syncingProviderModels = true;
        try
        {
            var existing = ParseModelIds(ProviderModelId);
            if (isSelected)
            {
                if (!existing.Any(m => string.Equals(m, item.ModelId, StringComparison.OrdinalIgnoreCase)))
                {
                    existing.Add(item.ModelId);
                }
            }
            else
            {
                existing.RemoveAll(m => string.Equals(m, item.ModelId, StringComparison.OrdinalIgnoreCase));
            }
            ProviderModelId = string.Join(", ", existing);
        }
        finally
        {
            _syncingProviderModels = false;
        }
        SyncProviderModelRowsFromText();
        NotifyProviderModelSelectionSummary();
    }

    private void SyncProviderModelRowsFromText()
    {
        var ids = ParseModelIds(ProviderModelId);
        var existingById = SelectedProviderModelRows
            .ToDictionary(r => r.ModelId, StringComparer.OrdinalIgnoreCase);
        var defaultCtx = ParseContextWindow();
        _syncingProviderModels = true;
        try
        {
            SelectedProviderModelRows.Clear();
            foreach (var id in ids)
            {
                if (existingById.TryGetValue(id, out var existing))
                {
                    SelectedProviderModelRows.Add(existing);
                }
                else
                {
                    SelectedProviderModelRows.Add(new ProviderModelRowViewModel(
                        id,
                        defaultCtx,
                        supportsVision: false,
                        isEnabled: true,
                        OnProviderModelRowEnabledToggled));
                }
            }
        }
        finally
        {
            _syncingProviderModels = false;
        }
        OnPropertyChanged(nameof(HasSelectedProviderModelRows));
    }

    private void SyncProviderModelTextFromRows()
    {
        _syncingProviderModels = true;
        try
        {
            ProviderModelId = string.Join(", ", SelectedProviderModelRows.Select(r => r.ModelId));
        }
        finally
        {
            _syncingProviderModels = false;
        }
        SyncProviderModelCheckboxesFromText();
        NotifyProviderModelSelectionSummary();
        OnPropertyChanged(nameof(HasSelectedProviderModelRows));
    }

    private void OnProviderModelRowEnabledToggled(ProviderModelRowViewModel row, bool isEnabled)
    {
        if (_syncingProviderModels) return;
        if (SelectedManagedProvider is not null && _settingsProvider is not null)
        {
            _ = PersistCurrentProviderModelsAsync();
        }
    }

    private static long? ParseContextWindowString(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var s = text.Trim().ToUpperInvariant();
        if (s.EndsWith('M') && double.TryParse(s[..^1], out var m) && m > 0)
            return (long)Math.Round(m * 1_000_000);
        if (s.EndsWith('K') && double.TryParse(s[..^1], out var k) && k > 0)
            return (long)Math.Round(k * 1_000);
        return long.TryParse(s, out var v) && v > 0 ? v : null;
    }

    private void SyncProviderModelCheckboxesFromText()
    {
        var selected = new HashSet<string>(ParseModelIds(ProviderModelId), StringComparer.OrdinalIgnoreCase);
        _syncingProviderModels = true;
        try
        {
            foreach (var item in SelectableProviderModels)
            {
                item.IsSelected = selected.Contains(item.ModelId);
            }
        }
        finally
        {
            _syncingProviderModels = false;
        }
    }

    private void RebuildFilteredProviderModels()
    {
        var query = ProviderModelSearchQuery?.Trim() ?? string.Empty;
        FilteredProviderModels.Clear();
        foreach (var item in SelectableProviderModels)
        {
            if (query.Length == 0 || item.ModelId.Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                FilteredProviderModels.Add(item);
            }
        }
    }

    private void NotifyProviderModelSelectionSummary()
    {
        OnPropertyChanged(nameof(HasSelectableProviderModels));
        OnPropertyChanged(nameof(ProviderModelSelectionSummary));
    }

    [RelayCommand]
    public void SelectAllFilteredProviderModels()
    {
        if (FilteredProviderModels.Count == 0) return;
        _syncingProviderModels = true;
        try
        {
            var existing = ParseModelIds(ProviderModelId);
            var seen = new HashSet<string>(existing, StringComparer.OrdinalIgnoreCase);
            foreach (var item in FilteredProviderModels)
            {
                item.IsSelected = true;
                if (seen.Add(item.ModelId))
                {
                    existing.Add(item.ModelId);
                }
            }
            ProviderModelId = string.Join(", ", existing);
        }
        finally
        {
            _syncingProviderModels = false;
        }
        SyncProviderModelRowsFromText();
        NotifyProviderModelSelectionSummary();
    }

    [RelayCommand]
    public void ClearSelectedProviderModels()
    {
        _syncingProviderModels = true;
        try
        {
            foreach (var item in SelectableProviderModels)
            {
                item.IsSelected = false;
            }
            ProviderModelId = string.Empty;
        }
        finally
        {
            _syncingProviderModels = false;
        }
        SyncProviderModelRowsFromText();
        NotifyProviderModelSelectionSummary();
    }

    private static List<string> ParseModelIds(string? raw)
    {
        var list = new List<string>();
        if (string.IsNullOrWhiteSpace(raw)) return list;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in raw.Split([',', '\n', '\r', ';'], StringSplitOptions.RemoveEmptyEntries))
        {
            var trimmed = part.Trim();
            if (trimmed.Length > 0 && seen.Add(trimmed)) list.Add(trimmed);
        }
        return list;
    }

    private long ParseContextWindow()
    {
        if (long.TryParse(ProviderContextWindow?.Trim(), out var value) && value > 0) return value;
        return 200_000;
    }

    /// <summary>Refresh the settings model catalog and notify MainViewModel immediately (P1-1).</summary>
    public async Task RefreshModelsAsync(CancellationToken ct = default)
    {
        try
        {
            var models = await _auth.ListModelsAsync(_sessionId(), ct);
            Models.Clear();
            foreach (var model in models) Models.Add(model);
        }
        catch
        {
            // Best effort; provider list status already reports errors.
        }
        ModelsChanged?.Invoke();
    }

    /// <summary>Reset the managed provider editor to create a brand-new provider (P1-1).</summary>
    [RelayCommand]
    public void NewManagedProvider()
    {
        SelectedManagedProvider = null;
        ProviderName = string.Empty;
        ProviderBaseUrl = string.Empty;
        ProviderApiKey = string.Empty;
        ProviderModelId = string.Empty;
        ProviderApiType = "openai-chat-completions";
        ProviderContextWindow = "200000";
        ProviderModels.Clear();
        SelectableProviderModels.Clear();
        FilteredProviderModels.Clear();
        SelectedProviderModelRows.Clear();
        IsAddModelPanelOpen = false;
        IsFetchModelsPickerOpen = false;
        NewModelId = string.Empty;
        NewModelContextWindow = "200000";
        NewModelSupportsVision = false;
        _syncingSelectedProviderEnabled = true;
        SelectedProviderEnabled = true;
        _syncingSelectedProviderEnabled = false;
        ProviderModelSearchQuery = string.Empty;
        SelectedProviderModel = null;
        OnPropertyChanged(nameof(HasSelectedProviderModelRows));
        NotifyProviderModelSelectionSummary();
        ProviderModelListText = "填写 Base URL 或选择已有 Provider 后拉取";
        ProviderStatusText = "新建 Provider：填写信息后点击保存";
    }

    [RelayCommand]
    public async Task SaveManagedProviderAsync(CancellationToken ct = default)
    {
        if (_settingsProvider is null)
        {
            ProviderStatusText = "本地服务未就绪（Provider 管理不可用）";
            return;
        }
        if (string.IsNullOrWhiteSpace(ProviderName))
        {
            ProviderStatusText = "Provider 名称不能为空";
            return;
        }

        Error = null;
        var contextWindow = ParseContextWindow();
        ProviderModelInput[] models;
        if (SelectedProviderModelRows.Count > 0)
        {
            models = SelectedProviderModelRows.Select(r => new ProviderModelInput
            {
                ModelId = r.ModelId,
                ContextWindow = r.ContextWindow ?? contextWindow,
                Enabled = r.IsEnabled,
            }).ToArray();
        }
        else
        {
            var modelIds = ParseModelIds(ProviderModelId);
            models = modelIds.Select(id => new ProviderModelInput
            {
                ModelId = id,
                ContextWindow = contextWindow,
                Enabled = true,
            }).ToArray();
        }
        var request = new ProviderSaveParams
        {
            ProviderId = SelectedManagedProvider?.ProviderId,
            ProviderName = ProviderName.Trim(),
            BaseUrl = ProviderBaseUrl.Trim(),
            ApiType = string.IsNullOrWhiteSpace(ProviderApiType) ? "openai-chat-completions" : ProviderApiType,
            ApiKey = string.IsNullOrWhiteSpace(ProviderApiKey) ? null : ProviderApiKey,
            // The inline toggle is authoritative for both new and existing providers, so saving the
            // form never silently re-enables (or disables) a provider the user just toggled.
            Enabled = SelectedProviderEnabled,
            Models = models,
        };
        try
        {
            var result = await _settingsProvider.SaveProviderAsync(request, ct);
            ProviderApiKey = string.Empty;
            await LoadManagedProvidersAsync(ct);
            await RefreshModelsAsync(ct);
            SelectedManagedProvider = ManagedProviders.FirstOrDefault(provider =>
                provider.ProviderId == result.Provider.ProviderId);
            if (Error is null)
            {
                ProviderStatusText = $"已保存 Provider：{result.Provider.ProviderName}";
            }
        }
        catch (Exception ex)
        {
            Error = ex.Message;
            ProviderStatusText = "保存 Provider 失败：" + ex.Message;
        }
    }

    [RelayCommand]
    public async Task DeleteManagedProviderAsync(ProviderRowViewModel? provider, CancellationToken ct = default)
    {
        provider ??= SelectedManagedProvider;
        if (_settingsProvider is null || provider is null) return;
        if (ConfirmAsync is { } confirm &&
            !await confirm("删除 Provider", $"删除 Provider「{provider.ProviderName}」及其本地 API Key？此操作无法撤销。")
                .ConfigureAwait(true))
        {
            ProviderStatusText = "已取消删除 Provider";
            return;
        }
        Error = null;
        try
        {
            await _settingsProvider.DeleteProviderAsync(provider.ProviderId, ct);
            if (SelectedManagedProvider?.ProviderId == provider.ProviderId) SelectedManagedProvider = null;
            await LoadManagedProvidersAsync(ct);
            await RefreshModelsAsync(ct);
            if (Error is null)
            {
                ProviderStatusText = $"已删除 Provider：{provider.ProviderName}";
            }
        }
        catch (Exception ex)
        {
            Error = ex.Message;
            ProviderStatusText = "删除 Provider 失败：" + ex.Message;
        }
    }

    [RelayCommand]
    public async Task ToggleManagedProviderAsync(ProviderRowViewModel? provider, CancellationToken ct = default)
    {
        provider ??= SelectedManagedProvider;
        if (_settingsProvider is null || provider is null) return;
        Error = null;
        try
        {
            var result = await _settingsProvider.SetProviderEnabledAsync(
                provider.ProviderId, !provider.Enabled, ct);
            provider.Apply(result.Provider);
            if (SelectedManagedProvider?.ProviderId == provider.ProviderId)
            {
                _syncingSelectedProviderEnabled = true;
                SelectedProviderEnabled = provider.Enabled;
                _syncingSelectedProviderEnabled = false;
            }
            await RefreshModelsAsync(ct);
            ProviderStatusText = $"{provider.ProviderName} 已{(provider.Enabled ? "启用" : "停用")}";
        }
        catch (Exception ex)
        {
            Error = ex.Message;
            ProviderStatusText = "启停 Provider 失败：" + ex.Message;
        }
    }

    [RelayCommand]
    public async Task TestManagedProviderAsync(ProviderRowViewModel? provider, CancellationToken ct = default)
    {
        provider ??= SelectedManagedProvider;
        if (_settingsProvider is null) return;
        if (provider is null)
        {
            // Unsaved custom provider: there is no id to test yet, so say so instead of no-oping.
            ProviderStatusText = "请先保存该自定义 Provider 后再测试连通性";
            return;
        }
        Error = null;
        const string noModelsMessage = "请先至少勾选或填写 1 个模型后再测试连通性";
        var modelId = provider.ModelIds.FirstOrDefault();
        if (string.IsNullOrWhiteSpace(modelId))
        {
            ProviderStatusText = noModelsMessage;
            return;
        }
        try
        {
            ProviderStatusText = $"正在测试 {provider.ProviderName}…";
            var result = await _settingsProvider.TestProviderConnectivityAsync(
                provider.ProviderId, modelId, ct: ct);
            if (result.Success)
            {
                ProviderStatusText = $"{provider.ProviderName} 连通性正常" + (result.Message is { Length: > 0 } message ? $"：{message}" : string.Empty);
            }
            else if (result.Message?.Contains("provider.no-models", StringComparison.OrdinalIgnoreCase) == true)
            {
                ProviderStatusText = noModelsMessage;
            }
            else
            {
                ProviderStatusText = $"{provider.ProviderName} 连通性失败：" + (result.Message ?? "未知错误");
            }
        }
        catch (Exception ex)
        {
            var friendly = ex.Message.Contains("provider.no-models", StringComparison.OrdinalIgnoreCase)
                ? noModelsMessage
                : ex.Message;
            Error = friendly;
            ProviderStatusText = friendly == noModelsMessage ? noModelsMessage : "连通性测试失败：" + friendly;
        }
    }

    [RelayCommand]
    public void ToggleApiKeyVisibility() => IsApiKeyVisible = !IsApiKeyVisible;

    [RelayCommand]
    public void ToggleFetchModelsPicker()
    {
        IsFetchModelsPickerOpen = !IsFetchModelsPickerOpen;
        if (IsFetchModelsPickerOpen && SelectableProviderModels.Count == 0 && _settingsProvider is not null)
        {
            _ = FetchProviderModelsAsync();
        }
    }

    [RelayCommand]
    public async Task ApplyFetchedModelsAsync(CancellationToken ct = default)
    {
        IsFetchModelsPickerOpen = false;
        SyncProviderModelRowsFromText();
        if (SelectedManagedProvider is not null && !string.IsNullOrWhiteSpace(ProviderName) && _settingsProvider is not null)
        {
            await SaveManagedProviderAsync(ct);
        }
    }

    [RelayCommand]
    public void ToggleAddModelPanel() => IsAddModelPanelOpen = !IsAddModelPanelOpen;

    [RelayCommand]
    public async Task ConfirmAddModelAsync(CancellationToken ct = default)
    {
        var id = NewModelId?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(id)) return;
        if (SelectedProviderModelRows.Any(r => string.Equals(r.ModelId, id, StringComparison.OrdinalIgnoreCase)))
        {
            ProviderStatusText = $"模型 {id} 已存在";
            return;
        }
        var ctx = ParseContextWindowString(NewModelContextWindow) ?? ParseContextWindow();
        SelectedProviderModelRows.Add(new ProviderModelRowViewModel(
            id, ctx, NewModelSupportsVision, isEnabled: true, OnProviderModelRowEnabledToggled));
        SyncProviderModelTextFromRows();
        NewModelId = string.Empty;
        NewModelSupportsVision = false;
        IsAddModelPanelOpen = false;
        if (SelectedManagedProvider is not null && !string.IsNullOrWhiteSpace(ProviderName) && _settingsProvider is not null)
        {
            await PersistCurrentProviderModelsAsync(ct);
        }
    }

    [RelayCommand]
    public async Task TestModelRowAsync(ProviderModelRowViewModel? row, CancellationToken ct = default)
    {
        var provider = SelectedManagedProvider;
        if (row is null || _settingsProvider is null || provider is null)
        {
            if (provider is null) ProviderStatusText = "请先保存供应商后再测试模型连通性";
            return;
        }
        row.IsTesting = true;
        try
        {
            ProviderStatusText = $"正在测试 {row.ModelId}…";
            var result = await _settingsProvider.TestProviderConnectivityAsync(
                provider.ProviderId, row.ModelId, ct: ct);
            ProviderStatusText = result.Success
                ? $"{row.ModelId} 连通性正常" + (result.Message is { Length: > 0 } msg ? $"：{msg}" : string.Empty)
                : $"{row.ModelId} 连通性失败：" + (result.Message ?? "未知错误");
        }
        catch (Exception ex)
        {
            ProviderStatusText = $"{row.ModelId} 连通性失败：" + ex.Message;
        }
        finally
        {
            row.IsTesting = false;
        }
    }

    [RelayCommand]
    public void BeginEditModelRow(ProviderModelRowViewModel? row)
    {
        if (row is null) return;
        row.EditModelId = row.ModelId;
        row.EditContextWindowText = row.ContextWindow?.ToString() ?? string.Empty;
        row.EditSupportsVision = row.SupportsVision;
        row.IsEditing = true;
    }

    [RelayCommand]
    public async Task SaveEditModelRowAsync(ProviderModelRowViewModel? row, CancellationToken ct = default)
    {
        if (row is null) return;
        var newId = row.EditModelId?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(newId)) return;
        row.ModelId = newId;
        row.ContextWindow = ParseContextWindowString(row.EditContextWindowText);
        row.SupportsVision = row.EditSupportsVision;
        row.IsEditing = false;
        SyncProviderModelTextFromRows();
        if (SelectedManagedProvider is not null && _settingsProvider is not null)
        {
            await PersistCurrentProviderModelsAsync(ct);
        }
    }

    [RelayCommand]
    public void CancelEditModelRow(ProviderModelRowViewModel? row)
    {
        if (row is null) return;
        row.IsEditing = false;
    }

    [RelayCommand]
    public async Task RemoveModelRowAsync(ProviderModelRowViewModel? row, CancellationToken ct = default)
    {
        if (row is null) return;
        if (ConfirmAsync is { } confirm &&
            !await confirm("移除模型", $"从当前 Provider 移除模型「{row.ModelId}」？保存后会同步到本地配置。")
                .ConfigureAwait(true))
        {
            ProviderStatusText = "已取消移除模型";
            return;
        }
        SelectedProviderModelRows.Remove(row);
        SyncProviderModelTextFromRows();
        if (SelectedManagedProvider is not null && _settingsProvider is not null)
        {
            await PersistCurrentProviderModelsAsync(ct);
        }
    }

    [RelayCommand]
    public async Task ToggleModelRowEnabledAsync(ProviderModelRowViewModel? row, CancellationToken ct = default)
    {
        if (row is null) return;
        row.SetEnabledSilently(!row.IsEnabled);
        if (SelectedManagedProvider is not null && _settingsProvider is not null)
        {
            await PersistCurrentProviderModelsAsync(ct);
        }
    }

    private async Task SetManagedProviderEnabledAsync(ProviderRowViewModel provider, bool enabled, CancellationToken ct = default)
    {
        if (_settingsProvider is null) return;
        Error = null;
        try
        {
            var result = await _settingsProvider.SetProviderEnabledAsync(provider.ProviderId, enabled, ct);
            provider.Apply(result.Provider);
            await RefreshModelsAsync(ct);
            ProviderStatusText = $"{provider.ProviderName} 已{(provider.Enabled ? "启用" : "停用")}";
        }
        catch (Exception ex)
        {
            Error = ex.Message;
            ProviderStatusText = "启停 Provider 失败：" + ex.Message;
            _syncingSelectedProviderEnabled = true;
            SelectedProviderEnabled = provider.Enabled;
            _syncingSelectedProviderEnabled = false;
        }
    }

    private async Task PersistCurrentProviderModelsAsync(CancellationToken ct = default)
    {
        var provider = SelectedManagedProvider;
        if (_settingsProvider is null || provider is null) return;
        var models = SelectedProviderModelRows.Select(r => new ProviderModelInput
        {
            ModelId = r.ModelId,
            ContextWindow = r.ContextWindow,
            Enabled = r.IsEnabled,
        }).ToArray();
        try
        {
            var result = await _settingsProvider.SaveProviderAsync(new ProviderSaveParams
            {
                ProviderId = provider.ProviderId,
                ProviderName = string.IsNullOrWhiteSpace(ProviderName) ? provider.ProviderName : ProviderName.Trim(),
                BaseUrl = string.IsNullOrWhiteSpace(ProviderBaseUrl) ? provider.BaseUrl : ProviderBaseUrl.Trim(),
                ApiType = string.IsNullOrWhiteSpace(ProviderApiType) ? provider.ApiType : ProviderApiType,
                Enabled = provider.Enabled,
                Models = models,
            }, ct);
            provider.Apply(result.Provider);
            await RefreshModelsAsync(ct);
            ProviderStatusText = $"已更新 {provider.ProviderName} 的模型列表";
        }
        catch (Exception ex)
        {
            ProviderStatusText = "更新模型列表失败：" + ex.Message;
        }
    }

    partial void OnSelectedManagedProviderChanged(ProviderRowViewModel? value)
    {
        if (value is null) return;
        _syncingSelectedProviderEnabled = true;
        _syncingProviderModels = true;
        try
        {
            ProviderName = value.ProviderName;
            ProviderBaseUrl = value.BaseUrl;
            ProviderApiKey = string.Empty;
            ProviderApiType = value.ApiType switch
            {
                "anthropic-messages" => "anthropic-messages",
                "openai-responses" => "openai-responses",
                _ => "openai-chat-completions",
            };
            SelectedProviderEnabled = value.Enabled;
            SelectedProviderModelRows.Clear();
            foreach (var model in value.Models)
            {
                SelectedProviderModelRows.Add(new ProviderModelRowViewModel(
                    model.ModelId,
                    model.ContextWindow > 0 ? model.ContextWindow : null,
                    supportsVision: false,
                    isEnabled: model.Enabled,
                    OnProviderModelRowEnabledToggled));
            }
            if (SelectedProviderModelRows.Count == 0)
            {
                foreach (var id in value.ModelIds)
                {
                    SelectedProviderModelRows.Add(new ProviderModelRowViewModel(
                        id,
                        value.DefaultContextWindow > 0 ? value.DefaultContextWindow : null,
                        supportsVision: false,
                        isEnabled: true,
                        OnProviderModelRowEnabledToggled));
                }
            }
            ProviderModelId = string.Join(", ", value.ModelIds);
            if (value.DefaultContextWindow > 0) ProviderContextWindow = value.DefaultContextWindow.ToString();
            IsAddModelPanelOpen = false;
            IsFetchModelsPickerOpen = false;
        }
        finally
        {
            _syncingProviderModels = false;
            _syncingSelectedProviderEnabled = false;
        }
        SyncProviderModelCheckboxesFromText();
        OnPropertyChanged(nameof(HasSelectedProviderModelRows));
        NotifyProviderModelSelectionSummary();
    }
}
