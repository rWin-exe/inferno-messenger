using Inferno.Client.Models;
using Inferno.Shared;
using Inferno.Shared.Contracts;
using Inferno.Shared.Crypto;
using Xunit;

namespace Inferno.Tests;

public sealed class SealedReactionViewTests
{
    private static readonly Guid Me = Guid.NewGuid();
    private static readonly Guid Bert = Guid.NewGuid();
    private static readonly Guid Carl = Guid.NewGuid();
    private const string Nonce = "0123456789abcdef0123456789abcdef";

    [Fact]
    public void Opened_reactions_are_counted_on_the_device_with_the_own_one_marked()
    {
        var message = Encrypted();
        var at = DateTimeOffset.UtcNow;

        Assert.True(message.ApplySealedReaction(Bert, E2eeReactionPayload.For(Nonce, "🔥", at), Me, null));
        Assert.True(message.ApplySealedReaction(Carl, E2eeReactionPayload.For(Nonce, "🔥", at), Me, null));
        Assert.True(message.ApplySealedReaction(Me, E2eeReactionPayload.For(Nonce, "👍", at), Me, null));

        Assert.Equal([("🔥", 2, false), ("👍", 1, true)], message.Reactions.Select(item => (item.Emoji, item.Count, item.ReactedByMe)));
        Assert.Equal("👍", message.OwnSealedReaction(Me));

        // Taken back: counted again; equal counts in the server's order.
        Assert.True(message.ApplySealedReaction(Carl, null, Me, null));
        Assert.Equal([("👍", 1, true), ("🔥", 1, false)], message.Reactions.Select(item => (item.Emoji, item.Count, item.ReactedByMe)));
    }

    [Fact]
    public void An_older_reaction_of_the_same_member_does_not_replace_a_newer_one()
    {
        var message = Encrypted();
        var at = DateTimeOffset.UtcNow;
        message.ApplySealedReaction(Bert, E2eeReactionPayload.For(Nonce, "😂", at), Me, null);

        Assert.False(message.ApplySealedReaction(Bert, E2eeReactionPayload.For(Nonce, "😢", at.AddMinutes(-1)), Me, null));
        Assert.False(message.ApplySealedReaction(Bert, E2eeReactionPayload.For(Nonce, "😢", at), Me, null));
        Assert.Equal("😂", Assert.Single(message.Reactions).Emoji);

        Assert.True(message.ApplySealedReaction(Bert, E2eeReactionPayload.For(Nonce, "😢", at.AddMinutes(1)), Me, null));
        Assert.Equal("😢", Assert.Single(message.Reactions).Emoji);
    }

    [Theory]
    [InlineData("🔥", Nonce, true)]
    [InlineData(null, Nonce, true)]
    [InlineData("🔥", "another", false)]
    [InlineData("💩", Nonce, false)]
    [InlineData("🔥", null, false)]
    public void A_reaction_belongs_only_to_its_message_and_to_the_known_emojis(string? emoji, string? targetNonce, bool belongs) =>
        Assert.Equal(belongs, E2eeReactionPayload.For(Nonce, emoji, DateTimeOffset.UtcNow).BelongsTo(targetNonce));

    [Fact]
    public void A_plain_message_takes_no_sealed_reactions()
    {
        var plain = new MessageViewModel(
            new MessageDto(Guid.NewGuid(), Guid.NewGuid(), Bert, "Bert", "#00ff00", InfernoRoles.Member, "offen",
                DateTimeOffset.UtcNow, null, Nonce),
            Me,
            false,
            Nonce);

        Assert.False(plain.ApplySealedReaction(Bert, E2eeReactionPayload.For(Nonce, "🔥", DateTimeOffset.UtcNow), Me, null));
        Assert.Empty(plain.Reactions);
    }

    private static MessageViewModel Encrypted() =>
        new(
            new MessageDto(Guid.NewGuid(), Guid.NewGuid(), Bert, "Bert", "#00ff00", InfernoRoles.Member, "Pizza?",
                DateTimeOffset.UtcNow, null, Nonce, EncryptedContent: "{}"),
            Me,
            false,
            Nonce,
            isEncrypted: true);
}
