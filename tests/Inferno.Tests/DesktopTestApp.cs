using Avalonia;
using Avalonia.Headless;

[assembly: AvaloniaTestApplication(typeof(Inferno.Tests.DesktopTestApp))]

namespace Inferno.Tests;

/// <summary>
/// The headless session of these tests runs the desktop app's own
/// Application, so that its styles and resources (tokens, icons, the theme)
/// are there when a view is built. Without a desktop lifetime it starts no
/// window of its own.
/// </summary>
public static class DesktopTestApp
{
    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<Inferno.Client.App>().UseHeadless(new AvaloniaHeadlessPlatformOptions());
}
