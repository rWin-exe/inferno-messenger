namespace Inferno.Shared.Contracts;

/// <summary>
/// Unread counts in the room and whisper lists stop at <see cref="Cap"/>:
/// the server does not count further, so a long absence from a busy room does
/// not make every list request walk the whole backlog. Clients show a capped
/// count as "99+".
/// </summary>
public static class UnreadCounts
{
    public const int Cap = 100;

    public static string Format(int count) =>
        count >= Cap ? $"{Cap - 1}+" : count.ToString(System.Globalization.CultureInfo.InvariantCulture);
}
