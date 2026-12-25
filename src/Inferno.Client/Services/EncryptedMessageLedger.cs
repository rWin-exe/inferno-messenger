using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Inferno.Client.Services;

/// <summary>
/// Remembers which message each encrypted envelope arrived as. The sender
/// signs a nonce into every envelope, and an honest server stores each
/// (author, nonce) once per conversation. The same envelope under another
/// message id is therefore the server handing an old message out again as a
/// new one. Comparing with the loaded list alone missed it whenever the
/// original was not on screen: an older page, another conversation, or a
/// message deleted since.
/// </summary>
/// <remarks>
/// Kept on disk for <see cref="Retention"/> (at most <see cref="Capacity"/>
/// envelopes), so it also holds across restarts. Only a hash of account,
/// conversation, author and nonce is stored, with the message id.
/// Thread-safe.
/// </remarks>
public sealed class EncryptedMessageLedger
{
    public static readonly TimeSpan Retention = TimeSpan.FromDays(30);
    public const int Capacity = 50_000;

    private static readonly TimeSpan SaveDelay = TimeSpan.FromSeconds(2);

    private readonly Lock _gate = new();
    private readonly IMessageLedgerStore? _store;
    private readonly TimeProvider _time;
    private Dictionary<string, (Guid MessageId, long SeenAtUnixMs)>? _entries;
    private int _savePending;

    public EncryptedMessageLedger(IMessageLedgerStore? store = null, TimeProvider? timeProvider = null)
    {
        _store = store;
        _time = timeProvider ?? TimeProvider.System;
    }

    /// <summary>
    /// True when the envelope (<paramref name="nonce"/> of
    /// <paramref name="authorId"/> in <paramref name="conversation"/>) was
    /// seen before as a different message. Otherwise it is remembered as
    /// <paramref name="messageId"/>.
    /// </summary>
    public bool IsReplay(Guid accountId, string conversation, Guid authorId, string nonce, Guid messageId)
    {
        var key = Key(accountId, conversation, authorId, nonce);
        var now = _time.GetUtcNow().ToUnixTimeMilliseconds();
        bool changed;
        lock (_gate)
        {
            var entries = EnsureLoadedLocked();
            if (entries.TryGetValue(key, out var seen) && now - seen.SeenAtUnixMs < (long)Retention.TotalMilliseconds)
            {
                if (seen.MessageId != messageId)
                {
                    return true;
                }

                // Seen again as itself: keep it for another retention period,
                // but write that down only now and then.
                changed = now - seen.SeenAtUnixMs > (long)TimeSpan.FromDays(1).TotalMilliseconds;
                if (changed)
                {
                    entries[key] = (messageId, now);
                }
            }
            else
            {
                if (entries.Count >= Capacity)
                {
                    TrimLocked(entries, now);
                }

                entries[key] = (messageId, now);
                changed = true;
            }
        }

        if (changed)
        {
            ScheduleSave();
        }

        return false;
    }

    public int Count
    {
        get
        {
            lock (_gate)
            {
                return EnsureLoadedLocked().Count;
            }
        }
    }

    internal static string Key(Guid accountId, string conversation, Guid authorId, string nonce) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
            $"inferno-envelope-v1\n{accountId:N}\n{conversation}\n{authorId:N}\n{nonce}")))[..32];

    private Dictionary<string, (Guid MessageId, long SeenAtUnixMs)> EnsureLoadedLocked()
    {
        if (_entries is not null)
        {
            return _entries;
        }

        _entries = new Dictionary<string, (Guid, long)>(StringComparer.Ordinal);
        var cutoff = _time.GetUtcNow().ToUnixTimeMilliseconds() - (long)Retention.TotalMilliseconds;
        foreach (var entry in _store?.Load() ?? [])
        {
            if (entry.SeenAtUnixMs > cutoff && entry.Key.Length == 32)
            {
                _entries[entry.Key] = (entry.MessageId, entry.SeenAtUnixMs);
            }
        }

        return _entries;
    }

    /// <summary>Drops expired entries, then the oldest tenth.</summary>
    private static void TrimLocked(Dictionary<string, (Guid MessageId, long SeenAtUnixMs)> entries, long now)
    {
        var cutoff = now - (long)Retention.TotalMilliseconds;
        foreach (var expired in entries.Where(pair => pair.Value.SeenAtUnixMs <= cutoff).Select(pair => pair.Key).ToArray())
        {
            entries.Remove(expired);
        }

        if (entries.Count < Capacity)
        {
            return;
        }

        foreach (var oldest in entries.OrderBy(pair => pair.Value.SeenAtUnixMs).Take(Capacity / 10).Select(pair => pair.Key).ToArray())
        {
            entries.Remove(oldest);
        }
    }

    private void ScheduleSave()
    {
        if (_store is null || Interlocked.Exchange(ref _savePending, 1) == 1)
        {
            return;
        }

        // One write for a burst (a history page), off the caller's thread.
        _ = Task.Run(async () =>
        {
            await Task.Delay(SaveDelay);
            Volatile.Write(ref _savePending, 0);
            SaveNow();
        });
    }

    /// <summary>Writes the current state (also used by tests).</summary>
    internal void SaveNow()
    {
        if (_store is null)
        {
            return;
        }

        MessageLedgerEntry[] snapshot;
        lock (_gate)
        {
            snapshot = [.. EnsureLoadedLocked().Select(pair => new MessageLedgerEntry(pair.Key, pair.Value.MessageId, pair.Value.SeenAtUnixMs))];
        }

        _store.Save(snapshot);
    }
}

public sealed record MessageLedgerEntry(string Key, Guid MessageId, long SeenAtUnixMs);

public interface IMessageLedgerStore
{
    IReadOnlyList<MessageLedgerEntry> Load();

    void Save(IReadOnlyList<MessageLedgerEntry> entries);
}

public sealed class MessageLedgerFileStore(AppPaths paths) : IMessageLedgerStore
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly Lock _writeGate = new();
    private readonly string _path = Path.Combine(paths.ConfigDirectory, "e2ee-seen-envelopes.json");

    public IReadOnlyList<MessageLedgerEntry> Load()
    {
        try
        {
            return File.Exists(_path)
                ? JsonSerializer.Deserialize<MessageLedgerEntry[]>(File.ReadAllText(_path), JsonOptions) ?? []
                : [];
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            ClientLog.Warning(exception, "Could not read the record of encrypted messages; starting without it.");
            return [];
        }
    }

    public void Save(IReadOnlyList<MessageLedgerEntry> entries)
    {
        lock (_writeGate)
        {
            try
            {
                paths.WritePrivateFile(_path, JsonSerializer.Serialize(entries, JsonOptions));
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                ClientLog.Warning(exception, "Could not save the record of encrypted messages.");
            }
        }
    }
}
