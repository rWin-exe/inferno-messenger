using CommunityToolkit.Mvvm.Input;
using Inferno.Client.Models;
using Inferno.Client.ViewModels;
using Inferno.Shared;
using Inferno.Shared.Contracts;
using Xunit;

namespace Inferno.Tests;

/// <summary>
/// Ctrl+K (<see cref="QuickSwitcherViewModel"/>): unread first without a
/// query, names starting with the query before names containing it,
/// usernames for whispers, and opening closes the switcher.
/// </summary>
public sealed class QuickSwitcherTests
{
    private readonly List<string> _opened = [];

    [Fact]
    public void Without_a_query_unread_conversations_come_first()
    {
        var switcher = new QuickSwitcherViewModel(
            [Room("Lobby"), Room("Gaming", unread: 3), Room("AFK")],
            [Whisper("Bert", "bert", unread: 1)]);

        Assert.Equal(["Gaming", "Bert", "AFK", "Lobby"], switcher.Results.Select(item => item.Title));
        Assert.Equal(0, switcher.SelectedIndex);
    }

    [Fact]
    public void Names_that_start_with_the_query_come_first()
    {
        var switcher = new QuickSwitcherViewModel(
            [Room("Lobby"), Room("Raid Night", isPrivate: true), Room("Strategie")],
            [Whisper("Clara Sommer", "clara")]);

        switcher.Query = "ra";

        Assert.Equal(["Raid Night", "Clara Sommer", "Strategie"], switcher.Results.Select(item => item.Title));
        Assert.True(switcher.Results[0].IsPrivateRoom);
    }

    [Fact]
    public void A_whisper_is_found_by_its_username_too()
    {
        var switcher = new QuickSwitcherViewModel([Room("Lobby")], [Whisper("Clara Sommer", "csommer")]);

        switcher.Query = "csom";

        var match = Assert.Single(switcher.Results);
        Assert.Equal("Clara Sommer", match.Title);
        Assert.Equal("@csommer", match.Subtitle);
    }

    [Fact]
    public void Nothing_matches_and_nothing_is_selected()
    {
        var switcher = new QuickSwitcherViewModel([Room("Lobby")], []);

        switcher.Query = "xyz";

        Assert.False(switcher.HasResults);
        Assert.Equal(-1, switcher.SelectedIndex);
        switcher.OpenSelectedCommand.Execute(null);
        Assert.Empty(_opened);
    }

    [Fact]
    public void Up_and_down_wrap_and_enter_opens_the_selected_one()
    {
        var switcher = new QuickSwitcherViewModel([Room("AFK"), Room("Gaming"), Room("Lobby")], []);
        var closed = 0;
        switcher.Opened += () => closed++;

        switcher.Move(-1);
        Assert.Equal(2, switcher.SelectedIndex);
        switcher.Move(1);
        Assert.Equal(0, switcher.SelectedIndex);
        switcher.Move(1);

        switcher.OpenSelectedCommand.Execute(null);
        Assert.Equal(["Gaming"], _opened);
        Assert.Equal(1, closed);
    }

    private RoomItemViewModel Room(string name, int unread = 0, bool isPrivate = false) => new(
        new ChannelDto(Guid.NewGuid(), name, string.Empty, 0, false, DateTimeOffset.UtcNow, isPrivate, UnreadCount: unread),
        new RelayCommand(() => _opened.Add(name)));

    private WhisperItemViewModel Whisper(string displayName, string username, int unread = 0)
    {
        var item = new WhisperItemViewModel(
            new WhisperConversationDto(
                Guid.NewGuid(),
                new UserSummaryDto(Guid.NewGuid(), username, displayName, InfernoRoles.Member, "#00ff00", string.Empty, true),
                null,
                null,
                DateTimeOffset.UtcNow),
            new RelayCommand(() => _opened.Add(displayName)));
        item.UnreadCount = unread;
        return item;
    }
}
