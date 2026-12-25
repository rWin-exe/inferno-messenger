using System.Collections.Concurrent;
using Inferno.Client.Localization;
using Inferno.Shared;
using Inferno.Shared.Contracts;
using Inferno.Shared.Crypto;

namespace Inferno.Client.Services;

/// <summary>How a conversation's disappearing-message timer checked out.</summary>
/// <param name="Verified">Signed by the account identity of the member it names, as this device knows it.</param>
public sealed record DisappearingTimerState(int Seconds, Guid? SetByUserId, DateTimeOffset? SetAt, bool Verified)
{
    public static DisappearingTimerState Off { get; } = new(InfernoDisappearing.Off, null, null, true);
}

/// <summary>
/// Disappearing messages (<see cref="InfernoDisappearing"/>): the timer of
/// each conversation as this device applies it to what it sends, setting a
/// new one, signed with the account identity, and checking the signatures
/// of the timer and of its changes in the history.
/// </summary>
public sealed partial class E2eeService
{
    /// <summary>Most timer signatures remembered as checked; past it, the memory starts over.</summary>
    private const int MaxCheckedTimerChanges = 4096;

    private readonly ConcurrentDictionary<Guid, int> _conversationTimers = new();
    private readonly ConcurrentDictionary<Guid, DateTimeOffset> _newestTimerSetAt = new();
    private readonly ConcurrentDictionary<CheckedTimerChange, byte> _checkedTimerChanges = new();

    /// <summary>
    /// The timer this device puts into the signed content of what it sends
    /// in <paramref name="conversationId"/>. Set whenever the app learns a
    /// conversation's timer; the server applies its own copy in any case.
    /// </summary>
    public void SetConversationTimer(Guid conversationId, int seconds)
    {
        if (seconds > 0 && InfernoDisappearing.IsAllowed(seconds))
        {
            _conversationTimers[conversationId] = seconds;
        }
        else
        {
            _conversationTimers.TryRemove(conversationId, out _);
        }
    }

    public int ConversationTimer(Guid conversationId) => _conversationTimers.GetValueOrDefault(conversationId);

    /// <summary>Signs a new timer for a whisper or private room with the account identity and sets it on the server.</summary>
    public async Task<DisappearingTimerDto> SetDisappearingTimerAsync(
        Guid conversationId,
        bool isWhisper,
        int seconds,
        CancellationToken cancellationToken = default)
    {
        if (session.User?.Id is not { } self || _identity?.AccountIdentityPrivateKey is not { } identityKey)
        {
            throw new E2eeException(AppLocalization.Translate("Dieses Gerät hält die Schlüssel deines Kontos nicht."));
        }

        // Later than every setting this device has seen, also when its clock is behind.
        var setAt = DateTimeOffset.UtcNow;
        if (_newestTimerSetAt.TryGetValue(conversationId, out var newest) && newest >= setAt)
        {
            setAt = newest.AddMilliseconds(1);
        }

        var timer = DisappearingTimerCrypto.Sign(identityKey, conversationId, isWhisper, self, seconds, setAt);
        if (isWhisper)
        {
            await api.SetWhisperTimerAsync(conversationId, timer, cancellationToken);
        }
        else
        {
            await api.SetChannelTimerAsync(conversationId, timer, cancellationToken);
        }

        _newestTimerSetAt[conversationId] = timer.SetAt;
        SetConversationTimer(conversationId, seconds);
        return timer;
    }

    /// <summary>
    /// Checks a timer the server reports for a conversation: signed by the
    /// account identity of the member it names (pinned where this device
    /// knows it) and not older than one this device has seen.
    /// </summary>
    public async Task<DisappearingTimerState> CheckTimerAsync(
        Guid conversationId,
        bool isWhisper,
        DisappearingTimerDto? timer,
        CancellationToken cancellationToken = default)
    {
        if (timer is null)
        {
            return DisappearingTimerState.Off;
        }

        var verified = false;
        try
        {
            // Fresh keys for the timer that applies now; the history's
            // changes check against the same lookup a moment later.
            var identityKey = await TimerSetterKeyAsync(timer.SetByUserId, fresh: true, cancellationToken);
            verified = IsSignedBy(identityKey, conversationId, isWhisper, timer) &&
                       !(_newestTimerSetAt.TryGetValue(conversationId, out var newest) && timer.SetAt < newest);
        }
        catch (Exception exception) when (exception is ApiException or HttpRequestException or E2eeException)
        {
            ClientLog.Warning(exception, "The disappearing-message timer of {ConversationId} could not be checked.", conversationId);
        }

        if (verified)
        {
            _newestTimerSetAt.AddOrUpdate(conversationId, timer.SetAt, (_, known) => known > timer.SetAt ? known : timer.SetAt);
        }

        return new DisappearingTimerState(timer.Seconds, timer.SetByUserId, timer.SetAt, verified);
    }

    /// <summary>
    /// Checks the changes of a conversation's timer as its history shows
    /// them: each signed by the account identity of the member it names
    /// (pinned where this device knows it), as <see cref="CheckTimerAsync"/>
    /// checks the timer that applies. That a change is older than another
    /// says nothing against it here. The keys of each member who set one are
    /// looked up once for all of that member's changes; they come from the
    /// keys this device remembers for reading the history, fresh only when a
    /// change does not verify with them. A signature that verified with the
    /// same identity key before is not checked again.
    /// </summary>
    /// <returns>For each change in order: whether its signature verified.</returns>
    public async Task<IReadOnlyList<bool>> CheckTimerChangesAsync(
        Guid conversationId,
        bool isWhisper,
        IReadOnlyList<DisappearingTimerDto> changes,
        CancellationToken cancellationToken = default)
    {
        var verified = new bool[changes.Count];
        foreach (var bySetter in Enumerable.Range(0, changes.Count).GroupBy(index => changes[index].SetByUserId))
        {
            try
            {
                var open = bySetter.ToArray();
                for (var attempt = 0; attempt < 2 && open.Length > 0; attempt++)
                {
                    var identityKey = await TimerSetterKeyAsync(bySetter.Key, fresh: attempt > 0, cancellationToken);

                    // Off the calling (UI) thread: a long history is a few
                    // hundred signatures, each with ML-DSA.
                    var signed = await Task.Run(
                        () => open.Where(index => IsSignedBy(identityKey, conversationId, isWhisper, changes[index])).ToArray(),
                        cancellationToken);
                    foreach (var index in signed)
                    {
                        verified[index] = true;
                    }

                    open = [.. open.Except(signed)];

                    // This account's own key is not looked up; there is nothing fresher.
                    if (bySetter.Key == session.User?.Id)
                    {
                        break;
                    }
                }
            }
            catch (Exception exception) when (exception is ApiException or HttpRequestException or E2eeException)
            {
                ClientLog.Warning(
                    exception,
                    "Changes of the disappearing-message timer of {ConversationId} by {UserId} could not be checked.",
                    conversationId,
                    bySetter.Key);
            }
        }

        return verified;
    }

    /// <summary>
    /// The account identity key a timer of <paramref name="setterId"/> must
    /// verify with: this account's own, or the one the setter's devices name
    /// on the server, unless an identity pinned for that account differs.
    /// The keys come from those remembered for reading the history
    /// (<see cref="GetHistoryKeysAsync"/>), from the server when
    /// <paramref name="fresh"/>.
    /// </summary>
    private async Task<string?> TimerSetterKeyAsync(Guid setterId, bool fresh, CancellationToken cancellationToken)
    {
        if (setterId == session.User?.Id)
        {
            return _identity?.AccountIdentityPublicKey;
        }

        var keys = await GetHistoryKeysAsync(setterId, fresh, cancellationToken);
        _ledger.Introduce(setterId, keys.Select(Ref));
        var identityKey = IdentityKeyOf(keys);
        return _ledger.PinnedIdentity(setterId) is { } pinned &&
               identityKey is not null &&
               !string.Equals(pinned, DeviceKeyLedger.IdentityPinOf(identityKey), StringComparison.Ordinal)
            ? null
            : identityKey;
    }

    /// <summary>
    /// Whether <paramref name="identityKey"/> signed this timer for this
    /// conversation (<see cref="DisappearingTimerCrypto.Verify"/>). What
    /// verified is remembered with the key: the same signature checked
    /// against the same key again costs nothing, against another key (an
    /// identity replaced, another one pinned) it is checked anew.
    /// </summary>
    private bool IsSignedBy(string? identityKey, Guid conversationId, bool isWhisper, DisappearingTimerDto change)
    {
        if (identityKey is null)
        {
            return false;
        }

        var checkedChange = new CheckedTimerChange(
            identityKey,
            conversationId,
            isWhisper,
            change.SetByUserId,
            change.Seconds,
            change.SetAt.ToUnixTimeMilliseconds(),
            change.Signature);
        if (_checkedTimerChanges.ContainsKey(checkedChange))
        {
            return true;
        }

        if (!DisappearingTimerCrypto.Verify(identityKey, conversationId, isWhisper, change))
        {
            return false;
        }

        if (_checkedTimerChanges.Count >= MaxCheckedTimerChanges)
        {
            _checkedTimerChanges.Clear();
        }

        _checkedTimerChanges.TryAdd(checkedChange, 0);
        return true;
    }

    /// <summary>A key and everything a timer's signature covers, with the signature: the same change, signed the same way, by that key.</summary>
    private readonly record struct CheckedTimerChange(
        string IdentityKey,
        Guid ConversationId,
        bool IsWhisper,
        Guid SetBy,
        int Seconds,
        long SetAtUnixMs,
        string Signature);
}
