using System.Text;
using System.Text.Json;
using ZCode.Domain.Rpc;
using ZCode.Host.Host;
using ZCode.Host.Security;
using ZCode.Host.Storage;

namespace ZCode.Host.Handlers;

/// <summary>
/// Registers all 6 <c>auth.*</c> RPC handlers backed by <see cref="OAuthClient"/>:
/// <c>auth.status</c>, <c>auth.start</c>, <c>auth.poll</c>, <c>auth.cancel</c>,
/// <c>auth.callback</c>, and <c>auth.logout</c>.
/// </summary>
public sealed class AuthHandlers
{
    private readonly OAuthClient _oauth;

    public AuthHandlers(OAuthClient oauth)
    {
        _oauth = oauth ?? throw new ArgumentNullException(nameof(oauth));
    }

    public void RegisterAll(InProcessHostDispatcher dispatcher)
    {
        dispatcher.Register(DomainProtocol.Methods.AuthStatus, HandleStatus);
        dispatcher.Register(DomainProtocol.Methods.AuthStart, HandleStart);
        dispatcher.Register(DomainProtocol.Methods.AuthPoll, HandlePoll);
        dispatcher.Register(DomainProtocol.Methods.AuthCancel, HandleCancel);
        dispatcher.Register(DomainProtocol.Methods.AuthCallback, HandleCallback);
        dispatcher.Register(DomainProtocol.Methods.AuthLogout, HandleLogout);
    }

    private ValueTask<byte[]> HandleStatus(JsonElement? p, CancellationToken ct)
    {
        try
        {
            var providers = _oauth.GetProviders();
            var active = _oauth.GetActiveProvider();
            var user = _oauth.GetSessionUser();
            var account = OAuthClient.ExtractAccountLabel(user);
            bool signedIn = active is not null && user is not null;

            var bytes = InProcessHostDispatcher.WriteJsonObject(w =>
            {
                w.WritePropertyName("providers");
                w.WriteStartArray();
                foreach (var prov in providers)
                {
                    w.WriteStartObject();
                    w.WriteString("id", prov.Id);
                    w.WriteString("displayName", prov.DisplayName);
                    w.WriteNumber("order", prov.Order);
                    w.WriteBoolean("enabled", true);
                    w.WriteEndObject();
                }
                w.WriteEndArray();

                if (active is not null) w.WriteString("activeProvider", active);
                else w.WriteNull("activeProvider");

                w.WriteNull("availability");
                w.WriteNull("websiteSession");
                w.WriteBoolean("signedIn", signedIn);

                if (account is not null) w.WriteString("account", account);
                else w.WriteNull("account");

                if (active is not null) w.WriteString("provider", active);
                else w.WriteNull("provider");

                if (user is not null)
                {
                    w.WritePropertyName("user");
                    w.WriteRawValue(Encoding.UTF8.GetBytes(user.ToJsonString()), skipInputValidation: true);
                }
                else
                {
                    w.WriteNull("user");
                }
            });
            return ValueTask.FromResult(bytes);
        }
        catch (Exception ex) when (ex is not HostRpcException)
        {
            throw AuthError(ex.Message);
        }
    }

    private async ValueTask<byte[]> HandleStart(JsonElement? p, CancellationToken ct)
    {
        var provider = HostDatabase.GetTrimmedString(p, "provider")
            ?? HostDatabase.GetTrimmedString(p, "providerId")
            ?? throw HostRpcException.InvalidParams("provider is required");

        try
        {
            var info = await _oauth.StartOAuthWithPollingAsync(provider, ct).ConfigureAwait(false);
            return InProcessHostDispatcher.WriteJsonObject(w =>
            {
                w.WriteString("provider", info.Provider);
                w.WriteString("authorizeUrl", info.AuthorizeUrl);
                w.WriteString("state", info.State);
                w.WriteString("flowId", info.State);
                w.WriteString("verificationUrl", info.AuthorizeUrl);
            });
        }
        catch (Exception ex) when (ex is not HostRpcException)
        {
            throw AuthError(ex.Message);
        }
    }

    private async ValueTask<byte[]> HandlePoll(JsonElement? p, CancellationToken ct)
    {
        try
        {
            var user = await _oauth.PollPendingAsync(ct).ConfigureAwait(false);
            if (user is null)
            {
                return InProcessHostDispatcher.WriteJsonObject(w => w.WriteString("state", "pending"));
            }

            var account = OAuthClient.ExtractAccountLabel(user);
            return InProcessHostDispatcher.WriteJsonObject(w =>
            {
                w.WriteString("state", "done");
                if (account is not null) w.WriteString("account", account);
                else w.WriteNull("account");
                w.WritePropertyName("session");
                w.WriteRawValue(Encoding.UTF8.GetBytes(user.ToJsonString()), skipInputValidation: true);
            });
        }
        catch (Exception ex) when (ex is not HostRpcException)
        {
            throw AuthError(ex.Message);
        }
    }

    private ValueTask<byte[]> HandleCancel(JsonElement? p, CancellationToken ct)
    {
        _oauth.CancelPending();
        return ValueTask.FromResult(InProcessHostDispatcher.WriteJsonObject(w => w.WriteBoolean("cancelled", true)));
    }

    private async ValueTask<byte[]> HandleCallback(JsonElement? p, CancellationToken ct)
    {
        var state = HostDatabase.GetTrimmedString(p, "state") ?? string.Empty;
        try
        {
            var user = await _oauth.PollPendingAsync(ct).ConfigureAwait(false);
            if (user is null)
            {
                return InProcessHostDispatcher.WriteJsonObject(w =>
                {
                    w.WriteBoolean("attributed", state.Length > 0);
                    w.WriteString("state", state);
                    w.WriteString("flowState", "pending");
                });
            }

            var account = OAuthClient.ExtractAccountLabel(user);
            return InProcessHostDispatcher.WriteJsonObject(w =>
            {
                w.WriteBoolean("attributed", true);
                w.WriteString("state", state);
                w.WriteString("flowState", "done");
                if (account is not null) w.WriteString("account", account);
                else w.WriteNull("account");
                w.WritePropertyName("session");
                w.WriteRawValue(Encoding.UTF8.GetBytes(user.ToJsonString()), skipInputValidation: true);
            });
        }
        catch (Exception ex) when (ex is not HostRpcException)
        {
            throw AuthError(ex.Message);
        }
    }

    private ValueTask<byte[]> HandleLogout(JsonElement? p, CancellationToken ct)
    {
        var provider = HostDatabase.GetTrimmedString(p, "provider")
            ?? HostDatabase.GetTrimmedString(p, "providerId");
        try
        {
            _oauth.Logout(provider);
            return ValueTask.FromResult(InProcessHostDispatcher.WriteJsonObject(w =>
            {
                w.WriteBoolean("ok", true);
                if (provider is not null) w.WriteString("provider", provider);
                else w.WriteNull("provider");
            }));
        }
        catch (Exception ex) when (ex is not HostRpcException)
        {
            throw AuthError(ex.Message);
        }
    }

    private static HostRpcException AuthError(string message) =>
        new(HostErrorCodes.AuthError, message, "auth.error", retryable: false);
}
