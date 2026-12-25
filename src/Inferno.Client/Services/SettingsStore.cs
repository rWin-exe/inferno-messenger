using System.Text.Json;
using Inferno.Client.Services.Keychain;

namespace Inferno.Client.Services;

public sealed class SettingsStore(AppPaths paths)
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true
    };

    private const string DraftsPurpose = "inferno-drafts";
    private readonly Lock _gate = new();
    private AppSettings? _current;

    /// <summary>
    /// The drafts file is sealed and the keychain gave no key at start: it is
    /// left as it is rather than overwritten with what this run knows.
    /// </summary>
    private bool _draftsLocked;

    private string DraftsFile => Path.Combine(paths.ConfigDirectory, "drafts.json");

    /// <summary>
    /// Set when the settings file was there and could not be read: where the
    /// copy of it lies (empty when not even a copy could be made). The
    /// client then runs on the defaults, and says so once.
    /// </summary>
    public string? UnreadableCopy { get; private set; }

    /// <summary>The value of <see cref="UnreadableCopy"/>, once: whoever shows it first reports it.</summary>
    public string? TakeUnreadableCopy()
    {
        lock (_gate)
        {
            _ = Current;
            var copy = UnreadableCopy;
            UnreadableCopy = null;
            return copy;
        }
    }

    public const string UnreadableText =
        "Die Einstellungen ließen sich nicht lesen und stehen wieder auf den Vorgaben. Die bisherige Datei wurde aufbewahrt: {0}";

    public const string UnreadableLostText =
        "Die Einstellungen ließen sich nicht lesen und stehen wieder auf den Vorgaben.";

    public AppSettings Current
    {
        get
        {
            lock (_gate)
            {
                return _current ??= LoadCore();
            }
        }
    }

    public void Save(AppSettings settings)
    {
        lock (_gate)
        {
            _current = settings.Clone();
            try
            {
                var json = JsonSerializer.Serialize(settings, JsonOptions);
                WriteAtomic(paths.SettingsFile, json);
            }
            catch (Exception exception)
            {
                ClientLog.Warning(exception, "Could not save the client settings.");
            }

            SaveDrafts(settings.Drafts);
        }
    }

    /// <summary>
    /// Drafts are what the user is writing, also in encrypted conversations:
    /// they go into a file of their own, sealed like the keys.
    /// </summary>
    private void SaveDrafts(Dictionary<string, string> drafts)
    {
        if (_draftsLocked)
        {
            return;
        }

        try
        {
            if (drafts.Count == 0)
            {
                File.Delete(DraftsFile);
                return;
            }

            var (protection, payload) = ProtectedFiles.Seal(paths, JsonSerializer.Serialize(drafts, JsonOptions), DraftsPurpose);
            WriteAtomic(DraftsFile, JsonSerializer.Serialize(new SealedDrafts { Protection = protection, Payload = payload }, JsonOptions));
        }
        catch (Exception exception)
        {
            ClientLog.Warning(exception, "Could not save the drafts.");
        }
    }

    private Dictionary<string, string> LoadDrafts()
    {
        try
        {
            if (!File.Exists(DraftsFile))
            {
                return new Dictionary<string, string>(StringComparer.Ordinal);
            }

            var envelope = JsonSerializer.Deserialize<SealedDrafts>(File.ReadAllText(DraftsFile), JsonOptions);
            var payload = envelope is null ? null : ProtectedFiles.Open(paths, envelope.Protection, envelope.Payload, DraftsPurpose);
            if (payload is null)
            {
                ClientLog.Warning("The drafts could not be opened; they are dropped.");
                return new Dictionary<string, string>(StringComparer.Ordinal);
            }

            var drafts = new Dictionary<string, string>(
                JsonSerializer.Deserialize<Dictionary<string, string>>(payload, JsonOptions) ?? [],
                StringComparer.Ordinal);
            if (string.Equals(envelope!.Protection, ProtectedFiles.Plain, StringComparison.Ordinal) && paths.KeyProtector is not null)
            {
                // Written before there was a keychain: sealed now.
                SaveDrafts(drafts);
            }

            return drafts;
        }
        catch (KeychainUnavailableException exception)
        {
            ClientLog.Warning(exception, "The system keychain gives no key for the drafts; they stay sealed until it does.");
            _draftsLocked = true;
            return new Dictionary<string, string>(StringComparer.Ordinal);
        }
        catch (Exception exception)
        {
            ClientLog.Warning(exception, "Could not read the drafts; they are dropped.");
            return new Dictionary<string, string>(StringComparer.Ordinal);
        }
    }

    private AppSettings LoadCore()
    {
        try
        {
            if (!File.Exists(paths.SettingsFile))
            {
                return new AppSettings { Drafts = LoadDrafts() };
            }

            var json = File.ReadAllText(paths.SettingsFile);
            if (string.IsNullOrWhiteSpace(json))
            {
                return new AppSettings { Drafts = LoadDrafts() };
            }

            var loaded = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions)
                         ?? throw new JsonException("The settings file holds no settings.");

            // "null" in a hand-edited file stands for the default, not for
            // a missing value that would fail later (the theme at start).
            var defaults = new AppSettings();
            foreach (var property in typeof(AppSettings).GetProperties())
            {
                if (property.PropertyType == typeof(string) && property.CanWrite && property.GetValue(loaded) is null)
                {
                    property.SetValue(loaded, property.GetValue(defaults));
                }
            }

            loaded.TrustedFingerprints = new Dictionary<string, string>(
                loaded.TrustedFingerprints ?? [],
                StringComparer.OrdinalIgnoreCase);
            loaded.UserVolumes = new Dictionary<string, double>(
                loaded.UserVolumes ?? [],
                StringComparer.OrdinalIgnoreCase);
            loaded.MutedRoomIds ??= [];
            loaded.MutedWhisperIds ??= [];
            loaded.FavoriteRoomIds ??= [];
            loaded.FavoriteWhisperIds ??= [];
            loaded.Drafts = LoadDrafts();
            loaded.LastReadAt ??= new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
            return loaded;
        }
        catch (Exception exception)
        {
            // The next save writes the defaults over the file: the trusted
            // servers, the drafts and everything else in it would be gone
            // without a trace. A copy stays, and the user is told.
            ClientLog.Error(exception, "Could not load the client settings; falling back to defaults.");
            UnreadableCopy = KeepCopyOfSettings();
            return new AppSettings { Drafts = LoadDrafts() };
        }
    }

    private string KeepCopyOfSettings()
    {
        try
        {
            var copy = $"{paths.SettingsFile}.unreadable-{DateTimeOffset.UtcNow:yyyyMMddHHmmss}";
            File.Copy(paths.SettingsFile, copy, overwrite: true);
            paths.RestrictFile(copy);
            return copy;
        }
        catch (Exception exception)
        {
            ClientLog.Warning(exception, "Could not keep a copy of the unreadable settings file.");
            return string.Empty;
        }
    }

    private void WriteAtomic(string path, string content) =>
        paths.WritePrivateFile(path, content);

    private sealed class SealedDrafts
    {
        public string? Protection { get; set; }
        public string Payload { get; set; } = string.Empty;
    }
}
