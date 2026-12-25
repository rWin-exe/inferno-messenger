using System.Security.Cryptography;
using System.Text;
using Inferno.Client.Services;
using Inferno.Client.Services.Keychain;
using Inferno.Testing;
using Xunit;

namespace Inferno.Tests;

/// <summary>
/// The files with secrets (key store, session, drafts) hold only ciphertext;
/// the key lies in the system keychain. Where there is none they are written
/// as they are, and a keychain that gives no key is never a reason to write
/// them unsealed.
/// </summary>
[Collection(ClientConfigDirectoryCollection.Name)]
public sealed class KeychainTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"inferno-keychain-{Guid.NewGuid():N}");
    private readonly string? _previous = Environment.GetEnvironmentVariable("INFERNO_CONFIG_DIR");

    public KeychainTests()
    {
        Directory.CreateDirectory(_directory);
        Environment.SetEnvironmentVariable("INFERNO_CONFIG_DIR", _directory);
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

    private string SessionFile => Path.Combine(_directory, "session.json");

    private string DraftsFile => Path.Combine(_directory, "drafts.json");

    [Fact]
    public void A_Sealed_File_Opens_Only_With_Its_Key_And_Purpose()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        var sealedContent = SealedFile.Seal(key, "the secret", "inferno-session");

        Assert.DoesNotContain("the secret", Encoding.UTF8.GetString(Convert.FromBase64String(sealedContent)), StringComparison.Ordinal);
        Assert.Equal("the secret", SealedFile.Open(key, sealedContent, "inferno-session"));
        Assert.Null(SealedFile.Open(key, sealedContent, "inferno-device-keys"));
        Assert.Null(SealedFile.Open(RandomNumberGenerator.GetBytes(32), sealedContent, "inferno-session"));
        var changed = Convert.FromBase64String(sealedContent);
        changed[^1] ^= 1;
        Assert.Null(SealedFile.Open(key, Convert.ToBase64String(changed), "inferno-session"));
        Assert.Null(SealedFile.Open(key, "not base64 at all", "inferno-session"));
    }

    [Fact]
    public void The_Session_Is_Sealed_With_The_Key_From_The_Keychain()
    {
        var keychain = new TestKeychain();
        new SessionStore(new AppPaths { KeyProtector = keychain }).Save(Session("refresh-secret"));

        var file = File.ReadAllText(SessionFile);
        Assert.DoesNotContain("refresh-secret", file, StringComparison.Ordinal);
        Assert.DoesNotContain("inferno.example", file, StringComparison.Ordinal);
        Assert.Equal("refresh-secret", new SessionStore(new AppPaths { KeyProtector = keychain }).Load()?.RefreshToken);

        // The file on another computer or account, whose keychain does not
        // hold the key: nothing to read.
        Assert.Null(new SessionStore(new AppPaths { KeyProtector = new TestKeychain() }).Load());
    }

    [Fact]
    public void A_Locked_Keychain_Keeps_The_Session_For_Later_And_Nothing_Is_Written_Unsealed()
    {
        var keychain = new TestKeychain();
        new SessionStore(new AppPaths { KeyProtector = keychain }).Save(Session("refresh-secret"));
        var saved = File.ReadAllText(SessionFile);

        keychain.Locked = true;
        Assert.Null(new SessionStore(new AppPaths { KeyProtector = keychain }).Load());
        // Still there for the next start with the keychain open.
        Assert.Equal(saved, File.ReadAllText(SessionFile));

        // A save while it is locked writes nothing in the clear; the previous
        // file, whose token the rotation has spent, goes as after any failed save.
        new SessionStore(new AppPaths { KeyProtector = keychain }).Save(Session("rotated-secret"));
        Assert.False(File.Exists(SessionFile));
        Assert.DoesNotContain(
            Directory.GetFiles(_directory),
            path => File.ReadAllText(path).Contains("rotated-secret", StringComparison.Ordinal));

        keychain.Locked = false;
        var store = new SessionStore(new AppPaths { KeyProtector = keychain });
        store.Save(Session("rotated-secret"));
        Assert.Equal("rotated-secret", store.Load()?.RefreshToken);
    }

    [Fact]
    public void Without_A_Keychain_The_Files_Are_Written_As_They_Are_Until_There_Is_One()
    {
        var plain = new SessionStore(new AppPaths { KeyProtector = null });
        plain.Save(Session("refresh-secret"));
        Assert.Contains("refresh-secret", File.ReadAllText(SessionFile), StringComparison.Ordinal);
        Assert.Equal("refresh-secret", plain.Load()?.RefreshToken);

        // With a keychain, the file is read once more and sealed right away.
        var keychain = new TestKeychain();
        var sealedStore = new SessionStore(new AppPaths { KeyProtector = keychain });
        Assert.Equal("refresh-secret", sealedStore.Load()?.RefreshToken);
        Assert.DoesNotContain("refresh-secret", File.ReadAllText(SessionFile), StringComparison.Ordinal);
        Assert.Equal("refresh-secret", sealedStore.Load()?.RefreshToken);

        // Drafts too.
        var plainSettings = new SettingsStore(new AppPaths { KeyProtector = null });
        var settings = plainSettings.Current.Clone();
        settings.Drafts["room:x"] = "draft-secret";
        plainSettings.Save(settings);
        Assert.Contains("draft-secret", File.ReadAllText(DraftsFile), StringComparison.Ordinal);
        Assert.Equal("draft-secret", new SettingsStore(new AppPaths { KeyProtector = keychain }).Current.Drafts["room:x"]);
        Assert.DoesNotContain("draft-secret", File.ReadAllText(DraftsFile), StringComparison.Ordinal);

        // A sealed file cannot be read without the keychain.
        Assert.Null(new SessionStore(new AppPaths { KeyProtector = null }).Load());
    }

    [Fact]
    public void The_Keychain_Is_Asked_Once_And_Again_Only_When_Its_Key_Does_Not_Open_A_File()
    {
        var keychain = new TestKeychain();
        var paths = new AppPaths { KeyProtector = keychain };
        var (protection, payload) = ProtectedFiles.Seal(paths, "content", "inferno-test");
        for (var round = 0; round < 5; round++)
        {
            _ = ProtectedFiles.Seal(paths, "content", "inferno-test");
            Assert.Equal("content", ProtectedFiles.Open(paths, protection, payload, "inferno-test"));
        }

        Assert.Equal(1, keychain.Requests);

        // Sealed under the key another run of the app has put in its place.
        var name = ProtectedFiles.KeyName(_directory);
        keychain.Take(name);
        var other = new AppPaths { KeyProtector = keychain };
        var (_, newer) = ProtectedFiles.Seal(other, "newer", "inferno-test");
        Assert.Equal("newer", ProtectedFiles.Open(paths, ProtectedFiles.Keychain, newer, "inferno-test"));
        Assert.Equal(3, keychain.Requests);
    }

    [Fact]
    public void Every_Configuration_Directory_Has_A_Key_Of_Its_Own()
    {
        var one = Path.Combine(Path.GetTempPath(), "inferno-one");
        Assert.NotEqual(ProtectedFiles.KeyName(one), ProtectedFiles.KeyName(Path.Combine(Path.GetTempPath(), "inferno-two")));
        Assert.Equal(ProtectedFiles.KeyName(one), ProtectedFiles.KeyName(one + Path.DirectorySeparatorChar));
    }

    [Fact]
    public void Drafts_Are_Sealed_Outside_The_Settings_And_Not_Written_Over_While_Locked()
    {
        var keychain = new TestKeychain();
        var store = new SettingsStore(new AppPaths { KeyProtector = keychain });
        var settings = store.Current.Clone();
        settings.Drafts["whisper:anna"] = "half-written secret";
        settings.Theme = "light";
        store.Save(settings);

        Assert.DoesNotContain("half-written", File.ReadAllText(Path.Combine(_directory, "settings.json")), StringComparison.Ordinal);
        Assert.DoesNotContain("half-written", File.ReadAllText(DraftsFile), StringComparison.Ordinal);
        var reloaded = new SettingsStore(new AppPaths { KeyProtector = keychain }).Current;
        Assert.Equal("half-written secret", reloaded.Drafts["whisper:anna"]);
        Assert.Equal("light", reloaded.Theme);

        // Locked at start: the app runs without the drafts and leaves them sealed as they are.
        keychain.Locked = true;
        var locked = new SettingsStore(new AppPaths { KeyProtector = keychain });
        Assert.Empty(locked.Current.Drafts);
        var sealedDrafts = File.ReadAllText(DraftsFile);
        locked.Save(locked.Current);
        Assert.Equal(sealedDrafts, File.ReadAllText(DraftsFile));

        // Every draft sent: the file goes.
        keychain.Locked = false;
        var open = new SettingsStore(new AppPaths { KeyProtector = keychain });
        var cleared = open.Current.Clone();
        cleared.Drafts.Clear();
        open.Save(cleared);
        Assert.False(File.Exists(DraftsFile));
    }

    [SecretServiceFact]
    public void The_Secret_Service_Keeps_The_Key()
    {
        Assert.True(OperatingSystem.IsLinux());
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        var protector = SecretServiceProtector.TryCreate();
        Assert.NotNull(protector);
        var name = $"test-{Guid.NewGuid():N}";
        try
        {
            var key = protector.GetOrCreateKey(name);
            Assert.Equal(32, key?.Length);
            Assert.Equal(key, protector.GetOrCreateKey(name));
            // Another run of the app finds the same key.
            Assert.Equal(key, SecretServiceProtector.TryCreate()!.GetOrCreateKey(name));

            protector.DeleteKey(name);
            var created = protector.GetOrCreateKey(name);
            Assert.Equal(32, created?.Length);
            Assert.NotEqual(key, created);
        }
        finally
        {
            protector.DeleteKey(name);
        }
    }

    [MacKeychainFact]
    public void The_macOS_Keychain_Keeps_The_Key()
    {
        Assert.True(OperatingSystem.IsMacOS());
        if (!OperatingSystem.IsMacOS())
        {
            return;
        }

        var protector = MacKeychainProtector.TryCreate();
        Assert.NotNull(protector);
        var name = $"test-{Guid.NewGuid():N}";
        try
        {
            var key = protector.GetOrCreateKey(name);
            Assert.Equal(32, key?.Length);
            Assert.Equal(key, protector.GetOrCreateKey(name));
            // Another run of the app finds the same key.
            Assert.Equal(key, MacKeychainProtector.TryCreate()!.GetOrCreateKey(name));

            protector.DeleteKey(name);
            var created = protector.GetOrCreateKey(name);
            Assert.Equal(32, created?.Length);
            Assert.NotEqual(key, created);
        }
        finally
        {
            protector.DeleteKey(name);
        }
    }

    private static PersistedSession Session(string refreshToken) => new()
    {
        ServerUrl = "https://inferno.example",
        Username = "ada",
        RefreshToken = refreshToken,
        RefreshTokenExpiresAt = DateTimeOffset.UtcNow.AddDays(30)
    };
}

/// <summary>
/// Runs only with a Secret Service of its own (CI starts one under
/// dbus-run-session): on a developer's desktop the test would write into
/// the real keyring.
/// </summary>
public sealed class SecretServiceFactAttribute : FactAttribute
{
    public SecretServiceFactAttribute()
    {
        if (!string.Equals(Environment.GetEnvironmentVariable("INFERNO_TEST_SECRET_SERVICE"), "1", StringComparison.Ordinal))
        {
            Skip = "Needs a Secret Service of its own: INFERNO_TEST_SECRET_SERVICE=1 under dbus-run-session.";
        }
    }
}

/// <summary>Runs only where the macOS login keychain is there to be used (the CI job on a Mac).</summary>
public sealed class MacKeychainFactAttribute : FactAttribute
{
    public MacKeychainFactAttribute()
    {
        if (!string.Equals(Environment.GetEnvironmentVariable("INFERNO_TEST_MAC_KEYCHAIN"), "1", StringComparison.Ordinal))
        {
            Skip = "Needs the macOS login keychain: INFERNO_TEST_MAC_KEYCHAIN=1 on a Mac.";
        }
    }
}
