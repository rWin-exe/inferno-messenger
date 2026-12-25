using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.Input;
using Inferno.Client.Localization;
using Inferno.Client.Models;
using Inferno.Client.Services;
using Inferno.Shared.Contracts;

namespace Inferno.Client.ViewModels;

/// <summary>
/// Security notices about the own account (new sign-in, passkey, encryption
/// device, two-factor sign-in) as cards at the top of the main area. They
/// stay until they are handled on one of the account's devices, so the
/// owner notices a change they did not make on whichever device they open
/// next; a toast that vanished after a few seconds went unread.
/// </summary>
public partial class ShellViewModel
{
    /// <summary>Notices handled on another device while the list was being fetched; the fetched list must not bring them back.</summary>
    private readonly HashSet<long> _handledSecurityNotices = [];

    /// <summary>The account's unhandled notices this device shows in some form, by ID.</summary>
    private readonly Dictionary<long, SecurityNoticeDto> _securityNoticeData = [];

    /// <summary>Cards only this device shows (the reminder to change the password), newest first.</summary>
    private readonly List<SecurityNoticeItemViewModel> _localSecurityCards = [];

    public ObservableCollection<SecurityNoticeItemViewModel> SecurityNotices { get; } = [];

    public bool HasSecurityNotices => SecurityNotices.Count > 0;

    /// <summary>
    /// A notice this device caused itself is no news here: the sign-in,
    /// passkey or setting was made on it, and its own encryption key was
    /// registered by it. The account's other devices still show it.
    /// </summary>
    internal static bool IsOwnSecurityNotice(SecurityNoticeDto notice, Guid? ownSessionId, Guid? ownDeviceId) =>
        (notice.ActorSessionId is { } actor && actor == ownSessionId) ||
        (notice.Kind == SecurityNoticeKinds.DeviceKeyAdded && notice.SubjectId is { } device && device == ownDeviceId);

    /// <summary>
    /// Which notices get a card of their own, newest first, with the notices
    /// each card answers along with itself. A new device of the owner is one
    /// event, not three: its sign-in goes with its device; and while the
    /// device waits for this one to confirm it, the banner asks about it
    /// (<paramref name="awaitingDevices"/>) and its notices get no card.
    /// </summary>
    internal static IReadOnlyList<(SecurityNoticeDto Notice, IReadOnlyList<long> Companions)> CardsFor(
        IEnumerable<SecurityNoticeDto> notices,
        IReadOnlySet<Guid> awaitingDevices)
    {
        var all = notices.ToArray();
        var deviceSessions = all
            .Where(notice => notice.Kind == SecurityNoticeKinds.DeviceKeyAdded && notice.ActorSessionId is not null)
            .Select(notice => notice.ActorSessionId!.Value)
            .ToHashSet();
        return all
            .Where(notice => !(notice.Kind == SecurityNoticeKinds.DeviceKeyAdded &&
                               notice.SubjectId is { } device && awaitingDevices.Contains(device)))
            .Where(notice => !(notice.Kind == SecurityNoticeKinds.SignedIn &&
                               notice.SubjectId is { } session && deviceSessions.Contains(session)))
            .OrderByDescending(notice => notice.Id)
            .Select(notice => (notice, (IReadOnlyList<long>)(notice.Kind == SecurityNoticeKinds.DeviceKeyAdded
                ? [.. all.Where(other => other.Kind == SecurityNoticeKinds.SignedIn &&
                                         other.SubjectId is { } session && session == notice.ActorSessionId)
                    .Select(other => other.Id)]
                : [])))
            .ToArray();
    }

    private void OnSecurityNotice(SecurityNoticeDto notice)
    {
        Dispatcher.UIThread.Post(() =>
        {
            switch (notice.Kind)
            {
                case SecurityNoticeKinds.IdentityTransferAvailable:
                    // Another device of the account handed the identity to
                    // this one: fetch it, nothing to show.
                    if (notice.SubjectId == _e2ee.DeviceId)
                    {
                        _ = TakeIdentityTransfersSafelyAsync();
                    }

                    return;
                case SecurityNoticeKinds.DevicePairingMessage:
                    // A step of the comparison with another device of the
                    // account; what it leads to shows in the panel.
                    if (notice.SubjectId == _e2ee.DeviceId)
                    {
                        _ = ProcessDevicePairingSafelyAsync();
                    }

                    return;
                case SecurityNoticeKinds.DeviceKeyAdded:
                case SecurityNoticeKinds.AccountIdentityReplaced:
                    // A new device may wait for this one to confirm it.
                    _ = RefreshAccountIdentitySafelyAsync();
                    break;
                case SecurityNoticeKinds.DeviceRemoved:
                    // No further copy for a device that is gone.
                    _e2ee.ForgetSendKeys();
                    break;
            }

            if (!RememberSecurityNotice(notice))
            {
                return;
            }

            RefreshSecurityNoticeCards();
            if (!_windowActive &&
                _notifications.IsSupported &&
                _settingsStore.Current is { DoNotDisturb: false, DesktopNotificationsEnabled: true } &&
                SecurityNoticeItemViewModel.For(notice, DateTimeOffset.UtcNow) is { } card)
            {
                _ = _notifications.ShowAsync(AppLocalization.Translate("Sicherheitshinweis"), card.Text);
            }
        });
    }

    private void OnSecurityNoticeHandled(long noticeId) =>
        Dispatcher.UIThread.Post(() =>
        {
            _handledSecurityNotices.Add(noticeId);
            if (_securityNoticeData.Remove(noticeId))
            {
                RefreshSecurityNoticeCards();
            }
        });

    /// <summary>
    /// Fetches the notices no device has handled yet, on every (re)connect:
    /// what happened while this device was away. The server's list wins;
    /// the reminder to change the password stays.
    /// </summary>
    private async Task LoadSecurityNoticesAsync()
    {
        _handledSecurityNotices.Clear();
        var knownBefore = _securityNoticeData.Keys.ToHashSet();
        IReadOnlyList<SecurityNoticeDto> notices;
        try
        {
            notices = await _api.GetSecurityNoticesAsync();
        }
        catch (Exception exception)
        {
            ClientLog.Warning(exception, "Could not load the security notices.");
            return;
        }

        // A notice that arrived live while the list was on its way is newer
        // than all of it (IDs only grow) and stays; one known before that
        // the list lacks was handled meanwhile.
        var newest = notices.Count == 0 ? 0 : notices.Max(item => item.Id);
        var arrivedMeanwhile = _securityNoticeData.Values
            .Where(item => item.Id > newest && !knownBefore.Contains(item.Id))
            .ToArray();
        _securityNoticeData.Clear();
        foreach (var notice in notices.Concat(arrivedMeanwhile).Where(item => !_handledSecurityNotices.Contains(item.Id)))
        {
            RememberSecurityNotice(notice);
        }

        RefreshSecurityNoticeCards();
    }

    /// <summary>Keeps a notice for the cards; false when it is not shown here (own, known already, unknown kind).</summary>
    private bool RememberSecurityNotice(SecurityNoticeDto notice)
    {
        if (_detached ||
            notice.Id == 0 ||
            _securityNoticeData.ContainsKey(notice.Id) ||
            IsOwnSecurityNotice(notice, _session.SessionId, _e2ee.DeviceId) ||
            SecurityNoticeItemViewModel.For(notice, DateTimeOffset.UtcNow) is null)
        {
            return false;
        }

        _securityNoticeData[notice.Id] = notice;
        return true;
    }

    /// <summary>
    /// Only a confirmed device answers a notice (the server refuses the
    /// rest): a sign-in with nothing but the password must not close the
    /// notice about itself or remove the owner's devices.
    /// </summary>
    private bool CanActOnSecurityNotices => _e2ee.IdentityStatus == AccountIdentityStatus.Certified;

    /// <summary>
    /// Puts the cards in line with the notices and the device's state: new
    /// ones get a card, handled ones lose theirs, and a card keeps its state
    /// (a request under way) while it stays.
    /// </summary>
    private void RefreshSecurityNoticeCards()
    {
        var awaiting = CanActOnSecurityNotices
            ? _e2ee.DevicesAwaitingApproval.Select(device => device.DeviceId).ToHashSet()
            : [];
        var now = DateTimeOffset.UtcNow;
        var wanted = new List<SecurityNoticeItemViewModel>(_localSecurityCards);
        foreach (var (notice, companions) in CardsFor(_securityNoticeData.Values, awaiting))
        {
            var card = SecurityNotices.FirstOrDefault(item => item.Id == notice.Id && !item.IsLocal) ??
                       SecurityNoticeItemViewModel.For(notice, now);
            if (card is null)
            {
                continue;
            }

            card.CompanionIds = companions;
            wanted.Add(card);
        }

        foreach (var card in wanted)
        {
            card.CanAct = card.IsLocal || CanActOnSecurityNotices;
            if (card.PrimaryCommand is null)
            {
                card.PrimaryCommand = new AsyncRelayCommand(() => RunSecurityNoticeActionAsync(card, card.PrimaryAction));
                if (card.SecondaryAction is { } secondary)
                {
                    card.SecondaryCommand = new AsyncRelayCommand(() => RunSecurityNoticeActionAsync(card, secondary));
                }
            }
        }

        if (!wanted.SequenceEqual(SecurityNotices))
        {
            SecurityNotices.Clear();
            foreach (var card in wanted)
            {
                SecurityNotices.Add(card);
            }
        }

        OnPropertyChanged(nameof(HasSecurityNotices));
    }

    /// <summary>A card only this device shows, on top.</summary>
    private void AddLocalSecurityCard(SecurityNoticeItemViewModel card)
    {
        if (_localSecurityCards.Any(item => item.Kind == card.Kind))
        {
            return;
        }

        _localSecurityCards.Insert(0, card);
        RefreshSecurityNoticeCards();
    }

    private async Task RunSecurityNoticeActionAsync(SecurityNoticeItemViewModel card, SecurityNoticeAction action)
    {
        if (card.IsBusy)
        {
            return;
        }

        card.IsBusy = true;
        try
        {
            switch (action)
            {
                case SecurityNoticeAction.Handled:
                    await HandleSecurityNoticeAsync(card);
                    break;
                case SecurityNoticeAction.RemoveSignIn:
                    if (card.SubjectId is { } sessionId)
                    {
                        await RemoveFromAccountAsync(new RemoveAccountDeviceRequest(SessionId: sessionId));
                    }

                    await HandleSecurityNoticeAsync(card);
                    AddLocalSecurityCard(SecurityNoticeItemViewModel.PasswordFollowUp(DateTimeOffset.UtcNow));
                    break;
                case SecurityNoticeAction.ConfirmDevice:
                    await ConfirmNoticedDeviceAsync(card);
                    break;
                case SecurityNoticeAction.RemoveDevice:
                    if (card.SubjectId is { } deviceId)
                    {
                        await RemoveFromAccountAsync(new RemoveAccountDeviceRequest(DeviceId: deviceId));
                    }

                    await HandleSecurityNoticeAsync(card);
                    break;
                case SecurityNoticeAction.OpenPasskeys:
                    // The notice stays: it is settled once the passkey is
                    // removed (the server handles it then) or it was the owner.
                    await OpenSettingsCoreAsync(SettingsSection.Passkeys);
                    break;
                case SecurityNoticeAction.OpenTwoFactor:
                    await OpenSettingsCoreAsync(SettingsSection.TwoFactor);
                    break;
                case SecurityNoticeAction.OpenPassword:
                    await HandleSecurityNoticeAsync(card);
                    await OpenSettingsCoreAsync(SettingsSection.Password);
                    break;
                case SecurityNoticeAction.NotMeChangePassword:
                    await HandleSecurityNoticeAsync(card);
                    AddLocalSecurityCard(SecurityNoticeItemViewModel.PasswordFollowUp(DateTimeOffset.UtcNow, afterRemovedSignIn: false));
                    break;
            }
        }
        catch (Exception exception)
        {
            ShowToast(ErrorMessages.For(exception), error: true);
        }
        finally
        {
            card.IsBusy = false;
        }
    }

    /// <summary>
    /// Handled on every device, together with the notices the card answers
    /// along with itself; a card only this device shows is just dismissed.
    /// </summary>
    private async Task HandleSecurityNoticeAsync(SecurityNoticeItemViewModel card)
    {
        if (card.IsLocal)
        {
            _localSecurityCards.Remove(card);
        }
        else
        {
            foreach (var id in card.CompanionIds.Prepend(card.Id))
            {
                await _api.HandleSecurityNoticeAsync(id);
                _securityNoticeData.Remove(id);
            }
        }

        RefreshSecurityNoticeCards();
    }

    /// <summary>
    /// Removes a device or sign-in the owner does not know. One that is gone
    /// already (removed elsewhere, ended by itself) needs nothing more.
    /// </summary>
    private async Task RemoveFromAccountAsync(RemoveAccountDeviceRequest request)
    {
        try
        {
            await _api.RemoveAccountDeviceAsync(request);
        }
        catch (ApiException exception) when (exception.Code is "device_not_found" or "session_not_found")
        {
            return;
        }

        // The removed device gets no further copy from this one, and
        // nothing that goes into the vault from now on.
        _e2ee.ForgetSendKeys();
        _ = _e2ee.RefreshVaultAsync();
    }

    /// <summary>
    /// „Bestätigen“ on a new device: the comparison with it starts, as from
    /// the banner. Only a device that is confirmed itself can confirm
    /// another; one that is confirmed already or gone needs nothing more.
    /// </summary>
    private async Task ConfirmNoticedDeviceAsync(SecurityNoticeItemViewModel card)
    {
        if (card.SubjectId is not { } deviceId)
        {
            await HandleSecurityNoticeAsync(card);
            return;
        }

        if (_e2ee.IdentityStatus != AccountIdentityStatus.Certified)
        {
            ShowToast("Bestätige das neue Gerät auf einem deiner Geräte, das schon bestätigt ist.", error: true);
            return;
        }

        await _e2ee.RefreshAccountIdentityAsync();
        if (_e2ee.DevicesAwaitingApproval.All(device => device.DeviceId != deviceId))
        {
            ShowToast("Dieses Gerät ist schon bestätigt oder wurde entfernt.");
            await HandleSecurityNoticeAsync(card);
            return;
        }

        await _e2ee.StartDevicePairingAsync(deviceId);
        await HandleSecurityNoticeAsync(card);
    }
}
