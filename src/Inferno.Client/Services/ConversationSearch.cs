using System.Globalization;
using Inferno.Client.Models;

namespace Inferno.Client.Services;

/// <summary>
/// Search in an encrypted conversation (a whisper, a private room) on this
/// device. The server holds only envelopes there, so the history is loaded
/// page by page, newest first, opened here and searched here; neither the
/// query nor a decrypted word leaves the device. What was opened is kept
/// for further queries while the search is open, and only in memory.
/// </summary>
/// <remarks>Not thread-safe; the search view model uses it on the UI thread.</remarks>
public sealed class ConversationSearch(ConversationSearch.PageLoader loadOlder)
{
    /// <summary>One opened message.</summary>
    /// <param name="FileNames">The real names of its attachments, as the sender signed them.</param>
    public sealed record Entry(
        Guid MessageId,
        DateTimeOffset SentAt,
        string AuthorName,
        string AuthorAccent,
        string Text,
        IReadOnlyList<string> FileNames);

    /// <summary>A position in the history: the oldest message loaded so far.</summary>
    public readonly record struct Cursor(DateTimeOffset SentAt, Guid MessageId);

    /// <summary>
    /// One page older than the cursor (the newest page without one): the
    /// messages that could be opened, how many the page held, the cursor of
    /// its oldest message (opened or not) and whether there are older ones.
    /// </summary>
    public sealed record Page(IReadOnlyList<Entry> Entries, int Examined, Cursor? Oldest, bool HasMore);

    public delegate Task<Page> PageLoader(Cursor? before, CancellationToken cancellationToken);

    private readonly List<Entry> _entries = [];
    private Cursor? _oldest;

    /// <summary>How many messages were looked at, opened or not.</summary>
    public int Examined { get; private set; }

    /// <summary>The whole history has been loaded.</summary>
    public bool IsComplete { get; private set; }

    /// <summary>The hits among what is loaded, newest first.</summary>
    public IReadOnlyList<Entry> Find(string query)
    {
        var terms = Terms(query);
        return terms.Length == 0 ? [] : [.. _entries.Where(entry => Matches(entry, terms))];
    }

    /// <summary>
    /// Loads and opens the next older page. Returns the hits for
    /// <paramref name="query"/> in it, newest first.
    /// </summary>
    public async Task<IReadOnlyList<Entry>> LoadOlderAsync(string query, CancellationToken cancellationToken)
    {
        if (IsComplete)
        {
            return [];
        }

        var page = await loadOlder(_oldest, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();

        // A page that does not move the cursor back would be loaded forever.
        if (page.Oldest is not { } oldest ||
            (_oldest is { } previous && (oldest.MessageId == previous.MessageId || oldest.SentAt > previous.SentAt)))
        {
            IsComplete = true;
            return [];
        }

        _oldest = oldest;
        IsComplete = !page.HasMore;
        Examined += page.Examined;
        var known = _entries.Select(entry => entry.MessageId).ToHashSet();
        var added = page.Entries
            .Where(entry => known.Add(entry.MessageId))
            .OrderByDescending(entry => entry.SentAt)
            .ThenByDescending(entry => entry.MessageId)
            .ToArray();
        _entries.AddRange(added);

        var terms = Terms(query);
        return terms.Length == 0 ? [] : [.. added.Where(entry => Matches(entry, terms))];
    }

    /// <summary>Forgets everything opened (the search was closed).</summary>
    public void Clear()
    {
        _entries.Clear();
        _oldest = null;
        Examined = 0;
        IsComplete = false;
    }

    /// <summary>
    /// Every word of the query occurs in the text or in an attachment's
    /// name, regardless of case and accents: a search for muller finds Müller.
    /// </summary>
    public static bool Matches(Entry entry, IReadOnlyList<string> terms) =>
        terms.All(term => Contains(entry.Text, term) || entry.FileNames.Any(name => Contains(name, term)));

    public static string[] Terms(string query) =>
        query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static bool Contains(string text, string term) =>
        CultureInfo.InvariantCulture.CompareInfo.IndexOf(
            text,
            term,
            CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace | CompareOptions.IgnoreWidth) >= 0;
}

/// <summary>
/// The history pages <see cref="ConversationSearch"/> searches: loaded from
/// the server and opened here, like the conversation itself.
/// </summary>
public static class ConversationSearchPages
{
    /// <summary>The pages of a private room, opened on this device.</summary>
    public static ConversationSearch.PageLoader ForRoom(InfernoApiClient api, E2eeService e2ee, AppSession session, Guid channelId) =>
        async (before, cancellationToken) =>
    {
        // As many as the server hands out at once.
        var size = session.Limits.MessagePageSize;
        var page = await api.GetMessagesAsync(channelId, before?.SentAt, size, cancellationToken, before?.MessageId);
        var sealedMessages = page.Messages.Where(message => MessageEncryption.IsClaimed(message.EncryptedContent)).ToArray();
        await e2ee.PrepareSenderKeysAsync(sealedMessages, cancellationToken);
        var entries = new List<ConversationSearch.Entry>();
        foreach (var message in sealedMessages)
        {
            var payload = await e2ee.TryDecryptRoomMessageAsync(
                channelId,
                message.AuthorId,
                message.EncryptedContent!,
                message.ClientNonce,
                message.SentAt,
                message.Attachments,
                cancellationToken);
            if (payload is { IsMessage: true })
            {
                entries.Add(new ConversationSearch.Entry(
                    message.Id,
                    message.SentAt,
                    message.AuthorName,
                    message.AuthorAccent,
                    payload.Text,
                    [.. E2eeService.AttachmentsOf(payload, message.Attachments).Select(attachment => attachment.FileName)]));
            }
        }

        // Pages come oldest first: the first message is the next cursor.
        var oldest = page.Messages.FirstOrDefault();
        return new ConversationSearch.Page(
            entries,
            page.Messages.Count,
            oldest is null ? null : new ConversationSearch.Cursor(oldest.SentAt, oldest.Id),
            page.HasMore);
    };

    /// <summary>The pages of a whisper, opened on this device.</summary>
    public static ConversationSearch.PageLoader ForWhisper(
        InfernoApiClient api,
        E2eeService e2ee,
        AppSession session,
        Guid conversationId,
        Guid peerId) =>
        async (before, cancellationToken) =>
    {
        var size = session.Limits.MessagePageSize;
        var page = await api.GetWhisperMessagesAsync(conversationId, before?.SentAt, size, cancellationToken, before?.MessageId);

        // Only the two participants can have written in a whisper.
        var self = session.User?.Id;
        var theirs = page.Messages.Where(message => message.AuthorId == peerId || message.AuthorId == self).ToArray();
        await e2ee.PrepareSenderKeysAsync(theirs, cancellationToken);
        var entries = new List<ConversationSearch.Entry>();
        foreach (var message in theirs)
        {
            var payload = await e2ee.TryDecryptWhisperAsync(
                conversationId,
                message.AuthorId,
                message.EncryptedContent,
                message.ClientNonce,
                message.SentAt,
                message.Attachments,
                cancellationToken);
            if (payload is { IsMessage: true })
            {
                entries.Add(new ConversationSearch.Entry(
                    message.Id,
                    message.SentAt,
                    message.AuthorName,
                    message.AuthorAccent,
                    payload.Text,
                    [.. E2eeService.AttachmentsOf(payload, message.Attachments).Select(attachment => attachment.FileName)]));
            }
        }

        var oldest = page.Messages.FirstOrDefault();
        return new ConversationSearch.Page(
            entries,
            page.Messages.Count,
            oldest is null ? null : new ConversationSearch.Cursor(oldest.SentAt, oldest.Id),
            page.HasMore);
    };
}
