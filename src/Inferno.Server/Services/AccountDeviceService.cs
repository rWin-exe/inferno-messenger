using Microsoft.EntityFrameworkCore;
using Inferno.Server.Auth;
using Inferno.Server.Data;
using Inferno.Shared.Contracts;
using Inferno.Shared.Crypto;

namespace Inferno.Server.Services;

/// <summary>
/// "Geräte und Anmeldungen": the account's encryption devices and its
/// sessions in one list, and removal that ends both. Removing an encryption
/// device used to leave it signed in, and a sign-in that never set up
/// encryption (a script with the password) showed up nowhere.
/// </summary>
public sealed class AccountDeviceService(
    IDbContextFactory<InfernoDbContext> dbFactory,
    DeviceKeyService deviceKeys,
    HubConnectionRegistry connections,
    SecurityNotifier security,
    TimeProvider timeProvider,
    ILogger<AccountDeviceService> logger)
{
    /// <summary>
    /// The session registered (or registered again) the encryption device
    /// <paramref name="deviceId"/>: the device list shows the session under
    /// that device, and removing the device ends the session.
    /// </summary>
    public async Task BindSessionAsync(Guid userId, Guid sessionId, Guid deviceId, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        await db.UserSessions
            .Where(session => session.Id == sessionId && session.UserId == userId && session.RevokedAt == null)
            .ExecuteUpdateAsync(setters => setters.SetProperty(session => session.DeviceId, deviceId), cancellationToken);
    }

    /// <summary>
    /// Another device of the account confirmed <paramref name="deviceId"/>:
    /// the notices that asked about it and about its sign-ins are answered.
    /// Not when a device confirms itself (with the recovery key); that is
    /// news for the owner's other devices.
    /// </summary>
    public async Task SettleConfirmedDeviceAsync(Guid userId, Guid callerSessionId, Guid deviceId, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var callerDeviceId = await db.UserSessions.AsNoTracking()
            .Where(session => session.Id == callerSessionId && session.UserId == userId)
            .Select(session => session.DeviceId)
            .FirstOrDefaultAsync(cancellationToken);
        if (callerDeviceId is null || callerDeviceId == deviceId)
        {
            return;
        }

        var sessions = await db.UserSessions.AsNoTracking()
            .Where(session => session.UserId == userId && session.DeviceId == deviceId)
            .Select(session => session.Id)
            .ToListAsync(cancellationToken);
        await security.ResolveAsync(userId, SecurityNoticeKinds.DeviceKeyAdded, [deviceId]);
        if (sessions.Count > 0)
        {
            await security.ResolveAsync(userId, SecurityNoticeKinds.SignedIn, sessions);
        }
    }

    /// <summary>
    /// Throws <c>device_not_confirmed</c> (403) unless the session runs on a
    /// device the account identity confirmed. Removing devices and closing
    /// security notices take that: a sign-in with nothing but the password
    /// could otherwise sign out the owner's devices and close the notice
    /// about itself before the owner saw it.
    /// </summary>
    public async Task RequireConfirmedDeviceAsync(Guid userId, Guid sessionId, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        if (!await IsOnConfirmedDeviceAsync(db, userId, sessionId, cancellationToken))
        {
            throw new ChatException(
                "device_not_confirmed",
                "Confirm this device with another of your devices first.",
                StatusCodes.Status403Forbidden);
        }
    }

    private static async Task<bool> IsOnConfirmedDeviceAsync(
        InfernoDbContext db,
        Guid userId,
        Guid sessionId,
        CancellationToken cancellationToken)
    {
        var device = await db.UserSessions.AsNoTracking()
            .Where(session => session.Id == sessionId && session.UserId == userId && session.RevokedAt == null)
            .Join(
                db.DeviceKeys.AsNoTracking().Where(key => key.UserId == userId && key.RevokedAt == null),
                session => session.DeviceId,
                key => (Guid?)key.Id,
                (_, key) => key)
            .FirstOrDefaultAsync(cancellationToken);
        if (device is null)
        {
            return false;
        }

        var identityKey = await db.Users.AsNoTracking()
            .Where(user => user.Id == userId)
            .Select(user => user.IdentityPublicKey)
            .FirstOrDefaultAsync(cancellationToken);
        return IsConfirmed(identityKey, userId, device);
    }

    /// <summary>
    /// One row per active encryption device, with its most recently active
    /// session, and one per active session without a device (or whose device
    /// is gone). The caller's own row comes first, then by last activity.
    /// </summary>
    public async Task<IReadOnlyList<AccountDeviceDto>> ListAsync(
        Guid userId,
        Guid callerSessionId,
        CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var identityKey = await db.Users.AsNoTracking()
            .Where(user => user.Id == userId)
            .Select(user => user.IdentityPublicKey)
            .FirstOrDefaultAsync(cancellationToken);
        var devices = await db.DeviceKeys.AsNoTracking()
            .Where(key => key.UserId == userId && key.RevokedAt == null)
            .ToListAsync(cancellationToken);

        // A session whose last refresh token has run out can never come
        // back; it is not listed even before the cleanup ends it.
        var sessions = await db.UserSessions.AsNoTracking()
            .Where(session =>
                session.UserId == userId &&
                session.RevokedAt == null &&
                db.RefreshTokens.Any(token =>
                    token.SessionId == session.Id && token.RevokedAt == null && token.ExpiresAt > now))
            .ToListAsync(cancellationToken);

        var callerDeviceId = sessions.FirstOrDefault(session => session.Id == callerSessionId)?.DeviceId;
        var rows = new List<AccountDeviceDto>(devices.Count + sessions.Count);
        foreach (var device in devices)
        {
            var newest = sessions
                .Where(session => session.DeviceId == device.Id)
                .MaxBy(session => session.LastSeenAt);
            rows.Add(new AccountDeviceDto(
                device.Id,
                device.Name,
                IsConfirmed(identityKey, userId, device),
                device.CreatedAt,
                device.LastSeenAt,
                newest?.Id,
                newest?.LastSeenAt,
                IsCurrent: device.Id == callerDeviceId));
        }

        var deviceIds = devices.Select(device => device.Id).ToHashSet();
        foreach (var session in sessions.Where(session => session.DeviceId is not { } id || !deviceIds.Contains(id)))
        {
            rows.Add(new AccountDeviceDto(
                null,
                session.ClientName,
                IsConfirmed: false,
                session.CreatedAt,
                session.LastSeenAt,
                session.Id,
                session.LastSeenAt,
                IsCurrent: session.Id == callerSessionId));
        }

        return rows
            .OrderByDescending(row => row.IsCurrent)
            .ThenByDescending(row => row.SessionLastSeenAt ?? row.LastSeenAt)
            .ToArray();
    }

    /// <summary>
    /// Removes a device (its keys, as <see cref="DeviceKeyService.RevokeAsync"/>
    /// does, and every session on it) or a session, closes their realtime
    /// connections and tells the account's devices once. A session that
    /// registered a device no other session uses takes the device along:
    /// "that sign-in was not me" means what it brought along was not either.
    /// The caller's own device and session are refused; signing out is the
    /// way to end those.
    /// </summary>
    public async Task RemoveAsync(
        Guid userId,
        Guid callerSessionId,
        RemoveAccountDeviceRequest request,
        CancellationToken cancellationToken)
    {
        if ((request.DeviceId is null) == (request.SessionId is null))
        {
            throw new ChatException("device_remove_invalid", "Name either a device or a sign-in.");
        }

        await RequireConfirmedDeviceAsync(userId, callerSessionId, cancellationToken);
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var callerDeviceId = await db.UserSessions.AsNoTracking()
            .Where(session => session.Id == callerSessionId && session.UserId == userId)
            .Select(session => session.DeviceId)
            .FirstOrDefaultAsync(cancellationToken);

        Guid? deviceId = request.DeviceId;
        string? name = null;
        var sessionIds = new List<Guid>();
        if (deviceId is { } named)
        {
            if (named == callerDeviceId)
            {
                throw new ChatException("device_is_current", "This is the calling device; sign out instead.");
            }

            name = await db.DeviceKeys.AsNoTracking()
                       .Where(key => key.Id == named && key.UserId == userId)
                       .Select(key => key.Name)
                       .FirstOrDefaultAsync(cancellationToken)
                   ?? throw new ChatException("device_not_found", "Device not found.", StatusCodes.Status404NotFound);
        }
        else
        {
            var sessionId = request.SessionId!.Value;
            if (sessionId == callerSessionId)
            {
                throw new ChatException("device_is_current", "This is the calling sign-in; sign out instead.");
            }

            var session = await db.UserSessions.AsNoTracking()
                              .Where(item => item.Id == sessionId && item.UserId == userId)
                              .Select(item => new { item.DeviceId, item.ClientName, item.RevokedAt })
                              .FirstOrDefaultAsync(cancellationToken)
                          ?? throw new ChatException("session_not_found", "Sign-in not found.", StatusCodes.Status404NotFound);
            name = session.ClientName;
            if (session.RevokedAt is null)
            {
                sessionIds.Add(sessionId);
            }

            if (session.DeviceId is { } bound &&
                bound != callerDeviceId &&
                !await db.UserSessions.AnyAsync(
                    item => item.DeviceId == bound && item.Id != sessionId && item.RevokedAt == null,
                    cancellationToken) &&
                await db.DeviceKeys.AsNoTracking()
                    .Where(key => key.Id == bound && key.UserId == userId && key.RevokedAt == null)
                    .Select(key => key.Name)
                    .FirstOrDefaultAsync(cancellationToken) is { } deviceName)
            {
                deviceId = bound;
                name = deviceName;
            }
        }

        if (deviceId is { } removedDevice)
        {
            sessionIds.AddRange(await db.UserSessions.AsNoTracking()
                .Where(session =>
                    session.UserId == userId &&
                    session.DeviceId == removedDevice &&
                    session.RevokedAt == null &&
                    !sessionIds.Contains(session.Id))
                .Select(session => session.Id)
                .ToListAsync(cancellationToken));
        }

        // From here on the removal is made whatever the caller does: it
        // must not stop half-way because the request was cancelled.
        cancellationToken = CancellationToken.None;
        var keysRevoked = deviceId is { } device &&
                          await deviceKeys.RevokeAsync(userId, device, cancellationToken) is not null;
        await SessionRevocation.RevokeAsync(db, userId, sessionIds, timeProvider.GetUtcNow(), "removed", cancellationToken);
        var closed = sessionIds.Sum(connections.AbortSession);
        logger.LogInformation(
            "Removed {Device} and {Sessions} session(s) of {UserId}; {Connections} realtime connections closed.",
            deviceId?.ToString() ?? "no device",
            sessionIds.Count,
            userId,
            closed);

        // What the notices asked about is settled: the device and the
        // sign-ins are gone.
        if (deviceId is { } settledDevice)
        {
            await security.ResolveAsync(userId, SecurityNoticeKinds.DeviceKeyAdded, [settledDevice]);
        }

        var settledSessions = new List<Guid>(sessionIds);
        if (request.SessionId is { } requested)
        {
            settledSessions.Add(requested);
        }

        await security.ResolveAsync(userId, SecurityNoticeKinds.SignedIn, settledSessions);
        if (keysRevoked || sessionIds.Count > 0)
        {
            await security.NotifyAsync(
                userId,
                SecurityNoticeKinds.DeviceRemoved,
                name,
                deviceId ?? request.SessionId,
                callerSessionId);
        }
    }

    private static bool IsConfirmed(string? identityKey, Guid userId, DeviceKey device) =>
        identityKey is not null &&
        AccountIdentityCrypto.IsCertified(
            identityKey,
            device.IdentitySignature,
            userId,
            device.Id,
            device.PublicKey,
            device.SigningPublicKey,
            device.KemPublicKey);
}
