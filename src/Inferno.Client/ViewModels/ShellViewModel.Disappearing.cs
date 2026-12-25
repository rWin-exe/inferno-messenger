using System.Collections.ObjectModel;
using System.Windows.Input;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Inferno.Client.Localization;
using Inferno.Client.Models;
using Inferno.Client.Services;
using Inferno.Shared;
using Inferno.Shared.Contracts;

namespace Inferno.Client.ViewModels;

/// <summary>One timer in the menu of disappearing messages.</summary>
public sealed partial class DisappearingChoiceViewModel(int seconds, string label, ICommand select) : ObservableObject
{
    public int Seconds { get; } = seconds;
    public string Label { get; } = label;
    public ICommand SelectCommand { get; } = select;

    [ObservableProperty]
    public partial bool IsSelected { get; set; }
}

/// <summary>
/// Disappearing messages in the shell: the timer of the open whisper or
/// private room (checked against the signature of whoever set it), changing
/// it, every change of it as a line in the history, and taking messages off
/// the screen when their time is up.
/// </summary>
public partial class ShellViewModel
{
    private static readonly TimeSpan ExpirySweepInterval = TimeSpan.FromSeconds(2);

    /// <summary>How often the receive keys are looked after (<see cref="E2eeService.MaintainReceiveKeysAsync"/>); the first run is a minute after the start.</summary>
    private static readonly TimeSpan ReceiveKeyMaintenanceInterval = TimeSpan.FromHours(6);

    private DateTimeOffset _nextExpirySweepAt;
    private DateTimeOffset _nextReceiveKeyMaintenanceAt = DateTimeOffset.UtcNow.AddMinutes(1);
    private DateTimeOffset _nextEphemeralKeySweepAt;
    private int _timerGeneration;

    private readonly HistoryTimeline _timeline = new();

    /// <summary>The conversation whose timer changes the history shows; null for a public room.</summary>
    private (Guid Id, bool IsWhisper)? _timerLinesFor;
    private CancellationTokenSource? _timerLinesCts;

    /// <summary>The timer of the open conversation in seconds; 0 when off.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasConversationTimer), nameof(ConversationTimerLabel), nameof(ConversationTimerShortLabel))]
    public partial int ConversationTimerSeconds { get; set; }

    /// <summary>False when the timer the server reports carries no valid signature of the member it names.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowConversationTimerWarning))]
    public partial bool ConversationTimerVerified { get; set; } = true;

    public bool HasConversationTimer => ConversationTimerSeconds > 0;

    public string ConversationTimerLabel => HasConversationTimer
        ? AppLocalization.Format("Verschwindet nach {0}", DisappearingLabel(ConversationTimerSeconds))
        : string.Empty;

    /// <summary>The timer alone, for the narrow chip in the header ("5 Minuten").</summary>
    public string ConversationTimerShortLabel => HasConversationTimer ? DisappearingLabel(ConversationTimerSeconds) : string.Empty;

    public bool ShowConversationTimerWarning => !ConversationTimerVerified;

    /// <summary>
    /// What the history of the open conversation shows: its messages
    /// (<see cref="Messages"/>, which stays the record of them) and, between
    /// them, every change of the timer as a line
    /// (<see cref="TimerChangeViewModel"/>). Read-only; it follows
    /// <see cref="Messages"/> on its own.
    /// </summary>
    public ReadOnlyObservableCollection<object> HistoryItems => _timeline.Items;

    partial void OnMessagesChanged(ObservableCollection<MessageViewModel> value) => _timeline.Messages = value;

    partial void OnHasMoreMessagesChanged(bool value) => _timeline.HasOlder = value;

    partial void OnHasNewerMessagesChanged(bool value) => _timeline.HasNewer = value;

    /// <summary>A whisper, or a private room this account owns.</summary>
    public bool CanChangeConversationTimer =>
        IsWhisperActive || (SelectedRoom is { IsPrivate: true } room && room.OwnerId is { } owner && owner == _session.User?.Id);

    public bool ShowTimerOwnerHint => IsConversationEncrypted && !CanChangeConversationTimer;

    public IReadOnlyList<DisappearingChoiceViewModel> DisappearingChoices => field ??=
        [.. InfernoDisappearing.Choices.Select(seconds => new DisappearingChoiceViewModel(
            seconds,
            seconds == InfernoDisappearing.Off ? AppLocalization.Translate("Aus") : DisappearingLabel(seconds),
            new AsyncRelayCommand(() => SetConversationTimerAsync(seconds))))];

    /// <summary>"5 Minuten", "1 Stunde", "1 Tag", "1 Woche", "4 Wochen".</summary>
    public static string DisappearingLabel(int seconds) => seconds switch
    {
        >= 7 * 24 * 3600 when seconds % (7 * 24 * 3600) == 0 => Plural(seconds / (7 * 24 * 3600), "1 Woche", "{0} Wochen"),
        >= 24 * 3600 when seconds % (24 * 3600) == 0 => Plural(seconds / (24 * 3600), "1 Tag", "{0} Tage"),
        >= 3600 when seconds % 3600 == 0 => Plural(seconds / 3600, "1 Stunde", "{0} Stunden"),
        _ => Plural(Math.Max(1, seconds / 60), "1 Minute", "{0} Minuten")
    };

    private static string Plural(int count, string one, string many) =>
        count == 1 ? AppLocalization.Translate(one) : AppLocalization.Format(many, count);

    /// <summary>What the server reports for a room or whisper: the app signs what it sends with it.</summary>
    private void RememberTimer(Guid conversationId, DisappearingTimerDto? timer) =>
        _e2ee.SetConversationTimer(conversationId, timer?.Seconds ?? InfernoDisappearing.Off);

    /// <summary>
    /// Shows the timer of the conversation that was just opened and checks
    /// its signature. The lines of the conversation shown before go; this
    /// one's come when its history loads (<see cref="LoadTimerLinesAsync"/>).
    /// </summary>
    private void ShowConversationTimer()
    {
        var generation = ++_timerGeneration;
        OnPropertyChanged(nameof(CanChangeConversationTimer));
        OnPropertyChanged(nameof(ShowTimerOwnerHint));
        var (conversationId, isWhisper, timer) = OpenConversationTimer();
        ShowTimerLinesOf(conversationId is { } shown ? (shown, isWhisper) : null);
        ConversationTimerSeconds = timer?.Seconds ?? InfernoDisappearing.Off;
        ConversationTimerVerified = true;
        MarkSelectedChoice();
        if (conversationId is not { } id || timer is null)
        {
            return;
        }

        _ = CheckOpenTimerAsync(id, isWhisper, timer, generation);
    }

    private (Guid? ConversationId, bool IsWhisper, DisappearingTimerDto? Timer) OpenConversationTimer() =>
        IsWhisperActive && SelectedWhisper is { } whisper
            ? (whisper.Id, true, whisper.Timer)
            : SelectedRoom is { IsPrivate: true } room
                ? (room.Id, false, room.Timer)
                : (null, false, null);

    private async Task CheckOpenTimerAsync(Guid conversationId, bool isWhisper, DisappearingTimerDto timer, int generation)
    {
        var state = await _e2ee.CheckTimerAsync(conversationId, isWhisper, timer);
        if (generation != _timerGeneration)
        {
            return;
        }

        ConversationTimerVerified = state.Verified;
    }

    /// <summary>
    /// The line in the history for a change of the timer: who set it to what
    /// („Anna hat selbstlöschende Nachrichten auf 1 Tag gestellt.“, „Du hast
    /// selbstlöschende Nachrichten ausgeschaltet.“), and a warning when its
    /// signature did not verify.
    /// </summary>
    /// <param name="setterName">The setter's name; empty when unknown.</param>
    internal static TimerChangeViewModel TimerLine(DisappearingTimerDto change, bool isOwn, string setterName, bool verified)
    {
        var name = string.IsNullOrWhiteSpace(setterName) ? AppLocalization.Translate("Jemand") : setterName;
        var text = (isOwn, change.Seconds > 0) switch
        {
            (true, true) => AppLocalization.Format("Du hast selbstlöschende Nachrichten auf {0} gestellt.", DisappearingLabel(change.Seconds)),
            (true, false) => AppLocalization.Translate("Du hast selbstlöschende Nachrichten ausgeschaltet."),
            (false, true) => AppLocalization.Format("{0} hat selbstlöschende Nachrichten auf {1} gestellt.", name, DisappearingLabel(change.Seconds)),
            (false, false) => AppLocalization.Format("{0} hat selbstlöschende Nachrichten ausgeschaltet.", name)
        };
        var warning = verified
            ? null
            : isOwn
                ? AppLocalization.Translate("Diese Änderung trägt keine gültige Signatur deines Kontos.")
                : AppLocalization.Format("Diese Änderung trägt keine gültige Signatur von {0}.", name);
        return new TimerChangeViewModel(change.SetByUserId, setterName, change.Seconds, change.SetAt, text, warning);
    }

    /// <summary>
    /// The history shows the lines of <paramref name="conversation"/> from
    /// now on: those of another conversation go at once, and a load for it
    /// still on its way is dropped.
    /// </summary>
    private void ShowTimerLinesOf((Guid Id, bool IsWhisper)? conversation)
    {
        if (_timerLinesFor == conversation)
        {
            return;
        }

        _timerLinesFor = conversation;
        _timerLinesCts?.Cancel();
        _timerLinesCts?.Dispose();
        _timerLinesCts = null;
        _timeline.ClearLines();
    }

    /// <summary>
    /// Fetches the changes of the open conversation's timer for its history:
    /// once whenever its history loads (on opening it, and again after a
    /// reconnect that may have missed some), in one request, each checked
    /// like the header's timer (<see cref="E2eeService.CheckTimerChangesAsync"/>).
    /// What arrives meanwhile live stays; a change is shown once. Lines are
    /// not messages: they are neither counted, found nor announced.
    /// </summary>
    private async Task LoadTimerLinesAsync(Guid conversationId, bool isWhisper)
    {
        if (_timerLinesFor != (conversationId, isWhisper))
        {
            return;
        }

        _timerLinesCts?.Cancel();
        _timerLinesCts?.Dispose();
        var cts = new CancellationTokenSource();
        _timerLinesCts = cts;
        try
        {
            var changes = isWhisper
                ? await _api.GetWhisperTimerChangesAsync(conversationId, cts.Token)
                : await _api.GetChannelTimerChangesAsync(conversationId, cts.Token);

            // The newest, as many as the history keeps, whatever the server sends.
            var shown = changes
                .Where(change => change?.Timer is not null)
                .OrderBy(change => change.Timer.SetAt)
                .TakeLast(InfernoDisappearing.TimerHistoryLimit)
                .ToArray();
            var verified = await _e2ee.CheckTimerChangesAsync(
                conversationId,
                isWhisper,
                [.. shown.Select(change => change.Timer)],
                cts.Token);
            if (cts.IsCancellationRequested || _timerLinesFor != (conversationId, isWhisper))
            {
                return;
            }

            var me = _session.User?.Id;
            if (_timeline.AddLines(shown.Select((change, index) =>
                    TimerLine(change.Timer, change.Timer.SetByUserId == me, change.SetByName ?? string.Empty, verified[index]))) > 0)
            {
                FollowLatestRequested?.Invoke();
            }
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            // Another conversation was opened, or its history loaded again.
        }
        catch (Exception exception)
        {
            // The header still shows the timer that applies.
            ClientLog.Warning(exception, "The changes of the disappearing-message timer of {ConversationId} could not be loaded.", conversationId);
        }
    }

    /// <summary>
    /// Adds the line for one change of the open conversation's timer (made on
    /// this device or reported live), once it is checked; a change shown
    /// already (same member, same moment) is left alone.
    /// </summary>
    private async Task AddTimerLineAsync(Guid conversationId, bool isWhisper, DisappearingTimerDto timer)
    {
        if (_timerLinesFor != (conversationId, isWhisper) || _timeline.Contains(timer.SetByUserId, timer.SetAt))
        {
            return;
        }

        var verified = await _e2ee.CheckTimerChangesAsync(conversationId, isWhisper, [timer]);
        if (_timerLinesFor != (conversationId, isWhisper))
        {
            return;
        }

        var own = timer.SetByUserId == _session.User?.Id;
        if (_timeline.AddLine(TimerLine(timer, own, own ? string.Empty : TimerSetterName(timer.SetByUserId), verified[0])))
        {
            FollowLatestRequested?.Invoke();
        }
    }

    /// <summary>
    /// The name a live change is shown with: as the history named its setter
    /// before, else as this app knows the account; empty when it does not.
    /// </summary>
    private string TimerSetterName(Guid userId) =>
        _timeline.Lines.LastOrDefault(line => line.SetByUserId == userId && !string.IsNullOrWhiteSpace(line.SetByName))?.SetByName
        ?? _whisperMap.Values.FirstOrDefault(whisper => whisper.OtherUserId == userId)?.DisplayName
        ?? (_memberMap.TryGetValue(userId, out var member) ? member.DisplayName : null)
        ?? Messages.FirstOrDefault(message => message.AuthorId == userId)?.AuthorName
        ?? string.Empty;

    private void MarkSelectedChoice()
    {
        foreach (var choice in DisappearingChoices)
        {
            choice.IsSelected = choice.Seconds == ConversationTimerSeconds;
        }
    }

    private async Task SetConversationTimerAsync(int seconds)
    {
        var (conversationId, isWhisper, _) = OpenConversationTimer();
        if (conversationId is not { } id || !CanChangeConversationTimer)
        {
            MarkSelectedChoice();
            return;
        }

        if (seconds == ConversationTimerSeconds)
        {
            MarkSelectedChoice();
            return;
        }

        DisappearingTimerDto timer;
        try
        {
            timer = await _e2ee.SetDisappearingTimerAsync(id, isWhisper, seconds);
        }
        catch (Exception exception)
        {
            MarkSelectedChoice();
            ShowToast(ErrorMessages.For(exception), error: true);
            return;
        }

        // The line in the history is the record of it; the other devices
        // add theirs from DisappearingTimerChanged, this one ignores it then.
        ApplyTimerChange(id, isWhisper, timer);
        await AddTimerLineAsync(id, isWhisper, timer);
    }

    /// <summary>Stores a new timer on its room or whisper and, when that is open, shows it.</summary>
    private bool ApplyTimerChange(Guid conversationId, bool isWhisper, DisappearingTimerDto timer)
    {
        if (isWhisper && _whisperMap.TryGetValue(conversationId, out var whisper))
        {
            whisper.Timer = timer;
        }
        else if (!isWhisper && _roomMap.TryGetValue(conversationId, out var room))
        {
            room.Timer = timer;
        }

        RememberTimer(conversationId, timer);
        var open = OpenConversationTimer().ConversationId == conversationId;
        if (open)
        {
            _timerGeneration++;
            ConversationTimerSeconds = timer.Seconds;
            MarkSelectedChoice();
        }

        return open;
    }

    private void OnDisappearingTimerChanged(DisappearingTimerChangedDto change) =>
        Dispatcher.UIThread.Post(() =>
        {
            if (ApplyTimerChange(change.ConversationId, change.IsWhisper, change.Timer))
            {
                _ = ShowTimerChangeAsync(change.ConversationId, change.IsWhisper, change.Timer, _timerGeneration);
            }
        });

    /// <summary>
    /// A change of the open conversation's timer, reported live: the header
    /// checks it, and the history gets its line (with the check the header
    /// just made, no second look-up).
    /// </summary>
    private async Task ShowTimerChangeAsync(Guid conversationId, bool isWhisper, DisappearingTimerDto timer, int generation)
    {
        await CheckOpenTimerAsync(conversationId, isWhisper, timer, generation);
        await AddTimerLineAsync(conversationId, isWhisper, timer);
    }

    /// <summary>Takes messages whose time is up off the screen and out of the previews.</summary>
    private void SweepExpired(DateTimeOffset now)
    {
        if (now < _nextExpirySweepAt)
        {
            return;
        }

        _nextExpirySweepAt = now + ExpirySweepInterval;
        var expired = Messages.Where(message => message.IsExpiredAt(now)).ToArray();
        if (expired.Length > 0)
        {
            foreach (var message in expired)
            {
                Messages.Remove(message);
                RefreshReplyPreviews(Messages, message.Id, null);
            }

            UpdateDayDividers();
            IsChatEmpty = Messages.Count == 0;
        }

        foreach (var whisper in Whispers)
        {
            whisper.ForgetExpiredPreview(now);
        }

        foreach (var room in Rooms)
        {
            room.ForgetExpiredPreview(now);
        }

        if (now >= _nextEphemeralKeySweepAt)
        {
            _nextEphemeralKeySweepAt = now + TimeSpan.FromMinutes(10);
            _e2ee.ForgetOldEphemeralKeys();
        }

        if (now >= _nextReceiveKeyMaintenanceAt && IsConnected)
        {
            _nextReceiveKeyMaintenanceAt = now + ReceiveKeyMaintenanceInterval;
            _ = Task.Run(() => _e2ee.MaintainReceiveKeysAsync());
        }
    }
}
