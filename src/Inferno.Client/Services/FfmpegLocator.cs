namespace Inferno.Client.Services;

/// <summary>
/// Where FFmpeg is: a full path from <c>PATH</c>, never a bare name. Started
/// by its bare name, Windows looks in the program's and the working
/// directory before <c>PATH</c>, so a file called ffmpeg.exe next to a
/// download would have been run with the screen as its input.
/// </summary>
internal static class FfmpegLocator
{
    public const string MissingText =
        "FFmpeg wurde nicht gefunden. Installiere es und sorge dafür, dass es im PATH liegt.";

    /// <summary>The full path of FFmpeg, or null when no directory in PATH holds it.</summary>
    public static string? Find() => Find(Environment.GetEnvironmentVariable("PATH"));

    internal static string? Find(string? searchPath)
    {
        var name = OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg";
        foreach (var directory in (searchPath ?? string.Empty).Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            // A relative entry ("." or "bin") would again mean the working directory.
            if (!Path.IsPathFullyQualified(directory))
            {
                continue;
            }

            var candidate = Path.Combine(directory, name);
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        return null;
    }
}
