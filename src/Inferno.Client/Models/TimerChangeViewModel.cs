using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using Inferno.Client.Localization;

namespace Inferno.Client.Models;

/// <summary>
/// A change of the disappearing-message timer, shown as a line between the
/// messages of a whisper or private room („Anna hat selbstlöschende
/// Nachrichten auf 1 Tag gestellt.“). It is not a message: nothing counts it
/// as unread, finds it, previews it or answers it, and it stays when the
/// timer takes messages away.
/// </summary>
public sealed partial class TimerChangeViewModel : ObservableObject
{
    /// <param name="setByName">The setter's name for later changes of the same member; may be empty.</param>
    /// <param name="text">What the line says.</param>
    /// <param name="warning">Why the change is not to be trusted; null when its signature verified.</param>
    public TimerChangeViewModel(
        Guid setByUserId,
        string setByName,
        int seconds,
        DateTimeOffset setAt,
        string text,
        string? warning)
    {
        SetByUserId = setByUserId;
        SetByName = setByName;
        Seconds = seconds;
        SetAt = setAt;
        SetLocal = setAt.ToLocalTime();
        Text = text;
        Warning = warning;
        TimeLabel = Clock;
    }

    public Guid SetByUserId { get; }
    public string SetByName { get; }
    public int Seconds { get; }

    /// <summary>When the timer was changed, as its setter signed it.</summary>
    public DateTimeOffset SetAt { get; }
    public DateTimeOffset SetLocal { get; }
    public string Text { get; }

    /// <summary>
    /// Shown with the warning sign and as the tooltip of the line; null for
    /// a change whose signature verified.
    /// </summary>
    public string? Warning { get; }

    public bool HasWarning => Warning is not null;

    /// <summary>The time of day, with the day where the line stands among the messages of another one.</summary>
    [ObservableProperty]
    public partial string TimeLabel { get; private set; }

    private string Clock => SetLocal.ToString("HH:mm", CultureInfo.CurrentCulture);

    /// <summary>
    /// The day of the messages the line stands among (the newest one before
    /// it), null when none is: the time of day alone only where that is the
    /// line's own day, so the line never reads as a time of another day.
    /// </summary>
    public void PlaceAmong(DateTime? dayOfMessagesBefore) =>
        TimeLabel = dayOfMessagesBefore == SetLocal.Date ? Clock : $"{Day(SetLocal.Date)}, {Clock}";

    /// <summary>Two lines for the same change: the same member at the same moment.</summary>
    public bool IsSameChange(TimerChangeViewModel other) =>
        SetByUserId == other.SetByUserId && SetAt == other.SetAt;

    private static string Day(DateTime date)
    {
        var today = DateTime.Today;
        return date == today
            ? AppLocalization.Translate("Heute")
            : date == today.AddDays(-1)
                ? AppLocalization.Translate("Gestern")
                : date.ToString("d", CultureInfo.CurrentCulture);
    }
}
