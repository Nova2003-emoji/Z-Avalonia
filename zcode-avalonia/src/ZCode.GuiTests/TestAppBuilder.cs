using Avalonia;
using Avalonia.Headless;
using TKCode.Arc;
using ZCode.App;

[assembly: AvaloniaTestApplication(typeof(ZCode.GuiTests.TestAppBuilder))]

namespace ZCode.GuiTests;

/// <summary>
/// Configures the real production <see cref="App"/> on Avalonia's headless platform so all real
/// theme tokens, control themes, Lucide icons, DataTemplates, and Arc highlighting load identically
/// to shipping builds.
/// </summary>
public static class TestAppBuilder
{
    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<ZCode.App.App>()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions
            {
                UseHeadlessDrawing = true,
            })
            .UseArc(arc => arc
                .UseArcControls(controls => controls
                    .UseButton()
                    .UseBadge()
                    .UseCard())
                .UseArcHighlighting());
}
