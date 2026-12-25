using Inferno.Client.Localization;
using Xunit;

namespace Inferno.Tests;

/// <summary>Shortcut names as a Mac shows them (the app takes ⌘ there instead of Ctrl).</summary>
public sealed class ShortcutNameTests
{
    [Theory]
    [InlineData("Strg+K", "⌘K")]
    [InlineData("Ctrl+Shift+M", "⌘⇧M")]
    [InlineData("Strg+Alt+↑  ·  Vorheriger Raum", "⌘⌥↑  ·  Vorheriger Raum")]
    [InlineData("Shift+Enter", "Shift+Enter")]
    [InlineData("Alt+Tab wechselt das Fenster", "Alt+Tab wechselt das Fenster")]
    public void A_mac_names_the_command_key_and_its_companions(string text, string expected) =>
        Assert.Equal(expected, AppLocalization.ForPlatform(text, mac: true));

    [Theory]
    [InlineData("Strg+K")]
    [InlineData("Ctrl+Shift+M")]
    public void Elsewhere_the_names_stay(string text) =>
        Assert.Equal(text, AppLocalization.ForPlatform(text, mac: false));
}
