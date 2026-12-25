using CommunityToolkit.Mvvm.Input;
using Inferno.Client.Models;
using Inferno.Client.Services;
using Inferno.Shared.Contracts;
using SkiaSharp;
using Xunit;

namespace Inferno.Tests;

/// <summary>
/// Pictures of image attachments in the history: loaded by the app itself,
/// once, kept in memory only, never on a metered connection.
/// </summary>
public sealed class ImageThumbnailTests
{
    [Fact]
    public void Nothing_is_loaded_on_a_metered_connection()
    {
        var connection = new Connection { IsMetered = true };
        var thumbnails = new ImageThumbnailService(connection);
        Assert.False(thumbnails.MayLoad);

        connection.IsMetered = false;
        Assert.True(thumbnails.MayLoad);
        Assert.False(new UnmeteredConnection().IsMetered);
    }

    [Fact]
    public Task An_image_is_loaded_once_and_its_plaintext_wiped() =>
        HeadlessAvalonia.RunAsync(async () =>
        {
            var thumbnails = new ImageThumbnailService(new Connection());
            var id = Guid.NewGuid();
            var loads = 0;
            byte[]? plaintext = null;

            var first = await thumbnails.GetAsync(id, () =>
            {
                loads++;
                plaintext = Png(1600, 900);
                return Task.FromResult<byte[]?>(plaintext);
            });
            var second = await thumbnails.GetAsync(id, () =>
            {
                loads++;
                return Task.FromResult<byte[]?>(null);
            });

            Assert.NotNull(first);
            Assert.Same(first, second);
            Assert.Same(first, thumbnails.Cached(id));
            Assert.Equal(1, loads);
            // Decoded, the decrypted bytes are gone from memory.
            Assert.All(plaintext!, value => Assert.Equal(0, value));
        });

    [Fact]
    public Task What_is_not_an_image_shows_no_picture() =>
        HeadlessAvalonia.RunAsync(async () =>
        {
            var thumbnails = new ImageThumbnailService(new Connection());

            Assert.Null(await thumbnails.GetAsync(Guid.NewGuid(), () => Task.FromResult<byte[]?>([1, 2, 3, 4])));
            Assert.Null(await thumbnails.GetAsync(Guid.NewGuid(), () => Task.FromResult<byte[]?>(null)));
        });

    [Fact]
    public Task Only_the_newest_pictures_stay_in_memory() =>
        HeadlessAvalonia.RunAsync(async () =>
        {
            var thumbnails = new ImageThumbnailService(new Connection());
            var ids = Enumerable.Range(0, ImageThumbnailService.CacheSize + 1).Select(_ => Guid.NewGuid()).ToArray();
            foreach (var id in ids)
            {
                await thumbnails.GetAsync(id, () => Task.FromResult<byte[]?>(Png(40, 30)));
            }

            Assert.Null(thumbnails.Cached(ids[0]));
            Assert.NotNull(thumbnails.Cached(ids[^1]));
        });

    [Fact]
    public void Only_images_up_to_ten_megabytes_are_shown_as_pictures()
    {
        static AttachmentViewModel Attachment(string name, string type, long size) => new(
            new AttachmentDto(Guid.NewGuid(), name, type, size, string.Empty, DateTimeOffset.UtcNow),
            _ => Task.CompletedTask,
            _ => Task.CompletedTask);

        Assert.True(Attachment("Bild.png", "image/png", 2_000_000).CanHaveThumbnail);
        Assert.True(Attachment("Bild.jpg", "image/jpeg", ImageThumbnailService.MaxBytes).CanHaveThumbnail);
        Assert.False(Attachment("Bild.png", "image/png", ImageThumbnailService.MaxBytes + 1).CanHaveThumbnail);
        Assert.False(Attachment("Plan.pdf", "application/pdf", 20_000).CanHaveThumbnail);

        // Without a way to open it, an image is not loaded on its own either.
        var withoutPreview = new AttachmentViewModel(
            new AttachmentDto(Guid.NewGuid(), "Bild.png", "image/png", 1000, string.Empty, DateTimeOffset.UtcNow),
            _ => Task.CompletedTask);
        Assert.False(withoutPreview.CanHaveThumbnail);
    }

    [Fact]
    public Task The_eye_button_goes_once_the_picture_shows() =>
        HeadlessAvalonia.RunAsync(async () =>
        {
            var attachment = new AttachmentViewModel(
                new AttachmentDto(Guid.NewGuid(), "Bild.png", "image/png", 1000, string.Empty, DateTimeOffset.UtcNow),
                _ => Task.CompletedTask,
                _ => Task.CompletedTask);
            Assert.True(attachment.ShowsPreviewButton);
            Assert.False(attachment.HasThumbnail);

            var thumbnails = new ImageThumbnailService(new Connection());
            attachment.Thumbnail = await thumbnails.GetAsync(attachment.Id, () => Task.FromResult<byte[]?>(Png(40, 30)));

            Assert.True(attachment.HasThumbnail);
            Assert.False(attachment.ShowsPreviewButton);
        });

    private static byte[] Png(int width, int height)
    {
        using var bitmap = new SKBitmap(width, height, SKColorType.Rgba8888, SKAlphaType.Premul);
        bitmap.Erase(SKColors.Orange);
        using var image = SKImage.FromBitmap(bitmap);
        using var encoded = image.Encode(SKEncodedImageFormat.Png, 100);
        return encoded.ToArray();
    }

    private sealed class Connection : IConnectionCost
    {
        public bool IsMetered { get; set; }
    }
}
