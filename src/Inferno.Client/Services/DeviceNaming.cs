namespace Inferno.Client.Services;

/// <summary>
/// The name a device registers its E2EE key under: what its owner reads in
/// the device list and in "new device waits for your confirmation".
/// </summary>
public static class DeviceNaming
{
    public const int MaxLength = 48;

    /// <summary>
    /// The model a phone or tablet reports ("Pixel 8", "iPhone"), set by the
    /// mobile app at start. Their host name says nothing ("localhost").
    /// </summary>
    public static string? Model { get; set; }

    public static string Current() => Build(Environment.MachineName, PlatformName(), Model);

    internal static string PlatformName() =>
        OperatingSystem.IsWindows() ? "Windows"
        : OperatingSystem.IsAndroid() ? "Android"
        : OperatingSystem.IsIOS() || OperatingSystem.IsMacCatalyst() ? "iOS"
        : OperatingSystem.IsMacOS() ? "macOS"
        : "Linux";

    internal static string Build(string? machineName, string platform, string? model)
    {
        var label = !string.IsNullOrWhiteSpace(model)
            ? model.Trim()
            : IsMeaningful(machineName) ? machineName!.Trim() : "Inferno";
        return Shorten(label, platform);
    }

    private static bool IsMeaningful(string? machineName) =>
        !string.IsNullOrWhiteSpace(machineName) &&
        !string.Equals(machineName.Trim(), "localhost", StringComparison.OrdinalIgnoreCase);

    /// <summary>Cuts the label, never the platform: that is what tells two devices apart.</summary>
    private static string Shorten(string label, string platform)
    {
        var suffix = $" · {platform}";
        var room = Math.Max(1, MaxLength - suffix.Length);
        if (label.Length > room)
        {
            label = label[..room].TrimEnd();
        }

        return label + suffix;
    }
}
