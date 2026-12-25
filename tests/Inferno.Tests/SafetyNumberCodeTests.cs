using Inferno.Client.Controls;
using Inferno.Client.Services;
using Xunit;

namespace Inferno.Tests;

public sealed class SafetyNumberCodeTests
{
    private static readonly Guid Anna = Guid.Parse("11111111-2222-3333-4444-555555555555");
    private static readonly Guid Bert = Guid.Parse("99999999-8888-7777-6666-555555555555");
    private const string Number = "12345 67890 13579 24680 11223 34455  /  98765 43210 97531 86420 99887 76655";

    [Fact]
    public void Both_sides_encode_the_same_code()
    {
        var annas = SafetyNumberCode.Encode(Anna, Bert, Number);
        var berts = SafetyNumberCode.Encode(Bert, Anna, Number);

        Assert.NotNull(annas);
        Assert.StartsWith(SafetyNumberCode.Prefix, annas, StringComparison.Ordinal);
        Assert.EndsWith(":123456789013579246801122334455987654321097531864209988776655", annas, StringComparison.Ordinal);
        Assert.Equal(annas, berts);
    }

    [Fact]
    public void The_code_uses_only_the_qr_alphanumeric_characters()
    {
        const string alphanumeric = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ $%*+-./:";
        var code = SafetyNumberCode.Encode(Anna, Bert, Number)!;

        Assert.All(code, character => Assert.Contains(character, alphanumeric));
    }

    [Fact]
    public void A_scanned_code_is_compared_with_the_own_number()
    {
        var code = SafetyNumberCode.Encode(Bert, Anna, Number);

        Assert.Equal(SafetyNumberMatch.Match, SafetyNumberCode.Compare(code, Anna, Bert, Number));
        Assert.Equal(SafetyNumberMatch.Match, SafetyNumberCode.Compare(code!.ToLowerInvariant(), Anna, Bert, Number));

        // One identity differs on the other side: a server in between.
        var forged = SafetyNumberCode.Encode(Bert, Anna, Number.Replace("34455", "34456", StringComparison.Ordinal));
        Assert.Equal(SafetyNumberMatch.Mismatch, SafetyNumberCode.Compare(forged, Anna, Bert, Number));

        var other = SafetyNumberCode.Encode(Bert, Guid.Parse("22222222-2222-3333-4444-555555555555"), Number);
        Assert.Equal(SafetyNumberMatch.OtherConversation, SafetyNumberCode.Compare(other, Anna, Bert, Number));
    }

    [Fact]
    public void The_parts_name_their_account_in_reading_order()
    {
        var parts = SafetyNumberCode.Parts(Bert, Anna, Number);

        Assert.Equal([(Anna, "123456789013579246801122334455"), (Bert, "987654321097531864209988776655")], parts);
        Assert.Empty(SafetyNumberCode.Parts(Anna, Anna, Number));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("12345 67890 13579 24680 11223 34455")]
    [InlineData("INFERNO:S:ABCDEFGH:12345678901357924680112233445598765432109753186420998877665")]
    [InlineData("INFERNO:S:ABCDEFGH:12345678901357924680112233445598765432109753186420998877665X")]
    [InlineData("INFERNO:S:ABCDEFG1:123456789013579246801122334455987654321097531864209988776655")]
    [InlineData("INFERNO-SAFETY:3:ABCDEFGH:123456789013579246801122334455987654321097531864209988776655")]
    public void Anything_else_is_not_a_safety_number_code(string? scanned)
    {
        Assert.False(SafetyNumberCode.TryParse(scanned, out _));
        Assert.Equal(SafetyNumberMatch.Invalid, SafetyNumberCode.Compare(scanned, Anna, Bert, Number));
    }

    [Fact]
    public void A_number_that_is_not_a_whisper_number_has_no_code()
    {
        Assert.Null(SafetyNumberCode.Encode(Anna, Bert, "12345 67890"));
        Assert.Null(SafetyNumberCode.Encode(Anna, Anna, Number));
    }

    [Fact]
    public void The_qr_code_is_small_enough_to_scan_from_a_screen()
    {
        var modules = QrCodeView.Encode(SafetyNumberCode.Encode(Anna, Bert, Number));

        Assert.NotNull(modules);
        Assert.Equal(modules.GetLength(0), modules.GetLength(1));
        // Version 4 at most (33 modules) plus the quiet zone of four on each side.
        Assert.InRange(modules.GetLength(0), 21 + 8, 33 + 8);
        Assert.Null(QrCodeView.Encode(string.Empty));
    }

    [Fact]
    public void A_fingerprint_is_shown_in_two_lines_of_three_groups()
    {
        var row = new SafetyNumberRow("Bert", SafetyNumberCode.Group("608819920098816494824740204602"));

        Assert.Equal("60881 99200 98816\n49482 47402 04602", row.Lines);
    }
}
