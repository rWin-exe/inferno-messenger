using System.Globalization;

namespace Inferno.Client.Services;

/// <summary>
/// The format of the files in the configuration directory (settings,
/// session, device keys and what the app remembers about voice keys and
/// encrypted messages). Until 1.0 an update may change them without
/// converting old ones (docs/ROADMAP.md): when the recorded format differs,
/// the old files move into a subfolder <c>alt-&lt;time&gt;</c>, nothing is
/// deleted, and the app starts like a new installation. Raise
/// <see cref="CurrentFormat"/> with every change an older file would be
/// misread by.
/// </summary>
public static class ClientProfile
{
    public const int CurrentFormat = 5;

    public const string StartedOverText =
        "Inferno hat neu angefangen: Diese Version übernimmt die Daten früherer Versionen nicht; sie liegen unverändert in „{0}“. Melde dich neu an.";

    internal const string FormatFileName = "profile-format";

    internal static readonly string[] DataFiles =
    [
        "settings.json",
        "session.json",
        "device-keys.json",
        "voice-epochs.json",
        "e2ee-seen-envelopes.json",
        "drafts.json"
    ];

    /// <summary>Where this start put the files of an earlier format, if anywhere.</summary>
    public static string? SetAsideFolder { get; private set; }

    public static bool IsCurrent(AppPaths paths)
    {
        var formatFile = Path.Combine(paths.ConfigDirectory, FormatFileName);
        try
        {
            return File.Exists(formatFile) &&
                   string.Equals(File.ReadAllText(formatFile).Trim(), Current, StringComparison.Ordinal);
        }
        catch (IOException)
        {
            return false;
        }
    }

    /// <summary>
    /// Called once at start, before anything reads the files. Moves files of
    /// another format aside and records the current one.
    /// </summary>
    /// <returns>The folder the old files went to, or null.</returns>
    public static string? EnsureCurrentFormat(AppPaths paths, TimeProvider? timeProvider = null)
    {
        if (IsCurrent(paths))
        {
            return null;
        }

        var present = DataFiles
            .Select(name => Path.Combine(paths.ConfigDirectory, name))
            .Where(File.Exists)
            .ToList();
        string? folder = null;
        if (present.Count > 0)
        {
            var stamp = (timeProvider ?? TimeProvider.System).GetUtcNow().UtcDateTime
                .ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
            folder = Path.Combine(paths.ConfigDirectory, $"alt-{stamp}");
            Directory.CreateDirectory(folder);
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }

            foreach (var file in present)
            {
                File.Move(file, Path.Combine(folder, Path.GetFileName(file)));
            }

            ClientLog.Warning(
                "The configuration directory held files of another format; they were moved to {Folder} and the app starts over.",
                folder);
        }

        paths.WritePrivateFile(Path.Combine(paths.ConfigDirectory, FormatFileName), Current);
        SetAsideFolder = folder;
        return folder;
    }

    private static string Current => CurrentFormat.ToString(CultureInfo.InvariantCulture);
}
