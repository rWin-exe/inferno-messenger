using Inferno.Client.Models;
using Inferno.Shared;
using Inferno.Shared.Contracts;
using Xunit;

namespace Inferno.Tests;

/// <summary>
/// Blocks of messages (<see cref="MessageGrouping"/>): what joins the block
/// of the message before it and what starts a new one.
/// </summary>
public sealed class MessageGroupingTests
{
    private static readonly Guid Anna = Guid.NewGuid();
    private static readonly Guid Bert = Guid.NewGuid();
    private static readonly DateTimeOffset Noon = new(2026, 12, 14, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Messages_of_one_author_within_a_few_minutes_form_a_block()
    {
        var messages = new[] { Message(Anna, 0), Message(Anna, 1), Message(Anna, 5), Message(Anna, 11) };

        Apply(messages);

        Assert.Equal([false, true, true, false], messages.Select(message => message.IsContinuation));
    }

    [Fact]
    public void Another_author_starts_a_new_block()
    {
        var messages = new[] { Message(Anna, 0), Message(Bert, 1), Message(Anna, 2) };

        Apply(messages);

        Assert.All(messages, message => Assert.False(message.IsContinuation));
    }

    [Fact]
    public void A_reply_and_the_new_line_start_a_block_of_their_own()
    {
        var reply = Message(Anna, 1, replyTo: Guid.NewGuid());
        var afterNewLine = Message(Anna, 2);
        afterNewLine.ShowUnreadDivider = true;
        var messages = new[] { Message(Anna, 0), reply, afterNewLine, Message(Anna, 3) };

        Apply(messages);

        Assert.Equal([false, false, false, true], messages.Select(message => message.IsContinuation));
    }

    [Fact]
    public void A_new_day_gets_a_divider_and_a_new_block()
    {
        var messages = new[] { Message(Anna, 0), Message(Anna, 24 * 60) };

        Apply(messages);

        Assert.True(messages[0].ShowDayDivider);
        Assert.True(messages[1].ShowDayDivider);
        Assert.False(messages[1].IsContinuation);
        Assert.Equal(messages[1].PostedLocal.Date.ToString("d"), messages[1].DayLabel);
    }

    [Fact]
    public void The_new_line_later_ends_a_block_at_once()
    {
        var messages = new[] { Message(Anna, 0), Message(Anna, 1) };
        Apply(messages);
        Assert.True(messages[1].IsContinuation);

        messages[1].ShowUnreadDivider = true;

        Assert.False(messages[1].IsContinuation);
    }

    private static void Apply(IEnumerable<MessageViewModel> messages) =>
        MessageGrouping.Apply(messages, date => date.ToString("d"));

    private static MessageViewModel Message(Guid author, int minutes, Guid? replyTo = null) => new(
        new MessageDto(
            Guid.NewGuid(),
            Guid.NewGuid(),
            author,
            author == Anna ? "Anna" : "Bert",
            "#F2A65A",
            InfernoRoles.Member,
            "Hallo",
            Noon.AddMinutes(minutes),
            null,
            null,
            ReplyToMessageId: replyTo),
        Anna,
        currentUserCanModerate: false);
}
