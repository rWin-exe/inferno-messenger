using Inferno.Shared.Realtime;
using Xunit;

namespace Inferno.Tests;

public sealed class HubErrorTests
{
    [Fact]
    public void Extracts_the_code_from_a_wrapped_signalr_error()
    {
        const string message =
            "An unexpected error occurred invoking 'SendMessage' on the server. HubException: message_invalid";

        Assert.Equal("message_invalid", HubError.ExtractCode(message));
    }

    [Fact]
    public void Extracts_the_code_when_a_stack_trace_follows()
    {
        const string message =
            "An unexpected error occurred invoking 'SendMessage' on the server. HubException: rate_limited\n" +
            "   at Inferno.Server.Hubs.ChatHub.SendMessage()";

        Assert.Equal("rate_limited", HubError.ExtractCode(message));
    }

    [Theory]
    [InlineData("message_invalid")]
    [InlineData("rate_limited")]
    public void Passes_a_bare_code_through(string message) =>
        Assert.Equal(message, HubError.ExtractCode(message));

    [Fact]
    public void Returns_an_unrecognized_message_unchanged_so_nothing_is_swallowed()
    {
        const string message = "An unexpected error occurred invoking 'SendMessage' on the server.";

        Assert.Equal(message, HubError.ExtractCode(message));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Handles_empty_input(string? message) =>
        Assert.Equal(string.Empty, HubError.ExtractCode(message));
}
