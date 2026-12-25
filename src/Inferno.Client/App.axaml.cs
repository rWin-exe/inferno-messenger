using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using Microsoft.Extensions.DependencyInjection;
using Inferno.Client.Localization;
using Inferno.Client.Services;
using Inferno.Client.ViewModels;
using Inferno.Client.Views;

namespace Inferno.Client;

public partial class App : Application
{
    private ServiceProvider? _services;

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop)
        {
            base.OnFrameworkInitializationCompleted();
            return;
        }

        if (Program.StartupProblem is { } problem)
        {
            desktop.MainWindow = StartupProblemWindow(problem);
            base.OnFrameworkInitializationCompleted();
            return;
        }

        ClientLog.InstallExceptionBackstop();

        var services = new ServiceCollection();
        ConfigureServices(services);
        _services = services.BuildServiceProvider();
        var settings = _services.GetRequiredService<SettingsStore>();
        AppLocalization.SetLanguage(settings.Current.Language);
        _services.GetRequiredService<ThemeService>().Apply(settings.Current);
        _services.GetRequiredService<TrustedCertificateTracker>();

        desktop.ShutdownRequested += (_, _) => FlushKeysBeforeExit(_services);

        // A clicked invitation: on Windows and Linux the app is started with
        // the link, or a second start hands it over; macOS raises it as an
        // activation. It waits for the screen that takes it.
        var inviteLinks = _services.GetRequiredService<InviteLinkRouter>();
        if (InviteLinkRouter.LinkIn(desktop.Args) is { } startLink)
        {
            inviteLinks.Receive(startLink);
        }

        inviteLinks.ListenTo(this.TryGetFeature<IActivatableLifetime>(), () => BringToFront(desktop));
        ShowLogin(desktop);
        try
        {
            Program.InstanceLock?.WatchActivationRequests(link => Dispatcher.UIThread.Post(() =>
            {
                BringToFront(desktop);
                if (link is not null)
                {
                    inviteLinks.Receive(link);
                }
            }));
        }
        catch (Exception exception)
        {
            // Bringing the running window to the front when the app is
            // started a second time is a convenience. A machine out of file
            // watchers (inotify limits) must still be able to start it.
            ClientLog.Warning(exception, "Could not watch for activation requests; a second start will not bring this window to the front.");
        }
        base.OnFrameworkInitializationCompleted();
    }

    /// <summary>
    /// What the encryption still holds back for a moment (accepted devices,
    /// sender keys for the account vault) is saved before the process ends;
    /// bounded, so that a server that does not answer cannot hold the exit.
    /// </summary>
    internal static void FlushKeysBeforeExit(IServiceProvider? services)
    {
        if (services?.GetService<E2eeService>() is not { } e2ee)
        {
            return;
        }

        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            Task.Run(() => e2ee.FlushPendingAsync(timeout.Token)).Wait(TimeSpan.FromSeconds(4));
        }
        catch (Exception exception)
        {
            ClientLog.Warning(exception, "Could not save the pending keys before exiting.");
        }

        e2ee.StopWriting();
    }

    /// <summary>A plain window that says why Inferno cannot start, with a button to close it.</summary>
    private static Window StartupProblemWindow(string message)
    {
        var close = new Button
        {
            Content = AppLocalization.Translate("Schließen"),
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right
        };
        var window = new Window
        {
            Title = "Inferno",
            Width = 560,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterScreen,
            Content = new StackPanel
            {
                Margin = new Avalonia.Thickness(24),
                Spacing = 18,
                Children =
                {
                    new SelectableTextBlock { Text = message, TextWrapping = Avalonia.Media.TextWrapping.Wrap },
                    close
                }
            }
        };
        close.Click += (_, _) => window.Close();
        return window;
    }

    private static void BringToFront(IClassicDesktopStyleApplicationLifetime desktop)
    {
        var window = desktop.MainWindow;
        if (window is null)
        {
            return;
        }

        window.Show();
        if (window.WindowState == WindowState.Minimized)
        {
            window.WindowState = WindowState.Normal;
        }

        window.Activate();
    }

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
        services.AddSingleton<IConnectionCost, UnmeteredConnection>();
        services.AddSingleton<ImageThumbnailService>();
        services.AddSingleton<ScreenCaptureService>();
        services.AddSingleton<WindowCaptureService>();
        services.AddSingleton<GlobalPushToTalkService>();
        services.AddSingleton<ThemeService>();
        services.AddSingleton<E2eeService>();
        services.AddSingleton<IVoiceE2eeCrypto>(sp => sp.GetRequiredService<E2eeService>());
        services.AddSingleton<IVoiceKeyTransport>(sp => sp.GetRequiredService<RealtimeClient>());
        services.AddSingleton<IVoiceEnvelopeStore, VoiceEnvelopeFileStore>();
        services.AddSingleton<VoiceE2eeManager>();
        services.AddSingleton<VoiceService>();
        services.AddSingleton<PasskeyClientService>();
        services.AddSingleton<DialogService>();
        services.AddSingleton<ClipboardService>();
        services.AddSingleton<DesktopNotificationService>();
        services.AddSingleton<AttachmentDownloadService>();
        services.AddSingleton<AudioSelfTestService>();

        services.AddTransient<LoginViewModel>();
        services.AddTransient<LoginWindow>();
        services.AddTransient<ShellViewModel>();
        services.AddTransient<ShellWindow>();
        services.AddTransient<SettingsViewModel>();
        services.AddTransient<SettingsView>();
        services.AddTransient<AdminViewModel>();
        services.AddTransient<AdminView>();
        services.AddTransient<PrivateRoomViewModel>();
        services.AddTransient<PrivateRoomView>();
        services.AddTransient<ManageRoomViewModel>();
        services.AddTransient<ManageRoomView>();
        services.AddTransient<ScreenShareViewerViewModel>();
        services.AddTransient<ScreenShareViewerWindow>();
        services.AddTransient<ScreenShareSetupViewModel>();
        services.AddTransient<ScreenShareSetupView>();
        services.AddTransient<SearchViewModel>();
        services.AddTransient<SearchView>();
    }

    private void ShowLogin(IClassicDesktopStyleApplicationLifetime desktop)
    {
        if (_services is null)
        {
            return;
        }

        var loginWindow = _services.GetRequiredService<LoginWindow>();
        var loginViewModel = loginWindow.ViewModel;
        var previous = desktop.MainWindow;

        loginViewModel.Authenticated += () => ShowShell(desktop, loginWindow);
        desktop.MainWindow = loginWindow;
        loginWindow.Show();
        previous?.Close();
    }

    private void ShowShell(IClassicDesktopStyleApplicationLifetime desktop, LoginWindow loginWindow)
    {
        if (_services is null)
        {
            return;
        }

        var shellWindow = _services.GetRequiredService<ShellWindow>();
        var shellViewModel = shellWindow.ViewModel;
        shellViewModel.SignedOut += () => ShowLogin(desktop);

        desktop.MainWindow = shellWindow;
        shellWindow.Show();
        loginWindow.Close();
        _ = shellViewModel.InitializeAsync();
    }
}
