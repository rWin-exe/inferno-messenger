using Inferno.Server.Services;
using Inferno.Shared.Contracts;
using Inferno.Shared.Crypto;

namespace Inferno.Tests;

/// <summary>
/// Private rooms as the apps make them (<see cref="RoomInviteCrypto"/>): the
/// owner's app draws the code and signs the room's list with the account
/// identity of <see cref="TestDevices.IdentityOf"/>, whose public key the
/// owner's <c>User</c> row has to carry; a joiner proves the code for their
/// account.
/// </summary>
internal static class TestRooms
{
    /// <summary>A list signed by the owner's test identity.</summary>
    public static SignedMemberListDto Sign(
        Guid ownerId,
        Guid channelId,
        long version,
        IEnumerable<Guid> members,
        IEnumerable<string> tickets,
        IEnumerable<Guid>? excluded = null) =>
        RoomMemberListCrypto.Sign(
            TestDevices.IdentityOf(ownerId).PrivateKey,
            channelId,
            ownerId,
            version,
            DateTimeOffset.UtcNow,
            members,
            tickets,
            excluded ?? []);

    /// <summary>What the owner's app sends to create a room, and the code it shows.</summary>
    public static (PrivateRoomCreateRequest Request, string Code) Create(Guid ownerId, string name, string topic = "")
    {
        var code = RoomInviteCrypto.NewCode();
        var secret = RoomInviteCrypto.Parse(code)!;
        var channelId = Guid.NewGuid();
        var list = Sign(ownerId, channelId, 1, [ownerId], [RoomInviteCrypto.Ticket(secret)]);
        return (new PrivateRoomCreateRequest(channelId, name, topic, RoomInviteCrypto.Lookup(secret), list), code);
    }

    /// <summary>What a member's app sends to join with <paramref name="code"/>.</summary>
    public static JoinPrivateRoomRequest Join(Guid userId, string code)
    {
        var secret = RoomInviteCrypto.Parse(code)!;
        return new JoinPrivateRoomRequest(RoomInviteCrypto.Lookup(secret), RoomInviteCrypto.ProveJoin(secret, userId));
    }

    /// <summary>The invitation of <paramref name="code"/>, as the room's list names it.</summary>
    public static string TicketOf(string code) => RoomInviteCrypto.Ticket(RoomInviteCrypto.Parse(code)!);

    /// <summary>What the owner's app sends for a new code: its lookup value and a list naming its invitation.</summary>
    public static (RotateRoomCodeRequest Request, string Code) Rotate(
        Guid ownerId,
        Guid channelId,
        long version,
        IEnumerable<Guid> members,
        IEnumerable<Guid>? excluded = null)
    {
        var code = RoomInviteCrypto.NewCode();
        var secret = RoomInviteCrypto.Parse(code)!;
        var list = Sign(ownerId, channelId, version, members, [RoomInviteCrypto.Ticket(secret)], excluded);
        return (new RotateRoomCodeRequest(RoomInviteCrypto.Lookup(secret), list), code);
    }

    public static async Task<(ChannelDto Room, string Code)> CreatePrivateRoomAsync(
        this ChannelService channels,
        Guid ownerId,
        string name,
        string topic = "")
    {
        var (request, code) = Create(ownerId, name, topic);
        return (await channels.CreatePrivateAsync(ownerId, request, CancellationToken.None), code);
    }

    public static Task<ChannelDto> JoinPrivateRoomAsync(this ChannelService channels, Guid userId, string code) =>
        channels.JoinPrivateAsync(userId, Join(userId, code), CancellationToken.None);

    /// <returns>The new code.</returns>
    public static async Task<string> RotateCodeAsync(
        this ChannelService channels,
        Guid ownerId,
        Guid channelId,
        long version,
        IEnumerable<Guid> members,
        IEnumerable<Guid>? excluded = null)
    {
        var (request, code) = Rotate(ownerId, channelId, version, members, excluded);
        await channels.RotateJoinCodeAsync(ownerId, channelId, request, CancellationToken.None);
        return code;
    }
}
