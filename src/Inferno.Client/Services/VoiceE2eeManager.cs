using Inferno.Client.Localization;
using System.Security.Cryptography;
using System.Text;
using Inferno.Shared.Contracts;
using Inferno.Shared.Crypto;
using Inferno.Shared.Voice;

namespace Inferno.Client.Services;

public interface IVoiceE2eeCrypto
{
    bool IsReady { get; }
    Guid? LocalUserId { get; }

    /// <summary>
    /// Raised after the user accepted changed devices: keys that could not
    /// be shared or taken before may work now.
    /// </summary>
    event Action? DeviceKeysAccepted;

    /// <param name="requestNonce">
    /// Signed into the envelopes when they answer a key request (see
    /// <see cref="VoiceE2eeCrypto.NewRequestNonce"/>).
    /// </param>
    IReadOnlyList<VoiceKeyDeliveryDto> CreateVoiceKeyDeliveries(
        Guid channelId,
        Guid epoch,
        long createdAtUnixMs,
        string rosterHash,
        byte[] groupKey,
        IReadOnlyList<VoicePeerDto> peers,
        string? requestNonce = null);
    VoiceKeyUnwrapResult? TryUnwrapVoiceKey(
        VoiceKeyReceivedDto message,
        IReadOnlyList<VoicePeerDto> peers);

    /// <summary>
    /// Who the owner's signed list makes members of the private room
    /// <paramref name="channelId"/>, checked as for its text (see
    /// <see cref="E2eeService.GetRoomMembersAsync"/>). In the call of a
    /// private room only they hold the key.
    /// </summary>
    Task<RoomMemberListResult> GetRoomMembersAsync(Guid channelId, CancellationToken cancellationToken = default);
}

/// <summary>What became of a screen share image this device tried to open.</summary>
public enum ScreenFrameOpen
{
    /// <summary>Opened with the key of the call.</summary>
    Opened,

    /// <summary>No key of the call opens it (not in the call, or not yet its epoch).</summary>
    NoKey,

    /// <summary>Not newer than one already shown: a repetition, or an earlier image passed off as current.</summary>
    Stale
}

public interface IVoiceKeyTransport
{
    event Action<PresenceSnapshotDto>? PresenceSnapshotReceived;
    event Action<PresenceUserDto>? PresenceChanged;
    event Action<Guid>? PresenceRemoved;
    event Action<VoiceKeyReceivedDto>? VoiceKeyReceived;
    event Action<VoiceKeyRequestedDto>? VoiceKeyRequested;
    event Action? Reconnected;

    Task<VoicePeerDto[]> GetVoicePeersAsync(Guid channelId, CancellationToken cancellationToken = default);
    Task SendVoiceKeysAsync(
        Guid channelId,
        IReadOnlyList<VoiceKeyDeliveryDto> deliveries,
        CancellationToken cancellationToken = default);
    /// <summary>
    /// Asks the voice room for the current key; the leader signs
    /// <paramref name="nonce"/> into its answer.
    /// </summary>
    Task RequestVoiceKeyAsync(Guid channelId, string nonce, CancellationToken cancellationToken = default);
}


/// <summary>
/// Coordinates one voice-room epoch and keeps the group key out of the server.
/// The lowest user ID with registered device keys acts as key leader. The leader
/// rotates the key whenever the voice roster changes, and every
/// <see cref="RekeyInterval"/> while it stays the same: a fresh random key
/// limits what a stolen key opens to a few minutes, backwards (old epochs are
/// erased once their grace period is over) and forwards (the next epoch is
/// wrapped for the members' device keys, not derived from the old one).
/// </summary>
/// <remarks>
/// In the call of a private room only the members its owner's signed list
/// gives hold the key, as for its text: the leader is the lowest of them, the
/// key goes only to them and is taken only from them, and the roster hash
/// covers only them. Whom the server lets into the call besides hears and
/// sees nothing, also not the screen share, whose images are sealed with the
/// same key.
/// </remarks>
public sealed class VoiceE2eeManager
{
    private readonly Lock _gate = new();
    private readonly SemaphoreSlim _refreshGate = new(1, 1);
    private readonly HashSet<Guid> _resendsInFlight = [];
    private readonly IVoiceE2eeCrypto _e2ee;
    private readonly IVoiceKeyTransport _realtime;
    private readonly Dictionary<Guid, VoicePeerDto> _peers = [];
    private readonly Dictionary<Guid, (byte[] Key, long CreatedAtUnixMs, ushort Tag)> _receiveKeys = [];

    // Unix ms at which an epoch stopped being the newest one.
    private readonly Dictionary<Guid, long> _supersededAt = [];

    // Inner-frame replay protection per (epoch, sender). Senders number their
    // frames monotonically across rejoins (VoiceService starts the counter at
    // the current time), so one window per epoch and sender is enough. The
    // windows outlive a rejoin: after a reconnect the leader hands out the
    // same epoch again, and its frames must not be accepted a second time.
    private readonly Dictionary<(Guid Epoch, Guid Sender), VoiceReplayWindow> _frameReplay = [];
    private readonly Queue<(Guid Epoch, Guid Sender)> _frameReplayOrder = new();

    // Creation time of the newest key envelope accepted from each leader
    // device. Also kept across rejoins: an envelope the leader handed out on
    // its own carries no nonce, so without it a relay could hand an old epoch
    // (and replay its audio) to a client that just reconnected.
    private readonly Dictionary<(Guid Channel, Guid User, Guid Device), long> _newestEnvelope = [];
    private readonly TimeProvider _timeProvider;

    // Nonces of this device's recent key requests, with the time they stop
    // counting. A leader device without an entry in _newestEnvelope has never
    // handed this device a key: its first envelope is only taken when it
    // answers one of these, so the server cannot hand over an old one.
    private readonly Dictionary<string, long> _requestNonces = new(StringComparer.Ordinal);
    private int _requestLoopRunning;

    // Unsolicited keys from an unknown leader device turned away since the
    // last key this device took. Asking again on every such key kept up a
    // request a second for as long as the call lasted.
    private int _unprovenKeys;

    // Who the interface shows in the voice room, as it last reported. Null
    // until it reports (no interface attached, as in a test).
    private (Guid Channel, HashSet<Guid> Users)? _visible;
    private Guid? _channelId;
    private bool _active;

    // The call of a private room: who its members are, by the owner's signed
    // list as last checked (null until the first check of this call). When
    // the server was last asked, when it last answered, and the voice
    // sessions that answer covered: a session it did not cover, of somebody
    // it did not make a member, may have joined with the code since.
    private bool _privateRoom;
    private RoomMemberListResult? _roomMembers;
    private long _roomMembersAskedAtUnixMs;
    private long _roomMembersCheckedAtUnixMs;
    private HashSet<(Guid User, Guid Session)> _roomMembersCovered = [];
    private bool _roomMembersUnanswered;
    private bool _roomMembersRecheck;
    private ITimer? _roomMembersTimer;

    private string _rosterHash = string.Empty;
    private string _keyRosterHash = string.Empty;
    private Guid _epoch = Guid.Empty;
    private byte[]? _sendKey;
    private long _epochCreatedAtUnixMs;
    // What the interface shows. A pending state (starting, waiting for the
    // key) turns into a problem after KeyWaitGrace: then this device hears
    // nothing and nobody hears it, and the user is told so in red.
    private StatusKind _statusKind = StatusKind.Off;
    private string _statusText = string.Empty;
    private string? _overdueText;
    private long _pendingSinceUnixMs;
    private int _refreshQueued;

    private enum StatusKind
    {
        Off,
        Pending,
        Active,
        Problem
    }

    public const string ActiveText = "Ende-zu-Ende-verschlüsselt";

    /// <summary>
    /// How long starting or waiting for a key may take before it counts as a
    /// problem (and the room is told this device has no key).
    /// </summary>
    public static readonly TimeSpan KeyWaitGrace = TimeSpan.FromSeconds(8);

    /// <summary>
    /// How long frames of a superseded epoch are still accepted, so speakers
    /// whose new key is still on its way stay audible. Afterwards the old key
    /// is useless, even to a former member who kept it.
    /// </summary>
    public static readonly TimeSpan SupersededEpochGrace = TimeSpan.FromSeconds(15);

    /// <summary>
    /// The leader replaces the group key this often even when nobody joins or
    /// leaves. Whoever obtains one key (a memory dump, a device taken for a
    /// moment) hears at most this span plus the grace period; before, one
    /// epoch lasted as long as the roster did, hours in a quiet room.
    /// </summary>
    public static readonly TimeSpan RekeyInterval = TimeSpan.FromMinutes(2);

    /// <summary>
    /// After such a routine rekey, frames keep going out under the previous
    /// key this long, so that every member has the new one before it is
    /// used and the change is not heard. A roster change switches at once:
    /// a member who left must not hear what follows.
    /// </summary>
    public static readonly TimeSpan RekeySwitchDelay = TimeSpan.FromSeconds(2);

    /// <summary>
    /// The members of a private room are asked for at most this often during
    /// its call: a roster that keeps bringing new participants (or the same
    /// one with a new session) cannot make every participant ask the server
    /// again and again. Short enough that whoever joined with the code has
    /// the key before waiting for it turns into a problem
    /// (<see cref="KeyWaitGrace"/>).
    /// </summary>
    public static readonly TimeSpan RoomMembersCheckSpacing = TimeSpan.FromSeconds(5);

    /// <summary>
    /// The members of a private room are checked again this often during its
    /// call, as long as sending text there trusts what it was told: whom the
    /// owner removes meanwhile gets no further key, even from a server that
    /// keeps them in the call, and whom the owner takes in gets one.
    /// </summary>
    public static readonly TimeSpan RoomMembersRefreshInterval = TimeSpan.FromSeconds(30);

    /// <summary>
    /// A check of the members that takes longer is given up and tried again
    /// after the spacing: refreshes wait for it, and with them every key
    /// handed out meanwhile.
    /// </summary>
    private static readonly TimeSpan RoomMembersCheckTimeout = TimeSpan.FromSeconds(10);

    private static readonly TimeSpan MaintenancePeriod = TimeSpan.FromSeconds(10);

    private ITimer? _maintenanceTimer;

    // The key frames still go out under during RekeySwitchDelay, until
    // UntilUnixMs.
    private (Guid Epoch, byte[] Key, long UntilUnixMs)? _previousSend;

    // The frame keys of each epoch and sender (HKDF of the epoch key), made
    // once and reused; AesGcm is not thread-safe, every use is under _gate.
    private readonly Dictionary<(Guid Epoch, Guid Sender), AesGcm> _frameCiphers = [];

    // The participants by their number in the room, as the relay names the
    // speaker of each frame (VoicePeerDto.Index).
    private readonly Dictionary<ushort, Guid> _speakers = [];

    // Screen share images: this device's own counter (time based, so it
    // only grows, across rejoins too) and the newest one shown per sharer.
    private long _lastScreenSequence;
    private readonly Dictionary<Guid, long> _screenShown = [];

    private const int MaxFrameReplayWindows = 256;
    private const int MaxRememberedEnvelopeOrigins = 256;
    private const int MaxOpenRequestNonces = 16;

    /// <summary>Unproven keys after which this device stops asking on its own.</summary>
    internal const int MaxUnprovenKeys = 8;

    /// <summary>How long the answer to a key request is accepted.</summary>
    public static readonly TimeSpan RequestNonceLifetime = TimeSpan.FromMinutes(2);

    private readonly IVoiceEnvelopeStore? _envelopeStore;

    public VoiceE2eeManager(
        IVoiceE2eeCrypto e2ee,
        IVoiceKeyTransport realtime,
        TimeProvider? timeProvider = null,
        IVoiceEnvelopeStore? envelopeStore = null)
    {
        _e2ee = e2ee;
        _realtime = realtime;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _envelopeStore = envelopeStore;
        if (envelopeStore is not null)
        {
            foreach (var (origin, createdAt) in envelopeStore.Load()
                         .OrderByDescending(pair => pair.Value)
                         .Take(MaxRememberedEnvelopeOrigins))
            {
                _newestEnvelope[origin] = createdAt;
            }
        }

        _realtime.PresenceChanged += OnPresenceChanged;
        _realtime.PresenceSnapshotReceived += OnPresenceSnapshot;
        _realtime.PresenceRemoved += OnPresenceRemoved;
        _realtime.VoiceKeyReceived += OnVoiceKeyReceived;
        _realtime.VoiceKeyRequested += OnVoiceKeyRequested;
        _realtime.Reconnected += OnReconnected;
        _e2ee.DeviceKeysAccepted += OnDeviceKeysAccepted;
    }

    public event Action? StateChanged;

    public bool IsReady
    {
        get
        {
            lock (_gate)
            {
                return _active && _sendKey is not null;
            }
        }
    }

    /// <summary>What the interface shows about the encryption of the call.</summary>
    public string StatusText
    {
        get
        {
            lock (_gate)
            {
                return IsOverdueLocked() ? _overdueText! : _statusText;
            }
        }
    }

    /// <summary>
    /// The call cannot be encrypted for this device (for longer than
    /// <see cref="KeyWaitGrace"/>, or for a reason waiting will not fix):
    /// it hears nothing and nobody hears it. <see cref="StatusText"/> says
    /// why and what helps.
    /// </summary>
    public bool HasProblem
    {
        get
        {
            lock (_gate)
            {
                return _statusKind == StatusKind.Problem || IsOverdueLocked();
            }
        }
    }

    /// <summary>
    /// One fingerprint per participant, one line each ("Name: 1A2B …"), in the
    /// order of the account ids. Each is the account fingerprint a whisper
    /// with that member shows, so a member checked once is checked here too.
    /// Only while E2EE is active; to be compared out-of-band.
    /// </summary>
    /// <remarks>
    /// It used to be one hash over the whole roster, cut to 128 bits: a
    /// server serving every participant only had to find two rosters of its
    /// own with the same number (about 2^64 attempts), and a mismatch did not
    /// tell whose keys were wrong.
    /// </remarks>
    public string? SafetyNumber
    {
        get
        {
            lock (_gate)
            {
                if (!_active || _sendKey is null || _peers.Count == 0)
                {
                    return null;
                }

                // Members without a device get no key and are told so; they
                // have no fingerprint to compare either, and neither has
                // anyone in a private room's call who is not its member.
                return string.Join('\n', KeyHoldersLocked(_peers.Values)
                    .Where(peer => peer.Devices.Count > 0)
                    .OrderBy(peer => peer.UserId)
                    .Select(peer => $"{peer.DisplayName}: {E2eeService.AccountFingerprintOf(peer.UserId, peer.Devices[0].AccountIdentityKey)}"));
            }
        }
    }

    /// <summary>
    /// Tells the manager who the interface shows as taking part in the voice
    /// room. The key is only shared with these members: the list of peers
    /// comes from the server, and a server that added one nobody can see
    /// would otherwise be handed the room's key (and could even supply it).
    /// </summary>
    public void SetVisibleMembers(Guid channelId, IEnumerable<Guid> userIds)
    {
        var users = userIds.ToHashSet();
        lock (_gate)
        {
            if (_visible is { } current && current.Channel == channelId && current.Users.SetEquals(users))
            {
                return;
            }

            _visible = (channelId, users);
            if (!_active || _channelId != channelId)
            {
                return;
            }
        }

        QueueRefresh();
    }

    /// <summary>
    /// <paramref name="userId"/> takes part in this device's call of the
    /// private room <paramref name="channelId"/>, but the owner's signed list
    /// does not make them a member (the server added them without the code,
    /// or the owner removed them): they get no key, hear nothing and cannot
    /// be heard. False in a public room, and while the list is not known or
    /// does not hold: then nobody gets the key, and <see cref="StatusText"/>
    /// says why.
    /// </summary>
    public bool IsNotAdmitted(Guid channelId, Guid userId)
    {
        lock (_gate)
        {
            return _active && _channelId == channelId && _privateRoom &&
                   _roomMembers is { State: RoomMemberListState.Verified } members &&
                   !members.Members.Contains(userId);
        }
    }

    /// <summary>Starts the encryption of a call; every call is encrypted.</summary>
    /// <param name="privateRoom">
    /// The call of a private room: only the members its owner's signed list
    /// gives get the key, and a key is taken only from them. In a public room
    /// everyone in the voice room may listen.
    /// </param>
    public async Task StartAsync(Guid channelId, bool privateRoom, CancellationToken cancellationToken = default)
    {
        if (channelId == Guid.Empty)
        {
            throw new VoiceServiceException("Dieser Voice-Raum ist ungültig.");
        }

        lock (_gate)
        {
            ClearLocked();
            _channelId = channelId;
            _privateRoom = privateRoom;
            _active = true;
            _statusKind = StatusKind.Off;
            SetPendingLocked(
                AppLocalization.Translate("Verschlüsselung startet …"),
                AppLocalization.Translate("Die Verschlüsselung kommt nicht zustande: Du hörst nichts, und niemand hört dich. Verlasse Voice und tritt neu bei."));
        }
        StateChanged?.Invoke();

        lock (_gate)
        {
            _maintenanceTimer?.Dispose();
            _maintenanceTimer = _timeProvider.CreateTimer(
                _ => MaintainKeys(),
                null,
                MaintenancePeriod,
                MaintenancePeriod);
        }

        if (!_e2ee.IsReady)
        {
            SetProblem(AppLocalization.Translate("Dieses Gerät hat keinen Schlüssel für die Verschlüsselung."));
            throw new VoiceServiceException(NoDeviceKeyText);
        }

        try
        {
            await RefreshPeersAsync(cancellationToken);
            if (!IsReady)
            {
                _ = RequestKeyWithRetryAsync(channelId);
            }
        }
        catch (Exception exception)
        {
            SetProblem(AppLocalization.Format("Die Verschlüsselung konnte nicht starten: {0}", exception.Message));
            throw new VoiceServiceException(
                "Die Verschlüsselung des Gesprächs konnte nicht starten. Prüfe die Verbindung und tritt neu bei.");
        }
    }

    /// <summary>Why a device without a confirmed key cannot join a call.</summary>
    public const string NoDeviceKeyText =
        "Gespräche sind immer Ende-zu-Ende-verschlüsselt. Dafür braucht dieses Gerät einen bestätigten Schlüssel: Bestätige es auf einem anderen deiner Geräte oder mit deinem Wiederherstellungsschlüssel.";

    public Task StopAsync()
    {
        lock (_gate)
        {
            _maintenanceTimer?.Dispose();
            _maintenanceTimer = null;
            _channelId = null;
            _active = false;
            ClearLocked();
            _statusKind = StatusKind.Off;
            _statusText = string.Empty;
            _overdueText = null;
        }
        StateChanged?.Invoke();
        return Task.CompletedTask;
    }

    public byte[]? EncryptFrame(ReadOnlySpan<byte> opusPayload, long sequence)
    {
        lock (_gate)
        {
            if (!_active || _channelId is not { } channelId ||
                _sendKey is null || _epoch == Guid.Empty || !_e2ee.IsReady ||
                _e2ee.LocalUserId is not { } senderId)
            {
                return null;
            }

            var (epoch, key) = CurrentSendKeyLocked();

            try
            {
                return VoiceE2eeCrypto.EncryptFrame(
                    FrameCipherLocked(epoch, key, senderId),
                    channelId,
                    epoch,
                    senderId,
                    sequence,
                    opusPayload);
            }
            catch (Exception)
            {
                return null;
            }
        }
    }

    /// <summary>
    /// Seals one image of this device's screen share with the key of the
    /// call; null without one (nothing goes out unencrypted).
    /// </summary>
    public byte[]? SealScreenFrame(ReadOnlySpan<byte> image)
    {
        Guid channelId;
        Guid epoch;
        Guid senderId;
        byte[] key;
        long sequence;
        lock (_gate)
        {
            if (!_active || _channelId is not { } channel || _sendKey is null || _epoch == Guid.Empty ||
                !_e2ee.IsReady || _e2ee.LocalUserId is not { } self)
            {
                return null;
            }

            channelId = channel;
            senderId = self;
            (epoch, key) = CurrentSendKeyLocked();
            key = (byte[])key.Clone();
            sequence = _lastScreenSequence = Math.Max(
                _lastScreenSequence + 1,
                _timeProvider.GetUtcNow().ToUnixTimeMilliseconds());
        }

        // Sealing an image takes a moment; outside the lock the audio path
        // goes on meanwhile.
        try
        {
            return ScreenFrameCrypto.Seal(key, channelId, epoch, senderId, sequence, image);
        }
        catch (E2eeException)
        {
            return null;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    /// <summary>
    /// Opens an image of <paramref name="senderUserId"/>'s screen share with
    /// the key of the call. Only an image newer than the last one shown is
    /// taken: the server cannot show an earlier one as current.
    /// </summary>
    public ScreenFrameOpen TryOpenScreenFrame(Guid senderUserId, ReadOnlySpan<byte> frame, out byte[]? image)
    {
        image = null;
        if (!ScreenFrameCrypto.TryReadHeader(frame, out var epoch, out var sequence))
        {
            return ScreenFrameOpen.NoKey;
        }

        Guid channelId;
        byte[] key;
        lock (_gate)
        {
            if (!_active || _channelId is not { } channel ||
                !_peers.ContainsKey(senderUserId) ||
                !MayHoldKeyLocked(senderUserId) ||
                !_receiveKeys.TryGetValue(epoch, out var known) ||
                (_supersededAt.TryGetValue(epoch, out var supersededAt) &&
                 _timeProvider.GetUtcNow().ToUnixTimeMilliseconds() - supersededAt > (long)SupersededEpochGrace.TotalMilliseconds))
            {
                return ScreenFrameOpen.NoKey;
            }

            if (_screenShown.TryGetValue(senderUserId, out var shown) && sequence <= shown)
            {
                return ScreenFrameOpen.Stale;
            }

            channelId = channel;
            key = (byte[])known.Key.Clone();
        }

        var opened = ScreenFrameCrypto.TryOpen(frame, key, channelId, senderUserId);
        CryptographicOperations.ZeroMemory(key);
        if (opened is null)
        {
            return ScreenFrameOpen.NoKey;
        }

        lock (_gate)
        {
            // Checked again: another image may have been shown meanwhile.
            if (_screenShown.TryGetValue(senderUserId, out var shown) && sequence <= shown)
            {
                CryptographicOperations.ZeroMemory(opened);
                return ScreenFrameOpen.Stale;
            }

            _screenShown[senderUserId] = sequence;
        }

        image = opened;
        return ScreenFrameOpen.Opened;
    }

    /// <summary>The epoch and key frames go out under now (the previous ones during a routine change).</summary>
    private (Guid Epoch, byte[] Key) CurrentSendKeyLocked()
    {
        if (_previousSend is { } previous)
        {
            if (_timeProvider.GetUtcNow().ToUnixTimeMilliseconds() < previous.UntilUnixMs &&
                _receiveKeys.ContainsKey(previous.Epoch))
            {
                return (previous.Epoch, previous.Key);
            }

            _previousSend = null;
        }

        return (_epoch, _sendKey!);
    }

    /// <summary>The participant the relay names by <paramref name="index"/> (its number in the room).</summary>
    public bool TryGetSpeaker(ushort index, out Guid userId)
    {
        lock (_gate)
        {
            return _speakers.TryGetValue(index, out userId);
        }
    }

    /// <summary>The frame key of <paramref name="sender"/> in <paramref name="epoch"/>, made on first use.</summary>
    private AesGcm FrameCipherLocked(Guid epoch, byte[] epochKey, Guid sender)
    {
        if (!_frameCiphers.TryGetValue((epoch, sender), out var cipher))
        {
            cipher = VoiceE2eeCrypto.CreateFrameCipher(epochKey, _channelId!.Value, epoch, sender);
            _frameCiphers[(epoch, sender)] = cipher;
        }

        return cipher;
    }

    /// <summary>Drops the frame keys of an epoch whose key is gone.</summary>
    private void ForgetFrameCiphersLocked(Guid epoch)
    {
        foreach (var entry in _frameCiphers.Where(pair => pair.Key.Epoch == epoch).ToArray())
        {
            entry.Value.Dispose();
            _frameCiphers.Remove(entry.Key);
        }
    }

    public bool TryDecryptFrame(
        Guid senderUserId,
        long senderSequence,
        ReadOnlySpan<byte> frame,
        out byte[] opusPayload)
    {
        opusPayload = [];
        lock (_gate)
        {
            // Only from someone who may hold the key: in a private room a
            // participant the list does not make a member is never heard,
            // also not through a member who sends in their name.
            if (!_active || _channelId is not { } channelId ||
                !_peers.ContainsKey(senderUserId) ||
                !MayHoldKeyLocked(senderUserId) ||
                !VoiceE2eeCrypto.TryReadEpochTag(frame, out var tag))
            {
                return false;
            }

            // The frame names its epoch by two bytes; should two keys share
            // them, each is tried (the tag of the AEAD decides).
            var now = _timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
            var plaintext = new byte[VoiceE2eeCrypto.MaxFrameOpusSize];
            var epoch = Guid.Empty;
            var length = 0;
            foreach (var (candidate, key) in _receiveKeys)
            {
                if (key.Tag != tag ||
                    (_supersededAt.TryGetValue(candidate, out var supersededAt) &&
                     now - supersededAt > (long)SupersededEpochGrace.TotalMilliseconds))
                {
                    continue;
                }

                if (VoiceE2eeCrypto.TryDecryptFrame(
                        frame,
                        FrameCipherLocked(candidate, key.Key, senderUserId),
                        channelId,
                        candidate,
                        senderUserId,
                        senderSequence,
                        plaintext,
                        out length))
                {
                    epoch = candidate;
                    break;
                }
            }

            if (epoch == Guid.Empty)
            {
                CryptographicOperations.ZeroMemory(plaintext);
                return false;
            }

            // Checked only after authentication, so forged frames cannot
            // advance the window. A malicious relay can no longer replay or
            // duplicate frames it has seen.
            if (!_frameReplay.TryGetValue((epoch, senderUserId), out var window))
            {
                window = new VoiceReplayWindow();
                _frameReplay[(epoch, senderUserId)] = window;
                _frameReplayOrder.Enqueue((epoch, senderUserId));
                while (_frameReplayOrder.Count > MaxFrameReplayWindows)
                {
                    _frameReplay.Remove(_frameReplayOrder.Dequeue());
                }
            }

            if (!window.TryAccept(senderSequence))
            {
                CryptographicOperations.ZeroMemory(plaintext);
                return false;
            }

            opusPayload = plaintext.AsSpan(0, length).ToArray();
            CryptographicOperations.ZeroMemory(plaintext);
            return true;
        }
    }

    private async Task RefreshPeersAsync(CancellationToken cancellationToken)
    {
        Guid channelId;
        lock (_gate)
        {
            if (!_active || _channelId is not { } channel)
            {
                return;
            }

            channelId = channel;
        }

        await _refreshGate.WaitAsync(cancellationToken);
        try
        {
            var peers = await _realtime.GetVoicePeersAsync(channelId, cancellationToken);
            if (peers.Length == 0)
            {
                lock (_gate)
                {
                    SetPendingLocked(
                        AppLocalization.Translate("Warte auf die Teilnehmerliste …"),
                        AppLocalization.Translate("Die Teilnehmerliste kommt nicht an: Du hörst nichts, und niemand hört dich. Verlasse Voice und tritt neu bei."));
                }

                return;
            }

            // Who the members of a private room are must be known before the
            // key goes to anyone; asking takes a moment, so it is done here,
            // outside the lock, and only when due.
            if (TakeRoomMembersCheck(channelId, peers))
            {
                await CheckRoomMembersAsync(channelId, peers, cancellationToken);
            }

            VoiceKeyDeliveryDto[] deliveries = [];
            VoicePeerDto[] holders = [];
            var sentEpoch = Guid.Empty;
            var requestKey = false;
            NewEpoch? newEpoch = null;
            lock (_gate)
            {
                if (!_active || _channelId != channelId)
                {
                    return;
                }

                _peers.Clear();
                _speakers.Clear();
                foreach (var peer in peers)
                {
                    _peers[peer.UserId] = peer;
                    if (peer.Index is > 0 and <= ushort.MaxValue)
                    {
                        _speakers[(ushort)peer.Index] = peer.UserId;
                    }
                }

                // The key is bound to those who may hold it: in a private
                // room only its members. A member whose list says otherwise
                // than the leader's does not take the key (and checks the
                // list again).
                holders = KeyHoldersLocked(peers);
                _rosterHash = ComputeRosterHash(holders);

                var unseen = UnseenPeersLocked(channelId, peers);
                if (unseen is null)
                {
                    HaltLocked(
                        AppLocalization.Translate("Warte auf die Teilnehmerliste …"),
                        AppLocalization.Translate("Die Teilnehmerliste kommt nicht an: Du hörst nichts, und niemand hört dich. Verlasse Voice und tritt neu bei."));
                    return;
                }

                if (unseen.Length > 0)
                {
                    // Usually a member who has just joined and is not shown
                    // yet; for longer, someone the server lists that nobody
                    // can see, and nobody gets a key until that is settled.
                    HaltLocked(
                        unseen.Length == 1
                            ? AppLocalization.Format("{0} ist laut Server im Raum, wird hier aber noch nicht angezeigt …", unseen[0].DisplayName)
                            : AppLocalization.Format("{0} Teilnehmer sind laut Server im Raum, werden hier aber noch nicht angezeigt …", unseen.Length),
                        unseen.Length == 1
                            ? AppLocalization.Format("Angehalten: {0} ist laut Server im Raum, wird hier aber nicht angezeigt. Bis das übereinstimmt, hört niemand etwas.", unseen[0].DisplayName)
                            : AppLocalization.Format("Angehalten: {0} Teilnehmer sind laut Server im Raum, werden hier aber nicht angezeigt. Bis das übereinstimmt, hört niemand etwas.", unseen.Length));
                    return;
                }

                if (RoomMembersProblemLocked() is { } problem)
                {
                    // Without a list that holds, this device neither hands
                    // the key to anyone nor takes it from anyone.
                    _sendKey = null;
                    _keyRosterHash = string.Empty;
                    _epoch = Guid.Empty;
                    SetProblemLocked(problem);
                    return;
                }

                // Members without a device get no key: they hear nothing,
                // and everyone is told (presence), but the others talk on.
                var leader = GetLeader(holders);
                if (leader is null)
                {
                    SetProblemLocked(SelfNotAdmittedLocked()
                        ? NotAdmittedText()
                        : AppLocalization.Translate("Niemand im Raum hat einen Schlüssel für die Verschlüsselung; es hört niemand etwas."));
                    _sendKey = null;
                    return;
                }

                if (leader.UserId == _e2ee.LocalUserId)
                {
                    if (_sendKey is null ||
                        !string.Equals(_keyRosterHash, _rosterHash, StringComparison.Ordinal) ||
                        RekeyDueLocked())
                    {
                        // Strictly increasing: members reject envelopes older
                        // than the newest one they have from this device.
                        // The newest own epoch is remembered across
                        // restarts: with a clock that has gone back since,
                        // members would reject every new key until the
                        // time has caught up.
                        newEpoch = new NewEpoch(
                            Guid.NewGuid(),
                            Math.Max(
                                _timeProvider.GetUtcNow().ToUnixTimeMilliseconds(),
                                _newestEnvelope.GetValueOrDefault(OwnOrigin(channelId)) + 1),
                            RandomNumberGenerator.GetBytes(32),
                            _rosterHash);
                    }
                    else
                    {
                        SetActiveLocked();
                    }
                }
                else if (_sendKey is not null &&
                         string.Equals(_keyRosterHash, _rosterHash, StringComparison.Ordinal))
                {
                    SetActiveLocked();
                }
                else
                {
                    if (!string.Equals(_keyRosterHash, _rosterHash, StringComparison.Ordinal))
                    {
                        _sendKey = null;
                        _keyRosterHash = string.Empty;
                        _epoch = Guid.Empty;
                    }

                    if (SelfNotAdmittedLocked())
                    {
                        // Nobody hands this device the key; asking for it
                        // would only keep the members busy.
                        SetProblemLocked(NotAdmittedText());
                    }
                    else
                    {
                        SetWaitingForLocked(leader.DisplayName);
                        requestKey = true;
                    }
                }
            }

            if (newEpoch is { } created)
            {
                // Wrapping costs a key agreement and a signature per device
                // (tens of milliseconds in a full room); done under the lock,
                // it stalled the capture and receive paths that need it for
                // every frame. Refreshes are serialized by _refreshGate, so
                // only a stop or a channel change can intervene.
                Exception? wrapError = null;
                try
                {
                    deliveries = _e2ee.CreateVoiceKeyDeliveries(
                            channelId,
                            created.Epoch,
                            created.CreatedAtUnixMs,
                            created.RosterHash,
                            created.Key,
                            holders)
                        .ToArray();
                }
                catch (Exception exception)
                {
                    wrapError = exception;
                }

                lock (_gate)
                {
                    var current = _active && _channelId == channelId &&
                                  string.Equals(_rosterHash, created.RosterHash, StringComparison.Ordinal);
                    if (wrapError is not null || !current)
                    {
                        // Sending with a key nobody received would only
                        // produce silence, and with the old key the departed
                        // members could still listen.
                        CryptographicOperations.ZeroMemory(created.Key);
                        deliveries = [];
                        if (current)
                        {
                            _sendKey = null;
                            _keyRosterHash = string.Empty;
                            _epoch = Guid.Empty;
                            SetProblemLocked(AppLocalization.Format(
                                "Der Schlüssel konnte nicht verteilt werden ({0}): Niemand hört etwas. Verlasse Voice und tritt neu bei.",
                                wrapError!.Message));
                        }
                    }
                    else
                    {
                        if (string.Equals(_keyRosterHash, created.RosterHash, StringComparison.Ordinal))
                        {
                            ClientLog.Information("Voice E2EE: routine key change for an unchanged roster.");
                        }

                        RememberEnvelopeLocked(OwnOrigin(channelId), created.CreatedAtUnixMs);
                        SetLocalEpochLocked(created.Epoch, created.CreatedAtUnixMs, created.Key, created.RosterHash);
                        sentEpoch = created.Epoch;
                    }
                }
            }

            if (deliveries.Length > 0)
            {
                await SendDeliveriesAsync(channelId, sentEpoch, deliveries, giveUpEpochOnFailure: true);
            }

            if (requestKey && !IsReady)
            {
                _ = RequestKeyWithRetryAsync(channelId);
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            SetProblem(AppLocalization.Format(
                "Die Verschlüsselung ist gestört ({0}). Verlasse Voice und tritt neu bei.", exception.Message));
        }
        finally
        {
            _refreshGate.Release();
            // On every way out: the paths that stop early (a peer without
            // E2EE, one nobody can see) change the status as well, and the
            // interface kept showing the previous one.
            StateChanged?.Invoke();
        }
    }

    private void SetLocalEpochLocked(Guid epoch, long createdAtUnixMs, byte[] key, string rosterHash)
    {
        KeepPreviousSendKeyLocked(rosterHash);
        _epoch = epoch;
        _epochCreatedAtUnixMs = createdAtUnixMs;
        _sendKey = key;
        _keyRosterHash = rosterHash;
        _receiveKeys[epoch] = (key, createdAtUnixMs, VoiceE2eeCrypto.EpochTag(epoch));
        TrimReceiveKeysLocked(epoch);
        SetActiveLocked();
    }

    /// <summary>A key the leader created and has yet to wrap for the roster.</summary>
    private readonly record struct NewEpoch(Guid Epoch, long CreatedAtUnixMs, byte[] Key, string RosterHash);

    /// <param name="giveUpEpochOnFailure">
    /// True for a new epoch: if nobody can receive it, sending with it would
    /// only produce silence. False for a resend to one member: the epoch the
    /// others already hold stays in use.
    /// </param>
    private async Task SendDeliveriesAsync(
        Guid channelId,
        Guid epoch,
        IReadOnlyList<VoiceKeyDeliveryDto> deliveries,
        bool giveUpEpochOnFailure)
    {
        Exception? lastError = null;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                var batch = new List<VoiceKeyDeliveryDto>(24);
                var batchBytes = 0;
                foreach (var delivery in deliveries)
                {
                    if (batch.Count > 0 &&
                        (batch.Count >= 32 || batchBytes + delivery.Envelope.Length > 24_000))
                    {
                        await _realtime.SendVoiceKeysAsync(channelId, batch.ToArray());
                        batch.Clear();
                        batchBytes = 0;
                    }

                    batch.Add(delivery);
                    batchBytes += delivery.Envelope.Length;
                }

                if (batch.Count > 0)
                {
                    await _realtime.SendVoiceKeysAsync(channelId, batch.ToArray());
                }

                if (giveUpEpochOnFailure)
                {
                    SetActive();
                }

                return;
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                lastError = exception;
                if (attempt < 2)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(400 * (attempt + 1)));
                }
            }
        }

        if (!giveUpEpochOnFailure)
        {
            // Only the member who asked lacks the key, and the room is told
            // by that member; this device and the others talk on.
            ClientLog.Warning("Voice E2EE: could not hand the current key to a member again: {Message}", lastError?.Message);
            return;
        }

        lock (_gate)
        {
            // A newer epoch may have replaced this one meanwhile; only the
            // epoch that could not be delivered is given up.
            if (_channelId != channelId || _epoch != epoch)
            {
                return;
            }

            _sendKey = null;
            _keyRosterHash = string.Empty;
            _epoch = Guid.Empty;
            SetProblemLocked(AppLocalization.Format(
                "Der Schlüssel konnte nicht verteilt werden ({0}): Niemand hört etwas. Verlasse Voice und tritt neu bei.",
                lastError?.Message ?? "?"));
        }
        StateChanged?.Invoke();
    }

    private void OnVoiceKeyReceived(VoiceKeyReceivedDto message)
    {
        VoicePeerDto[] holders;
        lock (_gate)
        {
            if (!_active || _channelId != message.ChannelId)
            {
                return;
            }

            // A key from someone who may not hold it is not even opened: in
            // a private room only its members hand it out.
            holders = KeyHoldersLocked(_peers.Values);
        }

        VoiceKeyUnwrapResult? result;
        try
        {
            result = _e2ee.TryUnwrapVoiceKey(message, holders);
        }
        catch (Exception)
        {
            return;
        }

        if (result is null)
        {
            return;
        }

        var requestFresh = false;
        var unproven = false;
        lock (_gate)
        {
            if (!_active || _channelId != message.ChannelId)
            {
                CryptographicOperations.ZeroMemory(result.Key);
                return;
            }

            var leader = GetLeader(KeyHoldersLocked(_peers.Values));
            if (leader is null ||
                leader.UserId != message.FromUserId ||
                !string.Equals(result.RosterHash, _rosterHash, StringComparison.Ordinal))
            {
                CryptographicOperations.ZeroMemory(result.Key);
                if (_privateRoom && leader?.UserId == message.FromUserId)
                {
                    // The leader binds its key to other members than this
                    // device knows of: the owner may have changed the list.
                    _roomMembersRecheck = true;
                }

                QueueRefreshLocked();
                return;
            }

            var origin = (message.ChannelId, result.SenderUserId, result.SenderDeviceId);
            if (!_newestEnvelope.TryGetValue(origin, out var newest))
            {
                // The first key from this leader device. Its envelopes are
                // signed, but nothing in one that it handed out on its own
                // shows when: the server could pass on one it recorded in an
                // earlier session, together with that session's roster, and
                // this device would speak with a key former members hold and
                // play audio recorded back then. Only an answer to one of
                // this device's own requests proves the key is current.
                if (!TakeRequestNonceLocked(result.RequestNonce))
                {
                    CryptographicOperations.ZeroMemory(result.Key);
                    unproven = true;
                    if (++_unprovenKeys > MaxUnprovenKeys)
                    {
                        // Someone hands out keys that answer none of this
                        // device's requests; asking again will not help.
                        if (_sendKey is null)
                        {
                            SetProblemLocked(AppLocalization.Format(
                                "Angehalten: Die Schlüssel von {0} sind nicht nachweisbar frisch. Verlasse Voice und tritt neu bei.",
                                leader.DisplayName));
                        }
                    }
                    else
                    {
                        if (_sendKey is null)
                        {
                            SetWaitingForLocked(leader.DisplayName);
                        }

                        requestFresh = true;
                    }
                }
            }
            else if (result.CreatedAtUnixMs < newest ||
                     (result.CreatedAtUnixMs == newest && !_receiveKeys.ContainsKey(result.Epoch)))
            {
                // Older than the newest epoch of this leader device: a
                // replay. Exactly as new only counts for an epoch held right
                // now (the leader sending it again). After a restart the
                // epoch is unknown, and accepting it once more would let a
                // server replay the audio already heard with it; a member
                // who comes back gets a new epoch (see VoicePeerDto.SessionId).
                CryptographicOperations.ZeroMemory(result.Key);
                return;
            }

            if (!unproven)
            {
                AdoptLocked(origin, result);
            }
        }

        if (requestFresh)
        {
            // Ask for the same key again, this time as an answer: the leader
            // resends its current epoch with the nonce signed in.
            _ = RequestKeyWithRetryAsync(message.ChannelId);
        }

        StateChanged?.Invoke();
    }

    private void AdoptLocked((Guid Channel, Guid User, Guid Device) origin, VoiceKeyUnwrapResult result)
    {
        _unprovenKeys = 0;
        RememberEnvelopeLocked(origin, result.CreatedAtUnixMs);

        if (_receiveKeys.TryGetValue(result.Epoch, out var known))
        {
            // The leader sends the current epoch again, e.g. because this
            // device dropped its send key while the roster flickered. It used
            // to be ignored, leaving the device unable to speak.
            var readopt = _sendKey is null &&
                          !_supersededAt.ContainsKey(result.Epoch) &&
                          CryptographicOperations.FixedTimeEquals(known.Key, result.Key);
            CryptographicOperations.ZeroMemory(result.Key);
            if (!readopt)
            {
                return;
            }

            _epoch = result.Epoch;
            _epochCreatedAtUnixMs = known.CreatedAtUnixMs;
            _sendKey = known.Key;
            _keyRosterHash = result.RosterHash;
            SetActiveLocked();
        }
        else
        {
            AdoptReceivedEpochLocked(result);
        }
    }

    /// <summary>
    /// True (once) for the nonce of one of this device's key requests that
    /// is still open.
    /// </summary>
    private bool TakeRequestNonceLocked(string? nonce)
    {
        var now = _timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
        foreach (var expired in _requestNonces.Where(pair => pair.Value <= now).Select(pair => pair.Key).ToArray())
        {
            _requestNonces.Remove(expired);
        }

        return nonce is not null && _requestNonces.Remove(nonce);
    }

    private string NewRequestNonceLocked()
    {
        var now = _timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
        while (_requestNonces.Count >= MaxOpenRequestNonces)
        {
            _requestNonces.Remove(_requestNonces.MinBy(pair => pair.Value).Key);
        }

        var nonce = VoiceE2eeCrypto.NewRequestNonce();
        _requestNonces[nonce] = now + (long)RequestNonceLifetime.TotalMilliseconds;
        return nonce;
    }

    private void AdoptReceivedEpochLocked(VoiceKeyUnwrapResult result)
    {
        KeepPreviousSendKeyLocked(result.RosterHash);
        _epoch = result.Epoch;
        _epochCreatedAtUnixMs = result.CreatedAtUnixMs;
        _sendKey = result.Key;
        _keyRosterHash = result.RosterHash;
        _receiveKeys[result.Epoch] = (result.Key, result.CreatedAtUnixMs, VoiceE2eeCrypto.EpochTag(result.Epoch));
        TrimReceiveKeysLocked(result.Epoch);
        SetActiveLocked();
    }

    /// <summary>
    /// Before a new epoch replaces the current one: a routine rekey (same
    /// roster) keeps sending under the current key for
    /// <see cref="RekeySwitchDelay"/>; after a roster change the new key is
    /// used at once.
    /// </summary>
    private void KeepPreviousSendKeyLocked(string newRosterHash)
    {
        _previousSend = _sendKey is not null &&
                        _epoch != Guid.Empty &&
                        string.Equals(_keyRosterHash, newRosterHash, StringComparison.Ordinal) &&
                        _receiveKeys.ContainsKey(_epoch)
            ? (_epoch, _sendKey, _timeProvider.GetUtcNow().ToUnixTimeMilliseconds() + (long)RekeySwitchDelay.TotalMilliseconds)
            : null;
    }

    /// <summary>True when this device's current epoch is due for a routine rekey.</summary>
    private bool RekeyDueLocked() =>
        _sendKey is not null &&
        _epochCreatedAtUnixMs > 0 &&
        _timeProvider.GetUtcNow().ToUnixTimeMilliseconds() - _epochCreatedAtUnixMs >=
        (long)RekeyInterval.TotalMilliseconds;

    /// <summary>The epoch of the newest key this device holds (tests wait for a change).</summary>
    internal Guid CurrentEpoch
    {
        get
        {
            lock (_gate)
            {
                return _epoch;
            }
        }
    }

    /// <summary>
    /// Runs every few seconds during an encrypted call: erases keys whose
    /// grace period is over and, on the leader, starts the routine rekey; in
    /// a private room it checks the members again once that is due.
    /// </summary>
    internal void MaintainKeys()
    {
        bool refresh;
        lock (_gate)
        {
            if (!_active || _channelId is null)
            {
                return;
            }

            PurgeExpiredEpochsLocked();
            refresh = (_e2ee.LocalUserId is { } self &&
                       GetLeader(KeyHoldersLocked(_peers.Values))?.UserId == self &&
                       RekeyDueLocked()) ||
                      RoomMembersDueLocked(_peers.Values);
        }

        if (refresh)
        {
            QueueRefresh();
        }
    }

    /// <summary>
    /// Erases superseded epochs whose grace period is over. Their frames are
    /// refused anyway; keeping the keys in memory (up to three, for as long
    /// as the call lasted) only meant that a memory dump could still open
    /// audio recorded earlier.
    /// </summary>
    private void PurgeExpiredEpochsLocked()
    {
        var now = _timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
        foreach (var (epoch, supersededAt) in _supersededAt.ToArray())
        {
            if (now - supersededAt <= (long)SupersededEpochGrace.TotalMilliseconds)
            {
                continue;
            }

            _supersededAt.Remove(epoch);
            ForgetFrameCiphersLocked(epoch);
            if (_receiveKeys.Remove(epoch, out var value) &&
                !ReferenceEquals(value.Key, _sendKey) &&
                !(_previousSend is { } previous && ReferenceEquals(previous.Key, value.Key)))
            {
                CryptographicOperations.ZeroMemory(value.Key);
            }

            if (_previousSend is { } stale && stale.Epoch == epoch)
            {
                _previousSend = null;
            }
        }
    }

    private void RememberEnvelopeLocked((Guid Channel, Guid User, Guid Device) origin, long createdAtUnixMs)
    {
        if (_newestEnvelope.TryGetValue(origin, out var newest))
        {
            if (createdAtUnixMs <= newest)
            {
                return;
            }

            _newestEnvelope[origin] = createdAtUnixMs;
        }
        else
        {
            if (_newestEnvelope.Count >= MaxRememberedEnvelopeOrigins)
            {
                _newestEnvelope.Remove(_newestEnvelope.MinBy(pair => pair.Value).Key);
            }

            _newestEnvelope[origin] = createdAtUnixMs;
        }

        _envelopeStore?.Save(new Dictionary<(Guid, Guid, Guid), long>(_newestEnvelope));
    }

    private void TrimReceiveKeysLocked(Guid keepEpoch)
    {
        var now = _timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
        _supersededAt.Remove(keepEpoch);
        foreach (var epoch in _receiveKeys.Keys.Where(epoch => epoch != keepEpoch))
        {
            _supersededAt.TryAdd(epoch, now);
        }

        var stale = _receiveKeys
            .Where(pair => pair.Key != keepEpoch)
            .OrderByDescending(pair => pair.Value.CreatedAtUnixMs)
            .Skip(3)
            .Select(pair => pair.Key)
            .ToArray();
        foreach (var epoch in stale)
        {
            ForgetFrameCiphersLocked(epoch);
            if (_receiveKeys.Remove(epoch, out var value) &&
                !ReferenceEquals(value.Key, _sendKey))
            {
                CryptographicOperations.ZeroMemory(value.Key);
            }

            _supersededAt.Remove(epoch);
        }
    }

    private async Task RequestKeyWithRetryAsync(Guid channelId)
    {
        // One loop at a time: every refresh and every unanswered envelope
        // asks for a key, and parallel loops multiplied the requests.
        if (Interlocked.Exchange(ref _requestLoopRunning, 1) == 1)
        {
            return;
        }

        try
        {
            for (var attempt = 0; attempt < 4; attempt++)
            {
                if (attempt > 0)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(700 * attempt));
                }

                string nonce;
                lock (_gate)
                {
                    // Also once this device has given up on keys that are
                    // not provably fresh: a round of retries under way went
                    // on asking for seconds after that. Nor where the list of
                    // a private room leaves this device out: nobody answers.
                    if (!_active || _channelId != channelId || _sendKey is not null ||
                        _unprovenKeys > MaxUnprovenKeys || LeftOutLocked())
                    {
                        return;
                    }

                    nonce = NewRequestNonceLocked();
                }

                try
                {
                    await _realtime.RequestVoiceKeyAsync(channelId, nonce);
                }
                catch (Exception)
                {
                    return;
                }
            }
        }
        finally
        {
            Volatile.Write(ref _requestLoopRunning, 0);
        }
    }

    private bool IsChannel(Guid channelId)
    {
        lock (_gate)
        {
            return _active && _channelId == channelId;
        }
    }

    private void OnVoiceKeyRequested(VoiceKeyRequestedDto message)
    {
        Guid channelId;
        Guid epoch;
        long createdAt;
        string rosterHash;
        byte[] key;
        VoicePeerDto[] peers;
        // A key goes out only as the answer to a request this device can
        // prove fresh: without a valid nonce there is nothing to answer.
        if (!VoiceE2eeCrypto.IsValidRequestNonce(message.Nonce))
        {
            return;
        }

        var nonce = message.Nonce;
        lock (_gate)
        {
            if (!_active || _channelId != message.ChannelId ||
                GetLeader(KeyHoldersLocked(_peers.Values))?.UserId != _e2ee.LocalUserId)
            {
                return;
            }

            if (_sendKey is null || _epoch == Guid.Empty ||
                !string.Equals(_keyRosterHash, _rosterHash, StringComparison.Ordinal))
            {
                // No key to hand out (e.g. the last distribution failed):
                // a member waiting for one is the cue to create it.
                QueueRefreshLocked();
                return;
            }

            // Only the member who asked needs the key again. Re-wrapping it
            // for everyone on every request made a full room's joins a storm
            // of key agreements and deliveries that ran into the rate limit.
            if (!_peers.TryGetValue(message.RequesterUserId, out var requester))
            {
                // Not in our roster yet: the refresh brings them in and
                // distributes a key that covers them.
                QueueRefreshLocked();
                return;
            }

            // In a private room only its members get the key. Whether a
            // newcomer is one, the refresh their arrival brought has asked.
            if (!MayHoldKeyLocked(requester.UserId))
            {
                return;
            }

            // One resend per member at a time; requests that arrive meanwhile
            // are answered by it.
            if (!_resendsInFlight.Add(message.RequesterUserId))
            {
                return;
            }

            channelId = message.ChannelId;
            epoch = _epoch;
            createdAt = _epochCreatedAtUnixMs;
            rosterHash = _keyRosterHash;
            key = (byte[])_sendKey.Clone();
            peers = [requester];
        }

        _ = ResendKeyAsync(channelId, epoch, createdAt, rosterHash, key, peers, nonce);
    }

    private async Task ResendKeyAsync(
        Guid channelId,
        Guid epoch,
        long createdAtUnixMs,
        string rosterHash,
        byte[] key,
        IReadOnlyList<VoicePeerDto> peers,
        string? requestNonce)
    {
        try
        {
            var deliveries = _e2ee.CreateVoiceKeyDeliveries(
                channelId,
                epoch,
                createdAtUnixMs,
                rosterHash,
                key,
                peers,
                requestNonce);
            if (deliveries.Count > 0)
            {
                await SendDeliveriesAsync(channelId, epoch, deliveries, giveUpEpochOnFailure: false);
            }
        }
        catch (Exception exception)
        {
            ClientLog.Warning(exception, "Voice E2EE: could not wrap the current key for a member again.");
        }
        finally
        {
            System.Security.Cryptography.CryptographicOperations.ZeroMemory(key);
            lock (_gate)
            {
                foreach (var peer in peers)
                {
                    _resendsInFlight.Remove(peer.UserId);
                }
            }
        }
    }

    private void OnPresenceChanged(PresenceUserDto user)
    {
        lock (_gate)
        {
            if (!_active || _channelId is not { } channelId)
            {
                return;
            }

            if (user.VoiceChannelId != channelId && !_peers.ContainsKey(user.Id))
            {
                return;
            }
        }

        QueueRefresh();
    }

    private void OnPresenceSnapshot(PresenceSnapshotDto snapshot)
    {
        lock (_gate)
        {
            if (!_active || _channelId is not { } channelId)
            {
                return;
            }

            if (!snapshot.Users.Any(user => user.VoiceChannelId == channelId) &&
                _peers.Count == 0)
            {
                return;
            }
        }

        QueueRefresh();
    }

    private void OnPresenceRemoved(Guid userId)
    {
        lock (_gate)
        {
            if (!_active || !_peers.ContainsKey(userId))
            {
                return;
            }
        }

        QueueRefresh();
    }

    private void OnDeviceKeysAccepted()
    {
        lock (_gate)
        {
            if (!_active || _channelId is null)
            {
                return;
            }

            // The device that was just accepted has no key yet, and its
            // owner may have stopped asking. As leader, hand out a new epoch
            // to everyone; as member, the refresh asks the leader again.
            if (GetLeader(KeyHoldersLocked(_peers.Values))?.UserId == _e2ee.LocalUserId)
            {
                _keyRosterHash = string.Empty;
            }

            // The accepted change may be the private room owner's identity,
            // which kept its list from holding until now.
            if (_privateRoom)
            {
                _roomMembersRecheck = true;
            }
        }

        QueueRefresh();
    }

    private void OnReconnected()
    {
        lock (_gate)
        {
            if (!_active || _channelId is null)
            {
                return;
            }
        }

        QueueRefresh();
    }

    private void QueueRefresh()
    {
        if (Interlocked.Exchange(ref _refreshQueued, 1) == 1)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            while (Interlocked.Exchange(ref _refreshQueued, 0) == 1)
            {
                try
                {
                    await RefreshPeersAsync(CancellationToken.None);
                }
                catch (Exception)
                {
                }
            }
        });
    }

    private void QueueRefreshLocked() => QueueRefresh();

    private void SetProblem(string status)
    {
        lock (_gate)
        {
            if (!_active)
            {
                return;
            }

            SetProblemLocked(status);
        }

        StateChanged?.Invoke();
    }

    private void SetActive()
    {
        lock (_gate)
        {
            if (!_active || _sendKey is null)
            {
                return;
            }

            SetActiveLocked();
        }

        StateChanged?.Invoke();
    }

    private void SetActiveLocked()
    {
        _statusKind = StatusKind.Active;
        _statusText = AppLocalization.Translate(ActiveText);
        _overdueText = null;
    }

    /// <summary>
    /// Starting, or waiting for something that usually comes within a
    /// second. The clock keeps running through further pending states, so
    /// that a wait made of several steps still turns into a problem.
    /// </summary>
    private void SetPendingLocked(string text, string overdueText)
    {
        if (_statusKind != StatusKind.Pending)
        {
            _pendingSinceUnixMs = _timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
        }

        _statusKind = StatusKind.Pending;
        _statusText = text;
        _overdueText = overdueText;
    }

    private void SetWaitingForLocked(string leaderName) =>
        SetPendingLocked(
            AppLocalization.Format("Warte auf den Schlüssel von {0}…", leaderName),
            AppLocalization.Format("Kein Schlüssel von {0}: Du hörst nichts, und niemand hört dich. Verlasse Voice und tritt neu bei.", leaderName));

    /// <summary>Something waiting will not fix: shown in red at once.</summary>
    private void SetProblemLocked(string text)
    {
        _statusKind = StatusKind.Problem;
        _statusText = text;
        _overdueText = null;
    }

    private bool IsOverdueLocked() =>
        _statusKind == StatusKind.Pending &&
        _overdueText is not null &&
        _timeProvider.GetUtcNow().ToUnixTimeMilliseconds() - _pendingSinceUnixMs >= (long)KeyWaitGrace.TotalMilliseconds;

    private void ClearLocked()
    {
        if (_sendKey is not null)
        {
            CryptographicOperations.ZeroMemory(_sendKey);
        }

        foreach (var key in _receiveKeys.Values
                     .Select(value => value.Key)
                     .Where(key => !ReferenceEquals(key, _sendKey)))
        {
            CryptographicOperations.ZeroMemory(key);
        }

        _receiveKeys.Clear();
        foreach (var cipher in _frameCiphers.Values)
        {
            cipher.Dispose();
        }

        _frameCiphers.Clear();
        _speakers.Clear();
        _supersededAt.Clear();
        _peers.Clear();
        _previousSend = null;
        _sendKey = null;
        _epoch = Guid.Empty;
        _epochCreatedAtUnixMs = 0;
        _keyRosterHash = string.Empty;
        _rosterHash = string.Empty;
        _requestNonces.Clear();
        _unprovenKeys = 0;
        _screenShown.Clear();
        _privateRoom = false;
        _roomMembers = null;
        _roomMembersAskedAtUnixMs = 0;
        _roomMembersCheckedAtUnixMs = 0;
        _roomMembersCovered = [];
        _roomMembersUnanswered = false;
        _roomMembersRecheck = false;
        _roomMembersTimer?.Dispose();
        _roomMembersTimer = null;
    }

    /// <summary>
    /// Key under which this device's own epochs are remembered. The store is
    /// local to the device, so the user is enough to tell them apart from
    /// the epochs received from other leaders (their devices are never empty).
    /// </summary>
    private (Guid Channel, Guid User, Guid Device) OwnOrigin(Guid channelId) =>
        (channelId, _e2ee.LocalUserId ?? Guid.Empty, Guid.Empty);

    /// <summary>
    /// Peers the server lists that the interface does not show in the voice
    /// room. Null while the interface has not reported for this room yet.
    /// </summary>
    private VoicePeerDto[]? UnseenPeersLocked(Guid channelId, VoicePeerDto[] peers)
    {
        if (_visible is not { } visible)
        {
            return [];
        }

        if (visible.Channel != channelId)
        {
            return null;
        }

        return peers
            .Where(peer => peer.UserId != _e2ee.LocalUserId && !visible.Users.Contains(peer.UserId))
            .ToArray();
    }

    private void HaltLocked(string status, string overdueStatus)
    {
        // Without a roster no key is accepted either: the listed leader
        // may be the very peer nobody can see.
        _peers.Clear();
        _speakers.Clear();
        _rosterHash = string.Empty;
        _sendKey = null;
        _keyRosterHash = string.Empty;
        _epoch = Guid.Empty;
        SetPendingLocked(status, overdueStatus);
    }

    private static VoicePeerDto? GetLeader(IEnumerable<VoicePeerDto> peers) =>
        peers.Where(peer => peer.Devices.Count > 0)
            .OrderBy(peer => peer.UserId)
            .FirstOrDefault();

    /// <summary>
    /// Who may hold the key of the call: everyone the server lists in a
    /// public room; in a private room only its members by the owner's signed
    /// list, and nobody while that list is not known or does not hold.
    /// </summary>
    private VoicePeerDto[] KeyHoldersLocked(IEnumerable<VoicePeerDto> peers) =>
        [.. peers.Where(peer => MayHoldKeyLocked(peer.UserId))];

    private bool MayHoldKeyLocked(Guid userId) =>
        !_privateRoom ||
        (_roomMembers is { State: RoomMemberListState.Verified } members && members.Members.Contains(userId));

    /// <summary>In a private room's call whose list does not make this account a member.</summary>
    private bool SelfNotAdmittedLocked() =>
        _privateRoom &&
        _roomMembers is { State: RoomMemberListState.Verified } members &&
        _e2ee.LocalUserId is { } self &&
        !members.Members.Contains(self);

    /// <summary>
    /// In a private room's call nobody hands this device the key: the list
    /// is not known or does not hold, or it does not make this account a
    /// member.
    /// </summary>
    private bool LeftOutLocked() =>
        _privateRoom && (_roomMembers is not { State: RoomMemberListState.Verified } || SelfNotAdmittedLocked());

    private static string NotAdmittedText() => AppLocalization.Translate(
        "Du bist nicht mit dem Raumcode beigetreten, und der Besitzer hat dich nicht aufgenommen: Niemand gibt dir den Schlüssel des Gesprächs, du hörst nichts, und niemand hört dich. Tritt mit dem Raumcode bei, oder bitte den Besitzer, dich aufzunehmen.");

    private const string UncheckableRoomMembers = "Die Mitgliederliste dieses Raums ist nicht prüfbar.";

    /// <summary>
    /// Why nobody may hold the key in this private room's call: its list is
    /// not known or does not hold, said as for its text. Null in a public
    /// room and while the list holds.
    /// </summary>
    private string? RoomMembersProblemLocked() =>
        !_privateRoom || _roomMembers is { State: RoomMemberListState.Verified }
            ? null
            : AppLocalization.Format(
                "Angehalten: {0} Bis das geklärt ist, hörst du nichts, und niemand hört dich.",
                AppLocalization.Translate(_roomMembers?.Problem ?? UncheckableRoomMembers));

    /// <summary>
    /// In a private room: its members are to be checked (again) before the
    /// key goes anywhere. On joining; when the roster brings someone the last
    /// check did not make a member, in a voice session it did not cover (they
    /// may just have joined with the code); when the user accepted changed
    /// devices, or the leader binds its key to other members than this device
    /// knows of; after a check that was not answered; and every
    /// <see cref="RoomMembersRefreshInterval"/>.
    /// </summary>
    private bool RoomMembersDueLocked(IEnumerable<VoicePeerDto> peers) =>
        _privateRoom &&
        (_roomMembers is null ||
         _roomMembersRecheck ||
         _roomMembersUnanswered ||
         _timeProvider.GetUtcNow().ToUnixTimeMilliseconds() - _roomMembersCheckedAtUnixMs >=
         (long)RoomMembersRefreshInterval.TotalMilliseconds ||
         peers.Any(peer => !MayHoldKeyLocked(peer.UserId) &&
                           !_roomMembersCovered.Contains((peer.UserId, peer.SessionId))));

    /// <summary>
    /// Whether the members are to be asked for now. A check due within
    /// <see cref="RoomMembersCheckSpacing"/> of the last one is made once the
    /// spacing is over.
    /// </summary>
    private bool TakeRoomMembersCheck(Guid channelId, VoicePeerDto[] peers)
    {
        lock (_gate)
        {
            if (!_active || _channelId != channelId || !RoomMembersDueLocked(peers))
            {
                return false;
            }

            var now = _timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
            var wait = _roomMembersAskedAtUnixMs + (long)RoomMembersCheckSpacing.TotalMilliseconds - now;
            if (wait > 0)
            {
                ScheduleRoomMembersCheckLocked(TimeSpan.FromMilliseconds(wait));
                return false;
            }

            // What asked for this check is served by it; whatever asks while
            // it runs gets the next one.
            _roomMembersAskedAtUnixMs = now;
            _roomMembersRecheck = false;
            _roomMembersUnanswered = false;
            return true;
        }
    }

    /// <summary>
    /// Asks the E2EE service for the members of this call's private room; it
    /// checks them as for the room's text. An answer that does not come
    /// (within <see cref="RoomMembersCheckTimeout"/>) leaves what was verified
    /// before, since a moment without the network must not silence the call,
    /// or, with nothing verified yet, nobody holding the key; either way it is
    /// asked again after the spacing.
    /// </summary>
    private async Task CheckRoomMembersAsync(Guid channelId, VoicePeerDto[] peers, CancellationToken cancellationToken)
    {
        RoomMemberListResult? answer = null;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(RoomMembersCheckTimeout);
            answer = await _e2ee.GetRoomMembersAsync(channelId, timeout.Token);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            ClientLog.Warning(exception, "Voice E2EE: could not check the members of the private room.");
        }

        lock (_gate)
        {
            if (!_active || _channelId != channelId)
            {
                return;
            }

            if (answer is null)
            {
                _roomMembersUnanswered = true;
                _roomMembers = _roomMembers is { State: RoomMemberListState.Verified } verified
                    ? verified
                    : new RoomMemberListResult(RoomMemberListState.Invalid, new HashSet<Guid>(), UncheckableRoomMembers);
                ScheduleRoomMembersCheckLocked(RoomMembersCheckSpacing);
                return;
            }

            _roomMembers = answer;
            _roomMembersCheckedAtUnixMs = _timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
            _roomMembersCovered = peers.Select(peer => (peer.UserId, peer.SessionId)).ToHashSet();
        }
    }

    /// <summary>Refreshes once <paramref name="delay"/> is over, for a check that had to wait; one at a time.</summary>
    private void ScheduleRoomMembersCheckLocked(TimeSpan delay)
    {
        if (_roomMembersTimer is not null)
        {
            return;
        }

        ITimer? timer = null;
        timer = _timeProvider.CreateTimer(
            _ =>
            {
                lock (_gate)
                {
                    // A stop or a new call has replaced it meanwhile.
                    if (!ReferenceEquals(_roomMembersTimer, timer))
                    {
                        return;
                    }

                    _roomMembersTimer = null;
                }

                timer!.Dispose();
                QueueRefresh();
            },
            null,
            delay,
            Timeout.InfiniteTimeSpan);
        _roomMembersTimer = timer;
    }

    private static string ComputeRosterHash(IEnumerable<VoicePeerDto> peers) =>
        VoiceE2eeCrypto.ComputeRosterHash(
            peers.SelectMany(peer => peer.Devices.Select(device =>
                new VoiceRosterEntry(peer.UserId, device.DeviceId, device.PublicKey, peer.SessionId))));
}
