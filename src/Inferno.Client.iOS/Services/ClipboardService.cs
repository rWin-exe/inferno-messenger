using UIKit;

namespace Inferno.Client.Services;

public sealed class ClipboardService
{
    public Task<bool> SetTextAsync(string text)
    {
        UIPasteboard.General.String = text;
        return Task.FromResult(true);
    }
}
