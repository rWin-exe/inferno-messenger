namespace Inferno.Client.Services;

public sealed class AppPaths
{
    /// <summary>Creates the profile directories; throws when they cannot be created.</summary>
    public AppPaths()
    {
        ConfigDirectory = ResolveConfigDirectory();

        Directory.CreateDirectory(ConfigDirectory);
        RestrictDirectory(ConfigDirectory);

        SettingsFile = Path.Combine(ConfigDirectory, "settings.json");
        SessionFile = Path.Combine(ConfigDirectory, "session.json");
        DeviceKeyFile = Path.Combine(ConfigDirectory, "device-keys.json");

        LogDirectory = Path.Combine(ConfigDirectory, "logs");
        Directory.CreateDirectory(LogDirectory);
        RestrictDirectory(LogDirectory);
        LogFileTemplate = Path.Combine(LogDirectory, "client-.log");
    }

    public string ConfigDirectory { get; }

    /// <summary>Where the profile lives: INFERNO_CONFIG_DIR, or "Inferno" in the user's application data.</summary>
    public static string ResolveConfigDirectory()
    {
        var overrideDirectory = Environment.GetEnvironmentVariable("INFERNO_CONFIG_DIR");
        return string.IsNullOrWhiteSpace(overrideDirectory)
            ? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "Inferno")
            : Path.GetFullPath(overrideDirectory);
    }

    /// <summary>
    /// The system keychain that seals the files with secrets in
    /// <see cref="ConfigDirectory"/>; null where the system has none. Tests
    /// set their own.
    /// </summary>
    public Keychain.IDeviceKeyProtector? KeyProtector
    {
        get
        {
            lock (_keyProtectorGate)
            {
                if (!_keyProtectorResolved)
                {
                    _keyProtector = Keychain.DeviceKeyProtector.For(ConfigDirectory);
                    _keyProtectorResolved = true;
                }

                return _keyProtector;
            }
        }
        init
        {
            _keyProtector = value;
            _keyProtectorResolved = true;
            _keyProtectorGiven = true;
        }
    }

    /// <summary>
    /// Looks for the system keychain again if there was none: a file sealed
    /// with it is waiting, and the keychain may have started since.
    /// </summary>
    internal void LookForKeyProtectorAgain()
    {
        lock (_keyProtectorGate)
        {
            if (_keyProtector is null && !_keyProtectorGiven)
            {
                Keychain.DeviceKeyProtector.DetectAgain();
                _keyProtectorResolved = false;
            }
        }
    }

    /// <summary>The key from <see cref="KeyProtector"/>, once asked for (<see cref="Keychain.ProtectedFiles"/>).</summary>
    internal byte[]? KeychainKey { get; set; }

    internal Lock KeychainKeyGate { get; } = new();

    private readonly Lock _keyProtectorGate = new();
    private Keychain.IDeviceKeyProtector? _keyProtector;
    private bool _keyProtectorResolved;
    private bool _keyProtectorGiven;

    public string SettingsFile { get; }
    public string SessionFile { get; }
    public string DeviceKeyFile { get; }
    public string LogDirectory { get; }
    public string LogFileTemplate { get; }

    /// <summary>
    /// Writes a file that may hold secrets (session, keys, settings) through
    /// a temporary file that is private from its first byte and is then moved
    /// into place. Written with the default umask and restricted afterwards,
    /// the temporary file was readable by others for a moment whenever the
    /// configuration directory itself was not private (INFERNO_CONFIG_DIR).
    /// </summary>
    public void WritePrivateFile(string path, string content)
    {
        var temporary = path + ".tmp";
        // A leftover from a crash would keep its old permissions.
        File.Delete(temporary);
        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            Share = FileShare.None
        };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        using (var stream = new FileStream(temporary, options))
        using (var writer = new StreamWriter(stream, new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false)))
        {
            writer.Write(content);
            writer.Flush();
            // On disk before the rename: these files hold the session, the
            // settings and the device keys, and a power failure right after
            // the rename could otherwise leave an empty one in their place.
            stream.Flush(flushToDisk: true);
        }

        File.Move(temporary, path, overwrite: true);
        RestrictFile(path);
    }

    public void RestrictFile(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        try
        {
            File.SetUnixFileMode(path,
                UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        catch (Exception)
        {
        }
    }

    private static void RestrictDirectory(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        try
        {
            File.SetUnixFileMode(path,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        catch (Exception)
        {
        }
    }
}
