using Inferno.Shared.Validation;
using Xunit;

namespace Inferno.Tests;

public sealed class ChatTextTests
{
    [Fact]
    public void Normalize_UnifiesNewlinesAndTrims()
    {
        Assert.Equal("a\nb\nc", ChatText.Normalize("  a\r\nb\rc  "));
        Assert.Equal("a b", ChatText.NormalizeSingleLine(" a\n b "));
    }

    [Theory]
    [InlineData("hello", true)]
    [InlineData("multi\nline\ttext", true)]
    [InlineData("", false)]
    [InlineData("   ", false)]
    [InlineData("bad\u0000nul", false)]
    public void IsValidMessage_EnforcesPolicy(string value, bool expected)
    {
        Assert.Equal(expected, ChatText.IsValidMessage(value));
    }

    [Fact]
    public void IsValidMessage_EnforcesLength()
    {
        Assert.True(ChatText.IsValidMessage(new string('a', 2000)));
        Assert.False(ChatText.IsValidMessage(new string('a', 2001)));
    }

    [Fact]
    public void DisplayName_Validation()
    {
        Assert.True(ChatText.IsValidDisplayName("Thor"));
        Assert.False(ChatText.IsValidDisplayName("T"));
        Assert.False(ChatText.IsValidDisplayName("a\u0000b"));
        Assert.False(ChatText.IsValidDisplayName(new string('a', 33)));
    }

    [Fact]
    public void Names_lose_direction_overrides_but_keep_right_to_left_text()
    {
        Assert.Equal("Evil gpj.exe", Inferno.Shared.Validation.ChatText.NormalizeSingleLine("Evil \u202Egpj.exe"));
        Assert.Equal("Rechnung", Inferno.Shared.Validation.ChatText.NormalizeSingleLine("\u2066Rechnung\u2069"));
        Assert.Equal("שלום", Inferno.Shared.Validation.ChatText.NormalizeSingleLine("שלום"));
    }

    [Fact]
    public void File_names_lose_direction_overrides_and_marks()
    {
        Assert.Equal("Rechnungfdp.exe", Inferno.Shared.Validation.ChatText.WithoutDirectionalFormatting("Rechnung\u202Efdp.exe"));
        Assert.Equal("a.txt", Inferno.Shared.Validation.ChatText.WithoutDirectionalFormatting("a\u200F.txt"));
        Assert.Equal("plain.pdf", Inferno.Shared.Validation.ChatText.WithoutDirectionalFormatting("plain.pdf"));
        Assert.Equal("Rechnungfdp.exe", Inferno.Client.Services.AttachmentDownloadService.SanitizeFileName("Rechnung\u202Efdp.exe"));
    }

    [Theory]
    [InlineData("a\u000Bb\u0085c\u0000", "abc")]
    [InlineData("bin \u001B[31mrot\u001B[0m", "bin [31mrot[0m")]
    [InlineData("  zwei\r\nZeilen\tund  mehr ", "zwei Zeilen und mehr")]
    [InlineData("Rechnung\u202Efdp.exe", "Rechnungfdp.exe")]
    public void A_single_line_keeps_no_control_characters(string raw, string expected)
    {
        // Status texts, room topics and moderation reasons go to every
        // client and into the log exactly as normalized here.
        Assert.Equal(expected, ChatText.NormalizeSingleLine(raw));
    }
}
