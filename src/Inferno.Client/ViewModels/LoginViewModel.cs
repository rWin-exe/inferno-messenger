using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Inferno.Client.Localization;
using Inferno.Client.Services;
using Inferno.Shared;
using Inferno.Shared.Contracts;

namespace Inferno.Client.ViewModels;

public partial class LoginViewModel(
    AppSession session,
    InfernoApiClient api,
    RealtimeClient realtime,
    ServerTrust trust,
    SettingsStore settingsStore,
    SessionStore sessionStore,
    PasskeyClientService passkeys,
    InviteLinkRouter inviteLinks) : ViewModelBase, IInviteLinkScreen
{
    private bool _opened;

    /// <summary>
    /// The next attempt at the stored session after the server could not be reached: the app
    /// keeps trying (a phone often starts without network) until it gets through, the user signs
    /// in by hand or picks another server.
    /// </summary>
    private CancellationTokenSource? _restoreRetry;
    private int _restoreAttempts;

    internal static readonly TimeSpan[] RestoreRetryDelays =
    [
        TimeSpan.FromSeconds(2),
        TimeSpan.FromSeconds(5),
        TimeSpan.FromSeconds(10),
        TimeSpan.FromSeconds(20),
        TimeSpan.FromSeconds(30)
    ];

    /// <summary>The wait before the next attempt; replaceable in tests.</summary>
    internal Func<TimeSpan, CancellationToken, Task> RestoreRetryDelay { get; set; } = Task.Delay;

    public const string RestoreRetryText = "Neuer Versuch in wenigen Sekunden …";

    [ObservableProperty]
    public partial string ServerUrl { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string Username { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string Password { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string DisplayName { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string InviteCode { get; set; } = string.Empty;

    /// <summary>
    /// The server has no account yet: the first one becomes the
    /// administrator and needs the setup code from the server's log in
    /// place of an invite code.
    /// </summary>
    [ObservableProperty]
    public partial bool IsSetupRequired { get; set; }

    [ObservableProperty]
    public partial string TotpCode { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool RequiresTwoFactor { get; set; }

    [ObservableProperty]
    public partial bool IsRegisterMode { get; set; }

    [ObservableProperty]
    public partial bool RememberMe { get; set; } = true;

    /// <summary>
    /// The server, its key and the code came from an invitation: the account
    /// step only asks for a name and a password.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ModeSubtitle))]
    public partial bool HasAppliedInvite { get; set; }

    /// <summary>
    /// Where the sign-in stands: the welcome (phones only), the server, the
    /// account. An invitation fills in the server and goes straight to the
    /// account; a known server starts there.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsWelcomeStep), nameof(IsServerStep), nameof(IsAccountStep), nameof(CanGoBack))]
    public partial LoginStep Step { get; set; } = LoginStep.Server;

    /// <summary>The phone app starts with a welcome; the desktop shows its welcome beside the form.</summary>
    public bool UsesWelcomeStep { get; set; }

    public bool IsWelcomeStep => Step == LoginStep.Welcome;
    public bool IsServerStep => Step == LoginStep.Server;
    public bool IsAccountStep => Step == LoginStep.Account;
    public bool CanGoBack => Step == LoginStep.Account || (Step == LoginStep.Server && UsesWelcomeStep);

    /// <summary>The server in one line on the account step: its name once known, else its address.</summary>
    public string ServerTitle => !string.IsNullOrWhiteSpace(ServerName)
        ? ServerName!
        : TryBuildUri(ServerUrl, out var uri) ? uri.Authority : ServerUrl;

    /// <summary>
    /// The question whether to trust a server key: a server new to this
    /// device, or one that shows another key than before. Null when there is
    /// nothing to decide.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPendingTrust))]
    public partial string? PendingTrustText { get; set; }

    /// <summary>The key differs from the pinned one (a warning, not a first meeting).</summary>
    [ObservableProperty]
    public partial bool PendingTrustIsChange { get; set; }

    /// <summary>The key the server shows, in two lines of hex pairs to compare.</summary>
    [ObservableProperty]
    public partial string? PendingTrustFingerprint { get; set; }

    /// <summary>For a changed key: the one pinned before.</summary>
    [ObservableProperty]
    public partial string? PendingTrustPreviousFingerprint { get; set; }

    public bool HasPendingTrust => !string.IsNullOrEmpty(PendingTrustText);

    private (Uri Server, string Fingerprint, Func<Task> Retry)? _pendingTrust;

    /// <summary>Reads a QR code with the camera (set where there is one): an invitation to scan.</summary>
    public Func<Task<string?>>? QrScanner
    {
        get;
        set
        {
            field = value;
            OnPropertyChanged(nameof(CanScanInvite));
        }
    }

    public bool CanScanInvite => QrScanner is not null;

    private bool _applyingInvite;

    /// <summary>The stored address is put in place, not pasted.</summary>
    private bool _restoringServerUrl;

    [ObservableProperty]
    public partial bool IsBusy { get; set; }

    [ObservableProperty]
    public partial string? ErrorMessage { get; set; }

    [ObservableProperty]
    public partial string? StatusMessage { get; set; }

    [ObservableProperty]
    public partial string? ServerName { get; set; }

    /// <summary>Who can join: open, by invitation, or not set up yet.</summary>
    [ObservableProperty]
    public partial string? ServerMeta { get; set; }

    /// <summary>The server's version, for the tooltip on its card.</summary>
    [ObservableProperty]
    public partial string? ServerVersion { get; set; }

    [ObservableProperty]
    public partial bool ServerReachable { get; set; }

    [ObservableProperty]
    public partial bool ShowAdvanced { get; set; }

    [ObservableProperty]
    public partial string PasskeyStatus { get; set; } = string.Empty;

    /// <summary>
    /// The passkey was verified in the browser; the session is released only
    /// for the six-digit code the browser shows (see
    /// <see cref="ConfirmPasskeyCodeAsync"/>).
    /// </summary>
    [ObservableProperty]
    public partial bool IsPasskeyCodeRequired { get; set; }

    [ObservableProperty]
    public partial string PasskeyCode { get; set; } = string.Empty;

    private PendingPasskeySignIn? _pendingPasskey;

    public event Action? Authenticated;

    public bool HasError => !string.IsNullOrWhiteSpace(ErrorMessage);

    public bool IsLoginMode => !IsRegisterMode;

    public bool HasPasskeyStatus => !string.IsNullOrWhiteSpace(PasskeyStatus);

    public bool CanPasskeyLogin =>
        !IsBusy &&
        !IsRegisterMode &&
        !IsPasskeyCodeRequired &&
        !string.IsNullOrWhiteSpace(ServerUrl) &&
        !string.IsNullOrWhiteSpace(Username);

    public bool CanConfirmPasskeyCode =>
        !IsBusy &&
        IsPasskeyCodeRequired &&
        PasskeyCode.Count(char.IsAsciiDigit) == 6;

    public bool CanSubmit =>
        !IsBusy &&
        !string.IsNullOrWhiteSpace(ServerUrl) &&
        !string.IsNullOrWhiteSpace(Username) &&
        !string.IsNullOrWhiteSpace(Password) &&
        (!RequiresTwoFactor || !string.IsNullOrWhiteSpace(TotpCode)) &&
        (!IsRegisterMode || !string.IsNullOrWhiteSpace(DisplayName));

    public string SubmitText => AppLocalization.Translate(
        IsBusy ? "Verbinde …"
        : !IsRegisterMode ? "Anmelden"
        : IsSetupRequired ? "Admin-Konto erstellen"
        : "Konto erstellen");

    public string ModeTitle => AppLocalization.Translate(
        !IsRegisterMode ? "Willkommen zurück"
        : IsSetupRequired ? "Server einrichten"
        : "Neu in der Crew");

    public string ModeSubtitle => AppLocalization.Translate(
        !IsRegisterMode ? "Melde dich an und spring direkt ins Gespräch."
        : IsSetupRequired ? "Du bist als Erstes hier: Dein Konto wird das Admin-Konto."
        : HasAppliedInvite ? "Deine Einladung ist eingetragen. Such dir nur noch einen Namen und ein Passwort aus."
        : "Such dir einen Namen aus. Den Einladungscode hast du mit der Einladung bekommen.");

    public async Task OnOpenedAsync()
    {
        if (_opened)
        {
            return;
        }

        _opened = true;

        var settings = settingsStore.Current;
        _restoringServerUrl = true;
        try
        {
            ServerUrl = settings.ServerUrl;
        }
        finally
        {
            _restoringServerUrl = false;
        }
        Username = settings.LastUsername;
        RememberMe = settings.RememberMe;
        Step = !string.IsNullOrWhiteSpace(ServerUrl)
            ? LoginStep.Account
            : UsesWelcomeStep ? LoginStep.Welcome : LoginStep.Server;

        await TryAutoLoginAsync(settings);
        if (settingsStore.UnreadableCopy is { } copy && string.IsNullOrEmpty(ErrorMessage))
        {
            // Said here as well as in the main window: with the settings
            // gone there is no server address, so this window is what opens.
            ErrorMessage = UnreadableSettingsMessage(copy);
        }

        if (ClientProfile.SetAsideFolder is { } aside && string.IsNullOrEmpty(ErrorMessage))
        {
            StatusMessage = AppLocalization.Format(ClientProfile.StartedOverText, Path.GetFileName(aside));
        }

        // Only now: a link the app was started with goes to the main window
        // if the stored session signed in, and applied here it would have
        // raced that sign-in.
        if (!session.IsAuthenticated)
        {
            inviteLinks.Attach(this);
        }
    }

    /// <summary>
    /// An invitation link the system opened (<see cref="InviteLinkRouter"/>),
    /// taken over as if it had been pasted (<see cref="ApplyInviteAsync"/>):
    /// it trusts the key only where this device trusts none yet, and it sends
    /// nothing but the look at the server. The account is created with the
    /// button, as always.
    /// </summary>
    public Task OpenInviteLinkAsync(string text)
    {
        if (InviteLinkRoute.For(text, signedInServer: null).Link is not { } link)
        {
            ErrorMessage = AppLocalization.Translate(NoInvitationLinkText);
            return Task.CompletedTask;
        }

        AutoProbe = ApplyInviteAsync(link);
        return AutoProbe;
    }

    public const string NoInvitationLinkText = "Dieser Link ist keine Einladung zu einem Inferno-Server.";

    internal static string UnreadableSettingsMessage(string copy) => copy.Length == 0
        ? AppLocalization.Translate(SettingsStore.UnreadableLostText)
        : AppLocalization.Format(SettingsStore.UnreadableText, copy);

    /// <summary>From the welcome to the server, or back from the account to change the server.</summary>
    [RelayCommand]
    private void ShowServerStep()
    {
        if (IsBusy)
        {
            return;
        }

        StopRestoreRetry();
        ErrorMessage = null;
        StatusMessage = null;
        EndPasskeyCode();
        Step = LoginStep.Server;
    }

    /// <summary>"I already have an account": straight to signing in where the server is known.</summary>
    [RelayCommand]
    private void ShowSignIn()
    {
        if (IsBusy)
        {
            return;
        }

        IsRegisterMode = false;
        ErrorMessage = null;
        Step = string.IsNullOrWhiteSpace(ServerUrl) ? LoginStep.Server : LoginStep.Account;
    }

    [RelayCommand]
    private void Back()
    {
        if (IsBusy)
        {
            return;
        }

        ErrorMessage = null;
        StatusMessage = null;
        EndPasskeyCode();
        ClearPendingTrust();
        Step = Step == LoginStep.Account || !UsesWelcomeStep ? LoginStep.Server : LoginStep.Welcome;
    }

    /// <summary>
    /// "Paste invitation" on a phone: the invitation from the clipboard, if
    /// there is one, else the server step with a hint.
    /// </summary>
    public async Task PasteInviteAsync(string? clipboardText)
    {
        if (IsBusy)
        {
            return;
        }

        if (clipboardText is not null && InviteLink.TryParse(clipboardText.Trim(), out var link) && link is not null)
        {
            AutoProbe = ApplyInviteAsync(link);
            await AutoProbe;
            return;
        }

        Step = LoginStep.Server;
        ErrorMessage = AppLocalization.Translate(NoInviteInClipboardText);
    }

    public const string NoInviteInClipboardText =
        "In der Zwischenablage ist keine Einladung. Kopiere den Einladungslink, den du bekommen hast, oder gib die Serveradresse ein.";

    [RelayCommand]
    private void ToggleMode()
    {
        if (IsBusy)
        {
            return;
        }

        IsRegisterMode = !IsRegisterMode;
        EndPasskeyCode();
        ErrorMessage = null;
        StatusMessage = null;
    }

    [RelayCommand]
    private async Task ConnectAsync()
    {
        if (IsBusy)
        {
            return;
        }

        StopRestoreRetry();
        ErrorMessage = null;
        StatusMessage = null;

        if (!TryBuildServerUri(out var serverUri, out var urlError))
        {
            ErrorMessage = urlError;
            return;
        }

        if (string.IsNullOrWhiteSpace(Username) || string.IsNullOrWhiteSpace(Password))
        {
            ErrorMessage = AppLocalization.Translate("Bitte gib Benutzername und Passwort ein.");
            return;
        }

        if (IsRegisterMode && string.IsNullOrWhiteSpace(DisplayName))
        {
            ErrorMessage = AppLocalization.Translate("Bitte wähle einen Anzeigenamen.");
            return;
        }

        IsBusy = true;
        NotifyBusyChanged();

        try
        {
            var settings = settingsStore.Current;
            ConfigureTrust(serverUri, settings, storedFingerprint: null);
            api.Configure(serverUri);

            StatusMessage = AppLocalization.Translate("Server wird geprüft …");
            var serverInfo = await api.GetServerInfoAsync();
            ApplyServerInfo(serverInfo, serverUri, settings);

            if (serverInfo.SetupRequired && !IsRegisterMode)
            {
                // Title and fields now say what to do: set up the server.
                IsRegisterMode = true;
                StatusMessage = null;
                return;
            }

            AuthResponse auth;
            if (IsRegisterMode)
            {
                auth = await api.RegisterAsync(new RegisterRequest(
                    Username.Trim(),
                    DisplayName.Trim(),
                    Password,
                    string.IsNullOrWhiteSpace(InviteCode) ? null : InviteCode.Trim()));
            }
            else
            {
                auth = await api.LoginAsync(new LoginRequest(
                    Username.Trim(),
                    Password,
                    RequiresTwoFactor || !string.IsNullOrWhiteSpace(TotpCode) ? TotpCode.Trim() : null));
            }

            RequiresTwoFactor = false;
            TotpCode = string.Empty;
            CompleteAuthentication(auth, serverInfo, serverUri, settings);
        }
        catch (ApiException exception) when (exception.Code == "totp_required")
        {
            RequiresTwoFactor = true;
            ErrorMessage = AppLocalization.Translate("Bitte gib den Code aus deiner Authenticator-App ein.");
            StatusMessage = null;
            OnPropertyChanged(nameof(CanSubmit));
        }
        catch (ApiException exception) when (exception.Code == "totp_invalid")
        {
            RequiresTwoFactor = true;
            ErrorMessage = ErrorMessages.ForCode("totp_invalid");
            StatusMessage = null;
            OnPropertyChanged(nameof(CanSubmit));
        }
        catch (Exception exception)
        {
            ClientLog.Warning(exception, "Sign-in or registration failed.");
            StatusMessage = null;
            if (!OfferTrust(exception, serverUri, ConnectAsync))
            {
                ErrorMessage = DescribeFailure(exception);
            }
        }
        finally
        {
            IsBusy = false;
            NotifyBusyChanged();
        }
    }

    [RelayCommand]
    private async Task LoginWithPasskeyAsync()
    {
        if (IsBusy || IsRegisterMode)
        {
            return;
        }

        StopRestoreRetry();

        if (string.IsNullOrWhiteSpace(Username))
        {
            ErrorMessage = AppLocalization.Translate("Bitte gib deinen Benutzernamen ein.");
            return;
        }
        if (!TryBuildServerUri(out var serverUri, out var urlError))
        {
            ErrorMessage = urlError;
            return;
        }

        ErrorMessage = null;
        PasskeyStatus = string.Empty;
        EndPasskeyCode();
        IsBusy = true;
        NotifyBusyChanged();
        try
        {
            var settings = settingsStore.Current;
            ConfigureTrust(serverUri, settings, storedFingerprint: null);
            api.Configure(serverUri);
            StatusMessage = AppLocalization.Translate("Server wird geprüft …");
            var serverInfo = await api.GetServerInfoAsync();
            ApplyServerInfo(serverInfo, serverUri, settings);

            var ceremony = await passkeys.BeginLoginAsync(Username.Trim());
            passkeys.OpenBrowser(passkeys.BrowserUrl(ceremony));
            StatusMessage = AppLocalization.Translate("Bestätige den Passkey im Browser …");
            var status = await passkeys.WaitForStatusAsync(ceremony, registration: false);
            if (status is { State: "confirm" })
            {
                // The browser shows a code now; only this app learns the
                // session by typing it.
                _pendingPasskey = new PendingPasskeySignIn(ceremony, serverInfo, serverUri);
                IsPasskeyCodeRequired = true;
                StatusMessage = AppLocalization.Translate("Gib den sechsstelligen Code ein, den der Browser jetzt anzeigt.");
                return;
            }

            if (status?.Auth is null)
            {
                ErrorMessage = AppLocalization.Translate(status?.Message ?? "Die Passkey-Anmeldung wurde nicht abgeschlossen.");
                StatusMessage = null;
                return;
            }

            CompleteAuthentication(status.Auth, serverInfo, serverUri, settings);
        }
        catch (Exception exception)
        {
            ClientLog.Warning(exception, "Passkey sign-in failed.");
            ErrorMessage = DescribeFailure(exception);
            StatusMessage = null;
        }
        finally
        {
            IsBusy = false;
            NotifyBusyChanged();
        }
    }

    [RelayCommand]
    private async Task ConfirmPasskeyCodeAsync()
    {
        if (IsBusy || _pendingPasskey is not { } pending || !CanConfirmPasskeyCode)
        {
            return;
        }

        ErrorMessage = null;
        IsBusy = true;
        NotifyBusyChanged();
        try
        {
            var auth = await api.ClaimPasskeyLoginAsync(
                pending.Ceremony.CeremonyId,
                pending.Ceremony.PollSecret,
                PasskeyCode);
            EndPasskeyCode();
            CompleteAuthentication(auth, pending.ServerInfo, pending.ServerUri, settingsStore.Current);
        }
        catch (ApiException exception) when (exception.Code == "passkey_code_invalid")
        {
            ErrorMessage = ErrorMessages.ForCode(exception.Code);
            PasskeyCode = string.Empty;
        }
        catch (Exception exception)
        {
            // Expired, or too many wrong codes: the ceremony is gone.
            ClientLog.Warning(exception, "Passkey sign-in could not be confirmed.");
            EndPasskeyCode();
            ErrorMessage = DescribeFailure(exception);
            StatusMessage = null;
        }
        finally
        {
            IsBusy = false;
            NotifyBusyChanged();
        }
    }

    [RelayCommand]
    private void CancelPasskeyCode()
    {
        EndPasskeyCode();
        StatusMessage = null;
    }

    private void EndPasskeyCode()
    {
        _pendingPasskey = null;
        PasskeyCode = string.Empty;
        IsPasskeyCodeRequired = false;
    }

    private sealed record PendingPasskeySignIn(PasskeyCeremonyDto Ceremony, ServerInfoDto ServerInfo, Uri ServerUri);

    /// <summary>
    /// Looks at the server: its key, its name and who can join. One look at
    /// a time: a second one (Enter while a pasted address is being looked
    /// at) waits for the first instead of asking about the key twice.
    /// </summary>
    [RelayCommand]
    private Task ProbeServerAsync()
    {
        // An invitation typed into the server field rather than pasted.
        if (!IsBusy && InviteLink.TryParse(ServerUrl, out var typed) && typed is not null)
        {
            AutoProbe = ApplyInviteAsync(typed);
            return AutoProbe;
        }

        lock (_probeLock)
        {
            if (_probeInFlight is { IsCompleted: false } running)
            {
                return running;
            }

            _probeStarts++;
            _probeInFlight = LookAtServerAsync();
            return _probeInFlight;
        }
    }

    private readonly Lock _probeLock = new();
    private Task? _probeInFlight;
    private int _probeStarts;

    private async Task LookAtServerAsync()
    {
        if (IsBusy)
        {
            return;
        }

        if (!TryBuildServerUri(out var serverUri, out var error))
        {
            ErrorMessage = error;
            return;
        }

        ErrorMessage = null;
        IsBusy = true;
        NotifyBusyChanged();
        StatusMessage = AppLocalization.Translate("Server wird geprüft …");

        try
        {
            var settings = settingsStore.Current;
            ConfigureTrust(serverUri, settings, storedFingerprint: null);
            api.Configure(serverUri);
            var info = await api.GetServerInfoAsync();
            ApplyServerInfo(info, serverUri, settings);

            // The card on the account step shows the server and that it answers.
            StatusMessage = null;
            Step = LoginStep.Account;
        }
        catch (Exception exception)
        {
            ClientLog.Information("Server probe failed: {Message}", exception.Message);
            StatusMessage = null;
            ServerReachable = false;
            if (!OfferTrust(exception, serverUri, ProbeServerAsync))
            {
                ErrorMessage = DescribeFailure(exception);
            }

            // The question about the key or the error belongs to the server.
            if (Step == LoginStep.Welcome)
            {
                Step = LoginStep.Server;
            }
        }
        finally
        {
            IsBusy = false;
            NotifyBusyChanged();
        }
    }

    private async Task TryAutoLoginAsync(AppSettings settings)
    {
        if (!settings.RememberMe)
        {
            return;
        }

        // A reply from a notification may be using the stored session right
        // now (on a phone, in this process); its refresh comes first.
        using var storedSession = await StoredSessionGate.EnterAsync();
        var stored = sessionStore.Load();
        if (stored is null)
        {
            return;
        }

        if (!TryBuildUri(stored.ServerUrl, out var serverUri))
        {
            return;
        }

        IsBusy = true;
        StatusMessage = AppLocalization.Translate("Letzte Sitzung wird wiederhergestellt …");
        NotifyBusyChanged();

        try
        {
            ConfigureTrust(serverUri, settings, stored.CertificateFingerprint);
            api.Configure(serverUri);
            var serverInfo = await api.GetServerInfoAsync();
            ApplyServerInfo(serverInfo, serverUri, settings);

            var auth = await api.RefreshSessionAsync(stored.RefreshToken);
            session.Set(auth, serverInfo, serverUri, trust.ObservedFingerprint ?? stored.CertificateFingerprint);
            realtime.Configure(serverUri);

            settings.ServerUrl = serverUri.GetLeftPart(UriPartial.Authority);
            settings.LastUsername = auth.User.Username;
            settings.RememberMe = true;
            settingsStore.Save(settings);
            session.PersistAcrossRestarts = true;
            sessionStore.Save(session.CreatePersistedSession());

            StatusMessage = AppLocalization.Translate("Angemeldet.");
            SignedIn();
        }
        catch (ApiException exception) when (InfernoApiClient.IsSessionEndingCode(exception.Code))
        {
            // Only when the server says so. A 401 or 403 from a proxy or
            // gateway in front of it (away from the VPN, say) is no reason
            // to throw the stored sign-in away.
            sessionStore.Clear();
            StatusMessage = null;
            ErrorMessage = AppLocalization.Translate("Deine gespeicherte Sitzung ist abgelaufen. Bitte melde dich erneut an.");
        }
        catch (Exception exception)
        {
            ClientLog.Warning(exception, "Restoring the saved session failed.");
            StatusMessage = null;
            if (!OfferTrust(exception, serverUri, () => TryAutoLoginAsync(settingsStore.Current)))
            {
                ErrorMessage = DescribeFailure(exception);
                if (IsWorthRetrying(exception) && trust.LastMismatch is null)
                {
                    StatusMessage = AppLocalization.Translate(RestoreRetryText);
                    ScheduleRestoreRetry();
                }
            }
        }
        finally
        {
            IsBusy = false;
            NotifyBusyChanged();
        }
    }

    private void CompleteAuthentication(
        AuthResponse auth,
        ServerInfoDto serverInfo,
        Uri serverUri,
        AppSettings settings)
    {
        var fingerprint = trust.ObservedFingerprint;
        session.Set(auth, serverInfo, serverUri, fingerprint);
        realtime.Configure(serverUri);

        settings.ServerUrl = serverUri.GetLeftPart(UriPartial.Authority);
        settings.LastUsername = auth.User.Username;
        settings.RememberMe = RememberMe;

        if (!string.IsNullOrWhiteSpace(fingerprint))
        {
            var authority = serverUri.Authority;
            settings.TrustedFingerprints[authority] = fingerprint;
        }

        settingsStore.Save(settings);

        session.PersistAcrossRestarts = RememberMe;
        if (RememberMe)
        {
            sessionStore.Save(session.CreatePersistedSession());
        }
        else
        {
            sessionStore.Clear();
        }

        Password = string.Empty;
        StatusMessage = AppLocalization.Translate("Angemeldet.");
        SignedIn();
    }

    /// <summary>
    /// Links wait for the main window from now on: this screen is about to
    /// go, and one applied here would be lost with it.
    /// </summary>
    private void SignedIn()
    {
        StopRestoreRetry();
        inviteLinks.Detach(this);
        Authenticated?.Invoke();
    }

    private void ApplyServerInfo(ServerInfoDto info, Uri serverUri, AppSettings settings)
    {
        ServerName = info.Name;
        IsSetupRequired = info.SetupRequired;
        if (info.SetupRequired)
        {
            // Nobody can sign in to a server without accounts.
            IsRegisterMode = true;
        }

        ServerMeta = AppLocalization.Translate(
            info.SetupRequired ? "Neu, noch nicht eingerichtet"
            : info.RegistrationOpen ? "Beitritt für alle offen"
            : "Beitritt nur mit Einladung");
        ServerVersion = AppLocalization.Format("Inferno-Server {0}", info.Version);
        ServerReachable = true;

        // The observed certificate was accepted: either the pinned one, the
        // first one (trust on first use) or a renewed certificate with a
        // valid chain that replaced the pin (ServerTrust).
        var fingerprint = trust.ObservedFingerprint;
        if (!string.IsNullOrWhiteSpace(fingerprint))
        {
            var authority = serverUri.Authority;
            if (!settings.TrustedFingerprints.TryGetValue(authority, out var stored) ||
                !string.Equals(stored, fingerprint, StringComparison.OrdinalIgnoreCase))
            {
                settings.TrustedFingerprints[authority] = fingerprint;
                settingsStore.Save(settings);
            }
        }
    }

    /// <summary>
    /// The message for a failed request. A certificate refused because the
    /// server presented a different one than before names both fingerprints,
    /// so the user can compare them with the operator before resetting the
    /// trust; the generic TLS message did not say what had changed.
    /// </summary>
    /// <summary>
    /// A failure that may be gone in a moment: no connection, no answer in time, the server busy
    /// or restarting. Anything the server decided (a wrong key, a ban, another protocol) is not.
    /// </summary>
    internal static bool IsWorthRetrying(Exception exception) => exception switch
    {
        ApiException api => api.StatusCode is >= 500 or 429 or 408,
        ProtocolMismatchException => false,
        HttpRequestException => true,
        TaskCanceledException or TimeoutException => true,
        _ => false
    };

    private void ScheduleRestoreRetry()
    {
        _restoreRetry?.Cancel();
        var retry = _restoreRetry = new CancellationTokenSource();
        var delay = RestoreRetryDelays[Math.Min(_restoreAttempts, RestoreRetryDelays.Length - 1)];
        _restoreAttempts++;
        _ = RetryRestoreAsync(delay, retry.Token);
    }

    private async Task RetryRestoreAsync(TimeSpan delay, CancellationToken token)
    {
        try
        {
            await RestoreRetryDelay(delay, token);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        // Only while nothing else happened here: no password typed, no sign-in under way.
        if (token.IsCancellationRequested || IsBusy || session.IsAuthenticated || Password.Length > 0)
        {
            return;
        }

        await TryAutoLoginAsync(settingsStore.Current);
    }

    private void StopRestoreRetry()
    {
        _restoreRetry?.Cancel();
        _restoreRetry = null;
        _restoreAttempts = 0;
        if (StatusMessage == AppLocalization.Translate(RestoreRetryText))
        {
            StatusMessage = null;
        }
    }

    private string DescribeFailure(Exception exception)
    {
        if (trust.LastMismatch is not null && IsCertificateFailure(exception))
        {
            return AppLocalization.Format(
                ChangedKeyText,
                TryBuildUri(ServerUrl, out var serverUri) ? serverUri.Authority : ServerUrl);
        }

        return ErrorMessages.For(exception);
    }

    private static bool IsCertificateFailure(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is System.Security.Authentication.AuthenticationException)
            {
                return true;
            }
        }

        return false;
    }

    private void ConfigureTrust(Uri serverUri, AppSettings settings, string? storedFingerprint)
    {
        // The pin in the settings first: it follows renewals and the user's
        // answer to the trust question; the stored session keeps the key it
        // was created with.
        trust.ObservedFingerprint = null;
        trust.PinnedFingerprint = settings.TrustedFingerprints.GetValueOrDefault(serverUri.Authority) ??
            storedFingerprint;
    }

    private bool TryBuildServerUri(out Uri serverUri, out string? error)
    {
        if (!TryBuildUri(ServerUrl, out serverUri))
        {
            error = AppLocalization.Translate(ServerUrl.TrimStart().StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                ? "Inferno verbindet sich nur über HTTPS. Nutze https:// oder eine Einladung des Servers."
                : "Bitte gib eine gültige Serveradresse an, z. B. https://mein-server:5443.");
            return false;
        }

        error = null;
        return true;
    }

    private static bool TryBuildUri(string? value, out Uri serverUri)
    {
        serverUri = null!;
        var candidate = (value ?? string.Empty).Trim();
        if (candidate.Length == 0)
        {
            return false;
        }

        if (!candidate.Contains("://", StringComparison.Ordinal))
        {
            candidate = "https://" + candidate;
        }

        if (!Uri.TryCreate(candidate, UriKind.Absolute, out var uri))
        {
            return false;
        }

        // Only HTTPS: the session, the keys and every message go over this
        // connection.
        if (!uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        serverUri = new Uri(uri.GetLeftPart(UriPartial.Authority));
        return true;
    }

    private void NotifyBusyChanged()
    {
        OnPropertyChanged(nameof(CanSubmit));
        OnPropertyChanged(nameof(SubmitText));
        OnPropertyChanged(nameof(CanPasskeyLogin));
        OnPropertyChanged(nameof(CanConfirmPasskeyCode));
    }

    partial void OnPasskeyCodeChanged(string value) => OnPropertyChanged(nameof(CanConfirmPasskeyCode));

    partial void OnIsPasskeyCodeRequiredChanged(bool value)
    {
        OnPropertyChanged(nameof(CanConfirmPasskeyCode));
        OnPropertyChanged(nameof(CanPasskeyLogin));
    }

    partial void OnErrorMessageChanged(string? value) => OnPropertyChanged(nameof(HasError));

    partial void OnIsBusyChanged(bool value) => NotifyBusyChanged();

    partial void OnIsSetupRequiredChanged(bool value)
    {
        OnPropertyChanged(nameof(ModeTitle));
        OnPropertyChanged(nameof(ModeSubtitle));
        OnPropertyChanged(nameof(SubmitText));
    }

    partial void OnIsRegisterModeChanged(bool value)
    {
        OnPropertyChanged(nameof(IsLoginMode));
        OnPropertyChanged(nameof(ModeTitle));
        OnPropertyChanged(nameof(ModeSubtitle));
        OnPropertyChanged(nameof(CanSubmit));
        OnPropertyChanged(nameof(SubmitText));
        OnPropertyChanged(nameof(CanPasskeyLogin));
    }

    partial void OnPasskeyStatusChanged(string value) =>
        OnPropertyChanged(nameof(HasPasskeyStatus));

    partial void OnUsernameChanged(string value)
    {
        OnPropertyChanged(nameof(CanSubmit));
        OnPropertyChanged(nameof(CanPasskeyLogin));
    }

    partial void OnPasswordChanged(string value)
    {
        OnPropertyChanged(nameof(CanSubmit));
        if (value.Length > 0 && _restoreRetry is not null)
        {
            // Signing in by hand now; the attempts in the background stop.
            StopRestoreRetry();
        }
    }

    partial void OnDisplayNameChanged(string value) => OnPropertyChanged(nameof(CanSubmit));

    partial void OnTotpCodeChanged(string value) => OnPropertyChanged(nameof(CanSubmit));

    partial void OnRequiresTwoFactorChanged(bool value) => OnPropertyChanged(nameof(CanSubmit));

    partial void OnServerNameChanged(string? value) => OnPropertyChanged(nameof(ServerTitle));

    partial void OnServerUrlChanged(string oldValue, string newValue)
    {
        OnPropertyChanged(nameof(ServerTitle));
        if (!_restoringServerUrl && _restoreRetry is not null)
        {
            // Another server: the stored session belongs to the one before.
            StopRestoreRetry();
        }

        if (!_applyingInvite)
        {
            // Another server: the invitation was for the one before.
            HasAppliedInvite = false;
        }

        // An invitation pasted into the server field: everything it says
        // is filled in. Only for text that arrived at once: typed letter by
        // letter, "...:5443:L" already reads as an invitation to host "l";
        // a typed invitation is taken over by "Server prüfen".
        var pasted = newValue.Length - oldValue.Length > 1 && !_applyingInvite && !_restoringServerUrl;
        if (pasted && InviteLink.TryParse(newValue, out var link) && link is not null)
        {
            AutoProbe = ApplyPastedInviteAsync(link);
            return;
        }

        // A whole address pasted into the empty field is looked at right
        // away too; a typed one waits for Enter or "Weiter".
        if (pasted && string.IsNullOrWhiteSpace(oldValue) && Step == LoginStep.Server && LooksLikeAddress(newValue))
        {
            int probesBefore;
            lock (_probeLock)
            {
                probesBefore = _probeStarts;
            }

            AutoProbe = ProbePastedAddressAsync(probesBefore);
        }

        OnPropertyChanged(nameof(CanSubmit));
        OnPropertyChanged(nameof(CanPasskeyLogin));
    }

    private static bool LooksLikeAddress(string text)
    {
        var value = text.Trim();
        return (value.Contains("://", StringComparison.Ordinal) || value.Contains('.') || value.Contains(':'))
            && !value.Any(char.IsWhiteSpace)
            && TryBuildUri(value, out _);
    }

    private async Task ProbePastedAddressAsync(int probesBefore)
    {
        // As with a pasted invitation: after the text box has taken the text.
        await Task.Yield();

        // Enter or "Weiter" was quicker: that look at the server counts.
        Task? started = null;
        lock (_probeLock)
        {
            if (_probeStarts != probesBefore)
            {
                started = _probeInFlight;
            }
        }

        await (started ?? ProbeServerAsync());
    }

    /// <summary>
    /// The pasted text is replaced only once the text box has finished
    /// writing it: a change made from inside that write does not reach the
    /// box, which kept showing the invitation instead of the address.
    /// </summary>
    private async Task ApplyPastedInviteAsync(InviteLink link)
    {
        await Task.Yield();
        await ApplyInviteAsync(link);
    }

    /// <summary>
    /// Takes over an invitation: the server, its key (trusted from now on,
    /// without a question) and the invite code, and switches to the
    /// registration.
    /// </summary>
    private Task ApplyInviteAsync(InviteLink link)
    {
        // An invitation answers the question for a server this device has
        // not met. It never replaces a key the device already trusts there:
        // a server showing another key gets the warning with both.
        var settings = settingsStore.Current;
        if (!settings.TrustedFingerprints.TryGetValue(link.ServerUri.Authority, out var pinned) ||
            string.IsNullOrWhiteSpace(pinned))
        {
            settings.TrustedFingerprints[link.ServerUri.Authority] = link.KeyPin;
            settingsStore.Save(settings);
        }

        _applyingInvite = true;
        try
        {
            ServerUrl = link.ServerUri.GetLeftPart(UriPartial.Authority);
        }
        finally
        {
            _applyingInvite = false;
        }

        InviteCode = link.DisplayCode;
        IsRegisterMode = true;
        HasAppliedInvite = true;
        ClearPendingTrust();
        ErrorMessage = null;

        // Looked at right away: the user sees whether the server answers
        // (with the key from the invitation) before typing anything.
        if (IsBusy)
        {
            StatusMessage = AppLocalization.Format(InviteAppliedText, link.ServerUri.Authority);
            return Task.CompletedTask;
        }

        return ProbeServerAsync();
    }

    /// <summary>
    /// The look at the server that an invitation (pasted, scanned or
    /// clicked) or a pasted address started; tests wait for it.
    /// </summary>
    internal Task? AutoProbe { get; private set; }

    public const string InviteAppliedText =
        "Einladung für {0} eingetragen. Such dir nur noch einen Namen und ein Passwort aus.";

    [RelayCommand]
    private async Task ScanInviteAsync()
    {
        if (QrScanner is not { } scanner)
        {
            return;
        }

        var text = await scanner();
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        if (InviteLink.TryParse(text, out var link) && link is not null)
        {
            AutoProbe = ApplyInviteAsync(link);
            await AutoProbe;
        }
        else
        {
            ErrorMessage = AppLocalization.Translate("Dieser QR-Code ist keine Einladung zu einem Inferno-Server.");
        }
    }

    /// <summary>
    /// A handshake failed over a key this device has not confirmed (a new
    /// server, or another key than before): instead of an error the user is
    /// asked, with the fingerprint, and <paramref name="retry"/> runs again
    /// on a yes.
    /// </summary>
    private bool OfferTrust(Exception exception, Uri serverUri, Func<Task> retry)
    {
        if (!IsCertificateFailure(exception))
        {
            return false;
        }

        if (trust.LastMismatch is { } mismatch)
        {
            _pendingTrust = (serverUri, mismatch.PresentedFingerprint, retry);
            PendingTrustIsChange = true;
            PendingTrustPreviousFingerprint = ServerKeyCode.FromFingerprint(mismatch.PinnedFingerprint);
            PendingTrustFingerprint = ServerKeyCode.FromFingerprint(mismatch.PresentedFingerprint);
            PendingTrustText = AppLocalization.Format(ChangedKeyText, serverUri.Authority);
            return true;
        }

        if (trust.UnconfirmedFingerprint is { } fingerprint)
        {
            _pendingTrust = (serverUri, fingerprint, retry);
            PendingTrustIsChange = false;
            PendingTrustPreviousFingerprint = null;
            PendingTrustFingerprint = ServerKeyCode.FromFingerprint(fingerprint);
            PendingTrustText = AppLocalization.Format(NewServerText, serverUri.Authority);
            return true;
        }

        return false;
    }

    private void ClearPendingTrust()
    {
        _pendingTrust = null;
        PendingTrustText = null;
        PendingTrustFingerprint = null;
        PendingTrustPreviousFingerprint = null;
    }

    public const string NewServerText =
        "{0} ist neu für dieses Gerät. Vergleiche seinen Schlüsselcode mit dem, den dir der Betreiber nennt (im Serverlog „Server key code“), und vertraue ihm nur dann. Mit einer Einladung entfällt diese Frage.";

    public const string ChangedKeyText =
        "{0} weist sich mit einem anderen Schlüssel aus als beim letzten Mal. Hat der Betreiber den Serverschlüssel gewechselt, vergleiche den neuen mit ihm und vertraue erst dann. Sonst nicht verbinden: Jemand könnte sich als dein Server ausgeben.";

    [RelayCommand]
    private async Task ConfirmTrustAsync()
    {
        if (_pendingTrust is not { } pending)
        {
            return;
        }

        ClearPendingTrust();
        var settings = settingsStore.Current;
        settings.TrustedFingerprints[pending.Server.Authority] = pending.Fingerprint;
        settingsStore.Save(settings);
        trust.PinnedFingerprint = pending.Fingerprint;
        await pending.Retry();
    }

    [RelayCommand]
    private void RejectTrust()
    {
        ClearPendingTrust();
        ErrorMessage = AppLocalization.Translate("Nicht verbunden: Diesem Serverschlüssel wird nicht vertraut.");
    }
}

/// <summary>The steps of signing in (<see cref="LoginViewModel.Step"/>).</summary>
public enum LoginStep
{
    /// <summary>Phones: what Inferno is, and the two ways in.</summary>
    Welcome,

    /// <summary>The invitation or the address of the server, and trusting its key.</summary>
    Server,

    /// <summary>Signing in or creating the account on the chosen server.</summary>
    Account
}
