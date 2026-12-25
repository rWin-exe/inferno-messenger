namespace Inferno.Shared.Contracts;

public sealed record ScreenShareInfoDto(
    Guid ChannelId,
    Guid OwnerId,
    string OwnerName,
    DateTimeOffset StartedAt,
    DateTimeOffset UpdatedAt,
    long Version);
