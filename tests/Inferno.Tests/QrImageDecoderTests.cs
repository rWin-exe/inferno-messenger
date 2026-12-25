using Inferno.Client.Controls;
using Inferno.Client.Mobile.Services;
using Inferno.Client.Services;
using Inferno.Shared.Crypto;
using Xunit;

namespace Inferno.Tests;

/// <summary>
/// The codes the app shows (a waiting device's, a whisper's safety
/// number), drawn as the client draws them and read back as the scanner
/// reads a photo of them.
/// </summary>
public sealed class QrImageDecoderTests
{
    private const int White = unchecked((int)0xFFFFFFFF);
    private const int Black = unchecked((int)0xFF000000);

    // Fixed keys and secret: the same code in every run.
    private static readonly string Text = DevicePairingCrypto.QrText(
        Guid.Parse("0f4a1c7e-2b5d-4e8a-9c3f-6d7b8a9e0f11"),
        Guid.Parse("7a6b5c4d-3e2f-4a1b-8c9d-0e1f2a3b4c5d"),
        "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEqxQhnYkY3Qn0gR3l8c9pQ1n0dz4a7B0Xf4cYb0w8yZ0vJ9m0Qe3s5T2b1n4P8w7h6Q2d9xF3c1a0Z5y7u6i5o4p3==",
        "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEz9Y8x7W6v5U4t3S2r1Q0p9O8n7M6l5K4j3I2h1G0f9E8d7C6b5A4z3y2x1w0v9u8t7s6r5q4p3o2n1m0l9k8j7i6h5==",
        "kem-key",
        Enumerable.Range(1, 16).Select(value => (byte)value).ToArray());

    [Fact]
    public void Codes_are_read_even_where_the_corner_search_alone_misses_them()
    {
        // Two hundred different codes, drawn perfectly: ZXing's search alone
        // misses about one in twenty of these.
        var random = new Random(2026);
        var missed = 0;
        for (var attempt = 0; attempt < 200; attempt++)
        {
            var bytes = new byte[64];
            random.NextBytes(bytes);
            var text = DevicePairingCrypto.QrText(
                new Guid(bytes.AsSpan(0, 16)), new Guid(bytes.AsSpan(16, 16)), "a", "b", "c", bytes.AsSpan(32, 16));
            var (pixels, side) = Draw(text, scale: 4);
            if (QrImageDecoder.Decode(pixels, side, side) != text)
            {
                missed++;
            }
        }

        Assert.Equal(0, missed);
    }

    [Fact]
    public void The_code_is_read_as_it_is_drawn()
    {
        var (pixels, side) = Draw(Text, scale: 4);
        Assert.Equal(Text, QrImageDecoder.Decode(pixels, side, side));
        Assert.NotNull(DevicePairingCrypto.ParseQr(QrImageDecoder.Decode(pixels, side, side)));
    }

    [Fact]
    public void The_code_is_read_out_of_a_large_photo_of_a_screen()
    {
        // Somewhere in a photo, on a grey desk, turned on its side, with
        // the lines of the screen it is shown on and some noise.
        const int width = 1900;
        const int height = 1400;
        var (code, side) = Draw(Text, scale: 11);
        var photo = new int[width * height];
        var random = new Random(4711);
        Array.Fill(photo, Grey(120));
        for (var y = 0; y < side; y++)
        {
            for (var x = 0; x < side; x++)
            {
                // Turned by a quarter.
                var dark = code[(side - 1 - x) * side + y] == Black;
                var value = (dark ? 30 : 225) + random.Next(-18, 19) - (y % 3 == 0 ? 22 : 0);
                photo[(y + 310) * width + x + 520] = Grey(Math.Clamp(value, 0, 255));
            }
        }

        Assert.Equal(Text, QrImageDecoder.Decode(photo, width, height));
    }

    [Fact]
    public void A_scanned_safety_number_verifies_the_whisper_it_belongs_to()
    {
        var anna = Guid.Parse("11111111-2222-3333-4444-555555555555");
        var bert = Guid.Parse("99999999-8888-7777-6666-555555555555");
        var number = E2eeService.SafetyNumberOf(
            anna, AccountIdentityCrypto.Generate().PublicKey, bert, AccountIdentityCrypto.Generate().PublicKey);
        // The code on Bert's screen, as Anna's phone reads it.
        var code = SafetyNumberCode.Encode(bert, anna, number)!;
        var (pixels, side) = Draw(code, scale: 4);
        var read = QrImageDecoder.Decode(pixels, side, side);

        Assert.Equal(code, read);
        Assert.Equal(SafetyNumberCheck.Verified, E2eeService.JudgeScannedCode(read, anna, bert, number, changePending: false));
    }

    [Fact]
    public void A_photo_without_a_code_yields_nothing()
    {
        var random = new Random(7);
        var pixels = new int[640 * 480];
        for (var index = 0; index < pixels.Length; index++)
        {
            pixels[index] = Grey(random.Next(256));
        }

        Assert.Null(QrImageDecoder.Decode(pixels, 640, 480));
        Assert.Null(QrImageDecoder.Decode(pixels, 0, 480));
        Assert.Null(QrImageDecoder.Decode(pixels, 4000, 4000));
    }

    private static (int[] Pixels, int Side) Draw(string text, int scale)
    {
        var modules = QrCodeView.Encode(text)!;
        var count = modules.GetLength(0);
        var side = count * scale;
        var pixels = new int[side * side];
        for (var y = 0; y < side; y++)
        {
            for (var x = 0; x < side; x++)
            {
                pixels[y * side + x] = modules[y / scale, x / scale] ? Black : White;
            }
        }

        return (pixels, side);
    }

    private static int Grey(int value) => unchecked((int)0xFF000000) | (value << 16) | (value << 8) | value;
}
