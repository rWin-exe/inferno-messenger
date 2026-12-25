using Avalonia.Media.Imaging;
using SkiaSharp;

namespace Inferno.Client.Services;

/// <summary>
/// Decodes images that other people sent (attachment previews, screen-share
/// frames) without trusting their headers. A few hundred bytes of PNG or
/// JPEG can claim 30000×30000 pixels; decoded as is, that froze the UI and
/// allocated close to a gigabyte, enough to kill a phone app.
/// </summary>
/// <remarks>
/// The size is read from the header first and the decode is planned before
/// any pixel is allocated (<see cref="Plan"/>): the displayed bitmap is at
/// most <see cref="DefaultMaxWidth"/> wide and <see cref="MaxDisplayPixels"/>
/// large, whatever the aspect ratio, and what the codec allocates on the way
/// stays within <see cref="MaxDecodedPixels"/>. JPEG is decoded straight at a
/// reduced scale (the codec supports it); every other format is decoded at
/// full size first and is therefore refused above that limit.
/// </remarks>
public static class SafeImageDecoder
{
    /// <summary>Most pixels the codec may allocate while decoding (about 160 MB as BGRA).</summary>
    public const long MaxDecodedPixels = 40_000_000;

    /// <summary>Most pixels of a bitmap kept for display (4096², 64 MB as BGRA).</summary>
    public const long MaxDisplayPixels = 4096L * 4096;

    /// <summary>No real image is larger than this on any side.</summary>
    public const int MaxDimension = 30_000;

    /// <summary>Widest bitmap kept in memory for display.</summary>
    public const int DefaultMaxWidth = 4096;

    public static Bitmap? TryDecode(byte[] data, int maxWidth = DefaultMaxWidth)
    {
        if (Plan(data, maxWidth) is not { } plan)
        {
            return null;
        }

        try
        {
            using var stream = new MemoryStream(data, writable: false);
            return plan.TargetWidth >= plan.Header.Width
                ? new Bitmap(stream)
                : Bitmap.DecodeToWidth(stream, plan.TargetWidth, BitmapInterpolationMode.HighQuality);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return null;
        }
    }

    /// <summary>
    /// How the image would be decoded, or null when it is not an image or
    /// decoding it would exceed the limits.
    /// </summary>
    internal static DecodePlan? Plan(byte[] data, int maxWidth = DefaultMaxWidth)
    {
        if (data.Length == 0)
        {
            return null;
        }

        try
        {
            using var stream = new SKMemoryStream(data);
            using var codec = SKCodec.Create(stream);
            if (codec is null)
            {
                return null;
            }

            var header = new ImageHeader(codec.EncodedFormat, codec.Info.Width, codec.Info.Height);
            if (!IsAcceptable(header))
            {
                return null;
            }

            var targetWidth = TargetWidth(header, maxWidth);
            var targetHeight = (long)Math.Max(1, Math.Round((double)header.Height * targetWidth / header.Width));

            // What the codec allocates before the final resize: JPEG decodes
            // at the next supported scale at or above the target, everything
            // else at full size.
            long decodedPixels;
            if (targetWidth >= header.Width)
            {
                decodedPixels = (long)header.Width * header.Height;
            }
            else if (header.Format == SKEncodedImageFormat.Jpeg)
            {
                var scaled = codec.GetScaledDimensions((float)targetWidth / header.Width);
                decodedPixels = (long)scaled.Width * scaled.Height;
            }
            else
            {
                decodedPixels = (long)header.Width * header.Height;
            }

            return decodedPixels <= MaxDecodedPixels && (long)targetWidth * targetHeight <= MaxDisplayPixels
                ? new DecodePlan(header, targetWidth, (int)targetHeight, decodedPixels)
                : null;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return null;
        }
    }

    /// <summary>Format and size from the image header, or null when it is not an image.</summary>
    internal static ImageHeader? Probe(byte[] data)
    {
        if (data.Length == 0)
        {
            return null;
        }

        try
        {
            using var stream = new SKMemoryStream(data);
            using var codec = SKCodec.Create(stream);
            return codec is null
                ? null
                : new ImageHeader(codec.EncodedFormat, codec.Info.Width, codec.Info.Height);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return null;
        }
    }

    internal static bool IsAcceptable(ImageHeader header) =>
        header.Width is > 0 and <= MaxDimension &&
        header.Height is > 0 and <= MaxDimension &&
        // JPEG decodes at a reduced scale before it is resized; every other
        // format is decoded at full size first.
        (header.Format == SKEncodedImageFormat.Jpeg ||
         (long)header.Width * header.Height <= MaxDecodedPixels);

    /// <summary>
    /// The displayed width: at most <paramref name="maxWidth"/>, and small
    /// enough that the bitmap stays within <see cref="MaxDisplayPixels"/>
    /// whatever its height. Scaling by the width alone let a narrow, very
    /// tall image through at full height.
    /// </summary>
    internal static int TargetWidth(ImageHeader header, int maxWidth)
    {
        var width = Math.Min(header.Width, Math.Clamp(maxWidth, 1, DefaultMaxWidth * 2));
        var height = (double)header.Height * width / header.Width;
        var pixels = width * height;
        if (pixels > MaxDisplayPixels)
        {
            width = (int)Math.Floor(width * Math.Sqrt(MaxDisplayPixels / pixels));
        }

        return Math.Max(1, width);
    }

    internal readonly record struct ImageHeader(SKEncodedImageFormat Format, int Width, int Height);

    internal readonly record struct DecodePlan(ImageHeader Header, int TargetWidth, int TargetHeight, long DecodedPixels);
}
