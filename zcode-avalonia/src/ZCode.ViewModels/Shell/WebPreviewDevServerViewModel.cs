using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ZCode.Domain.Models;
using ZCode.Domain.Preview;

namespace ZCode.ViewModels.Shell;

/// <summary>
/// ViewModel for the <c>zcode.client.web-preview-studio</c> right-drawer Dev Server Live Preview tab.
/// Strictly validates every target URL against loopback-only guardrails before handing it to
/// <c>HtmlPreviewHost</c>.
/// </summary>
public sealed partial class WebPreviewDevServerViewModel : ObservableObject
{
    private string _defaultUrl;

    [ObservableProperty]
    public partial string UrlInput { get; set; }

    [ObservableProperty]
    public partial string? ActiveUrl { get; set; }

    [ObservableProperty]
    public partial long Revision { get; set; }

    [ObservableProperty]
    public partial string? ValidationError { get; set; }

    public WebPreviewDevServerViewModel(string? defaultUrl = null)
    {
        _defaultUrl = string.IsNullOrWhiteSpace(defaultUrl)
            ? WebPreviewStudioConfig.FallbackDevServerUrl
            : defaultUrl.Trim();
        UrlInput = _defaultUrl;
    }

    public bool HasValidationError => !string.IsNullOrWhiteSpace(ValidationError);

    public bool HasValidActiveUrl => !string.IsNullOrWhiteSpace(ActiveUrl);

    /// <summary>Raised when the user clicks "Open in External Browser" for a validated loopback URL.</summary>
    public event Action<string>? OpenExternalRequested;

    partial void OnValidationErrorChanged(string? value) =>
        OnPropertyChanged(nameof(HasValidationError));

    partial void OnActiveUrlChanged(string? value) =>
        OnPropertyChanged(nameof(HasValidActiveUrl));

    /// <summary>Updates the default URL from plugin config without clobbering a custom active URL.</summary>
    public void ApplyConfigDefaultUrl(string? defaultUrl)
    {
        var nextDefault = string.IsNullOrWhiteSpace(defaultUrl)
            ? WebPreviewStudioConfig.FallbackDevServerUrl
            : defaultUrl.Trim();
        var prevDefault = _defaultUrl;
        _defaultUrl = nextDefault;

        if (string.IsNullOrWhiteSpace(UrlInput)
            || string.Equals(UrlInput.Trim(), prevDefault, StringComparison.OrdinalIgnoreCase))
        {
            UrlInput = nextDefault;
        }
    }

    /// <summary>Ensures an initial loopback URL is active when opening the Dev Server tab.</summary>
    public void EnsureInitialized()
    {
        if (!string.IsNullOrWhiteSpace(ActiveUrl)) return;
        Navigate();
    }

    [RelayCommand]
    public void Navigate()
    {
        if (!HtmlPreviewSecurity.TryValidateLoopbackDevServerUrl(UrlInput, out var normalized, out var error)
            || normalized is null)
        {
            ValidationError = error;
            ActiveUrl = null;
            return;
        }

        ValidationError = null;
        UrlInput = normalized.AbsoluteUri;
        ActiveUrl = normalized.AbsoluteUri;
        Revision++;
    }

    [RelayCommand]
    public void Reload()
    {
        if (!string.IsNullOrWhiteSpace(ActiveUrl)
            && string.Equals(UrlInput?.Trim(), ActiveUrl, StringComparison.OrdinalIgnoreCase))
        {
            ValidationError = null;
            Revision++;
            return;
        }

        Navigate();
    }

    [RelayCommand]
    public void OpenExternal()
    {
        var candidate = !string.IsNullOrWhiteSpace(ActiveUrl) ? ActiveUrl : UrlInput;
        if (!HtmlPreviewSecurity.TryValidateLoopbackDevServerUrl(candidate, out var normalized, out var error)
            || normalized is null)
        {
            ValidationError = error;
            return;
        }

        ValidationError = null;
        OpenExternalRequested?.Invoke(normalized.AbsoluteUri);
    }

    public void Reset()
    {
        ValidationError = null;
        ActiveUrl = null;
        UrlInput = _defaultUrl;
    }
}
