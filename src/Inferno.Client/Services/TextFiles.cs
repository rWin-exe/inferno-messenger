using System.Text;
using Avalonia.Platform.Storage;
using Inferno.Client.Localization;

namespace Inferno.Client.Services;

/// <summary>
/// Saves a text file where the user picks, through the platform's file
/// picker; shared by the desktop dialogs and the mobile shell.
/// </summary>
public static class TextFiles
{
    /// <returns>False when the user cancelled.</returns>
    /// <exception cref="NotSupportedException">The platform cannot save files.</exception>
    public static async Task<bool> SaveAsync(IStorageProvider storage, string title, string suggestedName, string content)
    {
        if (!storage.CanSave)
        {
            throw new NotSupportedException("This platform cannot save files.");
        }

        var file = await storage.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = title,
            SuggestedFileName = suggestedName,
            DefaultExtension = "txt",
            FileTypeChoices =
            [
                new FilePickerFileType(AppLocalization.Translate("Textdatei"))
                {
                    Patterns = ["*.txt"],
                    MimeTypes = ["text/plain"]
                }
            ],
            ShowOverwritePrompt = true
        });
        if (file is null)
        {
            return false;
        }

        await using var stream = await file.OpenWriteAsync();
        if (stream.CanSeek)
        {
            stream.SetLength(0);
        }

        var bytes = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(content);
        await stream.WriteAsync(bytes);
        await stream.FlushAsync();
        return true;
    }
}
