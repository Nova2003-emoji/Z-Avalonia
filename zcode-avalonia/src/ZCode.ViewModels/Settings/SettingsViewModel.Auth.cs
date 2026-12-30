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
    partial void OnSignedInChanged(bool value)
    {
        OnPropertyChanged(nameof(CanShowLoginButton));
        OnPropertyChanged(nameof(CanShowCancelLoginButton));
        OnPropertyChanged(nameof(CanShowLogoutButton));
        OnPropertyChanged(nameof(ShowCodingPlanQuotaCard));
        // Signing out must drop the quota immediately; signing in loads it lazily via ApplyStatus
        // (so a status refresh that keeps the user signed in never re-fires the request).
        if (!value) ResetCodingPlanQuota();
    }

    partial void OnLoginPhaseChanged(string value)
    {
        OnPropertyChanged(nameof(LoginPhaseLabel));
        OnPropertyChanged(nameof(IsLoggingIn));
        OnPropertyChanged(nameof(CanShowLoginButton));
        OnPropertyChanged(nameof(CanShowCancelLoginButton));
        OnPropertyChanged(nameof(CanShowLogoutButton));
    }

    /// <summary>Browser OAuth: start a flow, open the URL, then poll until terminal.</summary>
    [RelayCommand]
    public async Task LoginAsync()
    {
        var provider = string.IsNullOrWhiteSpace(SelectedProvider)
            ? Providers.FirstOrDefault(p => p.Enabled)?.Id
            : SelectedProvider;
        if (string.IsNullOrWhiteSpace(provider))
        {
            try
            {
                var status = await _auth.GetStatusAsync();
                ApplyStatus(status, autoRefreshQuota: false);
                provider = string.IsNullOrWhiteSpace(SelectedProvider)
                    ? Providers.FirstOrDefault(p => p.Enabled)?.Id
                    : SelectedProvider;
            }
            catch (Exception ex)
            {
                Error = "读取认证 Provider 失败：" + ex.Message;
                return;
            }
        }
        if (string.IsNullOrWhiteSpace(provider))
        {
            Error = "没有可用的登录 provider";
            return;
        }

        await LoginProviderAsync(provider);
    }

    public async Task LoginProviderAsync(string provider, CancellationToken ct = default)
    {
        CancelLogin();
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _loginCts = cts;
        IsAuthBusy = true;
        Error = null;
        LoginPhase = "starting";
        try
        {
            var flow = await _auth.StartAuthAsync(provider, cts.Token);
            VerificationUrl = string.IsNullOrEmpty(flow.VerificationUrl) ? null : flow.VerificationUrl;
            LoginPhase = "waiting";
            AuthStatusText = "等待浏览器完成授权…";
            if (VerificationUrl is { Length: > 0 } url && OpenBrowser is { } open)
            {
                await open(url);
            }

            var deadline = DateTimeOffset.UtcNow.AddMinutes(10);
            while (!cts.IsCancellationRequested && DateTimeOffset.UtcNow < deadline)
            {
                var poll = await _auth.PollAuthAsync(flow.FlowId, cts.Token);
                if (string.Equals(poll.State, "done", StringComparison.Ordinal))
                {
                    LoginPhase = "done";
                    SignedIn = true;
                    Account = poll.Account ?? Account;
                    AuthStatusText = $"已登录：{Account}";
                    var status = await _auth.GetStatusAsync(cts.Token);
                    ApplyStatus(status, autoRefreshQuota: false);
                    await RefreshCodingPlanQuotaAsync(cts.Token);
                    return;
                }

                if (string.Equals(poll.State, "failed", StringComparison.Ordinal))
                {
                    LoginPhase = "failed";
                    Error = poll.Error ?? "OAuth 授权失败";
                    AuthStatusText = "登录失败：" + Error;
                    return;
                }

                await Task.Delay(1500, cts.Token);
            }

            LoginPhase = "expired";
            AuthStatusText = "登录超时，请重试";
        }
        catch (OperationCanceledException)
        {
            LoginPhase = "cancelled";
            AuthStatusText = "已取消登录";
        }
        catch (Exception ex)
        {
            LoginPhase = "failed";
            Error = ex.Message;
            AuthStatusText = "登录失败：" + ex.Message;
        }
        finally
        {
            IsAuthBusy = false;
            if (ReferenceEquals(_loginCts, cts))
            {
                _loginCts = null;
                cts.Dispose();
            }
        }
    }

    [RelayCommand]
    public async Task CancelLoginAsync()
    {
        CancelLogin();
        try
        {
            await _auth.CancelAuthAsync(null);
            AuthStatusText = "已取消登录";
        }
        catch (Exception ex)
        {
            Error = ex.Message;
        }
    }

    [RelayCommand]
    public async Task LogoutAsync()
    {
        IsAuthBusy = true;
        try
        {
            await _auth.LogoutAsync(_provider);
            SignedIn = false;
            Account = "未登录";
            AuthStatusText = "已退出登录";
            ResetCodingPlanQuota();
        }
        catch (Exception ex)
        {
            Error = ex.Message;
            AuthStatusText = "退出失败：" + ex.Message;
        }
        finally
        {
            IsAuthBusy = false;
        }
    }

    private void CancelLogin()
    {
        var cts = _loginCts;
        _loginCts = null;
        if (cts is null) return;
        try
        {
            cts.Cancel();
            cts.Dispose();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private void ApplyStatus(AuthStatus status, bool autoRefreshQuota = true)
    {
        var wasSignedIn = SignedIn;
        var previousProvider = _provider;
        SignedIn = status.SignedIn;
        Account = status.Account ?? "未登录";
        _provider = status.Provider;
        AuthStatusText = status.SignedIn
            ? $"已登录：{Account}" + (string.IsNullOrEmpty(status.Provider) ? string.Empty : $"（{status.Provider}）")
            : "未登录";

        Providers.Clear();
        foreach (var provider in status.Providers ?? [])
        {
            Providers.Add(new AuthProviderViewModel(provider.Id, provider.DisplayName, provider.Enabled));
        }

        if (string.IsNullOrEmpty(SelectedProvider) || !Providers.Any(p => p.Id == SelectedProvider))
        {
            SelectedProvider = Providers.FirstOrDefault(p => p.Enabled)?.Id ?? string.Empty;
        }

        if (!status.SignedIn)
        {
            ResetCodingPlanQuota();
            return;
        }

        // Load the official Coding Plan quota on the sign-in transition (and after a provider
        // switch, because the quota belongs to the active provider's account).
        var providerChanged = !string.Equals(previousProvider, status.Provider, StringComparison.Ordinal);
        if (autoRefreshQuota && (!wasSignedIn || providerChanged))
        {
            _ = RefreshCodingPlanQuotaAsync();
        }
    }
}
