using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace Inferno.Client.Services.Keychain;

/// <summary>
/// macOS: the key lies in the user's login Keychain as a generic password
/// (service "Inferno"). The Keychain is unlocked with the user's login, and
/// another program has to be allowed by the user to read the entry. (The
/// login Keychain is a file on this Mac and is not synced; the accessibility
/// classes of the data protection Keychain need a signed app with
/// entitlements and do not apply to it.)
/// </summary>
[SupportedOSPlatform("macos")]
public sealed class MacKeychainProtector : IDeviceKeyProtector
{
    private const string Security = "/System/Library/Frameworks/Security.framework/Security";
    private const string CoreFoundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    private const string Service = "Inferno";
    private const int ErrSecSuccess = 0;
    private const int ErrSecItemNotFound = -25300;
    private const uint KCFStringEncodingUtf8 = 0x08000100;

    private readonly IntPtr _class;
    private readonly IntPtr _genericPassword;
    private readonly IntPtr _service;
    private readonly IntPtr _account;
    private readonly IntPtr _valueData;
    private readonly IntPtr _returnData;
    private readonly IntPtr _matchLimit;
    private readonly IntPtr _matchLimitOne;
    private readonly IntPtr _true;
    private readonly IntPtr _keyCallbacks;
    private readonly IntPtr _valueCallbacks;

    private MacKeychainProtector(IntPtr security, IntPtr coreFoundation)
    {
        IntPtr Constant(IntPtr library, string name) => Marshal.ReadIntPtr(NativeLibrary.GetExport(library, name));
        _class = Constant(security, "kSecClass");
        _genericPassword = Constant(security, "kSecClassGenericPassword");
        _service = Constant(security, "kSecAttrService");
        _account = Constant(security, "kSecAttrAccount");
        _valueData = Constant(security, "kSecValueData");
        _returnData = Constant(security, "kSecReturnData");
        _matchLimit = Constant(security, "kSecMatchLimit");
        _matchLimitOne = Constant(security, "kSecMatchLimitOne");
        _true = Constant(coreFoundation, "kCFBooleanTrue");
        _keyCallbacks = NativeLibrary.GetExport(coreFoundation, "kCFTypeDictionaryKeyCallBacks");
        _valueCallbacks = NativeLibrary.GetExport(coreFoundation, "kCFTypeDictionaryValueCallBacks");
    }

    public string Name => "macOS Keychain";

    public static MacKeychainProtector? TryCreate()
    {
        try
        {
            return new MacKeychainProtector(NativeLibrary.Load(Security), NativeLibrary.Load(CoreFoundation));
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException)
        {
            ClientLog.Warning(exception, "The macOS Keychain could not be reached.");
            return null;
        }
    }

    public byte[]? GetOrCreateKey(string name)
    {
        var found = Lookup(name, out var status);
        if (found is { Length: 32 })
        {
            return found;
        }

        if (status != ErrSecItemNotFound)
        {
            ClientLog.Warning("The Keychain refused to read the device key {Name} (status {Status}).", name, status);
            return null;
        }

        var created = DeviceKeyProtector.NewKey();
        return Add(name, created) ? created : null;
    }

    public void DeleteKey(string name)
    {
        using var query = new CfScope();
        var dictionary = Dictionary(query, (_class, _genericPassword), (_service, query.String(Service)), (_account, query.String(name)));
        _ = SecItemDelete(dictionary);
    }

    private byte[]? Lookup(string name, out int status)
    {
        using var query = new CfScope();
        var dictionary = Dictionary(
            query,
            (_class, _genericPassword),
            (_service, query.String(Service)),
            (_account, query.String(name)),
            (_returnData, _true),
            (_matchLimit, _matchLimitOne));
        status = SecItemCopyMatching(dictionary, out var result);
        if (status != ErrSecSuccess || result == IntPtr.Zero)
        {
            return null;
        }

        try
        {
            var length = (int)CFDataGetLength(result);
            var bytes = new byte[length];
            Marshal.Copy(CFDataGetBytePtr(result), bytes, 0, length);
            return bytes;
        }
        finally
        {
            CFRelease(result);
        }
    }

    private bool Add(string name, byte[] key)
    {
        using var query = new CfScope();
        var dictionary = Dictionary(
            query,
            (_class, _genericPassword),
            (_service, query.String(Service)),
            (_account, query.String(name)),
            (_valueData, query.Data(key)));
        var status = SecItemAdd(dictionary, IntPtr.Zero);
        if (status != ErrSecSuccess)
        {
            ClientLog.Warning("The Keychain refused to store the device key {Name} (status {Status}).", name, status);
        }

        return status == ErrSecSuccess;
    }

    private IntPtr Dictionary(CfScope scope, params (IntPtr Key, IntPtr Value)[] entries)
    {
        var keys = entries.Select(entry => entry.Key).ToArray();
        var values = entries.Select(entry => entry.Value).ToArray();
        return scope.Own(CFDictionaryCreate(IntPtr.Zero, keys, values, entries.Length, _keyCallbacks, _valueCallbacks));
    }

    /// <summary>Core Foundation objects created for one call, released together.</summary>
    private sealed class CfScope : IDisposable
    {
        private readonly List<IntPtr> _owned = [];

        public IntPtr Own(IntPtr value)
        {
            _owned.Add(value);
            return value;
        }

        public IntPtr String(string value) =>
            Own(CFStringCreateWithCString(IntPtr.Zero, Encoding.UTF8.GetBytes(value + "\0"), KCFStringEncodingUtf8));

        public IntPtr Data(byte[] value) => Own(CFDataCreate(IntPtr.Zero, value, value.Length));

        public void Dispose()
        {
            foreach (var value in _owned.Where(value => value != IntPtr.Zero))
            {
                CFRelease(value);
            }
        }
    }

    [DllImport(Security)]
    private static extern int SecItemAdd(IntPtr attributes, IntPtr result);

    [DllImport(Security)]
    private static extern int SecItemCopyMatching(IntPtr query, out IntPtr result);

    [DllImport(Security)]
    private static extern int SecItemDelete(IntPtr query);

    [DllImport(CoreFoundation)]
    private static extern IntPtr CFDictionaryCreate(
        IntPtr allocator,
        IntPtr[] keys,
        IntPtr[] values,
        nint count,
        IntPtr keyCallbacks,
        IntPtr valueCallbacks);

    [DllImport(CoreFoundation)]
    private static extern IntPtr CFStringCreateWithCString(IntPtr allocator, byte[] value, uint encoding);

    [DllImport(CoreFoundation)]
    private static extern IntPtr CFDataCreate(IntPtr allocator, byte[] bytes, nint length);

    [DllImport(CoreFoundation)]
    private static extern IntPtr CFDataGetBytePtr(IntPtr data);

    [DllImport(CoreFoundation)]
    private static extern nint CFDataGetLength(IntPtr data);

    [DllImport(CoreFoundation)]
    private static extern void CFRelease(IntPtr value);
}
