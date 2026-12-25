using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Inferno.Client.Services.Keychain;

/// <summary>
/// Linux: the key lies in the desktop's Secret Service (GNOME Keyring,
/// KWallet with its Secret Service bridge, KeePassXC), reached through
/// libsecret. The keyring is unlocked with the user's login and is not a
/// file another program can simply read.
/// </summary>
[SupportedOSPlatform("linux")]
public sealed class SecretServiceProtector : IDeviceKeyProtector
{
    private const string LibSecret = "libsecret-1.so.0";
    private const string LibGlib = "libglib-2.0.so.0";
    private const string SchemaName = "org.inferno.DeviceKey";
    private const string AttributeName = "name";

    // SecretSchema: name, flags, 32 attributes (name, type), reserved int, 7 reserved pointers.
    private static readonly int SchemaSize = IntPtr.Size * 2 + 32 * IntPtr.Size * 2 + IntPtr.Size + 7 * IntPtr.Size;

    private readonly IntPtr _schema;
    private readonly IntPtr _attributeName;
    private readonly IntPtr _hashFunction;
    private readonly IntPtr _equalFunction;

    private SecretServiceProtector(IntPtr hashFunction, IntPtr equalFunction)
    {
        _hashFunction = hashFunction;
        _equalFunction = equalFunction;
        _schema = Marshal.AllocHGlobal(SchemaSize);
        for (var offset = 0; offset < SchemaSize; offset++)
        {
            Marshal.WriteByte(_schema, offset, 0);
        }

        Marshal.WriteIntPtr(_schema, 0, Marshal.StringToCoTaskMemUTF8(SchemaName));
        // flags = SECRET_SCHEMA_NONE (0); attribute 0 = ("name", SECRET_SCHEMA_ATTRIBUTE_STRING = 0).
        _attributeName = Marshal.StringToCoTaskMemUTF8(AttributeName);
        Marshal.WriteIntPtr(_schema, IntPtr.Size * 2, _attributeName);
    }

    public string Name => "Secret Service";

    /// <summary>The Secret Service, or null if libsecret is missing or no service answers.</summary>
    public static SecretServiceProtector? TryCreate()
    {
        try
        {
            var glib = NativeLibrary.Load(LibGlib);
            var protector = new SecretServiceProtector(
                NativeLibrary.GetExport(glib, "g_str_hash"),
                NativeLibrary.GetExport(glib, "g_str_equal"));
            return protector.IsReachable() ? protector : null;
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException)
        {
            ClientLog.Information("No Secret Service library on this system ({Message}).", exception.Message);
            return null;
        }
    }

    public byte[]? GetOrCreateKey(string name)
    {
        if (Lookup(name, out var failed) is { } stored)
        {
            try
            {
                var key = Convert.FromBase64String(stored);
                return key.Length == 32 ? key : null;
            }
            catch (FormatException)
            {
                return null;
            }
        }

        if (failed)
        {
            return null;
        }

        var created = DeviceKeyProtector.NewKey();
        return Store(name, Convert.ToBase64String(created)) ? created : null;
    }

    public void DeleteKey(string name)
    {
        var (attributes, value) = Attributes(name);
        try
        {
            secret_password_clearv_sync(_schema, attributes, IntPtr.Zero, out var error);
            FreeError(error, "remove");
        }
        finally
        {
            Free(attributes, value);
        }
    }

    /// <summary>Whether a Secret Service answers (a lookup of nothing either finds nothing or fails).</summary>
    private bool IsReachable()
    {
        _ = Lookup("inferno-probe", out var failed);
        return !failed;
    }

    private string? Lookup(string name, out bool failed)
    {
        var (attributes, value) = Attributes(name);
        try
        {
            var password = secret_password_lookupv_sync(_schema, attributes, IntPtr.Zero, out var error);
            failed = FreeError(error, "read");
            if (password == IntPtr.Zero)
            {
                return null;
            }

            try
            {
                return Marshal.PtrToStringUTF8(password);
            }
            finally
            {
                secret_password_free(password);
            }
        }
        finally
        {
            Free(attributes, value);
        }
    }

    private bool Store(string name, string secret)
    {
        var (attributes, value) = Attributes(name);
        var password = Marshal.StringToCoTaskMemUTF8(secret);
        try
        {
            var stored = secret_password_storev_sync(
                _schema, attributes, IntPtr.Zero, $"Inferno: {name}", password, IntPtr.Zero, out var error);
            return !FreeError(error, "store") && stored;
        }
        finally
        {
            Marshal.ZeroFreeCoTaskMemUTF8(password);
            Free(attributes, value);
        }
    }

    /// <summary>A GHashTable with the one attribute that names the entry; <see cref="Free"/> releases both.</summary>
    private (IntPtr Table, IntPtr Value) Attributes(string name)
    {
        var table = g_hash_table_new(_hashFunction, _equalFunction);
        var value = Marshal.StringToCoTaskMemUTF8(name);
        g_hash_table_insert(table, _attributeName, value);
        return (table, value);
    }

    /// <summary>The table owns neither key nor value (no destroy functions): the value is freed here.</summary>
    private static void Free(IntPtr table, IntPtr value)
    {
        g_hash_table_unref(table);
        Marshal.FreeCoTaskMem(value);
    }

    /// <summary>Logs and frees a GError; true if there was one.</summary>
    private static bool FreeError(IntPtr error, string action)
    {
        if (error == IntPtr.Zero)
        {
            return false;
        }

        // GError: GQuark domain (uint32), gint code, gchar* message.
        var message = Marshal.PtrToStringUTF8(Marshal.ReadIntPtr(error, 8));
        ClientLog.Warning("The Secret Service could not {Action} the device key: {Message}", action, message);
        g_error_free(error);
        return true;
    }

    [DllImport(LibSecret)]
    private static extern IntPtr secret_password_lookupv_sync(IntPtr schema, IntPtr attributes, IntPtr cancellable, out IntPtr error);

    [DllImport(LibSecret)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool secret_password_storev_sync(
        IntPtr schema,
        IntPtr attributes,
        IntPtr collection,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string label,
        IntPtr password,
        IntPtr cancellable,
        out IntPtr error);

    [DllImport(LibSecret)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool secret_password_clearv_sync(IntPtr schema, IntPtr attributes, IntPtr cancellable, out IntPtr error);

    [DllImport(LibSecret)]
    private static extern void secret_password_free(IntPtr password);

    [DllImport(LibGlib)]
    private static extern IntPtr g_hash_table_new(IntPtr hashFunction, IntPtr equalFunction);

    [DllImport(LibGlib)]
    private static extern void g_hash_table_insert(IntPtr table, IntPtr key, IntPtr value);

    [DllImport(LibGlib)]
    private static extern void g_hash_table_unref(IntPtr table);

    [DllImport(LibGlib)]
    private static extern void g_error_free(IntPtr error);
}
