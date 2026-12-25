using Microsoft.EntityFrameworkCore;
using Inferno.Server.Auth;
using Inferno.Server.Data;
using Inferno.Shared;
using Inferno.Shared.Contracts;
using Inferno.Shared.Validation;

namespace Inferno.Server.Services;

public sealed class UserService(
    IDbContextFactory<InfernoDbContext> dbFactory,
    TimeProvider timeProvider,
    InfernoLimits? limits = null)
{
    private readonly InfernoLimits _limits = limits ?? InfernoLimits.Default;

    public async Task<UserDto> UpdateProfileAsync(
        Guid userId,
        UpdateProfileRequest request,
        CancellationToken cancellationToken)
    {
        var displayName = ChatText.NormalizeSingleLine(request.DisplayName);
        if (!ChatText.IsValidDisplayName(displayName, _limits))
        {
            throw new ChatException("display_name_invalid", "The display name has an invalid length.");
        }

        var status = ChatText.NormalizeSingleLine(request.Status);
        if (status.Length > _limits.StatusMaxLength)
        {
            throw new ChatException("status_invalid", "The status text is too long.");
        }

        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var user = await db.Users.FirstOrDefaultAsync(x => x.Id == userId, cancellationToken)
                   ?? throw new ChatException("unauthorized", "Unknown user.");

        // Name and status are shown to everyone; a muted member keeps both.
        var changes = !string.Equals(user.DisplayName, displayName, StringComparison.Ordinal) ||
                      !string.Equals(user.Status, status, StringComparison.Ordinal);
        if (changes && user.MutedUntil > timeProvider.GetUtcNow())
        {
            throw new ChatException("muted", "You are muted by a moderator.");
        }

        user.DisplayName = displayName;
        user.Status = status;
        user.LastSeenAt = timeProvider.GetUtcNow();
        await db.SaveChangesAsync(cancellationToken);
        return DtoMapper.ToUserDto(user);
    }

    public async Task<UserDto?> GetAsync(Guid userId, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var user = await db.Users.AsNoTracking().FirstOrDefaultAsync(x => x.Id == userId, cancellationToken);
        return user is null ? null : DtoMapper.ToUserDto(user);
    }

    public async Task<IReadOnlyList<AdminUserDto>> GetAdminUsersAsync(
        PresenceService presence,
        CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var users = await db.Users
            .AsNoTracking()
            .OrderBy(x => x.DisplayName)
            .ToListAsync(cancellationToken);

        return users.Select(x => new AdminUserDto(
            x.Id,
            x.Username,
            x.DisplayName,
            x.Role,
            x.Accent,
            x.CreatedAt,
            x.LastSeenAt,
            presence.IsOnline(x.Id),
            x.MutedUntil,
            x.BannedAt != null,
            x.BanReason)).ToArray();
    }
}
