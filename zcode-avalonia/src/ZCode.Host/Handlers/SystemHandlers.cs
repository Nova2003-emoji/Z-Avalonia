using System.Diagnostics;
using System.Text.Json;
using ZCode.Domain.Rpc;
using ZCode.Host.Host;
using ZCode.Host.Storage;

namespace ZCode.Host.Handlers;

/// <summary>
/// Registers <c>system.editors</c>, <c>system.openInEditor</c>, and <c>system.openInFileManager</c>.
/// Mirrors <c>zcode-core/src/systemopen.rs</c> and <c>zcode-hostd/src/methods/system.rs</c>.
/// </summary>
public sealed class SystemHandlers
{
    private sealed record EditorSpec(string Id, string Label, string[] Commands);

    private static readonly EditorSpec[] KnownEditors =
    [
        new("vscode", "VS Code", ["code"]),
        new("cursor", "Cursor", ["cursor"]),
        new("windsurf", "Windsurf", ["windsurf"]),
    ];

    public void RegisterAll(InProcessHostDispatcher dispatcher)
    {
        dispatcher.Register(DomainProtocol.Methods.SystemEditors, HandleEditors);
        dispatcher.Register(DomainProtocol.Methods.SystemOpenInEditor, HandleOpenInEditor);
        dispatcher.Register(DomainProtocol.Methods.SystemOpenInFileManager, HandleOpenInFileManager);
    }

    private ValueTask<byte[]> HandleEditors(JsonElement? p, CancellationToken ct)
    {
        var platform = OperatingSystem.IsWindows() ? "windows"
            : OperatingSystem.IsMacOS() ? "macos"
            : OperatingSystem.IsLinux() ? "linux"
            : "unknown";

        var available = new List<EditorSpec>();
        foreach (var ed in KnownEditors)
        {
            if (FindEditorExecutable(ed) is not null)
                available.Add(ed);
        }

        var bytes = InProcessHostDispatcher.WriteJsonObject(w =>
        {
            w.WritePropertyName("editors");
            w.WriteStartArray();
            foreach (var ed in available)
            {
                w.WriteStartObject();
                w.WriteString("id", ed.Id);
                w.WriteString("label", ed.Label);
                w.WriteString("kind", "editor");
                w.WriteBoolean("available", true);
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteString("platform", platform);
        });
        return ValueTask.FromResult(bytes);
    }

    private ValueTask<byte[]> HandleOpenInEditor(JsonElement? p, CancellationToken ct)
    {
        var editorId = HostDatabase.GetTrimmedString(p, "editor")
            ?? throw HostRpcException.InvalidParams("editor is required");
        var rawPath = HostDatabase.GetTrimmedString(p, "path")
            ?? throw HostRpcException.InvalidParams("path is required");

        var spec = KnownEditors.FirstOrDefault(e => string.Equals(e.Id, editorId, StringComparison.OrdinalIgnoreCase))
            ?? throw HostRpcException.SystemError("system.editor-missing", $"unknown editor: {editorId}");

        var exe = FindEditorExecutable(spec)
            ?? throw HostRpcException.SystemError("system.editor-missing", $"editor not installed: {spec.Id}");

        var canonical = ValidatePath(rawPath, requireFile: true);
        LaunchDetached(exe, [canonical]);

        var bytes = InProcessHostDispatcher.WriteJsonObject(w =>
        {
            w.WriteBoolean("opened", true);
            w.WriteString("editor", spec.Id);
            w.WriteString("path", canonical);
        });
        return ValueTask.FromResult(bytes);
    }

    private ValueTask<byte[]> HandleOpenInFileManager(JsonElement? p, CancellationToken ct)
    {
        var rawPath = HostDatabase.GetTrimmedString(p, "path")
            ?? throw HostRpcException.InvalidParams("path is required");

        var canonical = ValidatePath(rawPath, requireFile: false);

        if (OperatingSystem.IsWindows())
        {
            LaunchDetached("explorer", [canonical]);
        }
        else if (OperatingSystem.IsMacOS())
        {
            LaunchDetached("open", [canonical]);
        }
        else
        {
            var xdg = ZCodePaths.FindOnPath("xdg-open");
            if (xdg is not null)
                LaunchDetached(xdg, [canonical]);
            else
                LaunchDetached("gio", ["open", canonical]);
        }

        var bytes = InProcessHostDispatcher.WriteJsonObject(w =>
        {
            w.WriteBoolean("opened", true);
            w.WriteString("path", canonical);
            w.WriteString("kind", "file-manager");
        });
        return ValueTask.FromResult(bytes);
    }

    public static string ValidatePath(string rawPath, bool requireFile)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
            throw HostRpcException.SystemError("system.invalid-path", "path is empty");

        foreach (char c in rawPath)
        {
            if (char.IsControl(c))
                throw HostRpcException.SystemError("system.invalid-path", "path contains control characters");
        }

        if (rawPath.Contains("..", StringComparison.Ordinal))
            throw HostRpcException.SystemError("system.invalid-path", "path cannot contain '..'");

        if (!Path.IsPathFullyQualified(rawPath))
            throw HostRpcException.SystemError("system.invalid-path", "path must be absolute");

        var full = Path.GetFullPath(rawPath);
        bool isFile = File.Exists(full);
        bool isDir = Directory.Exists(full);

        if (!isFile && !isDir)
            throw HostRpcException.SystemError("system.path-missing", $"path does not exist: {full}");

        if (requireFile && !isFile)
            throw HostRpcException.SystemError("system.error", $"path is not a file: {full}");

        return full;
    }

    private static string? FindEditorExecutable(EditorSpec spec)
    {
        string[] suffixes = OperatingSystem.IsWindows()
            ? [".exe", ".cmd", ".bat", ""]
            : [""];

        foreach (var cmd in spec.Commands)
        {
            foreach (var suffix in suffixes)
            {
                var found = ZCodePaths.FindOnPath(cmd + suffix);
                if (found is not null)
                    return found;
            }
        }
        return null;
    }

    private static void LaunchDetached(string executable, IReadOnlyList<string> args)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                UseShellExecute = false,
                RedirectStandardInput = false,
                RedirectStandardOutput = false,
                RedirectStandardError = false,
                CreateNoWindow = true,
            };

            if (OperatingSystem.IsWindows()
                && (executable.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase)
                    || executable.EndsWith(".bat", StringComparison.OrdinalIgnoreCase)))
            {
                psi.FileName = "cmd.exe";
                psi.ArgumentList.Add("/C");
                psi.ArgumentList.Add(executable);
                foreach (var a in args) psi.ArgumentList.Add(a);
            }
            else
            {
                psi.FileName = executable;
                foreach (var a in args) psi.ArgumentList.Add(a);
            }

            Process.Start(psi);
        }
        catch (Exception ex)
        {
            throw HostRpcException.SystemError("system.error", $"launch failed: {ex.Message}");
        }
    }
}
