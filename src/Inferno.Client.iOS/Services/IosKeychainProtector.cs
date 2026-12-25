using Foundation;
using Inferno.Client.Services.Keychain;
using Security;

namespace Inferno.Client.Services;

/// <summary>
/// iOS: the device key lies in the app's Keychain, readable only after the
/// phone was unlocked once since it started, and never moved to another
/// phone (no iCloud Keychain, no backup restore onto another device).
/// </summary>
public sealed class IosKeychainProtector : IDeviceKeyProtector
{
    private const string Service = "Inferno";

    public string Name => "iOS Keychain";

    public byte[]? GetOrCreateKey(string name)
    {
        var query = new SecRecord(SecKind.GenericPassword) { Service = Service, Account = name };
        var found = SecKeyChain.QueryAsData(query, false, out var status);
        if (status == SecStatusCode.Success && found is { Length: 32 })
        {
            return found.ToArray();
        }

        if (status != SecStatusCode.ItemNotFound)
        {
            ClientLog.Warning("The Keychain refused to read the device key {Name} ({Status}).", name, status);
            return null;
        }

        var created = DeviceKeyProtector.NewKey();
        var added = SecKeyChain.Add(new SecRecord(SecKind.GenericPassword)
        {
            Service = Service,
            Account = name,
            ValueData = NSData.FromArray(created),
            Accessible = SecAccessible.AfterFirstUnlockThisDeviceOnly
        });
        if (added != SecStatusCode.Success)
        {
            ClientLog.Warning("The Keychain refused to store the device key {Name} ({Status}).", name, added);
            return null;
        }

        return created;
    }

    public void DeleteKey(string name) =>
        _ = SecKeyChain.Remove(new SecRecord(SecKind.GenericPassword) { Service = Service, Account = name });
}
