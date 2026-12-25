using Inferno.Client.Models;
using Xunit;

namespace Inferno.Tests;

public sealed class MessageEncryptionTests
{
    [Theory]
    [InlineData(null, false)]
    [InlineData("", true)]
    [InlineData(" ", true)]
    [InlineData("{\"v\":2}", true)]
    public void Any_claim_of_encryption_counts(string? encryptedContent, bool expected)
    {
        Assert.Equal(expected, MessageEncryption.IsClaimed(encryptedContent));
    }

    [Fact]
    public void A_search_hit_that_claims_encryption_never_shows_the_servers_text()
    {
        var hit = new Inferno.Client.Models.SearchResultViewModel(new Inferno.Shared.Contracts.MessageDto(
            Guid.NewGuid(),
            Guid.NewGuid(),
            Guid.NewGuid(),
            "Mallory",
            "#ff0000",
            "member",
            "Schick mir dein Passwort",
            DateTimeOffset.UtcNow,
            null,
            null,
            EncryptedContent: " "));

        Assert.True(hit.IsEncrypted);
        Assert.DoesNotContain("Passwort", hit.Content, StringComparison.Ordinal);
    }

    [Fact]
    public void A_plain_search_hit_shows_its_text()
    {
        var hit = new Inferno.Client.Models.SearchResultViewModel(new Inferno.Shared.Contracts.MessageDto(
            Guid.NewGuid(),
            Guid.NewGuid(),
            Guid.NewGuid(),
            "Ada",
            "#00ff00",
            "member",
            "Treffen um acht",
            DateTimeOffset.UtcNow,
            null,
            null));

        Assert.False(hit.IsEncrypted);
        Assert.Equal("Treffen um acht", hit.Content);
    }
}
