using System.Collections.ObjectModel;
using System.Globalization;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Inferno.Client.Localization;
using Inferno.Client.Models;
using Inferno.Client.Services;
using Inferno.Shared;
using Inferno.Shared.Contracts;
using Inferno.Shared.Validation;

namespace Inferno.Client.ViewModels;

public partial class SettingsViewModel : ViewModelBase
{
    private static readonly string[] AllowedPttKeys =
    [
        "LeftAlt", "RightAlt", "LeftCtrl", "RightCtrl", "LeftShift", "RightShift",
        "F1", "F2", "F3", "F4", "F5", "F6", "F7", "F8", "F9", "F10", "F11", "F12",
        "F13", "F14", "F15", "F16", "F17", "F18", "F19", "F20", "F21", "F22", "F23", "F24",
        "CapsLock", "Insert", "Delete", "Home", "End", "PageUp", "PageDown"
    ];

    private readonly AppSession _session;
    private readonly InfernoApiClient _api;
    private readonly SettingsStore _settingsStore;
    private readonly VoiceService _voice;
    private readonly AudioDeviceService _audioDevices;
    private readonly AudioSelfTestService _audioSelfTest;
    private readonly ClipboardService _clipboard;
    private readonly DesktopNotificationService _notifications;
    private readonly AttachmentDownloadService _downloads;
    private readonly ThemeService _theme;
    private readonly E2eeService _e2ee;
    private readonly PasskeyClientService _passkeyService;
    private readonly DialogService _dialogs;
    private readonly DispatcherTimer _meterTimer;
    private bool _initialized;

    /// <summary>
    /// Set while the settings page is closed. Initialization awaits the
    /// server; a page closed meanwhile must not start the microphone test
    /// afterwards (the mic stayed on with no UI) or the level timer.
    /// </summary>
    private bool _closed;
    private bool _micTestOwned;

    [ObservableProperty]
    public partial string DisplayName { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string AccountCurrentPassword { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string AccountNewPassword { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string AccountNewPasswordRepeat { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string AccountStatus { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ChangePasswordCommand))]
    [NotifyCanExecuteChangedFor(nameof(SignOutOtherSessionsCommand))]
    public partial bool IsAccountBusy { get; set; }

    /// <summary>„Andere Geräte abmelden“ takes the password, not just the session.</summary>
    [ObservableProperty]
    public partial string SignOutPassword { get; set; } = string.Empty;

    /// <summary>What the last removal or sign-out in „Geräte und Anmeldungen“ did.</summary>
    [ObservableProperty]
    public partial string DevicesStatus { get; set; } = string.Empty;

    /// <summary>This device holds the account's keys, the recovery key among them.</summary>
    [ObservableProperty]
    public partial bool HoldsRecoveryKey { get; set; }

    /// <summary>The owner said the recovery key is kept somewhere safe.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RecoveryKeyStatus))]
    public partial bool IsRecoveryKeyConfirmed { get; set; }

    public string RecoveryKeyStatus => AppLocalization.Translate(IsRecoveryKeyConfirmed
        ? "Als aufbewahrt bestätigt."
        : "Noch nicht als aufbewahrt bestätigt.");

    /// <summary>Showing the recovery key or making a new one takes the password, not just the session.</summary>
    [ObservableProperty]
    public partial string RecoveryKeyPassword { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RenewRecoveryKeyText))]
    public partial bool IsConfirmingRecoveryKeyRenewal { get; set; }

    public string RenewRecoveryKeyText => AppLocalization.Translate(IsConfirmingRecoveryKeyRenewal
        ? "Wirklich neu erzeugen?"
        : "Neu erzeugen");

    [ObservableProperty]
    public partial string Status { get; set; } = string.Empty;

    [ObservableProperty]
    public partial ObservableCollection<AudioDeviceOption> InputDevices { get; set; } = [];

    [ObservableProperty]
    public partial ObservableCollection<AudioDeviceOption> OutputDevices { get; set; } = [];

    [ObservableProperty]
    public partial AudioDeviceOption? SelectedInputDevice { get; set; }

    [ObservableProperty]
    public partial AudioDeviceOption? SelectedOutputDevice { get; set; }

    [ObservableProperty]
    public partial bool UsePushToTalk { get; set; }

    [ObservableProperty]
    public partial string PushToTalkKey { get; set; } = "LeftAlt";

    [ObservableProperty]
    public partial bool IsCapturingPushToTalkKey { get; set; }

    [ObservableProperty]
    public partial double InputGain { get; set; } = 1.0;

    [ObservableProperty]
    public partial double VadThreshold { get; set; } = 0.018;

    [ObservableProperty]
    public partial double OutputVolume { get; set; } = 1.0;

    [ObservableProperty]
    public partial bool MonitorInput { get; set; }

    [ObservableProperty]
    public partial bool DesktopNotificationsEnabled { get; set; } = true;

    [ObservableProperty]
    public partial bool MessageSoundsEnabled { get; set; } = true;

    [ObservableProperty]
    public partial bool DoNotDisturb { get; set; }

    [ObservableProperty]
    public partial SettingsOption? SelectedNotificationDuration { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DownloadDirectoryDisplay))]
    public partial string DownloadDirectory { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DownloadDirectoryDisplay))]
    public partial string DownloadDirectoryName { get; set; } = string.Empty;

    public Func<Task<DownloadFolderChoice?>>? PickDownloadFolderAsync { get; set; }

    public string DownloadDirectoryDisplay => string.IsNullOrWhiteSpace(DownloadDirectoryName)
        ? _downloads.DescribeLocation(DownloadDirectory)
        : DownloadDirectoryName;

    [ObservableProperty]
    public partial bool ReduceMotion { get; set; }

    [ObservableProperty]
    public partial double MicLevel { get; set; }

    [ObservableProperty]
    public partial bool IsSaving { get; set; }

    [ObservableProperty]
    public partial string? ErrorMessage { get; set; }

    [ObservableProperty]
    public partial string AccountName { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string ServerAddress { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string ServerVersion { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string Fingerprint { get; set; } = "—";

    [ObservableProperty]
    public partial string E2eeFingerprint { get; set; } = "—";

    /// <summary>The account identity: whether this device holds it, and its fingerprint.</summary>
    [ObservableProperty]
    public partial string AccountIdentityText { get; set; } = "—";

    /// <summary>
    /// Only on a device that waits for confirmation: an owner who lost every
    /// device with the identity (and the recovery key) starts a new one here.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NeedsIdentityPassword), nameof(NeedsIdentityTwoFactorCode))]
    public partial bool CanReplaceAccountIdentity { get; set; }

    /// <summary>Only on a device that waits for confirmation: without another device, the recovery key confirms it.</summary>
    [ObservableProperty]
    public partial bool CanRecoverWithKey { get; set; }

    public AccountRecoveryViewModel AccountRecovery => field ??= new AccountRecoveryViewModel(RecoverWithKeyAsync);

    /// <summary>
    /// This device holds an identity and the server names another one: the
    /// owner says whether that was them (see <see cref="AccountIdentityStatus.Replaced"/>).
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NeedsIdentityPassword), nameof(NeedsIdentityTwoFactorCode))]
    public partial bool IsAccountIdentityReplaced { get; set; }

    /// <summary>Replacing or restoring the identity takes the password, not just the session.</summary>
    [ObservableProperty]
    public partial string IdentityPassword { get; set; } = string.Empty;

    public bool NeedsIdentityPassword => CanReplaceAccountIdentity || IsAccountIdentityReplaced;

    /// <summary>With two-factor authentication on, the server asks for a code as well.</summary>
    [ObservableProperty]
    public partial string IdentityTwoFactorCode { get; set; } = string.Empty;

    public bool NeedsIdentityTwoFactorCode => NeedsIdentityPassword && TwoFactorEnabled;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ReplaceAccountIdentityText))]
    public partial bool IsConfirmingIdentityReplace { get; set; }

    public string ReplaceAccountIdentityText => AppLocalization.Translate(IsConfirmingIdentityReplace
        ? "Wirklich neu erzeugen? Kontakte müssen bestätigen"
        : "Neue Konto-Identität erzeugen");

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AcceptReplacedIdentityText))]
    public partial bool IsConfirmingIdentityAccept { get; set; }

    public string AcceptReplacedIdentityText => AppLocalization.Translate(IsConfirmingIdentityAccept
        ? "Wirklich übernehmen? Dieses Gerät wartet dann auf Bestätigung"
        : "Das war ich: neue Identität übernehmen");

    /// <summary>
    /// The owner wants to renew the account identity (a removed device may
    /// be in other hands): the password, a code if set up, and a second
    /// click follow.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NeedsRenewalTwoFactorCode))]
    public partial bool IsRenewingIdentity { get; set; }

    public bool NeedsRenewalTwoFactorCode => IsRenewingIdentity && TwoFactorEnabled;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RenewAccountIdentityText))]
    public partial bool IsConfirmingIdentityRenewal { get; set; }

    public string RenewAccountIdentityText => AppLocalization.Translate(IsConfirmingIdentityRenewal
        ? "Wirklich erneuern? Kontakte müssen bestätigen"
        : "Konto-Identität jetzt erneuern");

    /// <summary>What is wrong with the file that holds this device's keys, or null.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasKeyStoreProblem))]
    public partial string? KeyStoreProblemText { get; set; }

    public bool HasKeyStoreProblem => !string.IsNullOrEmpty(KeyStoreProblemText);

    /// <summary>What seals the keys on this device: the system keychain, or nothing but file permissions.</summary>
    [ObservableProperty]
    public partial string? KeyStoreProtectionText { get; set; }

    [ObservableProperty]
    public partial bool HasNoKeychain { get; set; }

    /// <summary>Only a key store that cannot be read is replaced on request; one that cannot be written just needs room.</summary>
    [ObservableProperty]
    public partial bool CanResetKeyStore { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ResetKeyStoreText))]
    public partial bool IsConfirmingKeyStoreReset { get; set; }

    public string ResetKeyStoreText => AppLocalization.Translate(IsConfirmingKeyStoreReset
        ? "Wirklich neu anlegen? Ältere Nachrichten bleiben gesperrt"
        : "Neuen Schlüsselspeicher anlegen");

    [ObservableProperty]
    public partial string E2eeStatus { get; set; } = AppLocalization.Translate("Gerät wird beim Verbinden eingerichtet.");

    /// <summary>„Geräte und Anmeldungen“: the account's devices and the sign-ins without one.</summary>
    [ObservableProperty]
    public partial ObservableCollection<AccountDeviceItemViewModel> AccountDevices { get; set; } = [];

    /// <summary>
    /// This device is confirmed and may remove others. Until then the list
    /// says why it offers no „Entfernen“.
    /// </summary>
    [ObservableProperty]
    public partial bool IsOwnDeviceConfirmed { get; set; } = true;

    /// <summary>
    /// Asks the view to show a part of the page: the guide for a lost device
    /// leads to the list, the password fields or the recovery key field.
    /// </summary>
    public event Action<SettingsSection>? SectionRequested;
    public string AppVersion => $"Inferno {InfernoInfo.Version}";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TwoFactorStatusLabel), nameof(NeedsIdentityTwoFactorCode), nameof(NeedsRenewalTwoFactorCode))]
    public partial bool TwoFactorEnabled { get; set; }

    [ObservableProperty]
    public partial ObservableCollection<PasskeyItemViewModel> Passkeys { get; set; } = [];

    [ObservableProperty]
    public partial string PasskeyNickname { get; set; } = AppLocalization.Translate("Mein Passkey");

    [ObservableProperty]
    public partial string PasskeyStatus { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsPasskeyBusy { get; set; }

    /// <summary>The server asks for the password again before a passkey is added.</summary>
    [ObservableProperty]
    public partial string PasskeyPassword { get; set; } = string.Empty;

    /// <summary>Second factor for adding a passkey, only with 2FA turned on.</summary>
    [ObservableProperty]
    public partial string PasskeyTotpCode { get; set; } = string.Empty;

    public bool HasPasskeys => Passkeys.Count > 0;

    [ObservableProperty]
    public partial bool TwoFactorSetupOpen { get; set; }

    [ObservableProperty]
    public partial string TwoFactorSecret { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string TwoFactorUri { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string TwoFactorCode { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string TwoFactorPassword { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasRecoveryCodes))]
    public partial string RecoveryCodes { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string CertificateState { get; set; } = AppLocalization.Translate("Nicht verbunden");

    [ObservableProperty]
    public partial string AudioHint { get; set; } = AppLocalization.Translate("Änderungen an Geräten gelten beim nächsten Voice-Beitritt.");

    [ObservableProperty]
    public partial string AudioLatencyStatus { get; set; } = AppLocalization.Translate("Noch nicht gemessen.");

    [ObservableProperty]
    public partial bool IsMeasuringAudioLatency { get; set; }

    public SettingsViewModel(
        AppSession session,
        InfernoApiClient api,
        SettingsStore settingsStore,
        VoiceService voice,
        AudioDeviceService audioDevices,
        AudioSelfTestService audioSelfTest,
        ClipboardService clipboard,
        DesktopNotificationService notifications,
        AttachmentDownloadService downloads,
        ThemeService theme,
        E2eeService e2ee,
        PasskeyClientService passkeys,
        DialogService dialogs)
    {
        _session = session;
        _api = api;
        _settingsStore = settingsStore;
        _voice = voice;
        _audioDevices = audioDevices;
        _audioSelfTest = audioSelfTest;
        _clipboard = clipboard;
        _notifications = notifications;
        _downloads = downloads;
        _theme = theme;
        _e2ee = e2ee;
        _passkeyService = passkeys;
        _dialogs = dialogs;
        _meterTimer = new DispatcherTimer(
            TimeSpan.FromMilliseconds(100),
            DispatcherPriority.Background,
            (_, _) => MicLevel = _voice.IsActive || _micTestOwned ? _voice.InputLevel : 0);
    }

    public IReadOnlyList<SettingsOption> ThemeOptions { get; } = ThemeService.Themes
        .Select(option => new SettingsOption(option.Value, AppLocalization.Translate(option.Label)))
        .ToArray();

    public IReadOnlyList<SettingsOption> AccentOptions { get; } = ThemeService.AccentOptions
        .Select(option => new SettingsOption(option.Value, AppLocalization.Translate(option.Label)))
        .ToArray();

    public IReadOnlyList<SettingsOption> FontScaleOptions { get; } = ThemeService.FontScales
        .Select(option => new SettingsOption(option.Value, AppLocalization.Translate(option.Label)))
        .ToArray();

    public IReadOnlyList<SettingsOption> LanguageOptions { get; } =
    [
        new(AppSettings.LanguageGerman, AppLocalization.Translate("Deutsch")),
        new(AppSettings.LanguageEnglish, AppLocalization.Translate("English"))
    ];

    public IReadOnlyList<SettingsOption> NotificationDurationOptions { get; } =
    [
        new("10", AppLocalization.Translate("10 Sekunden")),
        new("5", AppLocalization.Translate("5 Sekunden")),
        new("0", AppLocalization.Translate("Aus"))
    ];

    [ObservableProperty]
    public partial SettingsOption? SelectedTheme { get; set; }

    [ObservableProperty]
    public partial SettingsOption? SelectedAccent { get; set; }

    [ObservableProperty]
    public partial SettingsOption? SelectedFontScale { get; set; }

    [ObservableProperty]
    public partial SettingsOption? SelectedLanguage { get; set; }

    public event Action<bool>? CloseRequested;
    public bool HasError => !string.IsNullOrWhiteSpace(ErrorMessage);
    public string InputGainLabel => $"{InputGain:0.0}×";
    public string VadThresholdLabel => $"{VadThreshold:0.000}";
    public string OutputVolumeLabel => $"{OutputVolume * 100:0} %";
    public string PttKeyLabel => PrettyKey(PushToTalkKey);
    public string PttCaptureLabel => IsCapturingPushToTalkKey
        ? AppLocalization.Translate("Taste drücken …")
        : $"{AppLocalization.Translate("Taste ändern")} · {PrettyKey(PushToTalkKey)}";
    public string UserAccent => _session.User?.Accent ?? "#F2A65A";
    public int DisplayNameMinLength => _session.Limits.DisplayNameMinLength;
    public int DisplayNameMaxLength => _session.Limits.DisplayNameMaxLength;
    public int StatusMaxLength => _session.Limits.StatusMaxLength;
    public string MicTestLabel => _voice.IsActive
        ? AppLocalization.Translate("Voice aktiv")
        : AppLocalization.Translate("Mikrofon-Test");
    public string TwoFactorStatusLabel => TwoFactorEnabled
        ? AppLocalization.Translate("Aktiv")
        : AppLocalization.Translate("Inaktiv");
    public bool HasRecoveryCodes => !string.IsNullOrWhiteSpace(RecoveryCodes);
    public string RecoveryCodesLabel => AppLocalization.Translate(
        "Bewahre diese Codes sicher auf. Jeder Code funktioniert genau einmal.");
    public bool ShowVad => !UsePushToTalk;
    public bool CanDesktopNotifications => _notifications.IsSupported;
    public string DesktopNotificationsHint => AppLocalization.Translate(_notifications.SupportText);

    /// <summary>
    /// Loads the page from the saved settings. Runs on every opening: the
    /// mobile app keeps one instance, and edits that were cancelled must not
    /// come back (and be saved) the next time.
    /// </summary>
    public async Task InitializeAsync()
    {
        _closed = false;
        _initialized = true;
        DevicesStatus = string.Empty;

        var settings = _settingsStore.Current;
        DisplayName = _session.User?.DisplayName ?? string.Empty;
        Status = _session.User?.Status ?? string.Empty;
        PushToTalkKey = string.IsNullOrWhiteSpace(settings.PushToTalkKey)
            ? "LeftAlt"
            : settings.PushToTalkKey;
        UsePushToTalk = string.Equals(settings.VoiceMode, AppSettings.VoiceModePtt, StringComparison.Ordinal);
        InputGain = settings.InputGain;
        VadThreshold = settings.VadThreshold;
        OutputVolume = settings.OutputVolume;
        MonitorInput = settings.MonitorInput;
        DesktopNotificationsEnabled = settings.DesktopNotificationsEnabled;
        MessageSoundsEnabled = settings.MessageSoundsEnabled;
        DoNotDisturb = settings.DoNotDisturb;
        var notificationSeconds = Math.Clamp(settings.NotificationDisplaySeconds, 0, 10);
        SelectedNotificationDuration = NotificationDurationOptions
            .FirstOrDefault(option => option.Value == notificationSeconds.ToString(CultureInfo.InvariantCulture))
            ?? NotificationDurationOptions[0];
        DownloadDirectory = settings.DownloadDirectory;
        DownloadDirectoryName = settings.DownloadDirectoryName;
        ReduceMotion = settings.ReduceMotion;
        SelectedTheme = ThemeOptions.FirstOrDefault(option => option.Value == settings.Theme) ?? ThemeOptions[0];
        SelectedAccent = AccentOptions.FirstOrDefault(option => option.Value == settings.Accent) ?? AccentOptions[0];
        SelectedFontScale = FontScaleOptions.FirstOrDefault(option => option.Value == settings.FontScale) ?? FontScaleOptions[1];
        SelectedLanguage = LanguageOptions.FirstOrDefault(option => option.Value == settings.Language) ?? LanguageOptions[0];
        AccountName = _session.User is null
            ? "—"
            : $"{_session.User.DisplayName} (@{_session.User.Username})";
        ServerAddress = _session.ServerUri?.GetLeftPart(UriPartial.Authority) ?? "—";
        ServerVersion = _session.ServerInfo is null
            ? "—"
            : $"{_session.ServerInfo.Name} {_session.ServerInfo.Version}";
        Fingerprint = string.IsNullOrWhiteSpace(_session.CertificateFingerprint)
            ? "—"
            : ServerKeyCode.FromFingerprint(_session.CertificateFingerprint);
        CertificateState = _session.ServerUri?.Scheme == Uri.UriSchemeHttp
            ? AppLocalization.Translate("Unverschlüsselt (HTTP)")
            : string.IsNullOrWhiteSpace(_session.CertificateFingerprint)
                ? AppLocalization.Translate("TLS ohne Zertifikatspinning")
                : AppLocalization.Translate("Öffentlicher Schlüssel gepinnt (SHA-256)");
        TwoFactorEnabled = _session.User?.TwoFactorEnabled ?? false;
        UpdateAccountIdentityText();
        UpdateE2eeStatus();

        await LoadDevicesAsync(settings);
        await LoadAccountDevicesAsync();
        await LoadPasskeysAsync();
        UpdateLabels();
        if (_closed)
        {
            return;
        }

        if (!_voice.IsActive && !_micTestOwned)
        {
            try
            {
                await StartMicTestAsync(settings);
            }
            catch (Exception exception)
            {
                ErrorMessage = exception is VoiceServiceException
                    ? exception.Message
                    : ErrorMessages.For(exception);
            }

            if (_closed)
            {
                await StopMicTestIfOwnedAsync();
                return;
            }
        }

        _meterTimer.Start();
    }

    private async Task LoadAccountDevicesAsync()
    {
        var unavailable = AppLocalization.Translate("Die Liste konnte nicht geladen werden.");
        try
        {
            var rows = await _api.GetAccountDevicesAsync();
            var now = DateTimeOffset.UtcNow;
            if (DevicesStatus == unavailable)
            {
                DevicesStatus = string.Empty;
            }

            AccountDevices.Clear();

            // The server marks the row of this sign-in. A device whose
            // registration failed this time is still this one.
            bool IsOwn(AccountDeviceDto row) => row.IsCurrent || (row.DeviceId is { } deviceId && deviceId == _e2ee.DeviceId);
            IsOwnDeviceConfirmed = rows.Any(row => IsOwn(row) && row.IsConfirmed);
            foreach (var row in rows)
            {
                var item = new AccountDeviceItemViewModel(row, IsOwn(row), IsOwnDeviceConfirmed, now);
                item.RemoveCommand = new AsyncRelayCommand(() => RemoveAccountDeviceAsync(item));
                AccountDevices.Add(item);
            }
        }
        catch (Exception exception)
        {
            ClientLog.Warning(exception, "Could not load the account's devices and sign-ins.");
            DevicesStatus = unavailable;
        }
    }

    [RelayCommand]
    private void ShowDevices() => SectionRequested?.Invoke(SettingsSection.Devices);

    [RelayCommand]
    private void ShowPassword() => SectionRequested?.Invoke(SettingsSection.Password);

    [RelayCommand]
    private void ShowRecoveryKey() => SectionRequested?.Invoke(SettingsSection.RecoveryKey);

    private void UpdateE2eeStatus()
    {
        E2eeFingerprint = _e2ee.Fingerprint;
        E2eeStatus = _e2ee.IsReady
            ? _e2ee.LastRegistrationSucceeded
                ? AppLocalization.Format("Gerät registriert: {0}", _e2ee.DeviceName)
                : string.IsNullOrWhiteSpace(_e2ee.LastError)
                    ? AppLocalization.Translate("Lokaler Schlüssel vorhanden; Registrierung ausstehend.")
                    : AppLocalization.Format("Lokaler Schlüssel vorhanden; Registrierung fehlgeschlagen: {0}", _e2ee.LastError)
            : AppLocalization.Translate("Dieses Gerät ist noch nicht für die Verschlüsselung angemeldet.");
        KeyStoreProblemText = _e2ee.KeyStoreProblem switch
        {
            KeyStoreProblem.Unreadable => AppLocalization.Translate(E2eeService.KeyStoreUnreadableText),
            KeyStoreProblem.NotWritable => AppLocalization.Translate(E2eeService.KeyStoreNotWritableText),
            _ => null
        };
        CanResetKeyStore = _e2ee.KeyStoreProblem == KeyStoreProblem.Unreadable;
        HasNoKeychain = _e2ee.Keychain is null;
        KeyStoreProtectionText = _e2ee.Keychain is { } keychain
            ? AppLocalization.Format("Versiegelt im Schlüsselbund des Systems ({0})", keychain)
            : AppLocalization.Translate(E2eeService.NoKeychainText);
    }

    private void UpdateAccountIdentityText()
    {
        AccountIdentityText = _e2ee.IdentityStatus switch
        {
            AccountIdentityStatus.Certified => AppLocalization.Format(
                "Dieses Gerät hält sie · {0}", _e2ee.AccountIdentityFingerprint ?? "—"),
            AccountIdentityStatus.AwaitingApproval => AppLocalization.Format(
                "Wartet auf Bestätigung durch ein anderes deiner Geräte · {0}", _e2ee.AccountIdentityFingerprint ?? "—"),
            AccountIdentityStatus.Replaced => AppLocalization.Format(
                "Von einem anderen Gerät ersetzt. Dieses Gerät hält weiter {0}; der Server nennt jetzt {1}.",
                _e2ee.AccountIdentityFingerprint ?? "—",
                _e2ee.ReplacingIdentityFingerprint ?? "—"),
            _ => AppLocalization.Translate("Noch nicht eingerichtet")
        };
        CanReplaceAccountIdentity = _e2ee.IdentityStatus == AccountIdentityStatus.AwaitingApproval;
        CanRecoverWithKey = CanReplaceAccountIdentity;
        IsAccountIdentityReplaced = _e2ee.IdentityStatus == AccountIdentityStatus.Replaced;
        HoldsRecoveryKey = _e2ee.HoldsAccountKeys;
        IsRecoveryKeyConfirmed = _e2ee.RecoveryKeyConfirmed;
    }

    /// <summary>No other device is left: the recovery key confirms this one.</summary>
    private async Task RecoverWithKeyAsync(string recoveryKey)
    {
        try
        {
            await _e2ee.RecoverWithKeyAsync(recoveryKey);
        }
        finally
        {
            UpdateAccountIdentityText();
        }

        ErrorMessage = null;
        E2eeStatus = AppLocalization.Translate("Dieses Gerät ist mit deinem Wiederherstellungsschlüssel bestätigt.");
        await LoadAccountDevicesAsync();
    }

    /// <summary>The password for showing or renewing the recovery key, or null after saying that it is missing.</summary>
    private string? TakeRecoveryKeyPassword()
    {
        if (!string.IsNullOrEmpty(RecoveryKeyPassword))
        {
            return RecoveryKeyPassword;
        }

        ErrorMessage = AppLocalization.Translate("Bitte gib dein aktuelles Passwort ein.");
        return null;
    }

    [RelayCommand]
    private async Task RevealRecoveryKeyAsync()
    {
        if (TakeRecoveryKeyPassword() is not { } password)
        {
            return;
        }

        try
        {
            var recoveryKey = await _e2ee.RevealRecoveryKeyAsync(password);
            RecoveryKeyPassword = string.Empty;
            ErrorMessage = null;
            await ShowRecoveryKeyAsync(recoveryKey);
        }
        catch (Exception exception)
        {
            ErrorMessage = ErrorMessages.For(exception);
        }
        finally
        {
            UpdateAccountIdentityText();
        }
    }

    /// <summary>A new recovery key; the previous one opens nothing from then on.</summary>
    [RelayCommand]
    private async Task RenewRecoveryKeyAsync()
    {
        if (TakeRecoveryKeyPassword() is not { } password ||
            !ConfirmOrArmRemoval(IsConfirmingRecoveryKeyRenewal, confirming => IsConfirmingRecoveryKeyRenewal = confirming))
        {
            return;
        }

        try
        {
            var recoveryKey = await _e2ee.RenewRecoveryKeyAsync(password);
            RecoveryKeyPassword = string.Empty;
            ErrorMessage = null;
            UpdateAccountIdentityText();
            await ShowRecoveryKeyAsync(recoveryKey, RecoveryKeyReason.Renewed);
        }
        catch (Exception exception)
        {
            ErrorMessage = ErrorMessages.For(exception);
        }
        finally
        {
            UpdateAccountIdentityText();
        }
    }

    private Task ShowRecoveryKeyAsync(string recoveryKey, RecoveryKeyReason? reason = null) =>
        _dialogs.ShowRecoveryKeyAsync(new RecoveryKeyViewModel(recoveryKey, _e2ee.ConfirmRecoveryKeyKept, _clipboard.SetTextAsync)
        {
            Reason = reason,
            // Shown again: what the owner confirmed before still holds.
            IsKept = _e2ee.RecoveryKeyConfirmed
        });

    /// <summary>The password for an identity action, or null after saying that it is missing.</summary>
    private string? TakeIdentityPassword()
    {
        if (!string.IsNullOrEmpty(IdentityPassword))
        {
            return IdentityPassword;
        }

        ErrorMessage = AppLocalization.Translate("Gib dein Passwort ein, um die Konto-Identität zu ändern.");
        return null;
    }

    [RelayCommand]
    private async Task ReplaceAccountIdentityAsync()
    {
        if (!CanReplaceAccountIdentity ||
            TakeIdentityPassword() is not { } password ||
            !ConfirmOrArmRemoval(IsConfirmingIdentityReplace, confirming => IsConfirmingIdentityReplace = confirming))
        {
            return;
        }

        try
        {
            await _e2ee.CreateNewAccountIdentityAsync(password, IdentityTwoFactorCode);
            IdentityPassword = string.Empty;
            IdentityTwoFactorCode = string.Empty;
            ErrorMessage = null;
            E2eeStatus = AppLocalization.Translate("Neue Konto-Identität erzeugt. Deine Kontakte müssen die Änderung bestätigen.");
        }
        catch (Exception exception)
        {
            ErrorMessage = ErrorMessages.For(exception);
        }
        finally
        {
            UpdateAccountIdentityText();
        }
    }

    /// <summary>"That was not me": the identity this device holds goes back onto the server.</summary>
    [RelayCommand]
    private async Task RestoreAccountIdentityAsync()
    {
        if (!IsAccountIdentityReplaced || TakeIdentityPassword() is not { } password)
        {
            return;
        }

        try
        {
            await _e2ee.RestoreAccountIdentityAsync(password, IdentityTwoFactorCode);
            IdentityPassword = string.Empty;
            IdentityTwoFactorCode = string.Empty;
            ErrorMessage = null;
            E2eeStatus = AppLocalization.Translate(
                "Konto-Identität wiederhergestellt. Ändere jetzt dein Passwort und melde andere Geräte ab.");
        }
        catch (Exception exception)
        {
            ErrorMessage = ErrorMessages.For(exception);
        }
        finally
        {
            UpdateAccountIdentityText();
        }
    }

    [RelayCommand]
    private void StartIdentityRenewal()
    {
        IdentityPassword = string.Empty;
        IdentityTwoFactorCode = string.Empty;
        IsConfirmingIdentityRenewal = false;
        IsRenewingIdentity = true;
    }

    [RelayCommand]
    private void CancelIdentityRenewal()
    {
        IsRenewingIdentity = false;
        IsConfirmingIdentityRenewal = false;
        IdentityPassword = string.Empty;
        IdentityTwoFactorCode = string.Empty;
    }

    /// <summary>
    /// A new account identity for the account, made on this device: a
    /// removed device can confirm nothing for the account any more. The
    /// history stays; the other devices are confirmed anew, and the new
    /// recovery key is offered right after.
    /// </summary>
    [RelayCommand]
    private async Task RenewAccountIdentityAsync()
    {
        if (!IsRenewingIdentity ||
            !HoldsRecoveryKey ||
            TakeIdentityPassword() is not { } password ||
            !ConfirmOrArmRemoval(IsConfirmingIdentityRenewal, confirming => IsConfirmingIdentityRenewal = confirming))
        {
            return;
        }

        try
        {
            await _e2ee.RenewAccountIdentityAsync(password, IdentityTwoFactorCode);
            IsRenewingIdentity = false;
            IdentityPassword = string.Empty;
            IdentityTwoFactorCode = string.Empty;
            ErrorMessage = null;
            E2eeStatus = AppLocalization.Translate(
                "Konto-Identität erneuert. Bestätige deine anderen Geräte neu; deine Kontakte müssen die Änderung bestätigen.");
        }
        catch (Exception exception)
        {
            ErrorMessage = ErrorMessages.For(exception);
        }
        finally
        {
            UpdateAccountIdentityText();
        }
    }

    /// <summary>"That was me, on another device": this device waits to be confirmed under the new identity.</summary>
    [RelayCommand]
    private async Task AcceptReplacedIdentityAsync()
    {
        if (!IsAccountIdentityReplaced ||
            !ConfirmOrArmRemoval(IsConfirmingIdentityAccept, confirming => IsConfirmingIdentityAccept = confirming))
        {
            return;
        }

        try
        {
            await _e2ee.AcceptReplacedAccountIdentityAsync();
            IdentityPassword = string.Empty;
            ErrorMessage = null;
        }
        catch (Exception exception)
        {
            ErrorMessage = ErrorMessages.For(exception);
        }
        finally
        {
            UpdateAccountIdentityText();
        }
    }

    /// <summary>Tries the key store again: a DPAPI profile or a synced folder may be back.</summary>
    [RelayCommand]
    private async Task RetryKeyStoreAsync()
    {
        await _e2ee.InitializeAsync();
        UpdateE2eeStatus();
        UpdateAccountIdentityText();
        await LoadAccountDevicesAsync();
    }

    [RelayCommand]
    private async Task ResetKeyStoreAsync()
    {
        if (!CanResetKeyStore ||
            !ConfirmOrArmRemoval(IsConfirmingKeyStoreReset, confirming => IsConfirmingKeyStoreReset = confirming))
        {
            return;
        }

        try
        {
            var kept = await _e2ee.ResetKeyStoreAsync();
            ErrorMessage = null;
            UpdateE2eeStatus();
            UpdateAccountIdentityText();
            await LoadAccountDevicesAsync();
            if (kept is not null)
            {
                E2eeStatus = AppLocalization.Format("Neuer Schlüsselspeicher angelegt. Der bisherige liegt unter {0}.", kept);
            }
        }
        catch (Exception exception)
        {
            ClientLog.Warning(exception, "Could not start a new E2EE key store.");
            ErrorMessage = AppLocalization.Translate(
                "Der neue Schlüsselspeicher konnte nicht angelegt werden; der bisherige wurde nicht verändert.");
        }
    }

    /// <summary>
    /// Removes a device with every sign-in on it, or a sign-in without a
    /// device: it is signed out at once, a device's keys are revoked.
    /// </summary>
    private async Task RemoveAccountDeviceAsync(AccountDeviceItemViewModel row)
    {
        if (!row.CanRemove ||
            !ConfirmOrArmRemoval(row.IsConfirmingRemoval, confirming => row.IsConfirmingRemoval = confirming))
        {
            return;
        }

        try
        {
            await _api.RemoveAccountDeviceAsync(row.DeviceId is { } deviceId
                ? new RemoveAccountDeviceRequest(DeviceId: deviceId)
                : new RemoveAccountDeviceRequest(SessionId: row.SessionId));
            // The removed device gets no further copy from this one, and
            // nothing that goes into the vault from now on.
            _e2ee.ForgetSendKeys();
            _ = _e2ee.RefreshVaultAsync();
            DevicesStatus = AppLocalization.Format("„{0}“ wurde entfernt und abgemeldet.", row.Name);
        }
        catch (Exception exception)
        {
            ErrorMessage = ErrorMessages.For(exception);
        }

        await LoadAccountDevicesAsync();
    }

    private async Task LoadPasskeysAsync()
    {
        try
        {
            var items = await _api.GetPasskeysAsync();
            Passkeys.Clear();
            foreach (var item in items)
            {
                PasskeyItemViewModel? vm = null;
                vm = new PasskeyItemViewModel(
                    item,
                    new AsyncRelayCommand(() => RemovePasskeyAsync(vm!)));
                Passkeys.Add(vm);
            }

            OnPropertyChanged(nameof(HasPasskeys));
        }
        catch (Exception exception)
        {
            ClientLog.Warning(exception, "Could not load the passkey list.");
        }
    }

    [RelayCommand]
    private async Task RefreshPasskeysAsync() => await LoadPasskeysAsync();

    [RelayCommand]
    private async Task AddPasskeyAsync()
    {
        if (IsPasskeyBusy)
        {
            return;
        }

        if (string.IsNullOrEmpty(PasskeyPassword))
        {
            PasskeyStatus = AppLocalization.Translate("Bitte gib dein aktuelles Passwort ein.");
            return;
        }

        if (TwoFactorEnabled && string.IsNullOrWhiteSpace(PasskeyTotpCode))
        {
            PasskeyStatus = AppLocalization.Translate("Bitte gib deinen Zwei-Faktor-Code ein.");
            return;
        }

        IsPasskeyBusy = true;
        PasskeyStatus = AppLocalization.Translate("Browser wird geöffnet …");
        try
        {
            var password = PasskeyPassword;
            var code = TwoFactorEnabled ? PasskeyTotpCode.Trim() : null;
            // Neither is needed again: the ceremony is already authorized.
            PasskeyPassword = string.Empty;
            PasskeyTotpCode = string.Empty;
            var ceremony = await _passkeyService.BeginRegistrationAsync(PasskeyNickname, password, code);
            var url = _passkeyService.BrowserUrl(ceremony);
            _passkeyService.OpenBrowser(url);
            PasskeyStatus = AppLocalization.Translate("Bestätige den Passkey im Browser …");
            var status = await _passkeyService.WaitForStatusAsync(ceremony, registration: true);
            if (status is null || !string.Equals(status.State, "completed", StringComparison.OrdinalIgnoreCase))
            {
                PasskeyStatus = AppLocalization.Translate(status?.Message ?? "Die Passkey-Registrierung wurde nicht abgeschlossen.");
                return;
            }

            PasskeyStatus = AppLocalization.Translate(status.Message ?? "Passkey registriert.");
            await LoadPasskeysAsync();
        }
        catch (Exception exception)
        {
            PasskeyStatus = ErrorMessages.For(exception);
        }
        finally
        {
            IsPasskeyBusy = false;
        }
    }

    private async Task RemovePasskeyAsync(PasskeyItemViewModel passkey)
    {
        if (IsPasskeyBusy)
        {
            return;
        }

        if (!ConfirmOrArmRemoval(passkey.IsConfirmingRemoval, confirming => passkey.IsConfirmingRemoval = confirming))
        {
            return;
        }

        IsPasskeyBusy = true;
        try
        {
            await _api.DeletePasskeyAsync(passkey.Id);
            await LoadPasskeysAsync();
            PasskeyStatus = AppLocalization.Translate("Passkey entfernt.");
        }
        catch (Exception exception)
        {
            PasskeyStatus = ErrorMessages.For(exception);
        }
        finally
        {
            IsPasskeyBusy = false;
        }
    }

    /// <summary>
    /// The two-click removal: the first click arms it and returns false, the
    /// second one within the window returns true.
    /// </summary>
    /// <remarks>
    /// Arming must not be awaited by the command that calls this. An
    /// asynchronous command is disabled while it runs; with the window
    /// awaited inside it, the button was disabled for exactly the seconds it
    /// read "really remove?", and enabled again once the question was gone.
    /// No device and no passkey could be removed at all.
    /// </remarks>
    internal static bool ConfirmOrArmRemoval(bool isConfirming, Action<bool> setConfirming, TimeSpan? window = null)
    {
        if (isConfirming)
        {
            setConfirming(false);
            return true;
        }

        _ = ArmRemovalAsync(setConfirming, window);
        return false;
    }

    /// <summary>
    /// Arms a removal for a few seconds: the button asks "really?" and only a
    /// second click removes. Returns once the window has passed.
    /// </summary>
    internal static async Task ArmRemovalAsync(Action<bool> setConfirming, TimeSpan? window = null)
    {
        setConfirming(true);
        await Task.Delay(window ?? TimeSpan.FromSeconds(5));
        setConfirming(false);
    }

    [RelayCommand]
    private void BeginPushToTalkCapture()
    {
        IsCapturingPushToTalkKey = true;
        OnPropertyChanged(nameof(PttCaptureLabel));
        ErrorMessage = null;
    }

    public void CapturePushToTalkKey(string key)
    {
        if (!IsCapturingPushToTalkKey)
        {
            return;
        }

        if (!AllowedPttKeys.Contains(key, StringComparer.Ordinal))
        {
            ErrorMessage = AppLocalization.Translate("Bitte wähle eine Modifier-, Funktion- oder Navigationstaste.");
            IsCapturingPushToTalkKey = false;
            OnPropertyChanged(nameof(PttCaptureLabel));
            return;
        }

        PushToTalkKey = key;
        IsCapturingPushToTalkKey = false;
        ErrorMessage = null;
        OnPropertyChanged(nameof(PttKeyLabel));
        OnPropertyChanged(nameof(PttCaptureLabel));
    }

    [RelayCommand]
    private async Task MeasureAudioLatencyAsync()
    {
        if (IsMeasuringAudioLatency)
        {
            return;
        }

        if (_voice.IsActive)
        {
            AudioLatencyStatus = AppLocalization.Translate("Bitte zuerst die aktive Voice-Sitzung verlassen.");
            return;
        }

        IsMeasuringAudioLatency = true;
        AudioLatencyStatus = AppLocalization.Translate("Testton wird abgespielt und aufgenommen …");
        try
        {
            await StopMicTestIfOwnedAsync();
            var settings = _settingsStore.Current;
            var input = SelectedInputDevice?.Name ?? settings.InputDevice;
            var output = SelectedOutputDevice?.Name ?? settings.OutputDevice;
            // Opens and closes both devices: on the thread pool, like voice.
            var result = await Task.Run(() => _audioSelfTest.MeasureAsync(input, output));
            AudioLatencyStatus = result.Success
                ? $"{AppLocalization.Translate(result.Message)} · Peak {result.PeakLevel:0.00}"
                : AppLocalization.Translate(result.Message);
        }
        catch (Exception exception)
        {
            AudioLatencyStatus = ErrorMessages.For(exception);
        }
        finally
        {
            IsMeasuringAudioLatency = false;
        }
    }

    [RelayCommand]
    private async Task SaveAsync()
    {
        if (IsSaving)
        {
            return;
        }

        ErrorMessage = null;

        var displayName = ChatText.NormalizeSingleLine(DisplayName);
        if (!ChatText.IsValidDisplayName(displayName, _session.Limits))
        {
            ErrorMessage = AppLocalization.Format(
                "Der Anzeigename muss {0}–{1} Zeichen lang sein.",
                _session.Limits.DisplayNameMinLength,
                _session.Limits.DisplayNameMaxLength);
            return;
        }

        var status = ChatText.NormalizeSingleLine(Status);
        var maxStatusLength = _session.Limits.StatusMaxLength;
        if (status.Length > maxStatusLength)
        {
            ErrorMessage = AppLocalization.Format(
                "Der Status darf maximal {0} Zeichen enthalten.",
                maxStatusLength);
            return;
        }

        IsSaving = true;
        try
        {
            var current = _session.User;
            if (current is not null &&
                (!string.Equals(current.DisplayName, displayName, StringComparison.Ordinal) ||
                 !string.Equals(current.Status, status, StringComparison.Ordinal)))
            {
                var updated = await _api.UpdateProfileAsync(new UpdateProfileRequest(displayName, status));
                _session.UpdateUser(updated);
            }

            var settings = _settingsStore.Current;
            settings.LastUsername = _session.User?.Username ?? settings.LastUsername;
            settings.InputDevice = SelectedInputDevice?.Name ?? settings.InputDevice;
            settings.OutputDevice = SelectedOutputDevice?.Name ?? settings.OutputDevice;
            settings.VoiceMode = UsePushToTalk ? AppSettings.VoiceModePtt : AppSettings.VoiceModeVad;
            settings.PushToTalkKey = PushToTalkKey;
            settings.InputGain = InputGain;
            settings.VadThreshold = VadThreshold;
            settings.OutputVolume = OutputVolume;
            settings.MonitorInput = MonitorInput;
            settings.DesktopNotificationsEnabled = DesktopNotificationsEnabled;
            settings.MessageSoundsEnabled = MessageSoundsEnabled;
            settings.DoNotDisturb = DoNotDisturb;
            settings.NotificationDisplaySeconds = int.TryParse(
                SelectedNotificationDuration?.Value,
                NumberStyles.Integer,
                CultureInfo.InvariantCulture,
                out var notificationSeconds)
                ? Math.Clamp(notificationSeconds, 0, 10)
                : 10;
            settings.DownloadDirectory = DownloadDirectory;
            settings.DownloadDirectoryName = DownloadDirectoryName;
            settings.Theme = SelectedTheme?.Value ?? "dark";
            settings.Accent = SelectedAccent?.Value ?? "amber";
            settings.FontScale = SelectedFontScale?.Value ?? "normal";
            settings.Language = SelectedLanguage?.Value ?? AppSettings.LanguageGerman;
            settings.ReduceMotion = ReduceMotion;
            _settingsStore.Save(settings);
            _theme.Apply(settings);
            _voice.ApplyLiveSettings(settings);

            await StopMicTestIfOwnedAsync();
            CloseRequested?.Invoke(true);
        }
        catch (Exception exception)
        {
            ErrorMessage = ErrorMessages.For(exception);
        }
        finally
        {
            IsSaving = false;
        }
    }

    [RelayCommand]
    private async Task ChooseDownloadDirectoryAsync()
    {
        if (PickDownloadFolderAsync is null)
        {
            return;
        }

        var choice = await PickDownloadFolderAsync();
        if (choice is null)
        {
            return;
        }

        DownloadDirectory = choice.Location;
        DownloadDirectoryName = choice.DisplayName;
    }

    [RelayCommand]
    private void ResetDownloadDirectory()
    {
        DownloadDirectory = string.Empty;
        DownloadDirectoryName = string.Empty;
    }

    [RelayCommand]
    private async Task CancelAsync()
    {
        await StopMicTestIfOwnedAsync();
        CloseRequested?.Invoke(false);
    }

    [RelayCommand]
    private async Task BeginTwoFactorSetupAsync()
    {
        ErrorMessage = null;
        RecoveryCodes = string.Empty;
        try
        {
            if (string.IsNullOrWhiteSpace(TwoFactorPassword))
            {
                ErrorMessage = AppLocalization.Translate("Bitte bestätige dein Passwort, bevor du die Zwei-Faktor-Anmeldung einrichtest.");
                return;
            }

            var setup = await _api.SetupTwoFactorAsync(TwoFactorPassword);
            TwoFactorSecret = setup.Secret;
            TwoFactorUri = setup.OtpAuthUri;
            TwoFactorSetupOpen = true;
            TwoFactorPassword = string.Empty;
        }
        catch (Exception exception)
        {
            ErrorMessage = ErrorMessages.For(exception);
        }
    }

    [RelayCommand]
    private async Task EnableTwoFactorAsync()
    {
        ErrorMessage = null;
        try
        {
            if (string.IsNullOrWhiteSpace(TwoFactorCode))
            {
                ErrorMessage = AppLocalization.Translate("Bitte gib den Code aus deiner Authenticator-App ein.");
                return;
            }

            var result = await _api.EnableTwoFactorAsync(TwoFactorCode.Trim());
            RecoveryCodes = string.Join(Environment.NewLine, result.RecoveryCodes);
            TwoFactorEnabled = true;
            TwoFactorSetupOpen = false;
            TwoFactorSecret = string.Empty;
            TwoFactorUri = string.Empty;
            TwoFactorCode = string.Empty;
            OnPropertyChanged(nameof(TwoFactorStatusLabel));
            try
            {
                // Two-factor authentication is on and the codes are shown
                // (the server shows them once). A failed refresh of the
                // profile must not turn that into an error that hides them.
                await RefreshSessionUserAsync();
            }
            catch (Exception exception)
            {
                ClientLog.Warning(exception, "Could not refresh the profile after enabling two-factor authentication.");
            }

            OnPropertyChanged(nameof(TwoFactorStatusLabel));
        }
        catch (Exception exception)
        {
            ErrorMessage = ErrorMessages.For(exception);
        }
    }

    [RelayCommand]
    private async Task DisableTwoFactorAsync()
    {
        ErrorMessage = null;
        try
        {
            if (string.IsNullOrWhiteSpace(TwoFactorCode))
            {
                ErrorMessage = AppLocalization.Translate("Bitte gib einen Code aus der App oder einen Notfall-Code ein.");
                return;
            }

            await _api.DisableTwoFactorAsync(TwoFactorPassword, TwoFactorCode.Trim());
            TwoFactorEnabled = false;
            TwoFactorSetupOpen = false;
            TwoFactorPassword = string.Empty;
            TwoFactorCode = string.Empty;
            TwoFactorSecret = string.Empty;
            TwoFactorUri = string.Empty;
            RecoveryCodes = string.Empty;
            await RefreshSessionUserAsync();
            OnPropertyChanged(nameof(TwoFactorStatusLabel));
            OnPropertyChanged(nameof(HasRecoveryCodes));
            ShowSavedStatus();
        }
        catch (Exception exception)
        {
            ErrorMessage = ErrorMessages.For(exception);
        }
    }

    [RelayCommand]
    private void DismissError() => ErrorMessage = null;

    /// <summary>Opens a link with the system (an authenticator app for otpauth://); set by the view.</summary>
    public Func<Uri, Task<bool>>? UriLauncher { get; set; }

    /// <summary>Hands the setup link to the authenticator app on this device.</summary>
    [RelayCommand]
    private async Task OpenTwoFactorUriAsync()
    {
        if (UriLauncher is not { } launch || !Uri.TryCreate(TwoFactorUri, UriKind.Absolute, out var uri))
        {
            return;
        }

        if (!await launch(uri))
        {
            ErrorMessage = AppLocalization.Translate(NoAuthenticatorText);
        }
    }

    public const string NoAuthenticatorText =
        "Keine Authenticator-App hat den Link angenommen. Scanne den QR-Code mit einem anderen Gerät oder trage den Schlüssel von Hand ein.";

    [RelayCommand]
    private async Task CopyTwoFactorUriAsync()
    {
        if (await _clipboard.SetTextAsync(TwoFactorUri))
        {
            ShowSavedStatus();
        }
        else
        {
            ErrorMessage = AppLocalization.Translate("Der Einrichtungs-Link konnte nicht kopiert werden.");
        }
    }

    [RelayCommand]
    private async Task CopyRecoveryCodesAsync()
    {
        if (string.IsNullOrWhiteSpace(RecoveryCodes))
        {
            return;
        }

        if (await _clipboard.SetTextAsync(RecoveryCodes))
        {
            ShowSavedStatus();
        }
        else
        {
            ErrorMessage = AppLocalization.Translate("Die Notfall-Codes konnten nicht kopiert werden.");
        }
    }

    private async Task RefreshSessionUserAsync()
    {
        var user = await _api.GetMeAsync();
        _session.UpdateUser(user);
    }

    private bool CanChangeAccount() => !IsAccountBusy;

    [RelayCommand(CanExecute = nameof(CanChangeAccount))]
    private async Task ChangePasswordAsync()
    {
        ErrorMessage = null;
        AccountStatus = string.Empty;
        var minimum = _session.Limits.PasswordMinLength;
        if (string.IsNullOrEmpty(AccountCurrentPassword))
        {
            ErrorMessage = AppLocalization.Translate("Bitte gib dein aktuelles Passwort ein.");
            return;
        }

        if (AccountNewPassword.Length < minimum)
        {
            ErrorMessage = AppLocalization.Format("Das neue Passwort muss mindestens {0} Zeichen lang sein.", minimum);
            return;
        }

        if (!string.Equals(AccountNewPassword, AccountNewPasswordRepeat, StringComparison.Ordinal))
        {
            ErrorMessage = AppLocalization.Translate("Die neuen Passwörter stimmen nicht überein.");
            return;
        }

        IsAccountBusy = true;
        try
        {
            await _api.ChangePasswordAsync(AccountCurrentPassword, AccountNewPassword);
            ClearAccountPasswords();
            AccountStatus = AppLocalization.Translate("Passwort geändert. Alle anderen Geräte wurden abgemeldet.");
            await LoadAccountDevicesAsync();
        }
        catch (Exception exception)
        {
            ErrorMessage = ErrorMessages.For(exception);
        }
        finally
        {
            IsAccountBusy = false;
            ShowSavedStatus();
        }
    }

    [RelayCommand(CanExecute = nameof(CanChangeAccount))]
    private async Task SignOutOtherSessionsAsync()
    {
        ErrorMessage = null;
        DevicesStatus = string.Empty;
        if (string.IsNullOrEmpty(SignOutPassword))
        {
            ErrorMessage = AppLocalization.Translate("Bitte gib dein aktuelles Passwort ein.");
            return;
        }

        IsAccountBusy = true;
        try
        {
            await _api.SignOutOtherSessionsAsync(SignOutPassword);
            SignOutPassword = string.Empty;
            DevicesStatus = AppLocalization.Translate("Alle anderen Geräte wurden abgemeldet.");
            await LoadAccountDevicesAsync();
        }
        catch (Exception exception)
        {
            ErrorMessage = ErrorMessages.For(exception);
        }
        finally
        {
            IsAccountBusy = false;
            ShowSavedStatus();
        }
    }

    private void ClearAccountPasswords()
    {
        AccountCurrentPassword = string.Empty;
        AccountNewPassword = string.Empty;
        AccountNewPasswordRepeat = string.Empty;
    }

    private void ShowSavedStatus()
    {
        OnPropertyChanged(nameof(HasError));
        OnPropertyChanged(nameof(HasRecoveryCodes));
        OnPropertyChanged(nameof(TwoFactorStatusLabel));
    }

    [RelayCommand]
    private async Task CopyFingerprintAsync()
    {
        if (string.IsNullOrWhiteSpace(_session.CertificateFingerprint))
        {
            return;
        }

        var copied = await _clipboard.SetTextAsync(Fingerprint);
        if (!copied)
        {
            ErrorMessage = AppLocalization.Translate("Der Schlüssel des Servers konnte nicht kopiert werden.");
        }
    }

    public async Task CleanupAsync()
    {
        _closed = true;
        ClearSecrets();

        // The volume slider is applied to a running call while it is
        // dragged. After a save this is the saved value anyway; after
        // Cancel, the window's X or Back it puts the saved volume back.
        // Otherwise the call stayed at the abandoned value (silent, for a
        // slider left at zero) although the settings showed the old one.
        _voice.ApplyOutputVolume(_settingsStore.Current.OutputVolume);
        _meterTimer.Stop();
        await StopMicTestIfOwnedAsync();
    }

    /// <summary>
    /// Empties everything typed or shown that is a secret. On mobile this
    /// view model lives as long as the sign-in: a current password typed
    /// and left in the form, the secret of an abandoned two-factor setup or
    /// the recovery codes were still there when the page was opened again,
    /// by whoever held the unlocked phone then.
    /// </summary>
    private void ClearSecrets()
    {
        RecoveryKeyPassword = string.Empty;
        AccountRecovery.Reset();
        IdentityPassword = string.Empty;
        PasskeyPassword = string.Empty;
        PasskeyTotpCode = string.Empty;
        AccountCurrentPassword = string.Empty;
        AccountNewPassword = string.Empty;
        AccountNewPasswordRepeat = string.Empty;
        SignOutPassword = string.Empty;
        TwoFactorPassword = string.Empty;
        TwoFactorCode = string.Empty;
        TwoFactorSecret = string.Empty;
        TwoFactorUri = string.Empty;
        TwoFactorSetupOpen = false;
        RecoveryCodes = string.Empty;
    }

    private async Task LoadDevicesAsync(AppSettings settings)
    {
        try
        {
            // Enumerating devices can block (a Bluetooth device waking up);
            // not on the UI thread while the settings open.
            var (refreshed, error) = await Task.Run(() => (_audioDevices.TryRefreshDevices(out var failure), failure));
            if (!refreshed)
            {
                AudioHint = error ?? AppLocalization.Translate("Audio ist nicht verfügbar.");
                return;
            }

            InputDevices = new ObservableCollection<AudioDeviceOption>(_audioDevices.InputDevices);
            OutputDevices = new ObservableCollection<AudioDeviceOption>(_audioDevices.OutputDevices);
            SelectedInputDevice = FindDevice(InputDevices, settings.InputDevice);
            SelectedOutputDevice = FindDevice(OutputDevices, settings.OutputDevice);
        }
        catch (Exception exception)
        {
            AudioHint = ErrorMessages.For(exception);
        }
    }

    private async Task StartMicTestAsync(AppSettings settings)
    {
        var testSettings = settings.Clone();
        testSettings.InputDevice = SelectedInputDevice?.Name ?? testSettings.InputDevice;
        testSettings.InputGain = InputGain;
        testSettings.VadThreshold = VadThreshold;

        await _voice.StartMicTestAsync(testSettings);
        _micTestOwned = true;
        OnPropertyChanged(nameof(MicTestLabel));
    }

    private async Task StopMicTestIfOwnedAsync()
    {
        if (!_micTestOwned)
        {
            return;
        }

        _micTestOwned = false;
        await _voice.StopMicTestAsync();
        OnPropertyChanged(nameof(MicTestLabel));
    }

    private static AudioDeviceOption? FindDevice(
        IReadOnlyList<AudioDeviceOption> devices,
        string? name)
    {
        if (devices.Count == 0)
        {
            return null;
        }

        return (!string.IsNullOrWhiteSpace(name)
                   ? devices.FirstOrDefault(device =>
                       device.Name.Equals(name, StringComparison.CurrentCultureIgnoreCase))
                   : null)
               ?? devices.FirstOrDefault(device => device.IsDefault)
               ?? devices[0];
    }

    private void UpdateLabels()
    {
        OnPropertyChanged(nameof(InputGainLabel));
        OnPropertyChanged(nameof(VadThresholdLabel));
        OnPropertyChanged(nameof(OutputVolumeLabel));
        OnPropertyChanged(nameof(PttKeyLabel));
        OnPropertyChanged(nameof(PttCaptureLabel));
        OnPropertyChanged(nameof(ShowVad));
        OnPropertyChanged(nameof(HasError));
    }

    private static string PrettyKey(string key) => key switch
    {
        "LeftAlt" => "Alt",
        "RightAlt" => "Alt Gr",
        "LeftCtrl" => AppLocalization.Translate("Strg"),
        "RightCtrl" => AppLocalization.Translate("Strg rechts"),
        "LeftShift" => "Shift",
        "RightShift" => AppLocalization.Translate("Shift rechts"),
        "Space" => AppLocalization.Translate("Leertaste"),
        _ => key
    };

    partial void OnInputGainChanged(double value)
    {
        OnPropertyChanged(nameof(InputGainLabel));
        if (_micTestOwned)
            _voice.SetMicTestGain(value);
    }

    partial void OnVadThresholdChanged(double value) => OnPropertyChanged(nameof(VadThresholdLabel));

    partial void OnOutputVolumeChanged(double value)
    {
        OnPropertyChanged(nameof(OutputVolumeLabel));
        _voice.ApplyOutputVolume(value);
    }

    partial void OnUsePushToTalkChanged(bool value) => UpdateLabels();

    partial void OnIsCapturingPushToTalkKeyChanged(bool value) =>
        OnPropertyChanged(nameof(PttCaptureLabel));

    partial void OnErrorMessageChanged(string? value) => OnPropertyChanged(nameof(HasError));

    partial void OnSelectedInputDeviceChanged(AudioDeviceOption? value)
    {
        if (_initialized && _micTestOwned)
            _ = RestartMicTestAsync();
    }

    private async Task RestartMicTestAsync()
    {
        try
        {
            await _voice.StopMicTestAsync();
            _micTestOwned = false;
            // StartMicTestAsync applies the selected device to a copy. Writing
            // it into the live settings here applied (and later saved) a
            // device the user had not confirmed and might cancel.
            await StartMicTestAsync(_settingsStore.Current);
        }
        catch (Exception exception)
        {
            ErrorMessage = exception is VoiceServiceException
                ? exception.Message
                : ErrorMessages.For(exception);
        }
    }
}


public sealed record SettingsOption(string Value, string Label)
{
    public override string ToString() => Label;
}
