namespace Inferno.Server.Services;

/// <summary>The volume that holds the data directory.</summary>
public static class DataVolume
{
    /// <summary>Free bytes on the volume of <paramref name="directory"/>, or null when it cannot be told.</summary>
    public static long? FreeBytes(string directory)
    {
        try
        {
            return new DriveInfo(Path.GetFullPath(directory)).AvailableFreeSpace;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }
}
