namespace Inferno.Shared.Crypto;

/// <summary>
/// A member's reaction to a message in an encrypted conversation (a whisper,
/// a private room), sealed like a message by the reacting device: the server
/// stores that someone reacted, not with what.
/// </summary>
/// <param name="Kind">Always <see cref="ReactionKind"/>: no message payload reads as one, and no reaction as a message.</param>
/// <param name="To">The client nonce of the message it belongs to, as the server stored it for that message.</param>
/// <param name="Emoji">One of <see cref="InfernoReactions.Allowed"/>, or null when the member took the reaction back.</param>
/// <param name="AtUnixMs">The reacting device's clock: of two reactions by the same member, the later one counts.</param>
public sealed record E2eeReactionPayload(string Kind, string To, string? Emoji, long AtUnixMs)
{
    public const string ReactionKind = "reaction";

    /// <summary>Longest reaction envelope the server stores.</summary>
    public const int MaxEnvelopeLength = 2048;

    public static E2eeReactionPayload For(string targetNonce, string? emoji, DateTimeOffset at) =>
        new(ReactionKind, targetNonce, emoji, at.ToUnixTimeMilliseconds());

    /// <summary>
    /// A reaction to exactly the message with <paramref name="targetNonce"/>
    /// and with an emoji the apps show; anything else is not taken.
    /// </summary>
    public bool BelongsTo(string? targetNonce) =>
        Kind == ReactionKind &&
        !string.IsNullOrEmpty(targetNonce) &&
        string.Equals(To, targetNonce, StringComparison.Ordinal) &&
        (Emoji is null || InfernoReactions.IsAllowed(Emoji));
}
