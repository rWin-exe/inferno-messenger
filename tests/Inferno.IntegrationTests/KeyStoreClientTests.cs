using Inferno.Client.Services;
using Inferno.Client.Services.Keychain;
using Inferno.Testing;
using Xunit;

namespace Inferno.IntegrationTests;

/// <summary>
/// The file with a device's keys is the only way to read what was sent to
/// it. A file that cannot be read is reported, never replaced by a new one.
/// </summary>
public sealed class KeyStoreClientTests : IDisposable
{
    private readonly InfernoServerFactory _factory = new(new Dictionary<string, string?>
    {
        ["Inferno:RateLimits:AuthPermit"] = "1000"
    });

    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"inferno-client-{Guid.NewGuid():N}");

    public void Dispose()
    {
        _factory.Dispose();
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public async Task An_Unreadable_Key_Store_Is_Reported_And_Left_Alone()
    {
        await _factory.RegisterFirstAdminAsync("anna");
        Guid? enrolled;
        using (var device = await ClientDevice.SignInAsync(_factory, "anna", _directory))
        {
            Assert.True(device.E2ee.IsReady);
            Assert.Equal(KeyStoreProblem.None, device.E2ee.KeyStoreProblem);
            enrolled = device.E2ee.DeviceId;
        }

        var file = Path.Combine(_directory, "device-keys.json");
        var intact = await File.ReadAllTextAsync(file);
        // Half a file, as a sync tool or a full disk leaves it.
        var damaged = intact[..(intact.Length / 2)];
        await File.WriteAllTextAsync(file, damaged);

        using (var device = await ClientDevice.SignInAsync(_factory, "anna", _directory))
        {
            Assert.False(device.E2ee.IsReady);
            Assert.Equal(KeyStoreProblem.Unreadable, device.E2ee.KeyStoreProblem);
            Assert.False(string.IsNullOrWhiteSpace(device.E2ee.LastError));
            // Nothing written over it, nothing moved away, no new device enrolled.
            Assert.Equal(damaged, await File.ReadAllTextAsync(file));
            Assert.Empty(Directory.GetFiles(_directory, "device-keys.json.unreadable-*"));
            Assert.Equal(enrolled, Assert.Single(await device.Api.GetMyDeviceKeysAsync()).DeviceId);
        }

        // The file comes back (the folder finished syncing, the profile is
        // readable again): the same device, as if nothing had happened.
        await File.WriteAllTextAsync(file, intact);
        using (var device = await ClientDevice.SignInAsync(_factory, "anna", _directory))
        {
            Assert.True(device.E2ee.IsReady);
            Assert.Equal(KeyStoreProblem.None, device.E2ee.KeyStoreProblem);
            Assert.Equal(enrolled, device.E2ee.DeviceId);
        }
    }

    [Fact]
    public async Task A_New_Key_Store_Is_Only_Started_On_Request_And_Keeps_The_Old_File()
    {
        await _factory.RegisterFirstAdminAsync("anna");
        Guid? enrolled;
        using (var device = await ClientDevice.SignInAsync(_factory, "anna", _directory))
        {
            enrolled = device.E2ee.DeviceId;
        }

        var file = Path.Combine(_directory, "device-keys.json");
        await File.WriteAllTextAsync(file, "{ not the key store any more");

        using var again = await ClientDevice.SignInAsync(_factory, "anna", _directory);
        Assert.Equal(KeyStoreProblem.Unreadable, again.E2ee.KeyStoreProblem);

        var kept = await again.E2ee.ResetKeyStoreAsync();

        Assert.NotNull(kept);
        Assert.Equal("{ not the key store any more", await File.ReadAllTextAsync(kept));
        Assert.True(again.E2ee.IsReady);
        Assert.Equal(KeyStoreProblem.None, again.E2ee.KeyStoreProblem);
        Assert.NotEqual(enrolled, again.E2ee.DeviceId);
        Assert.Equal(2, (await again.Api.GetMyDeviceKeysAsync()).Count);
    }

    [Fact]
    public async Task A_Key_Store_That_Cannot_Be_Written_Enrols_No_Device()
    {
        await _factory.RegisterFirstAdminAsync("anna");
        Directory.CreateDirectory(_directory);
        // Something in the way of the temporary file (in the field: a full
        // disk, a read-only profile).
        var blocker = Path.Combine(_directory, "device-keys.json.tmp");
        Directory.CreateDirectory(blocker);
        await File.WriteAllTextAsync(Path.Combine(blocker, "in-the-way"), string.Empty);

        using var device = await ClientDevice.SignInAsync(_factory, "anna", _directory);

        // A key that is gone when the client exits must not be handed out:
        // nobody could read what is sent to it.
        Assert.False(device.E2ee.IsReady);
        Assert.Equal(KeyStoreProblem.NotWritable, device.E2ee.KeyStoreProblem);
        Assert.Empty(await device.Api.GetMyDeviceKeysAsync());
    }

    [Fact]
    public async Task The_Key_Store_Opens_Only_With_The_Key_From_The_Keychain()
    {
        await _factory.RegisterFirstAdminAsync("anna");
        Guid? enrolled;
        using (var device = await ClientDevice.SignInAsync(_factory, "anna", _directory))
        {
            Assert.True(device.E2ee.IsReady);
            Assert.Equal(TestKeychain.Shared.Name, device.E2ee.Keychain);
            enrolled = device.E2ee.DeviceId;
        }

        // Only ciphertext on disk: not even the names of the keys.
        var file = Path.Combine(_directory, "device-keys.json");
        var sealedStore = await File.ReadAllTextAsync(file);
        Assert.Contains(ProtectedFiles.Keychain, sealedStore, StringComparison.Ordinal);
        Assert.DoesNotContain("PrivateKey", sealedStore, StringComparison.OrdinalIgnoreCase);

        // The keychain entry is gone: the file is reported and left alone,
        // as any file that cannot be read. (The first device may still save
        // what it queued, under its own key; never another device under another.)
        var name = ProtectedFiles.KeyName(_directory);
        var key = TestKeychain.Shared.Take(name)!;
        using (var device = await ClientDevice.SignInAsync(_factory, "anna", _directory))
        {
            Assert.False(device.E2ee.IsReady);
            Assert.Equal(KeyStoreProblem.Unreadable, device.E2ee.KeyStoreProblem);
            Assert.NotNull(OpenStore(file, key));
        }

        // Back in the keychain, but locked at the start: the same, until it opens.
        TestKeychain.Shared.Put(name, key);
        TestKeychain.Shared.Locked = true;
        try
        {
            using var device = await ClientDevice.SignInAsync(_factory, "anna", _directory);
            Assert.Equal(KeyStoreProblem.Unreadable, device.E2ee.KeyStoreProblem);
            Assert.NotNull(OpenStore(file, key));

            TestKeychain.Shared.Locked = false;
            await device.E2ee.InitializeAsync();
            Assert.True(device.E2ee.IsReady);
            Assert.Equal(KeyStoreProblem.None, device.E2ee.KeyStoreProblem);
            Assert.Equal(enrolled, device.E2ee.DeviceId);
        }
        finally
        {
            TestKeychain.Shared.Locked = false;
        }
    }

    [Fact]
    public async Task A_Key_Store_Written_Without_A_Keychain_Is_Sealed_At_The_Next_Start()
    {
        await _factory.RegisterFirstAdminAsync("anna");
        var file = Path.Combine(_directory, "device-keys.json");
        Guid? enrolled;
        // A system without a keychain: the store is written as it is.
        using (var device = await ClientDevice.SignInAsync(_factory, "anna", _directory, withoutKeychain: true))
        {
            Assert.Null(device.E2ee.Keychain);
            enrolled = device.E2ee.DeviceId;
            Assert.Contains(ProtectedFiles.Plain, await File.ReadAllTextAsync(file), StringComparison.Ordinal);
        }

        // The next start has one: the same device, its store sealed at once.
        using (var device = await ClientDevice.SignInAsync(_factory, "anna", _directory))
        {
            Assert.True(device.E2ee.IsReady);
            Assert.Equal(enrolled, device.E2ee.DeviceId);
            Assert.NotNull(OpenStore(file, TestKeychain.Shared.GetOrCreateKey(ProtectedFiles.KeyName(_directory))!));
        }
    }

    /// <summary>The content of the key store file, opened with <paramref name="key"/>; null if that key does not open it.</summary>
    private static string? OpenStore(string file, byte[] key)
    {
        using var envelope = System.Text.Json.JsonDocument.Parse(File.ReadAllText(file));
        return envelope.RootElement.GetProperty("Protection").GetString() == ProtectedFiles.Keychain
            ? SealedFile.Open(key, envelope.RootElement.GetProperty("Payload").GetString()!, E2eeService.StorePurpose)
            : null;
    }
}
