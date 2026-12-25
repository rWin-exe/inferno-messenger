using System.Text.Json;
using Inferno.Client.Models;
using Inferno.Client.Services;
using Inferno.Shared;
using Inferno.Shared.Contracts;
using Xunit;

namespace Inferno.Tests;

public sealed class ReadStatePusherTests
{
    private static readonly DateTimeOffset Start = DateTimeOffset.Parse("2026-11-18T10:00:00Z");

    [Fact]
    public async Task A_Read_While_Disconnected_Is_Sent_Once_Connected()
    {
        var connected = false;
        var sent = new List<string>();
        var pusher = new ReadStatePusher(() => connected, (key, _) => { sent.Add(key); return Task.CompletedTask; });

        // The open room is loaded before the realtime connection is up.
        await pusher.RequestAsync("room:a");
        Assert.Empty(sent);
        Assert.Contains("room:a", pusher.Waiting);

        connected = true;
        await pusher.FlushAsync();

        Assert.Equal(["room:a"], sent);
        Assert.Empty(pusher.Waiting);
    }

    [Fact]
    public async Task Reads_Inside_The_Throttle_Window_End_In_One_Trailing_Push()
    {
        var clock = new ManualClock(Start);
        var sent = new List<string>();
        var window = new TaskCompletionSource();
        var pusher = new ReadStatePusher(
            () => true,
            (key, _) => { sent.Add(key); return Task.CompletedTask; },
            clock,
            _ => window.Task);

        await pusher.RequestAsync("room:a");
        clock.Advance(TimeSpan.FromMilliseconds(500));
        var second = pusher.RequestAsync("room:a");
        var third = pusher.RequestAsync("room:a");

        // The second and third message of a burst used to be dropped.
        Assert.Single(sent);

        clock.Advance(ReadStatePusher.Throttle);
        window.SetResult();
        await Task.WhenAll(second, third);

        Assert.Equal(["room:a", "room:a"], sent);
    }

    [Fact]
    public async Task The_Trailing_Push_Carries_The_Newest_Watermark_Of_The_Burst()
    {
        var clock = new ManualClock(Start);
        var sent = new List<(string Key, DateTimeOffset? ReadUpTo)>();
        var window = new TaskCompletionSource();
        var pusher = new ReadStatePusher(
            () => true,
            (key, readUpTo) => { sent.Add((key, readUpTo)); return Task.CompletedTask; },
            clock,
            _ => window.Task);

        await pusher.RequestAsync("room:a", Start.AddSeconds(1));
        var second = pusher.RequestAsync("room:a", Start.AddSeconds(5));
        // An older watermark inside the window must not win.
        var third = pusher.RequestAsync("room:a", Start.AddSeconds(3));

        clock.Advance(ReadStatePusher.Throttle);
        window.SetResult();
        await Task.WhenAll(second, third);

        Assert.Equal([("room:a", Start.AddSeconds(1)), ("room:a", Start.AddSeconds(5))], sent);
    }

    [Fact]
    public async Task A_Watermark_That_Waited_For_The_Connection_Is_Sent_Unchanged()
    {
        // The documented defect: a push buffered while offline used to mean
        // "read up to the moment the server receives it" and so covered
        // messages that arrived after the user had looked.
        var connected = false;
        var sent = new List<DateTimeOffset?>();
        var pusher = new ReadStatePusher(() => connected, (_, readUpTo) => { sent.Add(readUpTo); return Task.CompletedTask; });

        await pusher.RequestAsync("whisper:b", Start);
        await pusher.RequestAsync("whisper:b", Start.AddMinutes(-1));

        connected = true;
        await pusher.FlushAsync();

        Assert.Equal([Start], sent);
    }

    [Fact]
    public async Task Up_To_Now_Covers_Every_Watermark()
    {
        var connected = false;
        var sent = new List<DateTimeOffset?>();
        var pusher = new ReadStatePusher(() => connected, (_, readUpTo) => { sent.Add(readUpTo); return Task.CompletedTask; });

        await pusher.RequestAsync("room:a", Start);
        await pusher.RequestAsync("room:a");
        await pusher.RequestAsync("room:a", Start.AddDays(1));

        connected = true;
        await pusher.FlushAsync();

        Assert.Equal([null], sent);
    }

    [Fact]
    public async Task A_Push_Lost_With_The_Connection_Is_Sent_Again_After_Reconnecting()
    {
        var connected = true;
        var attempts = new List<DateTimeOffset?>();
        var pusher = new ReadStatePusher(
            () => connected,
            (_, readUpTo) =>
            {
                attempts.Add(readUpTo);
                if (attempts.Count == 1)
                {
                    connected = false;
                    throw new InvalidOperationException("connection lost");
                }

                return Task.CompletedTask;
            });

        await pusher.RequestAsync("whisper:b", Start);
        Assert.Contains("whisper:b", pusher.Waiting);

        connected = true;
        await pusher.FlushAsync();
        Assert.Equal([Start, Start], attempts);
        Assert.Empty(pusher.Waiting);
    }

    [Fact]
    public async Task Mark_All_Sends_One_Batch_Per_Chunk_When_The_Server_Takes_Batches()
    {
        var batches = new List<IReadOnlyList<ReadStatePush>>();
        var singles = 0;
        var pusher = new ReadStatePusher(
            () => true,
            (_, _) => { singles++; return Task.CompletedTask; },
            sendMany: pushes => { batches.Add(pushes); return Task.CompletedTask; });

        var requests = Enumerable.Range(0, ReadStatePusher.MaxBatch + 5)
            .Select(index => new ReadStatePush($"room:{index}", Start.AddSeconds(index)))
            .ToList();
        await pusher.RequestManyAsync(requests);

        Assert.Equal(0, singles);
        Assert.Equal([ReadStatePusher.MaxBatch, 5], batches.Select(batch => batch.Count));
        Assert.Equal(Start.AddSeconds(3), batches[0][3].ReadUpTo);
    }

    [Fact]
    public async Task A_Rate_Limited_Batch_Is_Sent_Again_After_The_Window()
    {
        var calls = 0;
        var sent = new List<IReadOnlyList<ReadStatePush>>();
        var window = new TaskCompletionSource();
        var pusher = new ReadStatePusher(
            () => true,
            (_, _) => Task.CompletedTask,
            delay: _ => window.Task,
            sendMany: pushes =>
            {
                calls++;
                if (calls == 1)
                {
                    throw new InvalidOperationException("rate_limited");
                }

                sent.Add(pushes);
                return Task.CompletedTask;
            },
            isRateLimited: exception => exception.Message == "rate_limited");

        var pending = pusher.RequestManyAsync([new ReadStatePush("room:a", Start), new ReadStatePush("whisper:b", null)]);
        Assert.Empty(sent);
        Assert.Equal(2, pusher.Waiting.Count);

        window.SetResult();
        await pending;

        var batch = Assert.Single(sent);
        Assert.Equal(2, batch.Count);
        Assert.Contains(new ReadStatePush("whisper:b", null), batch);
        Assert.Empty(pusher.Waiting);
    }

    [Fact]
    public async Task A_Rate_Limited_Single_Push_Is_Retried_Instead_Of_Lost()
    {
        var attempts = new List<DateTimeOffset?>();
        var window = new TaskCompletionSource();
        var pusher = new ReadStatePusher(
            () => true,
            (_, readUpTo) =>
            {
                attempts.Add(readUpTo);
                return attempts.Count == 1
                    ? throw new InvalidOperationException("rate_limited")
                    : Task.CompletedTask;
            },
            delay: _ => window.Task,
            isRateLimited: exception => exception.Message == "rate_limited");

        var pending = pusher.RequestAsync("room:a", Start);
        Assert.Single(attempts);

        window.SetResult();
        await pending;

        Assert.Equal([Start, Start], attempts);
    }

    [Fact]
    public async Task Many_Waiting_Conversations_Are_Flushed_As_One_Batch_After_Reconnecting()
    {
        var connected = false;
        var batches = new List<IReadOnlyList<ReadStatePush>>();
        var pusher = new ReadStatePusher(
            () => connected,
            (_, _) => Task.CompletedTask,
            sendMany: pushes => { batches.Add(pushes); return Task.CompletedTask; });

        for (var index = 0; index < 40; index++)
        {
            await pusher.RequestAsync($"room:{index}", Start);
        }

        connected = true;
        await pusher.FlushAsync();

        Assert.Equal(40, Assert.Single(batches).Count);
    }

    [Fact]
    public async Task A_Push_The_Server_Refuses_Is_Not_Retried()
    {
        var attempts = 0;
        var pusher = new ReadStatePusher(
            () => true,
            (_, _) => { attempts++; throw new InvalidOperationException("whisper_not_found"); });

        await pusher.RequestAsync("whisper:gone");
        await pusher.FlushAsync();

        Assert.Equal(1, attempts);
        Assert.Empty(pusher.Waiting);
    }

    private sealed class ManualClock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }
}

public sealed class EncryptedQuoteTrackerTests
{
    [Fact]
    public void A_Quote_Of_An_Encrypted_Message_Blocks_Only_While_It_Is_In_The_Text()
    {
        var tracker = new EncryptedQuoteTracker();
        tracker.Remember("room:a", "> Ada: geheim");

        Assert.True(tracker.Contains("room:a", "> Ada: geheim\n\nmeine Antwort"));
        // Removed from the text by hand: nothing secret left to send.
        Assert.False(tracker.Contains("room:a", "meine Antwort"));
        // Another conversation has its own drafts.
        Assert.False(tracker.Contains("room:b", "> Ada: geheim"));

        tracker.Forget("room:a");
        Assert.False(tracker.Contains("room:a", "> Ada: geheim"));
    }
}

public sealed class RecentIdSetTests
{
    [Fact]
    public void A_remembered_id_is_consumed_once_and_old_ones_fall_out()
    {
        var set = new RecentIdSet(capacity: 2);
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var third = Guid.NewGuid();

        set.Remember(first);
        set.Remember(second);
        set.Remember(third);

        Assert.False(set.Consume(first));
        Assert.True(set.Consume(third));
        Assert.False(set.Consume(third));
        Assert.True(set.Consume(second));
    }
}

public sealed class ReadWatermarkListItemTests
{
    private static readonly DateTimeOffset Start = DateTimeOffset.Parse("2026-11-18T10:00:00Z");

    [Fact]
    public void A_Watermark_From_Another_Device_Keeps_Newer_Messages_Unread()
    {
        var room = Room();
        room.CountUnread(Start);
        room.CountUnread(Start.AddMinutes(2));

        // The other device had only shown the first message.
        room.ApplyReadState(Start.AddMinutes(1));

        Assert.Equal(2, room.UnreadCount);
        Assert.Equal(Start.AddMinutes(1), room.LastReadAt);

        room.ApplyReadState(Start.AddMinutes(2));
        Assert.Equal(0, room.UnreadCount);
        Assert.Null(room.NewestUnreadAt);
    }

    [Fact]
    public void A_Count_From_The_Server_Stays_Until_The_Watermark_Covers_It()
    {
        var room = Room(unread: 3, newestUnreadAt: Start.AddMinutes(4));

        // Another device read up to an older message. Any watermark used to
        // clear a count that came from the room list.
        room.ApplyReadState(Start);
        Assert.Equal(3, room.UnreadCount);

        // "Mark as read" sends the newest message known: it reaches far
        // enough although this client never opened the room. It used to
        // send an older time, and the count came back with the next list.
        Assert.Equal(Start.AddMinutes(4), room.NewestMessageAt);

        room.ApplyReadState(Start.AddMinutes(4));
        Assert.Equal(0, room.UnreadCount);
    }

    [Fact]
    public void A_Count_Without_A_Time_Is_Cleared_By_Any_Watermark()
    {
        var room = Room(unread: 3);

        room.ApplyReadState(Start);

        Assert.Equal(0, room.UnreadCount);
    }

    [Fact]
    public void A_Refreshed_Room_List_Replaces_The_Count_But_Not_The_Newest_Message_Seen()
    {
        var room = Room(unread: 1, newestUnreadAt: Start.AddMinutes(1));

        room.Apply(new ChannelDto(
            room.Id, "lobby", string.Empty, 0, true, Start.AddDays(-1), false, null, Start.AddMinutes(1), 0));

        Assert.Equal(0, room.UnreadCount);
        Assert.Null(room.NewestUnreadAt);
        Assert.Equal(Start.AddMinutes(1), room.NewestMessageAt);
    }

    [Fact]
    public void A_Whisper_Count_From_The_Server_Stays_While_The_Watermark_Is_Older_Than_The_Newest_Message()
    {
        var whisper = new WhisperItemViewModel(
            new WhisperConversationDto(
                Guid.NewGuid(),
                new UserSummaryDto(Guid.NewGuid(), "bob", "Bob", InfernoRoles.Member, "#336699", string.Empty, true),
                null,
                Start,
                Start.AddMinutes(-10),
                Start.AddMinutes(-5),
                2),
            new CommunityToolkit.Mvvm.Input.RelayCommand(() => { }));

        whisper.ApplyReadState(Start.AddMinutes(-1));
        Assert.Equal(2, whisper.UnreadCount);

        whisper.ApplyReadState(Start);
        Assert.Equal(0, whisper.UnreadCount);
    }

    [Fact]
    public void An_Edit_That_Arrives_Before_Its_Message_Is_Kept_For_It()
    {
        var edits = new PendingEdits(2);
        var message = Guid.NewGuid();
        edits.Remember(message, "first edit", Start.AddMinutes(1));
        edits.Remember(message, "second edit", Start.AddMinutes(2));
        // An older edit delivered late changes nothing.
        edits.Remember(message, "first edit", Start.AddMinutes(1));

        // The page was read before the edits: the message comes unedited.
        Assert.True(edits.TryGet(message, null, out var content, out var editedAt));
        Assert.Equal("second edit", content);
        Assert.Equal(Start.AddMinutes(2), editedAt);
        // Merged a second time, the same answer.
        Assert.True(edits.TryGet(message, Start.AddMinutes(1), out content, out _));
        Assert.Equal("second edit", content);

        // A page that already has this edit, or a later one, wins.
        Assert.False(edits.TryGet(message, Start.AddMinutes(2), out _, out _));
        Assert.False(edits.TryGet(message, Start.AddMinutes(3), out _, out _));
        Assert.False(edits.TryGet(Guid.NewGuid(), null, out _, out _));
    }

    [Fact]
    public void A_Reaction_That_Arrives_Before_Its_Message_Is_Applied_Once()
    {
        var reactions = new PendingReactions(4);
        var message = Guid.NewGuid();
        reactions.Remember(new ReactionUpdateDto(message, false, [new ReactionDto("🔥", 1, false)], Guid.NewGuid()));
        // Each update is the full set: the newest replaces the one before.
        reactions.Remember(new ReactionUpdateDto(message, false, [new ReactionDto("🔥", 2, false)], Guid.NewGuid()));

        // Not for a whisper with the same id.
        Assert.False(reactions.TryTake(message, isWhisper: true, out _));

        Assert.True(reactions.TryTake(message, isWhisper: false, out var update));
        Assert.Equal(2, Assert.Single(update.Reactions).Count);

        // Taken: a later load of the same message keeps its own (newer) state.
        Assert.False(reactions.TryTake(message, isWhisper: false, out _));
        Assert.Equal(0, reactions.Count);
    }

    [Fact]
    public void Remembered_Reactions_Are_Bounded()
    {
        var reactions = new PendingReactions(2);
        var ids = Enumerable.Range(0, 3).Select(_ => Guid.NewGuid()).ToArray();
        foreach (var id in ids)
        {
            reactions.Remember(new ReactionUpdateDto(id, true, [], Guid.NewGuid()));
        }

        Assert.Equal(2, reactions.Count);
        Assert.False(reactions.TryTake(ids[0], true, out _));
        Assert.True(reactions.TryTake(ids[1], true, out _));
        Assert.True(reactions.TryTake(ids[2], true, out _));

        // Many messages remembered and taken in turn: the set stays small
        // and the newest entries are not evicted by stale bookkeeping.
        for (var index = 0; index < 1000; index++)
        {
            var id = Guid.NewGuid();
            reactions.Remember(new ReactionUpdateDto(id, false, [], Guid.NewGuid()));
            Assert.True(reactions.TryTake(id, false, out _));
        }

        var kept = Guid.NewGuid();
        var newest = Guid.NewGuid();
        reactions.Remember(new ReactionUpdateDto(kept, false, [], Guid.NewGuid()));
        reactions.Remember(new ReactionUpdateDto(newest, false, [], Guid.NewGuid()));
        Assert.True(reactions.TryTake(kept, false, out _));
        Assert.True(reactions.TryTake(newest, false, out _));
    }

    [Fact]
    public void Remembered_Edits_Are_Bounded()
    {
        var edits = new PendingEdits(2);
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var third = Guid.NewGuid();
        edits.Remember(first, "1", Start);
        edits.Remember(second, "2", Start);
        edits.Remember(third, "3", Start);
        // Without a time there is nothing to compare a loaded message with.
        edits.Remember(Guid.NewGuid(), "no time", null);

        Assert.False(edits.TryGet(first, null, out _, out _));
        Assert.True(edits.TryGet(second, null, out _, out _));
        Assert.True(edits.TryGet(third, null, out _, out _));
    }

    [Fact]
    public void The_Newest_Message_Is_The_Watermark_For_An_Explicit_Mark()
    {
        var room = Room();
        room.UpdatePreview(Guid.NewGuid(), "Ada", "later", Start.AddMinutes(5));
        // An edit or a delete shows an older message again; the newest
        // message seen stays the watermark.
        room.UpdatePreview(Guid.NewGuid(), "Ada", "earlier", Start);

        Assert.Equal(Start.AddMinutes(5), room.NewestMessageAt);
    }

    [Fact]
    public void Whisper_Items_Follow_The_Same_Rules()
    {
        var whisper = new WhisperItemViewModel(
            new WhisperConversationDto(
                Guid.NewGuid(),
                new UserSummaryDto(Guid.NewGuid(), "bob", "Bob", InfernoRoles.Member, "#336699", string.Empty, true),
                null,
                Start,
                Start.AddMinutes(-10),
                Start.AddMinutes(-5),
                1),
            new CommunityToolkit.Mvvm.Input.RelayCommand(() => { }));
        Assert.Equal(Start, whisper.NewestMessageAt);

        whisper.CountUnread(Start.AddMinutes(1));
        whisper.ApplyReadState(Start);
        Assert.Equal(2, whisper.UnreadCount);

        whisper.ApplyReadState(Start.AddMinutes(1));
        Assert.Equal(0, whisper.UnreadCount);
    }

    private static RoomItemViewModel Room(int unread = 0, DateTimeOffset? newestUnreadAt = null) => new(
        new ChannelDto(
            Guid.NewGuid(), "lobby", string.Empty, 0, true, Start.AddDays(-1), false, null, null, unread, newestUnreadAt),
        new CommunityToolkit.Mvvm.Input.RelayCommand(() => { }));
}

public sealed class HistoryMergeTests
{
    private static readonly Guid Me = Guid.NewGuid();
    private static readonly Guid Room = Guid.NewGuid();
    private static readonly DateTimeOffset Start = DateTimeOffset.Parse("2026-11-18T10:00:00Z");

    [Fact]
    public void The_preview_skips_messages_the_server_does_not_have()
    {
        var sent = Message(1);
        var failed = Message(2);
        failed.IsFailed = true;
        var pending = Message(3);
        pending.IsPending = true;

        Assert.Same(sent, HistoryMerge.NewestConfirmed([sent, failed, pending]));
        Assert.Null(HistoryMerge.NewestConfirmed([failed, pending]));
        Assert.Null(HistoryMerge.NewestConfirmed([]));
    }

    [Fact]
    public void A_Message_Deleted_While_Disconnected_Is_Not_Kept()
    {
        var first = Message(1);
        var deleted = Message(2);
        var shown = new[] { first, deleted };

        // After the reconnect the server no longer has the newest message.
        var merged = HistoryMerge.Merge(
            [Message(1, first.Id)],
            shown,
            shown.Select(message => message.Id).ToHashSet(),
            []);

        Assert.Equal([first.Id], merged.Select(message => message.Id));
    }

    [Fact]
    public void A_Message_Deleted_While_Disconnected_Is_Not_Kept_Even_If_The_Page_Is_Empty()
    {
        var deleted = Message(1);
        var merged = HistoryMerge.Merge([], [deleted], new HashSet<Guid> { deleted.Id }, []);

        Assert.Empty(merged);
    }

    [Fact]
    public void A_Message_That_Arrived_During_The_Load_Is_Kept_After_The_Page()
    {
        var old = Message(1);
        var live = Message(5);

        var merged = HistoryMerge.Merge(
            [Message(1, old.Id), Message(2)],
            [old, live],
            new HashSet<Guid> { old.Id },
            []);

        Assert.Equal(3, merged.Count);
        Assert.Same(live, merged[^1]);
    }

    [Fact]
    public void A_Live_Message_Also_In_The_Page_Appears_Once()
    {
        var live = Message(3);
        var fromPage = Message(3, live.Id);

        var merged = HistoryMerge.Merge([fromPage], [live], new HashSet<Guid>(), []);

        Assert.Equal([live.Id], merged.Select(message => message.Id));
        Assert.Same(fromPage, merged[0]);
    }

    [Fact]
    public void Unsent_Messages_Stay_Until_The_Page_Contains_Them()
    {
        var failed = Message(9, nonce: "nonce-failed");
        failed.IsFailed = true;
        var pending = Message(10, nonce: "nonce-pending");
        pending.IsPending = true;

        // The pending one has reached the server meanwhile.
        var merged = HistoryMerge.Merge(
            [Message(1), Message(10, nonce: "nonce-pending")],
            [],
            new HashSet<Guid>(),
            [failed, pending]);

        Assert.Equal(3, merged.Count);
        Assert.Same(failed, merged[^1]);
        Assert.DoesNotContain(pending, merged);
    }

    [Fact]
    public void The_Outbox_Keeps_A_Failed_Message_Of_A_Conversation_That_Is_Not_Shown()
    {
        var outbox = new ConversationOutbox();
        var failed = Message(1, nonce: "n-1");
        failed.IsFailed = true;
        outbox.Add($"room:{Room:D}", failed);
        outbox.Add($"room:{Room:D}", failed);

        Assert.Same(failed, Assert.Single(outbox.For($"room:{Room:D}")));
        Assert.Empty(outbox.For($"room:{Guid.NewGuid():D}"));

        outbox.Confirm($"room:{Room:D}", "other-nonce");
        Assert.Single(outbox.For($"room:{Room:D}"));
        outbox.Confirm($"room:{Room:D}", "n-1");
        Assert.Empty(outbox.For($"room:{Room:D}"));
    }

    [Fact]
    public void A_discarded_failed_message_leaves_the_outbox()
    {
        var outbox = new ConversationOutbox();
        var failed = Message(3, nonce: "failed");
        var other = Message(4, nonce: "other");
        outbox.Add("room:a", failed);
        outbox.Add("room:a", other);

        outbox.Remove("room:a", failed);

        Assert.Equal([other], outbox.For("room:a"));
        outbox.Remove("room:a", other);
        Assert.Empty(outbox.For("room:a"));
    }

    private static MessageViewModel Message(int minute, Guid? id = null, string? nonce = null) =>
        new(
            new MessageDto(
                id ?? Guid.NewGuid(),
                Room,
                Me,
                "Ich",
                "#F2A65A",
                InfernoRoles.Member,
                $"Nachricht {minute}",
                Start.AddMinutes(minute),
                null,
                nonce),
            Me,
            false,
            nonce);
}

public sealed class ConversationKeysTests
{
    private static readonly Guid Account = Guid.Parse("11111111-2222-3333-4444-555555555555");

    [Fact]
    public void Two_Accounts_Have_Separate_Keys_For_The_Same_Room()
    {
        var other = Guid.NewGuid();

        Assert.NotEqual(ConversationKeys.Scoped(Account, "room:a"), ConversationKeys.Scoped(other, "room:a"));
    }
}

[Collection(ClientConfigDirectoryCollection.Name)]
public sealed class SettingsStoreTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"inferno-settings-{Guid.NewGuid():N}");
    private readonly string? _previous = Environment.GetEnvironmentVariable("INFERNO_CONFIG_DIR");

    public SettingsStoreTests()
    {
        Directory.CreateDirectory(_directory);
        Environment.SetEnvironmentVariable("INFERNO_CONFIG_DIR", _directory);
    }

    [Fact]
    public void A_Session_That_Cannot_Be_Saved_Does_Not_Leave_The_Spent_Token_Behind()
    {
        var paths = new AppPaths();
        var store = new SessionStore(paths);
        store.Save(new PersistedSession
        {
            ServerUrl = "https://inferno.example",
            Username = "ada",
            RefreshToken = "before-rotation",
            RefreshTokenExpiresAt = DateTimeOffset.UtcNow.AddDays(30)
        });
        Assert.Equal("before-rotation", store.Load()?.RefreshToken);

        // The write of the rotated token fails (here: something in the way
        // of the temporary file; in the field a full disk).
        var blocker = paths.SessionFile + ".tmp";
        Directory.CreateDirectory(blocker);
        File.WriteAllText(Path.Combine(blocker, "in-the-way"), string.Empty);
        store.Save(new PersistedSession
        {
            ServerUrl = "https://inferno.example",
            Username = "ada",
            RefreshToken = "after-rotation",
            RefreshTokenExpiresAt = DateTimeOffset.UtcNow.AddDays(30)
        });

        // The old token is spent. Presenting it at the next start would look
        // like theft and end the sessions of every device.
        Assert.Null(store.Load());
        Assert.False(File.Exists(paths.SessionFile));
    }

    [Fact]
    public void Settings_That_Cannot_Be_Read_Are_Kept_As_A_Copy_And_Reported_Once()
    {
        var file = Path.Combine(_directory, "settings.json");
        File.WriteAllText(file, "{ \"ServerUrl\": \"https://inferno.example\", \"Drafts\": { half a file");

        var store = new SettingsStore(new AppPaths());
        var settings = store.Current;

        // The client runs on the defaults ...
        Assert.Equal(new AppSettings().ServerUrl, settings.ServerUrl);
        // ... but the file it could not read is still there, under another
        // name, before the next save writes the defaults over it.
        var copy = store.UnreadableCopy;
        Assert.False(string.IsNullOrEmpty(copy));
        store.Save(settings);
        Assert.Contains("half a file", File.ReadAllText(copy), StringComparison.Ordinal);

        // Whoever shows it first reports it; nobody reports it twice.
        Assert.Equal(copy, store.TakeUnreadableCopy());
        Assert.Null(store.TakeUnreadableCopy());
    }

    [Fact]
    public void Missing_Or_Empty_Settings_Are_Not_An_Error()
    {
        Assert.Null(new SettingsStore(new AppPaths()).TakeUnreadableCopy());

        File.WriteAllText(Path.Combine(_directory, "settings.json"), "  ");
        Assert.Null(new SettingsStore(new AppPaths()).TakeUnreadableCopy());
    }

    [Fact]
    public void Null_In_The_Settings_File_Stands_For_The_Default()
    {
        File.WriteAllText(
            Path.Combine(_directory, "settings.json"),
            """{ "theme": null, "accent": null, "fontScale": null, "voiceMode": null, "outputVolume": 0.5 }""");

        var store = new SettingsStore(new AppPaths());
        var settings = store.Current;

        Assert.Null(store.TakeUnreadableCopy());
        Assert.Equal("dark", settings.Theme);
        Assert.Equal("amber", settings.Accent);
        Assert.Equal("normal", settings.FontScale);
        Assert.Equal(AppSettings.VoiceModeVad, settings.VoiceMode);
        Assert.Equal(0.5, settings.OutputVolume);
    }

    [Fact]
    public void A_Private_File_Replaces_The_Previous_One_Completely()
    {
        var paths = new AppPaths();
        var file = Path.Combine(_directory, "private.json");

        paths.WritePrivateFile(file, new string('a', 10_000));
        paths.WritePrivateFile(file, "short");

        Assert.Equal("short", File.ReadAllText(file));
        Assert.False(File.Exists(file + ".tmp"));
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(file));
        }
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("INFERNO_CONFIG_DIR", _previous);
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch
        {
        }
    }
}

public sealed class RecheckThrottleTests
{
    [Fact]
    public void A_key_is_rechecked_once_per_interval()
    {
        var clock = new TestClock(DateTimeOffset.Parse("2026-11-30T10:00:00Z"));
        var throttle = new RecheckThrottle<(Guid, Guid)>(TimeSpan.FromMinutes(1), timeProvider: clock);
        var user = Guid.NewGuid();
        var device = Guid.NewGuid();

        Assert.True(throttle.TryBegin((user, device)));
        // The rest of a page of messages from the same unknown device.
        for (var index = 0; index < 50; index++)
        {
            Assert.False(throttle.TryBegin((user, device)));
        }

        // Another device of the same account is its own question.
        Assert.True(throttle.TryBegin((user, Guid.NewGuid())));

        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.True(throttle.TryBegin((user, device)));

        throttle.Clear();
        Assert.True(throttle.TryBegin((user, device)));
    }

    [Fact]
    public void The_throttle_stays_bounded()
    {
        var clock = new TestClock(DateTimeOffset.Parse("2026-11-30T10:00:00Z"));
        var throttle = new RecheckThrottle<Guid>(TimeSpan.FromMinutes(1), capacity: 4, timeProvider: clock);
        var first = Guid.NewGuid();
        Assert.True(throttle.TryBegin(first));
        for (var index = 0; index < 10; index++)
        {
            clock.Advance(TimeSpan.FromSeconds(1));
            Assert.True(throttle.TryBegin(Guid.NewGuid()));
        }

        // The oldest entry made room: it may be checked again early, which
        // only costs a request.
        Assert.True(throttle.TryBegin(first));
    }
}

public sealed class UnreadBadgeTests
{
    [Fact]
    public void Room_and_whisper_badges_show_a_capped_count_as_ninety_nine_plus()
    {
        var room = new Inferno.Client.Models.RoomItemViewModel(
            new ChannelDto(Guid.NewGuid(), "Lobby", string.Empty, 0, true, DateTimeOffset.UtcNow, UnreadCount: UnreadCounts.Cap),
            new CommunityToolkit.Mvvm.Input.RelayCommand(() => { }));
        Assert.Equal("99+", room.UnreadBadge);

        var changed = new List<string?>();
        room.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
        room.UnreadCount = 7;
        Assert.Equal("7", room.UnreadBadge);
        Assert.Contains(nameof(room.UnreadBadge), changed);

        var whisper = new Inferno.Client.Models.WhisperItemViewModel(
            new WhisperConversationDto(
                Guid.NewGuid(),
                new UserSummaryDto(Guid.NewGuid(), "bert", "Bert", InfernoRoles.Member, "#fff", string.Empty, true),
                null,
                null,
                DateTimeOffset.UtcNow,
                UnreadCount: 3),
            new CommunityToolkit.Mvvm.Input.RelayCommand(() => { }));
        Assert.Equal("3", whisper.UnreadBadge);
        whisper.UnreadCount = UnreadCounts.Cap + 5;
        Assert.Equal("99+", whisper.UnreadBadge);
    }
}
