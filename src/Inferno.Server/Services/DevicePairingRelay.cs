using Inferno.Shared.Contracts;

namespace Inferno.Server.Services;

/// <summary>
/// Passes the steps of a device comparison from one device of an account to
/// another (<c>DevicePairingCrypto</c>). The server is not trusted with any
/// of it: what it changes or withholds shows as two different codes, or as
/// none. In memory only and short-lived; a comparison takes a minute, with
/// both devices in the owner's hands.
/// </summary>
public sealed class DevicePairingRelay(TimeProvider timeProvider)
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);
    public const int MaxPerAccount = 32;

    private readonly Lock _gate = new();
    private readonly Dictionary<Guid, List<(Guid Target, DevicePairingMessageDto Message)>> _byUser = [];

    public void Put(Guid userId, DevicePairingMessageRequest request)
    {
        var now = timeProvider.GetUtcNow();
        lock (_gate)
        {
            if (!_byUser.TryGetValue(userId, out var list))
            {
                _byUser[userId] = list = [];
            }

            list.RemoveAll(item => now - item.Message.CreatedAt > Lifetime);
            list.Add((request.TargetDeviceId, new DevicePairingMessageDto(request.FromDeviceId, request.Payload, now)));
            if (list.Count > MaxPerAccount)
            {
                list.RemoveRange(0, list.Count - MaxPerAccount);
            }
        }
    }

    /// <summary>The messages for <paramref name="targetDeviceId"/>, oldest first; they are handed out once.</summary>
    public IReadOnlyList<DevicePairingMessageDto> Take(Guid userId, Guid targetDeviceId)
    {
        var now = timeProvider.GetUtcNow();
        lock (_gate)
        {
            if (!_byUser.TryGetValue(userId, out var list))
            {
                return [];
            }

            var found = list
                .Where(item => item.Target == targetDeviceId && now - item.Message.CreatedAt <= Lifetime)
                .Select(item => item.Message)
                .ToArray();
            list.RemoveAll(item => item.Target == targetDeviceId || now - item.Message.CreatedAt > Lifetime);
            if (list.Count == 0)
            {
                _byUser.Remove(userId);
            }

            return found;
        }
    }
}
