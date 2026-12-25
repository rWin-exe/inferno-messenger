using System.Diagnostics.CodeAnalysis;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32;

namespace Inferno.Client.Services;

/// <summary>
/// Makes the system hand <c>inferno:</c> links (invitations,
/// <see cref="InviteLink"/>) to this app, for the current user. The desktop
/// app is unpacked from an archive, not installed, so it says where it lives
/// at every start: a folder that moved is followed, and only what differs is
/// written. macOS reads the scheme from the bundle's Info.plist instead
/// (scripts/macos-app-bundle.sh).
/// </summary>
internal static class UriSchemeRegistration
{
    internal const string DesktopFileName = "inferno-messenger.desktop";
    private const string SchemeMimeType = "x-scheme-handler/" + InviteLink.Scheme;
    private const string DefaultApplicationsGroup = "[Default Applications]";
    private static readonly string AppHostName = typeof(UriSchemeRegistration).Assembly.GetName().Name!;

    public static void RegisterForCurrentUser()
    {
        var executable = Environment.ProcessPath;
        if (!IsPublishedExecutable(executable))
        {
            return;
        }

        try
        {
            if (OperatingSystem.IsWindows())
            {
                RegisterWindows(executable);
            }
            else if (OperatingSystem.IsLinux())
            {
                RegisterLinux(
                    executable,
                    Environment.GetEnvironmentVariable,
                    Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            ClientLog.Warning(exception, "Could not register the inferno: link scheme; a clicked invitation will not open the app.");
        }
    }

    /// <summary>
    /// Only the published app is registered, as the app host it runs as
    /// (Inferno.Client, .exe on Windows). Started as
    /// <c>dotnet Inferno.Client.dll</c> the process is the shared
    /// <c>dotnet</c> host, which opens nothing on its own: registered, every
    /// clicked link would go to a command that fails.
    /// </summary>
    internal static bool IsPublishedExecutable([NotNullWhen(true)] string? processPath) =>
        Path.GetFileName(processPath) is { } name &&
        (string.Equals(name, AppHostName, StringComparison.OrdinalIgnoreCase) ||
         string.Equals(name, AppHostName + ".exe", StringComparison.OrdinalIgnoreCase));

    /// <summary>The values under HKEY_CURRENT_USER that make Windows start <paramref name="executable"/> with a clicked link.</summary>
    internal static IReadOnlyList<(string Key, string Name, string Value)> WindowsRegistryValues(string executable)
    {
        const string root = @"Software\Classes\" + InviteLink.Scheme;
        return
        [
            (root, string.Empty, "URL:Inferno"),
            (root, "URL Protocol", string.Empty),
            (root + @"\DefaultIcon", string.Empty, $"\"{executable}\",0"),
            (root + @"\shell\open\command", string.Empty, WindowsOpenCommand(executable))
        ];
    }

    /// <summary>The link is quoted as one argument, whatever the browser passes on.</summary>
    internal static string WindowsOpenCommand(string executable) => $"\"{executable}\" \"%1\"";

    [SupportedOSPlatform("windows")]
    private static void RegisterWindows(string executable)
    {
        foreach (var (path, name, value) in WindowsRegistryValues(executable))
        {
            using var key = Registry.CurrentUser.CreateSubKey(path);
            if (!string.Equals(key.GetValue(name) as string, value, StringComparison.Ordinal))
            {
                key.SetValue(name, value);
            }
        }
    }

    /// <summary>
    /// Linux: a desktop entry that opens <c>inferno:</c> links with
    /// <paramref name="executable"/>, made the default handler in
    /// mimeapps.list, where xdg-open, GLib, the browsers and the desktops
    /// look it up. Not inside Flatpak or Snap: there the package declares its
    /// handlers, and the path of this process means nothing outside the
    /// sandbox.
    /// </summary>
    [SupportedOSPlatform("linux")]
    internal static void RegisterLinux(string executable, Func<string, string?> environment, string home)
    {
        if (!string.IsNullOrEmpty(environment("FLATPAK_ID")) || !string.IsNullOrEmpty(environment("SNAP")) ||
            DesktopEntry(executable) is not { } entry ||
            XdgDirectory(environment("XDG_DATA_HOME"), home, ".local/share") is not { } dataHome ||
            XdgDirectory(environment("XDG_CONFIG_HOME"), home, ".config") is not { } configHome)
        {
            return;
        }

        var desktopFile = Path.Combine(dataHome, "applications", DesktopFileName);
        if (ReadIfExists(desktopFile) != entry)
        {
            WriteText(desktopFile, entry);
        }

        var mimeapps = Path.Combine(configHome, "mimeapps.list");
        var current = ReadIfExists(mimeapps);
        var updated = WithDefaultHandler(current);
        if (updated != current)
        {
            WriteText(mimeapps, updated);
        }
    }

    /// <summary>
    /// The desktop entry that opens links with <paramref name="executable"/>,
    /// or null for a path a desktop entry cannot hold (a line break). No
    /// Icon: the app's icons are resources inside it, there is no file to
    /// name.
    /// </summary>
    internal static string? DesktopEntry(string executable) =>
        executable.Any(char.IsControl)
            ? null
            : string.Join(
                '\n',
                "[Desktop Entry]",
                "Type=Application",
                "Name=Inferno",
                $"Exec={ExecQuote(executable)} %u",
                $"MimeType={SchemeMimeType};",
                "Terminal=false",
                "Categories=Network;InstantMessaging;",
                string.Empty);

    /// <summary>
    /// The path as the program of an Exec key (Desktop Entry Specification):
    /// in double quotes, with <c>"</c>, <c>`</c>, <c>$</c> and <c>\</c>
    /// escaped and <c>%</c> doubled. The key's value is a string of its own
    /// whose escapes are undone first, so every backslash is doubled again.
    /// </summary>
    internal static string ExecQuote(string path)
    {
        var quoted = new StringBuilder("\"");
        foreach (var character in path)
        {
            if (character is '"' or '`' or '$' or '\\')
            {
                quoted.Append('\\');
            }

            quoted.Append(character == '%' ? "%%" : character.ToString());
        }

        return quoted.Append('"').Replace("\\", "\\\\").ToString();
    }

    /// <summary>
    /// <paramref name="mimeapps"/> (null: there is no file yet) with this app
    /// as the default for <c>inferno:</c> links under [Default Applications].
    /// Everything else stays: other entries, comments and groups. The group is
    /// added when missing, and an entry that already names this app first is
    /// left as it is.
    /// </summary>
    internal static string WithDefaultHandler(string? mimeapps)
    {
        var entry = $"{SchemeMimeType}={DesktopFileName}";
        var lines = string.IsNullOrEmpty(mimeapps) ? [] : mimeapps.Split('\n').ToList();
        if (lines.Count > 0 && lines[^1].Length == 0)
        {
            lines.RemoveAt(lines.Count - 1);
        }

        var groups = 0;
        var inDefaults = false;
        var insertAt = -1;
        var found = false;
        for (var index = 0; index < lines.Count; index++)
        {
            var line = lines[index].Trim();
            if (line.StartsWith('['))
            {
                inDefaults = line == DefaultApplicationsGroup;
                if (inDefaults && ++groups == 1)
                {
                    insertAt = index + 1;
                }

                continue;
            }

            if (!inDefaults || line.Length == 0 || line.StartsWith('#'))
            {
                continue;
            }

            if (groups == 1)
            {
                insertAt = index + 1;
            }

            var separator = line.IndexOf('=');
            if (separator < 0 || line[..separator].Trim() != SchemeMimeType)
            {
                continue;
            }

            found = true;
            var first = line[(separator + 1)..]
                .Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                .FirstOrDefault();
            if (first != DesktopFileName)
            {
                lines[index] = entry;
            }
        }

        if (!found && insertAt >= 0)
        {
            lines.Insert(insertAt, entry);
        }
        else if (!found)
        {
            if (lines.Count > 0 && lines[^1].Trim().Length > 0)
            {
                lines.Add(string.Empty);
            }

            lines.Add(DefaultApplicationsGroup);
            lines.Add(entry);
        }

        return string.Join('\n', lines) + "\n";
    }

    /// <summary>An XDG base directory: its variable if that holds an absolute path (a relative one is invalid), else its default under the home directory.</summary>
    private static string? XdgDirectory(string? value, string home, string fallback) =>
        !string.IsNullOrEmpty(value) && Path.IsPathRooted(value) ? value
        : Path.IsPathRooted(home) ? Path.Combine(home, fallback)
        : null;

    private static string? ReadIfExists(string path) => File.Exists(path) ? File.ReadAllText(path) : null;

    /// <summary>
    /// Through a temporary file renamed into place, so a crash leaves the old
    /// file, not half a new one, and with the old file's permissions. A
    /// symbolic link (dotfiles kept in a repository) is followed: replaced by
    /// a file, it would be cut off from where it is kept.
    /// </summary>
    [SupportedOSPlatform("linux")]
    private static void WriteText(string path, string content)
    {
        var file = new FileInfo(path);
        var target = file.LinkTarget is null ? path : file.ResolveLinkTarget(returnFinalTarget: true)!.FullName;
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        var temporary = $"{target}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(temporary, content);
            if (File.Exists(target))
            {
                File.SetUnixFileMode(temporary, File.GetUnixFileMode(target));
            }

            File.Move(temporary, target, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary))
            {
                File.Delete(temporary);
            }
        }
    }
}
