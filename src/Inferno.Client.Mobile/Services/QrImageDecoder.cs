using ZXing;
using ZXing.Common;

namespace Inferno.Client.Mobile.Services;

/// <summary>
/// Reads the text of a QR code out of a photo. The pixels come from the
/// platform (one <c>0xAARRGGBB</c> value each, row by row); everything
/// after that is the same on every platform and can be tested without a
/// camera.
/// </summary>
public static class QrImageDecoder
{
    /// <summary>Smallest side at which a photo is still tried again at half the size.</summary>
    private const int SmallestSide = 240;

    public static string? Decode(ReadOnlySpan<int> argb, int width, int height)
    {
        if (width <= 0 || height <= 0 || argb.Length < (long)width * height)
        {
            return null;
        }

        var luminance = new byte[width * height];
        for (var index = 0; index < luminance.Length; index++)
        {
            var pixel = argb[index];
            var red = (pixel >> 16) & 0xFF;
            var green = (pixel >> 8) & 0xFF;
            var blue = pixel & 0xFF;
            luminance[index] = (byte)((red * 77 + green * 150 + blue * 29) >> 8);
        }

        // A photo of a screen shows the pixel grid of that screen; at half
        // and quarter size it is gone, and the code is often read only then.
        while (true)
        {
            if (DecodeAnyWay(luminance, width, height) is { } text)
            {
                return text;
            }

            if (Math.Min(width, height) / 2 < SmallestSide)
            {
                return null;
            }

            luminance = Halve(luminance, width, height);
            width /= 2;
            height /= 2;
        }
    }

    /// <summary>
    /// ZXing's search for the three corner patterns and the alignment
    /// pattern misses about one code in twenty even in a perfect image
    /// (measured with 600 random pairing codes: 30 not found, all of them
    /// valid). Turned by a quarter or softened, the search runs over other
    /// lines and mostly succeeds; a cropped code is read directly.
    /// </summary>
    private static string? DecodeAnyWay(byte[] luminance, int width, int height) =>
        DecodeLuminance(luminance, width, height) ??
        DecodeLuminance(Rotate(luminance, width, height), height, width) ??
        DecodeLuminance(Soften(luminance, width, height), width, height) ??
        DecodeLuminance(luminance, width, height, pure: true);

    private static string? DecodeLuminance(byte[] luminance, int width, int height, bool pure = false)
    {
        var reader = new BarcodeReaderGeneric
        {
            AutoRotate = false,
            Options = new DecodingOptions
            {
                PossibleFormats = [BarcodeFormat.QR_CODE],
                TryHarder = true,
                TryInverted = true,
                PureBarcode = pure
            }
        };
        try
        {
            var result = reader.Decode(new RGBLuminanceSource(luminance, width, height, RGBLuminanceSource.BitmapFormat.Gray8));
            return string.IsNullOrEmpty(result?.Text) ? null : result.Text;
        }
        catch (ReaderException)
        {
            return null;
        }
    }

    /// <summary>A quarter turn clockwise; the result is <paramref name="height"/> wide.</summary>
    private static byte[] Rotate(byte[] source, int width, int height)
    {
        var target = new byte[source.Length];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                target[x * height + (height - 1 - y)] = source[y * width + x];
            }
        }

        return target;
    }

    /// <summary>The mean of each pixel and its eight neighbours.</summary>
    private static byte[] Soften(byte[] source, int width, int height)
    {
        var target = new byte[source.Length];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var sum = 0;
                var count = 0;
                for (var dy = Math.Max(0, y - 1); dy <= Math.Min(height - 1, y + 1); dy++)
                {
                    for (var dx = Math.Max(0, x - 1); dx <= Math.Min(width - 1, x + 1); dx++)
                    {
                        sum += source[dy * width + dx];
                        count++;
                    }
                }

                target[y * width + x] = (byte)(sum / count);
            }
        }

        return target;
    }

    private static byte[] Halve(byte[] source, int width, int height)
    {
        var halfWidth = width / 2;
        var halfHeight = height / 2;
        var target = new byte[halfWidth * halfHeight];
        for (var y = 0; y < halfHeight; y++)
        {
            var upper = 2 * y * width;
            var lower = upper + width;
            for (var x = 0; x < halfWidth; x++)
            {
                target[y * halfWidth + x] = (byte)((source[upper + 2 * x] + source[upper + 2 * x + 1] +
                                                    source[lower + 2 * x] + source[lower + 2 * x + 1]) >> 2);
            }
        }

        return target;
    }
}
