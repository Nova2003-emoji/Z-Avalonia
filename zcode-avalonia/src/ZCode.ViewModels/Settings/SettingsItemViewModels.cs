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

public sealed record AuthProviderViewModel(string Id, string DisplayName, bool Enabled)
{
    public string Label => string.IsNullOrEmpty(DisplayName) ? Id : DisplayName;
}

/// <summary>One searchable settings topic in the M7.1 three-group settings window.</summary>
public sealed class SettingsTopicViewModel
{
    public SettingsTopicViewModel(string title, string group, string keywords, string icon,
        IRelayCommand openCommand)
    {
        Title = title;
        Group = group;
        Keywords = keywords;
        Icon = icon;
        OpenCommand = openCommand;
    }

    public string Title { get; }

    public string Group { get; }

    public string Keywords { get; }

    public string Icon { get; }

    public IRelayCommand OpenCommand { get; }

    internal bool Matches(string query)
    {
        var haystack = (Title + " " + Group + " " + Keywords).ToLowerInvariant();
        foreach (var token in query.ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (!haystack.Contains(token, StringComparison.Ordinal)) return false;
        }

        return true;
    }
}

/// <summary>One row in the personal-provider manager (bound to toggle/test/delete buttons).</summary>
public sealed partial class ProviderRowViewModel : ObservableObject
{
    public ProviderRowViewModel(ProviderDto provider)
    {
        ProviderId = provider.ProviderId;
        ProviderName = provider.ProviderName;
        Enabled = provider.Enabled;
        BaseUrl = provider.BaseUrl;
        ApiType = string.IsNullOrWhiteSpace(provider.ApiType) ? "openai-chat-completions" : provider.ApiType;
        HasApiKey = provider.HasApiKey;
        Models = provider.Models;
        ModelIds = provider.Models.Select(model => model.ModelId).ToArray();
        DefaultContextWindow = provider.Models.FirstOrDefault(m => m.ContextWindow > 0)?.ContextWindow ?? 200_000;
        ModelsLabel = ModelIds.Length == 0 ? "无模型" : string.Join(", ", ModelIds);
    }

    public string ProviderId { get; }

    [ObservableProperty]
    public partial string ProviderName { get; set; }

    [ObservableProperty]
    public partial bool Enabled { get; set; }

    [ObservableProperty]
    public partial string BaseUrl { get; set; }

    [ObservableProperty]
    public partial bool HasApiKey { get; set; }

    public string ApiType { get; private set; }

    public long DefaultContextWindow { get; private set; }

    public ProviderModelDto[] Models { get; private set; }

    public string[] ModelIds { get; private set; }

    public string ModelsLabel { get; private set; }

    public string ModelCountLabel => ModelIds.Length == 0 ? "无模型" : $"{ModelIds.Length} 个模型";

    public bool IsStatusReady => Enabled && HasApiKey;

    public bool IsStatusWarning => Enabled && !HasApiKey;

    public bool IsStatusDisabled => !Enabled;

    public string StateLabel => Enabled ? "已启用" : "已停用";

    public string KeyLabel => HasApiKey ? "已配置密钥" : "无密钥";

    partial void OnEnabledChanged(bool value)
    {
        OnPropertyChanged(nameof(StateLabel));
        OnPropertyChanged(nameof(IsStatusReady));
        OnPropertyChanged(nameof(IsStatusWarning));
        OnPropertyChanged(nameof(IsStatusDisabled));
    }

    partial void OnHasApiKeyChanged(bool value)
    {
        OnPropertyChanged(nameof(KeyLabel));
        OnPropertyChanged(nameof(IsStatusReady));
        OnPropertyChanged(nameof(IsStatusWarning));
        OnPropertyChanged(nameof(IsStatusDisabled));
    }

    public void Apply(ProviderDto provider)
    {
        ProviderName = provider.ProviderName;
        Enabled = provider.Enabled;
        BaseUrl = provider.BaseUrl;
        ApiType = string.IsNullOrWhiteSpace(provider.ApiType) ? "openai-chat-completions" : provider.ApiType;
        HasApiKey = provider.HasApiKey;
        Models = provider.Models;
        ModelIds = provider.Models.Select(model => model.ModelId).ToArray();
        DefaultContextWindow = provider.Models.FirstOrDefault(m => m.ContextWindow > 0)?.ContextWindow ?? 200_000;
        ModelsLabel = provider.Models.Length == 0
            ? "无模型"
            : string.Join(", ", provider.Models.Select(model => model.ModelId));
        OnPropertyChanged(nameof(StateLabel));
        OnPropertyChanged(nameof(KeyLabel));
        OnPropertyChanged(nameof(ModelsLabel));
        OnPropertyChanged(nameof(ModelCountLabel));
        OnPropertyChanged(nameof(IsStatusReady));
        OnPropertyChanged(nameof(IsStatusWarning));
        OnPropertyChanged(nameof(IsStatusDisabled));
    }

    public override string ToString() => $"{ProviderName} ({StateLabel})";
}

/// <summary>Localized display option bound to raw persisted/RPC values.</summary>
public sealed record LocalizedOption(string Value, string Label)
{
    public override string ToString() => Label;
}

/// <summary>
/// Friendly model dropdown entry. <see cref="Default"/> (<c>("默认（跟随工作区）", "", "")</c>) always
/// leads the list and means "no explicit provider/model override".
/// </summary>
public sealed record ModelChoiceOption(string Label, string ProviderId, string ModelId)
{
    public static readonly ModelChoiceOption Default = new("默认（跟随工作区）", string.Empty, string.Empty);

    public override string ToString() => Label;
}
