using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Inferno.Client.Localization;
using Inferno.Client.Models;
using Inferno.Client.Services;
using Inferno.Shared.Contracts;

namespace Inferno.Client.ViewModels;

/// <summary>
/// "Verifiziert": the owner compared the safety number with a contact. Set
/// in the lock flyout of a whisper, shown wherever the contact appears: the
/// whisper's header, the whisper list, the member and contact lists and
/// the voice room. The own account is shown neither way.
/// </summary>
public partial class ShellViewModel
{
    /// <summary>Whether the owner compared the safety number with the peer of the open whisper; unverified without one.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsWhisperVerified))]
    [NotifyPropertyChangedFor(nameof(IsWhisperUnverified))]
    [NotifyPropertyChangedFor(nameof(IsWhisperVerificationChanged))]
    [NotifyPropertyChangedFor(nameof(ShowEncryptedLabel))]
    [NotifyPropertyChangedFor(nameof(CanConfirmWhisperSafetyNumber))]
    [NotifyPropertyChangedFor(nameof(CanScanWhisperSafetyNumber))]
    [NotifyPropertyChangedFor(nameof(CanWithdrawWhisperVerification))]
    public partial ContactVerification WhisperVerification { get; set; }

    /// <summary>
    /// A change of the peer's safety number waits for the owner to accept
    /// it (the notice above the composer). The flyout shows the new number
    /// to compare; it can be verified once the change is accepted.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanConfirmWhisperSafetyNumber))]
    [NotifyPropertyChangedFor(nameof(CanScanWhisperSafetyNumber))]
    public partial bool IsWhisperChangePending { get; set; }

    public bool IsWhisperVerified => WhisperVerification == ContactVerification.Verified;
    public bool IsWhisperUnverified => WhisperVerification == ContactVerification.Unverified;
    public bool IsWhisperVerificationChanged => WhisperVerification == ContactVerification.Changed;

    /// <summary>
    /// The header's label for encrypted: a private room, or a whisper whose
    /// number was not compared. For a verified whisper, and for one whose
    /// number changed since, the header says that instead.
    /// </summary>
    public bool ShowEncryptedLabel => IsConversationEncrypted && IsWhisperUnverified;

    /// <summary>"Nummern stimmen überein": a number to compare, not verified, no change waiting to be accepted.</summary>
    public bool CanConfirmWhisperSafetyNumber =>
        HasWhisperSafetyNumber && !IsWhisperVerified && !IsWhisperChangePending;

    public bool CanScanWhisperSafetyNumber => CanConfirmWhisperSafetyNumber && QrScanner is not null;

    public bool CanWithdrawWhisperVerification => !IsWhisperUnverified;

    private void OnContactVerificationChanged() => Dispatcher.UIThread.Post(RefreshVerification);

    /// <summary>Another device of the account changed a vault record: the verifications are read at once.</summary>
    private void OnVaultRecordChanged(VaultRecordChangedDto change) => _e2ee.NoteVaultRecordChanged(change.Kind, change.Revision);

    /// <summary>
    /// The owner verified contacts on another device under an identity this
    /// device had not accepted (a change waiting here, or another one taken
    /// on trust); it goes by the verified one now, as if confirmed here: the
    /// notice is refreshed, and the open conversation is read again.
    /// </summary>
    private void OnIdentitiesAcceptedFromVault(IReadOnlyList<Guid> accepted) => Dispatcher.UIThread.Post(() =>
    {
        if (_detached)
        {
            return;
        }

        RefreshKeyChangeNotice();
        ReloadOpenConversation();
        if (IsWhisperActive && SelectedWhisper is { } whisper && accepted.Contains(whisper.OtherUserId))
        {
            _ = UpdateWhisperSafetyNumberAsync(whisper);
        }
    });

    /// <summary>Takes the state of every account on screen from the ledger.</summary>
    private void RefreshVerification()
    {
        if (_detached)
        {
            return;
        }

        foreach (var member in _memberMap.Values)
        {
            member.Verification = _e2ee.VerificationOf(member.Id);
        }

        foreach (var whisper in _whisperMap.Values)
        {
            whisper.Verification = _e2ee.VerificationOf(whisper.OtherUserId);
        }

        foreach (var contact in _contactMap.Values)
        {
            contact.Verification = _e2ee.VerificationOf(contact.UserId);
        }

        RefreshWhisperVerification();
    }

    private void RefreshWhisperVerification()
    {
        var peer = IsWhisperActive ? SelectedWhisper?.OtherUserId : null;
        WhisperVerification = peer is { } id ? _e2ee.VerificationOf(id) : ContactVerification.Unverified;
        IsWhisperChangePending = peer is { } changed && _e2ee.PendingDeviceChanges.Contains(changed);
    }

    /// <summary>The owner compared the digits on screen with the contact's: nothing more is asked.</summary>
    [RelayCommand]
    private void ConfirmWhisperSafetyNumber()
    {
        if (SelectedWhisper is not { } whisper || !HasWhisperSafetyNumber)
        {
            return;
        }

        ReportSafetyNumberCheck(whisper, _e2ee.MarkVerified(whisper.OtherUserId, WhisperSafetyNumber), scanned: false);
    }

    /// <summary>Scans the code the contact's device shows in the same whisper.</summary>
    [RelayCommand]
    private async Task ScanWhisperSafetyNumberAsync()
    {
        if (QrScanner is not { } scanner || SelectedWhisper is not { } whisper)
        {
            return;
        }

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
        catch (Exception exception)
        {
            ShowToast(ErrorMessages.For(exception), error: true);
            return;
        }

        if (text is null)
        {
            ShowToast("Kein QR-Code erkannt. Halte die Kamera ruhig und nah an den Code, oder vergleicht die Ziffern.", error: true);
            return;
        }

        // The code belongs to the whisper that was open when the camera
        // started, whatever is open now.
        ReportSafetyNumberCheck(whisper, _e2ee.VerifyScannedCode(whisper.OtherUserId, text), scanned: true);
    }

    [RelayCommand]
    private void WithdrawWhisperVerification()
    {
        if (SelectedWhisper is { } whisper)
        {
            _e2ee.WithdrawVerification(whisper.OtherUserId);
        }
    }

    private void ReportSafetyNumberCheck(WhisperItemViewModel whisper, SafetyNumberCheck check, bool scanned)
    {
        switch (check)
        {
            case SafetyNumberCheck.Verified:
                ShowToast(AppLocalization.Format(
                    scanned ? "Die Codes stimmen überein: {0} ist jetzt verifiziert." : "{0} ist jetzt verifiziert.",
                    whisper.DisplayName));
                break;
            case SafetyNumberCheck.Mismatch:
                ShowToast("Die Codes stimmen nicht überein. Schreibt nichts Vertrauliches, bis ihr den Grund kennt.", error: true);
                break;
            case SafetyNumberCheck.OtherConversation:
                ShowToast(AppLocalization.Format("Das ist nicht der Code dieses Gesprächs. Scanne den Code, den {0} in eurem Flüstern zeigt.", whisper.DisplayName), error: true);
                break;
            case SafetyNumberCheck.NotACode:
                ShowToast("Kein Inferno-Code. Scanne den QR-Code, den das Schloss in eurem Flüstern zeigt.", error: true);
                break;
            case SafetyNumberCheck.ChangePending:
                ShowToast("Bestätige zuerst die neue Sicherheitsnummer über dem Eingabefeld.", error: true);
                RefreshWhisperVerification();
                break;
            case SafetyNumberCheck.Outdated:
                ShowToast("Die Sicherheitsnummer hat sich gerade geändert. Vergleicht sie erneut.", error: true);
                if (SelectedWhisper?.Id == whisper.Id)
                {
                    _ = UpdateWhisperSafetyNumberAsync(whisper);
                }

                break;
        }
    }
}
