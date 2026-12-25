using Inferno.Server.Security;
using Xunit;

namespace Inferno.Tests;

public sealed class HealthCheckProbeTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("*")]
    [InlineData("chat.example.com;*")]
    [InlineData("chat.example.com;127.0.0.1")]
    public void The_Default_Host_Is_Used_When_It_Is_Allowed(string? allowedHosts)
    {
        Assert.Null(HealthCheckProbe.ResolveHostHeader(allowedHosts));
    }

    [Theory]
    [InlineData("chat.example.com", "chat.example.com")]
    [InlineData(" chat.example.com ; 203.0.113.10 ", "chat.example.com")]
    [InlineData("*.example.com", "health.example.com")]
    public void A_Restricted_Host_List_Is_Answered_With_An_Allowed_Name(string allowedHosts, string expected)
    {
        // Otherwise host filtering rejects the probe with 400 and a healthy
        // server is reported as not ready.
        Assert.Equal(expected, HealthCheckProbe.ResolveHostHeader(allowedHosts));
    }
}
