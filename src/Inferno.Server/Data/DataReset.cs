using System.Globalization;
using Inferno.Server.Configuration;

namespace Inferno.Server.Data;

/// <summary>
/// <c>--reset-data</c>: a fresh start for a data directory whose database an
/// update cannot take over (see <see cref="IncompatibleDatabaseException"/>).
/// The database, the attachments, the snapshots in the data directory and the
/// remembered sign-in networks move into a subfolder <c>reset-&lt;time&gt;</c>;
/// nothing is deleted. The server's identity stays where it is: its TLS key
/// (so apps that trust the server keep trusting it), the data-protection keys
/// and the secrets, including the attachment keys the moved files need.
/// </summary>
public static class DataReset
{
    public const string Option = "--reset-data";

    internal const string FolderPrefix = "reset-";

    private static readonly string[] DatabaseFiles = ["inferno.db", "inferno.db-wal", "inferno.db-shm"];

    public static bool IsRequested(IEnumerable<string> args) =>
        args.Any(argument => string.Equals(argument, Option, StringComparison.OrdinalIgnoreCase));

    /// <returns>The folder that now holds the old data, or null when there was none.</returns>
    public static string? MoveAside(string dataDirectory, BackupOptions backup, TimeProvider timeProvider)
    {
        var stamp = timeProvider.GetUtcNow().UtcDateTime.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
        var target = Path.Combine(dataDirectory, FolderPrefix + stamp);
        var moved = false;

        void Move(string source, string name)
        {
            if (!File.Exists(source) && !Directory.Exists(source))
            {
                return;
            }

            if (!moved)
            {
                Directory.CreateDirectory(target);
                FileSystemSecurity.RestrictDirectory(target);
                moved = true;
            }

            var destination = Path.Combine(target, name);
            if (Directory.Exists(source))
            {
                Directory.Move(source, destination);
            }
            else
            {
                File.Move(source, destination);
            }
        }

        foreach (var name in DatabaseFiles)
        {
            Move(Path.Combine(dataDirectory, name), name);
        }

        Move(Path.Combine(dataDirectory, "attachments"), "attachments");
        Move(Path.Combine(dataDirectory, "secrets", "login-networks.json"), "login-networks.json");

        // Snapshots of the old schema cannot be restored into this version.
        // Only those inside the data directory move; a backup disk elsewhere
        // is the operator's.
        var backups = backup.ResolveDirectory(dataDirectory);
        if (IsInside(backups, dataDirectory))
        {
            Move(backups, Path.GetFileName(backups.TrimEnd(Path.DirectorySeparatorChar)));
        }

        return moved ? target : null;
    }

    private static bool IsInside(string path, string directory)
    {
        var relative = Path.GetRelativePath(directory, path);
        return relative != "." &&
               !relative.StartsWith("..", StringComparison.Ordinal) &&
               !Path.IsPathRooted(relative);
    }
}
