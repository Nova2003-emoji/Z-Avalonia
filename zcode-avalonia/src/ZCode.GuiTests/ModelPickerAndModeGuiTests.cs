using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Xunit;
using ZCode.Domain.Models;

namespace ZCode.GuiTests;

/// <summary>T09–T11 — ModelPickerWindow search, readable labels, selection &amp; mode cycling.</summary>
public sealed class ModelPickerAndModeGuiTests
{
    [AvaloniaFact]
    public async Task T09_ModelSearchBox_filters_list_without_reverting_SelectedModel_or_ModelLabel()
    {
        await using var h = await GuiTestHarness.CreateAsync();

        var modelA = new ModelDescriptor(
            "provider-a1b2c3d4-e5f6-7890-1234-567890abcdef",
            "auto/deepseek-v4.1-flash",
            "Acme · auto/deepseek-v4.1-flash",
            null,
            true,
            true,
            "Acme");
        var modelB = new ModelDescriptor(
            "provider-11111111-2222-3333-4444-555555555555",
            "auto/glm-5.3-flash",
            "Acme · auto/glm-5.3-flash",
            null,
            false,
            true,
            "Acme");

        Assert.Equal("Acme · auto/deepseek-v4.1-flash", modelA.ToString());
        Assert.DoesNotContain("ModelDescriptor {", modelA.ToString(), StringComparison.Ordinal);

        h.ViewModel.Composer.SetModels([modelA, modelB]);
        GuiTestHarness.PumpUi();

        var win = h.OpenModelPickerWindow();
        var searchBox = GuiTestHarness.FindById<TextBox>(win, "ModelSearchBox");

        searchBox.Text = "glm";
        GuiTestHarness.PumpUi();

        Assert.Single(h.ViewModel.Composer.FilteredModels);
        Assert.Equal(modelA, h.ViewModel.Composer.SelectedModel);
        Assert.Equal("Acme · auto/deepseek-v4.1-flash", h.ViewModel.Composer.ModelLabel);
        Assert.NotEqual("模型", h.ViewModel.Composer.ModelLabel);

        searchBox.Text = string.Empty;
        GuiTestHarness.PumpUi();
        Assert.Equal(2, h.ViewModel.Composer.FilteredModels.Count);
        Assert.Equal(modelA, h.ViewModel.Composer.SelectedModel);
    }

    [AvaloniaFact]
    public async Task T10_ModelPicker_selection_closes_window_and_ModelPillButton_shows_readable_label()
    {
        await using var h = await GuiTestHarness.CreateAsync();

        var modelA = new ModelDescriptor(
            "provider-a1b2c3d4-e5f6-7890-1234-567890abcdef",
            "auto/deepseek-v4.1-flash",
            "Acme · deepseek-v4.1-flash",
            null,
            true,
            true,
            "Acme");
        var modelB = new ModelDescriptor(
            "provider-99999999-8888-7777-6666-555555555555",
            "auto/glm-5.3-flash",
            "Acme · glm-5.3-flash",
            null,
            false,
            true,
            "Acme");

        h.ViewModel.Composer.SetModels([modelA, modelB]);
        GuiTestHarness.PumpUi();

        var win = h.OpenModelPickerWindow();
        var list = GuiTestHarness.FindAll<ListBox>(win).Single();
        list.SelectedItem = modelB;
        GuiTestHarness.PumpUi();

        var doneBtn = GuiTestHarness.FindById<Button>(win, "ModelPickerDoneButton");
        GuiTestHarness.ClickButton(doneBtn);

        Assert.False(win.IsVisible);
        Assert.Equal(modelB, h.ViewModel.Composer.SelectedModel);
        Assert.DoesNotContain("provider-99999999", h.ViewModel.Composer.ModelLabel, StringComparison.OrdinalIgnoreCase);

        var pill = GuiTestHarness.FindById<Button>(h.Window, "ModelPillButton");
        var pillText = string.Join(" ", GuiTestHarness.FindAll<TextBlock>(pill).Select(t => t.Text));
        Assert.Contains("Acme", pillText, StringComparison.Ordinal);
        Assert.DoesNotContain("provider-", pillText, StringComparison.OrdinalIgnoreCase);
    }

    [AvaloniaFact]
    public async Task T11_ModePillButton_opens_popover_and_selects_each_mode_cleanly()
    {
        await using var h = await GuiTestHarness.CreateAsync();
        var modePill = GuiTestHarness.FindById<Button>(h.Window, "ModePillButton");

        Assert.False(h.ViewModel.Composer.IsModeMenuOpen);
        GuiTestHarness.ClickButton(modePill);
        Assert.True(h.ViewModel.Composer.IsModeMenuOpen);

        var expected = new (string mode, string label)[]
        {
            ("plan", "计划模式"),
            ("guarded", "变更前确认"),
            ("yolo", "完全访问"),
            ("build", "自主模式"),
        };

        foreach (var (mode, label) in expected)
        {
            h.ViewModel.Composer.IsModeMenuOpen = true;
            GuiTestHarness.PumpUi();
            h.ViewModel.Composer.SelectModeCommand.Execute(mode);
            GuiTestHarness.PumpUi();
            Assert.False(h.ViewModel.Composer.IsModeMenuOpen);
            Assert.Equal(mode, h.ViewModel.Composer.Mode);
            Assert.Equal(label, h.ViewModel.Composer.ModeLabel);
        }
    }
}
