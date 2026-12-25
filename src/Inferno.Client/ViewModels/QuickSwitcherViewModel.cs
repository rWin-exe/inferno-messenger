using System.Collections.ObjectModel;
using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Inferno.Client.Localization;
using Inferno.Client.Models;

namespace Inferno.Client.ViewModels;

/// <summary>One conversation the quick switcher offers.</summary>
public sealed class QuickSwitchItem(string title, string subtitle, QuickSwitchKind kind, int unread, ICommand open)
{
    public string Title { get; } = title;
    public string Subtitle { get; } = subtitle;
    public QuickSwitchKind Kind { get; } = kind;
    public int Unread { get; } = unread;
    public ICommand Open { get; } = open;

    public bool IsRoom => Kind == QuickSwitchKind.Room;
    public bool IsPrivateRoom => Kind == QuickSwitchKind.PrivateRoom;
    public bool IsWhisper => Kind == QuickSwitchKind.Whisper;
    public bool HasUnread => Unread > 0;
    public string UnreadBadge => Unread > 99 ? "99+" : Unread.ToString(System.Globalization.CultureInfo.CurrentCulture);
}

public enum QuickSwitchKind
{
    Room,
    PrivateRoom,
    Whisper
}

/// <summary>
/// Jump to a room or whisper by typing part of its name (Ctrl+K). Without
/// a query, conversations with unread messages come first; with one, names
/// that start with it come before names that only contain it.
/// </summary>
public sealed partial class QuickSwitcherViewModel : ObservableObject
{
    private readonly IReadOnlyList<QuickSwitchItem> _all;

    public QuickSwitcherViewModel(IEnumerable<RoomItemViewModel> rooms, IEnumerable<WhisperItemViewModel> whispers)
    {
        var items = new List<QuickSwitchItem>();
        foreach (var room in rooms)
        {
            items.Add(new QuickSwitchItem(
                room.Name,
                room.IsPrivate ? AppLocalization.Translate("Privater Raum") : AppLocalization.Translate("Raum"),
                room.IsPrivate ? QuickSwitchKind.PrivateRoom : QuickSwitchKind.Room,
                room.UnreadCount,
                room.SelectCommand));
        }

        foreach (var whisper in whispers)
        {
            items.Add(new QuickSwitchItem(
                whisper.DisplayName,
                "@" + whisper.Username,
                QuickSwitchKind.Whisper,
                whisper.UnreadCount,
                whisper.SelectCommand));
        }

        _all = items;
        Refresh();
    }

    /// <summary>Raised once a conversation was opened: the switcher closes.</summary>
    public event Action? Opened;

    [ObservableProperty]
    public partial string Query { get; set; } = string.Empty;

    [ObservableProperty]
    public partial int SelectedIndex { get; set; } = -1;

    public ObservableCollection<QuickSwitchItem> Results { get; } = [];

    public bool HasResults => Results.Count > 0;

    partial void OnQueryChanged(string value) => Refresh();

    /// <summary>Moves the selection by <paramref name="step"/>, wrapping around.</summary>
    public void Move(int step)
    {
        if (Results.Count == 0)
        {
            return;
        }

        var next = (SelectedIndex + step) % Results.Count;
        SelectedIndex = next < 0 ? next + Results.Count : next;
    }

    [RelayCommand]
    private void OpenSelected()
    {
        if (SelectedIndex >= 0 && SelectedIndex < Results.Count)
        {
            Open(Results[SelectedIndex]);
        }
    }

    [RelayCommand]
    private void Open(QuickSwitchItem? item)
    {
        if (item is null || !item.Open.CanExecute(null))
        {
            return;
        }

        item.Open.Execute(null);
        Opened?.Invoke();
    }

    private void Refresh()
    {
        var query = Query.Trim();
        IEnumerable<QuickSwitchItem> matches;
        if (query.Length == 0)
        {
            matches = _all
                .OrderByDescending(item => item.HasUnread)
                .ThenBy(item => item.Kind == QuickSwitchKind.Whisper)
                .ThenBy(item => item.Title, StringComparer.CurrentCultureIgnoreCase);
        }
        else
        {
            matches = _all
                .Select(item => (Item: item, Rank: Rank(item, query)))
                .Where(match => match.Rank > 0)
                .OrderByDescending(match => match.Rank)
                .ThenByDescending(match => match.Item.HasUnread)
                .ThenBy(match => match.Item.Title, StringComparer.CurrentCultureIgnoreCase)
                .Select(match => match.Item);
        }

        Results.Clear();
        foreach (var item in matches)
        {
            Results.Add(item);
        }

        SelectedIndex = Results.Count > 0 ? 0 : -1;
        OnPropertyChanged(nameof(HasResults));
    }

    private static int Rank(QuickSwitchItem item, string query)
    {
        const StringComparison ignoreCase = StringComparison.CurrentCultureIgnoreCase;
        if (item.Title.StartsWith(query, ignoreCase))
        {
            return 3;
        }

        if (item.Title.Contains(query, ignoreCase))
        {
            return 2;
        }

        return item.Kind == QuickSwitchKind.Whisper && item.Subtitle.Contains(query, ignoreCase) ? 1 : 0;
    }
}
