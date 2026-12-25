using System.Text.Json;

namespace Inferno.Client.Services;

/// <summary>
/// Remembers, per leader device, how new the newest accepted voice key
/// envelope was. Kept on disk so the replay protection of
/// <see cref="VoiceE2eeManager"/> survives a restart of the app: before, a
/// relay could hand a freshly started client an old, validly signed epoch
/// with the same roster and replay that conversation's recorded audio as
/// live.
/// </summary>
public interface IVoiceEnvelopeStore
{
    IReadOnlyDictionary<(Guid Channel, Guid User, Guid Device), long> Load();

    void Save(IReadOnlyDictionary<(Guid Channel, Guid User, Guid Device), long> entries);
}

public sealed class VoiceEnvelopeFileStore(AppPaths paths) : IVoiceEnvelopeStore
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly Lock _writeGate = new();
    private readonly string _path = Path.Combine(paths.ConfigDirectory, "voice-epochs.json");

    public IReadOnlyDictionary<(Guid Channel, Guid User, Guid Device), long> Load()
    {
        try
        {
            if (!File.Exists(_path))
            {
                return new Dictionary<(Guid, Guid, Guid), long>();
            }

            var entries = JsonSerializer.Deserialize<Entry[]>(File.ReadAllText(_path), JsonOptions) ?? [];
            return entries
                .Where(entry => entry.CreatedAtUnixMs > 0)
                .GroupBy(entry => (entry.Channel, entry.User, entry.Device))
                .ToDictionary(group => group.Key, group => group.Max(entry => entry.CreatedAtUnixMs));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            ClientLog.Warning(exception, "Could not read the voice key freshness state; starting without it.");
            return new Dictionary<(Guid, Guid, Guid), long>();
        }
    }

    public void Save(IReadOnlyDictionary<(Guid Channel, Guid User, Guid Device), long> entries)
    {
        var snapshot = entries
            .Select(pair => new Entry(pair.Key.Channel, pair.Key.User, pair.Key.Device, pair.Value))
            .ToArray();
        // Off the realtime callback; the newest snapshot wins.
        _ = Task.Run(() =>
        {
            lock (_writeGate)
            {
                try
                {
                    paths.WritePrivateFile(_path, JsonSerializer.Serialize(snapshot, JsonOptions));
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    ClientLog.Warning(exception, "Could not save the voice key freshness state.");
                }
            }
        });
    }

    private sealed record Entry(Guid Channel, Guid User, Guid Device, long CreatedAtUnixMs);
}
