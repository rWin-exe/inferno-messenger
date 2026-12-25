using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Inferno.Server.Data;
using Inferno.Server.Hubs;
using Inferno.Shared.Contracts;
using Inferno.Shared.Realtime;

namespace Inferno.Server.Services;

/// <summary>
/// Tells every device of a user about a security-relevant change on the
/// account (see <see cref="SecurityNoticeKinds"/>). A notice the owner sees
/// is kept until one of their devices marks it handled: one pushed only to
/// the devices connected at that moment went past an owner whose phone was
/// off, and the toast that showed it vanished after a few seconds. Best
/// effort: the change itself has already succeeded and must not fail because
/// a notice could not be stored or delivered.
/// </summary>
public sealed class SecurityNotifier(
    IDbContextFactory<InfernoDbContext> dbFactory,
    IHubContext<ChatHub> hub,
    TimeProvider timeProvider,
    ILogger<SecurityNotifier> logger)
{
    /// <summary>Notices an account keeps; the oldest beyond that go.</summary>
    public const int MaxPerAccount = 50;

    public const int MaxDetailLength = 120;

    /// <summary>How long an unhandled notice is kept (see <c>RetentionService</c>).</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromDays(30);

    /// <summary>
    /// Stores the notice (unless it is a signal between devices) and pushes
    /// it to the account's connected devices. It is recorded whatever
    /// happens to the request that caused it: a caller that hung up must not
    /// skip the notice of a change that was made.
    /// </summary>
    /// <param name="actorSessionId">The session whose request caused the change; its device does not show the notice.</param>
    public async Task NotifyAsync(
        Guid userId,
        string kind,
        string? detail = null,
        Guid? subjectId = null,
        Guid? actorSessionId = null)
    {
        var notice = new SecurityNoticeDto(
            0,
            kind,
            timeProvider.GetUtcNow(),
            detail is { Length: > MaxDetailLength } ? detail[..MaxDetailLength] : detail,
            subjectId,
            actorSessionId);
        try
        {
            if (SecurityNoticeKinds.IsKept(kind))
            {
                notice = notice with { Id = await StoreAsync(userId, notice) };
            }
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Security notice {Kind} for {UserId} could not be stored.", kind, userId);
        }

        try
        {
            await hub.Clients.Group(RealtimeNames.UserGroup(userId)).SendAsync(
                RealtimeNames.ClientEvents.SecurityNotice,
                notice);
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Security notice {Kind} for {UserId} could not be sent.", kind, userId);
        }
    }

    /// <summary>
    /// The account's unhandled notices that the calling session's device can
    /// have missed, newest first: those since the device was added (since the
    /// sign-in, for a session without one). What happened before it existed
    /// is the other devices' business; a new device asking about the setup of
    /// the account's first one only adds noise.
    /// </summary>
    public async Task<IReadOnlyList<SecurityNoticeDto>> ListAsync(Guid userId, Guid callerSessionId, CancellationToken cancellationToken)
    {
        var since = timeProvider.GetUtcNow() - Lifetime;
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var caller = await db.UserSessions.AsNoTracking()
            .Where(session => session.Id == callerSessionId && session.UserId == userId)
            .Select(session => new
            {
                session.CreatedAt,
                DeviceAddedAt = db.DeviceKeys
                    .Where(key => key.Id == session.DeviceId && key.UserId == userId)
                    .Select(key => (DateTimeOffset?)key.CreatedAt)
                    .FirstOrDefault()
            })
            .FirstOrDefaultAsync(cancellationToken);
        if (caller is not null && (caller.DeviceAddedAt ?? caller.CreatedAt) is var joined && joined > since)
        {
            since = joined;
        }

        return await db.SecurityNotices.AsNoTracking()
            .Where(notice => notice.UserId == userId && notice.CreatedAt >= since)
            .OrderByDescending(notice => notice.Id)
            .Take(MaxPerAccount)
            .Select(notice => new SecurityNoticeDto(
                notice.Id,
                notice.Kind,
                notice.CreatedAt,
                notice.Detail,
                notice.SubjectId,
                notice.ActorSessionId))
            .ToListAsync(cancellationToken);
    }

    /// <summary>
    /// Marks a notice handled for the whole account: it is deleted, and the
    /// account's other devices drop it. Handling one that is gone already
    /// (another device was quicker) is no error.
    /// </summary>
    public async Task HandleAsync(Guid userId, long noticeId, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var deleted = await db.SecurityNotices
            .Where(notice => notice.Id == noticeId && notice.UserId == userId)
            .ExecuteDeleteAsync(cancellationToken);
        if (deleted > 0)
        {
            await PublishHandledAsync(userId, [noticeId]);
        }
    }

    /// <summary>
    /// Handles the notices of <paramref name="kind"/> whose question is
    /// settled now: the device or sign-in they ask about was removed, the
    /// passkey deleted, two-factor authentication turned on again. Without
    /// <paramref name="subjectIds"/>, every notice of the kind.
    /// </summary>
    public async Task ResolveAsync(Guid userId, string kind, IReadOnlyCollection<Guid>? subjectIds = null)
    {
        try
        {
            await using var db = await dbFactory.CreateDbContextAsync();
            var notices = db.SecurityNotices.Where(notice => notice.UserId == userId && notice.Kind == kind);
            if (subjectIds is not null)
            {
                var subjects = subjectIds.Select(id => (Guid?)id).ToList();
                notices = notices.Where(notice => subjects.Contains(notice.SubjectId));
            }

            var ids = await notices.Select(notice => notice.Id).ToListAsync();
            if (ids.Count == 0)
            {
                return;
            }

            await db.SecurityNotices.Where(notice => ids.Contains(notice.Id)).ExecuteDeleteAsync();
            await PublishHandledAsync(userId, ids);
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Security notices {Kind} of {UserId} could not be resolved.", kind, userId);
        }
    }

    private async Task<long> StoreAsync(Guid userId, SecurityNoticeDto notice)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var entity = new SecurityNotice
        {
            UserId = userId,
            Kind = notice.Kind,
            Detail = notice.Detail,
            SubjectId = notice.SubjectId,
            ActorSessionId = notice.ActorSessionId,
            CreatedAt = notice.At
        };
        db.SecurityNotices.Add(entity);
        await db.SaveChangesAsync();

        // Bounded per account: whoever can cause notices (a stolen session
        // adding and removing passkeys) cannot grow the table without end.
        var beyond = await db.SecurityNotices.AsNoTracking()
            .Where(item => item.UserId == userId)
            .OrderByDescending(item => item.Id)
            .Skip(MaxPerAccount)
            .Select(item => item.Id)
            .ToListAsync();
        if (beyond.Count > 0)
        {
            await db.SecurityNotices.Where(item => beyond.Contains(item.Id)).ExecuteDeleteAsync();
            await PublishHandledAsync(userId, beyond);
        }

        return entity.Id;
    }

    private async Task PublishHandledAsync(Guid userId, IEnumerable<long> noticeIds)
    {
        try
        {
            var group = hub.Clients.Group(RealtimeNames.UserGroup(userId));
            foreach (var noticeId in noticeIds)
            {
                await group.SendAsync(RealtimeNames.ClientEvents.SecurityNoticeHandled, noticeId);
            }
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Handled security notices of {UserId} could not be announced.", userId);
        }
    }
}
