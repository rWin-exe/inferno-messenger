using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Inferno.Shared;
using Inferno.Shared.Contracts;
using Inferno.Shared.Crypto;

namespace Inferno.Client.Services;

/// <summary>
/// The message protocol on the client. A message is encrypted once, under
/// this device's sender key for the conversation; the key itself goes to
/// every recipient device once, wrapped with ECDH and ML-KEM together, and
/// stays on the server in that form for devices that read later. There is
/// no other format: a recipient device without a KEM key its own signing
/// key vouches for gets nothing, and nothing is sent.
/// </summary>
public sealed partial class E2eeService
{
    /// <summary>Messages after which a sender key is replaced.</summary>
    internal const int SenderKeyMessages = 500;

    /// <summary>How long a sender key is written under at most.</summary>
    internal static readonly TimeSpan SenderKeyLifetime = TimeSpan.FromDays(7);

    /// <summary>
    /// Messages a stored sender key reserves ahead: the key store keeps the
    /// chain key that many positions on, so it is written once per that many
    /// messages, and a restart never uses a position twice.
    /// </summary>
    internal const int SenderKeyReservation = 32;

    internal static readonly TimeSpan MissingSenderKeyRetry = TimeSpan.FromSeconds(30);

    private const int SharesPerUpload = 128;
    private const int MaxOpenersPerQuery = 64;
    private const int MaxKeysPerQuery = 128;
    private const int MaxRememberedSenderKeys = 4096;

    public const string SenderKeyNotStoredText =
        "Der Schlüssel für diese Unterhaltung ließ sich nicht auf dem Server hinterlegen. Bitte versuche es noch einmal.";

    private readonly SemaphoreSlim _senderKeyGate = new(1, 1);
    private readonly Dictionary<Guid, OwnSenderKey> _ownSenderKeys = [];
    private readonly ConcurrentDictionary<SenderKeyId, ReceivedSenderKey> _receivedSenderKeys = new();
    private readonly ConcurrentDictionary<SenderKeyId, DateTimeOffset> _missingSenderKeys = new();
    private readonly ConcurrentDictionary<SenderKeyId, Task<ReceivedSenderKey?>> _senderKeyFetches = new();

    internal Func<DateTimeOffset> SenderKeyClock { get; set; } = () => DateTimeOffset.UtcNow;

    private readonly record struct SenderKeyId(Guid ConversationId, Guid DeviceId, Guid KeyId);

    /// <summary>A device that gets the sender key: certified by its account's identity, which covers both keys.</summary>
    private sealed record SealRecipient(Guid UserId, Guid DeviceId, string PublicKey, string KemPublicKey);

    /// <summary>A message that is ready to be encrypted: who gets it is decided, how is not.</summary>
    private sealed record SealRequest(
        string Kind,
        Guid ConversationId,
        Guid SenderId,
        string Payload,
        IReadOnlyList<SealRecipient> Recipients);

    private static SealRecipient OwnSealRecipient(LocalIdentity identity, Guid userId) =>
        new(userId, identity.DeviceId, identity.PublicKey, identity.KemPublicKey);

    private static SealRecipient SealRecipientOf(Guid userId, DeviceKeyDto key) =>
        new(userId, key.DeviceId, key.PublicKey, key.KemPublicKey);

    private static SealRecipient SealRecipientOf(ChannelDeviceKeyDto key) =>
        new(key.UserId, key.DeviceId, key.PublicKey, key.KemPublicKey);

    private async Task<string> SealAsync(SealRequest request, CancellationToken cancellationToken)
    {
        var identity = _identity
            ?? throw new E2eeException("Die Verschlüsselung ist auf diesem Gerät noch nicht bereit.");

        // A disappearing conversation gets keys of its own: bound as
        // ephemeral, never in the vault, replaced at least daily, so that
        // none of them outlives the messages it opens by much.
        var timer = ConversationTimer(request.ConversationId);
        if (timer > 0)
        {
            request = request with { Kind = E2eeV2Crypto.EphemeralKind(request.Kind) };
        }

        var lifetime = timer > 0 ? InfernoDisappearing.KeyLifetime(timer) : SenderKeyLifetime;
        await _senderKeyGate.WaitAsync(cancellationToken);
        try
        {
            var fingerprint = FingerprintOf(request.Recipients);
            var now = SenderKeyClock();
            if (!_ownSenderKeys.TryGetValue(request.ConversationId, out var key) &&
                RestoreOwnSenderKey(identity, request.ConversationId) is { } restored)
            {
                _ownSenderKeys[request.ConversationId] = key = restored;
            }

            if (key is null || !key.Fits(request, identity.DeviceId, fingerprint, now, lifetime) || !Reserve(identity, request.ConversationId, key))
            {
                // Someone joined, left or changed a device, or the key
                // has done its share: whoever is no recipient any more
                // holds the old key and must not read on with it.
                if (_ownSenderKeys.Remove(request.ConversationId, out var old))
                {
                    old.Clear();
                }

                key = await CreateSenderKeyAsync(request, identity, fingerprint, now, cancellationToken);
                _ownSenderKeys[request.ConversationId] = key;
                Reserve(identity, request.ConversationId, key);
            }

            var context = new E2eeSenderKeyContext(
                request.ConversationId, request.SenderId, identity.DeviceId, key.KeyId, request.Kind);
            var envelope = E2eeV2Crypto.Encrypt(
                request.Payload, context, identity.SigningPrivateKey, key.ChainKey, key.Counter);
            key.Advance();
            return envelope;
        }
        finally
        {
            _senderKeyGate.Release();
        }
    }

    /// <summary>
    /// The sender key of <paramref name="conversationId"/> as the key store
    /// kept it, going on at the position reserved last; null if there is
    /// none or it is unusable.
    /// </summary>
    private OwnSenderKey? RestoreOwnSenderKey(LocalIdentity identity, Guid conversationId)
    {
        lock (_storeGate)
        {
            if (!identity.SenderKeys.TryGetValue(conversationId, out var stored))
            {
                return null;
            }

            try
            {
                var chainKey = Convert.FromBase64String(stored.ChainKey);
                if (chainKey.Length == E2eeV2Crypto.ChainKeyLength && stored.Counter is >= 0 and < SenderKeyMessages)
                {
                    return new OwnSenderKey(
                        stored.KeyId,
                        identity.DeviceId,
                        stored.SenderId,
                        stored.Kind,
                        stored.Fingerprint,
                        stored.CreatedAt,
                        chainKey,
                        stored.Counter,
                        persisted: true);
                }
            }
            catch (FormatException)
            {
            }

            identity.SenderKeys.Remove(conversationId);
            return null;
        }
    }

    /// <summary>
    /// Makes sure the key store holds a position of <paramref name="key"/>
    /// beyond the one about to be used. False if that could not be written
    /// for a key the store already knows: going on could then use a
    /// position twice after a restart, so the key must not be used further.
    /// </summary>
    private bool Reserve(LocalIdentity identity, Guid conversationId, OwnSenderKey key)
    {
        if (key.Counter < key.Reserved)
        {
            return true;
        }

        var (reserved, chainKey) = key.Ahead(SenderKeyReservation);
        bool written;
        lock (_storeGate)
        {
            var now = SenderKeyClock();
            foreach (var stale in identity.SenderKeys
                         .Where(pair => now - pair.Value.CreatedAt >= SenderKeyLifetime || pair.Value.CreatedAt > now)
                         .Select(pair => pair.Key)
                         .ToArray())
            {
                identity.SenderKeys.Remove(stale);
            }

            identity.SenderKeys[conversationId] = key.ToStored(reserved, chainKey);
            written = _identityUserId is { } userId && ReferenceEquals(_identity, identity) && PersistIdentity(identity, userId);
        }

        CryptographicOperations.ZeroMemory(chainKey);
        if (written)
        {
            key.Reserved = reserved;
            key.Persisted = true;
            return true;
        }

        ClientLog.Warning("The sender key of {ConversationId} could not be kept in the key store.", conversationId);
        if (key.Persisted)
        {
            return false;
        }

        // Never stored: nothing could repeat a position after a restart.
        key.Reserved = int.MaxValue;
        return true;
    }

    private async Task<OwnSenderKey> CreateSenderKeyAsync(
        SealRequest request,
        LocalIdentity identity,
        string fingerprint,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var keyId = Guid.NewGuid();
        var root = E2eeV2Crypto.NewChainKey();
        var context = new E2eeSenderKeyContext(
            request.ConversationId, request.SenderId, identity.DeviceId, keyId, request.Kind);
        try
        {
            // One key exchange per device; with many members that is
            // worth keeping off the UI thread.
            var shares = await Task.Run(
                () => request.Recipients
                    .Select(recipient => new SenderKeyShareDto(
                        recipient.DeviceId,
                        E2eeV2Crypto.WrapSenderKey(
                            root, context, recipient.DeviceId, new HybridRecipient(recipient.PublicKey, recipient.KemPublicKey))))
                    .ToArray(),
                cancellationToken);

            // All of them, before the first message under the key: a
            // recipient that meets the message looks for its share once.
            foreach (var part in shares.Chunk(SharesPerUpload))
            {
                await api.PutSenderKeyAsync(
                    new PutSenderKeyRequest(request.ConversationId, identity.DeviceId, keyId, part, E2eeV2Crypto.IsEphemeralKind(request.Kind)),
                    cancellationToken);
            }
        }
        catch (Exception exception) when (exception is ApiException or CryptographicException or FormatException)
        {
            CryptographicOperations.ZeroMemory(root);
            ClientLog.Warning(
                exception,
                "The sender key for {ConversationId} could not be handed to {Count} devices.",
                request.ConversationId,
                request.Recipients.Count);
            throw new E2eeException(SenderKeyNotStoredText);
        }

        var ownId = new SenderKeyId(request.ConversationId, identity.DeviceId, keyId);
        var ephemeral = E2eeV2Crypto.IsEphemeralKind(request.Kind);
        RememberSenderKey(ownId, (byte[])root.Clone(), ephemeral);
        if (!ephemeral)
        {
            QueueVaultEntry(ownId, request.SenderId, request.Kind, root);
        }
        return new OwnSenderKey(keyId, identity.DeviceId, request.SenderId, request.Kind, fingerprint, now, root, 0, persisted: false);
    }

    /// <summary>Who can read under a key: the devices and the keys the sender key is wrapped for.</summary>
    private static string FingerprintOf(IReadOnlyList<SealRecipient> recipients)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var recipient in recipients.OrderBy(recipient => recipient.DeviceId))
        {
            hash.AppendData(recipient.UserId.ToByteArray());
            hash.AppendData(recipient.DeviceId.ToByteArray());
            Append(hash, recipient.PublicKey);
            Append(hash, recipient.KemPublicKey);
        }

        return Convert.ToBase64String(hash.GetHashAndReset());

        static void Append(IncrementalHash hash, string? value)
        {
            var bytes = Encoding.UTF8.GetBytes(value ?? string.Empty);
            hash.AppendData(BitConverter.GetBytes(bytes.Length));
            hash.AppendData(bytes);
        }
    }

    private async Task<string?> TryOpenWithSenderKeyAsync(
        E2eeV2Header header,
        string envelope,
        Guid conversationId,
        Guid senderUserId,
        string senderSigningPublicKey,
        string kind,
        CancellationToken cancellationToken)
    {
        var id = new SenderKeyId(conversationId, header.SenderDeviceId, header.KeyId);
        if (!_receivedSenderKeys.TryGetValue(id, out var key))
        {
            key = await FetchSenderKeyAsync(id, senderUserId, kind, cancellationToken);
            if (key is null)
            {
                return null;
            }
        }

        var chainKey = key.At(header.Counter);
        try
        {
            return E2eeV2Crypto.TryDecrypt(
                envelope,
                conversationId,
                senderUserId,
                header.SenderDeviceId,
                senderSigningPublicKey,
                chainKey,
                key.Ephemeral ? E2eeV2Crypto.EphemeralKind(kind) : kind);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(chainKey);
        }
    }

    /// <summary>
    /// Fetches the sender keys a page of history names in one request,
    /// instead of one request per key when the messages are opened.
    /// </summary>
    public Task PrepareSenderKeysAsync(IReadOnlyList<MessageDto> messages, CancellationToken cancellationToken = default) =>
        PrepareSenderKeysAsync(
            "room",
            messages.Select(message => (message.ChannelId, message.AuthorId, message.EncryptedContent)),
            cancellationToken);

    /// <inheritdoc cref="PrepareSenderKeysAsync(IReadOnlyList{MessageDto}, CancellationToken)"/>
    public Task PrepareSenderKeysAsync(IReadOnlyList<WhisperMessageDto> messages, CancellationToken cancellationToken = default) =>
        PrepareSenderKeysAsync(
            "whisper",
            messages.Select(message => (message.ConversationId, message.AuthorId, (string?)message.EncryptedContent)),
            cancellationToken);

    private async Task PrepareSenderKeysAsync(
        string kind,
        IEnumerable<(Guid ConversationId, Guid AuthorId, string? EncryptedContent)> messages,
        CancellationToken cancellationToken)
    {
        try
        {
            var identity = _identity;
            var now = SenderKeyClock();
            var wanted = new Dictionary<SenderKeyId, Guid>();
            foreach (var (conversationId, authorId, content) in messages)
            {
                if (E2eeV2Crypto.TryReadHeader(content) is { } header)
                {
                    var id = new SenderKeyId(conversationId, header.SenderDeviceId, header.KeyId);
                    if (!_receivedSenderKeys.ContainsKey(id) &&
                        !(_missingSenderKeys.TryGetValue(id, out var retryAt) && retryAt > now))
                    {
                        wanted[id] = authorId;
                    }
                }
            }

            // One key is fetched when its message is opened anyway.
            var openers = identity is null ? [] : SenderKeyOpeners(identity).Take(MaxOpenersPerQuery).ToArray();
            if (wanted.Count < 2 || openers.Length == 0)
            {
                return;
            }

            foreach (var conversation in wanted.GroupBy(item => item.Key.ConversationId))
            {
                foreach (var part in conversation.Chunk(MaxKeysPerQuery))
                {
                    var shares = await api.QuerySenderKeysAsync(
                        new SenderKeyQueryRequest(
                            conversation.Key,
                            [.. part.Select(item => new SenderKeyRef(item.Key.DeviceId, item.Key.KeyId))],
                            [.. openers.Select(opener => opener.DeviceId)]),
                        cancellationToken);
                    var answered = new HashSet<SenderKeyId>();
                    foreach (var share in shares)
                    {
                        var id = new SenderKeyId(conversation.Key, share.SenderDeviceId, share.KeyId);
                        answered.Add(id);
                        if (!wanted.TryGetValue(id, out var authorId) || _receivedSenderKeys.ContainsKey(id))
                        {
                            continue;
                        }

                        var context = new E2eeSenderKeyContext(
                            id.ConversationId, authorId, id.DeviceId, id.KeyId, share.Ephemeral ? E2eeV2Crypto.EphemeralKind(kind) : kind);
                        foreach (var opener in openers.Where(opener => opener.DeviceId == share.RecipientDeviceId))
                        {
                            if (E2eeV2Crypto.TryUnwrapSenderKey(
                                    share.Share, context, share.RecipientDeviceId, new HybridKeys(opener.PrivateKey, opener.KemPrivateKey)) is { } root)
                            {
                                if (!share.Ephemeral)
                                {
                                    QueueVaultEntry(id, authorId, kind, root);
                                }

                                RememberSenderKey(id, root, share.Ephemeral);
                                break;
                            }
                        }
                    }

                    // Keys without a share for this device (it came later)
                    // may be in the account's vault.
                    await TakeFromVaultAsync(
                        conversation.Key,
                        [.. part.Where(item => !answered.Contains(item.Key)).Select(item => (item.Key, item.Value))],
                        kind,
                        cancellationToken);

                    // What neither has is not asked for again with every
                    // message. A share that did not open is left to its
                    // message: the page may name a key under an author it
                    // does not belong to.
                    foreach (var (id, _) in part)
                    {
                        if (!answered.Contains(id) && !_receivedSenderKeys.ContainsKey(id))
                        {
                            _missingSenderKeys[id] = SenderKeyClock() + MissingSenderKeyRetry;
                        }
                    }
                }
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // Nothing is lost: each message still asks for its own key.
            ClientLog.Warning(exception, "The sender keys of a page of history could not be fetched together.");
        }
    }

    private async Task<ReceivedSenderKey?> FetchSenderKeyAsync(
        SenderKeyId id,
        Guid senderUserId,
        string kind,
        CancellationToken cancellationToken)
    {
        // A page of history under a key this device has no share of (it
        // was enrolled later) asks once, not once per message.
        if (_missingSenderKeys.TryGetValue(id, out var retryAt) && retryAt > SenderKeyClock())
        {
            return null;
        }

        var fetch = _senderKeyFetches.GetOrAdd(id, _ => FetchSenderKeyCoreAsync(id, senderUserId, kind));
        try
        {
            return await fetch.WaitAsync(cancellationToken);
        }
        finally
        {
            if (fetch.IsCompleted)
            {
                _senderKeyFetches.TryRemove(new KeyValuePair<SenderKeyId, Task<ReceivedSenderKey?>>(id, fetch));
            }
        }
    }

    private async Task<ReceivedSenderKey?> FetchSenderKeyCoreAsync(SenderKeyId id, Guid senderUserId, string kind)
    {
        try
        {
            var identity = _identity;
            var openers = identity is null ? [] : SenderKeyOpeners(identity).Take(MaxOpenersPerQuery).ToArray();
            if (openers.Length > 0)
            {
                // Not tied to the caller: several messages wait for this one answer.
                var shares = await api.QuerySenderKeysAsync(
                    new SenderKeyQueryRequest(
                        id.ConversationId,
                        [new SenderKeyRef(id.DeviceId, id.KeyId)],
                        [.. openers.Select(opener => opener.DeviceId)]),
                    CancellationToken.None);
                foreach (var share in shares.Where(share => share.SenderDeviceId == id.DeviceId && share.KeyId == id.KeyId))
                {
                    var context = new E2eeSenderKeyContext(
                        id.ConversationId, senderUserId, id.DeviceId, id.KeyId, share.Ephemeral ? E2eeV2Crypto.EphemeralKind(kind) : kind);
                    foreach (var opener in openers.Where(opener => opener.DeviceId == share.RecipientDeviceId))
                    {
                        // The share names what it is for; one made for
                        // another key, sender or conversation does not open,
                        // nor does an ephemeral one passed off as ordinary.
                        if (E2eeV2Crypto.TryUnwrapSenderKey(
                                share.Share, context, share.RecipientDeviceId, new HybridKeys(opener.PrivateKey, opener.KemPrivateKey)) is { } root)
                        {
                            if (!share.Ephemeral)
                            {
                                QueueVaultEntry(id, senderUserId, kind, root);
                            }

                            return RememberSenderKey(id, root, share.Ephemeral);
                        }
                    }
                }
            }

            // No share for this device (it came later): the account's vault.
            if (await TakeFromVaultAsync(id.ConversationId, [(id, senderUserId)], kind, CancellationToken.None) > 0 &&
                _receivedSenderKeys.TryGetValue(id, out var fromVault))
            {
                return fromVault;
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            ClientLog.Warning(
                exception,
                "Sender key {KeyId} of device {DeviceId} could not be fetched.",
                id.KeyId,
                id.DeviceId);
        }

        if (_missingSenderKeys.Count >= MaxRememberedSenderKeys)
        {
            _missingSenderKeys.Clear();
        }

        _missingSenderKeys[id] = SenderKeyClock() + MissingSenderKeyRetry;
        return null;
    }

    private ReceivedSenderKey RememberSenderKey(SenderKeyId id, byte[] root, bool ephemeral = false)
    {
        if (_receivedSenderKeys.Count >= MaxRememberedSenderKeys)
        {
            // Rarely reached; what is dropped is fetched again when needed.
            _receivedSenderKeys.Clear();
        }

        _missingSenderKeys.TryRemove(id, out _);
        return _receivedSenderKeys.GetOrAdd(id, new ReceivedSenderKey(root, ephemeral, SenderKeyClock()));
    }

    /// <summary>
    /// Forgets keys of disappearing conversations a day after they were
    /// opened. They are never written to disk; while their messages exist,
    /// the server still has their shares, and they are fetched again.
    /// </summary>
    public void ForgetOldEphemeralKeys()
    {
        var cutoff = SenderKeyClock() - InfernoDisappearing.MaxKeyLifetime;
        foreach (var (id, key) in _receivedSenderKeys)
        {
            if (key.Ephemeral && key.RememberedAt < cutoff && _receivedSenderKeys.TryRemove(new KeyValuePair<SenderKeyId, ReceivedSenderKey>(id, key)))
            {
                key.Clear();
            }
        }
    }

    /// <summary>Another account or another device key: nothing of the previous one is kept in memory.</summary>
    private async Task ResetSenderKeysAsync()
    {
        await _senderKeyGate.WaitAsync();
        try
        {
            foreach (var key in _ownSenderKeys.Values)
            {
                key.Clear();
            }

            _ownSenderKeys.Clear();
        }
        finally
        {
            _senderKeyGate.Release();
        }

        _receivedSenderKeys.Clear();
        _missingSenderKeys.Clear();
    }

    /// <summary>This device's key for one conversation, at the position of its next message.</summary>
    private sealed class OwnSenderKey(
        Guid keyId,
        Guid deviceId,
        Guid senderId,
        string kind,
        string fingerprint,
        DateTimeOffset createdAt,
        byte[] chainKey,
        int counter,
        bool persisted)
    {
        public Guid KeyId { get; } = keyId;
        public byte[] ChainKey { get; private set; } = chainKey;
        public int Counter { get; private set; } = counter;

        /// <summary>The position the key store holds: every position below it may have been used.</summary>
        public int Reserved { get; set; } = counter;

        /// <summary>The key store knows this key.</summary>
        public bool Persisted { get; set; } = persisted;

        public bool Fits(SealRequest request, Guid currentDeviceId, string currentFingerprint, DateTimeOffset now, TimeSpan lifetime) =>
            deviceId == currentDeviceId &&
            senderId == request.SenderId &&
            string.Equals(kind, request.Kind, StringComparison.Ordinal) &&
            string.Equals(fingerprint, currentFingerprint, StringComparison.Ordinal) &&
            Counter < SenderKeyMessages &&
            now >= createdAt &&
            now - createdAt < lifetime;

        public void Advance()
        {
            var next = E2eeV2Crypto.ChainKeyAt(ChainKey, 1);
            CryptographicOperations.ZeroMemory(ChainKey);
            ChainKey = next;
            Counter++;
        }

        /// <summary>The position <paramref name="steps"/> ahead and the chain key there.</summary>
        public (int Counter, byte[] ChainKey) Ahead(int steps) =>
            (Counter + steps, E2eeV2Crypto.ChainKeyAt(ChainKey, steps));

        public StoredSenderKey ToStored(int reserved, byte[] reservedChainKey) => new()
        {
            KeyId = KeyId,
            SenderId = senderId,
            Kind = kind,
            Fingerprint = fingerprint,
            CreatedAt = createdAt,
            Counter = reserved,
            ChainKey = Convert.ToBase64String(reservedChainKey)
        };

        public void Clear() => CryptographicOperations.ZeroMemory(ChainKey);
    }

    /// <summary>
    /// An own sender key as the key store keeps it: the chain key at a
    /// position no message has used yet (<see cref="Counter"/>), never an
    /// earlier one.
    /// </summary>
    private sealed class StoredSenderKey
    {
        public Guid KeyId { get; set; }
        public Guid SenderId { get; set; }
        public string Kind { get; set; } = string.Empty;
        public string Fingerprint { get; set; } = string.Empty;
        public DateTimeOffset CreatedAt { get; set; }
        public int Counter { get; set; }
        public string ChainKey { get; set; } = string.Empty;
    }

    /// <summary>
    /// A sender key as its share delivered it: the start of the chain. The
    /// last position is remembered, since messages mostly arrive in order.
    /// </summary>
    private sealed class ReceivedSenderKey
    {
        private readonly Lock _gate = new();
        private readonly byte[] _root;
        private byte[] _latest;
        private int _latestCounter;

        public ReceivedSenderKey(byte[] root, bool ephemeral, DateTimeOffset rememberedAt)
        {
            _root = root;
            _latest = root;
            Ephemeral = ephemeral;
            RememberedAt = rememberedAt;
        }

        /// <summary>A key of a disappearing conversation (bound as such in its share).</summary>
        public bool Ephemeral { get; }

        public DateTimeOffset RememberedAt { get; }

        public void Clear()
        {
            lock (_gate)
            {
                CryptographicOperations.ZeroMemory(_root);
                if (!ReferenceEquals(_latest, _root))
                {
                    CryptographicOperations.ZeroMemory(_latest);
                }
            }
        }

        public byte[] At(int counter)
        {
            lock (_gate)
            {
                if (counter < _latestCounter)
                {
                    return E2eeV2Crypto.ChainKeyAt(_root, counter);
                }

                var next = E2eeV2Crypto.ChainKeyAt(_latest, counter - _latestCounter);
                _latest = next;
                _latestCounter = counter;
                return (byte[])next.Clone();
            }
        }
    }
}
