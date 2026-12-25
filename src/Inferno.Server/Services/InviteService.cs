using Microsoft.EntityFrameworkCore;
using Inferno.Server.Auth;
using Inferno.Server.Data;
using Inferno.Shared;
using Inferno.Shared.Contracts;

namespace Inferno.Server.Services;

public sealed class InviteService(
    IDbContextFactory<InfernoDbContext> dbFactory,
    TimeProvider timeProvider,
    ILogger<InviteService> logger,
    InfernoLimits? limits = null)
{
    private readonly InfernoLimits _limits = limits ?? InfernoLimits.Default;

    public async Task<InviteDto> CreateAsync(
        Guid adminId,
        string adminDisplayName,
        CreateInviteRequest request,
        CancellationToken cancellationToken)
    {
        var days = Math.Clamp(request.ExpiresInDays, 1, 90);
        var maxUses = Math.Clamp(request.MaxUses, 1, 100);

        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var now = timeProvider.GetUtcNow();

        string code = string.Empty;
        byte[] hash = [];
        for (var attempt = 0; attempt < 8; attempt++)
        {
            code = SecureTokens.CreateInviteCode(_limits.InviteCodeLength);
            hash = SecureTokens.Hash(AuthRules.NormalizeInviteCode(code));
            if (!await db.Invites.AnyAsync(x => x.CodeHash == hash, cancellationToken))
            {
                break;
            }

            if (attempt == 7)
            {
                throw new ChatException("invite_generation_failed", "Could not generate a unique invite code.");
            }
        }

        var invite = new Invite
        {
            Id = Guid.NewGuid(),
            CodeHash = hash,
            CodeHint = AuthRules.NormalizeInviteCode(code)[^4..],
            CreatedById = adminId,
            CreatedAt = now,
            ExpiresAt = now.AddDays(days),
            MaxUses = maxUses
        };

        db.Invites.Add(invite);
        await db.SaveChangesAsync(cancellationToken);
        logger.LogInformation("Invite {InviteId} created by {AdminId}.", invite.Id, adminId);

        return new InviteDto(
            invite.Id,
            code,
            adminDisplayName,
            invite.CreatedAt,
            invite.ExpiresAt,
            invite.MaxUses,
            invite.Uses,
            true);
    }

    public async Task<IReadOnlyList<InviteDto>> ListAsync(CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var now = timeProvider.GetUtcNow();
        return await db.Invites
            .AsNoTracking()
            .Include(x => x.CreatedBy)
            .OrderByDescending(x => x.CreatedAt)
            .Select(x => new InviteDto(
                x.Id,
                null,
                x.CreatedBy.DisplayName,
                x.CreatedAt,
                x.ExpiresAt,
                x.MaxUses,
                x.Uses,
                x.RevokedAt == null && x.ExpiresAt > now && x.Uses < x.MaxUses))
            .ToListAsync(cancellationToken);
    }

    public async Task<InviteDto?> RevokeAsync(Guid inviteId, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var invite = await db.Invites
            .Include(x => x.CreatedBy)
            .FirstOrDefaultAsync(x => x.Id == inviteId, cancellationToken);
        if (invite is null)
        {
            return null;
        }

        invite.RevokedAt ??= timeProvider.GetUtcNow();
        await db.SaveChangesAsync(cancellationToken);

        return new InviteDto(
            invite.Id,
            null,
            invite.CreatedBy.DisplayName,
            invite.CreatedAt,
            invite.ExpiresAt,
            invite.MaxUses,
            invite.Uses,
            false);
    }
}
