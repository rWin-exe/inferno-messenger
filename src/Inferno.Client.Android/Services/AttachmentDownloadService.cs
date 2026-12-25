using Android.Content;
using Android.Provider;
using AndroidEnvironment = Android.OS.Environment;
using SysEnvironment = System.Environment;
using Android.Webkit;
using Inferno.Client.Localization;

namespace Inferno.Client.Services;

/// <summary>
/// Android downloads land in the public Downloads collection by default. If the
/// user selected a folder through the system picker, its tree URI is used
/// instead. This avoids pretending that app-private storage is the user's
/// Downloads folder.
/// </summary>
public sealed class AttachmentDownloadService
{
    public string DefaultDirectory => "Downloads";

    public string DescribeLocation(string? selection)
    {
        if (string.IsNullOrWhiteSpace(selection))
        {
            return DefaultDirectory;
        }

        return selection.StartsWith("content://", StringComparison.OrdinalIgnoreCase)
            ? AppLocalization.Translate("Ausgewählter Android-Ordner")
            : selection;
    }

    public async Task<DownloadSaveResult> SaveAsync(
        string sourcePath,
        string fileName,
        string? configuredDirectory = null,
        string? contentType = null,
        CancellationToken cancellationToken = default)
    {
        var safeName = SanitizeFileName(fileName);
        var mime = ResolveMimeType(safeName, contentType);
        var selection = configuredDirectory?.Trim() ?? string.Empty;
        if (selection.StartsWith("content://", StringComparison.OrdinalIgnoreCase))
        {
            return await SaveToDocumentTreeAsync(sourcePath, safeName, mime, selection, cancellationToken);
        }

        if (selection.Length > 0 && Path.IsPathRooted(selection))
        {
            return await SaveToDirectoryAsync(sourcePath, selection, safeName, cancellationToken);
        }

        return await SaveToMediaStoreAsync(sourcePath, safeName, mime, cancellationToken);
    }

    private static async Task<DownloadSaveResult> SaveToMediaStoreAsync(
        string sourcePath,
        string fileName,
        string mime,
        CancellationToken cancellationToken)
    {
        var context = global::Android.App.Application.Context
                      ?? throw new InvalidOperationException(
                          AppLocalization.Translate("Android-Kontext ist nicht verfügbar."));
        var resolver = context.ContentResolver
                       ?? throw new InvalidOperationException(
                           AppLocalization.Translate("Android-ContentResolver ist nicht verfügbar."));

        if (!OperatingSystem.IsAndroidVersionAtLeast(29))
        {
            return await SaveToDirectoryAsync(
                sourcePath,
                Path.Combine(
                    AndroidEnvironment.GetExternalStoragePublicDirectory(AndroidEnvironment.DirectoryDownloads)?.AbsolutePath
                    ?? Path.Combine(Path.GetTempPath(), "InfernoDownloads")),
                fileName,
                cancellationToken);
        }

        var values = new ContentValues();
        values.Put(MediaStore.IMediaColumns.DisplayName, fileName);
        values.Put(MediaStore.IMediaColumns.MimeType, mime);
        values.Put(MediaStore.IMediaColumns.RelativePath, AndroidEnvironment.DirectoryDownloads);
        values.Put(MediaStore.IMediaColumns.IsPending, 1);
        var itemUri = resolver.Insert(MediaStore.Downloads.ExternalContentUri, values)
                      ?? throw new IOException(
                          AppLocalization.Translate("Der Download konnte nicht in Downloads angelegt werden."));
        try
        {
            await using (var source = File.OpenRead(sourcePath))
            await using (var destination = resolver.OpenOutputStream(itemUri)
                                           ?? throw new IOException(
                                               AppLocalization.Translate("Die Datei konnte nicht zum Herunterladen geöffnet werden.")))
            {
                await source.CopyToAsync(destination, cancellationToken);
            }

            var completed = new ContentValues();
            completed.Put(MediaStore.IMediaColumns.IsPending, 0);
            resolver.Update(itemUri, completed, null, null);
            return new DownloadSaveResult(fileName, $"Downloads/{fileName}");
        }
        catch
        {
            resolver.Delete(itemUri, null, null);
            throw;
        }
    }

    private static async Task<DownloadSaveResult> SaveToDocumentTreeAsync(
        string sourcePath,
        string fileName,
        string mime,
        string treeUriValue,
        CancellationToken cancellationToken)
    {
        var context = global::Android.App.Application.Context
                      ?? throw new InvalidOperationException(
                          AppLocalization.Translate("Android-Kontext ist nicht verfügbar."));
        var resolver = context.ContentResolver
                       ?? throw new InvalidOperationException(
                           AppLocalization.Translate("Android-ContentResolver ist nicht verfügbar."));
        var treeUri = global::Android.Net.Uri.Parse(treeUriValue)
                      ?? throw new InvalidOperationException(
                          AppLocalization.Translate("Der ausgewählte Ordner ist ungültig."));

        var treeDocumentId = DocumentsContract.GetTreeDocumentId(treeUri);
        var parentUri = DocumentsContract.BuildDocumentUriUsingTree(treeUri, treeDocumentId)
                        ?? throw new InvalidOperationException(
                            AppLocalization.Translate("Der ausgewählte Ordner ist ungültig."));
        var documentUri = DocumentsContract.CreateDocument(resolver, parentUri, mime, fileName)
                          ?? throw new IOException(
                              AppLocalization.Translate("Die Datei konnte im ausgewählten Ordner nicht angelegt werden."));
        try
        {
            await using (var source = File.OpenRead(sourcePath))
            await using (var destination = resolver.OpenOutputStream(documentUri)
                                           ?? throw new IOException(
                                               AppLocalization.Translate("Die Zieldatei konnte nicht geöffnet werden.")))
            {
                await source.CopyToAsync(destination, cancellationToken);
            }

            return new DownloadSaveResult(
                fileName,
                AppLocalization.Format("Ausgewählter Ordner/{0}", fileName));
        }
        catch
        {
            resolver.Delete(documentUri, null, null);
            throw;
        }
    }

    private static async Task<DownloadSaveResult> SaveToDirectoryAsync(
        string sourcePath,
        string directory,
        string fileName,
        CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(directory);
        var target = UniquePath(directory, fileName);
        await using (var source = File.OpenRead(sourcePath))
        await using (var destination = File.Create(target))
        {
            await source.CopyToAsync(destination, cancellationToken);
        }

        return new DownloadSaveResult(Path.GetFileName(target), target);
    }

    private static string ResolveMimeType(string fileName, string? contentType)
    {
        if (!string.IsNullOrWhiteSpace(contentType) &&
            !string.Equals(contentType, "application/octet-stream", StringComparison.OrdinalIgnoreCase))
        {
            return contentType;
        }

        var extension = Path.GetExtension(fileName).TrimStart('.').ToLowerInvariant();
        var fromExtension = MimeTypeMap.Singleton?.GetMimeTypeFromExtension(extension);
        return string.IsNullOrWhiteSpace(fromExtension) ? "application/octet-stream" : fromExtension;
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
}
