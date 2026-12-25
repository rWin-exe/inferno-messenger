using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Inferno.Server.Auth;
using Inferno.Server.Data;
using Inferno.Server.Hubs;
using Inferno.Shared;
using Inferno.Shared.Contracts;
using Inferno.Shared.Realtime;

namespace Inferno.Server.Services;

public sealed class ModerationService(
    IDbContextFactory<InfernoDbContext> dbFactory,
    PresenceService presence,
    VoiceSessionManager voiceSessions,
    ScreenShareService screenShares,
    ChannelService channels,
    IHubContext<ChatHub> hub,
    HubConnectionRegistry connections,
    PresenceNotifier presenceNotifier,
    TimeProvider timeProvider,
    ILogger<ModerationService> logger)
{
    /// <summary>
    /// Time a well-behaved client gets to receive <c>ForceLogout</c> (and show
    /// the reason) before the server closes its connections regardless.
    /// </summary>
    internal static readonly TimeSpan ForceLogoutGrace = TimeSpan.FromSeconds(2);

    /// <summary>
    /// The token for everything that follows a committed moderation action.
    /// With the request's token, an administrator's client that timed out
    /// right after the commit skipped the rest: the banned or reset account
    /// kept its open connections, and a reset left no log entry and returned
    /// no temporary password although the member was already locked out.
    /// </summary>
    private static CancellationToken AfterCommit => CancellationToken.None;

    /// <summary>
    /// Serializes role changes. The "last administrator" check reads the admin
    /// count and then writes; two admins demoting each other at the same time
    /// both saw two admins and left the server with none. Inferno is
    /// single-node (ADR-001), so an in-process gate is sufficient.
    /// </summary>
    private readonly SemaphoreSlim _roleGate = new(1, 1);

    public async Task<AdminUserDto> SetRoleAsync(
        Guid actorId,
        Guid targetId,
        string role,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(role))
        {
            throw new ChatException("role_invalid", "Unknown role.");
        }

        role = role.Trim().ToLowerInvariant();
        if (!InfernoRoles.IsKnown(role))
        {
            throw new ChatException("role_invalid", "Unknown role.");
        }

        if (actorId == targetId)
        {
            throw new ChatException("moderation_self", "You cannot change your own role.");
        }

        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        User target;
        await _roleGate.WaitAsync(cancellationToken);
        try
        {
            // Inside the gate, so a demotion that just happened is seen here.
            var actor = await LoadActorAsync(db, actorId, cancellationToken);
            if (!InfernoRoles.IsAdmin(actor.Role))
            {
                throw new ChatException("forbidden", "Only administrators can change roles.");
            }

            target = await db.Users.FirstOrDefaultAsync(user => user.Id == targetId, cancellationToken)
                     ?? throw new ChatException("user_not_found", "User not found.");

            if (InfernoRoles.IsAdmin(target.Role) && role != InfernoRoles.Admin)
            {
                var adminCount = await db.Users.CountAsync(user => user.Role == InfernoRoles.Admin, cancellationToken);
                if (adminCount <= 1)
                {
                    throw new ChatException("last_admin", "The last administrator cannot be demoted.");
                }
            }

            target.Role = role;
            db.ModerationLogs.Add(LogEntry(actorId, target.Id, "role_changed", null, null, role));
            await db.SaveChangesAsync(cancellationToken);
        }
        finally
        {
            _roleGate.Release();
        }

        var presenceState = presence.UpdateRole(target.Id, role);
        if (presenceState is not null)
        {
            await presenceNotifier.PublishAsync(presenceState, cancellationToken);
        }

        await NotifyUserAsync(target.Id, new ModerationNoticeDto("role_changed", Role: role), cancellationToken);
        logger.LogInformation("Role of {TargetId} changed to {Role} by {ActorId}.", target.Id, role, actorId);
        return ToAdminDto(target);
    }

    public async Task<AdminUserDto> MuteAsync(
        Guid actorId,
        Guid targetId,
        int durationMinutes,
        string? reason,
        CancellationToken cancellationToken)
    {
        if (actorId == targetId)
        {
            throw new ChatException("moderation_self", "You cannot mute yourself.");
        }

        durationMinutes = Math.Clamp(durationMinutes, 1, 1440);
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var actor = await LoadActorAsync(db, actorId, cancellationToken);
        var target = await db.Users.FirstOrDefaultAsync(user => user.Id == targetId, cancellationToken)
                     ?? throw new ChatException("user_not_found", "User not found.");

        EnsureCanModerate(actor.Role, target.Role);

        target.MutedUntil = timeProvider.GetUtcNow().AddMinutes(durationMinutes);
        db.ModerationLogs.Add(LogEntry(actorId, target.Id, "muted", CleanReason(reason), target.MutedUntil, null));
        await db.SaveChangesAsync(cancellationToken);
        cancellationToken = AfterCommit;
        presence.SetMutedUntil(target.Id, target.MutedUntil);

        await RemoveFromVoiceAsync(target.Id, cancellationToken);
        await StopScreenSharesAsync(target.Id, cancellationToken);

        await NotifyUserAsync(
            target.Id,
            new ModerationNoticeDto("muted", CleanReason(reason), target.MutedUntil),
            cancellationToken);
        logger.LogInformation(
            "User {TargetId} muted for {Minutes} minutes by {ActorId}.",
            target.Id,
            durationMinutes,
            actorId);
        return ToAdminDto(target);
    }

    public async Task<AdminUserDto> UnmuteAsync(
        Guid actorId,
        Guid targetId,
        CancellationToken cancellationToken)
    {
        if (actorId == targetId)
        {
            throw new ChatException("moderation_self", "You cannot unmute yourself.");
        }

        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var actor = await LoadActorAsync(db, actorId, cancellationToken);
        var target = await db.Users.FirstOrDefaultAsync(user => user.Id == targetId, cancellationToken)
                     ?? throw new ChatException("user_not_found", "User not found.");

        EnsureCanModerate(actor.Role, target.Role);

        target.MutedUntil = null;
        db.ModerationLogs.Add(LogEntry(actorId, target.Id, "unmuted", null, null, null));
        await db.SaveChangesAsync(cancellationToken);
        presence.SetMutedUntil(target.Id, null);
        await NotifyUserAsync(target.Id, new ModerationNoticeDto("unmuted"), cancellationToken);
        return ToAdminDto(target);
    }

    public async Task KickAsync(
        Guid actorId,
        Guid targetId,
        string? reason,
        CancellationToken cancellationToken)
    {
        if (actorId == targetId)
        {
            throw new ChatException("moderation_self", "You cannot kick yourself.");
        }

        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var actor = await LoadActorAsync(db, actorId, cancellationToken);
        var target = await db.Users.AsNoTracking().FirstOrDefaultAsync(user => user.Id == targetId, cancellationToken)
                     ?? throw new ChatException("user_not_found", "User not found.");

        EnsureCanModerate(actor.Role, target.Role);

        db.ModerationLogs.Add(LogEntry(actorId, target.Id, "kicked", CleanReason(reason), null, null));
        await db.SaveChangesAsync(cancellationToken);
        cancellationToken = AfterCommit;
        await RemoveFromVoiceAsync(target.Id, cancellationToken);
        await StopScreenSharesAsync(target.Id, cancellationToken);

        await hub.Clients.Group(RealtimeNames.UserGroup(target.Id)).SendAsync(
            RealtimeNames.ClientEvents.ForceLogout,
            reason is { Length: > 0 } ? $"kicked: {CleanReason(reason)}" : "kicked",
            cancellationToken);
        DisconnectAfterGrace(target.Id);
        logger.LogInformation("User {TargetId} kicked by {ActorId}.", target.Id, actorId);
    }

    public async Task<AdminUserDto> SetBannedAsync(
        Guid actorId,
        Guid targetId,
        bool banned,
        string? reason,
        CancellationToken cancellationToken)
    {
        if (actorId == targetId)
        {
            throw new ChatException("moderation_self", "You cannot ban yourself.");
        }

        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var actor = await LoadActorAsync(db, actorId, cancellationToken);
        if (!InfernoRoles.IsAdmin(actor.Role))
        {
            throw new ChatException("forbidden", "Only administrators can ban users.");
        }

        var target = await db.Users.FirstOrDefaultAsync(user => user.Id == targetId, cancellationToken)
                     ?? throw new ChatException("user_not_found", "User not found.");
        if (InfernoRoles.IsAdmin(target.Role))
        {
            throw new ChatException("forbidden", "Administrators cannot be banned.");
        }

        if (banned)
        {
            target.BannedAt = timeProvider.GetUtcNow();
            target.BanReason = CleanReason(reason);
            target.MutedUntil = null;

            // Ended, not just refused while the ban lasts: lifting it later
            // must not bring the old sessions back.
            await SessionRevocation.RevokeAllAsync(db, target.Id, timeProvider.GetUtcNow(), "banned", cancellationToken);
        }
        else
        {
            target.BannedAt = null;
            target.BanReason = null;
        }

        db.ModerationLogs.Add(LogEntry(
            actorId,
            target.Id,
            banned ? "banned" : "unbanned",
            banned ? CleanReason(reason) : null,
            null,
            null));
        await db.SaveChangesAsync(cancellationToken);
        cancellationToken = AfterCommit;
        presence.SetMutedUntil(target.Id, target.MutedUntil);
        await RemoveFromVoiceAsync(target.Id, cancellationToken);

        if (banned)
        {
            await StopScreenSharesAsync(target.Id, cancellationToken);
            await hub.Clients.Group(RealtimeNames.UserGroup(target.Id)).SendAsync(
                RealtimeNames.ClientEvents.ForceLogout,
                "banned",
                cancellationToken);
            DisconnectAfterGrace(target.Id);
        }

        var notice = banned
            ? new ModerationNoticeDto("banned", CleanReason(reason))
            : new ModerationNoticeDto("unbanned");
        await NotifyUserAsync(target.Id, notice, cancellationToken);
        logger.LogInformation("User {TargetId} {Action} by {ActorId}.", target.Id, banned ? "banned" : "unbanned", actorId);
        return ToAdminDto(target);
    }

    /// <summary>
    /// Sets a random temporary password for a member who lost theirs (and on
    /// request removes two-factor authentication). Every session of the target
    /// ends at once. Administrators cannot reset each other; a locked-out
    /// operator uses <c>Inferno.Server --reset-password</c> instead.
    /// </summary>
    public async Task<string> ResetPasswordAsync(
        Guid actorId,
        Guid targetId,
        bool resetTwoFactor,
        AuthService auth,
        CancellationToken cancellationToken)
    {
        if (actorId == targetId)
        {
            throw new ChatException("moderation_self", "Change your own password in the settings.");
        }

        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var actor = await LoadActorAsync(db, actorId, cancellationToken);
        if (!InfernoRoles.IsAdmin(actor.Role))
        {
            throw new ChatException("forbidden", "Only administrators can reset passwords.");
        }

        var target = await db.Users.AsNoTracking().FirstOrDefaultAsync(user => user.Id == targetId, cancellationToken)
                     ?? throw new ChatException("user_not_found", "User not found.");
        if (InfernoRoles.IsAdmin(target.Role))
        {
            throw new ChatException("forbidden", "Administrators cannot reset each other's passwords.");
        }

        var temporary = await auth.ResetPasswordAsync(target.Id, resetTwoFactor, cancellationToken);
        cancellationToken = AfterCommit;
        db.ModerationLogs.Add(LogEntry(
            actorId,
            target.Id,
            resetTwoFactor ? "password_and_2fa_reset" : "password_reset",
            null,
            null,
            null));
        await db.SaveChangesAsync(cancellationToken);

        await RemoveFromVoiceAsync(target.Id, cancellationToken);
        await StopScreenSharesAsync(target.Id, cancellationToken);
        await hub.Clients.Group(RealtimeNames.UserGroup(target.Id)).SendAsync(
            RealtimeNames.ClientEvents.ForceLogout,
            "password_reset",
            cancellationToken);
        DisconnectAfterGrace(target.Id);
        logger.LogInformation("Password of {TargetId} reset by {ActorId}.", target.Id, actorId);
        return temporary;
    }

    private async Task RemoveFromVoiceAsync(Guid userId, CancellationToken cancellationToken)
    {
        // The presence is cleared even when no session is left: a join that
        // raced the mute or ban has already removed its own session, and the
        // member would otherwise stay listed in the room's voice for good.
        voiceSessions.RemoveByUser(userId);
        var state = presence.ClearVoice(userId);
        if (state is not null)
        {
            await presenceNotifier.PublishAsync(state, cancellationToken);
        }
    }

    /// <summary>
    /// Ends the target's running screen shares and tells the rooms. A mute
    /// already blocks starting a share and removes the target from voice; a
    /// share that was running before the mute, kick or ban must not keep
    /// broadcasting to the room.
    /// </summary>
    private async Task StopScreenSharesAsync(Guid userId, CancellationToken cancellationToken)
    {
        foreach (var info in screenShares.StopForUser(userId))
        {
            var audience = await channels.GetAudienceAsync(info.ChannelId, cancellationToken);
            if (audience is null)
            {
                continue;
            }

            if (!audience.IsPrivate)
            {
                await hub.Clients.All.SendAsync(
                    RealtimeNames.ClientEvents.ScreenShareStopped,
                    info,
                    cancellationToken);
                continue;
            }

            var groups = audience.MemberIds.Select(RealtimeNames.UserGroup).ToArray();
            if (groups.Length > 0)
            {
                await hub.Clients.Groups(groups).SendAsync(
                    RealtimeNames.ClientEvents.ScreenShareStopped,
                    info,
                    cancellationToken);
            }
        }
    }

    /// <summary>
    /// Closes every live hub connection of <paramref name="userId"/> once the
    /// <c>ForceLogout</c> notice had time to arrive. A client that ignores the
    /// notice would otherwise keep receiving room and presence traffic.
    /// </summary>
    private void DisconnectAfterGrace(Guid userId)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(ForceLogoutGrace, timeProvider);
                var aborted = connections.AbortUser(userId);
                if (aborted > 0)
                {
                    logger.LogInformation("Closed {Count} realtime connection(s) of {UserId}.", aborted, userId);
                }
            }
            catch (Exception exception)
            {
                logger.LogWarning(exception, "Could not close realtime connections of {UserId}.", userId);
            }
        });
    }

    private async Task<User> LoadActorAsync(
        InfernoDbContext db,
        Guid actorId,
        CancellationToken cancellationToken)
    {
        var actor = await db.Users.AsNoTracking().FirstOrDefaultAsync(user => user.Id == actorId, cancellationToken)
                     ?? throw new ChatException("unauthorized", "Unknown user.");
        if (actor.BannedAt is not null)
        {
            throw new ChatException("banned", "This account is banned.");
        }

        return actor;
    }

    private static void EnsureCanModerate(string actorRole, string targetRole)
    {
        if (!InfernoRoles.CanModerate(actorRole))
        {
            throw new ChatException("forbidden", "You are not allowed to moderate.");
        }

        if (InfernoRoles.IsAdmin(targetRole))
        {
            throw new ChatException("forbidden", "Administrators cannot be moderated this way.");
        }

        if (InfernoRoles.IsModerator(targetRole) && !InfernoRoles.IsAdmin(actorRole))
        {
            throw new ChatException("forbidden", "Moderators cannot moderate other moderators.");
        }
    }

    public async Task<IReadOnlyList<ModerationLogDto>> GetLogAsync(
        int limit,
        CancellationToken cancellationToken)
    {
        limit = Math.Clamp(limit, 1, 250);
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        return await db.ModerationLogs
            .AsNoTracking()
            .Include(log => log.Actor)
            .Include(log => log.Target)
            .OrderByDescending(log => log.CreatedAt)
            .Take(limit)
            .Select(log => new ModerationLogDto(
                log.Id,
                log.ActorId,
                log.Actor.DisplayName,
                log.TargetId,
                log.Target.DisplayName,
                log.Action,
                log.Reason,
                log.Role,
                log.CreatedAt,
                log.ExpiresAt))
            .ToListAsync(cancellationToken);
    }

    private ModerationLog LogEntry(
        Guid actorId,
        Guid targetId,
        string action,
        string? reason,
        DateTimeOffset? expiresAt,
        string? role) => new()
        {
            Id = Guid.NewGuid(),
            ActorId = actorId,
            TargetId = targetId,
            Action = action,
            Reason = reason,
            ExpiresAt = expiresAt,
            Role = role,
            CreatedAt = timeProvider.GetUtcNow()
        };

    private async Task NotifyUserAsync(
        Guid userId,
        ModerationNoticeDto notice,
        CancellationToken cancellationToken)
    {
        await hub.Clients.Group(RealtimeNames.UserGroup(userId)).SendAsync(
            RealtimeNames.ClientEvents.ModerationNotice,
            notice,
            cancellationToken);
    }

    private AdminUserDto ToAdminDto(User user) => new(
        user.Id,
        user.Username,
        user.DisplayName,
        user.Role,
        user.Accent,
        user.CreatedAt,
        user.LastSeenAt,
        presence.IsOnline(user.Id),
        user.MutedUntil,
        user.BannedAt is not null,
        user.BanReason);

    private static string? CleanReason(string? reason)
    {
        if (string.IsNullOrWhiteSpace(reason))
        {
            return null;
        }

        var trimmed = reason.Trim();
        return trimmed.Length <= 120 ? trimmed : trimmed[..120];
    }
}
