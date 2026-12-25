using Inferno.Shared.Contracts;

namespace Inferno.Server.Services;

/// <summary>
/// Identity keys one device of an account handed to another, wrapped for the
/// receiving device (opaque to the server), until that device fetches them.
/// In memory only: a transfer is meant to be picked up within minutes, and a
/// lost one is simply offered again.
/// </summary>
public sealed class IdentityTransferStore(TimeProvider timeProvider)
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromHours(1);
    public const int MaxPerAccount = 8;

    private readonly Lock _gate = new();
    private readonly Dictionary<Guid, List<(Guid Target, IdentityTransferDto Transfer)>> _byUser = [];

    public void Put(Guid userId, IdentityTransferRequest request)
    {
        var now = timeProvider.GetUtcNow();
        lock (_gate)
        {
            if (!_byUser.TryGetValue(userId, out var list))
            {
                _byUser[userId] = list = [];
            }

            list.RemoveAll(item => now - item.Transfer.CreatedAt > Lifetime ||
                                   (item.Target == request.TargetDeviceId && item.Transfer.FromDeviceId == request.FromDeviceId));
            list.Add((request.TargetDeviceId, new IdentityTransferDto(request.FromDeviceId, request.Envelope, now, request.Proof)));
            if (list.Count > MaxPerAccount)
            {
                list.RemoveRange(0, list.Count - MaxPerAccount);
            }
        }
    }

    /// <summary>The transfers for <paramref name="targetDeviceId"/>; they are handed out once.</summary>
    public IReadOnlyList<IdentityTransferDto> Take(Guid userId, Guid targetDeviceId)
    {
        var now = timeProvider.GetUtcNow();
        lock (_gate)
        {
            if (!_byUser.TryGetValue(userId, out var list))
            {
                return [];
            }

            var found = list
                .Where(item => item.Target == targetDeviceId && now - item.Transfer.CreatedAt <= Lifetime)
                .Select(item => item.Transfer)
                .ToArray();
            list.RemoveAll(item => item.Target == targetDeviceId || now - item.Transfer.CreatedAt > Lifetime);
            if (list.Count == 0)
            {
                _byUser.Remove(userId);
            }

            return found;
        }
    }
}
