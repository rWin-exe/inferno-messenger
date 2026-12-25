using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Inferno.Client.Localization;
using Inferno.Client.Models;
using Inferno.Client.Services;
using Inferno.Shared.Contracts;

namespace Inferno.Client.ViewModels;

/// <summary>
/// The account identity in the main window: a device that waits for another
/// one of the account to confirm it (or for the recovery key), a device that
/// can confirm a new one, and the recovery key to keep.
/// </summary>
public partial class ShellViewModel
{
    private Guid? _deviceToApprove;
    private bool _askedForPairingMessages;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasAccountIdentityBanner))]
    public partial string? AccountIdentityBannerText { get; set; }

    /// <summary>This device waits for confirmation: without another device, the recovery key confirms it.</summary>
    [ObservableProperty]
    public partial bool CanRecoverWithKey { get; set; }

    public AccountRecoveryViewModel AccountRecovery => field ??= new AccountRecoveryViewModel(RecoverWithKeyAsync);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanScanPairingQr))]
    public partial bool CanApproveDevice { get; set; }

    /// <summary>A new device waits for this one to confirm it; „Entfernen“ signs it out instead.</summary>
    [ObservableProperty]
    public partial bool CanRemoveWaitingDevice { get; set; }

    /// <summary>This device waits for confirmation and can show its QR code for another one to scan.</summary>
    [ObservableProperty]
    public partial bool CanShowPairingQr { get; set; }

    /// <summary>
    /// Reads a QR code with the camera and returns its text, or null if
    /// nothing was read. Set by the platforms that have a camera: it scans
    /// a new device's code and a contact's safety number.
    /// </summary>
    public Func<Task<string?>>? QrScanner
    {
        get;
        set
        {
            field = value;
            OnPropertyChanged(nameof(CanScanPairingQr));
            OnPropertyChanged(nameof(CanScanWhisperSafetyNumber));
        }
    }

    public bool CanScanPairingQr => CanApproveDevice && QrScanner is not null;

    [ObservableProperty]
    public partial bool IsPairingVisible { get; set; }

    [ObservableProperty]
    public partial string? PairingTitle { get; set; }

    [ObservableProperty]
    public partial string? PairingText { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPairingCode))]
    public partial string? PairingCode { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPairingQr))]
    public partial string? PairingQrText { get; set; }

    /// <summary>Both screens show the code and the owner has to say whether they are the same.</summary>
    [ObservableProperty]
    public partial bool CanDecidePairing { get; set; }

    [ObservableProperty]
    public partial bool IsPairingWaiting { get; set; }

    [ObservableProperty]
    public partial string? PairingCloseText { get; set; }

    public bool HasPairingCode => !string.IsNullOrEmpty(PairingCode);

    public bool HasPairingQr => !string.IsNullOrEmpty(PairingQrText);

    /// <summary>The banner is about something only the security settings can resolve.</summary>
    [ObservableProperty]
    public partial bool AccountIdentityBannerOpensSettings { get; set; }

    public bool HasAccountIdentityBanner => !string.IsNullOrEmpty(AccountIdentityBannerText);

    /// <summary>The banner is a notice the user only has to read once.</summary>
    [ObservableProperty]
    public partial bool CanDismissAccountIdentityBanner { get; set; }

    /// <summary>The user has read that this system has no keychain; the settings keep saying it.</summary>
    [RelayCommand]
    private void DismissAccountIdentityBanner()
    {
        var settings = _settingsStore.Current.Clone();
        settings.NoKeychainNoticeDismissed = true;
        _settingsStore.Save(settings);
        UpdateAccountIdentityBanner();
    }

    private void OnAccountIdentityChanged() => Dispatcher.UIThread.Post(UpdateAccountIdentityBanner);

    private void OnDevicePairingChanged() => Dispatcher.UIThread.Post(UpdateDevicePairing);

    private DevicePairingStage _lastPairingStage;

    /// <summary>Decrypts the previews of all rooms and whispers once more, from the lists the server gives.</summary>
    private async Task ShowPreviewsAgainAsync()
    {
        try
        {
            await ShowLastRoomMessagesAsync(await _api.GetChannelsAsync());
            await ShowLastWhisperMessagesAsync(await _api.GetWhispersAsync());
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            ClientLog.Warning(exception, "Could not show the previews again after this device was confirmed.");
        }
    }

    private void UpdateDevicePairing()
    {
        if (_detached)
        {
            return;
        }

        var pairing = _e2ee.Pairing;
        var wasVisible = IsPairingVisible;
        if (pairing.Stage == DevicePairingStage.Done && !pairing.IsHolder && _lastPairingStage != DevicePairingStage.Done)
        {
            // Confirmed just now: the previews in the list were made before this
            // device could read anything and said so; with the vault they can be read.
            _ = ShowPreviewsAgainAsync();
        }

        _lastPairingStage = pairing.Stage;
        var other = string.IsNullOrWhiteSpace(pairing.OtherDeviceName)
            ? AppLocalization.Translate("Unbenannt")
            : pairing.OtherDeviceName;
        IsPairingVisible = pairing.Stage != DevicePairingStage.None;
        PairingTitle = AppLocalization.Translate(pairing.IsHolder ? "Neues Gerät bestätigen" : "Dieses Gerät bestätigen");
        PairingCode = pairing.Stage == DevicePairingStage.Compare ? pairing.Code : null;
        PairingQrText = pairing.Stage == DevicePairingStage.ShowQr ? pairing.QrText : null;
        CanDecidePairing = pairing.Stage == DevicePairingStage.Compare;
        IsPairingWaiting = pairing.Stage == DevicePairingStage.Waiting;
        PairingCloseText = AppLocalization.Translate(
            pairing.Stage is DevicePairingStage.Waiting or DevicePairingStage.Compare ? "Abbrechen" : "Schließen");
        PairingText = pairing.Stage switch
        {
            DevicePairingStage.Waiting when pairing.IsHolder => AppLocalization.Format(
                "Warte auf „{0}“. Das neue Gerät muss dafür geöffnet und angemeldet sein.", other),
            DevicePairingStage.Waiting => AppLocalization.Format(
                "Warte auf „{0}“. Bestätige den Code auch dort.", other),
            DevicePairingStage.Compare when pairing.IsHolder => AppLocalization.Format(
                "Zeigt „{0}“ denselben Code? Bestätige nur, wenn das Gerät vor dir liegt und du es selbst angemeldet hast. Ein Gerät, das du nicht kennst, bestätigst du nie.", other),
            DevicePairingStage.Compare => AppLocalization.Format(
                "Zeigt „{0}“ denselben Code? Wähle nur dann „Stimmt überein“.", other),
            DevicePairingStage.ShowQr => AppLocalization.Translate(
                "Scanne diesen Code mit einem Handy oder Tablet, das schon bestätigt ist: dort im Hinweis oben auf „QR-Code scannen“ tippen. Zeige ihn niemandem sonst. Ohne Kamera wählst du auf dem anderen Gerät „Bestätigen“ und vergleichst sechs Ziffern."),
            DevicePairingStage.Done when pairing.IsHolder => AppLocalization.Format(
                "„{0}“ ist bestätigt und bekommt ab jetzt verschlüsselte Nachrichten.", other),
            DevicePairingStage.Done => AppLocalization.Translate(
                "Dieses Gerät ist bestätigt und bekommt ab jetzt verschlüsselte Nachrichten."),
            DevicePairingStage.Failed => pairing.Message,
            _ => null
        };
        if (wasVisible != IsPairingVisible)
        {
            // The notice above offers to start what the panel now shows.
            UpdateAccountIdentityBanner();
        }
    }

    private void UpdateAccountIdentityBanner()
    {
        // What the security notices offer, and which device the banner asks
        // about instead of a card, depend on it as well.
        RefreshSecurityNoticeCards();

        if (_detached)
        {
            return;
        }

        AccountIdentityBannerOpensSettings = false;
        CanRemoveWaitingDevice = false;
        CanShowPairingQr = false;
        CanRecoverWithKey = false;
        CanDismissAccountIdentityBanner = false;

        // The key store comes first: without it nothing else about the
        // keys of this device can be relied on.
        if (_e2ee.KeyStoreProblem != KeyStoreProblem.None)
        {
            _deviceToApprove = null;
            CanApproveDevice = false;
            AccountIdentityBannerOpensSettings = true;
            AccountIdentityBannerText = AppLocalization.Translate(_e2ee.KeyStoreProblem == KeyStoreProblem.Unreadable
                ? E2eeService.KeyStoreUnreadableText
                : E2eeService.KeyStoreNotWritableText);
            return;
        }

        switch (_e2ee.IdentityStatus)
        {
            case AccountIdentityStatus.Replaced:
                _deviceToApprove = null;
                CanApproveDevice = false;
                AccountIdentityBannerOpensSettings = true;
                AccountIdentityBannerText = AppLocalization.Translate(
                    "Die Konto-Identität wurde von einem anderen Gerät ersetzt. Warst du das nicht, stelle sie in den Einstellungen unter Sicherheit wieder her und ändere dein Passwort.");
                break;
            case AccountIdentityStatus.AwaitingApproval:
                _deviceToApprove = null;
                CanApproveDevice = false;
                CanShowPairingQr = !IsPairingVisible;
                CanRecoverWithKey = !IsPairingVisible;
                if (!_askedForPairingMessages)
                {
                    // A comparison another device started while this one
                    // was not running waits on the server.
                    _askedForPairingMessages = true;
                    _ = ProcessDevicePairingSafelyAsync();
                }

                AccountIdentityBannerText = AppLocalization.Translate(
                    "Dieses Gerät ist noch nicht bestätigt. Bestätige es auf einem anderen deiner Geräte; bis dahin bekommt es keine neuen verschlüsselten Nachrichten.");
                break;
            case AccountIdentityStatus.Certified when _e2ee.DevicesAwaitingApproval.FirstOrDefault() is { } waiting:
                _deviceToApprove = waiting.DeviceId;
                CanApproveDevice = !IsPairingVisible;
                CanRemoveWaitingDevice = !IsPairingVisible;
                AccountIdentityBannerText = AppLocalization.Format(
                    "Neues Gerät „{0}“ wartet auf deine Bestätigung. Dafür vergleichst du beide Geräte; bestätige es nur, wenn du es selbst angemeldet hast.",
                    string.IsNullOrWhiteSpace(waiting.Name) ? AppLocalization.Translate("Unbenannt") : waiting.Name);
                break;
            default:
                _deviceToApprove = null;
                CanApproveDevice = false;
                // Said once, plainly: without a keychain the keys lie on
                // disk protected by file permissions only.
                CanDismissAccountIdentityBanner = _e2ee.Keychain is null && !_settingsStore.Current.NoKeychainNoticeDismissed;
                AccountIdentityBannerText = CanDismissAccountIdentityBanner
                    ? AppLocalization.Translate(E2eeService.NoKeychainText)
                    : null;
                break;
        }
    }

    /// <summary>
    /// What is left when neither another device nor the recovery key is: a
    /// new account identity, in the security settings (as are a key store
    /// that fails and an identity replaced from elsewhere).
    /// </summary>
    [RelayCommand]
    private Task OpenSecuritySettingsAsync() => OpenSettingsCoreAsync(SettingsSection.Security);

    /// <summary>No other device is left: the recovery key confirms this one, and the history becomes readable.</summary>
    private async Task RecoverWithKeyAsync(string recoveryKey)
    {
        await _e2ee.RecoverWithKeyAsync(recoveryKey);
        ShowToast("Dieses Gerät ist mit deinem Wiederherstellungsschlüssel bestätigt.");
        UpdateAccountIdentityBanner();
        ReloadOpenConversation();
    }

    /// <summary>
    /// The device holds a recovery key nobody confirmed as kept. The service
    /// says so with every look at the vault; the key is offered once per run
    /// of the app (the settings show it again on request).
    /// </summary>
    private void OnRecoveryKeyNeedsKeeping(string recoveryKey) =>
        Dispatcher.UIThread.Post(() => _ = OfferRecoveryKeyAsync(recoveryKey));

    private async Task OfferRecoveryKeyAsync(string recoveryKey)
    {
        if (_detached || _e2ee.RecoveryKeyConfirmed)
        {
            return;
        }

        try
        {
            await _dialogs.ShowRecoveryKeyAsync(
                new RecoveryKeyViewModel(recoveryKey, _e2ee.ConfirmRecoveryKeyKept, _clipboard.SetTextAsync)
                {
                    Reason = _e2ee.RecoveryKeyReason
                },
                oncePerRun: true);
        }
        catch (Exception exception)
        {
            ClientLog.Warning(exception, "Could not show the recovery key.");
        }
    }

    [RelayCommand]
    private async Task ApproveDeviceAsync()
    {
        if (_deviceToApprove is not { } deviceId)
        {
            return;
        }

        try
        {
            await _e2ee.StartDevicePairingAsync(deviceId);
        }
        catch (Exception exception)
        {
            ShowToast(ErrorMessages.For(exception), error: true);
        }
    }

    /// <summary>
    /// „Entfernen“ on the banner of a new device: it was not the owner. The
    /// device is signed out and its keys revoked; the notices about it are
    /// answered on the server.
    /// </summary>
    [RelayCommand]
    private async Task RemoveWaitingDeviceAsync()
    {
        if (_deviceToApprove is not { } deviceId)
        {
            return;
        }

        var name = _e2ee.DevicesAwaitingApproval.FirstOrDefault(device => device.DeviceId == deviceId)?.Name;
        try
        {
            CanRemoveWaitingDevice = false;
            await RemoveFromAccountAsync(new RemoveAccountDeviceRequest(DeviceId: deviceId));
            ShowToast(string.IsNullOrWhiteSpace(name)
                ? AppLocalization.Translate("Das Gerät wurde entfernt und abgemeldet.")
                : AppLocalization.Format("„{0}“ wurde entfernt und abgemeldet.", name));
        }
        catch (Exception exception)
        {
            ShowToast(ErrorMessages.For(exception), error: true);
        }

        await RefreshAccountIdentitySafelyAsync();
    }

    /// <summary>On the device that holds the identity: scans the new device's QR code and confirms it.</summary>
    [RelayCommand]
    private async Task ScanPairingQrAsync()
    {
        if (QrScanner is not { } scanner)
        {
            return;
        }

        try
        {
            string? text;
            try
            {
                text = await scanner();
            }
            catch (OperationCanceledException)
            {
                // The user left the camera without taking a photo.
                return;
            }

            if (text is null)
            {
                ShowToast("Kein QR-Code erkannt. Halte die Kamera ruhig und nah an den Code, oder wähle „Bestätigen“ und vergleiche die Ziffern.", error: true);
                return;
            }

            await _e2ee.ApproveDeviceByQrAsync(text);
        }
        catch (Exception exception)
        {
            ShowToast(ErrorMessages.For(exception), error: true);
        }
    }

    [RelayCommand]
    private void ShowPairingQr()
    {
        try
        {
            _e2ee.ShowDevicePairingQr();
        }
        catch (Exception exception)
        {
            ShowToast(ErrorMessages.For(exception), error: true);
        }
    }

    [RelayCommand]
    private async Task ConfirmPairingAsync()
    {
        CanDecidePairing = false;
        try
        {
            await _e2ee.ConfirmDevicePairingAsync();
        }
        catch (Exception exception)
        {
            ShowToast(ErrorMessages.For(exception), error: true);
            UpdateDevicePairing();
        }
    }

    [RelayCommand]
    private async Task RejectPairingAsync()
    {
        CanDecidePairing = false;
        try
        {
            await _e2ee.RejectDevicePairingAsync();
        }
        catch (Exception exception)
        {
            ClientLog.Warning(exception, "Could not call the device comparison off.");
            UpdateDevicePairing();
        }
    }

    [RelayCommand]
    private async Task ClosePairingAsync()
    {
        try
        {
            await _e2ee.CloseDevicePairingAsync();
        }
        catch (Exception exception)
        {
            ClientLog.Warning(exception, "Could not close the device comparison.");
        }
    }

    private async Task ProcessDevicePairingSafelyAsync()
    {
        try
        {
            await _e2ee.ProcessDevicePairingMessagesAsync();
        }
        catch (Exception exception)
        {
            ClientLog.Warning(exception, "Could not take the messages of a device comparison.");
        }
    }

    private async Task RefreshAccountIdentitySafelyAsync()
    {
        try
        {
            await _e2ee.RefreshAccountIdentityAsync();
        }
        catch (Exception exception)
        {
            ClientLog.Warning(exception, "Could not refresh the account identity.");
        }
    }

    private async Task TakeIdentityTransfersSafelyAsync()
    {
        try
        {
            await _e2ee.TakeIdentityTransfersAsync();
        }
        catch (Exception exception)
        {
            ClientLog.Warning(exception, "Could not take the account identity handed over.");
        }
    }
}
