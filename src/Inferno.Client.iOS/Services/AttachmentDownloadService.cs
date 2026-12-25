using Inferno.Client.Localization;

namespace Inferno.Client.Services;

public sealed class AttachmentDownloadService
{
    public string DefaultDirectory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
        "Inferno");

    public string DescribeLocation(string? selection) =>
        string.IsNullOrWhiteSpace(selection) ? DefaultDirectory : selection;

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
        var target = UniquePath(directory, SanitizeFileName(fileName));
        await using (var source = File.OpenRead(sourcePath))
        await using (var destination = File.Create(target))
        {
            await source.CopyToAsync(destination, cancellationToken);
        }

        return new DownloadSaveResult(Path.GetFileName(target), target);
    }

    private static string SanitizeFileName(string? raw)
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
            var extension = Path.GetExtension(fileName);
            target = Path.Combine(directory, $"{Path.GetFileNameWithoutExtension(fileName)} ({counter++}){extension}");
        }

        return target;
    }
}
