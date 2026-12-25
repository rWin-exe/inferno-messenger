namespace Inferno.Client.Models;

/// <summary>
/// Day dividers and blocks of messages in a conversation, in display order.
/// A message that follows one of the same author within <see cref="Span"/>
/// on the same day joins its block and is shown without avatar and name.
/// A reply and the first message after the "new" line start a block of
/// their own.
/// </summary>
public static class MessageGrouping
{
    /// <summary>How long after a message the next one of the same author joins its block.</summary>
    public static readonly TimeSpan Span = TimeSpan.FromMinutes(5);

    public static void Apply(IEnumerable<MessageViewModel> messages, Func<DateTime, string> formatDay)
    {
        MessageViewModel? previous = null;
        foreach (var message in messages)
        {
            var date = message.PostedLocal.Date;
            if (previous is null || previous.PostedLocal.Date != date)
            {
                message.ShowDayDivider = true;
                message.DayLabel = formatDay(date);
            }
            else
            {
                message.ShowDayDivider = false;
                message.DayLabel = string.Empty;
            }

            message.IsContinuation = previous is not null
                && !message.ShowDayDivider
                && !message.ShowUnreadDivider
                && !message.HasReply
                && previous.AuthorId == message.AuthorId
                && message.PostedLocal >= previous.PostedLocal
                && message.PostedLocal - previous.PostedLocal <= Span;
            previous = message;
        }
    }
}
