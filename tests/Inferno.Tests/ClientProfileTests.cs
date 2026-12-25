using Inferno.Client.Services;
using Xunit;

namespace Inferno.Tests;

/// <summary>
/// Until 1.0 an update may require the app to start over: files of another
/// format move into a subfolder instead of being misread, and nothing is
/// deleted.
/// </summary>
[Collection(ClientConfigDirectoryCollection.Name)]
public sealed class ClientProfileTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 9, 11, 0, 0, TimeSpan.Zero);

    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"inferno-profile-{Guid.NewGuid():N}");
    private readonly string? _previous = Environment.GetEnvironmentVariable("INFERNO_CONFIG_DIR");

    public ClientProfileTests()
    {
        Directory.CreateDirectory(_directory);
        Environment.SetEnvironmentVariable("INFERNO_CONFIG_DIR", _directory);
    }

    [Fact]
    public void A_new_installation_records_the_format_and_moves_nothing()
    {
        var paths = new AppPaths();

        Assert.Null(ClientProfile.EnsureCurrentFormat(paths, new FixedTime(Now)));

        Assert.True(ClientProfile.IsCurrent(paths));
        Assert.Empty(Directory.GetDirectories(_directory, "alt-*"));
    }

    [Fact]
    public void Files_of_an_earlier_version_move_aside_and_the_app_starts_over()
    {
        var paths = new AppPaths();
        File.WriteAllText(paths.SettingsFile, "{}");
        File.WriteAllText(paths.SessionFile, "{}");
        File.WriteAllText(paths.DeviceKeyFile, "{}");
        File.WriteAllText(Path.Combine(_directory, "voice-epochs.json"), "{}");
        Assert.False(ClientProfile.IsCurrent(paths));

        var folder = ClientProfile.EnsureCurrentFormat(paths, new FixedTime(Now));

        Assert.Equal(Path.Combine(_directory, "alt-20261209T110000Z"), folder);
        foreach (var name in new[] { "settings.json", "session.json", "device-keys.json", "voice-epochs.json" })
        {
            Assert.True(File.Exists(Path.Combine(folder!, name)), name);
            Assert.False(File.Exists(Path.Combine(_directory, name)), name);
        }

        Assert.True(ClientProfile.IsCurrent(paths));
        Assert.True(Directory.Exists(paths.LogDirectory));
    }

    [Fact]
    public void Files_of_the_current_format_stay_where_they_are()
    {
        var paths = new AppPaths();
        ClientProfile.EnsureCurrentFormat(paths, new FixedTime(Now));
        File.WriteAllText(paths.SettingsFile, "{}");

        Assert.Null(ClientProfile.EnsureCurrentFormat(paths, new FixedTime(Now.AddDays(1))));

        Assert.True(File.Exists(paths.SettingsFile));
    }

    [Fact]
    public void Another_format_number_counts_as_an_earlier_version()
    {
        var paths = new AppPaths();
        File.WriteAllText(Path.Combine(_directory, ClientProfile.FormatFileName), "1");
        File.WriteAllText(paths.DeviceKeyFile, "{}");

        Assert.NotNull(ClientProfile.EnsureCurrentFormat(paths, new FixedTime(Now)));

        Assert.False(File.Exists(paths.DeviceKeyFile));
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("INFERNO_CONFIG_DIR", _previous);
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
