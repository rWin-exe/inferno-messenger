using Inferno.Client.Models;
using Inferno.Shared.Contracts;

namespace Inferno.Client.Services;

/// <summary>
/// Sends read states for conversations to the server. A read state is a
/// watermark: the send time of the newest message shown (null: everything up
/// to now). A request is never dropped: while the realtime connection is down
/// it waits for <see cref="FlushAsync"/>, inside the throttle window it is
/// sent once the window has passed, and a push the server refuses as
/// rate-limited is sent again after the window. Requests that wait are merged
/// into the newest watermark per conversation.
/// </summary>
/// <remarks>Not thread-safe; the shell calls it on the UI thread.</remarks>
public sealed class ReadStatePusher(
    Func<bool> isConnected,
    Func<string, DateTimeOffset?, Task> send,
    TimeProvider? timeProvider = null,
    Func<TimeSpan, Task>? delay = null,
    Func<IReadOnlyList<ReadStatePush>, Task>? sendMany = null,
    Func<Exception, bool>? isRateLimited = null)
{
    /// <summary>At most one push per conversation within this window.</summary>
    public static readonly TimeSpan Throttle = TimeSpan.FromSeconds(2);

    /// <summary>Most conversations sent in one batch.</summary>
    public const int MaxBatch = Inferno.Shared.RealtimeLimits.MaxReadMarksPerCall;

    // "Up to now" covers every watermark; kept as MaxValue so merging is max().
    private static readonly DateTimeOffset UpToNow = DateTimeOffset.MaxValue;

    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;
    private readonly Func<TimeSpan, Task> _delay = delay ?? (wait => Task.Delay(wait));
    private readonly Dictionary<string, DateTimeOffset> _lastSent = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> _requested = new(StringComparer.Ordinal);
    private readonly HashSet<string> _waiting = new(StringComparer.Ordinal);
    private readonly HashSet<string> _trailing = new(StringComparer.Ordinal);
    private bool _retryScheduled;

    /// <summary>Conversations whose push waits for the connection.</summary>
    public IReadOnlyCollection<string> Waiting => _waiting;

    /// <param name="key">"room:&lt;id&gt;" or "whisper:&lt;id&gt;".</param>
    /// <param name="readUpTo">
    /// Send time (server clock) of the newest message shown; null marks
    /// everything up to the moment the server receives the push.
    /// </param>
    public Task RequestAsync(string key, DateTimeOffset? readUpTo = null)
    {
        Remember(key, readUpTo ?? UpToNow);
        return PushAsync(key);
    }

    /// <summary>
    /// Marks many conversations at once ("mark all as read"): one call per
    /// <see cref="MaxBatch"/> conversations when the server takes batches,
    /// single pushes otherwise.
    /// </summary>
    public async Task RequestManyAsync(IEnumerable<ReadStatePush> requests)
    {
        var keys = new List<string>();
        foreach (var request in requests)
        {
            Remember(request.Key, request.ReadUpTo ?? UpToNow);
            keys.Add(request.Key);
        }

        if (sendMany is null)
        {
            foreach (var key in keys)
            {
                await PushAsync(key);
            }

            return;
        }

        if (!isConnected())
        {
            _waiting.UnionWith(keys);
            return;
        }

        await SendBatchAsync(keys);
    }

    /// <summary>Sends what waited for the connection. Call once connected.</summary>
    public async Task FlushAsync()
    {
        if (sendMany is not null && _waiting.Count > 1 && isConnected())
        {
            var keys = _waiting.ToList();
            _waiting.Clear();
            await SendBatchAsync(keys);
            return;
        }

        foreach (var key in _waiting.ToArray())
        {
            if (!isConnected())
            {
                return;
            }

            _waiting.Remove(key);
            await PushAsync(key);
        }
    }

    public void Clear()
    {
        _waiting.Clear();
        _trailing.Clear();
        _lastSent.Clear();
        _requested.Clear();
    }

    private Task PushAsync(string key)
    {
        if (!_requested.ContainsKey(key))
        {
            return Task.CompletedTask;
        }

        if (!isConnected())
        {
            _waiting.Add(key);
            return Task.CompletedTask;
        }

        var now = _time.GetUtcNow();
        if (_lastSent.TryGetValue(key, out var last) && now - last < Throttle)
        {
            // One trailing push covers every request inside the window.
            return _trailing.Add(key)
                ? SendAfterAsync(key, Throttle - (now - last))
                : Task.CompletedTask;
        }

        return SendNowAsync(key, now);
    }

    private void Remember(string key, DateTimeOffset watermark)
    {
        if (!_requested.TryGetValue(key, out var existing) || watermark > existing)
        {
            _requested[key] = watermark;
        }
    }

    private async Task SendAfterAsync(string key, TimeSpan wait)
    {
        await _delay(wait);
        _trailing.Remove(key);

        // The wait was the throttle window; checking it again could schedule
        // the next wait synchronously (a delay that completes early) and
        // recurse without end.
        if (!_requested.ContainsKey(key))
        {
            return;
        }

        if (!isConnected())
        {
            _waiting.Add(key);
            return;
        }

        await SendNowAsync(key, _time.GetUtcNow());
    }

    private async Task SendNowAsync(string key, DateTimeOffset now)
    {
        var watermark = _requested[key];
        _requested.Remove(key);
        _lastSent[key] = now;
        _waiting.Remove(key);
        try
        {
            await send(key, watermark == UpToNow ? null : watermark);
        }
        catch (Exception exception)
        {
            // Lost with the connection: send again once it is back. Over the
            // server's rate limit: send again after the window. A request the
            // server refuses for good (e.g. a deleted room) is not retried.
            if (!isConnected())
            {
                Remember(key, watermark);
                _waiting.Add(key);
            }
            else if (isRateLimited?.Invoke(exception) == true)
            {
                Remember(key, watermark);
                if (_trailing.Add(key))
                {
                    await SendAfterAsync(key, Throttle);
                }
            }
        }
    }

    private async Task SendBatchAsync(IReadOnlyList<string> keys)
    {
        var now = _time.GetUtcNow();
        var batch = new List<ReadStatePush>(keys.Count);
        foreach (var key in keys)
        {
            if (!_requested.Remove(key, out var watermark))
            {
                continue;
            }

            _lastSent[key] = now;
            _waiting.Remove(key);
            batch.Add(new ReadStatePush(key, watermark == UpToNow ? null : watermark));
        }

        for (var offset = 0; offset < batch.Count; offset += MaxBatch)
        {
            var chunk = batch.GetRange(offset, Math.Min(MaxBatch, batch.Count - offset));
            try
            {
                await sendMany!(chunk);
            }
            catch (Exception exception)
            {
                var retry = !isConnected() || isRateLimited?.Invoke(exception) == true;
                if (!retry)
                {
                    continue;
                }

                foreach (var push in batch.Skip(offset))
                {
                    Remember(push.Key, push.ReadUpTo ?? UpToNow);
                    _waiting.Add(push.Key);
                }

                if (isConnected())
                {
                    await RetryWaitingAfterThrottleAsync();
                }

                return;
            }
        }
    }

    private async Task RetryWaitingAfterThrottleAsync()
    {
        if (_retryScheduled)
        {
            return;
        }

        _retryScheduled = true;
        try
        {
            await _delay(Throttle);
        }
        finally
        {
            _retryScheduled = false;
        }

        await FlushAsync();
    }
}

/// <summary>One read state for <see cref="ReadStatePusher"/>: conversation key and watermark (null: up to now).</summary>
public readonly record struct ReadStatePush(string Key, DateTimeOffset? ReadUpTo);

/// <summary>
/// Outgoing messages that the server has not confirmed yet, pending or
/// failed, per conversation ("room:&lt;id&gt;", "whisper:&lt;id&gt;"). They
/// used to exist only in the visible message list, so switching to another
/// conversation discarded a failed message together with its text and its
/// Retry action.
/// </summary>
public sealed class ConversationOutbox
{
    private readonly Dictionary<string, List<MessageViewModel>> _messages = new(StringComparer.Ordinal);

    public void Add(string conversation, MessageViewModel message)
    {
        if (!_messages.TryGetValue(conversation, out var list))
        {
            list = [];
            _messages[conversation] = list;
        }

        if (!list.Contains(message))
        {
            list.Add(message);
        }
    }

    /// <summary>The server stored the message with this client nonce.</summary>
    public void Confirm(string conversation, string? clientNonce)
    {
        if (clientNonce is null || !_messages.TryGetValue(conversation, out var list))
        {
            return;
        }

        list.RemoveAll(message => string.Equals(message.ClientNonce, clientNonce, StringComparison.Ordinal));
        if (list.Count == 0)
        {
            _messages.Remove(conversation);
        }
    }

    /// <summary>The user dropped a message that could not be sent.</summary>
    public void Remove(string conversation, MessageViewModel message)
    {
        if (_messages.TryGetValue(conversation, out var list) && list.Remove(message) && list.Count == 0)
        {
            _messages.Remove(conversation);
        }
    }

    public IReadOnlyList<MessageViewModel> For(string conversation) =>
        _messages.TryGetValue(conversation, out var list) ? list.ToArray() : [];

    public void Clear() => _messages.Clear();
}

public static class HistoryMerge
{
    /// <summary>
    /// The newest message the server has: what a conversation's preview in
    /// the list shows. Pending and failed messages stay in the message list
    /// with their Retry action, but the conversation does not hold them.
    /// </summary>
    public static MessageViewModel? NewestConfirmed(IEnumerable<MessageViewModel> shown) =>
        shown.LastOrDefault(message => !message.IsPending && !message.IsFailed);

    /// <summary>
    /// The list to show after loading the latest page of a conversation.
    /// </summary>
    /// <param name="loaded">The page from the server, oldest first.</param>
    /// <param name="shown">What the list shows now for this conversation.</param>
    /// <param name="shownBeforeLoad">
    /// IDs the list showed for this conversation when the load started. A
    /// message among them that the page lacks is gone from the server (e.g.
    /// deleted while this client was disconnected) and is dropped; only
    /// messages that arrived while the page was loading are kept.
    /// </param>
    /// <param name="outbox">Unconfirmed messages of this conversation.</param>
    public static List<MessageViewModel> Merge(
        IReadOnlyList<MessageViewModel> loaded,
        IEnumerable<MessageViewModel> shown,
        IReadOnlySet<Guid> shownBeforeLoad,
        IReadOnlyList<MessageViewModel> outbox)
    {
        var loadedIds = loaded.Select(message => message.Id).ToHashSet();
        var confirmedNonces = loaded
            .Where(message => message.ClientNonce is not null)
            .Select(message => message.ClientNonce!)
            .ToHashSet(StringComparer.Ordinal);

        var result = new List<MessageViewModel>(loaded);
        result.AddRange(shown
            .Where(message => !message.IsPending && !message.IsFailed)
            .Where(message => !loadedIds.Contains(message.Id) && !shownBeforeLoad.Contains(message.Id))
            .Where(message => message.ClientNonce is null || !confirmedNonces.Contains(message.ClientNonce))
            .OrderBy(message => message.SentAt));
        result.AddRange(outbox
            .Where(message => message.ClientNonce is null || !confirmedNonces.Contains(message.ClientNonce)));
        return result;
    }
}

/// <summary>
/// Keys of the per-conversation entries in the settings (drafts, local read
/// times). Room and whisper IDs are the same for every account on a server,
/// so the keys carry the account: the next account in the same profile does
/// not see the previous one's unsent drafts.
/// </summary>
public static class ConversationKeys
{
    public static string Scoped(Guid userId, string conversation) => $"{userId:N}/{conversation}";
}

/// <summary>
/// Quotes of end-to-end encrypted messages per conversation draft. A quote
/// holds the decrypted text; the shell refuses to send it unencrypted while
/// the quoted line is still in the text.
/// </summary>
/// <remarks>Not thread-safe; the shell uses it on the UI thread.</remarks>
public sealed class EncryptedQuoteTracker
{
    private readonly Dictionary<string, List<string>> _quotes = new(StringComparer.Ordinal);

    public void Remember(string conversation, string quotedLine)
    {
        if (!_quotes.TryGetValue(conversation, out var lines))
        {
            lines = [];
            _quotes[conversation] = lines;
        }

        if (!lines.Contains(quotedLine, StringComparer.Ordinal))
        {
            lines.Add(quotedLine);
        }
    }

    /// <summary>True while <paramref name="text"/> still contains one of the conversation's encrypted quotes.</summary>
    public bool Contains(string conversation, string text) =>
        _quotes.TryGetValue(conversation, out var lines) &&
        lines.Exists(line => text.Contains(line, StringComparison.Ordinal));

    /// <summary>The draft was sent or discarded.</summary>
    public void Forget(string conversation) => _quotes.Remove(conversation);

    public void Clear() => _quotes.Clear();
}

/// <summary>
/// A small set of recent ids, oldest dropped first: enough to remember a
/// delete for the moment its message is still on the way.
/// </summary>
/// <remarks>Not thread-safe; the shell uses it on the UI thread.</remarks>
public sealed class RecentIdSet(int capacity)
{
    private readonly HashSet<Guid> _ids = [];
    private readonly Queue<Guid> _order = new();

    public void Remember(Guid id)
    {
        if (!_ids.Add(id))
        {
            return;
        }

        _order.Enqueue(id);
        while (_order.Count > capacity && _order.TryDequeue(out var oldest))
        {
            _ids.Remove(oldest);
        }
    }

    /// <summary>True (once) when the id was remembered.</summary>
    public bool Consume(Guid id) => _ids.Remove(id);
}

/// <summary>
/// Checks what a server says about a conversation against what this client
/// asked for and knows. End-to-end encryption binds a message to its
/// conversation and its author; these checks keep the client from letting
/// the server choose both.
/// </summary>
/// <summary>
/// Edits that arrived for messages the list did not show: a history page was
/// on its way (its snapshot is older than the edit), or the message itself
/// had not arrived yet. They are applied when the message turns up. Without
/// it such a message kept its old text until the conversation was reloaded.
/// </summary>
/// <summary>
/// Reaction envelopes for encrypted messages the list does not show yet (one
/// still being opened, a page on its way); applied when the message turns up.
/// </summary>
/// <remarks>Not thread-safe; the shell uses it on the UI thread.</remarks>
public sealed class PendingSealedReactions(int capacity)
{
    private readonly Dictionary<Guid, List<EncryptedReactionUpdateDto>> _updates = [];
    private readonly Queue<Guid> _order = new();

    public void Remember(EncryptedReactionUpdateDto update)
    {
        if (!_updates.TryGetValue(update.MessageId, out var list))
        {
            while (_updates.Count >= capacity && _order.TryDequeue(out var oldest))
            {
                _updates.Remove(oldest);
            }

            list = [];
            _updates[update.MessageId] = list;
            _order.Enqueue(update.MessageId);
        }

        list.Add(update);
    }

    public bool TryTake(Guid messageId, out IReadOnlyList<EncryptedReactionUpdateDto> updates)
    {
        if (_updates.Remove(messageId, out var list))
        {
            updates = list;
            return true;
        }

        updates = [];
        return false;
    }
}

public sealed class PendingEdits(int capacity)
{
    private readonly Dictionary<Guid, (string Content, DateTimeOffset EditedAt)> _edits = [];
    private readonly Dictionary<Guid, Inferno.Shared.Crypto.E2eeWhisperPayload> _encrypted = [];
    private readonly Queue<Guid> _order = new();

    public void Remember(Guid messageId, string content, DateTimeOffset? editedAt)
    {
        if (editedAt is not { } at)
        {
            return;
        }

        if (_edits.TryGetValue(messageId, out var known))
        {
            if (at > known.EditedAt)
            {
                _edits[messageId] = (content, at);
            }

            return;
        }

        MakeRoom(messageId);
        _edits[messageId] = (content, at);
    }

    /// <summary>
    /// An opened edit of an encrypted message that is not shown yet; the
    /// highest revision is kept.
    /// </summary>
    public void RememberEncrypted(Guid messageId, Inferno.Shared.Crypto.E2eeWhisperPayload edit)
    {
        if (edit.Revision is not { } revision)
        {
            return;
        }

        if (_encrypted.TryGetValue(messageId, out var known))
        {
            if (revision > (known.Revision ?? 0))
            {
                _encrypted[messageId] = edit;
            }

            return;
        }

        MakeRoom(messageId);
        _encrypted[messageId] = edit;
    }

    /// <summary>The remembered encrypted edit of the message, if any (the message decides whether it is newer).</summary>
    public bool TryGetEncrypted(Guid messageId, out Inferno.Shared.Crypto.E2eeWhisperPayload edit) =>
        _encrypted.TryGetValue(messageId, out edit!);

    private void MakeRoom(Guid messageId)
    {
        if (_edits.ContainsKey(messageId) || _encrypted.ContainsKey(messageId))
        {
            return;
        }

        while (_edits.Count + _encrypted.Count >= capacity && _order.TryDequeue(out var oldest))
        {
            _edits.Remove(oldest);
            _encrypted.Remove(oldest);
        }

        _order.Enqueue(messageId);
    }

    /// <summary>
    /// The remembered edit of the message, if it is newer than the state the
    /// message was loaded in. Kept for the next load either way: the same
    /// page can be merged more than once.
    /// </summary>
    public bool TryGet(Guid messageId, DateTimeOffset? loadedEditedAt, out string content, out DateTimeOffset editedAt)
    {
        if (_edits.TryGetValue(messageId, out var edit) &&
            (loadedEditedAt is null || edit.EditedAt > loadedEditedAt))
        {
            (content, editedAt) = edit;
            return true;
        }

        content = string.Empty;
        editedAt = default;
        return false;
    }
}

/// <summary>
/// Reaction updates for messages the list did not show yet: an encrypted
/// message still being decrypted, or a history page on its way. Each update
/// is the message's full set of reactions, so the newest one per message is
/// kept and applied (once) when the message turns up. Before, such an update
/// was dropped and the reaction stayed missing until the conversation was
/// reloaded.
/// </summary>
/// <remarks>Not thread-safe; the shell uses it on the UI thread.</remarks>
public sealed class PendingReactions(int capacity)
{
    private readonly Dictionary<Guid, ReactionUpdateDto> _updates = [];
    private readonly Queue<Guid> _order = new();

    public int Count => _updates.Count;

    public void Remember(ReactionUpdateDto update)
    {
        if (_updates.ContainsKey(update.MessageId))
        {
            _updates[update.MessageId] = update;
            return;
        }

        while (_updates.Count >= capacity && _order.TryDequeue(out var oldest))
        {
            _updates.Remove(oldest);
        }

        _updates[update.MessageId] = update;
        _order.Enqueue(update.MessageId);

        // Taken entries leave their id behind in the queue; drop those
        // before the queue outgrows the set it orders.
        if (_order.Count > 2 * Math.Max(1, capacity))
        {
            var live = _order.Where(_updates.ContainsKey).Distinct().ToArray();
            _order.Clear();
            foreach (var id in live)
            {
                _order.Enqueue(id);
            }
        }
    }

    /// <summary>
    /// The newest update remembered for the message, removed from the set:
    /// applied once, it must not overwrite a newer state on a later load.
    /// </summary>
    public bool TryTake(Guid messageId, bool isWhisper, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out ReactionUpdateDto? update)
    {
        if (_updates.TryGetValue(messageId, out var found) && found.IsWhisper == isWhisper)
        {
            _updates.Remove(messageId);
            update = found;
            return true;
        }

        update = null;
        return false;
    }
}

/// <summary>
/// Lets something happen at most once per key and interval, e.g. asking the
/// server again for an account's device keys because a message names a
/// device the cached list lacks. Without it, every message of an unknown
/// device (a history page of them, or a server that names a new one each
/// time) cost a request of its own. Thread-safe; bounded in size.
/// </summary>
public sealed class RecheckThrottle<TKey>(TimeSpan interval, int capacity = 256, TimeProvider? timeProvider = null)
    where TKey : notnull
{
    private readonly Lock _gate = new();
    private readonly Dictionary<TKey, DateTimeOffset> _last = [];
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;

    /// <summary>True (and remembered) if <paramref name="key"/> may be checked now.</summary>
    public bool TryBegin(TKey key)
    {
        var now = _time.GetUtcNow();
        lock (_gate)
        {
            if (_last.TryGetValue(key, out var at) && now - at < interval)
            {
                return false;
            }

            if (_last.Count >= capacity)
            {
                foreach (var stale in _last.Where(pair => now - pair.Value >= interval).Select(pair => pair.Key).ToArray())
                {
                    _last.Remove(stale);
                }

                if (_last.Count >= capacity)
                {
                    _last.Remove(_last.MinBy(pair => pair.Value).Key);
                }
            }

            _last[key] = now;
            return true;
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _last.Clear();
        }
    }
}

public static class ConversationGuards
{
    /// <summary>
    /// A history page as asked for: only messages of that room. The client
    /// decrypts a message for the conversation the message itself names, so
    /// a server answering the request for room A with genuine encrypted
    /// messages from room B had them shown, verified and locked, in room A.
    /// </summary>
    public static MessagePageDto OnlyFrom(Guid channelId, MessagePageDto page) =>
        page with { Messages = OnlyFrom(channelId, page.Messages) };

    public static WhisperPageDto OnlyFrom(Guid conversationId, WhisperPageDto page) =>
        page with { Messages = OnlyFrom(conversationId, page.Messages) };

    public static IReadOnlyList<MessageDto> OnlyFrom(Guid channelId, IReadOnlyList<MessageDto> messages) =>
        messages.All(message => message.ChannelId == channelId)
            ? messages
            : [.. messages.Where(message => message.ChannelId == channelId)];

    public static IReadOnlyList<WhisperMessageDto> OnlyFrom(Guid conversationId, IReadOnlyList<WhisperMessageDto> messages) =>
        messages.All(message => message.ConversationId == conversationId)
            ? messages
            : [.. messages.Where(message => message.ConversationId == conversationId)];

    /// <summary>
    /// A whisper has exactly two possible authors. The signature of an
    /// encrypted message is checked against the keys of the author the
    /// server names: a server naming a third account (with keys of its own)
    /// had its message shown as a verified one in the middle of the
    /// conversation, under whatever name it sent along.
    /// </summary>
    public static bool IsWhisperParticipant(Guid authorId, Guid? selfId, Guid? otherUserId) =>
        (selfId is { } self && authorId == self) ||
        (otherUserId is { } other && authorId == other);
}

