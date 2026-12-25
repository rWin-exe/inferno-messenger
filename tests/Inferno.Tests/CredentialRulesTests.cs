using Inferno.Shared.Validation;
using Xunit;

namespace Inferno.Tests;

public sealed class CredentialRulesTests
{
    [Theory]
    [InlineData("thor", true)]
    [InlineData("Thor_99", true)]
    [InlineData("a-b", true)]
    [InlineData("ab", false)]
    [InlineData("-thor", false)]
    [InlineData("thor!", false)]
    [InlineData("this_username_is_way_too_long", false)]
    public void UsernamePolicy(string username, bool expected)
    {
        Assert.Equal(expected, CredentialRules.IsValidUsername(username));
    }

    [Fact]
    public void PasswordPolicy()
    {
        Assert.False(CredentialRules.IsValidPassword("short"));
        Assert.True(CredentialRules.IsValidPassword(new string('x', 10)));
        Assert.False(CredentialRules.IsValidPassword(new string('x', 129)));
    }
}
