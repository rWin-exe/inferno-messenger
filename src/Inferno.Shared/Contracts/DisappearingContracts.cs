namespace Inferno.Shared.Contracts;

/// <summary>
/// The disappearing-message timer of a whisper or private room as a member
/// set it, signed by that member's account identity
/// (<c>DisappearingTimerCrypto</c>): the server can keep it, not make it up.
/// </summary>
/// <param name="Seconds">0 = off; otherwise one of <see cref="InfernoDisappearing.Choices"/>.</param>
/// <param name="SetByUserId">Who set it; their identity signed it.</param>
/// <param name="SetAt">When it was set (milliseconds), as signed; a later setting replaces an earlier one.</param>
public sealed record DisappearingTimerDto(
    int Seconds,
    Guid SetByUserId,
    DateTimeOffset SetAt,
    string Signature);

/// <summary>
/// One change of the timer as the history of a whisper or private room
/// shows it (<c>GET /api/whispers/{id}/timer/changes</c>,
/// <c>GET /api/channels/{id}/timer/changes</c>): the timer as its member
/// signed it, and that member's display name for the line.
/// </summary>
/// <param name="SetByName">The setter's display name now; empty if the server knows no such account.</param>
public sealed record DisappearingTimerChangeDto(
    DisappearingTimerDto Timer,
    string SetByName);

/// <summary>A member changed the timer of a whisper or private room.</summary>
/// <param name="ConversationId">The whisper conversation or the private room.</param>
public sealed record DisappearingTimerChangedDto(
    Guid ConversationId,
    bool IsWhisper,
    DisappearingTimerDto Timer);
