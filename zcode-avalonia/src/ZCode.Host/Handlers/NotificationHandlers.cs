using System.Text.Json;
using ZCode.Domain.Rpc;
using ZCode.Host.Host;

namespace ZCode.Host.Handlers;

/// <summary>
/// Tracks window focus state for <c>notification.focus</c> and suppresses/throttles
/// <c>evt.notification.task</c> emissions matching <c>zcode-hostd/src/methods/notification.rs</c>.
/// </summary>
public sealed class NotificationHandlers
{
    private readonly IHostEventSink _events;
    private readonly object _gate = new();
    private readonly Dictionary<string, long> _recent = new(StringComparer.Ordinal);
    private string? _focusedSessionId;
    private bool _focused = true;

    public NotificationHandlers(IHostEventSink events)
    {
        _events = events ?? throw new ArgumentNullException(nameof(events));
    }

    public void RegisterAll(InProcessHostDispatcher dispatcher)
    {
        dispatcher.Register(DomainProtocol.Methods.NotificationFocus, HandleFocus);
    }

    private ValueTask<byte[]> HandleFocus(JsonElement? p, CancellationToken ct)
    {
        string? sessionId = null;
        bool focused = true;

        if (p is { ValueKind: JsonValueKind.Object } obj)
        {
            if (obj.TryGetProperty("sessionId", out var sid))
            {
                if (sid.ValueKind == JsonValueKind.String)
                {
                    var s = sid.GetString()?.Trim();
                    sessionId = string.IsNullOrEmpty(s) ? null : s;
                }
                else if (sid.ValueKind != JsonValueKind.Null)
                {
                    throw HostRpcException.InvalidParams("sessionId must be a string or null");
                }
            }

            if (obj.TryGetProperty("focused", out var f))
            {
                focused = f.ValueKind switch
                {
                    JsonValueKind.True => true,
                    JsonValueKind.False => false,
                    _ => true,
                };
            }
        }

        lock (_gate)
        {
            _focusedSessionId = sessionId;
            _focused = focused;
        }

        var bytes = InProcessHostDispatcher.WriteJsonObject(w =>
        {
            w.WriteBoolean("ok", true);
            if (sessionId is not null) w.WriteString("sessionId", sessionId);
            else w.WriteNull("sessionId");
            w.WriteBoolean("focused", focused);
        });
        return ValueTask.FromResult(bytes);
    }

    public bool EmitTaskNotification(
        string kind,
        string title,
        string body,
        string? taskId,
        string? sessionId,
        string workspacePath,
        string? dedupeKey = null)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        lock (_gate)
        {
            if (_focused && (sessionId is null || string.Equals(_focusedSessionId, sessionId, StringComparison.Ordinal)))
                return false;

            var key = $"{kind}:{dedupeKey ?? sessionId ?? taskId ?? title}";
            if (_recent.TryGetValue(key, out var lastMs) && now - lastMs < 10_000)
                return false;

            _recent[key] = now;
            if (_recent.Count > 128)
            {
                var stale = _recent.Where(kv => now - kv.Value > 120_000).Select(kv => kv.Key).ToList();
                foreach (var k in stale) _recent.Remove(k);
            }
        }

        var id = $"notif-{now}-{Random.Shared.Next(1000, 9999)}";
        _events.Emit(DomainProtocol.Events.NotificationTask, w =>
        {
            w.WriteString("id", id);
            w.WriteString("kind", kind);
            w.WriteString("title", title);
            w.WriteString("body", body);
            if (taskId is not null) w.WriteString("taskId", taskId); else w.WriteNull("taskId");
            if (sessionId is not null) w.WriteString("sessionId", sessionId); else w.WriteNull("sessionId");
            w.WriteString("workspacePath", workspacePath);
        });
        return true;
    }
}
