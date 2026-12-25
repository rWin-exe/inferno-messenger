using System.Security.Cryptography;
using Inferno.Shared.Voice;
using Xunit;

namespace Inferno.Tests;

public sealed class Base64UrlTests
{
    [Fact]
    public void Round_trips_every_length_without_padding_or_url_unsafe_characters()
    {
        for (var length = 0; length <= 65; length++)
        {
            var data = RandomNumberGenerator.GetBytes(length);
            var encoded = Base64Url.Encode(data);

            Assert.DoesNotContain('=', encoded);
            Assert.DoesNotContain('+', encoded);
            Assert.DoesNotContain('/', encoded);
            if (length > 0)
            {
                Assert.True(Base64Url.TryDecode(encoded, out var decoded));
                Assert.Equal(data, decoded);
            }
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("a")]
    [InlineData("ab!c")]
    public void Rejects_empty_and_malformed_input(string? value)
    {
        Assert.False(Base64Url.TryDecode(value, out var bytes));
        Assert.Empty(bytes);
    }

    [Fact]
    public void Accepts_padded_input()
    {
        Assert.True(Base64Url.TryDecode("AQI=", out var bytes));
        Assert.Equal([1, 2], bytes);
    }
}
