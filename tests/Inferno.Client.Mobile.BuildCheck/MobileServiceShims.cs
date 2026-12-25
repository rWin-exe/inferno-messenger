using Inferno.Client.Models;

namespace Inferno.Client.Services;

/// <summary>
/// Members the mobile platform services have and their desktop counterparts
/// do not.
/// </summary>
internal static class MobileServiceShims
{
    public static Task<ScreenCaptureOptions?> RequestAsync(this ScreenCaptureService service) =>
        Task.FromResult<ScreenCaptureOptions?>(null);
}
