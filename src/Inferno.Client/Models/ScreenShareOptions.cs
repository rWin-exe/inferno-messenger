namespace Inferno.Client.Models;

public sealed record ScreenCaptureRegion(int X, int Y, int Width, int Height);

/// <param name="X11WindowId">
/// On Linux/X11, the window to capture: the capture then follows the window
/// when it is moved, instead of sharing whatever lies in
/// <paramref name="Region"/>. Null for the whole screen and elsewhere.
/// </param>
public sealed record ScreenCaptureOptions(
    int Fps,
    int MaxWidth,
    ScreenCaptureRegion? Region,
    string SourceLabel,
    uint? X11WindowId = null);

public sealed record ScreenShareSourceOption(
    string Label,
    ScreenCaptureRegion? Region,
    bool IsFullScreen,
    uint? X11WindowId = null);
