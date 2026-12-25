using Inferno.Shared.Validation;
using Xunit;

namespace Inferno.Tests;

public sealed class PasskeyBrowserUrlTests
{
    private static readonly Uri Server = new("https://inferno.example.com:5443/");

    [Fact]
    public void Relative_Path_Stays_On_The_Server()
    {
        var url = PasskeyBrowserUrl.Build(Server, "/passkeys/login/abc", "s3cr+t");

        Assert.Equal("https://inferno.example.com:5443/passkeys/login/abc?secret=s3cr%2Bt", url.AbsoluteUri);

        // A protocol-relative path loses its leading slashes and stays local.
        var relative = PasskeyBrowserUrl.Build(Server, "//evil.example/phish", "x");
        Assert.Equal("inferno.example.com", relative.Host);
    }

    [Theory]
    [InlineData("search-ms:query=x&crumb=location:\\\\attacker\\share")]
    [InlineData("file:///C:/Windows/System32/calc.exe")]
    [InlineData("https://evil.example/phish")]
    [InlineData("http://inferno.example.com:5443/downgrade")]
    [InlineData("https://inferno.example.com:9999/other-port")]
    [InlineData("https://user@inferno.example.com:5443/userinfo")]
    public void Paths_That_Leave_The_Server_Are_Rejected(string browserPath)
    {
        Assert.Throws<InvalidOperationException>(() =>
            PasskeyBrowserUrl.Build(Server, browserPath, "secret"));
    }
}
