using Inferno.Client.Services;
using Inferno.Shared.Contracts;
using Xunit;

namespace Inferno.Tests;

public sealed class ConversationGuardsTests
{
    [Fact]
    public void A_history_page_only_keeps_messages_of_the_room_that_was_asked_for()
    {
        var asked = Guid.NewGuid();
        var other = Guid.NewGuid();
        var mine = Message(asked);
        var page = new MessagePageDto([mine, Message(other), Message(asked)], HasMore: true);

        // Encrypted messages are decrypted for the conversation they name
        // themselves: genuine messages of another room, served in this
        // room's history, appeared here as verified ones.
        var kept = ConversationGuards.OnlyFrom(asked, page);

        Assert.Equal(2, kept.Messages.Count);
        Assert.All(kept.Messages, message => Assert.Equal(asked, message.ChannelId));
        Assert.Same(mine, kept.Messages[0]);
        Assert.True(kept.HasMore);

        // Nothing foreign: the list is passed on as it is.
        IReadOnlyList<MessageDto> clean = [mine];
        Assert.Same(clean, ConversationGuards.OnlyFrom(asked, clean));
        Assert.Empty(ConversationGuards.OnlyFrom(Guid.NewGuid(), clean));
    }

    [Fact]
    public void A_whisper_page_only_keeps_messages_of_the_conversation_that_was_asked_for()
    {
        var asked = Guid.NewGuid();
        var page = new WhisperPageDto([Whisper(asked), Whisper(Guid.NewGuid())], HasMore: false);

        var kept = ConversationGuards.OnlyFrom(asked, page);

        Assert.Equal(asked, Assert.Single(kept.Messages).ConversationId);
    }

    [Fact]
    public void Only_the_two_participants_can_be_the_author_of_a_whisper()
    {
        var self = Guid.NewGuid();
        var other = Guid.NewGuid();

        Assert.True(ConversationGuards.IsWhisperParticipant(self, self, other));
        Assert.True(ConversationGuards.IsWhisperParticipant(other, self, other));

        // A third account the server names: its keys are not asked for, so
        // its message cannot show up as a verified one of this conversation.
        Assert.False(ConversationGuards.IsWhisperParticipant(Guid.NewGuid(), self, other));
        Assert.False(ConversationGuards.IsWhisperParticipant(other, self, otherUserId: null));
        Assert.False(ConversationGuards.IsWhisperParticipant(other, selfId: null, otherUserId: null));
    }

    [Theory]
    [InlineData("invalid_refresh_token", true)]
    [InlineData("account_banned", true)]
    [InlineData("unauthorized", false)] // a bare 401 from a proxy or gateway
    [InlineData("forbidden", false)]
    [InlineData("rate_limited", false)]
    [InlineData(null, false)]
    public void Only_the_servers_own_verdict_ends_a_session(string? code, bool ends)
    {
        Assert.Equal(ends, InfernoApiClient.IsSessionEndingCode(code));
    }

    private static MessageDto Message(Guid channelId) => new(
        Guid.NewGuid(), channelId, Guid.NewGuid(), "Author", "#F2A65A", "member", "text",
        DateTimeOffset.UtcNow, null, null);

    private static WhisperMessageDto Whisper(Guid conversationId) => new(
        Guid.NewGuid(), conversationId, Guid.NewGuid(), "Author", "#F2A65A", "member", "text",
        DateTimeOffset.UtcNow, null, null);
}
