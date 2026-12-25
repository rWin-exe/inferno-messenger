namespace Inferno.Client.Models;

/// <summary>
/// The order of the phone's chat list: favorites first, then conversations
/// with unread messages, then the rest; within each, the newest message
/// first. Rooms without any message come last, in the server's order.
/// </summary>
public static class ChatListOrder
{
    public static List<object> Sort(IEnumerable<RoomItemViewModel> rooms, IEnumerable<WhisperItemViewModel> whispers) =>
        rooms.Select(room => new Entry(room, room.IsFavorite, room.HasUnread, room.NewestMessageAt, room.Position))
            .Concat(whispers.Select(whisper => new Entry(whisper, whisper.IsFavorite, whisper.HasUnread, whisper.NewestMessageAt, int.MaxValue)))
            .OrderByDescending(entry => entry.IsFavorite)
            .ThenByDescending(entry => entry.HasUnread)
            .ThenByDescending(entry => entry.NewestMessageAt ?? DateTimeOffset.MinValue)
            .ThenBy(entry => entry.Position)
            .Select(entry => entry.Item)
            .ToList();

    private sealed record Entry(object Item, bool IsFavorite, bool HasUnread, DateTimeOffset? NewestMessageAt, int Position);
}
