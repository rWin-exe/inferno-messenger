using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Inferno.Client.Localization;
using Inferno.Client.Services.Keychain;
using Inferno.Shared;
using Inferno.Shared.Contracts;
using Inferno.Shared.Crypto;

namespace Inferno.Client.Services;

public sealed record E2eeAttachmentRegistration(Guid ConversationId, E2eeFileInfo Info);

public sealed partial class E2eeService(
    InfernoApiClient api,
    AppSession session,
    AppPaths paths) : IVoiceE2eeCrypto
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true
    };

    // The message payload is encrypted, never read by a person, and has to
    // fit into the envelope: no indentation, no empty fields, and non-ASCII
    // text as it is. The default encoder writes every umlaut, Cyrillic or CJK
    // character and every emoji as \uXXXX, up to six times its size.
    private static readonly JsonSerializerOptions PayloadJsonOptions = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    internal static string SerializePayload(E2eeWhisperPayload payload) =>
        JsonSerializer.Serialize(payload, PayloadJsonOptions);
    internal const string StorePurpose = "inferno-device-keys";

    /// <summary>The key store was read unsealed: written before there was a keychain.</summary>
    private bool _storeIsPlain;
    private readonly SemaphoreSlim _initLock = new(1, 1);
    private readonly Dictionary<Guid, (DateTimeOffset ExpiresAt, IReadOnlyList<DeviceKeyDto> Keys)> _historyKeyCache = [];

    // A device the cached key list lacks is looked up again once a minute at
    // most: a page of its messages used to cost a request per message.
    private readonly RecheckThrottle<(Guid User, Guid Device)> _unknownSenderRechecks = new(TimeSpan.FromMinutes(1));

    private readonly EncryptedMessageLedger _seenEnvelopes = new(new MessageLedgerFileStore(paths));
    private readonly Dictionary<Guid, E2eeAttachmentRegistration> _fileKeys = [];
    private LocalIdentity? _identity;
    private Guid? _identityUserId;
    private bool _initialized;
    private bool _registering;

    public bool IsReady => _identity is not null;
    public Guid? DeviceId => _identity?.DeviceId;
    public Guid? LocalUserId => session.User?.Id;
    public string DeviceName => _identity?.Name ?? "—";
    public string? LastError { get; private set; }
    public bool LastRegistrationSucceeded { get; private set; }
    public string Fingerprint => _identity is null
        ? "—"
        : FormatFingerprint(E2eeCrypto.GetFingerprint(_identity.PublicKey));

    /// <summary>
    /// Earlier enrolments of this device. Generous, because dropping one
    /// makes the messages addressed to it unreadable for good.
    /// </summary>
    private const int MaxRetiredIdentities = 64;

    private readonly Lock _storeGate = new();
    private DeviceKeyLedger _ledger = new();

    /// <summary>
    /// Raised when a device was seen that the user has not accepted yet, and
    /// again once nothing is pending any more.
    /// </summary>
    public event Action? DeviceKeyChangesPending;

    /// <inheritdoc />
    public event Action? DeviceKeysAccepted;

    /// <summary>Accounts with devices that were seen but are not accepted yet.</summary>
    public IReadOnlyCollection<Guid> PendingDeviceChanges => _ledger.PendingUsers;

    public const string DevicesChangedText =
        "Die Sicherheitsnummer in diesem Gespräch hat sich geändert. Vergleiche sie und bestätige die Änderung, bevor du weiterschreibst.";

    public const string IdentityChangedText =
        "Diese Nachricht kommt unter einer neuen Konto-Identität. Vergleiche die Sicherheitsnummer und bestätige die Änderung, um sie zu lesen.";

    public const string UncertifiedSenderText =
        "Nicht angezeigt: Das Gerät, von dem diese Nachricht kommt, ist von seinem Konto nicht bestätigt.";

    /// <summary>
    /// The user has looked at the change (and ideally compared the safety
    /// number): the devices seen so far become accepted.
    /// </summary>
    public bool AcceptPendingDeviceChanges()
    {
        if (!_ledger.AcceptPending())
        {
            return false;
        }

        // What the user just confirmed is on disk before anything else
        // happens; the first look at an account can wait a moment. For a
        // verified contact the account's other devices learn of it shortly.
        PersistKnownDevices();
        NoteVerificationsChanged();
        _historyKeyCache.Clear();
        ForgetSendKeys();
        _unknownSenderRechecks.Clear();
        DeviceKeysAccepted?.Invoke();
        return true;
    }

    private static DeviceKeyRef Ref(DeviceKeyDto key) => new(
        key.DeviceId,
        key.PublicKey,
        key.SigningPublicKey,
        key.KemPublicKey,
        key.AccountIdentityKey,
        key.IdentitySignature,
        key.RevokedAt is not null);

    private static DeviceKeyRef Ref(ChannelDeviceKeyDto key) => new(
        key.DeviceId,
        key.PublicKey,
        key.SigningPublicKey,
        key.KemPublicKey,
        key.AccountIdentityKey,
        key.IdentitySignature);

    /// <summary>The keys the ledger lets this device encrypt for (see <see cref="DeviceKeyLedger.Usable"/>).</summary>
    private T[] Usable<T>(Guid userId, IEnumerable<T> keys, Func<T, DeviceKeyRef> refOf)
    {
        var list = keys.ToArray();
        var usable = _ledger.Usable(userId, list.Select(refOf)).ToHashSet();
        return list.Where(key => usable.Contains(refOf(key))).ToArray();
    }

    /// <summary>
    /// Refuses to encrypt while one of the accounts has a device that was
    /// not accepted. Every account is looked at, so that one confirmation
    /// covers them all.
    /// </summary>
    private void EnsureAccepted(IEnumerable<(Guid UserId, IEnumerable<DeviceKeyRef> Keys)> accounts)
    {
        var accepted = true;
        foreach (var (userId, keys) in accounts)
        {
            accepted &= _ledger.Check(userId, keys);
        }

        if (!accepted)
        {
            throw new E2eeException(DevicesChangedText);
        }
    }

    private void AttachLedger(LocalIdentity identity)
    {
        _ledger = new DeviceKeyLedger(
            identity.KnownIdentities,
            identity.Verifications.ToDictionary(pair => pair.Key, pair => pair.Value.ToEntry()));
        _ledger.SnapshotChanged += QueuePersistKnownDevices;
        _ledger.PendingChanged += () => DeviceKeyChangesPending?.Invoke();
        _ledger.VerificationChanged += () => ContactVerificationChanged?.Invoke();
        if (_identityUserId is { } self && identity.AccountIdentityPublicKey is { } held && identity.AccountIdentityPrivateKey is not null)
        {
            _ledger.SetOwnIdentity(self, held);
        }

        // Another account (or the same one read again): what is verified
        // comes from this ledger now.
        ContactVerificationChanged?.Invoke();
    }

    /// <summary>
    /// Puts what the ledger remembers, the accepted identities and the
    /// verifications, into <paramref name="identity"/> before it is written.
    /// </summary>
    private void RememberLedgerIn(LocalIdentity identity)
    {
        var (accepted, verifications) = _ledger.Snapshot();
        identity.KnownIdentities = accepted;
        identity.Verifications = verifications.ToDictionary(pair => pair.Key, pair => StoredVerification.Of(pair.Value));
    }

    private int _persistQueued;

    /// <summary>
    /// Saves the accepted (and verified) identities shortly afterwards, once
    /// for everything that changed meanwhile. Loading a room introduces one
    /// account after the other; a write to disk for each (flushed, on the
    /// calling thread) made the list stutter.
    /// </summary>
    private void QueuePersistKnownDevices()
    {
        if (Interlocked.Exchange(ref _persistQueued, 1) == 1)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromMilliseconds(300));
            PersistKnownDevices();
        });
    }

    private void PersistKnownDevices()
    {
        // Only once per queueing: a save that ran meanwhile
        // (FlushPendingAsync) leaves nothing for the queued one to do.
        if (Interlocked.Exchange(ref _persistQueued, 0) == 0)
        {
            return;
        }

        try
        {
            lock (_storeGate)
            {
                if (_identity is not { } identity || _identityUserId is not { } userId)
                {
                    return;
                }

                RememberLedgerIn(identity);
                PersistIdentity(identity, userId);
            }
        }
        catch (Exception exception)
        {
            ClientLog.Warning(exception, "Could not save the accepted device keys.");
        }
    }

    /// <summary>
    /// Saves at once what is waiting to be saved a moment later: the accepted
    /// devices, verifications the vault does not hold yet, and the sender
    /// keys queued for the account vault. Called when the app exits or goes
    /// to the background; a key that waited in the queue was lost, and a
    /// device added later could not read what was sent with it.
    /// </summary>
    public async Task FlushPendingAsync(CancellationToken cancellationToken = default)
    {
        PersistKnownDevices();
        if (_verificationsUnsent)
        {
            try
            {
                await SyncVerificationsAsync(cancellationToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                ClientLog.Warning(exception, "Could not hand the verifications to the account vault.");
            }
        }

        if (_vaultQueue.IsEmpty)
        {
            return;
        }

        try
        {
            await FlushVaultEntriesAsync().WaitAsync(cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            ClientLog.Warning(exception, "Could not hand the queued sender keys to the account vault.");
        }
    }

    /// <summary>
    /// After <see cref="FlushPendingAsync"/> at exit: nothing is written to the
    /// key store any more, by work that was still under way either.
    /// </summary>
    public void StopWriting() => _stopped = true;

    private volatile bool _stopped;

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        // Read the record of seen envelopes now, off the UI thread, rather
        // than with the first encrypted message of the history.
        _ = Task.Run(() => _seenEnvelopes.Count, CancellationToken.None);

        ForgetSendKeys();
        ResetDevicePairing();
        await _initLock.WaitAsync(cancellationToken);
        try
        {
            var userId = session.User?.Id;
            if (userId is null)
            {
                return;
            }

            if (_initialized && _identity is not null && _identityUserId == userId)
            {
                return;
            }

            _initialized = false;
            _identity = null;
            _identityUserId = userId;
            await ResetSenderKeysAsync();
            LocalKeyStore store;
            try
            {
                store = LoadStore();
            }
            catch (KeyStoreUnreadableException exception)
            {
                // Nothing is created in its place: a new device key would
                // make this a new device, and the keys in the file (the only
                // way to read what was sent to it) would be forgotten.
                ClientLog.Error(exception, "Could not load the E2EE device keys; nothing is created in their place.");
                LastError = AppLocalization.Translate(KeyStoreUnreadableText);
                SetKeyStoreProblem(KeyStoreProblem.Unreadable);
                return;
            }

            var key = userId.Value.ToString("D");
            if (!store.Users.TryGetValue(key, out var identity))
            {
                identity = CreateIdentity();
                store.Users[key] = identity;
                if (!SaveStore(store))
                {
                    // Not registered: a key that is gone when the client
                    // exits would receive messages nobody can read later.
                    LastError = AppLocalization.Translate(KeyStoreNotWritableText);
                    return;
                }
            }
            else if (!E2eeCrypto.IsValidPublicKey(identity.PublicKey) ||
                     string.IsNullOrWhiteSpace(identity.PrivateKey) ||
                     string.IsNullOrWhiteSpace(identity.SigningPrivateKey) ||
                     !E2eeCrypto.IsValidSigningPublicKey(identity.SigningPublicKey) ||
                     !string.Equals(HybridKem.KemPublicKeyOf(identity.KemPrivateKey), identity.KemPublicKey, StringComparison.Ordinal))
            {
                ClientLog.Error(
                    new KeyStoreUnreadableException("The stored device key of this account is damaged."),
                    "Could not use the stored E2EE device key; nothing is created in its place.");
                LastError = AppLocalization.Translate(KeyStoreUnreadableText);
                SetKeyStoreProblem(KeyStoreProblem.Unreadable);
                return;
            }
            if (KeyStoreProblem == KeyStoreProblem.Unreadable)
            {
                SetKeyStoreProblem(KeyStoreProblem.None);
            }

            if (_storeIsPlain && paths.KeyProtector is not null)
            {
                // There is a keychain since the store was written: sealed
                // now, not only at its next change.
                SaveStore(store);
            }

            _identity = identity;
            AttachLedger(identity);
            _initialized = true;
            await RegisterAsync(cancellationToken);
        }
        catch (Exception exception)
        {
            LastError = exception.Message;
            ClientLog.Warning(exception, "Could not initialize the E2EE device key.");
        }
        finally
        {
            _initLock.Release();
        }
    }

    public Task<string> EncryptWhisperAsync(
        Guid conversationId,
        Guid peerUserId,
        string plaintext,
        string clientNonce,
        IReadOnlyList<E2eeFileInfo>? files = null,
        CancellationToken cancellationToken = default) =>
        EncryptWhisperPayloadAsync(conversationId, peerUserId, CreatePayload(conversationId, plaintext, files, clientNonce), cancellationToken);

    /// <summary>
    /// The new envelope of an edited whisper: <paramref name="text"/> under
    /// the nonce, signed send time and files of <paramref name="shown"/>
    /// (what the message says now), one revision higher.
    /// </summary>
    public Task<string> EncryptWhisperEditAsync(
        Guid conversationId,
        Guid peerUserId,
        E2eeWhisperPayload shown,
        string text,
        CancellationToken cancellationToken = default) =>
        EncryptWhisperPayloadAsync(conversationId, peerUserId, EditOf(shown, text), cancellationToken);

    private Task<string> EncryptWhisperPayloadAsync(
        Guid conversationId,
        Guid peerUserId,
        E2eeWhisperPayload payload,
        CancellationToken cancellationToken)
    {
        RegisterFiles(conversationId, payload);
        return EncryptWhisperContentAsync(conversationId, peerUserId, SerializePayload(payload), cancellationToken);
    }

    /// <summary>
    /// A reaction to a whisper: <paramref name="emoji"/> (null takes it back)
    /// for the message with <paramref name="targetNonce"/>, sealed for both
    /// participants' devices like a message.
    /// </summary>
    public Task<string> EncryptWhisperReactionAsync(
        Guid conversationId,
        Guid peerUserId,
        string targetNonce,
        string? emoji,
        CancellationToken cancellationToken = default) =>
        EncryptWhisperContentAsync(
            conversationId,
            peerUserId,
            SerializeReaction(E2eeReactionPayload.For(targetNonce, emoji, DateTimeOffset.UtcNow)),
            cancellationToken);

    private async Task<string> EncryptWhisperContentAsync(
        Guid conversationId,
        Guid peerUserId,
        string content,
        CancellationToken cancellationToken)
    {
        try
        {
            return await EncryptWhisperAsync(conversationId, peerUserId, content, fresh: false, cancellationToken);
        }
        catch (RememberedKeysException)
        {
            // What was remembered does not let the message out (a contact
            // without a device, a device not accepted): the server may
            // know better by now.
            return await EncryptWhisperAsync(conversationId, peerUserId, content, fresh: true, cancellationToken);
        }
    }

    private async Task<string> EncryptWhisperAsync(
        Guid conversationId,
        Guid peerUserId,
        string content,
        bool fresh,
        CancellationToken cancellationToken)
    {
        if (_identity is null)
        {
            throw new E2eeException("Die Verschlüsselung ist auf diesem Gerät noch nicht bereit.");
        }

        var (everyPeerKey, peerRemembered) = await GetSendKeysAsync(peerUserId, fresh, cancellationToken);
        var (everyOwnKey, ownRemembered) = await GetOwnSendKeysAsync(fresh, cancellationToken);
        try
        {
            var request = EncryptWhisper(conversationId, peerUserId, content, everyPeerKey, everyOwnKey);
            return await SealAsync(request, cancellationToken);
        }
        catch (E2eeException) when (peerRemembered || ownRemembered)
        {
            throw new RememberedKeysException();
        }
    }

    /// <summary>Sending failed on remembered keys; it is tried again with fresh ones.</summary>
    private sealed class RememberedKeysException : Exception;

    private SealRequest EncryptWhisper(
        Guid conversationId,
        Guid peerUserId,
        string content,
        IReadOnlyList<DeviceKeyDto> everyPeerKey,
        IReadOnlyList<DeviceKeyDto> everyOwnKey)
    {
        if (_identity is null)
        {
            throw new E2eeException("Die Verschlüsselung ist auf diesem Gerät noch nicht bereit.");
        }

        var peerKeys = everyPeerKey.Where(key => key.RevokedAt is null).ToArray();
        if (peerKeys.Length == 0)
        {
            throw new E2eeException("Dein Kontakt hat sich noch auf keinem Gerät angemeldet, das verschlüsselt empfangen kann. Flüstern geht erst danach.");
        }

        var myKeys = everyOwnKey.Where(key => key.RevokedAt is null).ToArray();
        var senderId = session.User?.Id
            ?? throw new E2eeException("Kein angemeldetes Konto für die Verschlüsselung.");

        // Both lists are complete here: if this is the first look at an
        // account, it is taken as it stands. After that, every device
        // listed gets a copy only if it was accepted: a device that appeared
        // since is the user's to accept, not the server's to add.
        _ledger.Introduce(peerUserId, everyPeerKey.Select(Ref));
        _ledger.Introduce(senderId, everyOwnKey.Select(Ref));

        // A device the account's identity did not certify gets nothing.
        peerKeys = Usable(peerUserId, peerKeys, Ref);
        myKeys = Usable(senderId, myKeys, Ref);
        if (peerKeys.Length == 0)
        {
            throw new E2eeException("Dein Kontakt hat noch kein bestätigtes Gerät. Flüstern geht erst, wenn dort eines bestätigt ist.");
        }

        EnsureAccepted(
        [
            (peerUserId, peerKeys.Select(Ref)),
            (senderId, myKeys.Select(Ref))
        ]);

        // This device's own key first: of two entries with the same device
        // id the first one wins, and the server's list must not replace it.
        var recipients = new[] { OwnSealRecipient(_identity, senderId) }
            .Concat(peerKeys.Select(key => SealRecipientOf(peerUserId, key)))
            .Concat(myKeys.Select(key => SealRecipientOf(senderId, key)))
            .GroupBy(item => item.DeviceId)
            .Select(group => group.First())
            .ToArray();

        return new SealRequest("whisper", conversationId, senderId, content, recipients);
    }

    /// <param name="serverNonce">The client nonce the server stored for this message.</param>
    /// <param name="serverSentAt">The time the server stored for this message.</param>
    /// <param name="attachments">
    /// The message's own attachments as the server lists them. Only their
    /// file keys are taken from the payload.
    /// </param>
    public Task<E2eeWhisperPayload?> TryDecryptWhisperAsync(
        Guid conversationId,
        Guid senderUserId,
        string encryptedContent,
        string? serverNonce,
        DateTimeOffset serverSentAt,
        IReadOnlyList<AttachmentDto>? attachments = null,
        CancellationToken cancellationToken = default) =>
        TryDecryptCoreAsync(
            conversationId,
            senderUserId,
            encryptedContent,
            serverNonce,
            serverSentAt,
            "whisper",
            attachments,
            cancellationToken);

    /// <summary>
    /// Seals a message for a private room. Public rooms are never encrypted:
    /// everyone on the server is a member there, and the server names them.
    /// </summary>
    public Task<string> EncryptRoomMessageAsync(
        Guid channelId,
        string plaintext,
        string clientNonce,
        IReadOnlyList<E2eeFileInfo>? files = null,
        CancellationToken cancellationToken = default) =>
        EncryptRoomPayloadAsync(channelId, CreatePayload(channelId, plaintext, files, clientNonce), cancellationToken);

    /// <summary>
    /// The new envelope of an edited message in a private room:
    /// <paramref name="text"/> under the nonce, signed send time and files of
    /// <paramref name="shown"/>, one revision higher. It goes to the room's
    /// members as they are now, like a new message.
    /// </summary>
    public Task<string> EncryptRoomEditAsync(
        Guid channelId,
        E2eeWhisperPayload shown,
        string text,
        CancellationToken cancellationToken = default) =>
        EncryptRoomPayloadAsync(channelId, EditOf(shown, text), cancellationToken);

    private Task<string> EncryptRoomPayloadAsync(
        Guid channelId,
        E2eeWhisperPayload payload,
        CancellationToken cancellationToken)
    {
        RegisterFiles(channelId, payload);
        return EncryptRoomContentAsync(channelId, SerializePayload(payload), cancellationToken);
    }

    /// <summary>
    /// A reaction in a private room: <paramref name="emoji"/> (null takes it
    /// back) for the message with <paramref name="targetNonce"/>, sealed for
    /// the members' devices like a message.
    /// </summary>
    public Task<string> EncryptRoomReactionAsync(
        Guid channelId,
        string targetNonce,
        string? emoji,
        CancellationToken cancellationToken = default) =>
        EncryptRoomContentAsync(
            channelId,
            SerializeReaction(E2eeReactionPayload.For(targetNonce, emoji, DateTimeOffset.UtcNow)),
            cancellationToken);

    private async Task<string> EncryptRoomContentAsync(
        Guid channelId,
        string content,
        CancellationToken cancellationToken)
    {
        try
        {
            return await EncryptRoomMessageAsync(channelId, content, fresh: false, cancellationToken);
        }
        catch (RememberedKeysException)
        {
            return await EncryptRoomMessageAsync(channelId, content, fresh: true, cancellationToken);
        }
    }

    private async Task<string> EncryptRoomMessageAsync(
        Guid channelId,
        string content,
        bool fresh,
        CancellationToken cancellationToken)
    {
        if (_identity is null)
        {
            throw new E2eeException("Die Verschlüsselung ist auf diesem Gerät noch nicht bereit.");
        }

        var (roomKeys, remembered) = await GetRoomSendKeysAsync(channelId, fresh, cancellationToken);
        try
        {
            var request = EncryptRoomMessage(channelId, content, roomKeys);
            return await SealAsync(request, cancellationToken);
        }
        catch (E2eeException) when (remembered)
        {
            throw new RememberedKeysException();
        }
    }

    private SealRequest EncryptRoomMessage(
        Guid channelId,
        string content,
        RoomSendKeys roomKeys)
    {
        if (_identity is null)
        {
            throw new E2eeException("Die Verschlüsselung ist auf diesem Gerät noch nicht bereit.");
        }

        var members = roomKeys.Members;
        var channelKeys = roomKeys.Keys;
        var memberList = roomKeys.MemberList;
        if (members.Count == 0)
        {
            throw new E2eeException("Dieser private Raum hat keine Mitglieder.");
        }

        if (memberList.State != RoomMemberListState.Verified)
        {
            throw new E2eeException(RoomMemberProblem(memberList));
        }

        // The members the server lists and the owner's list makes members
        // (named, or proved the code): one only the server lists may be one
        // it added. The own account always gets copies: it knows the text
        // anyway, and its other devices can read it later.
        var self = session.User?.Id;
        var notAdmitted = members
            .Where(member => !memberList.Members.Contains(member.UserId) && member.UserId != self)
            .ToArray();
        members = members
            .Where(member => memberList.Members.Contains(member.UserId) || member.UserId == self)
            .ToArray();
        ReportNotAdmitted(channelId, notAdmitted, self is { } id && !memberList.Members.Contains(id));

        var keysByUser = channelKeys
            .GroupBy(key => key.UserId)
            .ToDictionary(group => group.Key, group => group.ToArray());
        // A member without any device cannot be written to. The room
        // is encrypted regardless, so that member is left out and named
        // to the sender instead of holding up everyone else.
        var missing = members
            .Where(member => !keysByUser.ContainsKey(member.UserId))
            .Select(member => member.DisplayName)
            .ToArray();
        if (missing.Length > 0)
        {
            RoomMembersWithoutDevice?.Invoke(channelId, missing);
        }

        // Only devices of the members this room lists. The key list is
        // a second answer of the server: a device of an account that is
        // in no member list would otherwise have received a copy of
        // every message, unseen.
        var memberIds = members.Select(member => member.UserId).ToHashSet();
        channelKeys = [.. channelKeys.Where(key => memberIds.Contains(key.UserId))];
        channelKeys = UsableByUser(channelKeys);

        // A member whose devices are known does not get a new one added
        // by the server. A member this client has not seen in full yet
        // is not judged (this list has no revoked devices, so it is not
        // a first look either); who is a member cannot be checked here.
        EnsureAccepted(channelKeys
            .GroupBy(key => key.UserId)
            .Select(group => (group.Key, group.Select(Ref))));

        var senderId = session.User?.Id
            ?? throw new E2eeException("Kein angemeldetes Konto für die Verschlüsselung.");
        var recipients = new[] { OwnSealRecipient(_identity, senderId) }
            .Concat(channelKeys.Select(SealRecipientOf))
            .GroupBy(item => item.DeviceId)
            .Select(group => group.First())
            .ToArray();

        return new SealRequest("room", channelId, senderId, content, recipients);
    }

    private ChannelDeviceKeyDto[] UsableByUser(IEnumerable<ChannelDeviceKeyDto> keys) =>
        [.. keys.GroupBy(key => key.UserId).SelectMany(group => Usable(group.Key, group, Ref))];

    /// <param name="serverNonce">The client nonce the server stored for this message.</param>
    /// <param name="serverSentAt">The time the server stored for this message.</param>
    /// <param name="attachments">
    /// The message's own attachments as the server lists them. Only their
    /// file keys are taken from the payload.
    /// </param>
    /// <remarks>Only private rooms are encrypted; nothing in a public room is opened.</remarks>
    public Task<E2eeWhisperPayload?> TryDecryptRoomMessageAsync(
        Guid channelId,
        Guid senderUserId,
        string encryptedContent,
        string? serverNonce,
        DateTimeOffset serverSentAt,
        IReadOnlyList<AttachmentDto>? attachments,
        CancellationToken cancellationToken = default) =>
        TryDecryptCoreAsync(
            channelId,
            senderUserId,
            encryptedContent,
            serverNonce,
            serverSentAt,
            "room",
            attachments,
            cancellationToken);

    /// <summary>
    /// Verifies and decrypts one message. Returns null when it cannot be
    /// shown, for whatever reason: a "try" that throws took the whole history
    /// page with it, so that one message nobody could check (a banned
    /// author's keys, a malformed payload) left the room without history.
    /// </summary>
    private async Task<E2eeWhisperPayload?> TryDecryptCoreAsync(
        Guid conversationId,
        Guid senderUserId,
        string encryptedContent,
        string? serverNonce,
        DateTimeOffset serverSentAt,
        string context,
        IReadOnlyList<AttachmentDto>? attachments,
        CancellationToken cancellationToken)
    {
        var opened = await TryOpenCoreAsync(conversationId, senderUserId, encryptedContent, serverSentAt, context, cancellationToken);
        if (opened.Placeholder is { } placeholder)
        {
            return placeholder;
        }

        var payload = ParsePayload(opened.Plaintext);
        if (payload is null)
        {
            return null;
        }

        if (!IsBoundTo(payload, serverNonce, serverSentAt, conversationId, senderUserId))
        {
            return ReplayedPayload();
        }

        foreach (var file in FilesOfMessage(payload, attachments))
        {
            _fileKeys[file.AttachmentId] = new E2eeAttachmentRegistration(conversationId, file);
        }

        return payload;
    }

    /// <summary>A reaction to a whisper, opened and checked; null for anything that is not one for this message.</summary>
    public Task<E2eeReactionPayload?> TryDecryptWhisperReactionAsync(
        Guid conversationId,
        Guid reactorUserId,
        string encryptedContent,
        DateTimeOffset storedAt,
        string? targetNonce,
        CancellationToken cancellationToken = default) =>
        TryDecryptReactionCoreAsync(conversationId, reactorUserId, encryptedContent, storedAt, targetNonce, "whisper", cancellationToken);

    /// <summary>A reaction in a private room, opened and checked; null for anything that is not one for this message.</summary>
    public Task<E2eeReactionPayload?> TryDecryptRoomReactionAsync(
        Guid channelId,
        Guid reactorUserId,
        string encryptedContent,
        DateTimeOffset storedAt,
        string? targetNonce,
        CancellationToken cancellationToken = default) =>
        TryDecryptReactionCoreAsync(channelId, reactorUserId, encryptedContent, storedAt, targetNonce, "room", cancellationToken);

    /// <summary>
    /// Opens a reaction like a message (device, signature, sender key) and
    /// takes it only if it names exactly the message it was stored for and
    /// an emoji the app shows. A reaction from a device that is not
    /// confirmed counts as none.
    /// </summary>
    private async Task<E2eeReactionPayload?> TryDecryptReactionCoreAsync(
        Guid conversationId,
        Guid reactorUserId,
        string encryptedContent,
        DateTimeOffset storedAt,
        string? targetNonce,
        string context,
        CancellationToken cancellationToken)
    {
        var opened = await TryOpenCoreAsync(conversationId, reactorUserId, encryptedContent, storedAt, context, cancellationToken);
        if (opened.Plaintext is null)
        {
            return null;
        }

        try
        {
            var reaction = JsonSerializer.Deserialize<E2eeReactionPayload>(opened.Plaintext, JsonOptions);
            return reaction is not null && reaction.BelongsTo(targetNonce) ? reaction : null;
        }
        catch (Exception exception) when (exception is JsonException or NotSupportedException)
        {
            return null;
        }
    }

    internal static string SerializeReaction(E2eeReactionPayload reaction) =>
        JsonSerializer.Serialize(reaction, JsonOptions);

    /// <summary>What opening an envelope gave: its verified plaintext, or a text to show in its place.</summary>
    private readonly record struct OpenedEnvelope(string? Plaintext, E2eeWhisperPayload? Placeholder);

    /// <summary>
    /// Verifies and opens one envelope: the sending device must be known,
    /// not revoked before <paramref name="serverTime"/>, accepted and
    /// certified, and its signature and sender key must fit. Never throws
    /// for a bad envelope: a "try" that throws took the whole history page
    /// with it.
    /// </summary>
    private async Task<OpenedEnvelope> TryOpenCoreAsync(
        Guid conversationId,
        Guid senderUserId,
        string encryptedContent,
        DateTimeOffset serverTime,
        string context,
        CancellationToken cancellationToken)
    {
        if (_identity is null || string.IsNullOrWhiteSpace(encryptedContent))
        {
            return default;
        }

        try
        {
            var senderDeviceId = GetSenderDeviceId(encryptedContent);
            if (senderDeviceId is null)
            {
                return default;
            }

            var keys = await GetHistoryKeysAsync(senderUserId, force: false, cancellationToken);
            var senderKey = keys.FirstOrDefault(key => key.DeviceId == senderDeviceId.Value);
            if (senderKey is null && _unknownSenderRechecks.TryBegin((senderUserId, senderDeviceId.Value)))
            {
                keys = await GetHistoryKeysAsync(senderUserId, force: true, cancellationToken);
                senderKey = keys.FirstOrDefault(key => key.DeviceId == senderDeviceId.Value);
            }

            if (senderKey is null || string.IsNullOrWhiteSpace(senderKey.SigningPublicKey))
            {
                return default;
            }

            if (IsSentAfterRevocation(senderKey, serverTime))
            {
                ClientLog.Warning(
                    "E2EE message from {SenderId} in {ConversationId} was signed by device {DeviceId} after its revocation; not shown.",
                    senderUserId,
                    conversationId,
                    senderKey.DeviceId);
                return default;
            }

            // A device the server lists but the user never accepted may be
            // the server's own (even one it marks as revoked): its signature
            // says nothing until the change has been confirmed.
            switch (_ledger.JudgeSender(senderUserId, Ref(senderKey), keys.Select(Ref)))
            {
                case SenderStatus.IdentityChanged:
                    return new OpenedEnvelope(null, new E2eeWhisperPayload(AppLocalization.Translate(IdentityChangedText)));
                case SenderStatus.NotCertified:
                    return new OpenedEnvelope(null, new E2eeWhisperPayload(AppLocalization.Translate(UncertifiedSenderText)));
            }

            if (E2eeV2Crypto.TryReadHeader(encryptedContent) is not { } header)
            {
                return default;
            }

            var plaintext = await TryOpenWithSenderKeyAsync(
                header,
                encryptedContent,
                conversationId,
                senderUserId,
                senderKey.SigningPublicKey,
                context,
                cancellationToken);
            return new OpenedEnvelope(plaintext, null);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            ClientLog.Warning(
                exception,
                "E2EE message from {SenderId} in {ConversationId} could not be checked; shown as undecryptable.",
                senderUserId,
                conversationId);
            return default;
        }
    }

    /// <summary>
    /// A revoked device keeps its public key on the server only so that what
    /// it sent before can still be verified. Its session may outlive the
    /// revocation, so anything it signs afterwards is not accepted.
    /// </summary>
    internal static bool IsSentAfterRevocation(DeviceKeyDto senderKey, DateTimeOffset serverSentAt) =>
        senderKey.RevokedAt is { } revokedAt && serverSentAt > revokedAt;

    /// <summary>
    /// The file keys of a decrypted payload that belong to the message's own
    /// attachments. A payload may name any attachment ID; taking them all let
    /// a member overwrite the key registered for someone else's attachment
    /// and thereby break its download for everyone who saw both messages.
    /// </summary>
    internal static IReadOnlyList<E2eeFileInfo> FilesOfMessage(
        E2eeWhisperPayload payload,
        IReadOnlyList<AttachmentDto>? attachments)
    {
        if (attachments is not { Count: > 0 })
        {
            return [];
        }

        var own = attachments.Select(attachment => attachment.Id).ToHashSet();
        IEnumerable<E2eeFileInfo?> named = payload.Files ?? [];
        return named
            .Where(file => file is not null && own.Contains(file.AttachmentId))
            .Select(file => file!)
            .ToArray();
    }

    /// <summary>
    /// Shown instead of readable text in a conversation that is encrypted
    /// without exception (a whisper, a private room): only the server can
    /// have put it there.
    /// </summary>
    public const string ForgedPlaintextText =
        "Nicht angezeigt: Diese Nachricht kam unverschlüsselt in einem verschlüsselten Gespräch an. Das kann nur der Server gewesen sein.";

    public const string ReplayedMessageText =
        "Diese verschlüsselte Nachricht gehört nicht zu diesem Eintrag und wurde möglicherweise vom Server wiederholt.";

    private static E2eeWhisperPayload ReplayedPayload() =>
        new(AppLocalization.Translate(ReplayedMessageText));

    private static bool IsBoundTo(
        E2eeWhisperPayload payload,
        string? serverNonce,
        DateTimeOffset serverSentAt,
        Guid conversationId,
        Guid senderUserId)
    {
        if (E2eeMessageBindingCheck.Check(payload, serverNonce, serverSentAt) == E2eeMessageBinding.Bound)
        {
            return true;
        }

        ClientLog.Warning(
            "E2EE envelope from {SenderId} in {ConversationId} does not match its message (nonce/time); not shown.",
            senderUserId,
            conversationId);
        return false;
    }

    private void RegisterFiles(Guid conversationId, E2eeWhisperPayload payload)
    {
        foreach (var file in payload.Files ?? [])
        {
            _fileKeys[file.AttachmentId] = new E2eeAttachmentRegistration(conversationId, file);
        }
    }

    /// <summary>
    /// The payload of an edit. Only a message this app made can be edited:
    /// the edit takes its nonce and signed send time, which bind it to that
    /// message, and its files, whose keys would otherwise be lost.
    /// </summary>
    internal static E2eeWhisperPayload EditOf(E2eeWhisperPayload shown, string text)
    {
        if (!shown.IsMessage)
        {
            throw new E2eeException("Diese Nachricht lässt sich nicht bearbeiten.");
        }

        return shown.EditedTo(text, DateTimeOffset.UtcNow);
    }

    private E2eeWhisperPayload CreatePayload(
        Guid conversationId,
        string plaintext,
        IReadOnlyList<E2eeFileInfo>? files,
        string clientNonce)
    {
        // Binding the envelope to its client nonce and send time lets every
        // recipient detect a server that replays it as another message. The
        // timer is signed with it: every recipient deletes the message then,
        // whatever the server says.
        var timer = ConversationTimer(conversationId);
        var bound = new E2eeWhisperPayload(
            plaintext,
            Nonce: clientNonce,
            SentAtUnixMs: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            ExpiresInSeconds: timer > 0 ? timer : null);
        var normalized = files?.Where(file => file.AttachmentId != Guid.Empty).ToArray();
        return normalized is { Length: > 0 } ? bound with { Files = normalized } : bound;
    }

    private static E2eeWhisperPayload? ParsePayload(string? plaintext)
    {
        if (plaintext is null)
        {
            return null;
        }

        // Every message carries its nonce and send time, and an edit its
        // revision together with its time; anything else is no payload of
        // this app.
        try
        {
            var payload = JsonSerializer.Deserialize<E2eeWhisperPayload>(plaintext, JsonOptions);
            return payload is { IsMessage: true } &&
                   payload.Revision is null or > 0 &&
                   (payload.Revision is null) == (payload.EditedAtUnixMs is null)
                ? payload
                : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// Encrypts the file at <paramref name="sourcePath"/> into a new file at
    /// <paramref name="encryptedPath"/>, block by block: neither copy is in
    /// memory as a whole.
    /// </summary>
    public async Task<E2eeFileInfo> EncryptAttachmentAsync(
        string sourcePath,
        string encryptedPath,
        Guid conversationId,
        CancellationToken cancellationToken = default)
    {
        var fileName = new FileInfo(sourcePath).Name;
        await using var source = new FileStream(
            sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.Asynchronous | FileOptions.SequentialScan);
        await using var destination = new FileStream(
            encryptedPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, FileOptions.Asynchronous);
        return await E2eeFileCrypto.EncryptAsync(source, destination, conversationId, fileName, cancellationToken);
    }

    /// <summary>
    /// Decrypts a downloaded attachment into a new file, block by block;
    /// false (and nothing left behind) when it is not the file the sender
    /// signed.
    /// </summary>
    public static async Task<bool> DecryptAttachmentAsync(
        string encryptedPath,
        string plaintextPath,
        E2eeAttachmentRegistration registration,
        CancellationToken cancellationToken = default)
    {
        bool opened;
        await using (var source = new FileStream(
                         encryptedPath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.Asynchronous | FileOptions.SequentialScan))
        await using (var destination = new FileStream(
                         plaintextPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, FileOptions.Asynchronous))
        {
            opened = await E2eeFileCrypto.DecryptAsync(
                source,
                destination,
                registration.ConversationId,
                registration.Info.FileName,
                registration.Info,
                cancellationToken);
        }

        if (!opened)
        {
            File.Delete(plaintextPath);
        }

        return opened;
    }

    /// <summary>A downloaded attachment decrypted in memory (for a preview of an image).</summary>
    public static async Task<byte[]?> DecryptAttachmentToMemoryAsync(
        string encryptedPath,
        E2eeAttachmentRegistration registration,
        CancellationToken cancellationToken = default)
    {
        await using var source = new FileStream(
            encryptedPath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.Asynchronous | FileOptions.SequentialScan);
        using var destination = new MemoryStream();
        var opened = await E2eeFileCrypto.DecryptAsync(
            source,
            destination,
            registration.ConversationId,
            registration.Info.FileName,
            registration.Info,
            cancellationToken);
        var result = opened ? destination.ToArray() : null;
        CryptographicOperations.ZeroMemory(destination.GetBuffer());
        return result;
    }

    public void RegisterAttachment(Guid conversationId, E2eeFileInfo file) =>
        _fileKeys[file.AttachmentId] = new E2eeAttachmentRegistration(conversationId, file);

    public E2eeAttachmentRegistration? GetAttachment(Guid attachmentId) =>
        _fileKeys.GetValueOrDefault(attachmentId);

    /// <summary>
    /// The attachments an encrypted message is shown with: the ones its
    /// payload names, under their real names. The server's list is not part
    /// of what the sender signed. Showing it as it is let a server hang a
    /// file of its own on a verified message.
    /// </summary>
    internal static IReadOnlyList<AttachmentDto> AttachmentsOf(
        E2eeWhisperPayload? payload,
        IReadOnlyList<AttachmentDto>? listed)
    {
        if (payload is null || listed is not { Count: > 0 })
        {
            return [];
        }

        var named = FilesOfMessage(payload, listed).ToDictionary(file => file.AttachmentId);
        return listed
            .Where(attachment => named.ContainsKey(attachment.Id))
            .Select(attachment => attachment with { FileName = named[attachment.Id].FileName })
            .ToArray();
    }

    /// <summary>
    /// How many files the signed payload names that the server's list lacks.
    /// The server could leave one out, and the message looked complete.
    /// </summary>
    internal static int MissingAttachmentCount(
        E2eeWhisperPayload? payload,
        IReadOnlyList<AttachmentDto>? listed)
    {
        if (payload is null)
        {
            return 0;
        }

        var present = (listed ?? []).Select(attachment => attachment.Id).ToHashSet();
        IEnumerable<E2eeFileInfo?> named = payload.Files ?? [];
        return named
            .Where(file => file is not null && file.AttachmentId != Guid.Empty)
            .Select(file => file!.AttachmentId)
            .Distinct()
            .Count(id => !present.Contains(id));
    }

    /// <summary>The note for <see cref="MissingAttachmentCount"/>, or empty.</summary>
    public static string MissingAttachmentsNote(E2eeWhisperPayload? payload, IReadOnlyList<AttachmentDto>? listed) =>
        MissingAttachmentCount(payload, listed) switch
        {
            0 => string.Empty,
            1 => AppLocalization.Translate("1 Anhang dieser Nachricht wurde vom Server nicht mitgeliefert."),
            var count => AppLocalization.Format("{0} Anhänge dieser Nachricht wurden vom Server nicht mitgeliefert.", count)
        };

    /// <summary>
    /// How far the server's time may differ from the one the sender signed
    /// before the signed one is shown as well (device clocks are rarely
    /// exact).
    /// </summary>
    public static readonly TimeSpan SignedTimeTolerance = TimeSpan.FromMinutes(10);

    /// <summary>
    /// The sender's signed send time, when the server dates the message
    /// differently. The list shows the server's time, and a server could move
    /// an encrypted message by up to two days (what the binding check allows
    /// for skewed clocks) without anyone noticing.
    /// </summary>
    public static string SignedTimeNote(E2eeWhisperPayload? payload, DateTimeOffset serverSentAt)
    {
        if (payload?.SentAtUnixMs is not { } signed ||
            Math.Abs((decimal)serverSentAt.ToUnixTimeMilliseconds() - signed) <= (decimal)SignedTimeTolerance.TotalMilliseconds)
        {
            return string.Empty;
        }

        try
        {
            var local = DateTimeOffset.FromUnixTimeMilliseconds(signed).ToLocalTime();
            return AppLocalization.Format(
                "Laut Absender gesendet: {0}",
                local.ToString("g", System.Globalization.CultureInfo.CurrentCulture));
        }
        catch (ArgumentOutOfRangeException)
        {
            return string.Empty;
        }
    }

    /// <summary>What the server got wrong about a verified message, one line each, or empty.</summary>
    public static string IntegrityNote(
        E2eeWhisperPayload? payload,
        IReadOnlyList<AttachmentDto>? listed,
        DateTimeOffset serverSentAt) =>
        string.Join('\n', new[]
        {
            MissingAttachmentsNote(payload, listed),
            SignedTimeNote(payload, serverSentAt)
        }.Where(note => note.Length > 0));

    /// <summary>
    /// True when this envelope was seen before as a different message (see
    /// <see cref="EncryptedMessageLedger"/>); otherwise it is remembered as
    /// <paramref name="messageId"/>.
    /// </summary>
    public bool IsReplayedEnvelope(string conversation, Guid authorId, E2eeWhisperPayload payload, Guid messageId) =>
        payload.Nonce is { } nonce &&
        session.User?.Id is { } account &&
        _seenEnvelopes.IsReplay(account, conversation, authorId, nonce, messageId);

    /// <summary>
    /// Name every E2EE attachment is uploaded under: the real name, and with
    /// it the kind of file, travels only inside the encrypted payload.
    /// </summary>
    public const string NeutralUploadName = "attachment.bin";

    public E2eeFileInfo WithAttachmentId(E2eeFileInfo file, Guid attachmentId) =>
        file with { AttachmentId = attachmentId };

    public async Task<bool> RegisterAsync(CancellationToken cancellationToken = default)
    {
        if (_identity is null || _registering)
        {
            return false;
        }

        _registering = true;
        try
        {
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    await RegisterDeviceAsync(cancellationToken);
                    LastError = null;
                    LastRegistrationSucceeded = true;
                    ForgetSendKeys();
                    _ = RefreshAccountIdentityInBackgroundAsync();
                    return true;
                }
                catch (ApiException exception) when (
                    attempt == 0 &&
                    exception.Code is "device_revoked" or "device_key_mismatch")
                {
                    // The server no longer accepts this device ID: it was
                    // revoked from another device, or the ID is bound to other
                    // keys. Enrol as a new device and keep the old private key
                    // so history that was encrypted to it stays readable.
                    ClientLog.Warning(exception, "E2EE device {DeviceId} was refused ({Code}); enrolling a new device key.",
                        _identity.DeviceId, exception.Code);
                    RotateIdentity();
                }
            }
        }
        catch (Exception exception)
        {
            LastError = exception.Message;
            LastRegistrationSucceeded = false;
            return false;
        }
        finally
        {
            _registering = false;
        }
    }

    /// <summary>
    /// Registers this device. The account's first device brings the
    /// account identity along: the server asks for it, and the device
    /// creates it and certifies itself with it.
    /// </summary>
    private async Task RegisterDeviceAsync(CancellationToken cancellationToken)
    {
        try
        {
            await api.RegisterDeviceKeyAsync(RegistrationOf(_identity!, withIdentity: true), cancellationToken);
        }
        catch (ApiException exception) when (exception.Code == "identity_required")
        {
            EnsureLocalAccountKeys();
            await api.RegisterDeviceKeyAsync(RegistrationOf(_identity!, withIdentity: true), cancellationToken);
            ClientLog.Information("Created the account identity on this device.");
        }
        catch (ApiException exception) when (exception.Code == "identity_exists")
        {
            // The server names another identity than the one this device
            // holds; the device registers as it is and the owner decides
            // (see AccountIdentityStatus.Replaced).
            await api.RegisterDeviceKeyAsync(RegistrationOf(_identity!, withIdentity: false), cancellationToken);
        }
    }

    private RegisterDeviceKeyRequest RegistrationOf(LocalIdentity identity, bool withIdentity)
    {
        var holds = withIdentity &&
                    session.User?.Id is not null &&
                    identity.AccountIdentityPrivateKey is not null &&
                    identity.AccountIdentityPublicKey is not null;
        return new RegisterDeviceKeyRequest(
            identity.DeviceId,
            identity.Name,
            identity.PublicKey,
            identity.SigningPublicKey,
            identity.KemPublicKey,
            IdentityKey: holds ? identity.AccountIdentityPublicKey : null,
            IdentitySignature: holds
                ? AccountIdentityCrypto.CertifyDevice(
                    identity.AccountIdentityPrivateKey!,
                    session.User!.Id,
                    identity.DeviceId,
                    identity.PublicKey,
                    identity.SigningPublicKey,
                    identity.KemPublicKey)
                : null,
            SessionProof: session.User?.Id is { } self && session.SessionId is { } sessionId
                ? SessionBindingCrypto.Sign(identity.SigningPrivateKey, self, identity.DeviceId, sessionId)
                : null);
    }

    private void RotateIdentity()
    {
        var current = _identity;
        var userId = _identityUserId;
        if (current is null || userId is null)
        {
            return;
        }

        var fresh = CreateIdentity();
        fresh.AccountIdentityPrivateKey = current.AccountIdentityPrivateKey;
        fresh.AccountIdentityPublicKey = current.AccountIdentityPublicKey;
        fresh.VaultKeys = current.VaultKeys;
        fresh.RecoveryKey = current.RecoveryKey;
        fresh.RecoveryKeyConfirmed = current.RecoveryKeyConfirmed;
        fresh.RecoveryKeyAt = current.RecoveryKeyAt;
        fresh.RecoveryKeyReason = current.RecoveryKeyReason;
        fresh.RecoveryRecordRevision = current.RecoveryRecordRevision;
        fresh.VerificationRecordRevision = current.VerificationRecordRevision;
        fresh.Retired =
        [
            .. current.Retired.Where(item => item.DeviceId != current.DeviceId),
            new RetiredIdentity
            {
                DeviceId = current.DeviceId,
                PrivateKey = current.PrivateKey,
                KemPrivateKey = current.KemPrivateKey
            }
        ];
        if (fresh.Retired.Count > MaxRetiredIdentities)
        {
            fresh.Retired.RemoveRange(0, fresh.Retired.Count - MaxRetiredIdentities);
        }

        // One step for the background save of accepted devices: it writes
        // the identity it finds, and finding the previous one in between
        // would put it back on disk over the new key.
        lock (_storeGate)
        {
            // What was accepted (and verified) stays so; the ledger itself lives on.
            RememberLedgerIn(fresh);
            PersistIdentity(fresh, userId.Value);
            _identity = fresh;
        }

    }

    private LocalIdentity CreateIdentity()
    {
        var pair = E2eeCrypto.GenerateKeyPair();
        var signing = E2eeCrypto.GenerateSigningKeyPair();
        var kem = HybridKem.GenerateKemKeyPair();
        return new LocalIdentity
        {
            DeviceId = Guid.NewGuid(),
            Name = DeviceNaming.Current(),
            PrivateKey = pair.PrivateKey,
            PublicKey = pair.PublicKey,
            SigningPrivateKey = signing.PrivateKey,
            SigningPublicKey = signing.PublicKey,
            KemPrivateKey = kem.PrivateKey,
            KemPublicKey = kem.PublicKey,
            CreatedAt = DateTimeOffset.UtcNow
        };
    }

    /// <summary>The device keys that open a sender key share, the current one first, then earlier enrolments.</summary>
    private static IEnumerable<(Guid DeviceId, string PrivateKey, string KemPrivateKey)> SenderKeyOpeners(LocalIdentity identity)
    {
        yield return (identity.DeviceId, identity.PrivateKey, identity.KemPrivateKey);

        // One list throughout: maintenance replaces it rather than changing it.
        var retired = identity.Retired;
        for (var index = retired.Count - 1; index >= 0; index--)
        {
            yield return (retired[index].DeviceId, retired[index].PrivateKey, retired[index].KemPrivateKey);
        }
    }

    public IReadOnlyList<VoiceKeyDeliveryDto> CreateVoiceKeyDeliveries(
        Guid channelId,
        Guid epoch,
        long createdAtUnixMs,
        string rosterHash,
        byte[] groupKey,
        IReadOnlyList<VoicePeerDto> peers,
        string? requestNonce = null)
    {
        if (_identity is null)
        {
            throw new E2eeException("Die Verschlüsselung ist auf diesem Gerät noch nicht bereit.");
        }

        var selfId = session.User?.Id
            ?? throw new E2eeException("Kein angemeldetes Konto für die Verschlüsselung.");

        var deliveries = new List<VoiceKeyDeliveryDto>();
        foreach (var peer in peers.Where(peer => peer.UserId != selfId))
        {
            foreach (var device in Usable(peer.UserId, peer.Devices, Ref)
                         .GroupBy(device => device.DeviceId)
                         .Select(group => group.First()))
            {
                // One participant's unusable key must not silence the
                // channel: skip it, the others still get the group key.
                if (!E2eeCrypto.IsValidPublicKey(device.PublicKey))
                {
                    continue;
                }

                // A device of a known account that was not accepted gets no
                // key (and is noted for the user to confirm). The room goes
                // on without it: refusing the whole distribution silenced
                // everybody until the key leader had looked at the app.
                if (!_ledger.Check(peer.UserId, [Ref(device)]))
                {
                    continue;
                }

                var envelope = VoiceE2eeCrypto.WrapKey(
                    groupKey,
                    channelId,
                    epoch,
                    createdAtUnixMs,
                    rosterHash,
                    selfId,
                    _identity.DeviceId,
                    device.DeviceId,
                    new HybridRecipient(device.PublicKey, device.KemPublicKey),
                    _identity.SigningPrivateKey,
                    requestNonce);
                deliveries.Add(new VoiceKeyDeliveryDto(peer.UserId, envelope));
            }
        }

        return deliveries;
    }

    public VoiceKeyUnwrapResult? TryUnwrapVoiceKey(
        VoiceKeyReceivedDto message,
        IReadOnlyList<VoicePeerDto> peers)
    {
        if (_identity is null || message.ChannelId == Guid.Empty)
        {
            return null;
        }

        var sender = peers.FirstOrDefault(peer => peer.UserId == message.FromUserId);
        if (sender is null)
        {
            return null;
        }

        foreach (var device in Usable(sender.UserId, sender.Devices, Ref))
        {
            // The voice roster lists active devices only, so it is no first
            // look at an account; a known one has to have accepted the
            // device that hands out the key.
            if (!_ledger.Check(sender.UserId, [Ref(device)]))
            {
                continue;
            }

            foreach (var keys in OwnReceiveKeys(_identity))
            {
                var result = VoiceE2eeCrypto.TryUnwrapKey(
                    message.Envelope,
                    message.ChannelId,
                    message.FromUserId,
                    device.DeviceId,
                    device.SigningPublicKey,
                    _identity.DeviceId,
                    keys);
                if (result is not null)
                {
                    return result;
                }
            }
        }

        return null;
    }

    /// <summary>
    /// The safety number of the whisper with <paramref name="peerUserId"/>.
    /// What the server lists for the peer goes through the ledger first, as
    /// when sending: the first look accepts the identity, and another one
    /// is noted as a change (the notice above the composer, and
    /// <see cref="ContactVerification.Changed"/> for a verified contact).
    /// The number is that of the change while one is pending, since that
    /// is what the owner compares before accepting it; else that of the
    /// accepted identity. An identity that certifies none of the listed
    /// devices changes nothing.
    /// </summary>
    public async Task<string?> GetSafetyNumberAsync(
        Guid peerUserId,
        CancellationToken cancellationToken = default)
    {
        if (_identity is null ||
            session.User?.Id is not { } selfId ||
            selfId == peerUserId ||
            OwnIdentityPin(selfId) is null)
        {
            return null;
        }

        var listed = await api.GetUserDeviceKeysAsync(peerUserId, cancellationToken);
        _ledger.Introduce(peerUserId, listed.Select(Ref));
        _ledger.Check(peerUserId, _ledger.Usable(peerUserId, listed.Where(key => key.RevokedAt is null).Select(Ref)));
        return SafetyNumberWith(peerUserId, _ledger.PendingIdentity(peerUserId) ?? _ledger.PinnedIdentity(peerUserId));
    }

    /// <summary>
    /// The safety number with <paramref name="peerUserId"/> for the peer
    /// identity <paramref name="peerPin"/> (a ledger entry), with the own
    /// identity as this device knows it; null without either.
    /// </summary>
    private string? SafetyNumberWith(Guid peerUserId, string? peerPin) =>
        peerPin is not null &&
        session.User?.Id is { } selfId &&
        selfId != peerUserId &&
        OwnIdentityPin(selfId) is { } own
            ? SafetyNumber(selfId, AccountFingerprint(selfId, own), peerUserId, AccountFingerprint(peerUserId, peerPin))
            : null;

    /// <summary>
    /// The own account's identity as this device knows it: the one it holds,
    /// else the one it accepted. What the server lists for the own account
    /// must not decide it: a server that swapped the account's identity
    /// would show both sides a number that still matches.
    /// </summary>
    private string? OwnIdentityPin(Guid selfId) =>
        _identity?.AccountIdentityPublicKey is { } held && _identity.AccountIdentityPrivateKey is not null
            ? DeviceKeyLedger.IdentityPinOf(held)
            : _ledger.PinnedIdentity(selfId);

    /// <summary>
    /// The safety number of a whisper: one fingerprint per account, in the
    /// order of the account ids, so both sides see the same text.
    /// </summary>
    public static string SafetyNumberOf(Guid selfId, string ownIdentityKey, Guid peerId, string peerIdentityKey) =>
        SafetyNumber(selfId, AccountFingerprintOf(selfId, ownIdentityKey), peerId, AccountFingerprintOf(peerId, peerIdentityKey));

    private static string SafetyNumber(Guid selfId, string ownFingerprint, Guid peerId, string peerFingerprint) =>
        string.Join(
            "  /  ",
            new[] { (Id: selfId, Fingerprint: ownFingerprint), (Id: peerId, Fingerprint: peerFingerprint) }
                .OrderBy(account => account.Id)
                .Select(account => account.Fingerprint));

    /// <summary>Digits of an account fingerprint: six groups of five, about 100 bits.</summary>
    internal const int AccountFingerprintDigits = 30;

    /// <summary>Hash rounds per fingerprint: each attempt to find a key with a given number costs as many.</summary>
    private const int FingerprintRounds = 5200;

    /// <summary>The fingerprint of an account, from its identity key.</summary>
    internal static string AccountFingerprintOf(Guid userId, string identityKey) =>
        AccountFingerprint(userId, DeviceKeyLedger.IdentityPinOf(identityKey));

    /// <summary>
    /// The fingerprint of an account from its identity's fingerprint (the
    /// ledger entry), as six groups of five digits. It depends on nothing
    /// but the identity: it stays the same when devices come and go, so a
    /// number compared once stays valid.
    /// </summary>
    internal static string AccountFingerprint(Guid userId, string identityPin)
    {
        byte[] identity;
        try
        {
            identity = Convert.FromHexString(identityPin);
        }
        catch (FormatException)
        {
            identity = [];
        }

        var digest = SHA512.HashData([.. "inferno-safety-number\n"u8, .. userId.ToByteArray(bigEndian: true), .. identity]);
        for (var round = 0; round < FingerprintRounds; round++)
        {
            digest = SHA512.HashData([.. digest, .. identity]);
        }

        return string.Join(' ', Enumerable.Range(0, AccountFingerprintDigits / 5).Select(group =>
        {
            ulong value = 0;
            foreach (var part in digest.AsSpan(group * 5, 5))
            {
                value = (value << 8) | part;
            }

            return (value % 100_000).ToString("D5", System.Globalization.CultureInfo.InvariantCulture);
        }));
    }

    private async Task<IReadOnlyList<DeviceKeyDto>> GetHistoryKeysAsync(
        Guid userId,
        bool force,
        CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        if (!force &&
            _historyKeyCache.TryGetValue(userId, out var cached) &&
            cached.ExpiresAt > now)
        {
            return cached.Keys;
        }

        var keys = await api.GetUserDeviceKeysAsync(userId, cancellationToken);
        _historyKeyCache[userId] = (now.AddMinutes(2), keys);
        return keys;
    }

    private static Guid? GetSenderDeviceId(string envelopeJson)
    {
        try
        {
            using var document = JsonDocument.Parse(envelopeJson);
            if (document.RootElement.TryGetProperty("senderDeviceId", out var value) &&
                value.ValueKind == JsonValueKind.String &&
                Guid.TryParse(value.GetString(), out var deviceId))
            {
                return deviceId;
            }
        }
        catch (Exception)
        {
        }

        return null;
    }

    private static string FormatFingerprint(string fingerprint)
    {
        var normalized = fingerprint.Replace(":", string.Empty, StringComparison.Ordinal).ToUpperInvariant();
        return string.Join(' ', Enumerable.Range(0, normalized.Length / 8)
            .Select(index => normalized.Substring(index * 8, 8)));
    }

    public const string KeyStoreUnreadableText =
        "Der Schlüsselspeicher dieses Geräts lässt sich nicht lesen. Es wird nichts überschrieben; verschlüsselte Nachrichten bleiben gesperrt, bis er wieder lesbar ist oder du in den Einstellungen unter Sicherheit einen neuen anlegst.";

    public const string NoKeychainText =
        "Dieses System hat keinen Schlüsselbund. Schlüssel, Anmeldung und Entwürfe liegen deshalb nur durch die Dateirechte geschützt auf der Festplatte. Mit einem Schlüsselbund wie GNOME Keyring oder KWallet versiegelt Inferno sie beim nächsten Start.";

    /// <summary>The system keychain that seals the key store ("Windows DPAPI"), or null where the system has none.</summary>
    public string? Keychain => paths.KeyProtector?.Name;

    public const string KeyStoreNotWritableText =
        "Der Schlüsselspeicher dieses Geräts lässt sich nicht schreiben. Prüfe Speicherplatz und Zugriffsrechte; Änderungen an den Schlüsseln gehen sonst beim Beenden verloren.";

    /// <summary>What is wrong with the key store on disk, if anything.</summary>
    public KeyStoreProblem KeyStoreProblem { get; private set; }

    /// <summary>Raised (on any thread) when <see cref="KeyStoreProblem"/> changed.</summary>
    public event Action? KeyStoreProblemChanged;

    private void SetKeyStoreProblem(KeyStoreProblem problem)
    {
        if (KeyStoreProblem == problem)
        {
            return;
        }

        KeyStoreProblem = problem;
        KeyStoreProblemChanged?.Invoke();
    }

    /// <summary>
    /// Reads the key store. A file that is not there (or empty) is an empty
    /// store; one that is there and cannot be read is an error, never an
    /// empty store: the caller would save a new one over it.
    /// </summary>
    /// <exception cref="KeyStoreUnreadableException">The file exists and could not be read.</exception>
    private LocalKeyStore LoadStore()
    {
        using var scope = _storeGate.EnterScope();
        string json;
        try
        {
            if (!File.Exists(paths.DeviceKeyFile))
            {
                return new LocalKeyStore();
            }

            json = File.ReadAllText(paths.DeviceKeyFile);
        }
        catch (Exception exception)
        {
            throw new KeyStoreUnreadableException("The E2EE key store could not be opened.", exception);
        }

        if (string.IsNullOrWhiteSpace(json))
        {
            // Nothing in it, nothing to lose.
            return new LocalKeyStore();
        }

        try
        {
            var envelope = JsonSerializer.Deserialize<LocalEnvelope>(json, JsonOptions);
            if (envelope is null || string.IsNullOrWhiteSpace(envelope.Payload))
            {
                throw new KeyStoreUnreadableException("The E2EE key store has no content.");
            }

            var payload = ProtectedFiles.Open(paths, envelope.Protection, envelope.Payload, StorePurpose)
                          ?? throw new KeyStoreUnreadableException("The E2EE key store does not open with the key from the system keychain.");
            _storeIsPlain = string.Equals(envelope.Protection, ProtectedFiles.Plain, StringComparison.Ordinal);
            return JsonSerializer.Deserialize<LocalKeyStore>(payload, JsonOptions)
                   ?? throw new KeyStoreUnreadableException("The E2EE key store has no content.");
        }
        catch (Exception exception) when (exception is not KeyStoreUnreadableException)
        {
            // Temporary or recoverable as often as not: a locked keychain,
            // a file copied between systems, a half-synced folder.
            throw new KeyStoreUnreadableException("The E2EE key store could not be read.", exception);
        }
    }

    /// <summary>
    /// Writes <paramref name="identity"/> into the key store, next to the
    /// other accounts in it. A store that cannot be read is left alone: the
    /// change then lives in memory only, and the user is told.
    /// </summary>
    private bool PersistIdentity(LocalIdentity identity, Guid userId)
    {
        using var scope = _storeGate.EnterScope();
        LocalKeyStore store;
        try
        {
            store = LoadStore();
        }
        catch (KeyStoreUnreadableException exception)
        {
            ClientLog.Error(exception, "The E2EE key store can no longer be read; the change is kept in memory only.");
            SetKeyStoreProblem(KeyStoreProblem.Unreadable);
            return false;
        }

        store.Users[userId.ToString("D")] = identity;
        return SaveStore(store);
    }

    /// <summary>
    /// The user decided to go on without the key store that cannot be read:
    /// it is kept as a copy next to the new one (returned), and this device
    /// starts over with a new device key, unless the keys are still in memory.
    /// </summary>
    /// <exception cref="IOException">The copy or the new store could not be written; nothing was replaced.</exception>
    public async Task<string?> ResetKeyStoreAsync(CancellationToken cancellationToken = default)
    {
        string? backup;
        await _initLock.WaitAsync(cancellationToken);
        try
        {
            using var scope = _storeGate.EnterScope();
            backup = KeepCopyOfStore();
            LocalKeyStore store;
            try
            {
                store = LoadStore();
            }
            catch (KeyStoreUnreadableException)
            {
                store = new LocalKeyStore();
            }

            if (_identity is { } identity && _identityUserId is { } userId)
            {
                store.Users[userId.ToString("D")] = identity;
            }
            else if (session.User?.Id is { } current)
            {
                store.Users.Remove(current.ToString("D"));
            }

            if (!SaveStore(store))
            {
                throw new IOException("The new E2EE key store could not be written.");
            }

            SetKeyStoreProblem(KeyStoreProblem.None);
            ClientLog.Warning("Started a new E2EE key store on the user's request; the previous file is kept as {Backup}.", backup);
        }
        finally
        {
            _initLock.Release();
        }

        await InitializeAsync(cancellationToken);
        return backup;
    }

    /// <summary>Copies the key store aside before it is replaced. Throws when that fails.</summary>
    private string? KeepCopyOfStore()
    {
        if (!File.Exists(paths.DeviceKeyFile))
        {
            return null;
        }

        var backup = $"{paths.DeviceKeyFile}.unreadable-{DateTimeOffset.UtcNow:yyyyMMddHHmmss}";
        File.Copy(paths.DeviceKeyFile, backup, overwrite: false);
        paths.RestrictFile(backup);
        return backup;
    }

    private bool SaveStore(LocalKeyStore store)
    {
        using var scope = _storeGate.EnterScope();
        if (_stopped)
        {
            return false;
        }

        try
        {
            var (protection, payload) = ProtectedFiles.Seal(paths, JsonSerializer.Serialize(store, JsonOptions), StorePurpose);
            var envelope = new LocalEnvelope { Protection = protection, Payload = payload };
            var json = JsonSerializer.Serialize(envelope, JsonOptions);
            paths.WritePrivateFile(paths.DeviceKeyFile, json);
            _storeIsPlain = string.Equals(protection, ProtectedFiles.Plain, StringComparison.Ordinal);
            if (KeyStoreProblem == KeyStoreProblem.NotWritable)
            {
                SetKeyStoreProblem(KeyStoreProblem.None);
            }

            return true;
        }
        catch (Exception exception)
        {
            ClientLog.Error(exception, "Could not save the E2EE device keys; they are lost when the client exits.");
            SetKeyStoreProblem(KeyStoreProblem.NotWritable);
            return false;
        }
    }

    private sealed class LocalKeyStore
    {
        public Dictionary<string, LocalIdentity> Users { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private sealed class LocalIdentity
    {
        public Guid DeviceId { get; set; }
        public string Name { get; set; } = string.Empty;
        public string PrivateKey { get; set; } = string.Empty;
        public string PublicKey { get; set; } = string.Empty;
        public string SigningPrivateKey { get; set; } = string.Empty;
        public string SigningPublicKey { get; set; } = string.Empty;
        public DateTimeOffset CreatedAt { get; set; }

        /// <summary>When the receive keys (<see cref="PrivateKey"/>, <see cref="KemPrivateKey"/>) were made; null: at <see cref="CreatedAt"/>.</summary>
        public DateTimeOffset? ReceiveKeysCreatedAt { get; set; }

        /// <summary>New receive keys written down before the server heard of them (see <see cref="E2eeService.MaintainReceiveKeysAsync"/>).</summary>
        public PendingReceiveKeys? PendingReceiveKeys { get; set; }

        /// <summary>
        /// Decryption keys of earlier enrolments of this device (after the
        /// server refused the old device ID) and its earlier receive keys
        /// (same device ID, <see cref="RetiredIdentity.RetiredAt"/> set).
        /// Never used to encrypt or sign.
        /// </summary>
        public List<RetiredIdentity> Retired { get; set; } = [];

        /// <summary>
        /// Per private room: the owner seen first and the newest signed
        /// member list accepted ("owner|version|hash").
        /// </summary>
        public Dictionary<Guid, string> RoomMemberLists { get; set; } = [];

        /// <summary>The account identity key, if this device holds it (see <see cref="AccountIdentityCrypto"/>).</summary>
        public string? AccountIdentityPrivateKey { get; set; }
        public string? AccountIdentityPublicKey { get; set; }

        /// <summary>The identity accepted for each account (see <see cref="DeviceKeyLedger"/>).</summary>
        public Dictionary<Guid, string> KnownIdentities { get; set; } = [];

        /// <summary>
        /// Per account the identity the owner verified by comparing the
        /// safety number, on this or another device of the account, or a
        /// verification taken back, with its time (see
        /// <see cref="DeviceKeyLedger.MarkVerified"/>). The account's vault
        /// holds the same for its other devices (see
        /// <see cref="E2eeService.SyncVerificationsAsync(CancellationToken)"/>).
        /// </summary>
        public Dictionary<Guid, StoredVerification> Verifications { get; set; } = [];

        /// <summary>The newest revision of the vault's record of verifications this device read or wrote; an older one is not taken.</summary>
        public long VerificationRecordRevision { get; set; }

        /// <summary>The device's ML-KEM-768 key; every device has one from the start.</summary>
        public string KemPrivateKey { get; set; } = string.Empty;
        public string KemPublicKey { get; set; } = string.Empty;

        /// <summary>
        /// This device's sender keys, one per conversation, so that a restart
        /// goes on with them instead of handing out new ones.
        /// </summary>
        public Dictionary<Guid, StoredSenderKey> SenderKeys { get; set; } = [];

        /// <summary>The account's vault keys, every version this device holds (see <see cref="AccountVaultCrypto"/>).</summary>
        public List<StoredVaultKey> VaultKeys { get; set; } = [];

        /// <summary>The account's recovery key, while this device holds the account's keys.</summary>
        public string? RecoveryKey { get; set; }

        /// <summary>The user said the recovery key is kept somewhere safe.</summary>
        public bool RecoveryKeyConfirmed { get; set; }

        /// <summary>
        /// Since when the recovery key is the account's, as the vault's record
        /// says (see <see cref="RecoveryDocument"/>); a newer one replaces it.
        /// Unknown (the earliest time) for a key that came without the record.
        /// </summary>
        public DateTimeOffset RecoveryKeyAt { get; set; }

        /// <summary>Why the account has this recovery key.</summary>
        public RecoveryKeyReason RecoveryKeyReason { get; set; }

        /// <summary>The newest revision of the vault's record of the recovery key this device read or wrote; an older one is not taken.</summary>
        public long RecoveryRecordRevision { get; set; }
    }

    /// <summary>
    /// A verification as the key store keeps it: the identity compared (null:
    /// taken back), when, and the identity accepted after it changed.
    /// </summary>
    private sealed class StoredVerification
    {
        public string? Pin { get; set; }
        public DateTimeOffset At { get; set; }
        public string? Accepted { get; set; }

        public static StoredVerification Of(VerificationEntry entry) =>
            new() { Pin = entry.Pin, At = entry.At, Accepted = entry.Accepted };

        public VerificationEntry ToEntry() => new(Pin, At, Accepted);
    }

    private sealed class RetiredIdentity
    {
        public Guid DeviceId { get; set; }
        public string PrivateKey { get; set; } = string.Empty;
        public string KemPrivateKey { get; set; } = string.Empty;

        /// <summary>When these receive keys were replaced by newer ones of the same device.</summary>
        public DateTimeOffset? RetiredAt { get; set; }
    }

    private sealed class PendingReceiveKeys
    {
        public string PrivateKey { get; set; } = string.Empty;
        public string PublicKey { get; set; } = string.Empty;
        public string KemPrivateKey { get; set; } = string.Empty;
        public string KemPublicKey { get; set; } = string.Empty;
        public string IdentitySignature { get; set; } = string.Empty;
        public DateTimeOffset CreatedAt { get; set; }
    }

    private sealed class LocalEnvelope
    {
        public string? Protection { get; set; }
        public string Payload { get; set; } = string.Empty;
    }
}
