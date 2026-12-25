using Android.Content;

namespace Inferno.Client.Services;

public sealed class ClipboardService
{
    public Task<bool> SetTextAsync(string text)
    {
        var context = global::Android.App.Application.Context;
        var clipboard = context.GetSystemService(Context.ClipboardService) as ClipboardManager;
        if (clipboard is null)
        {
            return Task.FromResult(false);
        }

        clipboard.PrimaryClip = ClipData.NewPlainText("Inferno", text);
        return Task.FromResult(true);
    }
}
