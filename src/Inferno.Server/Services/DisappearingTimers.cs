using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Inferno.Server.Data;
using Inferno.Server.Hubs;
using Inferno.Shared;
using Inferno.Shared.Contracts;
using Inferno.Shared.Crypto;
using Inferno.Shared.Realtime;

namespace Inferno.Server.Services;

/// <summary>A disappearing-message timer that was stored, and the accounts whose devices are told.</summary>
public sealed record DisappearingTimerChange(DisappearingTimerChangedDto Change, IReadOnlyList<Guid> MemberIds);

/// <summary>
/// The checks on a disappearing-message timer a member hands in. The server
/// cannot make one up or change it: the member's account identity signs it
/// (<see cref="DisappearingTimerCrypto"/>), and only a later setting replaces
/// an earlier one. What the server does decide is when a message sent under
/// the timer disappears (<see cref="InfernoDisappearing.ExpiresAt"/>). Every
/// accepted change stays in the conversation's history
/// (<see cref="TimerChange"/>) until the conversation goes or retention
/// removes it.
/// </summary>
public static class DisappearingTimers
{
    /// <summary>
    /// The timer as it is stored and passed on (its time at millisecond
    /// precision, as it is signed), or a refusal: <c>timer_invalid</c>,
    /// <c>timer_outdated</c> (409), <c>timer_clock_ahead</c> (409: the
    /// device's clock runs ahead, a retry would fail the same way) or
    /// <c>timer_signature_invalid</c>.
    /// </summary>
    /// <param name="storedSetAt">When the timer stored now was set; null if none was.</param>
    public static DisappearingTimerDto Accept(
        DisappearingTimerDto? timer,
        Guid callerId,
        string? callerIdentityKey,
        Guid conversationId,
        bool isWhisper,
        DateTimeOffset? storedSetAt,
        DateTimeOffset now)
    {
        if (timer is null || timer.SetByUserId != callerId)
        {
            throw new ChatException("timer_invalid", "A member sets the timer in their own name.");
        }

        if (!InfernoDisappearing.IsAllowed(timer.Seconds))
        {
            throw new ChatException("timer_invalid", "This timer is not one of the timers a member can choose.");
        }

        var accepted = timer with { SetAt = DateTimeOffset.FromUnixTimeMilliseconds(timer.SetAt.ToUnixTimeMilliseconds()) };
        if (accepted.SetAt > now + InfernoDisappearing.MaxClockSkew)
        {
            throw new ChatException(
                "timer_clock_ahead",
                "The timer was set ahead of the server's clock; the device's clock runs fast.",
                StatusCodes.Status409Conflict);
        }

        if (storedSetAt is { } stored && accepted.SetAt <= stored)
        {
            throw Outdated("A timer set later is stored already.");
        }

        if (!DisappearingTimerCrypto.Verify(callerIdentityKey, conversationId, isWhisper, accepted))
        {
            throw new ChatException("timer_signature_invalid", "The timer is not signed by the member's account identity.");
        }

        return accepted;
    }

    public static ChatException Outdated(string message = "A timer set later is stored already.") =>
        new("timer_outdated", message, StatusCodes.Status409Conflict);

    /// <summary>The row that keeps an accepted change in its conversation's history.</summary>
    public static TimerChange Record(DisappearingTimerDto accepted, Guid? directConversationId = null, Guid? channelId = null) =>
        new()
        {
            DirectConversationId = directConversationId,
            ChannelId = channelId,
            Seconds = accepted.Seconds,
            SetBy = accepted.SetByUserId,
            SetAt = accepted.SetAt,
            Signature = accepted.Signature
        };

    /// <summary>
    /// The newest changes of one conversation's timer
    /// (<see cref="InfernoDisappearing.TimerHistoryLimit"/>), oldest first,
    /// each as it was signed and with the setter's display name.
    /// </summary>
    public static async Task<IReadOnlyList<DisappearingTimerChangeDto>> LoadChangesAsync(
        InfernoDbContext db,
        IQueryable<TimerChange> changes,
        CancellationToken cancellationToken)
    {
        var newest = await changes
            .AsNoTracking()
            .OrderByDescending(change => change.SetAt)
            .Take(InfernoDisappearing.TimerHistoryLimit)
            .Select(change => new
            {
                change.Seconds,
                change.SetBy,
                change.SetAt,
                change.Signature,
                Name = db.Users.Where(user => user.Id == change.SetBy).Select(user => user.DisplayName).FirstOrDefault()
            })
            .ToListAsync(cancellationToken);
        newest.Reverse();
        return [.. newest.Select(change => new DisappearingTimerChangeDto(
            new DisappearingTimerDto(change.Seconds, change.SetBy, change.SetAt, change.Signature),
            change.Name ?? string.Empty))];
    }

    /// <summary>Tells every device of every member. Not tied to the request: the timer is stored already.</summary>
    public static async Task NotifyAsync(IHubContext<ChatHub> hub, DisappearingTimerChange change)
    {
        var groups = change.MemberIds.Distinct().Select(RealtimeNames.UserGroup).ToArray();
        if (groups.Length > 0)
        {
            await hub.Clients.Groups(groups).SendAsync(
                RealtimeNames.ClientEvents.DisappearingTimerChanged,
                change.Change,
                CancellationToken.None);
        }
    }
}
