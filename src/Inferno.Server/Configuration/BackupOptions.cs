namespace Inferno.Server.Configuration;

/// <summary>
/// Automatic online snapshots of the SQLite database (<c>Inferno:Backup</c>).
/// A snapshot is a consistent, compacted copy taken with <c>VACUUM INTO</c>
/// while the server keeps running. It contains the database only: secrets/,
/// keys/ and attachments/ still have to be backed up alongside it.
/// </summary>
public sealed class BackupOptions
{
    /// <summary>Hours between snapshots; 0 turns automatic snapshots off.</summary>
    public int IntervalHours { get; set; } = 24;

    /// <summary>Number of snapshots kept; older ones are deleted.</summary>
    public int RetainCount { get; set; } = 7;

    /// <summary>
    /// Target directory. A relative path is resolved against the data
    /// directory. Point it at another disk to survive the loss of the data
    /// volume.
    /// </summary>
    public string Directory { get; set; } = "backups";

    /// <summary>The target directory for a given data directory.</summary>
    public string ResolveDirectory(string dataDirectory) => Path.IsPathRooted(Directory)
        ? Path.GetFullPath(Directory)
        : Path.GetFullPath(Path.Combine(dataDirectory, Directory));

    internal void Normalize()
    {
        IntervalHours = Math.Clamp(IntervalHours, 0, 24 * 30);
        RetainCount = Math.Clamp(RetainCount, 1, 365);
        Directory = string.IsNullOrWhiteSpace(Directory) ? "backups" : Directory.Trim();
    }
}
