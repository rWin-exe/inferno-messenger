using Inferno.Shared;

namespace Inferno.Client.Services;

/// <summary>
/// Version labels for the desktop windows, bound with <c>x:Static</c> so that
/// no view carries a version number of its own.
/// </summary>
public static class AppVersionText
{
    public static string Long { get; } = $"Version {InfernoInfo.Version}";

    public static string Login { get; } = $"v{InfernoInfo.Version} · Linux, Windows & macOS";
}
