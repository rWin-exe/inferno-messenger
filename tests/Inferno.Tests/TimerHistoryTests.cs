using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Globalization;
using Inferno.Client.Models;
using Inferno.Client.ViewModels;
using Inferno.Shared;
using Inferno.Shared.Contracts;
using Xunit;

namespace Inferno.Tests;

/// <summary>
/// Every change of the disappearing-message timer as a line in the history
/// (<see cref="HistoryTimeline"/>, <see cref="ShellViewModel.TimerLine"/>):
/// where a line goes between the messages, what it says, and that the
/// merged list changes item by item instead of starting over.
/// </summary>
public sealed class TimerHistoryTests
{
    private static readonly Guid Me = Guid.NewGuid();
    private static readonly Guid Anna = Guid.NewGuid();
    private static readonly Guid Room = Guid.NewGuid();

    // A day long past (its label is neither "Heute" nor "Gestern"), far from
    // a change of daylight saving time.
    private static readonly DateTimeOffset Morning = new(new DateTime(2026, 1, 20, 10, 0, 0, DateTimeKind.Local));

    [Fact]
    public void A_line_goes_after_the_newest_message_sent_at_or_before_its_time()
    {
        var (timeline, messages) = Timeline();
        var first = Message(Morning);
        var second = Message(Morning.AddMinutes(10));
        var third = Message(Morning.AddMinutes(20));
        messages.Add(first);
        messages.Add(second);
        messages.Add(third);

        var between = Line(Morning.AddMinutes(5));
        var sameMoment = Line(Morning.AddMinutes(10));
        var newest = Line(Morning.AddMinutes(25));
        timeline.AddLines([newest, sameMoment, between]);

        Assert.Equal<object>([first, between, second, sameMoment, third, newest], timeline.Items);
        Assert.Equal([between, sameMoment, newest], timeline.Lines);
    }

    [Fact]
    public void A_line_older_than_every_loaded_message_waits_for_the_start_of_the_history()
    {
        var (timeline, messages) = Timeline();
        var first = Message(Morning);
        var second = Message(Morning.AddMinutes(10));
        messages.Add(first);
        messages.Add(second);
        timeline.HasOlder = true;

        var early = Line(Morning.AddMinutes(-30));
        var middle = Line(Morning.AddMinutes(5));
        timeline.AddLines([early, middle]);

        // Older messages it belongs after may still come.
        Assert.Equal<object>([first, middle, second], timeline.Items);

        // A page of older ones, put in front one by one as the shell does.
        var olderPage = new[] { Message(Morning.AddMinutes(-40)), Message(Morning.AddMinutes(-20)) };
        var events = Record(timeline);
        timeline.HasOlder = false;
        for (var index = olderPage.Length - 1; index >= 0; index--)
        {
            messages.Insert(0, olderPage[index]);
        }

        Assert.Equal<object>([olderPage[0], early, olderPage[1], first, middle, second], timeline.Items);
        Assert.DoesNotContain(events, change => change.Action == NotifyCollectionChangedAction.Reset);
        Assert.All(events, change => Assert.Equal(NotifyCollectionChangedAction.Add, change.Action));
    }

    [Fact]
    public void An_older_page_brings_a_waiting_line_between_its_messages_while_still_older_ones_wait()
    {
        var (timeline, messages) = Timeline();
        var first = Message(Morning);
        messages.Add(first);
        timeline.HasOlder = true;
        var line = Line(Morning.AddMinutes(-10));
        timeline.AddLine(line);
        Assert.Equal<object>([first], timeline.Items);

        var events = Record(timeline);
        var older = Message(Morning.AddMinutes(-20));
        messages.Insert(0, older);

        Assert.Equal<object>([older, line, first], timeline.Items);
        Assert.All(events, change => Assert.Equal(NotifyCollectionChangedAction.Add, change.Action));
    }

    [Fact]
    public void A_line_newer_than_every_message_goes_at_the_end_unless_newer_messages_wait()
    {
        var (timeline, messages) = Timeline();
        var only = Message(Morning);
        messages.Add(only);
        var later = Line(Morning.AddHours(2));
        timeline.AddLine(later);
        Assert.Equal<object>([only, later], timeline.Items);

        // An older part of the conversation (after a search hit): newer
        // messages it belongs before are not loaded yet.
        timeline.HasNewer = true;
        Assert.Equal<object>([only], timeline.Items);
        timeline.HasNewer = false;
        Assert.Equal<object>([only, later], timeline.Items);
    }

    [Fact]
    public void Without_messages_the_lines_show_only_when_nothing_else_is_there()
    {
        var (timeline, _) = Timeline();
        var line = Line(Morning);
        timeline.HasOlder = true;
        timeline.AddLine(line);
        Assert.Empty(timeline.Items);

        timeline.HasOlder = false;
        Assert.Equal<object>([line], timeline.Items);
    }

    [Fact]
    public void A_message_at_the_end_is_one_insert_before_lines_that_are_newer()
    {
        var (timeline, messages) = Timeline();
        var first = Message(Morning);
        messages.Add(first);
        var line = Line(Morning.AddMinutes(30));
        timeline.AddLine(line);
        var events = Record(timeline);

        var before = Message(Morning.AddMinutes(20));
        messages.Add(before);
        var after = Message(Morning.AddMinutes(40));
        messages.Add(after);

        Assert.Equal<object>([first, before, line, after], timeline.Items);
        Assert.Collection(
            events,
            change => Assert.Equal((NotifyCollectionChangedAction.Add, 1, (object)before), (change.Action, change.NewStartingIndex, change.NewItems![0]!)),
            change => Assert.Equal((NotifyCollectionChangedAction.Add, 3, (object)after), (change.Action, change.NewStartingIndex, change.NewItems![0]!)));
    }

    [Fact]
    public void A_removed_message_is_one_removal_and_the_lines_stay()
    {
        var (timeline, messages) = Timeline();
        var first = Message(Morning);
        var second = Message(Morning.AddMinutes(10));
        var third = Message(Morning.AddMinutes(20));
        messages.Add(first);
        messages.Add(second);
        messages.Add(third);
        var line = Line(Morning.AddMinutes(15));
        timeline.AddLine(line);
        var events = Record(timeline);

        // As when its time is up or it is deleted: the line does not go with it.
        messages.Remove(second);

        Assert.Equal<object>([first, line, third], timeline.Items);
        var removal = Assert.Single(events);
        Assert.Equal((NotifyCollectionChangedAction.Remove, 1, (object)second), (removal.Action, removal.OldStartingIndex, removal.OldItems![0]!));
    }

    [Fact]
    public void The_first_message_going_hides_a_line_before_the_next_while_older_ones_wait()
    {
        var (timeline, messages) = Timeline();
        var first = Message(Morning);
        var second = Message(Morning.AddMinutes(10));
        messages.Add(first);
        messages.Add(second);
        var line = Line(Morning.AddMinutes(5));
        timeline.AddLine(line);
        timeline.HasOlder = true;

        // The shell trims the oldest messages of a long list; they come back with "load older".
        messages.RemoveAt(0);

        Assert.Equal<object>([second], timeline.Items);
    }

    [Fact]
    public void A_list_that_is_replaced_starts_over_once_and_a_change_shows_once()
    {
        var (timeline, messages) = Timeline();
        for (var minute = 0; minute < 10; minute++)
        {
            messages.Add(Message(Morning.AddMinutes(minute)));
        }

        var line = Line(Morning.AddMinutes(30));
        Assert.True(timeline.AddLine(line));
        Assert.False(timeline.AddLine(Line(Morning.AddMinutes(30))));
        Assert.True(timeline.Contains(Anna, Morning.AddMinutes(30)));
        var events = Record(timeline);

        messages.Clear();

        // One reset, not a removal for every message.
        Assert.Equal(NotifyCollectionChangedAction.Reset, events[0].Action);
        Assert.DoesNotContain(events, change => change.Action == NotifyCollectionChangedAction.Remove);
        Assert.Equal<object>([line], timeline.Items);

        timeline.ClearLines();
        Assert.Empty(timeline.Items);
        Assert.Empty(timeline.Lines);
    }

    [Fact]
    public void A_line_stays_out_from_under_a_later_days_divider_and_names_its_day_among_another_days_messages()
    {
        var (timeline, messages) = Timeline();
        var evening = Message(Morning.AddHours(12));           // 22:00
        var nextMorning = Message(Morning.AddDays(1));         // 10:00 the next day, under its divider
        messages.Add(evening);
        messages.Add(nextMorning);

        var lateEvening = Line(Morning.AddHours(13));          // 23:00, the evening's day
        var earlyMorning = Line(Morning.AddDays(1).AddHours(-2)); // 08:00 the next day, before its first message
        var laterMorning = Line(Morning.AddDays(1).AddHours(1));  // 11:00 the next day
        timeline.AddLines([lateEvening, earlyMorning, laterMorning]);

        // Before the next day's first message, and so before its divider.
        Assert.Equal<object>([evening, lateEvening, earlyMorning, nextMorning, laterMorning], timeline.Items);

        Assert.Equal(Clock(lateEvening), lateEvening.TimeLabel);
        Assert.Equal(Clock(laterMorning), laterMorning.TimeLabel);

        // Among the evening's messages, 08:00 alone would read as that day's.
        Assert.NotEqual(Clock(earlyMorning), earlyMorning.TimeLabel);
        Assert.EndsWith(", " + Clock(earlyMorning), earlyMorning.TimeLabel, StringComparison.Ordinal);
        Assert.Contains(earlyMorning.SetLocal.Date.ToString("d", CultureInfo.CurrentCulture), earlyMorning.TimeLabel, StringComparison.Ordinal);

        // Above every message nothing says which day it is.
        messages.Remove(evening);
        timeline.HasOlder = false;
        Assert.Equal<object>([lateEvening, earlyMorning, nextMorning, laterMorning], timeline.Items);
        Assert.NotEqual(Clock(lateEvening), lateEvening.TimeLabel);
    }

    [Fact]
    public void A_line_says_who_set_the_timer_to_what()
    {
        Assert.Equal(
            "Anna hat selbstlöschende Nachrichten auf 1 Tag gestellt.",
            ShellViewModel.TimerLine(Timer(Anna, 86_400), isOwn: false, "Anna", verified: true).Text);
        Assert.Equal(
            "Anna hat selbstlöschende Nachrichten ausgeschaltet.",
            ShellViewModel.TimerLine(Timer(Anna, InfernoDisappearing.Off), isOwn: false, "Anna", verified: true).Text);
        Assert.Equal(
            "Du hast selbstlöschende Nachrichten auf 1 Stunde gestellt.",
            ShellViewModel.TimerLine(Timer(Me, 3600), isOwn: true, string.Empty, verified: true).Text);
        Assert.Equal(
            "Du hast selbstlöschende Nachrichten ausgeschaltet.",
            ShellViewModel.TimerLine(Timer(Me, InfernoDisappearing.Off), isOwn: true, string.Empty, verified: true).Text);
        Assert.Equal(
            "Jemand hat selbstlöschende Nachrichten auf 4 Wochen gestellt.",
            ShellViewModel.TimerLine(Timer(Anna, 28 * 86_400), isOwn: false, " ", verified: true).Text);

        var verified = ShellViewModel.TimerLine(Timer(Anna, 300), isOwn: false, "Anna", verified: true);
        Assert.False(verified.HasWarning);
        Assert.Null(verified.Warning);
        Assert.Equal((Anna, 300, "Anna"), (verified.SetByUserId, verified.Seconds, verified.SetByName));
    }

    [Fact]
    public void A_change_without_a_valid_signature_still_shows_with_a_warning()
    {
        var forged = ShellViewModel.TimerLine(Timer(Anna, 300), isOwn: false, "Anna", verified: false);
        Assert.Equal("Anna hat selbstlöschende Nachrichten auf 5 Minuten gestellt.", forged.Text);
        Assert.True(forged.HasWarning);
        Assert.Equal("Diese Änderung trägt keine gültige Signatur von Anna.", forged.Warning);

        var own = ShellViewModel.TimerLine(Timer(Me, 300), isOwn: true, string.Empty, verified: false);
        Assert.Equal("Diese Änderung trägt keine gültige Signatur deines Kontos.", own.Warning);
    }

    private static (HistoryTimeline Timeline, ObservableCollection<MessageViewModel> Messages) Timeline()
    {
        var messages = new ObservableCollection<MessageViewModel>();
        return (new HistoryTimeline { Messages = messages }, messages);
    }

    private static List<NotifyCollectionChangedEventArgs> Record(HistoryTimeline timeline)
    {
        var events = new List<NotifyCollectionChangedEventArgs>();
        ((INotifyCollectionChanged)timeline.Items).CollectionChanged += (_, change) => events.Add(change);
        return events;
    }

    private static MessageViewModel Message(DateTimeOffset sentAt) => new(
        new MessageDto(Guid.NewGuid(), Room, Anna, "Anna", "#F2A65A", InfernoRoles.Member, "Hallo", sentAt, null, null),
        Me,
        currentUserCanModerate: false);

    private static TimerChangeViewModel Line(DateTimeOffset setAt) =>
        ShellViewModel.TimerLine(Timer(Anna, 3600, setAt), isOwn: false, "Anna", verified: true);

    private static DisappearingTimerDto Timer(Guid setBy, int seconds, DateTimeOffset? setAt = null) =>
        new(seconds, setBy, setAt ?? Morning, "signature");

    private static string Clock(TimerChangeViewModel line) => line.SetLocal.ToString("HH:mm", CultureInfo.CurrentCulture);
}
