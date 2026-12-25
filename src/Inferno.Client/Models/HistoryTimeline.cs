using System.Collections.ObjectModel;
using System.Collections.Specialized;

namespace Inferno.Client.Models;

/// <summary>
/// What the history of the open conversation shows, in order: its messages
/// as <see cref="Messages"/> holds them (that collection stays the record of
/// the messages; this one is only read), and between them the changes of
/// the disappearing-message timer (<see cref="TimerChangeViewModel"/>).
/// <para>
/// A line goes after the newest message sent at or before its time. Before
/// the first loaded message it shows only once the start of the history is
/// reached (<see cref="HasOlder"/> false): older messages it belongs after
/// may still come. After the last one it shows while nothing newer waits to
/// be loaded (<see cref="HasNewer"/> false). Day dividers belong to the
/// messages, so a line placed before a message never stands under the
/// divider of that message's later day; where a line stands among the
/// messages of another day than its own, it names its day
/// (<see cref="TimerChangeViewModel.PlaceAmong"/>).
/// </para>
/// <para>
/// <see cref="Items"/> follows every change of <see cref="Messages"/> and of
/// the lines. Only the part between what stays at its start and at its end
/// is replaced: a message added at the end, a page of older ones put in
/// front one by one, or one removed are single inserts and removals for the
/// view, which keeps its other items. Only when most of it goes (the list
/// cleared for another conversation) does it start over.
/// </para>
/// </summary>
public sealed class HistoryTimeline
{
    private readonly ObservableCollection<object> _items = [];
    private readonly List<TimerChangeViewModel> _lines = [];
    private ObservableCollection<MessageViewModel>? _messages;
    private bool _hasOlder;
    private bool _hasNewer;

    public HistoryTimeline()
    {
        Items = new ReadOnlyObservableCollection<object>(_items);
    }

    /// <summary>Messages and lines in the order the history shows them.</summary>
    public ReadOnlyObservableCollection<object> Items { get; }

    /// <summary>The lines of the conversation, oldest first, shown or waiting for their place.</summary>
    public IReadOnlyList<TimerChangeViewModel> Lines => _lines;

    public ObservableCollection<MessageViewModel>? Messages
    {
        get => _messages;
        set
        {
            if (ReferenceEquals(_messages, value))
            {
                return;
            }

            if (_messages is not null)
            {
                _messages.CollectionChanged -= OnMessagesChanged;
            }

            _messages = value;
            if (_messages is not null)
            {
                _messages.CollectionChanged += OnMessagesChanged;
            }

            Sync();
        }
    }

    /// <summary>Older messages exist than the first one loaded: lines before it wait.</summary>
    public bool HasOlder
    {
        get => _hasOlder;
        set
        {
            if (_hasOlder != value)
            {
                _hasOlder = value;
                Sync();
            }
        }
    }

    /// <summary>Newer messages exist than the last one loaded: lines after it wait.</summary>
    public bool HasNewer
    {
        get => _hasNewer;
        set
        {
            if (_hasNewer != value)
            {
                _hasNewer = value;
                Sync();
            }
        }
    }

    /// <summary>Whether a line for this change (the same member at the same moment) is there.</summary>
    public bool Contains(Guid setByUserId, DateTimeOffset setAt) =>
        _lines.Any(line => line.SetByUserId == setByUserId && line.SetAt == setAt);

    /// <summary>Adds a line, unless one for the same change is there.</summary>
    /// <returns>Whether it was added.</returns>
    public bool AddLine(TimerChangeViewModel line) => AddLines([line]) == 1;

    /// <summary>Adds lines, each unless one for the same change is there.</summary>
    /// <returns>How many were added.</returns>
    public int AddLines(IEnumerable<TimerChangeViewModel> lines)
    {
        var added = 0;
        foreach (var line in lines)
        {
            if (_lines.Any(known => known.IsSameChange(line)))
            {
                continue;
            }

            // Oldest first; of two at the same moment, the order is fixed.
            var index = _lines.Count;
            while (index > 0 && Compare(_lines[index - 1], line) > 0)
            {
                index--;
            }

            _lines.Insert(index, line);
            added++;
        }

        if (added > 0)
        {
            Sync();
        }

        return added;
    }

    public void ClearLines()
    {
        if (_lines.Count == 0)
        {
            return;
        }

        _lines.Clear();
        Sync();
    }

    /// <summary>Where every message and every line belongs now.</summary>
    internal List<object> Arrange()
    {
        IReadOnlyList<MessageViewModel> messages = _messages ?? [];
        var arranged = new List<object>(messages.Count + _lines.Count);
        if (messages.Count == 0)
        {
            // Nothing loaded to place them by: all, once the history holds nothing else.
            if (!_hasOlder && !_hasNewer)
            {
                arranged.AddRange(_lines);
            }

            return arranged;
        }

        var next = 0;
        for (var index = 0; index < messages.Count; index++)
        {
            var message = messages[index];
            while (next < _lines.Count && _lines[next].SetAt < message.SentAt)
            {
                if (index > 0 || !_hasOlder)
                {
                    arranged.Add(_lines[next]);
                }

                next++;
            }

            arranged.Add(message);
        }

        if (!_hasNewer)
        {
            for (; next < _lines.Count; next++)
            {
                arranged.Add(_lines[next]);
            }
        }

        return arranged;
    }

    private void OnMessagesChanged(object? sender, NotifyCollectionChangedEventArgs e) => Sync();

    private void Sync()
    {
        var arranged = Arrange();
        var start = 0;
        while (start < _items.Count && start < arranged.Count && ReferenceEquals(_items[start], arranged[start]))
        {
            start++;
        }

        var end = 0;
        while (end < _items.Count - start &&
               end < arranged.Count - start &&
               ReferenceEquals(_items[_items.Count - 1 - end], arranged[arranged.Count - 1 - end]))
        {
            end++;
        }

        var removed = _items.Count - start - end;
        var inserted = arranged.Count - start - end;
        if (removed > 1 && removed * 2 > _items.Count)
        {
            // Most of it goes (another conversation, a reloaded list): one
            // reset instead of a removal for every message.
            _items.Clear();
            foreach (var item in arranged)
            {
                _items.Add(item);
            }
        }
        else if (removed == 1 && inserted == 1)
        {
            _items[start] = arranged[start];
        }
        else
        {
            for (var index = 0; index < removed; index++)
            {
                _items.RemoveAt(start);
            }

            for (var index = 0; index < inserted; index++)
            {
                _items.Insert(start + index, arranged[start + index]);
            }
        }

        LabelLines();
    }

    /// <summary>Tells each shown line the day of the messages it stands among.</summary>
    private void LabelLines()
    {
        DateTime? day = null;
        foreach (var item in _items)
        {
            switch (item)
            {
                case MessageViewModel message:
                    day = message.PostedLocal.Date;
                    break;
                case TimerChangeViewModel line:
                    line.PlaceAmong(day);
                    break;
            }
        }
    }

    private static int Compare(TimerChangeViewModel a, TimerChangeViewModel b)
    {
        var byTime = a.SetAt.CompareTo(b.SetAt);
        return byTime != 0 ? byTime : a.SetByUserId.CompareTo(b.SetByUserId);
    }
}
