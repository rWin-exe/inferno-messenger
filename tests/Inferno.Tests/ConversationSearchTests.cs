using Inferno.Client.Services;
using Xunit;

namespace Inferno.Tests;

public sealed class ConversationSearchTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task The_history_is_loaded_page_by_page_newest_first_until_it_is_complete()
    {
        var history = History(250);
        history[17] = history[17] with { Text = "Geheimtreffen am Hafen" };
        var server = new FakeServer(history, pageSize: 100);
        var search = new ConversationSearch(server.LoadAsync);

        var hits = new List<ConversationSearch.Entry>();
        while (!search.IsComplete)
        {
            hits.AddRange(await search.LoadOlderAsync("hafen", CancellationToken.None));
        }

        Assert.Equal(3, server.Calls);
        Assert.Equal(250, search.Examined);
        Assert.Equal("Geheimtreffen am Hafen", Assert.Single(hits).Text);

        // Further queries search what is loaded, without asking again.
        var all = search.Find("nachricht");
        Assert.Equal(249, all.Count);
        Assert.True(all.Zip(all.Skip(1)).All(pair => pair.First.SentAt > pair.Second.SentAt));
        Assert.Empty(await search.LoadOlderAsync("nachricht", CancellationToken.None));
        Assert.Equal(3, server.Calls);
    }

    [Fact]
    public async Task A_stopped_page_is_loaded_again_from_the_same_place()
    {
        var server = new FakeServer(History(150), pageSize: 100);
        var search = new ConversationSearch(server.LoadAsync);
        await search.LoadOlderAsync("x", CancellationToken.None);

        using var stopped = new CancellationTokenSource();
        await stopped.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => search.LoadOlderAsync("x", stopped.Token));
        Assert.Equal(100, search.Examined);
        Assert.False(search.IsComplete);

        await search.LoadOlderAsync("x", CancellationToken.None);
        Assert.Equal(150, search.Examined);
        Assert.True(search.IsComplete);
        Assert.Equal(150, search.Find("nachricht").Count);
    }

    [Fact]
    public async Task A_page_that_does_not_go_back_in_time_ends_the_search()
    {
        // A server that answers every page with the newest one.
        var newest = History(10);
        var calls = 0;
        var search = new ConversationSearch((_, _) =>
        {
            calls++;
            return Task.FromResult(new ConversationSearch.Page(
                newest,
                newest.Count,
                new ConversationSearch.Cursor(newest[^1].SentAt, newest[^1].MessageId),
                HasMore: true));
        });

        for (var round = 0; round < 5 && !search.IsComplete; round++)
        {
            await search.LoadOlderAsync("x", CancellationToken.None);
        }

        Assert.True(search.IsComplete);
        Assert.Equal(2, calls);
        Assert.Equal(10, search.Find("nachricht").Count);
    }

    [Theory]
    [InlineData("hafen", true)]
    [InlineData("HAFEN treffen", true)]
    [InlineData("muller", true)]
    [InlineData("Müller", true)]
    [InlineData("plan.pdf", true)]
    [InlineData("hafen bahnhof", false)]
    [InlineData("berlin", false)]
    public void Every_word_counts_regardless_of_case_and_accents(string query, bool found)
    {
        var entry = new ConversationSearch.Entry(
            Guid.NewGuid(), Start, "Anna", "#ff6600", "Treffen mit Herrn Müller am Hafen", ["plan.pdf"]);

        Assert.Equal(found, ConversationSearch.Matches(entry, ConversationSearch.Terms(query)));
    }

    [Fact]
    public async Task Clearing_forgets_everything_that_was_opened()
    {
        var search = new ConversationSearch(new FakeServer(History(20), pageSize: 100).LoadAsync);
        await search.LoadOlderAsync("x", CancellationToken.None);
        Assert.NotEmpty(search.Find("nachricht"));

        search.Clear();

        Assert.Empty(search.Find("nachricht"));
        Assert.Equal(0, search.Examined);
        Assert.False(search.IsComplete);
    }

    /// <summary>Messages oldest first, one minute apart.</summary>
    private static List<ConversationSearch.Entry> History(int count) =>
        [.. Enumerable.Range(0, count).Select(index => new ConversationSearch.Entry(
            Guid.NewGuid(), Start.AddMinutes(index), "Anna", "#ff6600", $"Nachricht {index}", []))];

    /// <summary>Pages as the server hands them out: oldest first, before a cursor.</summary>
    private sealed class FakeServer(List<ConversationSearch.Entry> history, int pageSize)
    {
        public int Calls { get; private set; }

        public Task<ConversationSearch.Page> LoadAsync(ConversationSearch.Cursor? before, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Calls++;
            var older = before is { } cursor
                ? history.Where(entry => entry.SentAt < cursor.SentAt).ToList()
                : history;
            var page = older.Skip(Math.Max(0, older.Count - pageSize)).ToList();
            var oldest = page.FirstOrDefault();
            return Task.FromResult(new ConversationSearch.Page(
                page,
                page.Count,
                oldest is null ? null : new ConversationSearch.Cursor(oldest.SentAt, oldest.MessageId),
                older.Count > page.Count));
        }
    }
}
