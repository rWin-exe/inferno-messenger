using System.Globalization;
using Avalonia.Threading;
using Inferno.Client.Localization;
using Inferno.Client.Models;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Inferno.Client.Services;
using Inferno.Shared;

namespace Inferno.Client.ViewModels;

public partial class ShellViewModel
{
    private const double SpeakingThreshold = 0.022;
    private const int MaxVoiceReconnectAttempts = 5;
    private static readonly TimeSpan[] VoiceReconnectRetryDelays =
    [
        TimeSpan.FromSeconds(1),
        TimeSpan.FromSeconds(2),
        TimeSpan.FromSeconds(4),
        TimeSpan.FromSeconds(8)
    ];

    private bool _voiceSessionDesired;
    private Guid? _voiceDesiredChannelId;
    private bool _voiceReconnectPending;
    private bool _voiceReconnectLoopRunning;
    private int _voiceReconnectAttempt;
    private CancellationTokenSource? _voiceReconnectCts;
    private bool _voiceReconnectMuted;
    private bool _voiceReconnectDeafened;
    private Task? _voiceSuspendTask;

    /// <summary>This device holds the key of the call (the status shows in green).</summary>
    [ObservableProperty]
    public partial bool IsVoiceE2eeActive { get; set; }

    /// <summary>This device cannot take part in the encrypted call; the status says why, in red.</summary>
    [ObservableProperty]
    public partial bool HasVoiceE2eeProblem { get; set; }

    /// <summary>Starting, or waiting for the key; neither fine yet nor a problem.</summary>
    [ObservableProperty]
    public partial bool IsVoiceE2eePending { get; set; }

    /// <summary>Who in the call has no key (hears nothing, cannot be heard), with the remedy; null if nobody.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasVoiceKeyMissing))]
    public partial string? VoiceKeyMissingText { get; set; }

    public bool HasVoiceKeyMissing => !string.IsNullOrEmpty(VoiceKeyMissingText);

    /// <summary>
    /// Who is in this call of a private room without being its member by the
    /// owner's signed list, and so gets no key; null if nobody.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasVoiceNotAdmitted))]
    public partial string? VoiceNotAdmittedText { get; set; }

    public bool HasVoiceNotAdmitted => !string.IsNullOrEmpty(VoiceNotAdmittedText);

    // What the server shows the room about this device's key; on joining,
    // nobody has one yet. Reported again only once a gap lasts, so that a
    // key being replaced does not make the room flicker.
    private bool _reportedKeyMissing = true;
    private long? _keyMissingSinceTicks;
    private static readonly TimeSpan KeyGapBeforeReport = TimeSpan.FromSeconds(2);

    [ObservableProperty]
    public partial bool IsVoiceReconnecting { get; set; }

    [ObservableProperty]
    public partial string VoiceReconnectStatusText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string VoiceE2eeStatusText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string VoiceSafetyNumber { get; set; } = "—";

    public bool HasVoiceSafetyNumber =>
        !string.IsNullOrWhiteSpace(VoiceSafetyNumber) &&
        !string.Equals(VoiceSafetyNumber, "—", StringComparison.Ordinal);

    public bool CanToggleVoice =>
        IsConnected &&
        SelectedRoom is not null &&
        !IsVoiceConnecting &&
        !IsVoiceReconnecting;

    public bool ShowVoiceIdle => !IsVoiceConnected && !IsVoiceReconnecting;

    [RelayCommand(CanExecute = nameof(CanToggleVoice))]
    private async Task ToggleVoiceAsync()
    {
        if (!IsConnected || SelectedRoom is null || IsVoiceConnecting || IsVoiceReconnecting)
        {
            return;
        }

        if (IsVoiceConnected && _activeVoiceChannelId == SelectedRoom.Id)
        {
            await LeaveVoiceInternalAsync(notifyServer: true, showToastMessage: true);
            return;
        }

        var room = SelectedRoom;
        IsVoiceConnecting = true;
        NotifyVoiceCommands();

        try
        {
            if (IsVoiceConnected)
            {
                await LeaveVoiceInternalAsync(notifyServer: true, showToastMessage: false);
            }

            IsVoiceConnecting = true;
            await ConnectVoiceCoreAsync(room, reconnect: false, CancellationToken.None);
            ShowToast(AppLocalization.Format("Voice in „{0}“ verbunden.", room.Name));
        }
        catch (Exception exception)
        {
            await CleanupFailedVoiceAttemptAsync();
            _voiceSessionDesired = false;
            _voiceDesiredChannelId = null;
            _activeVoiceChannelId = null;
            _voiceConnectedAt = null;
            IsVoiceConnected = false;
            ActiveVoiceRoomName = string.Empty;
            VoiceStatusText = AppLocalization.Translate("Bereit");
            ShowToast(
                exception is VoiceServiceException
                    ? exception.Message
                    : ErrorMessages.For(exception),
                error: true);
        }
        finally
        {
            IsVoiceConnecting = false;
            UpdateVoiceSelectionState();
            NotifyVoiceCommands();
        }
    }

    private async Task ConnectVoiceCoreAsync(
        RoomItemViewModel room,
        bool reconnect,
        CancellationToken cancellationToken)
    {
        // Every call is encrypted: a device without a confirmed key would
        // get none and only sit in silence (and, as the one with the lowest
        // id, could even leave everyone else without a key).
        if (!_e2ee.IsReady || _e2ee.IdentityStatus != AccountIdentityStatus.Certified)
        {
            throw new VoiceServiceException(VoiceE2eeManager.NoDeviceKeyText);
        }

        var settings = _settingsStore.Current;
        var ticket = await _realtime.JoinVoiceAsync(room.Id, cancellationToken);
        _reportedKeyMissing = true;
        _keyMissingSinceTicks = null;
        var fallbackHost = _session.ServerUri?.Host ?? "localhost";
        // Before the first key exchange, not after it: the encryption only
        // shares the key with members this window shows in the room.
        ReportVisibleVoiceMembers(room.Id);
        await _voice.StartAsync(
            ticket,
            fallbackHost,
            settings,
            room.IsPrivate,
            cancellationToken,
            startMuted: reconnect && _voiceReconnectMuted,
            startDeafened: reconnect && _voiceReconnectDeafened);

        _activeVoiceChannelId = room.Id;
        ReportVisibleVoiceMembers();
        _voiceDesiredChannelId = room.Id;
        _voiceSessionDesired = true;
        _voiceConnectedAt = DateTimeOffset.UtcNow;
        ActiveVoiceRoomName = room.Name;
        IsVoiceConnected = true;
        IsVoiceConnecting = false;
        IsVoiceReconnecting = false;
        _voiceReconnectPending = false;
        _voiceReconnectAttempt = 0;
        _voiceSuspendTask = null;
        VoiceReconnectStatusText = string.Empty;

        IsMuted = reconnect && _voiceReconnectMuted;
        IsDeafened = reconnect && _voiceReconnectDeafened;
        VoiceStatusText = VoiceStatusLabel(IsDeafened, IsMuted);
        _voice.SetMuted(IsMuted);
        _voice.SetDeafened(IsDeafened);

        try
        {
            await _realtime.UpdateVoiceStateAsync(IsMuted, IsDeafened, _reportedKeyMissing, cancellationToken);
        }
        catch (Exception)
        {
        }

        UpdateVoiceSelectionState();
        UpdateInputModeLabels();
        UpdateGlobalPushToTalk();
        NotifyVoiceCommands();
    }

    private async Task CleanupFailedVoiceAttemptAsync()
    {
        try
        {
            await _realtime.LeaveVoiceAsync();
        }
        catch (Exception)
        {
        }

        try
        {
            await _voice.StopAsync();
        }
        catch (Exception)
        {
        }

        _activeVoiceChannelId = null;
        _voiceConnectedAt = null;
        IsVoiceConnected = false;
        ResetVoiceE2eeState();
        InputLevel = 0;
        UpdateSpeakingStates(new Dictionary<Guid, float>());
        UpdateVoiceSelectionState();
        NotifyVoiceCommands();
    }

    private async Task LeaveVoiceInternalAsync(bool notifyServer, bool showToastMessage)
    {
        _voiceSessionDesired = false;
        _voiceDesiredChannelId = null;
        CancelVoiceReconnectState();

        // A screen share belongs to the call: without its key no image can
        // be sealed any more.
        if (IsScreenSharing)
        {
            await StopScreenShareAsync(stopServer: true, showToast: showToastMessage);
        }

        IsVoiceConnected = false;
        _activeVoiceChannelId = null;
        _voiceConnectedAt = null;
        ActiveVoiceRoomName = string.Empty;
        IsInSelectedVoiceRoom = false;
        VoiceStatusText = AppLocalization.Translate("Bereit");
        VoiceDuration = "00:00";
        ResetVoiceE2eeState();
        InputLevel = 0;
        IsMuted = false;
        IsDeafened = false;
        IsPttHeld = false;
        _voice.SetPushToTalk(false);
        UpdateSpeakingStates(new Dictionary<Guid, float>());
        UpdateVoiceSelectionState();
        UpdateGlobalPushToTalk();

        try
        {
            await _voice.StopAsync();
        }
        catch (Exception)
        {
        }

        if (notifyServer)
        {
            try
            {
                await _realtime.LeaveVoiceAsync();
            }
            catch (Exception)
            {
            }
        }

        if (showToastMessage)
        {
            ShowToast("Voice getrennt.");
        }
    }

    /// <summary>
    /// The same account joined voice on another device, which replaced this
    /// device's session. Leaving quietly instead of reconnecting: both devices
    /// used to take the session from each other in turn, forever.
    /// </summary>
    private void OnVoiceSessionReplaced(Inferno.Shared.Contracts.VoiceSessionReplacedDto replaced)
    {
        Dispatcher.UIThread.Post(async () =>
        {
            if (_detached ||
                (!_voiceSessionDesired && !IsVoiceConnected && !IsVoiceConnecting && !IsVoiceReconnecting))
            {
                return;
            }

            await LeaveVoiceInternalAsync(notifyServer: false, showToastMessage: false);
            ShowToast("Voice läuft jetzt auf deinem anderen Gerät.");
        });
    }

    private async Task HandleVoiceLossAsync(string reason)
    {
        _voiceDesiredChannelId ??= _activeVoiceChannelId;
        if (!_voiceSessionDesired ||
            _voiceDesiredChannelId is null ||
            _voiceReconnectPending ||
            _voiceReconnectLoopRunning)
        {
            return;
        }

        _voiceReconnectPending = true;
        _voiceReconnectMuted = IsMuted;
        _voiceReconnectDeafened = IsDeafened;
        _voiceSuspendTask = SuspendVoiceForReconnectAsync(reason);
        await _voiceSuspendTask;

        if (_realtime.IsConnected)
        {
            await RunVoiceReconnectLoopAsync();
        }
    }

    private async Task SuspendVoiceForReconnectAsync(string reason)
    {
        IsVoiceConnected = false;
        _activeVoiceChannelId = null;
        _voiceConnectedAt = null;
        IsVoiceConnecting = true;
        IsVoiceReconnecting = true;
        VoiceStatusText = AppLocalization.Translate("Wiederverbinden …");
        VoiceReconnectStatusText = AppLocalization.Format(
            "{0} Voice wird wiederhergestellt …", reason);
        VoiceDuration = "00:00";
        InputLevel = 0;
        IsPttHeld = false;
        _voice.SetPushToTalk(false);
        ResetVoiceE2eeState();
        UpdateSpeakingStates(new Dictionary<Guid, float>());
        UpdateVoiceSelectionState();
        UpdateGlobalPushToTalk();
        NotifyVoiceCommands();

        try
        {
            await _voice.StopAsync();
        }
        catch (Exception)
        {
        }
    }

    private async Task RunVoiceReconnectLoopAsync()
    {
        if (!_voiceReconnectPending || _voiceReconnectLoopRunning || !_realtime.IsConnected)
        {
            return;
        }

        _voiceReconnectLoopRunning = true;
        var reconnectCts = new CancellationTokenSource();
        _voiceReconnectCts = reconnectCts;
        Exception? lastError = null;

        try
        {
            for (var attempt = 1; attempt <= MaxVoiceReconnectAttempts; attempt++)
            {
                if (!_voiceReconnectPending || reconnectCts.IsCancellationRequested)
                {
                    return;
                }

                if (!_realtime.IsConnected)
                {
                    VoiceReconnectStatusText = AppLocalization.Translate("Warte auf die Serververbindung …");
                    return;
                }

                _voiceReconnectAttempt = attempt;
                var room = FindVoiceRoom(_voiceDesiredChannelId);
                if (room is null)
                {
                    VoiceReconnectStatusText = AppLocalization.Translate("Lade Raumdaten …");
                    try
                    {
                        await LoadRoomsAsync();
                    }
                    catch (Exception)
                    {
                    }

                    room = FindVoiceRoom(_voiceDesiredChannelId);
                }

                if (room is null)
                {
                    await FailVoiceReconnectAsync(null, AppLocalization.Translate("Der Voice-Raum ist nicht mehr verfügbar."));
                    return;
                }

                VoiceReconnectStatusText =
                    AppLocalization.Format("Verbindung zu „{0}“ wird wiederhergestellt … ", room.Name) +
                    AppLocalization.Format("(Versuch {0}/{1})", attempt, MaxVoiceReconnectAttempts);

                if (attempt > 1)
                {
                    var delay = VoiceReconnectRetryDelays[
                        Math.Min(attempt - 2, VoiceReconnectRetryDelays.Length - 1)];
                    try
                    {
                        await Task.Delay(delay, reconnectCts.Token);
                    }
                    catch (OperationCanceledException)
                    {
                        return;
                    }
                }

                try
                {
                    await ConnectVoiceCoreAsync(room, reconnect: true, reconnectCts.Token);
                    ShowToast("Voice-Verbindung wiederhergestellt.");
                    return;
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (Exception exception)
                {
                    lastError = exception;
                    await CleanupFailedVoiceAttemptAsync();
                    if (IsPermanentVoiceReconnectError(exception))
                    {
                        await FailVoiceReconnectAsync(exception);
                        return;
                    }
                }
            }

            await FailVoiceReconnectAsync(lastError);
        }
        finally
        {
            _voiceReconnectLoopRunning = false;
            if (ReferenceEquals(_voiceReconnectCts, reconnectCts))
            {
                _voiceReconnectCts = null;
            }

            reconnectCts.Dispose();
        }
    }

    private RoomItemViewModel? FindVoiceRoom(Guid? roomId) =>
        roomId is { } id ? _roomMap.GetValueOrDefault(id) : null;

    private static bool IsPermanentVoiceReconnectError(Exception exception) =>
        exception is ApiException api &&
        api.Code is "muted" or "banned" or "forbidden" or "channel_not_found" or "unauthorized";

    private async Task FailVoiceReconnectAsync(Exception? exception, string? message = null)
    {
        var detail = message ??
                     (exception is null ? "Unbekannter Fehler." : ErrorMessages.For(exception));
        CancelVoiceReconnectState();
        _voiceSessionDesired = false;
        _voiceDesiredChannelId = null;
        IsVoiceConnected = false;
        IsVoiceConnecting = false;
        ActiveVoiceRoomName = string.Empty;
        VoiceStatusText = AppLocalization.Translate("Bereit");
        VoiceDuration = "00:00";
        ResetVoiceE2eeState();
        IsMuted = false;
        IsDeafened = false;
        IsPttHeld = false;
        InputLevel = 0;
        _voice.SetPushToTalk(false);
        UpdateSpeakingStates(new Dictionary<Guid, float>());
        UpdateVoiceSelectionState();
        UpdateGlobalPushToTalk();
        NotifyVoiceCommands();

        try
        {
            await _realtime.LeaveVoiceAsync();
        }
        catch (Exception)
        {
        }

        try
        {
            await _voice.StopAsync();
        }
        catch (Exception)
        {
        }

        ShowToast(AppLocalization.Format("Voice-Wiederverbindung fehlgeschlagen: {0}", detail), error: true);
    }

    private void CancelVoiceReconnectState()
    {
        _voiceReconnectPending = false;
        _voiceReconnectAttempt = 0;
        _voiceReconnectCts?.Cancel();
        _voiceReconnectCts = null;
        _voiceSuspendTask = null;
        IsVoiceReconnecting = false;
        VoiceReconnectStatusText = string.Empty;
    }

    [RelayCommand]
    private async Task CopyVoiceSafetyNumberAsync()
    {
        if (!HasVoiceSafetyNumber)
        {
            return;
        }

        if (await _clipboard.SetTextAsync(VoiceSafetyNumber))
        {
            ShowToast("Voice-Sicherheitsnummer kopiert.");
        }
    }

    [RelayCommand]
    private async Task CancelVoiceReconnectAsync()
    {
        if (!IsVoiceReconnecting)
        {
            return;
        }

        CancelVoiceReconnectState();
        _voiceSessionDesired = false;
        _voiceDesiredChannelId = null;
        IsVoiceConnected = false;
        IsVoiceConnecting = false;
        ActiveVoiceRoomName = string.Empty;
        VoiceStatusText = AppLocalization.Translate("Bereit");
        VoiceDuration = "00:00";
        ResetVoiceE2eeState();
        IsMuted = false;
        IsDeafened = false;
        IsPttHeld = false;
        InputLevel = 0;
        _voice.SetPushToTalk(false);
        UpdateSpeakingStates(new Dictionary<Guid, float>());
        UpdateVoiceSelectionState();
        UpdateGlobalPushToTalk();
        NotifyVoiceCommands();

        try
        {
            await _realtime.LeaveVoiceAsync();
        }
        catch (Exception)
        {
        }

        try
        {
            await _voice.StopAsync();
        }
        catch (Exception)
        {
        }

        ShowToast("Voice-Wiederverbindung abgebrochen.");
    }

    /// <summary>
    /// A headset pulled out or switched off during a call: the voice service
    /// opened a device again (or keeps trying). Before, the call stayed
    /// connected but silent until the user rejoined.
    /// </summary>
    private void OnAudioDeviceChanged(IReadOnlyList<AudioDeviceNotice> notices)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (!IsVoiceConnected)
            {
                return;
            }

            ShowToast(
                string.Join(" · ", notices.Select(DescribeAudioDeviceNotice)),
                error: notices.Any(notice => !notice.Available));
        });
    }

    internal static string DescribeAudioDeviceNotice(AudioDeviceNotice notice)
    {
        var name = notice.DeviceName ?? AppLocalization.Translate("Systemstandard");
        return (notice.Device, notice.Available) switch
        {
            (AudioDeviceKind.Capture, true) => AppLocalization.Format("Mikrofon neu geöffnet: {0}", name),
            (AudioDeviceKind.Capture, false) => AppLocalization.Translate("Mikrofon nicht verfügbar. Inferno versucht es weiter."),
            (_, true) => AppLocalization.Format("Audioausgabe neu geöffnet: {0}", name),
            _ => AppLocalization.Translate("Audioausgabe nicht verfügbar. Inferno versucht es weiter.")
        };
    }

    private void OnVoiceConnectionLost(string reason)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (!_voiceSessionDesired || !IsVoiceConnected || _voiceReconnectPending)
            {
                return;
            }

            _ = HandleVoiceLossAsync(reason);
        });
    }

    [RelayCommand]
    private async Task ToggleMuteAsync()
    {
        if (!IsVoiceConnected)
        {
            return;
        }

        var muted = !IsMuted;
        IsMuted = muted;
        if (!muted && IsDeafened)
        {
            IsDeafened = false;
            _voice.SetDeafened(false);
        }

        _voice.SetMuted(muted);
        UpdateSpeakingStates(_voice.GetRemoteLevels());
        await PushVoiceStateAsync();
    }

    [RelayCommand]
    private async Task ToggleDeafenAsync()
    {
        if (!IsVoiceConnected)
        {
            return;
        }

        var deafened = !IsDeafened;
        IsDeafened = deafened;
        if (deafened)
        {
            IsMuted = true;
        }

        _voice.SetMuted(IsMuted);
        _voice.SetDeafened(deafened);
        UpdateSpeakingStates(_voice.GetRemoteLevels());
        await PushVoiceStateAsync();
    }

    [RelayCommand]
    private async Task DisconnectVoiceAsync()
    {
        if (IsVoiceReconnecting)
        {
            await CancelVoiceReconnectAsync();
            return;
        }

        if (!IsVoiceConnected && !IsVoiceConnecting)
        {
            return;
        }

        await LeaveVoiceInternalAsync(notifyServer: true, showToastMessage: true);
    }

    private async Task ToggleRoomVoiceAsync(RoomItemViewModel room)
    {
        if (!IsConnected)
        {
            return;
        }

        if (SelectedRoom?.Id != room.Id)
        {
            OpenRoom(room);
        }

        if (IsVoiceConnected && _activeVoiceChannelId == room.Id)
        {
            await LeaveVoiceInternalAsync(notifyServer: true, showToastMessage: true);
            return;
        }

        await ToggleVoiceAsync();
    }

    private async Task ManageRoomAsync(RoomItemViewModel room)
    {
        if (!room.CanManage)
        {
            return;
        }

        if (SelectedRoom?.Id != room.Id)
        {
            OpenRoom(room);
        }

        await OpenManageRoomAsync();
    }

    private async Task PushVoiceStateAsync()
    {
        try
        {
            await _realtime.UpdateVoiceStateAsync(IsMuted, IsDeafened, _reportedKeyMissing);
        }
        catch (Exception exception)
        {
            ShowToast(ErrorMessages.For(exception), error: true);
            _ = ReportVoiceStateAgainAsync();
        }
    }

    private bool _voiceStateReportPending;

    /// <summary>
    /// Tells the server the mute and deafen state of this device again, a
    /// few times with growing pauses, until it has it. Others see what the
    /// server shows; without this a refused push left them (and, through the
    /// presence echo, this device's own buttons) with the wrong state.
    /// </summary>
    private async Task ReportVoiceStateAgainAsync()
    {
        if (_voiceStateReportPending)
        {
            return;
        }

        _voiceStateReportPending = true;
        try
        {
            for (var attempt = 0; attempt < 5; attempt++)
            {
                await Task.Delay(TimeSpan.FromSeconds(2 + (attempt * 2)));
                if (!IsVoiceConnected || _detached)
                {
                    return;
                }

                try
                {
                    await _realtime.UpdateVoiceStateAsync(IsMuted, IsDeafened, _reportedKeyMissing);
                    return;
                }
                catch (Exception exception)
                {
                    ClientLog.Warning(exception, "Could not report the voice state to the server; trying again.");
                }
            }
        }
        finally
        {
            _voiceStateReportPending = false;
        }
    }

    // The push-to-talk key is seen twice: by the window while it has the
    // focus, and by the global hook wherever the focus is. Each used to write
    // the microphone gate on its own, so the window losing the focus (a click
    // into the game while talking) cut the transmission although the key was
    // still down, until it was released and pressed again.
    private volatile bool _windowPttHeld;
    private volatile bool _globalPttHeld;

    /// <summary>The key as the window sees it (also released when the window loses the focus).</summary>
    public void SetPushToTalkHeld(bool held)
    {
        _windowPttHeld = held;
        if (!IsVoiceConnected)
        {
            return;
        }

        var effective = held || _globalPttHeld;
        IsPttHeld = effective;
        _voice.SetPushToTalk(effective);
    }

    private void OnVoiceStateChanged()
    {
        Dispatcher.UIThread.Post(() =>
        {
            UpdateVoiceSelectionState();
            UpdateInputModeLabels();
        });
    }

    private void UpdateVoiceSelectionState()
    {
        IsInSelectedVoiceRoom = IsVoiceConnected &&
                                 SelectedRoom is not null &&
                                 _activeVoiceChannelId == SelectedRoom.Id;

        VoiceButtonText = IsVoiceReconnecting
            ? "Wiederverbinden …"
            : IsVoiceConnecting
                ? "Verbinde …"
                : IsInSelectedVoiceRoom
                    ? "Voice verlassen"
                    : "Voice beitreten";

        OnPropertyChanged(nameof(ShowVoiceIdle));
        OnPropertyChanged(nameof(VoiceSubtitle));
        NotifyVoiceCommands();
    }

    private void UpdateVoiceTimer()
    {
        InputLevel = _voice.InputLevel;
        if (_voiceConnectedAt is { } connectedAt)
        {
            var duration = DateTimeOffset.UtcNow - connectedAt;
            VoiceDuration = duration.TotalHours >= 1
                ? duration.ToString(@"h\:mm\:ss", CultureInfo.InvariantCulture)
                : duration.ToString(@"mm\:ss", CultureInfo.InvariantCulture);
        }

        UpdateSpeakingStates(_voice.GetRemoteLevels());
        UpdateVoiceMetrics();
        HasVoiceE2eeProblem = _voice.E2eeHasProblem;
        IsVoiceE2eeActive = _voice.IsE2eeReady && !HasVoiceE2eeProblem;
        IsVoiceE2eePending = !IsVoiceE2eeActive && !HasVoiceE2eeProblem;
        VoiceE2eeStatusText = _voice.E2eeStatusText;
        VoiceSafetyNumber = _voice.SafetyNumber ?? "—";
        if (IsVoiceConnected)
        {
            ReportKeyStateIfChanged();
            UpdateVoiceAdmission();
            VoiceKeyMissingText = MembersWithoutKeyText();
            VoiceNotAdmittedText = NotAdmittedToCallText();
        }
        VoiceStatusText = VoiceStatusLabel(IsDeafened, IsMuted, IsPttHeld);
    }

    private void UpdateSpeakingStates(IReadOnlyDictionary<Guid, float> remoteLevels)
    {
        var ownId = _session.User?.Id;
        foreach (var member in _memberMap.Values)
        {
            if (member.Id == ownId)
            {
                member.IsSpeaking = IsVoiceConnected &&
                                    !IsMuted &&
                                    !IsDeafened &&
                                    InputLevel > 0.08;
                continue;
            }

            member.IsSpeaking = remoteLevels.TryGetValue(member.Id, out var level) &&
                                level > SpeakingThreshold;
        }
    }

    private void UpdateInputModeLabels()
    {
        var settings = _settingsStore.Current;
        var isPtt = string.Equals(settings.VoiceMode, AppSettings.VoiceModePtt, StringComparison.Ordinal);
        InputModeLabel = AppLocalization.Translate(isPtt ? "Push-to-Talk" : "Voice-Aktivierung");
        PttHint = isPtt
            ? AppLocalization.Format("Halte {0} zum Sprechen", PrettyKey(settings.PushToTalkKey))
            : AppLocalization.Translate("Mikrofon öffnet automatisch bei Sprache");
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
        _ => key.Replace("D", string.Empty, StringComparison.Ordinal)
    };

    partial void OnIsVoiceConnectingChanged(bool value)
    {
        UpdateVoiceSelectionState();
        NotifyVoiceCommands();
    }

    partial void OnIsVoiceConnectedChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowVoiceIdle));
        UpdateVoiceSelectionState();
        NotifyVoiceCommands();
    }

    partial void OnIsVoiceReconnectingChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowVoiceIdle));
        UpdateVoiceSelectionState();
        NotifyVoiceCommands();
    }

    private void NotifyVoiceCommands()
    {
        OnPropertyChanged(nameof(CanToggleVoice));
        OnPropertyChanged(nameof(ShowVoiceIdle));
        OnPropertyChanged(nameof(VoiceButtonText));
        OnPropertyChanged(nameof(VoiceSubtitle));
        ToggleVoiceCommand.NotifyCanExecuteChanged();
    }

    partial void OnVoiceSafetyNumberChanged(string value) =>
        OnPropertyChanged(nameof(HasVoiceSafetyNumber));

    partial void OnActiveVoiceRoomNameChanged(string value) => OnPropertyChanged(nameof(VoiceSubtitle));

    private static string VoiceStatusLabel(bool deafened, bool muted, bool pushToTalkHeld = false) =>
        AppLocalization.Translate(
            deafened
                ? "Taub"
                : muted
                    ? "Stumm"
                    : pushToTalkHeld
                        ? "Senden …"
                        : "Verbunden");

    private void ResetVoiceE2eeState()
    {
        IsVoiceE2eeActive = false;
        HasVoiceE2eeProblem = false;
        IsVoiceE2eePending = false;
        VoiceE2eeStatusText = string.Empty;
        VoiceKeyMissingText = null;
        VoiceNotAdmittedText = null;
        VoiceSafetyNumber = "—";
        _keyMissingSinceTicks = null;
        UpdateVoiceAdmission();
    }

    /// <summary>
    /// Marks who is in this device's call of a private room without being its
    /// member by the owner's signed list (see
    /// <see cref="VoiceE2eeManager.IsNotAdmitted"/>); nobody outside a call.
    /// </summary>
    private void UpdateVoiceAdmission()
    {
        var channelId = IsVoiceConnected ? _activeVoiceChannelId : null;
        foreach (var member in _memberMap.Values)
        {
            member.AwaitsAdmission = channelId is { } id &&
                                     member.VoiceChannelId == id &&
                                     _voice.IsNotAdmitted(id, member.Id);
        }
    }

    /// <summary>
    /// The others in this call whom the private room's list does not make
    /// members: they get no key, by design, so rejoining would not help them
    /// (this device's own case is the encryption status).
    /// </summary>
    private string? NotAdmittedToCallText()
    {
        var ownId = _session.User?.Id;
        var names = _memberMap.Values
            .Where(member => member.Id != ownId && member.AwaitsAdmission)
            .Select(member => member.DisplayName)
            .Order(StringComparer.CurrentCultureIgnoreCase)
            .ToArray();
        return names.Length == 0
            ? null
            : AppLocalization.Format(
                "Der Schlüssel des Gesprächs geht nicht an {0}: nicht mit dem Raumcode beigetreten und nicht vom Besitzer aufgenommen.",
                string.Join(", ", names));
    }

    /// <summary>
    /// Tells the room whether this device holds the key of the call. A key
    /// that is back is reported at once, a missing one once the gap has
    /// lasted <see cref="KeyGapBeforeReport"/>.
    /// </summary>
    private void ReportKeyStateIfChanged()
    {
        var now = Environment.TickCount64;
        if (_voice.IsE2eeReady)
        {
            _keyMissingSinceTicks = null;
        }
        else
        {
            _keyMissingSinceTicks ??= now;
        }

        var missing = _keyMissingSinceTicks is { } since && now - since >= (long)KeyGapBeforeReport.TotalMilliseconds;
        if (missing == _reportedKeyMissing)
        {
            return;
        }

        _reportedKeyMissing = missing;
        _ = PushKeyStateAsync();
    }

    private async Task PushKeyStateAsync()
    {
        try
        {
            await _realtime.UpdateVoiceStateAsync(IsMuted, IsDeafened, _reportedKeyMissing);
        }
        catch (Exception exception)
        {
            ClientLog.Warning(exception, "Could not tell the room about this device's voice key; trying again.");
            _ = ReportVoiceStateAgainAsync();
        }
    }

    /// <summary>
    /// The members of this call who have had no key for longer than a key
    /// exchange takes: they hear nothing and nobody hears them. Everyone in
    /// the room sees their names, so nobody goes silent unnoticed. Whom a
    /// private room's list does not make a member is named apart
    /// (<see cref="NotAdmittedToCallText"/>): rejoining is no remedy there.
    /// </summary>
    private string? MembersWithoutKeyText()
    {
        if (_activeVoiceChannelId is not { } channelId)
        {
            return null;
        }

        var now = DateTimeOffset.UtcNow;
        var ownId = _session.User?.Id;
        var names = _memberMap.Values
            .Where(member => member.Id != ownId &&
                             member.VoiceChannelId == channelId &&
                             !member.AwaitsAdmission &&
                             member.VoiceKeyMissingSince is { } since &&
                             now - since >= VoiceE2eeManager.KeyWaitGrace)
            .Select(member => member.DisplayName)
            .Order(StringComparer.CurrentCultureIgnoreCase)
            .ToArray();
        return names.Length switch
        {
            0 => null,
            1 => AppLocalization.Format(
                "{0} hat keinen Schlüssel: hört nichts und ist nicht zu hören. Abhilfe: {0} verlässt Voice und tritt neu bei.",
                names[0]),
            _ => AppLocalization.Format(
                "{0} haben keinen Schlüssel: hören nichts und sind nicht zu hören. Abhilfe: Voice verlassen und neu beitreten.",
                string.Join(", ", names))
        };
    }
}
