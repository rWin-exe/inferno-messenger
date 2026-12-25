namespace Inferno.Shared.Contracts;

/// <param name="UnreadCount">
/// Unread messages from others, counted up to <see cref="UnreadCounts.Cap"/>.
/// </param>
/// <param name="NewestUnreadAt">
/// Send time of the newest unread message, also when the count is capped.
/// With it a client knows how far a read watermark has to reach to cover
/// what the count stands for, also in a room it has not opened.
/// </param>
public sealed record ChannelDto(
    Guid Id,
    string Name,
    string Topic,
    int Position,
    bool IsDefault,
    DateTimeOffset CreatedAt,
    bool IsPrivate = false,
    Guid? OwnerId = null,
    DateTimeOffset? LastReadAt = null,
    int UnreadCount = 0,
    DateTimeOffset? NewestUnreadAt = null,
    DisappearingTimerDto? Timer = null,
    DateTimeOffset? MemberSince = null,
    MessageDto? LastMessage = null);

public sealed record CreateChannelRequest(string Name, string Topic);

public sealed record UpdateChannelRequest(string Name, string Topic, int Position);

/// <summary>
/// A private room as its owner's app creates it: the id it signed the
/// first member list for, the lookup value of the code it drew (the code
/// itself stays on the owner's side, <c>RoomInviteCrypto</c>) and that list,
/// which names the owner and the code's invitation.
/// </summary>
public sealed record PrivateRoomCreateRequest(
    Guid ChannelId,
    string Name,
    string Topic,
    string CodeLookup,
    SignedMemberListDto MemberList);

/// <summary>Joining with a code: its lookup value finds the room, the proof (<c>RoomInviteCrypto.ProveJoin</c>) shows the code was known.</summary>
public sealed record JoinPrivateRoomRequest(string CodeLookup, string Proof);

public sealed record ChannelMemberDto(
    Guid UserId,
    string Username,
    string DisplayName,
    string Role,
    string Accent,
    string Status,
    bool IsOnline,
    DateTimeOffset JoinedAt,
    bool IsOwner);

/// <summary>A new code for a private room: its lookup value and the list that names its invitation instead of the old one.</summary>
public sealed record RotateRoomCodeRequest(string CodeLookup, SignedMemberListDto MemberList);
