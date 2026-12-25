using System.Windows.Input;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Inferno.Shared.Contracts;

namespace Inferno.Client.Models;

public sealed partial class AttachmentViewModel : ObservableObject
{
    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".gif", ".webp", ".bmp", ".ico"
    };

    /// <summary>
    /// Larger images are only offered for download: the preview holds the
    /// whole file in memory, and files may now be gigabytes.
    /// </summary>
    internal const long MaxPreviewBytes = 64L * 1024 * 1024;

    private readonly AttachmentDto _attachment;
    private readonly Func<AttachmentDto, Task>? _download;
    private readonly Func<AttachmentDto, Task>? _preview;

    public AttachmentViewModel(
        AttachmentDto attachment,
        Func<AttachmentDto, Task>? download = null,
        Func<AttachmentDto, Task>? preview = null)
    {
        _attachment = attachment;
        FileName = Inferno.Shared.Validation.ChatText.WithoutDirectionalFormatting(attachment.FileName);
        _download = download;
        _preview = preview;
        DownloadCommand = download is null
            ? null
            : new AsyncRelayCommand(DownloadAsync);
        PreviewCommand = preview is not null && IsImage && attachment.Size <= MaxPreviewBytes
            ? new AsyncRelayCommand(PreviewAsync)
            : null;
    }

    public Guid Id => _attachment.Id;
    /// <summary>
    /// The name as shown: names of encrypted attachments come from the sender
    /// and bypass the server's sanitizer, so direction overrides are removed
    /// here too (they make "x\u202Efdp.exe" look like a PDF).
    /// </summary>
    public string FileName { get; private init; } = string.Empty;
    public string ContentType => _attachment.ContentType;
    public long Size => _attachment.Size;
    public string SizeLabel => FormatSize(Size);
    public bool IsImage =>
        ContentType.StartsWith("image/", StringComparison.OrdinalIgnoreCase) ||
        ImageExtensions.Contains(Path.GetExtension(FileName));
    public bool CanPreview => PreviewCommand is not null;

    /// <summary>
    /// An image small enough to show as itself in the history
    /// (<see cref="Services.ImageThumbnailService"/>): loaded by the app, not only on request.
    /// </summary>
    public bool CanHaveThumbnail => CanPreview && Size <= Services.ImageThumbnailService.MaxBytes;

    /// <summary>The picture shown in the history once loaded; a click opens it large.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasThumbnail))]
    [NotifyPropertyChangedFor(nameof(ShowsPreviewButton))]
    public partial Bitmap? Thumbnail { get; set; }

    public bool HasThumbnail => Thumbnail is not null;

    /// <summary>The eye button: not needed once the picture itself is shown.</summary>
    public bool ShowsPreviewButton => CanPreview && Thumbnail is null;

    /// <summary>Set once the picture was asked for: each attachment is loaded at most once.</summary>
    internal bool ThumbnailRequested { get; set; }
    public ICommand? DownloadCommand { get; }
    public ICommand? PreviewCommand { get; }
    public ICommand? RemoveCommand { get; set; }

    [ObservableProperty]
    public partial bool IsDownloading { get; set; }

    public AttachmentDto ToDto() => _attachment;

    private async Task DownloadAsync()
    {
        if (_download is null || IsDownloading)
        {
            return;
        }

        IsDownloading = true;
        try
        {
            await _download(_attachment);
        }
        finally
        {
            IsDownloading = false;
        }
    }

    private async Task PreviewAsync()
    {
        if (_preview is null || IsDownloading)
        {
            return;
        }

        IsDownloading = true;
        try
        {
            await _preview(_attachment);
        }
        finally
        {
            IsDownloading = false;
        }
    }

    private static string FormatSize(long bytes)
    {
        if (bytes < 1024)
        {
            return $"{bytes} B";
        }

        if (bytes < 1024 * 1024)
        {
            return $"{bytes / 1024d:0.#} KB";
        }

        return $"{bytes / (1024d * 1024d):0.#} MB";
    }
}
