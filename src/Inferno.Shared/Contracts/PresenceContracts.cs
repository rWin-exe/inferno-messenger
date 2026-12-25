namespace Inferno.Shared.Contracts;

public sealed record PresenceUserDto(
    Guid Id,
    string Username,
    string DisplayName,
    string Role,
    string Accent,
    string Status,
    Guid? VoiceChannelId,
    bool SelfMuted,
    bool SelfDeafened,
    bool VoiceKeyMissing,
    DateTimeOffset OnlineSince);

public sealed record PresenceSnapshotDto(IReadOnlyList<PresenceUserDto> Users);

public sealed record TypingDto(Guid ChannelId, Guid UserId, string DisplayName);

public sealed record SetStatusRequest(string Status);

public sealed record VoiceStateRequest(bool SelfMuted, bool SelfDeafened);
