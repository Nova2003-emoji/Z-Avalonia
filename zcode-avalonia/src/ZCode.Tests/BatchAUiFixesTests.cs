using Xunit;
using ZCode.Services.Mock;
using ZCode.Tests.Support;
using ZCode.ViewModels.Settings;

namespace ZCode.Tests;

public sealed class BatchAUiFixesTests
{
    [Theory]
    [InlineData("Ctrl+D1", "Ctrl+1")]
    [InlineData("Ctrl+NumPad5", "Ctrl+5")]
    [InlineData("Ctrl+OemTilde", "Ctrl+`")]
    [InlineData("Ctrl+OemOpenBrackets", "Ctrl+[")]
    [InlineData("Ctrl+OemCloseBrackets", "Ctrl+]")]
    [InlineData("Ctrl+OemPipe", "Ctrl+\\")]
    [InlineData("Ctrl+OemQuotes", "Ctrl+'")]
    public void Shortcuts_normalize_digits_and_oem_punctuation_consistently(string raw, string expected)
    {
        Assert.Equal(expected, ShortcutsViewModel.NormalizeGestureString(raw));
    }

    [Fact]
    public void QuotaCountdown_formats_multi_day_resets_in_days()
    {
        var now = new DateTimeOffset(2026, 12, 29, 12, 0, 0, TimeSpan.Zero);
        long At(TimeSpan delta) => (now + delta).ToUnixTimeMilliseconds();

        Assert.Equal("5 天后重置", CodingPlanQuotaWindowViewModel.FormatResetCountdown(At(TimeSpan.FromDays(5)), now));
        Assert.Equal("2 天 4 小时后重置", CodingPlanQuotaWindowViewModel.FormatResetCountdown(At(TimeSpan.FromDays(2) + TimeSpan.FromHours(4)), now));
        Assert.Equal("1 天后重置", CodingPlanQuotaWindowViewModel.FormatResetCountdown(At(TimeSpan.FromHours(24)), now));
    }

    [Fact]
    public async Task SaveEditModelRowAsync_reports_status_when_model_id_empty()
    {
        await using var stack = await MockStack.CreateAsync(new MockHostOptions { Realtime = false });
        using var settings = new SettingsViewModel(stack.Host, stack.AuthModels, () => null);
        var row = new ProviderModelRowViewModel("gpt-4o", 128_000, true, true)
        {
            EditModelId = "   ",
            IsEditing = true,
        };

        await settings.SaveEditModelRowAsync(row);

        Assert.Equal("模型 ID 不能为空", settings.ProviderStatusText);
        Assert.True(row.IsEditing);
        Assert.Equal("gpt-4o", row.ModelId);
    }
}
