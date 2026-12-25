using System.Buffers.Binary;
using Inferno.Client.Services;
using SkiaSharp;
using Xunit;

namespace Inferno.Tests;

public sealed class SafeImageDecoderTests
{
    [Fact]
    public void A_tiny_png_claiming_a_huge_size_is_refused_before_decoding()
    {
        var bomb = PngHeader(30_000, 30_000);

        var header = SafeImageDecoder.Probe(bomb);

        Assert.NotNull(header);
        Assert.Equal((30_000, 30_000), (header.Value.Width, header.Value.Height));
        Assert.False(SafeImageDecoder.IsAcceptable(header.Value));
        Assert.Null(SafeImageDecoder.TryDecode(bomb));
    }

    [Fact]
    public void Ordinary_photo_sizes_are_accepted()
    {
        Assert.True(SafeImageDecoder.IsAcceptable(new(SKEncodedImageFormat.Png, 4000, 3000)));
        // JPEG decodes at a reduced scale, so even very large photos are fine.
        Assert.True(SafeImageDecoder.IsAcceptable(new(SKEncodedImageFormat.Jpeg, 12_000, 9_000)));
        Assert.False(SafeImageDecoder.IsAcceptable(new(SKEncodedImageFormat.Png, 12_000, 9_000)));
        Assert.False(SafeImageDecoder.IsAcceptable(new(SKEncodedImageFormat.Jpeg, 40_000, 100)));
        Assert.False(SafeImageDecoder.IsAcceptable(new(SKEncodedImageFormat.Png, 0, 10)));
    }

    [Fact]
    public void A_narrow_very_tall_jpeg_is_decoded_within_the_display_budget()
    {
        // 3840×30000 passed the JPEG exemption and, being at most 4096 wide,
        // was decoded at full size: about 460 MB per frame.
        var tall = Jpeg(3840, 30_000);

        var plan = SafeImageDecoder.Plan(tall);

        Assert.NotNull(plan);
        Assert.True((long)plan.Value.TargetWidth * plan.Value.TargetHeight <= SafeImageDecoder.MaxDisplayPixels);
        Assert.True(plan.Value.DecodedPixels <= SafeImageDecoder.MaxDecodedPixels);
        Assert.True(plan.Value.TargetWidth < 3840);
    }

    [Fact]
    public void Ordinary_pictures_keep_their_size_or_the_width_limit()
    {
        Assert.Equal(1920, SafeImageDecoder.TargetWidth(new(SKEncodedImageFormat.Jpeg, 1920, 1080), SafeImageDecoder.DefaultMaxWidth));
        Assert.Equal(4096, SafeImageDecoder.TargetWidth(new(SKEncodedImageFormat.Jpeg, 6000, 4000), SafeImageDecoder.DefaultMaxWidth));
        Assert.Equal(3840, SafeImageDecoder.TargetWidth(new(SKEncodedImageFormat.Jpeg, 7680, 4320), 3840));

        // Very tall images are narrowed until the area fits.
        var narrowed = SafeImageDecoder.TargetWidth(new(SKEncodedImageFormat.Png, 2000, 29_000), SafeImageDecoder.DefaultMaxWidth);
        Assert.True((long)narrowed * 29_000 / 2000 * narrowed <= SafeImageDecoder.MaxDisplayPixels);
    }

    [Fact]
    public void A_real_screen_share_frame_decodes()
    {
        var frame = Jpeg(1280, 720);

        var plan = SafeImageDecoder.Plan(frame, 3840);

        Assert.NotNull(plan);
        Assert.Equal(1280, plan.Value.TargetWidth);
        Assert.Equal(720, plan.Value.TargetHeight);
    }

    private static byte[] Jpeg(int width, int height)
    {
        using var bitmap = new SKBitmap(width, height, SKColorType.Gray8, SKAlphaType.Opaque);
        bitmap.Erase(SKColors.Gray);
        using var image = SKImage.FromBitmap(bitmap);
        using var encoded = image.Encode(SKEncodedImageFormat.Jpeg, 50);
        return encoded.ToArray();
    }

    [Theory]
    [InlineData(new byte[0])]
    [InlineData(new byte[] { 1, 2, 3, 4 })]
    public void Non_images_are_not_decoded(byte[] data)
    {
        Assert.Null(SafeImageDecoder.Probe(data));
        Assert.Null(SafeImageDecoder.TryDecode(data));
    }

    /// <summary>
    /// A valid PNG of a few dozen bytes whose header claims the given size:
    /// what a decompression bomb looks like to a decoder.
    /// </summary>
    private static byte[] PngHeader(int width, int height)
    {
        var ihdr = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr, width);
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(4), height);
        ihdr[8] = 8; // bit depth
        ihdr[9] = 6; // RGBA

        using var compressed = new MemoryStream();
        using (var zlib = new System.IO.Compression.ZLibStream(compressed, System.IO.Compression.CompressionLevel.Optimal))
        {
            zlib.Write(new byte[64]);
        }

        using var output = new MemoryStream();
        output.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        WriteChunk(output, "IHDR"u8, ihdr);
        WriteChunk(output, "IDAT"u8, compressed.ToArray());
        WriteChunk(output, "IEND"u8, []);
        return output.ToArray();
    }

    private static void WriteChunk(Stream output, ReadOnlySpan<byte> type, byte[] data)
    {
        var length = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(length, data.Length);
        output.Write(length);
        var typeAndData = new byte[4 + data.Length];
        type.CopyTo(typeAndData);
        data.CopyTo(typeAndData, 4);
        output.Write(typeAndData);
        var crc = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(crc, Crc32(typeAndData));
        output.Write(crc);
    }

    private static uint Crc32(ReadOnlySpan<byte> data)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var value in data)
        {
            crc ^= value;
            for (var bit = 0; bit < 8; bit++)
            {
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
            }
        }

        return ~crc;
    }
}
