using Avalonia.Controls;
using Avalonia.Threading;
using Microsoft.Extensions.DependencyInjection;
using Inferno.Client.Services;
using Inferno.Client.ViewModels;
using Inferno.Client.Mobile.Views;

namespace Inferno.Client.Mobile;

public sealed class MobileRootView : UserControl
{
    private readonly IServiceProvider _services;

    /// <summary>
    /// Holds the page: it gives up the room the on-screen keyboard covers,
    /// so fields and the message line stay above it. Android already shrinks
    /// the window (AdjustResize) and then nothing is covered; iOS does not.
    /// </summary>
    private readonly InputPaneAwareDecorator _page = new() { Behavior = InputPaneAwareBehavior.Resize };

    private LoginViewModel? _login;
    private ShellViewModel? _shell;

    public MobileRootView(IServiceProvider services)
    {
        _services = services;
        if (MobilePlatform.UsesSafeAreaPadding)
        {
            TopLevel.SetAutoSafeAreaPadding(this, true);
        }

        Content = _page;
        MobileAppState.ForegroundChanged += OnForegroundChanged;
        ShowLogin();
    }

    private void OnForegroundChanged(bool isForeground) =>
        _shell?.SetWindowActive(isForeground);

    private void ShowLogin()
    {
        if (_shell is not null)
        {
            _shell.SignedOut -= OnSignedOut;
            _shell.Dispose();
            _shell = null;
        }

        var login = _services.GetRequiredService<LoginViewModel>();
        login.QrScanner = MobilePlatform.QrScanner;
        login.UsesWelcomeStep = true;
        var view = new LoginView(login);
        _login = login;
        _page.Child = view;
        login.Authenticated += OnAuthenticated;
        // Android's back key steps back through the sign-in, like the
        // arrow at the top; the shell takes the key over once signed in.
        MobileBackNavigation.Handler = () =>
        {
            if (!login.CanGoBack || !login.BackCommand.CanExecute(null))
            {
                return false;
            }

            login.BackCommand.Execute(null);
            return true;
        };
        _ = login.OnOpenedAsync();
    }

    private void OnAuthenticated() =>
        Dispatcher.UIThread.Post(ShowShell);

    private void ShowShell()
    {
        if (_login is not null)
        {
            _login.Authenticated -= OnAuthenticated;
            _login = null;
        }

        var shell = _services.GetRequiredService<ShellViewModel>();
        var dialogs = _services.GetRequiredService<DialogService>();
        var viewer = _services.GetRequiredService<ScreenShareViewerViewModel>();
        var settings = _services.GetRequiredService<SettingsViewModel>();
        var admin = _services.GetRequiredService<AdminViewModel>();
        var search = _services.GetRequiredService<SearchViewModel>();
        var privateRoom = _services.GetRequiredService<PrivateRoomViewModel>();
        var manageRoom = _services.GetRequiredService<ManageRoomViewModel>();
        _shell = shell;
        shell.QrScanner = MobilePlatform.QrScanner;
        MobilePlatform.OnShellStarting(_services, shell);
        shell.SetWindowActive(MobileAppState.IsForeground);
        shell.SignedOut += OnSignedOut;
        _page.Child = new ShellView(shell, dialogs, viewer, settings, admin, search, privateRoom, manageRoom);
        _ = shell.InitializeAsync();
    }

    private void OnSignedOut() =>
        Dispatcher.UIThread.Post(ShowLogin);
}
