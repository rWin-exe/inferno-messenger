using Inferno.Client.Services;
using Xunit;

namespace Inferno.Tests;

public sealed class FfmpegLocatorTests : IDisposable
{
    // Under the working directory, so that a relative path to it exists:
    // from the temp directory on another drive (Windows runners) there is none.
    private readonly string _directory = Path.Combine(Environment.CurrentDirectory, $"inferno-ffmpeg-{Guid.NewGuid():N}");

    [Fact]
    public void Ffmpeg_Is_Found_By_Full_Path_Only()
    {
        var name = OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg";
        var bin = Path.Combine(_directory, "bin");
        Directory.CreateDirectory(bin);
        File.WriteAllText(Path.Combine(bin, name), string.Empty);
        var relative = Path.GetRelativePath(Environment.CurrentDirectory, bin);
        Assert.False(Path.IsPathFullyQualified(relative));

        Assert.Equal(
            Path.Combine(bin, name),
            FfmpegLocator.Find(string.Join(Path.PathSeparator, string.Empty, relative, bin)));

        // Relative entries would resolve against the working directory: never used.
        Assert.Null(FfmpegLocator.Find(string.Join(Path.PathSeparator, ".", relative)));
        Assert.Null(FfmpegLocator.Find(null));
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (Exception)
        {
        }
    }
}
