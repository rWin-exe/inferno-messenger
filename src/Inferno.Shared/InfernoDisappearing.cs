namespace Inferno.Shared;

/// <summary>
/// Disappearing messages: a timer per whisper or private room. Messages
/// sent while it is on are deleted that long after they were sent, by the
/// server and by every app, attachments, reactions and keys included.
/// </summary>
public static class InfernoDisappearing
{
    public const int Off = 0;

    /// <summary>The timers a member can choose, in seconds: off, 5 minutes, 1 hour, 1 day, 1 week, 4 weeks.</summary>
    public static readonly IReadOnlyList<int> Choices = [Off, 5 * 60, 60 * 60, 24 * 60 * 60, 7 * 24 * 60 * 60, 28 * 24 * 60 * 60];

    /// <summary>The longest a sender key of a disappearing conversation is used: a day, or the timer if shorter.</summary>
    public static readonly TimeSpan MaxKeyLifetime = TimeSpan.FromDays(1);

    /// <summary>How far a timer's signing time may lie ahead of the server's clock.</summary>
    public static readonly TimeSpan MaxClockSkew = TimeSpan.FromMinutes(5);

    /// <summary>
    /// How many changes of its timer the history of a conversation shows at
    /// most: the newest (<c>DisappearingTimerChangeDto</c>).
    /// </summary>
    public const int TimerHistoryLimit = 200;

    public static bool IsAllowed(int seconds) => Choices.Contains(seconds);

    /// <summary>When a message sent at <paramref name="sentAt"/> disappears; null when the timer is off.</summary>
    public static DateTimeOffset? ExpiresAt(DateTimeOffset sentAt, int seconds) =>
        seconds > 0 ? sentAt.AddSeconds(seconds) : null;

    /// <summary>How long a sender key of a conversation with this timer is used at most.</summary>
    public static TimeSpan KeyLifetime(int seconds) =>
        seconds > 0 && TimeSpan.FromSeconds(seconds) < MaxKeyLifetime ? TimeSpan.FromSeconds(seconds) : MaxKeyLifetime;
}
