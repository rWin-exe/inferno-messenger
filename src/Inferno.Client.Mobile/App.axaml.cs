using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using Microsoft.Extensions.DependencyInjection;
using Inferno.Client.Localization;
using Inferno.Client.Services;
using Inferno.Client.ViewModels;

namespace Inferno.Client.Mobile;

public partial class App : Avalonia.Application
{
    private ServiceProvider? _services;

    public override void Initialize()
    {
        ThemeService.UsesMobileTypeScale = true;
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is not ISingleViewApplicationLifetime singleView)
        {
            base.OnFrameworkInitializationCompleted();
            return;
        }

        var paths = new AppPaths();
        ClientLog.Initialize(paths.LogFileTemplate);
        ClientLog.InstallExceptionBackstop();
        ClientProfile.EnsureCurrentFormat(paths);

        var services = new ServiceCollection();
        ConfigureServices(services);
        _services = services.BuildServiceProvider();

        var settings = _services.GetRequiredService<SettingsStore>();
        AppLocalization.SetLanguage(settings.Current.Language);
        _services.GetRequiredService<ThemeService>().Apply(settings.Current);
        _services.GetRequiredService<TrustedCertificateTracker>();

        // A tapped inferno: link or a QR code scanned with the camera app:
        // Android (the activity's intent filter) and iOS (CFBundleURLTypes)
        // hand it to Avalonia, which raises it as an activation, also when it
        // starts the app. It waits for the screen that takes it.
        _services.GetRequiredService<InviteLinkRouter>().ListenTo(this.TryGetFeature<IActivatableLifetime>());
        MobilePlatform.OnServicesReady(_services);
        QuickReplySender.AppStarted(_services);

        // A phone may end the app at any time once it is in the background:
        // what the encryption still holds back for a moment is saved then.
        var e2ee = _services.GetRequiredService<E2eeService>();
        MobileAppState.ForegroundChanged += foreground =>
        {
            if (!foreground)
            {
                _ = e2ee.FlushPendingAsync();
            }
        };

        singleView.MainView = new MobileRootView(_services);
        base.OnFrameworkInitializationCompleted();
    }

    /// <summary>The app's services; internal for the tests, which build the shell from the same container.</summary>
    internal static void ConfigureServices(IServiceCollection services)
    {
        services.AddSingleton<AppPaths>();
        services.AddSingleton<SettingsStore>();
        services.AddSingleton<SessionStore>();
        services.AddSingleton<AppSession>();
        services.AddSingleton<ServerTrust>();
        services.AddSingleton(sp => new TrustedCertificateTracker(
            sp.GetRequiredService<ServerTrust>(),
            sp.GetRequiredService<AppSession>(),
            sp.GetRequiredService<SettingsStore>(),
            action => Dispatcher.UIThread.Post(action)));
        services.AddSingleton(_ => new InviteLinkRouter(action => Dispatcher.UIThread.Post(action)));
        services.AddSingleton<InfernoApiClient>();
        services.AddSingleton<RealtimeClient>();
        services.AddSingleton(sp => new ServerHealthViewModel(
            sp.GetRequiredService<InfernoApiClient>(),
            sp.GetRequiredService<RealtimeClient>(),
            action => Dispatcher.UIThread.Post(action)));
        services.AddSingleton<AudioDeviceService>();
        services.AddSingleton<IConnectionCost, Inferno.Client.Mobile.Services.MobileConnectionCost>();
        services.AddSingleton<ImageThumbnailService>();
        services.AddSingleton<ScreenCaptureService>();
        services.AddSingleton<GlobalPushToTalkService>();
        services.AddSingleton<E2eeService>();
        services.AddSingleton<IVoiceE2eeCrypto>(sp => sp.GetRequiredService<E2eeService>());
        services.AddSingleton<IVoiceKeyTransport>(sp => sp.GetRequiredService<RealtimeClient>());
        services.AddSingleton<IVoiceEnvelopeStore, VoiceEnvelopeFileStore>();
        services.AddSingleton<VoiceE2eeManager>();
        services.AddSingleton<VoiceService>();
        services.AddSingleton<ThemeService>();
        services.AddSingleton<AudioSelfTestService>();
        services.AddSingleton<PasskeyClientService>();
        services.AddSingleton<DialogService>();
        services.AddSingleton<ClipboardService>();
        services.AddSingleton<DesktopNotificationService>();
        services.AddSingleton<AttachmentDownloadService>();

        services.AddTransient<LoginViewModel>();
        services.AddTransient<ShellViewModel>();
        services.AddTransient<ScreenShareViewerViewModel>();
        services.AddTransient<SettingsViewModel>();
        services.AddTransient<AdminViewModel>();
        services.AddTransient<SearchViewModel>();
        services.AddTransient<PrivateRoomViewModel>();
        services.AddTransient<ManageRoomViewModel>();
    }
}
