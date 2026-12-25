using Inferno.Shared.Contracts;

namespace Inferno.Client.Services;

public sealed partial class E2eeService
{
    /// <summary>
    /// How long sending reuses what the server said about devices and room
    /// members. Without it every message asked again before it left: two
    /// requests in a whisper, four in a private room (in two round trips),
    /// each costing time on the mobile network. The price is that a device
    /// revoked or a member removed elsewhere still gets a copy of what is
    /// sent for this long; everything this device does itself (accepting
    /// devices, changing a room's members, registering) takes effect at once.
    /// </summary>
    internal static readonly TimeSpan SendKeyLifetime = TimeSpan.FromSeconds(30);

    private readonly object _sendKeyGate = new();
    private readonly Dictionary<Guid, (DateTimeOffset ExpiresAt, IReadOnlyList<DeviceKeyDto> Keys)> _sendUserKeys = [];
    private readonly Dictionary<Guid, (DateTimeOffset ExpiresAt, RoomSendKeys Keys)> _sendRoomKeys = [];
    private (DateTimeOffset ExpiresAt, IReadOnlyList<DeviceKeyDto> Keys)? _sendOwnKeys;

    /// <summary>The clock of the send cache; replaceable in tests.</summary>
    internal Func<DateTimeOffset> SendKeyClock { get; set; } = () => DateTimeOffset.UtcNow;

    private sealed record RoomSendKeys(
        IReadOnlyList<ChannelMemberDto> Members,
        IReadOnlyList<ChannelDeviceKeyDto> Keys,
        RoomMemberListResult MemberList);

    /// <summary>
    /// Forgets what sending remembered: for one room, or for everything.
    /// Called when this device learns that devices or members changed.
    /// </summary>
    public void ForgetSendKeys(Guid? channelId = null)
    {
        lock (_sendKeyGate)
        {
            if (channelId is { } id)
            {
                _sendRoomKeys.Remove(id);
                return;
            }

            _sendUserKeys.Clear();
            _sendRoomKeys.Clear();
            _sendOwnKeys = null;
        }
    }

    /// <returns>The keys, and whether they are remembered ones.</returns>
    private async Task<(IReadOnlyList<DeviceKeyDto> Keys, bool Remembered)> GetSendKeysAsync(
        Guid userId,
        bool fresh,
        CancellationToken cancellationToken)
    {
        var now = SendKeyClock();
        lock (_sendKeyGate)
        {
            if (!fresh && _sendUserKeys.TryGetValue(userId, out var cached) && cached.ExpiresAt > now)
            {
                return (cached.Keys, true);
            }
        }

        var keys = await api.GetUserDeviceKeysAsync(userId, cancellationToken);
        lock (_sendKeyGate)
        {
            _sendUserKeys[userId] = (now + SendKeyLifetime, keys);
        }

        return (keys, false);
    }

    private async Task<(IReadOnlyList<DeviceKeyDto> Keys, bool Remembered)> GetOwnSendKeysAsync(
        bool fresh,
        CancellationToken cancellationToken)
    {
        var now = SendKeyClock();
        lock (_sendKeyGate)
        {
            if (!fresh && _sendOwnKeys is { } cached && cached.ExpiresAt > now)
            {
                return (cached.Keys, true);
            }
        }

        var keys = await api.GetMyDeviceKeysAsync(cancellationToken);
        lock (_sendKeyGate)
        {
            _sendOwnKeys = (now + SendKeyLifetime, keys);
        }

        return (keys, false);
    }

    private async Task<(RoomSendKeys Keys, bool Remembered)> GetRoomSendKeysAsync(
        Guid channelId,
        bool fresh,
        CancellationToken cancellationToken)
    {
        var now = SendKeyClock();
        lock (_sendKeyGate)
        {
            if (!fresh && _sendRoomKeys.TryGetValue(channelId, out var cached) && cached.ExpiresAt > now)
            {
                return (cached.Keys, true);
            }
        }

        var memberTask = api.GetChannelMembersAsync(channelId, cancellationToken);
        var keysTask = api.GetChannelDeviceKeysAsync(channelId, cancellationToken);
        var membershipTask = api.GetRoomMembershipAsync(channelId, cancellationToken);
        await Task.WhenAll(memberTask, keysTask, membershipTask);
        var members = await memberTask;
        var channelKeys = await keysTask;

        // Who the owner's list makes members: a member only the server lists
        // gets nothing (it may be one the server added).
        var memberList = members.Count == 0
            ? new RoomMemberListResult(RoomMemberListState.Invalid, new HashSet<Guid>(), "Dieser private Raum hat keine Mitglieder.")
            : await CheckRoomMemberListAsync(channelId, members, await membershipTask, cancellationToken);
        var result = new RoomSendKeys(members, channelKeys, memberList);

        // Only a state that lets a message out is worth remembering: a
        // problem is looked at again with the next attempt.
        if (memberList.State == RoomMemberListState.Verified)
        {
            lock (_sendKeyGate)
            {
                _sendRoomKeys[channelId] = (now + SendKeyLifetime, result);
            }
        }

        return (result, false);
    }
}
