using Avalonia;
using Avalonia.iOS;
using Avalonia.Media;
using Foundation;
using UIKit;
using Inferno.Client.Mobile;

namespace Inferno.Client.iOS;

[Register("AppDelegate")]
public partial class AppDelegate : AvaloniaAppDelegate<App>
{
    public AppDelegate()
    {
        Environment.SetEnvironmentVariable("INFERNO_CONFIG_DIR", PrepareConfigDirectory());
        Inferno.Client.Services.Keychain.DeviceKeyProtector.Current = new Inferno.Client.Services.IosKeychainProtector();

        // "iPhone" or "iPad": the device's own name is no longer readable
        // without an entitlement, and the host name says nothing.
        Inferno.Client.Services.DeviceNaming.Model = UIDevice.CurrentDevice.Model;

        NSNotificationCenter.DefaultCenter.AddObserver(
            UIApplication.DidBecomeActiveNotification,
            _ => MobileAppState.SetForeground(true));
        NSNotificationCenter.DefaultCenter.AddObserver(
            UIApplication.WillResignActiveNotification,
            _ => MobileAppState.SetForeground(false));
    }

    /// <summary>
    /// Settings, the refresh token and the E2EE private keys live in
    /// Library/Application Support, not under Documents (File Sharing exposes
    /// that to any computer the phone trusts), and are kept out of iCloud and
    /// computer backups: a token or key cloned onto another phone breaks the
    /// session (rotation), and the keys belong to this device.
    /// </summary>
    private static string PrepareConfigDirectory()
    {
        var support = NSSearchPath.GetDirectories(
                          NSSearchPathDirectory.ApplicationSupportDirectory,
                          NSSearchPathDomain.User,
                          true).FirstOrDefault()
                      ?? throw new InvalidOperationException("iOS names no Application Support directory.");
        var target = Path.Combine(support, "Inferno");
        Directory.CreateDirectory(target);
        NSUrl.FromFilename(target).SetResource(NSUrl.IsExcludedFromBackupKey, NSNumber.FromBoolean(true));
        return target;
    }

    protected override AppBuilder CustomizeAppBuilder(AppBuilder builder) =>
        base.CustomizeAppBuilder(builder)
            .WithInterFont()
            .With(new iOSPlatformOptions
            {
                RenderingMode =
                [
                    iOSRenderingMode.Metal,
                    iOSRenderingMode.OpenGl
                ]
            })
            .With(new FontManagerOptions
            {
                DefaultFamilyName = "avares://Avalonia.Fonts.Inter/Assets#Inter",
                FontFallbacks =
                [
                    new FontFallback
                    {
                        FontFamily = new FontFamily("avares://Inferno.Client/Assets#Noto Color Emoji")
                    },
                    new FontFallback { FontFamily = new FontFamily("San Francisco") }
                ]
            })
            .LogToTrace();
}
