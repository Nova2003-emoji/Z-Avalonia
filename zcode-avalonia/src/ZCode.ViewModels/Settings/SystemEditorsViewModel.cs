using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ZCode.Services;

namespace ZCode.ViewModels.Settings;

/// <summary>
/// Cross-platform editor/file-manager launcher (M6.4). Detection and path validation happen in
/// hostd; C# never builds a shell command or a platform path.
/// </summary>
public sealed partial class SystemEditorsViewModel : ObservableObject
{
    private readonly ISystemEditorsService? _system;

    public SystemEditorsViewModel(ISystemEditorsService? system = null)
    {
        _system = system;
        StatusText = system is null ? "未连接 hostd（编辑器不可用）" : "编辑器未检测";
    }

    public ObservableCollection<EditorRowViewModel> Editors { get; } = [];

    public bool IsAvailable => _system is not null;

    [ObservableProperty]
    public partial EditorRowViewModel? SelectedEditor { get; set; }

    [ObservableProperty]
    public partial string Platform { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string TargetPath { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string StatusText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsBusy { get; set; }

    [RelayCommand]
    public async Task DetectAsync(CancellationToken ct = default)
    {
        if (_system is null) return;
        IsBusy = true;
        try
        {
            var result = await _system.ListEditorsAsync(ct).ConfigureAwait(true);
            Editors.Clear();
            foreach (var editor in result.Editors) Editors.Add(EditorRowViewModel.From(editor));
            Platform = result.Platform;
            SelectedEditor ??= Editors.FirstOrDefault();
            StatusText = Editors.Count == 0
                ? $"未检测到编辑器（{result.Platform}）"
                : $"已检测到 {Editors.Count} 个编辑器（{result.Platform}）";
        }
        catch (Exception ex)
        {
            StatusText = "编辑器检测失败：" + ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    public async Task OpenInEditorAsync(CancellationToken ct = default)
    {
        if (_system is null || SelectedEditor is null) return;
        if (string.IsNullOrWhiteSpace(TargetPath))
        {
            StatusText = "请填写要打开的文件或目录绝对路径";
            return;
        }
        try
        {
            var result = await _system.OpenInEditorAsync(SelectedEditor.Id, TargetPath.Trim(), ct)
                .ConfigureAwait(true);
            StatusText = result.Opened
                ? $"已用 {SelectedEditor.Label} 打开 {result.Path}"
                : "编辑器未打开";
        }
        catch (Exception ex)
        {
            StatusText = "打开失败：" + ex.Message;
        }
    }

    [RelayCommand]
    public async Task OpenInFileManagerAsync(CancellationToken ct = default)
    {
        if (_system is null) return;
        if (string.IsNullOrWhiteSpace(TargetPath))
        {
            StatusText = "请填写要显示的文件或目录绝对路径";
            return;
        }
        try
        {
            var result = await _system.OpenInFileManagerAsync(TargetPath.Trim(), ct)
                .ConfigureAwait(true);
            StatusText = result.Opened
                ? $"已在文件管理器中打开 {result.Path}"
                : "文件管理器未打开";
        }
        catch (Exception ex)
        {
            StatusText = "打开文件管理器失败：" + ex.Message;
        }
    }
}

public sealed record EditorRowViewModel
{
    public string Id { get; init; } = string.Empty;
    public string Label { get; init; } = string.Empty;
    public string Kind { get; init; } = string.Empty;
    public bool Available { get; init; }

    public static EditorRowViewModel From(Domain.Rpc.SystemEditorDto dto) => new()
    {
        Id = dto.Id,
        Label = dto.Label,
        Kind = dto.Kind,
        Available = dto.Available,
    };
}
