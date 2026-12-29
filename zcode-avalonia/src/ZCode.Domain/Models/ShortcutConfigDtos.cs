using System.Text.Json.Serialization;

namespace ZCode.Domain.Models;

/// <summary>
/// Persisted user keyboard shortcuts (<c>$ZCODE_HOME/avalonia-shortcuts.json</c>). Only actions the
/// user actually customized are stored; missing actions fall back to the in-code defaults.
/// <para>
/// Registered in <c>ZCodeJsonContext</c>, so persistence stays reflection-free under NativeAOT.
/// </para>
/// </summary>
public sealed record ShortcutConfigDocument
{
    public const int CurrentVersion = 1;

    [JsonPropertyName("version")] public int Version { get; init; } = CurrentVersion;

    /// <summary>Action id → canonical gesture (e.g. <c>Ctrl+Alt+B</c>).</summary>
    [JsonPropertyName("bindings")] public Dictionary<string, string> Bindings { get; init; } = [];
}
