using Avalonia;
using Avalonia.Headless;

[assembly: AvaloniaTestApplication(typeof(Inferno.Client.Mobile.Tests.MobileTestApp))]

namespace Inferno.Client.Mobile.Tests;

/// <summary>
/// The headless session of these tests runs the mobile app's own
/// Application, so that its styles and resources (icons, brushes, the
/// theme) are there when a view is built. Without a single-view lifetime
/// the app starts nothing else.
/// </summary>
public static class MobileTestApp
{
    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions());
}
