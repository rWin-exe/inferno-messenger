using Android.App;
using Android.Runtime;
using Avalonia;
using Avalonia.Android;
using Avalonia.Media;
using Inferno.Client.Mobile;

namespace Inferno.Client.Android;

[Application(Label = "@string/app_name", Theme = "@style/MyTheme.NoActionBar")]
public class AndroidApplication : AvaloniaAndroidApplication<App>
{
    protected AndroidApplication(nint javaReference, JniHandleOwnership transfer)
        : base(javaReference, transfer)
    {
    }

    public override void OnCreate()
    {
        var config = Path.Combine(FilesDir!.AbsolutePath, "inferno");
        Environment.SetEnvironmentVariable("INFERNO_CONFIG_DIR", config);
        Inferno.Client.Services.Keychain.DeviceKeyProtector.Current =
            new Inferno.Client.Services.AndroidKeystoreProtector(config);
        Inferno.Client.Services.DeviceNaming.Model = DeviceModel();
        base.OnCreate();
    }

    /// <summary>"Google Pixel 8": what the owner recognises in the list of their devices.</summary>
    private static string? DeviceModel()
    {
        var model = global::Android.OS.Build.Model?.Trim();
        var maker = global::Android.OS.Build.Manufacturer?.Trim();
        if (string.IsNullOrEmpty(model))
        {
            return null;
        }

        if (string.IsNullOrEmpty(maker) || model.StartsWith(maker, StringComparison.OrdinalIgnoreCase))
        {
            return model;
        }

        return $"{char.ToUpperInvariant(maker[0])}{maker[1..]} {model}";
    }

    protected override AppBuilder CustomizeAppBuilder(AppBuilder builder) =>
        base.CustomizeAppBuilder(builder)
            .WithInterFont()
            .With(new FontManagerOptions
            {
                DefaultFamilyName = "avares://Avalonia.Fonts.Inter/Assets#Inter",
                FontFallbacks =
                [
                    new FontFallback
                    {
                        FontFamily = new FontFamily("avares://Inferno.Client/Assets#Noto Color Emoji")
                    },
                    new FontFallback { FontFamily = new FontFamily("sans-serif") }
                ]
            })
            .LogToTrace();
}
