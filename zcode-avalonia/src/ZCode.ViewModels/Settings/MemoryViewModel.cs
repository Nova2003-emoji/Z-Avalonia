using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ZCode.Domain.Rpc;
using ZCode.Services;

namespace ZCode.ViewModels.Settings;

/// <summary>
/// Local memory manager (M6.4): list/read/save/delete/clear global or workspace notes. hostd owns
/// path validation and refuses traversal/symlinks, so this view model only names the scope.
/// </summary>
public sealed partial class MemoryViewModel : ObservableObject
{
    private readonly IMemoryService? _memory;
    private readonly Func<string?> _workspacePath;
    private int _disposed;

    public MemoryViewModel(IMemoryService? memory = null, Func<string?>? workspacePath = null)
    {
        _memory = memory;
        _workspacePath = workspacePath ?? (() => null);
        StatusText = memory is null ? "本地服务未就绪（记忆不可用）" : "记忆未加载";
    }

    public ObservableCollection<MemoryRowViewModel> Memories { get; } = [];

    public string[] Scopes { get; } = ["global", "workspace"];

    public bool IsAvailable => _memory is not null;

    /// <summary>
    /// Optional destructive-action confirmation taking <c>(title, message)</c>. The shell wires it
    /// to a modal window; tests and headless hosts leave it null so calls stay direct.
    /// </summary>
    public Func<string, string, Task<bool>>? ConfirmAsync { get; set; }

    [ObservableProperty]
    public partial string Scope { get; set; } = "global";

    [ObservableProperty]
    public partial MemoryRowViewModel? SelectedMemory { get; set; }

    [ObservableProperty]
    public partial string Name { get; set; } = "notes";

    [ObservableProperty]
    public partial string Content { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string StatusText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsBusy { get; set; }

    public string CountLabel => $"{Memories.Count} 条记忆";

    [RelayCommand]
    public async Task LoadAsync(CancellationToken ct = default)
    {
        if (_memory is null) return;
        IsBusy = true;
        try
        {
            var result = await _memory.ListAsync(Scope, _workspacePath(), ct).ConfigureAwait(true);
            Memories.Clear();
            foreach (var item in result.Memories) Memories.Add(MemoryRowViewModel.From(item));
            StatusText = CountLabel + (result.Warnings.Length > 0
                ? $" · {result.Warnings.Length} 个警告"
                : string.Empty);
        }
        catch (Exception ex)
        {
            StatusText = "记忆加载失败：" + ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    public async Task ReadSelectedAsync(CancellationToken ct = default)
    {
        if (_memory is null || SelectedMemory is null) return;
        await ReadAsync(SelectedMemory.Scope, SelectedMemory.Name, ct).ConfigureAwait(true);
    }

    public async Task ReadAsync(string scope, string name, CancellationToken ct = default)
    {
        if (_memory is null) return;
        IsBusy = true;
        try
        {
            var result = await _memory.ReadAsync(scope, name, _workspacePath(), ct)
                .ConfigureAwait(true);
            Scope = result.Scope;
            Name = result.Name;
            Content = result.Content;
            StatusText = $"已读取 {result.Scope}/{result.Name}（{result.SizeBytes} 字节）";
        }
        catch (Exception ex)
        {
            StatusText = "读取记忆失败：" + ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    public async Task SaveAsync(CancellationToken ct = default)
    {
        if (_memory is null) return;
        if (string.IsNullOrWhiteSpace(Name))
        {
            StatusText = "请填写记忆名称";
            return;
        }
        IsBusy = true;
        try
        {
            var result = await _memory.SaveAsync(Scope, Name, Content, _workspacePath(), ct)
                .ConfigureAwait(true);
            await LoadAsync(ct).ConfigureAwait(true);
            StatusText = $"已保存 {result.Memory.Scope}/{result.Memory.Name}";
        }
        catch (Exception ex)
        {
            StatusText = "保存记忆失败：" + ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    public async Task DeleteSelectedAsync(CancellationToken ct = default)
    {
        if (_memory is null || SelectedMemory is not { } target) return;
        if (ConfirmAsync is { } confirm &&
            !await confirm("删除记忆", $"删除记忆「{target.Scope}/{target.Name}」？此操作无法撤销。")
                .ConfigureAwait(true))
        {
            StatusText = "已取消删除记忆";
            return;
        }
        IsBusy = true;
        try
        {
            // Delete the row the user confirmed, not whatever SelectedMemory points at after the await.
            var result = await _memory.DeleteAsync(target.Scope, target.Name,
                _workspacePath(), ct).ConfigureAwait(true);
            await LoadAsync(ct).ConfigureAwait(true);
            StatusText = result.Deleted ? "记忆已删除" : "记忆未删除";
        }
        catch (Exception ex)
        {
            StatusText = "删除记忆失败：" + ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    public async Task ClearAsync(CancellationToken ct = default)
    {
        if (_memory is null) return;
        if (ConfirmAsync is { } confirm &&
            !await confirm("清空作用域", $"清空「{Scope}」作用域中的全部记忆？此操作无法撤销。").ConfigureAwait(true))
        {
            StatusText = "已取消清空记忆";
            return;
        }
        IsBusy = true;
        try
        {
            var result = await _memory.ClearAsync(Scope, _workspacePath(), ct).ConfigureAwait(true);
            await LoadAsync(ct).ConfigureAwait(true);
            StatusText = $"已清空 {result.Cleared} 条记忆" +
                         (result.Skipped > 0 ? $"（跳过 {result.Skipped} 个不安全项）" : string.Empty);
        }
        catch (Exception ex)
        {
            StatusText = "清空记忆失败：" + ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    public void Dispose() => Interlocked.Exchange(ref _disposed, 1);
}

public sealed record MemoryRowViewModel
{
    public string Scope { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public long SizeBytes { get; init; }
    public long UpdatedAt { get; init; }
    public string? Preview { get; init; }

    public string Label => string.IsNullOrWhiteSpace(Preview) ? Name : $"{Name} — {Preview}";
    public string MetaLabel => $"{Scope} · {SizeBytes} B";

    public static MemoryRowViewModel From(MemoryItemDto dto) => new()
    {
        Scope = dto.Scope,
        Name = dto.Name,
        SizeBytes = dto.SizeBytes,
        UpdatedAt = dto.UpdatedAt,
        Preview = dto.Preview,
    };
}
