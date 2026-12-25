using System.Diagnostics;
using Inferno.Client.Services;
using Xunit;

namespace Inferno.Tests;

/// <summary>
/// What a message turns into on its way to the system's notifications. The
/// text of a message is written by another member, so it must only ever be
/// a whole argument or an environment variable, never part of a script or a
/// command line that PowerShell, AppleScript or a shell reads.
/// </summary>
public sealed class DesktopNotificationServiceTests
{
    // Each line would do something if a shell, PowerShell or AppleScript read it as code.
    private const string HostileTitle = "Mallory\"; Remove-Item -Recurse ~ #";
    private const string HostileBody = "$(touch /tmp/pwned) `whoami` '; do shell script \"id\" -- <b>bold</b> & more";

    [Fact]
    public void Notify_send_gets_the_text_as_its_last_arguments_after_the_end_of_options()
    {
        var plain = DesktopNotificationService.LinuxNotification("/usr/bin/notify-send", "/icons/inferno.png", HostileTitle, HostileBody, actionLabel: null);

        Assert.False(plain.UseShellExecute);
        var arguments = plain.ArgumentList.ToArray();
        Assert.Equal("--", arguments[^3]);
        Assert.Equal(HostileTitle, arguments[^2]);
        Assert.Equal(DesktopNotificationService.EscapeMarkup(HostileBody), arguments[^1]);
        Assert.DoesNotContain("<b>", arguments[^1], StringComparison.Ordinal);
        Assert.Contains("--icon=/icons/inferno.png", arguments);
        Assert.DoesNotContain("--wait", arguments);

        var withAction = DesktopNotificationService.LinuxNotification("/usr/bin/notify-send", null, HostileTitle, HostileBody, "Öffnen");
        var actionArguments = withAction.ArgumentList.ToArray();
        Assert.Contains("--action=default=Öffnen", actionArguments);
        Assert.Contains("--wait", actionArguments);
        Assert.Equal(HostileTitle, actionArguments[^2]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PowerShell_runs_a_fixed_script_and_takes_the_text_from_the_environment(bool withClick)
    {
        var signalPath = withClick ? "/tmp/inferno-notify-click-1" : null;
        var startInfo = DesktopNotificationService.WindowsBalloon("powershell.exe", HostileTitle, HostileBody, signalPath);

        Assert.False(startInfo.UseShellExecute);
        var arguments = startInfo.ArgumentList.ToArray();
        var script = arguments[Array.IndexOf(arguments, "-Command") + 1];
        AssertTextNotIn(script, startInfo);
        Assert.Equal(HostileTitle, startInfo.Environment["INFERNO_NOTIFY_TITLE"]);
        Assert.Equal(HostileBody, startInfo.Environment["INFERNO_NOTIFY_BODY"]);
        Assert.Equal(withClick, script.Contains("add_BalloonTipClicked", StringComparison.Ordinal));
        Assert.Equal(withClick, startInfo.Environment.ContainsKey("INFERNO_NOTIFY_SIGNAL"));
    }

    [Fact]
    public void AppleScript_is_fixed_and_takes_the_text_from_the_environment()
    {
        var startInfo = DesktopNotificationService.MacOsScript("/usr/bin/osascript", HostileTitle, HostileBody);

        Assert.False(startInfo.UseShellExecute);
        var arguments = startInfo.ArgumentList.ToArray();
        Assert.Equal("-e", arguments[0]);
        AssertTextNotIn(arguments[1], startInfo);
        Assert.Equal(HostileTitle, startInfo.Environment["INFERNO_NOTIFY_TITLE"]);
        Assert.Equal(HostileBody, startInfo.Environment["INFERNO_NOTIFY_BODY"]);
    }

    [Fact]
    public void Terminal_notifier_gets_the_text_as_whole_values_and_its_shell_line_only_the_quoted_path()
    {
        const string signalPath = "/var/folders/x y/T/inferno-notify-click-'1";
        var startInfo = DesktopNotificationService.MacOsTerminalNotifier("/usr/local/bin/terminal-notifier", HostileTitle, HostileBody, signalPath);

        Assert.False(startInfo.UseShellExecute);
        var arguments = startInfo.ArgumentList.ToArray();
        Assert.Equal(HostileTitle, arguments[Array.IndexOf(arguments, "-title") + 1]);
        Assert.Equal(HostileBody, arguments[Array.IndexOf(arguments, "-message") + 1]);
        var shellLine = arguments[Array.IndexOf(arguments, "-execute") + 1];
        Assert.Equal("/usr/bin/touch '/var/folders/x y/T/inferno-notify-click-'\\''1'", shellLine);
        AssertTextNotIn(shellLine, startInfo);
    }

    [Theory]
    [InlineData("it's", "'it'\\''s'")]
    [InlineData("plain", "'plain'")]
    [InlineData("", "''")]
    public void A_shell_word_is_quoted_whole(string value, string expected) =>
        Assert.Equal(expected, DesktopNotificationService.ShellQuote(value));

    [Fact]
    public void Markup_is_shown_as_text()
    {
        Assert.Equal("a &lt;b&gt; &amp;amp; c", DesktopNotificationService.EscapeMarkup("a <b> &amp; c"));
    }

    [Fact]
    public void Text_becomes_one_line_and_a_cut_ends_in_an_ellipsis()
    {
        Assert.Equal("Hallo Welt", DesktopNotificationService.Normalize("  Hallo\r\n\tWelt  ", 20));
        Assert.Equal(string.Empty, DesktopNotificationService.Normalize(" \n\t ", 20));

        // Exactly as long as allowed: nothing is cut.
        Assert.Equal("0123456789", DesktopNotificationService.Normalize("0123456789", 10));

        // Longer: cut, and the cut is visible.
        var cut = DesktopNotificationService.Normalize("0123456789ABC", 10);
        Assert.Equal("012345678…", cut);
        Assert.Equal(10, cut.Length);

        // A cut right after a word does not leave a space before the ellipsis.
        Assert.Equal("Hallo…", DesktopNotificationService.Normalize("Hallo Welt, wie geht es dir?", 7));

        // White space at the end alone is no cut.
        Assert.Equal("0123456789", DesktopNotificationService.Normalize("0123456789   ", 10));
    }

    private static void AssertTextNotIn(string code, ProcessStartInfo startInfo)
    {
        Assert.DoesNotContain("Remove-Item", code, StringComparison.Ordinal);
        Assert.DoesNotContain("touch /tmp/pwned", code, StringComparison.Ordinal);
        Assert.DoesNotContain("whoami", code, StringComparison.Ordinal);
        Assert.True(startInfo.ArgumentList.Count > 0);
    }
}
