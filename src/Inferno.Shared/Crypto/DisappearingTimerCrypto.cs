using System.Text;
using Inferno.Shared.Contracts;

namespace Inferno.Shared.Crypto;

/// <summary>
/// Signs and checks the disappearing-message timer of a conversation with
/// the account identity of the member who set it
/// (<see cref="AccountIdentityCrypto"/>). The statement names the kind of
/// conversation, the conversation, the member, the timer and when it was
/// set: a signature for one conversation is worthless in another, and the
/// newest setting wins.
/// </summary>
public static class DisappearingTimerCrypto
{
    private const string Purpose = "disappearing-timer";

    public static DisappearingTimerDto Sign(
        string identityPrivateKey,
        Guid conversationId,
        bool isWhisper,
        Guid setByUserId,
        int seconds,
        DateTimeOffset setAt)
    {
        if (!InfernoDisappearing.IsAllowed(seconds))
        {
            throw new ArgumentOutOfRangeException(nameof(seconds), seconds, "Not one of the timers a member can choose.");
        }

        var setAtMs = setAt.ToUnixTimeMilliseconds();
        return new DisappearingTimerDto(
            seconds,
            setByUserId,
            DateTimeOffset.FromUnixTimeMilliseconds(setAtMs),
            AccountIdentityCrypto.Sign(identityPrivateKey, Purpose, Statement(conversationId, isWhisper, setByUserId, seconds, setAtMs)));
    }

    /// <summary>True when the identity key of the member it names signed exactly this timer for this conversation.</summary>
    public static bool Verify(string? setterIdentityKey, Guid conversationId, bool isWhisper, DisappearingTimerDto? timer) =>
        timer is not null &&
        InfernoDisappearing.IsAllowed(timer.Seconds) &&
        timer.SetByUserId != Guid.Empty &&
        timer.Signature?.Length == AccountIdentityCrypto.SignatureLength &&
        AccountIdentityCrypto.Verify(
            setterIdentityKey,
            timer.Signature,
            Purpose,
            Statement(conversationId, isWhisper, timer.SetByUserId, timer.Seconds, timer.SetAt.ToUnixTimeMilliseconds()));

    private static byte[] Statement(Guid conversationId, bool isWhisper, Guid setByUserId, int seconds, long setAtMs) =>
        Encoding.UTF8.GetBytes(
            $"{(isWhisper ? "whisper" : "room")}\n{conversationId:N}\n{setByUserId:N}\n{seconds}\n{setAtMs}");
}
