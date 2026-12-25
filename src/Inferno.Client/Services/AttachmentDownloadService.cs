using Inferno.Client.Localization;

namespace Inferno.Client.Services;

/// <summary>
/// Resolves the user-visible download directory and writes attachments there.
/// The desktop implementation uses a normal filesystem path; the Android
/// implementation in the Android project uses MediaStore or a chosen SAF tree.
/// </summary>
public sealed class AttachmentDownloadService
{
    public AttachmentDownloadService()
    {
        DefaultDirectory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            "Downloads");
        if (string.IsNullOrWhiteSpace(DefaultDirectory))
        {
            DefaultDirectory = Path.Combine(Path.GetTempPath(), "InfernoDownloads");
        }
    }

    public string DefaultDirectory { get; }

    public string DescribeLocation(string? selection)
    {
        if (string.IsNullOrWhiteSpace(selection))
        {
            return DefaultDirectory;
        }

        return selection;
    }

    public async Task<DownloadSaveResult> SaveAsync(
        string sourcePath,
        string fileName,
        string? configuredDirectory = null,
        string? contentType = null,
        CancellationToken cancellationToken = default)
    {
        var directory = DescribeLocation(configuredDirectory);
        return await SaveToDirectoryAsync(sourcePath, directory, fileName, cancellationToken);
    }

    public async Task<DownloadSaveResult> SaveToDirectoryAsync(
        string sourcePath,
        string directory,
        string fileName,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(directory))
        {
            throw new InvalidOperationException(
                AppLocalization.Translate("Der Download-Ordner ist ungültig."));
        }

        Directory.CreateDirectory(directory);
        var safeName = SanitizeFileName(fileName);
        var target = UniquePath(directory, safeName);
        await using (var source = File.OpenRead(sourcePath))
        await using (var destination = File.Create(target))
        {
            await source.CopyToAsync(destination, cancellationToken);
        }

        return new DownloadSaveResult(Path.GetFileName(target), target);
    }

    public static string SanitizeFileName(string? raw)
    {
        var name = Path.GetFileName((raw ?? string.Empty).Replace('\\', '/'));
        if (string.IsNullOrWhiteSpace(name))
        {
            name = AppLocalization.Translate("datei");
        }

        // Names of encrypted attachments come from the sender, not from the
        // server's sanitizer: drop direction overrides here as well.
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(Inferno.Shared.Validation.ChatText.WithoutDirectionalFormatting(name)
            .Where(character => !invalid.Contains(character) && !char.IsControl(character))
            .ToArray()).Trim();
        return string.IsNullOrWhiteSpace(cleaned) ? AppLocalization.Translate("datei") : cleaned;
    }

    private static string UniquePath(string directory, string fileName)
    {
        var target = Path.Combine(directory, fileName);
        var counter = 1;
        while (File.Exists(target))
        {
            var stem = Path.GetFileNameWithoutExtension(fileName);
            var extension = Path.GetExtension(fileName);
            target = Path.Combine(directory, $"{stem} ({counter++}){extension}");
        }

        return target;
    }
}
