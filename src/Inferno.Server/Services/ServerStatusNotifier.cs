using Microsoft.AspNetCore.SignalR;
using Inferno.Server.Hubs;
using Inferno.Shared;
using Inferno.Shared.Contracts;
using Inferno.Shared.Realtime;

namespace Inferno.Server.Services;

/// <summary>
/// Tells the administrators who are online when a background job starts
/// failing or works again (<see cref="RealtimeNames.ClientEvents.ServerStatusChanged"/>),
/// and writes the change to the log.
/// </summary>
/// <remarks>
/// The administrators are looked up when the event is sent, from the
/// presence (which follows role changes), and reached through their user
/// groups. A group of administrators joined at connect would go stale: a
/// member promoted or demoted while connected keeps the connection.
/// </remarks>
public sealed class ServerStatusNotifier : IDisposable
{
    private readonly ServerJobStatus _status;
    private readonly PresenceService _presence;
    private readonly IHubContext<ChatHub> _hub;
    private readonly ILogger<ServerStatusNotifier> _logger;

    public ServerStatusNotifier(
        ServerJobStatus status,
        PresenceService presence,
        IHubContext<ChatHub> hub,
        ILogger<ServerStatusNotifier> logger)
    {
        _status = status;
        _presence = presence;
        _hub = hub;
        _logger = logger;
        _status.Changed += OnChanged;
    }

    /// <summary>
    /// Not awaited by the job that reported: a backup or a sweep must not
    /// wait for the hub.
    /// </summary>
    private void OnChanged(ServerJobStatusDto job)
    {
        if (job.State == ServerJobStates.Failing)
        {
            _logger.LogWarning("Background job {Job} is failing: {Reason}", job.Id, job.FailureMessage);
        }
        else
        {
            _logger.LogInformation("Background job {Job} works again.", job.Id);
        }

        _ = NotifyAsync(job);
    }

    private async Task NotifyAsync(ServerJobStatusDto job)
    {
        try
        {
            var groups = _presence.Snapshot()
                .Where(user => InfernoRoles.IsAdmin(user.Role))
                .Select(user => RealtimeNames.UserGroup(user.Id))
                .ToArray();
            if (groups.Length > 0)
            {
                await _hub.Clients.Groups(groups).SendAsync(RealtimeNames.ClientEvents.ServerStatusChanged, job);
            }
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Could not tell the administrators about background job {Job}.", job.Id);
        }
    }

    public void Dispose() => _status.Changed -= OnChanged;
}
