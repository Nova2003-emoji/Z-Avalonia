using Avalonia.VisualTree;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Styling;
using Xunit;
using ZCode.App.Views.Shell;

namespace ZCode.GuiTests;

/// <summary>T01, T37, T38 — Shell realization, theme switching, command palette, layout toggles.</summary>
public sealed class ShellAndThemeGuiTests
{
    [AvaloniaFact]
    public async Task T01_MainWindow_realizes_core_controls_and_welcome_state()
    {
        await using var h = await GuiTestHarness.CreateAsync();

        Assert.True(h.Window.IsVisible);
        Assert.NotNull(GuiTestHarness.FindById<Button>(h.Window, "NewSessionButton"));
        Assert.NotNull(GuiTestHarness.FindById<TextBox>(h.Window, "ComposerInput"));
        Assert.NotNull(GuiTestHarness.FindById<Button>(h.Window, "SendButton"));
        Assert.NotNull(GuiTestHarness.FindById<Button>(h.Window, "ModelPillButton"));
        Assert.NotNull(GuiTestHarness.FindById<Button>(h.Window, "ModePillButton"));
        Assert.NotNull(GuiTestHarness.FindById<Button>(h.Window, "OpenSettingsButton"));
        Assert.NotNull(GuiTestHarness.FindById<Button>(h.Window, "ThemeToggleButton"));
        Assert.NotNull(GuiTestHarness.FindById<Button>(h.Window, "CommandPaletteButton"));

        var welcome = h.Window.FindControl<TranscriptView>("Transcript")
            ?.FindControl<StackPanel>("WelcomePanel");
        Assert.NotNull(welcome);
        Assert.True(welcome!.IsVisible);
    }

    [AvaloniaFact]
    public async Task T37_ThemeToggleButton_flips_RequestedThemeVariant_between_Light_and_Dark()
    {
        await using var h = await GuiTestHarness.CreateAsync();

        var toggle = GuiTestHarness.FindById<Button>(h.Window, "ThemeToggleButton");
        var initial = Application.Current!.RequestedThemeVariant;

        GuiTestHarness.ClickButton(toggle);
        var afterFirst = Application.Current.RequestedThemeVariant;
        Assert.True(afterFirst == ThemeVariant.Light || afterFirst == ThemeVariant.Dark);
        if (initial == ThemeVariant.Light || initial == ThemeVariant.Dark)
        {
            Assert.NotEqual(initial, afterFirst);
        }

        GuiTestHarness.ClickButton(toggle);
        var afterSecond = Application.Current.RequestedThemeVariant;
        Assert.NotEqual(afterFirst, afterSecond);
        Assert.True(afterSecond == ThemeVariant.Light || afterSecond == ThemeVariant.Dark);
    }

    [AvaloniaFact]
    public async Task T38_CommandPalette_opens_filters_and_closes_on_Escape()
    {
        await using var h = await GuiTestHarness.CreateAsync();

        var paletteBtn = GuiTestHarness.FindById<Button>(h.Window, "CommandPaletteButton");
        GuiTestHarness.ClickButton(paletteBtn);

        Assert.True(h.ViewModel.CommandPalette.IsOpen);
        var overlay = GuiTestHarness.FindAll<CommandPaletteOverlay>(h.Window).Single();
        Assert.True(overlay.IsVisible);

        var totalItems = h.ViewModel.CommandPalette.Items.Count;
        Assert.True(totalItems > 0);

        var searchBox = overlay.FindControl<TextBox>("SearchBox");
        Assert.NotNull(searchBox);
        searchBox!.Text = "设置";
        GuiTestHarness.PumpUi();
        Assert.InRange(h.ViewModel.CommandPalette.Items.Count, 1, totalItems);

        searchBox.Focus();
        h.Window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
        GuiTestHarness.PumpUi();

        Assert.False(h.ViewModel.CommandPalette.IsOpen);
        Assert.False(overlay.IsVisible);
    }

    [AvaloniaFact]
    public async Task T38_Layout_toggles_update_Sidebar_RightDrawer_and_Terminal_visibility()
    {
        await using var h = await GuiTestHarness.CreateAsync();

        var sidebarHost = h.Window.FindControl<Border>("SidebarHost")!;
        var drawerHost = h.Window.FindControl<Border>("RightDrawerHost")!;
        var terminalHost = h.Window.FindControl<Border>("TerminalHost")!;

        // Sidebar toggle (animated container)
        var initialSidebar = h.ViewModel.Layout.SidebarVisible;
        h.ViewModel.Layout.ToggleSidebarCommand.Execute(null);
        GuiTestHarness.PumpUi();
        Assert.Equal(!initialSidebar, h.ViewModel.Layout.SidebarVisible);
        Assert.Equal(!initialSidebar, sidebarHost.IsHitTestVisible);
        Assert.Equal(!initialSidebar ? h.ViewModel.Layout.SidebarWidth : 0.0, h.ViewModel.Layout.SidebarAnimatedWidth);

        // RightDrawer toggle via real button (animated container)
        var drawerBtn = GuiTestHarness.FindById<Button>(h.Window, "ToggleRightDrawerButton");
        var initialDrawer = h.ViewModel.Layout.RightDrawerOpen;
        GuiTestHarness.ClickButton(drawerBtn);
        Assert.Equal(!initialDrawer, h.ViewModel.Layout.RightDrawerOpen);
        Assert.Equal(!initialDrawer, drawerHost.IsHitTestVisible);
        Assert.Equal(!initialDrawer ? h.ViewModel.Layout.RightDrawerWidth : 0.0, h.ViewModel.Layout.RightDrawerAnimatedWidth);

        // Terminal toggle via real button (animated container)
        var termBtn = GuiTestHarness.FindById<Button>(h.Window, "ToggleTerminalButton");
        var initialTerm = h.ViewModel.Layout.TerminalVisible;
        GuiTestHarness.ClickButton(termBtn);
        Assert.Equal(!initialTerm, h.ViewModel.Layout.TerminalVisible);
        Assert.Equal(!initialTerm, terminalHost.IsHitTestVisible);
        Assert.Equal(!initialTerm ? h.ViewModel.Layout.TerminalHeight : 0.0, h.ViewModel.Layout.TerminalAnimatedHeight);
    }

    [AvaloniaFact]
    public async Task T41_Placeholder_session_title_never_leaks_sess_id_into_WindowTitle_or_Header()
    {
        await using var h = await GuiTestHarness.CreateAsync();

        h.ViewModel.Session.SessionId = "sess_f88ac530-b76a-437e-a358-13a347a90edb";
        h.ViewModel.Session.Title = "sess_f88ac530-b76a-437e-a358-13a347a90edb";
        GuiTestHarness.PumpUi();

        Assert.Equal("新会话", h.ViewModel.Session.DisplayTitle);
        Assert.Equal("新会话", h.ViewModel.SessionHeaderTitle);
        Assert.Equal("新会话 · ZCode Avalonia", h.Window.Title);
        Assert.DoesNotContain("sess_", h.Window.Title);

        h.ViewModel.Session.Title = "我的正式会话";
        GuiTestHarness.PumpUi();

        Assert.Equal("我的正式会话", h.ViewModel.SessionHeaderTitle);
        Assert.Equal("我的正式会话 · ZCode Avalonia", h.Window.Title);
    }

    [AvaloniaFact]
    public async Task T42_Settings_opens_embedded_inside_MainWindow_and_returns_to_chat()
    {
        await using var h = await GuiTestHarness.CreateAsync();

        var settingsBtn = GuiTestHarness.FindById<Button>(h.Window, "OpenSettingsButton");
        GuiTestHarness.ClickButton(settingsBtn);

        Assert.True(h.ViewModel.IsSettingsOpen);
        Assert.False(h.ViewModel.IsChatVisible);
        Assert.False(h.ViewModel.IsSidebarShown);
        Assert.Equal(0, h.ViewModel.EffectiveSidebarWidth);
        var embeddedHost = h.Window.FindControl<Border>("EmbeddedSettingsHost");
        var chatGrid = h.Window.FindControl<Grid>("ChatGrid");
        Assert.NotNull(embeddedHost);
        Assert.NotNull(chatGrid);
        Assert.True(embeddedHost!.IsVisible);
        Assert.False(chatGrid!.IsVisible);

        var backBtn = GuiTestHarness.FindById<Button>(h.Window, "BackToChatButton");
        Assert.NotNull(backBtn);
        GuiTestHarness.ClickButton(backBtn);

        Assert.False(h.ViewModel.IsSettingsOpen);
        Assert.True(h.ViewModel.IsChatVisible);
        Assert.True(h.ViewModel.IsSidebarShown);
        Assert.True(h.ViewModel.EffectiveSidebarWidth > 0);
        Assert.False(embeddedHost.IsVisible);
        Assert.True(chatGrid.IsVisible);

        // Open standalone automation page (sidebar stays visible), then return via NewSessionButton.
        await h.ViewModel.OpenAutomationCommand.ExecuteAsync(null);
        GuiTestHarness.PumpUi();
        Assert.False(h.ViewModel.IsSettingsOpen);
        Assert.True(h.ViewModel.IsAutomationPageOpen);
        Assert.True(h.ViewModel.IsSidebarShown);

        var newSessionBtn = GuiTestHarness.FindById<Button>(h.Window, "NewSessionButton");
        GuiTestHarness.ClickButton(newSessionBtn);
        Assert.False(h.ViewModel.IsAutomationPageOpen);
        Assert.True(h.ViewModel.IsChatVisible);
    }

    [AvaloniaFact]
    public async Task T43_Resizing_sidebar_drawer_and_terminal_keeps_grid_tracks_auto_and_bindings_in_sync()
    {
        await using var h = await GuiTestHarness.CreateAsync();

        var workspaceGrid = h.Window.FindControl<Grid>("WorkspaceGrid")!;
        var sidebarHost = h.Window.FindControl<Border>("SidebarHost")!;
        var sidebar = h.Window.FindControl<SidebarView>("Sidebar")!;
        var chatGrid = h.Window.FindControl<Grid>("ChatGrid")!;
        var drawerHost = h.Window.FindControl<Border>("RightDrawerHost")!;
        var drawer = h.Window.FindControl<RightDrawerView>("RightDrawer")!;

        h.ViewModel.Layout.SidebarVisible = true;
        h.ViewModel.Layout.SidebarWidth = 360;
        GuiTestHarness.PumpUi();

        Assert.True(workspaceGrid.ColumnDefinitions[0].Width.IsAuto);
        Assert.Equal(360, h.ViewModel.EffectiveSidebarWidth);
        Assert.Equal(360, sidebar.Width);
        Assert.Equal(Avalonia.Layout.HorizontalAlignment.Left, sidebarHost.HorizontalAlignment);

        h.ViewModel.Layout.RightDrawerOpen = true;
        h.ViewModel.Layout.RightDrawerWidth = 480;
        GuiTestHarness.PumpUi();

        Assert.True(chatGrid.ColumnDefinitions[2].Width.IsAuto);
        Assert.Equal(480, h.ViewModel.Layout.RightDrawerAnimatedWidth);
        Assert.Equal(480, drawer.Width);
        Assert.Equal(Avalonia.Layout.HorizontalAlignment.Right, drawerHost.HorizontalAlignment);
    }

    [AvaloniaFact]
    public async Task T43_Input_theme_tokens_and_scrollable_sizes_are_configured()
    {
        await using var h = await GuiTestHarness.CreateAsync();

        var requiredTokens = new[]
        {
            "InputBg", "InputBgHover", "InputBgReadOnly",
            "InputBorder", "InputBorderHover", "InputFocusRing"
        };

        foreach (var variant in new[] { Avalonia.Styling.ThemeVariant.Light, Avalonia.Styling.ThemeVariant.Dark })
        {
            h.Window.RequestedThemeVariant = variant;
            GuiTestHarness.PumpUi();
            foreach (var key in requiredTokens)
            {
                var found = Avalonia.Application.Current!.TryFindResource(key, variant, out var value);
                Assert.True(found, $"Missing token {key} for {variant}");
                Assert.IsAssignableFrom<Avalonia.Media.IBrush>(value);
            }
        }

        var composerBox = h.Window.GetVisualDescendants()
            .OfType<TextBox>()
            .FirstOrDefault(tb => tb.Name == "ComposerBox");
        Assert.NotNull(composerBox);
        Assert.Equal(240, composerBox!.MaxHeight);

        var settingsBtn = GuiTestHarness.FindById<Button>(h.Window, "OpenSettingsButton");
        GuiTestHarness.ClickButton(settingsBtn);
        var has880Panel = h.Window.GetVisualDescendants()
            .OfType<StackPanel>()
            .Any(sp => Math.Abs(sp.MaxWidth - 880) < 0.1);
        Assert.True(has880Panel, "Expected Settings main content StackPanel with MaxWidth=880");
    }

    [AvaloniaFact]
    public async Task T45_Standalone_Plugins_Automation_Insights_keep_sidebar_visible()
    {
        await using var h = await GuiTestHarness.CreateAsync();

        var autoHost = h.Window.FindControl<Border>("AutomationWorkspaceHost");
        var pluginsHost = h.Window.FindControl<Border>("PluginsWorkspaceHost");
        var insightsHost = h.Window.FindControl<Border>("InsightsWorkspaceHost");
        var settingsHost = h.Window.FindControl<Border>("EmbeddedSettingsHost");
        Assert.NotNull(autoHost);
        Assert.NotNull(pluginsHost);
        Assert.NotNull(insightsHost);
        Assert.NotNull(settingsHost);

        // Automation
        await h.ViewModel.OpenAutomationCommand.ExecuteAsync(null);
        GuiTestHarness.PumpUi();
        Assert.True(h.ViewModel.IsAutomationPageOpen);
        Assert.False(h.ViewModel.IsSettingsOpen);
        Assert.True(h.ViewModel.IsSidebarShown);
        Assert.True(autoHost!.IsVisible);
        Assert.False(settingsHost!.IsVisible);

        // Plugins
        await h.ViewModel.OpenPluginsPageCommand.ExecuteAsync(null);
        GuiTestHarness.PumpUi();
        Assert.True(h.ViewModel.IsPluginsPageOpen);
        Assert.False(h.ViewModel.IsAutomationPageOpen);
        Assert.False(h.ViewModel.IsSettingsOpen);
        Assert.True(h.ViewModel.IsSidebarShown);
        Assert.True(pluginsHost!.IsVisible);
        Assert.False(autoHost.IsVisible);

        // Insights (requires optional Context Insights client plugin)
        h.ViewModel.ClientPlugins.Install(ZCode.Domain.Models.ClientPluginIds.ContextInsights);
        GuiTestHarness.PumpUi();
        await h.ViewModel.OpenInsightsPageCommand.ExecuteAsync(null);
        GuiTestHarness.PumpUi();
        Assert.True(h.ViewModel.IsInsightsPageOpen);
        Assert.False(h.ViewModel.IsPluginsPageOpen);
        Assert.False(h.ViewModel.IsSettingsOpen);
        Assert.True(h.ViewModel.IsSidebarShown);
        Assert.True(insightsHost!.IsVisible);
        Assert.False(pluginsHost.IsVisible);

        // Settings still hides sidebar
        await h.ViewModel.OpenSettingsAtCommand.ExecuteAsync("basics");
        GuiTestHarness.PumpUi();
        Assert.True(h.ViewModel.IsSettingsOpen);
        Assert.False(h.ViewModel.IsSidebarShown);
        Assert.True(settingsHost.IsVisible);

        // Close returns to chat and restores sidebar
        h.ViewModel.CloseSettings();
        GuiTestHarness.PumpUi();
        Assert.True(h.ViewModel.IsChatVisible);
        Assert.True(h.ViewModel.IsSidebarShown);
    }

    [AvaloniaFact]
    public async Task T46_ExtensionsCenterNamingAndMcpToolbarVisibility()
    {
        await using var h = await GuiTestHarness.CreateAsync();
        await h.ViewModel.OpenPluginsPageCommand.ExecuteAsync(null);
        GuiTestHarness.PumpUi();

        var sidebarBtn = h.Window.GetVisualDescendants()
            .OfType<Button>()
            .FirstOrDefault(b => Avalonia.Automation.AutomationProperties.GetAutomationId(b) == "SidebarPluginsButton");
        Assert.NotNull(sidebarBtn);
        var btnText = sidebarBtn!.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text).ToList();
        Assert.Contains("扩展中心", btnText);
        Assert.DoesNotContain("插件市场", btnText);

        var pluginsView = h.Window.GetVisualDescendants().OfType<PluginsWorkspaceView>().Single();
        var heading = pluginsView.GetVisualDescendants().OfType<TextBlock>().FirstOrDefault(t => t.Text == "扩展中心" && t.FontSize >= 18);
        Assert.NotNull(heading);
        Assert.Equal("扩展中心", heading!.Text);

        var embeddedMcp = pluginsView.GetVisualDescendants().OfType<McpSectionView>().Single();
        Assert.False(embeddedMcp.ShowTopToolbar);

        var segPills = pluginsView.GetVisualDescendants()
            .OfType<Button>()
            .Where(b => b.Classes.Contains("segPill"))
            .ToList();
        Assert.Equal(3, segPills.Count);

        h.ViewModel.Settings.Plugins.SelectSubTabCommand.Execute("plugins");
        GuiTestHarness.PumpUi();
        var pluginsWidths = segPills.Select(b => b.Bounds.Width).ToArray();
        var pluginsHeights = segPills.Select(b => b.Bounds.Height).ToArray();

        h.ViewModel.Settings.Plugins.SelectSubTabCommand.Execute("mcp");
        GuiTestHarness.PumpUi();
        Assert.Equal(pluginsWidths, segPills.Select(b => b.Bounds.Width).ToArray());
        Assert.Equal(pluginsHeights, segPills.Select(b => b.Bounds.Height).ToArray());

        h.ViewModel.Settings.Plugins.SelectSubTabCommand.Execute("skills");
        GuiTestHarness.PumpUi();
        Assert.Equal(pluginsWidths, segPills.Select(b => b.Bounds.Width).ToArray());
        Assert.Equal(pluginsHeights, segPills.Select(b => b.Bounds.Height).ToArray());

        // Skills editor now lives in Extensions Center (full CRUD, no Settings duplicate).
        var skillButtons = pluginsView.GetVisualDescendants()
            .OfType<Button>()
            .Select(b => b.Content as string)
            .Where(s => !string.IsNullOrEmpty(s))
            .ToHashSet();
        Assert.Contains("保存", skillButtons);
        Assert.Contains("启用/停用", skillButtons);

        // Settings no longer embeds a duplicate McpSectionView.
        await h.ViewModel.OpenSettingsAtCommand.ExecuteAsync("instructions");
        GuiTestHarness.PumpUi();
        var settingsView = h.Window.GetVisualDescendants().OfType<SettingsView>().Single();
        Assert.Empty(settingsView.GetVisualDescendants().OfType<McpSectionView>());
    }

    [AvaloniaFact]
    public async Task T47_Client_plugins_uninstall_reinstall_and_decision_config_ui()
    {
        await using var h = await GuiTestHarness.CreateAsync();

        var monitorPill = h.Window.GetVisualDescendants()
            .OfType<Border>()
            .FirstOrDefault(b => Avalonia.Automation.AutomationProperties.GetAutomationId(b) == "SystemMonitorPill");
        var insightsBtn = h.Window.GetVisualDescendants()
            .OfType<Button>()
            .FirstOrDefault(b => Avalonia.Automation.AutomationProperties.GetAutomationId(b) == "SidebarInsightsButton");
        Assert.NotNull(monitorPill);
        Assert.NotNull(insightsBtn);

        // Fresh start: ALL 4 native client plugins MUST default to uninstalled and inactive.
        Assert.False(h.ViewModel.IsSystemMonitorActive);
        Assert.False(h.ViewModel.IsContextInsightsActive);
        Assert.False(h.ViewModel.IsAutonomousDecisionActive);
        Assert.False(h.ViewModel.IsWebPreviewStudioActive);
        Assert.False(h.ViewModel.SystemMonitor.IsRunning);
        Assert.False(monitorPill!.IsEffectivelyVisible);
        Assert.False(insightsBtn!.IsEffectivelyVisible);

        // Stub destructive uninstall confirmation in headless mode so the modal does not block,
        // while still asserting that client-plugin uninstall invokes the confirmation gate.
        var confirmCalls = 0;
        h.ViewModel.Settings.Plugins.ConfirmAsync = (_, _) =>
        {
            confirmCalls++;
            return Task.FromResult(true);
        };

        // Open Extensions Center -> Unified Marketplace view and inspect 2-column grid & detail panel.
        await h.ViewModel.OpenPluginsPageCommand.ExecuteAsync(null);
        h.ViewModel.Settings.Plugins.OpenMarketplaceCommand.Execute(null);
        GuiTestHarness.PumpUi();

        Assert.True(h.ViewModel.Settings.Plugins.IsMarketplaceViewVisible);
        Assert.Equal(4, h.ViewModel.Settings.Plugins.NativeMarketplaceCount);

        var searchBox = GuiTestHarness.FindById<TextBox>(h.Window, "MarketplaceSearchBox");
        Assert.NotNull(searchBox);
        h.ViewModel.Settings.Plugins.MarketplaceSearchQuery = "监控";
        GuiTestHarness.PumpUi();
        Assert.Single(h.ViewModel.Settings.Plugins.FilteredMarketplaceItems);

        // Open detail panel on System Monitor card.
        var filteredSys = h.ViewModel.Settings.Plugins.FilteredMarketplaceItems[0];
        await h.ViewModel.Settings.Plugins.OpenPluginDetailCommand.ExecuteAsync(filteredSys);
        GuiTestHarness.PumpUi();
        Assert.True(h.ViewModel.Settings.Plugins.IsDetailPanelOpen);
        var detailPanel = GuiTestHarness.FindById<Border>(h.Window, "PluginDetailPanel");
        Assert.NotNull(detailPanel);
        Assert.True(detailPanel!.IsEffectivelyVisible);

        h.ViewModel.Settings.Plugins.CloseDetailPanelCommand.Execute(null);
        h.ViewModel.Settings.Plugins.MarketplaceSearchQuery = string.Empty;
        GuiTestHarness.PumpUi();

        // Install System Monitor & Context Insights from Marketplace → immediately visible in shell.
        var sysEntry = h.ViewModel.Settings.Plugins.Available
            .Single(a => a.ClientPluginId == ZCode.Domain.Models.ClientPluginIds.SystemMonitor);
        await h.ViewModel.Settings.Plugins.InstallEntryCommand.ExecuteAsync(sysEntry);
        var insightsEntry = h.ViewModel.Settings.Plugins.Available
            .Single(a => a.ClientPluginId == ZCode.Domain.Models.ClientPluginIds.ContextInsights);
        await h.ViewModel.Settings.Plugins.InstallEntryCommand.ExecuteAsync(insightsEntry);
        GuiTestHarness.PumpUi();

        Assert.True(h.ViewModel.IsSystemMonitorActive);
        Assert.True(h.ViewModel.IsContextInsightsActive);
        Assert.True(monitorPill.IsEffectivelyVisible);
        Assert.True(insightsBtn.IsEffectivelyVisible);

        // Install Autonomous Decision Gate from Marketplace → activates plugin & opens inline config panel.
        var decisionEntry = h.ViewModel.Settings.Plugins.Available
            .Single(a => a.ClientPluginId == ZCode.Domain.Models.ClientPluginIds.AutonomousDecision);
        await h.ViewModel.Settings.Plugins.InstallEntryCommand.ExecuteAsync(decisionEntry);
        GuiTestHarness.PumpUi();

        Assert.True(h.ViewModel.IsAutonomousDecisionActive);
        Assert.True(h.ViewModel.Settings.Plugins.IsDecisionConfigOpen);
        var configPanel = h.Window.GetVisualDescendants()
            .OfType<Border>()
            .FirstOrDefault(b => Avalonia.Automation.AutomationProperties.GetAutomationId(b) == "DecisionGateConfigPanel");
        Assert.NotNull(configPanel);
        Assert.True(configPanel!.IsEffectivelyVisible);

        // Uninstall System Monitor → hides topbar pill and stops polling.
        var sysRow = h.ViewModel.Settings.Plugins.InstalledUserPlugins
            .Single(p => p.Id == ZCode.Domain.Models.ClientPluginIds.SystemMonitor);
        await h.ViewModel.Settings.Plugins.UninstallPluginCommand.ExecuteAsync(sysRow);
        GuiTestHarness.PumpUi();

        Assert.Equal(1, confirmCalls);
        Assert.False(h.ViewModel.IsSystemMonitorActive);
        Assert.False(h.ViewModel.SystemMonitor.IsRunning);
        Assert.False(monitorPill.IsEffectivelyVisible);

        // Uninstall Context Insights while on Insights page → exits back to chat and hides sidebar nav.
        await h.ViewModel.OpenInsightsPageCommand.ExecuteAsync(null);
        GuiTestHarness.PumpUi();
        Assert.True(h.ViewModel.IsInsightsPageOpen);

        var insightsRow = h.ViewModel.Settings.Plugins.InstalledUserPlugins
            .Single(p => p.Id == ZCode.Domain.Models.ClientPluginIds.ContextInsights);
        await h.ViewModel.Settings.Plugins.UninstallPluginCommand.ExecuteAsync(insightsRow);
        GuiTestHarness.PumpUi();

        Assert.Equal(2, confirmCalls);
        Assert.False(h.ViewModel.IsContextInsightsActive);
        Assert.False(h.ViewModel.IsInsightsPageOpen);
        Assert.False(insightsBtn.IsEffectivelyVisible);

        // Install Web Preview Studio -> opens config panel, unlocks RightDrawer Dev Server tab & error-to-agent flow.
        await h.ViewModel.OpenPluginsPageCommand.ExecuteAsync(null);
        h.ViewModel.Settings.Plugins.OpenMarketplaceCommand.Execute(null);
        GuiTestHarness.PumpUi();

        var webPreviewEntry = h.ViewModel.Settings.Plugins.Available
            .Single(a => a.ClientPluginId == ZCode.Domain.Models.ClientPluginIds.WebPreviewStudio);
        await h.ViewModel.Settings.Plugins.InstallEntryCommand.ExecuteAsync(webPreviewEntry);
        GuiTestHarness.PumpUi();

        Assert.True(h.ViewModel.IsWebPreviewStudioActive);
        Assert.True(h.ViewModel.Settings.Plugins.IsWebPreviewConfigOpen);
        var webPreviewConfigPanel = h.Window.GetVisualDescendants()
            .OfType<Border>()
            .FirstOrDefault(b => Avalonia.Automation.AutomationProperties.GetAutomationId(b) == "WebPreviewStudioConfigPanel");
        Assert.NotNull(webPreviewConfigPanel);
        Assert.True(webPreviewConfigPanel!.IsEffectivelyVisible);

        // Open Web Preview right-drawer tab, reject non-loopback host, simulate console error -> send to Composer.
        h.ViewModel.CloseWorkspacePageCommand.Execute(null);
        h.ViewModel.OpenWebPreviewCommand.Execute(null);
        GuiTestHarness.PumpUi();
        Assert.True(h.ViewModel.IsWebPreviewPanelVisible);
        Assert.Contains(h.ViewModel.OpenRightDrawerTabs, t => t.Key == "webpreview");

        h.ViewModel.WebPreview.UrlInput = "https://example.com";
        h.ViewModel.WebPreview.NavigateCommand.Execute(null);
        GuiTestHarness.PumpUi();
        Assert.True(h.ViewModel.WebPreview.HasValidationError);

        h.ViewModel.WebPreview.UrlInput = "http://localhost:5173";
        h.ViewModel.WebPreview.NavigateCommand.Execute(null);
        h.ViewModel.UpdatePreviewConsoleErrors([
            new ZCode.Domain.Preview.HtmlPreviewConsoleError("error", "ReferenceError: foo is not defined", "app.js", 12, DateTimeOffset.UtcNow),
        ]);
        GuiTestHarness.PumpUi();
        Assert.True(h.ViewModel.ShowPreviewErrorBadge);

        h.ViewModel.SendPreviewErrorsToAgentCommand.Execute(null);
        GuiTestHarness.PumpUi();
        Assert.Contains("ReferenceError: foo is not defined", h.ViewModel.Composer.Text);

        // Uninstall Web Preview Studio -> closes webpreview tab and hides error badge cleanly.
        var webPreviewRow = h.ViewModel.Settings.Plugins.InstalledUserPlugins
            .Single(p => p.Id == ZCode.Domain.Models.ClientPluginIds.WebPreviewStudio);
        await h.ViewModel.Settings.Plugins.UninstallPluginCommand.ExecuteAsync(webPreviewRow);
        GuiTestHarness.PumpUi();

        Assert.Equal(3, confirmCalls);
        Assert.False(h.ViewModel.IsWebPreviewStudioActive);
        Assert.False(h.ViewModel.IsWebPreviewPanelVisible);
        Assert.DoesNotContain(h.ViewModel.OpenRightDrawerTabs, t => t.Key == "webpreview");
        Assert.False(h.ViewModel.ShowPreviewErrorBadge);
    }
}
