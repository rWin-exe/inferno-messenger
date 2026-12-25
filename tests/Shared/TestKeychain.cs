using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using Inferno.Client.Services.Keychain;

namespace Inferno.Testing;

/// <summary>
/// A system keychain in memory. The tests use it instead of the real one,
/// which would otherwise collect an entry for every test directory (and on a
/// developer's desktop ask to be unlocked).
/// </summary>
internal sealed class TestKeychain : IDeviceKeyProtector
{
    private readonly ConcurrentDictionary<string, byte[]> _keys = new(StringComparer.Ordinal);
    private int _requests;

    /// <summary>The keychain every <see cref="Inferno.Client.Services.AppPaths"/> of the tests uses unless a test gives its own.</summary>
    public static TestKeychain Shared { get; } = new();

    public string Name => "Test-Schlüsselbund";

    /// <summary>Gives no key, as a locked keychain does.</summary>
    public bool Locked { get; set; }

    /// <summary>How often a key was asked for.</summary>
    public int Requests => Volatile.Read(ref _requests);

    public byte[]? GetOrCreateKey(string name)
    {
        Interlocked.Increment(ref _requests);
        return Locked ? null : (byte[])_keys.GetOrAdd(name, _ => RandomNumberGenerator.GetBytes(32)).Clone();
    }

    public void DeleteKey(string name) => _keys.TryRemove(name, out _);

    /// <summary>Takes the key out, as if the keychain entry had been deleted.</summary>
    public byte[]? Take(string name) => _keys.TryRemove(name, out var key) ? key : null;

    /// <summary>Puts a key back.</summary>
    public void Put(string name, byte[] key) => _keys[name] = key;
}

internal static class TestKeychainSetup
{
#pragma warning disable CA2255 // The tests are the application here: nothing may reach the real keychain.
    [ModuleInitializer]
#pragma warning restore CA2255
    internal static void UseTestKeychain() => DeviceKeyProtector.Current = TestKeychain.Shared;
}
