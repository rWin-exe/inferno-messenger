using Microsoft.AspNetCore.SignalR;
using Inferno.Server.Hubs;
using Inferno.Shared.Contracts;
using Inferno.Shared.Realtime;

namespace Inferno.Server.Services;

/// <summary>
/// Sends presence to clients without disclosing private rooms. A presence
/// entry names the voice channel a user is in; for a private room only its
/// members may learn that. Everyone else sees the user as online and not in
/// voice, matching the room list, which hides private rooms from non-members.
/// </summary>
public sealed class PresenceNotifier(
    IHubContext<ChatHub> hub,
    ChannelService channels,
    HubConnectionRegistry connections,
    PresenceService presence)
{
    /// <summary>
    /// Tells clients about a member's presence. What is sent is the state
    /// at this moment, not the one the caller captured: publishes arrive from
    /// hub calls, requests and the relay's queue in no particular order, and
    /// an older snapshot sent last would stay on every client. A member who
    /// has gone offline meanwhile is not announced again (the removal has
    /// been, or will be).
    /// </summary>
    public async Task PublishAsync(PresenceUserDto state, CancellationToken cancellationToken = default)
    {
        if (presence.Get(state.Id) is not { } current)
        {
            return;
        }

        state = current;
        var audience = state.VoiceChannelId is { } channelId
            ? await channels.GetAudienceAsync(channelId, cancellationToken)
            : null;
        if (state.VoiceChannelId is not null && audience is null)
        {
            // The room is gone (a private room deleted a moment ago, say).
            // Whether it was private can no longer be told, so nobody learns
            // its id or who sat in it: treating it as public sent that to
            // every client.
            await hub.Clients.All.SendAsync(
                RealtimeNames.ClientEvents.PresenceChanged,
                Redact(state),
                cancellationToken);
            return;
        }

        if (audience is not { IsPrivate: true })
        {
            await hub.Clients.All.SendAsync(RealtimeNames.ClientEvents.PresenceChanged, state, cancellationToken);
            return;
        }

        var memberConnections = connections.ConnectionIdsFor(audience.MemberIds);
        await hub.Clients.AllExcept(memberConnections).SendAsync(
            RealtimeNames.ClientEvents.PresenceChanged,
            Redact(state),
            cancellationToken);

        var memberGroups = audience.MemberIds.Select(RealtimeNames.UserGroup).ToArray();
        if (memberGroups.Length > 0)
        {
            await hub.Clients.Groups(memberGroups).SendAsync(
                RealtimeNames.ClientEvents.PresenceChanged,
                state,
                cancellationToken);
        }
    }

    /// <summary>The current presence list as <paramref name="viewerId"/> may see it.</summary>
    public async Task<IReadOnlyList<PresenceUserDto>> SnapshotForAsync(
        Guid viewerId,
        CancellationToken cancellationToken = default)
    {
        var snapshot = presence.Snapshot();
        var voiceChannels = snapshot
            .Where(user => user.VoiceChannelId is not null)
            .Select(user => user.VoiceChannelId!.Value)
            .Distinct()
            .ToArray();
        if (voiceChannels.Length == 0)
        {
            return snapshot;
        }

        var hidden = await channels.GetHiddenChannelIdsAsync(viewerId, voiceChannels, cancellationToken);
        if (hidden.Count == 0)
        {
            return snapshot;
        }

        return snapshot
            .Select(user => user.VoiceChannelId is { } channelId && hidden.Contains(channelId) ? Redact(user) : user)
            .ToArray();
    }

    internal static PresenceUserDto Redact(PresenceUserDto state) =>
        state with { VoiceChannelId = null, SelfMuted = false, SelfDeafened = false };
}
