namespace Inferno.Shared.Contracts;

public sealed record SetRoleRequest(string Role);

public sealed record ModerationActionRequest(string? Reason = null, int? DurationMinutes = null);

public sealed record ModerationResultDto(bool Success, Guid UserId, string Action, string? Role = null, DateTimeOffset? MutedUntil = null);

public sealed record ModerationNoticeDto(
    string Action,
    string? Reason = null,
    DateTimeOffset? Until = null,
    string? Role = null);

public sealed record ModerationLogDto(
    Guid Id,
    Guid ActorId,
    string ActorName,
    Guid TargetId,
    string TargetName,
    string Action,
    string? Reason,
    string? Role,
    DateTimeOffset CreatedAt,
    DateTimeOffset? ExpiresAt);
