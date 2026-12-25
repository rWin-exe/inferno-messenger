using System.Security.Cryptography;
using Inferno.Client.Services;
using Xunit;

namespace Inferno.Tests;

/// <summary>
/// Invitation links as the systems hand them to the app, and where they go:
/// waiting for a screen at a cold start, to the sign-in screen or the main
/// window, once per click.
/// </summary>
public sealed class InviteLinkRouterTests
{
    private static readonly InviteLink Invitation =
        InviteLink.For(new Uri("https://chat.example.com:5443"), Convert.ToHexString(SHA256.HashData("server key"u8)), "ABCD-EFGH-JKMN")!;

    private static readonly string Text = Invitation.ToText();

    public static TheoryData<string> HandedOver() =>
    [
        Text,
        Text.ToLowerInvariant(),
        "inferno" + Text["INFERNO".Length..],
        "  " + Text + "\r\n",
        Text + "/",
        "inferno://" + Text["INFERNO:".Length..],
        "inferno:///" + Text["INFERNO:".Length..] + "/",
        Text.Replace(":", "%3A", StringComparison.Ordinal).Replace("INFERNO%3A", "inferno:", StringComparison.Ordinal),
        Uri.EscapeDataString(Text)
    ];

    [Theory]
    [MemberData(nameof(HandedOver))]
    public void A_link_reads_as_the_invitation_whatever_the_system_added(string handedOver)
    {
        Assert.True(InviteLink.IsLinkText(handedOver));
        Assert.True(InviteLink.TryParseLink(handedOver, out var link));
        Assert.Equal(Invitation, link);
    }

    [Fact]
    public void An_ipv6_host_reads_with_or_without_encoded_brackets()
    {
        var invitation = InviteLink.For(new Uri("https://[2001:db8::7]:5443"), Invitation.KeyPin, "ABCD")!;
        var text = invitation.ToText();
        var bracketed = string.Concat(text.AsSpan(0, text.LastIndexOf(":2001", StringComparison.Ordinal) + 1), "%5B2001:DB8::7%5D/");

        Assert.True(InviteLink.TryParseLink(text, out var plain));
        Assert.True(InviteLink.TryParseLink(bracketed, out var encoded));
        Assert.Equal(invitation, plain);
        Assert.Equal(invitation, encoded);
    }

    [Theory]
    [InlineData("")]
    [InlineData("inferno:")]
    [InlineData("inferno:D:AAAA:BBBB")]
    [InlineData("inferno:J:nonsense")]
    public void An_inferno_link_that_is_no_invitation_does_not_read(string text)
    {
        Assert.False(InviteLink.TryParseLink(text, out var link));
        Assert.Null(link);
    }

    [Theory]
    [InlineData("-psn_0_12345")]
    [InlineData("/home/user/Downloads/file.txt")]
    [InlineData("https://chat.example.com:5443")]
    [InlineData("")]
    public void Other_arguments_are_no_link(string argument)
    {
        Assert.False(InviteLink.IsLinkText(argument));
        Assert.Null(InviteLinkRouter.LinkIn([argument]));
    }

    [Fact]
    public void The_link_is_found_among_the_arguments()
    {
        Assert.Equal(Text, InviteLinkRouter.LinkIn(["-psn_0_12345", " " + Text + " ", "inferno:other"]));
        Assert.Null(InviteLinkRouter.LinkIn(null));
        Assert.Null(InviteLinkRouter.LinkIn([]));
    }

    [Theory]
    [InlineData(null, InviteLinkAction.Apply)]
    [InlineData("https://chat.example.com:5443", InviteLinkAction.AlreadySignedIn)]
    [InlineData("https://CHAT.example.com:5443/", InviteLinkAction.AlreadySignedIn)]
    [InlineData("https://chat.example.com", InviteLinkAction.SignOutFirst)]
    [InlineData("https://other.example.com:5443", InviteLinkAction.SignOutFirst)]
    public void Signed_out_applies_signed_in_compares_the_server(string? signedIn, InviteLinkAction expected)
    {
        var route = InviteLinkRoute.For(Text, signedIn is null ? null : new Uri(signedIn));

        Assert.Equal(expected, route.Action);
        Assert.Equal(Invitation, route.Link);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("https://chat.example.com:5443")]
    public void Anything_else_is_no_invitation_wherever_it_arrives(string? signedIn)
    {
        var route = InviteLinkRoute.For("inferno:J:nonsense", signedIn is null ? null : new Uri(signedIn));

        Assert.Equal(InviteLinkAction.NotAnInvitation, route.Action);
        Assert.Null(route.Link);
    }

    [Fact]
    public void An_international_host_is_the_same_server_in_both_spellings()
    {
        var invitation = InviteLink.For(new Uri("https://bücher.example:5443"), Invitation.KeyPin, "ABCD")!;

        Assert.Equal(
            InviteLinkAction.AlreadySignedIn,
            InviteLinkRoute.For(invitation.ToText(), new Uri("https://bücher.example:5443")).Action);
    }

    [Fact]
    public void A_link_waits_for_a_screen_and_goes_to_the_one_that_is_up()
    {
        var router = new InviteLinkRouter(action => action());
        var login = new Screen();
        var shell = new Screen();

        // Cold start: no screen yet.
        router.Receive(Text);
        Assert.Empty(login.Opened);

        router.Attach(login);
        Assert.Equal(new[] { Text }, login.Opened);

        // Signed in: the main window takes the next one.
        router.Detach(login);
        router.Attach(shell);
        router.Receive("inferno:other");
        Assert.Equal(new[] { "inferno:other" }, shell.Opened);
        Assert.Single(login.Opened);
    }

    [Fact]
    public void Between_two_screens_a_link_waits_for_the_next()
    {
        var router = new InviteLinkRouter(action => action());
        var shell = new Screen();
        var login = new Screen();
        router.Attach(shell);

        router.Detach(shell);
        router.Receive(Text);
        Assert.Empty(shell.Opened);

        // A screen that is no longer the current one does not take it away.
        router.Attach(login);
        router.Detach(shell);
        Assert.Equal(new[] { Text }, login.Opened);
    }

    [Fact]
    public void A_held_link_goes_to_the_next_screen_even_right_after_it_arrived()
    {
        var router = new InviteLinkRouter(action => action());
        var shell = new Screen();
        var login = new Screen();
        router.Attach(shell);
        router.Receive(Text);
        Assert.Equal(new[] { Text }, shell.Opened);

        // The main window signs out to follow it; the sign-in screen gets it.
        router.Detach(shell);
        router.Hold(Text);
        router.Attach(login);

        Assert.Equal(new[] { Text }, login.Opened);
        Assert.Single(shell.Opened);
    }

    [Fact]
    public void The_same_link_again_at_once_is_the_same_click()
    {
        var clock = new TestClock(DateTimeOffset.UnixEpoch);
        var router = new InviteLinkRouter(action => action(), clock);
        var screen = new Screen();
        router.Attach(screen);

        router.Receive(Text);
        router.Receive(Text.ToLowerInvariant() + "/");
        Assert.Single(screen.Opened);

        clock.Advance(InviteLinkRouter.RepeatWindow);
        router.Receive(Text);
        Assert.Equal(2, screen.Opened.Count);
    }

    [Fact]
    public void Links_are_opened_on_the_ui_thread_later()
    {
        var posted = new Queue<Action>();
        var router = new InviteLinkRouter(posted.Enqueue);
        var screen = new Screen();
        router.Attach(screen);

        router.Receive(Text);
        Assert.Empty(screen.Opened);

        while (posted.TryDequeue(out var action))
        {
            action();
        }

        Assert.Equal(new[] { Text }, screen.Opened);
    }

    [Fact]
    public void A_screen_that_fails_does_not_take_the_router_down()
    {
        var router = new InviteLinkRouter(action => action());
        router.Attach(new FailingScreen());

        router.Receive(Text);
    }

    private sealed class Screen : IInviteLinkScreen
    {
        public List<string> Opened { get; } = [];

        public Task OpenInviteLinkAsync(string text)
        {
            Opened.Add(text);
            return Task.CompletedTask;
        }
    }

    private sealed class FailingScreen : IInviteLinkScreen
    {
        public Task OpenInviteLinkAsync(string text) => throw new InvalidOperationException("No dialog owner is available.");
    }
}
