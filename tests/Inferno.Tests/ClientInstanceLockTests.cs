using System.Globalization;
using System.Text;
using Inferno.Client.Services;
using Xunit;

namespace Inferno.Tests;

public sealed class ClientInstanceLockTests : IDisposable
{
    private readonly string _directory = Path.Combine(
        Path.GetTempPath(),
        $"inferno-instance-test-{Guid.NewGuid():N}");

    [Fact]
    public void Second_Instance_Is_Refused_Until_The_First_Exits()
    {
        using (var first = ClientInstanceLock.TryAcquire(_directory, out var none))
        {
            Assert.NotNull(first);
            Assert.Null(none);

            // In use: nothing to report, the running instance takes over.
            Assert.Null(ClientInstanceLock.TryAcquire(_directory, out var held));
            Assert.Null(held);
        }

        using var again = ClientInstanceLock.TryAcquire(_directory, out _);
        Assert.NotNull(again);
    }

    [Fact]
    public void A_Profile_That_Cannot_Be_Created_Is_A_Problem_Not_A_Running_Instance()
    {
        Directory.CreateDirectory(_directory);
        var file = Path.Combine(_directory, "a-file");
        File.WriteAllText(file, string.Empty);

        Assert.Null(ClientInstanceLock.TryAcquire(Path.Combine(file, "profile"), out var problem));
        Assert.NotNull(problem);
    }

    [Fact]
    public async Task Second_Start_Asks_The_Running_Instance_To_Activate()
    {
        using var running = ClientInstanceLock.TryAcquire(_directory, out _);
        Assert.NotNull(running);
        var activated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        running.WatchActivationRequests(_ => activated.TrySetResult());

        ClientInstanceLock.RequestActivation(_directory);

        await activated.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }

    private const string Link = "INFERNO:J:AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA:ABCDEFGHJKMN:5443:CHAT.EXAMPLE.COM";

    [Fact]
    public async Task A_Second_Start_Hands_Its_Link_To_The_Running_Instance_Once()
    {
        using var running = ClientInstanceLock.TryAcquire(_directory, out _);
        Assert.NotNull(running);
        var requests = new List<string?>();
        var arrived = new SemaphoreSlim(0);
        running.WatchActivationRequests(link =>
        {
            lock (requests)
            {
                requests.Add(link);
            }

            arrived.Release();
        });

        ClientInstanceLock.RequestActivation(_directory, Link);
        Assert.True(await arrived.WaitAsync(TimeSpan.FromSeconds(10)));

        ClientInstanceLock.RequestActivation(_directory);
        Assert.True(await arrived.WaitAsync(TimeSpan.FromSeconds(10)));

        // The several events of one write bring it once, and the link (an
        // invite code) does not stay in the profile.
        Assert.False(await arrived.WaitAsync(TimeSpan.FromMilliseconds(500)));
        lock (requests)
        {
            Assert.Equal(new[] { Link, null }, requests);
        }

        Assert.Equal(new[] { "client.lock" }, Directory.EnumerateFiles(_directory).Select(Path.GetFileName));
    }

    [Theory]
    [InlineData("oversized")]
    [InlineData("not text")]
    [InlineData("no time")]
    public async Task A_Request_The_App_Did_Not_Write_Brings_No_Link(string kind)
    {
        using var running = ClientInstanceLock.TryAcquire(_directory, out _);
        Assert.NotNull(running);
        var activated = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        running.WatchActivationRequests(link => activated.TrySetResult(link));
        var written = ClientInstanceLock.FormatRequest(DateTimeOffset.UtcNow, Link);
        byte[] content = kind switch
        {
            "oversized" => Encoding.UTF8.GetBytes(written + new string('A', ClientInstanceLock.MaxRequestBytes)),
            "not text" => [.. Encoding.UTF8.GetBytes(written), 0xFF, 0xFE],
            _ => Encoding.UTF8.GetBytes("garbage\n" + Link + "\n")
        };

        // Written in one piece, as a second start writes its request.
        var temporary = Path.Combine(_directory, "foreign.tmp");
        await File.WriteAllBytesAsync(temporary, content);
        File.Move(temporary, Path.Combine(_directory, "client.activate"));

        // Still a request for the window, as any change of the file was.
        Assert.Null(await activated.Task.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public void Requests_Are_Read_Within_Their_Size_And_Form()
    {
        var now = new DateTimeOffset(2026, 12, 10, 6, 0, 0, TimeSpan.Zero);
        var written = ClientInstanceLock.FormatRequest(now, Link);

        Assert.Equal(new ActivationRequest(now, Link), Parse(written));
        Assert.Equal(new ActivationRequest(now, Link), Parse(ClientInstanceLock.FormatRequest(now, " " + Link + " ")));
        Assert.Equal(new ActivationRequest(now, null), Parse(ClientInstanceLock.FormatRequest(now, null)));

        // The format before links: a time and nothing else.
        Assert.Equal(new ActivationRequest(now, null), Parse(now.ToString("O", CultureInfo.InvariantCulture)));

        Assert.Equal(new ActivationRequest(null, null), Parse(written + new string('x', ClientInstanceLock.MaxRequestBytes)));
        Assert.Equal(new ActivationRequest(now, null), Parse(ClientInstanceLock.FormatRequest(now, "/usr/bin/other --flag")));
        Assert.Equal(new ActivationRequest(null, null), Parse("garbage\n" + Link));
        Assert.Equal(new ActivationRequest(null, null), ClientInstanceLock.ParseRequest([0xC3, 0x28, 0x0A, 0xFF]));
        Assert.Equal(new ActivationRequest(null, null), Parse(string.Empty));

        static ActivationRequest Parse(string text) => ClientInstanceLock.ParseRequest(Encoding.UTF8.GetBytes(text));
    }

    [Fact]
    public void A_Young_Request_Waiting_At_Start_Is_Followed()
    {
        using var running = ClientInstanceLock.TryAcquire(_directory, out _);
        Assert.NotNull(running);
        var request = Path.Combine(_directory, "client.activate");
        var links = new List<string?>();

        // A second start while this one was starting.
        File.WriteAllText(request, ClientInstanceLock.FormatRequest(DateTimeOffset.UtcNow, Link));
        running.WatchActivationRequests(links.Add);

        Assert.Equal(new[] { Link }, links);
        Assert.False(File.Exists(request));
    }

    [Fact]
    public void An_Old_Request_Waiting_At_Start_Is_Removed_Not_Followed()
    {
        using var running = ClientInstanceLock.TryAcquire(_directory, out _);
        Assert.NotNull(running);
        var request = Path.Combine(_directory, "client.activate");
        var crashed = Path.Combine(_directory, "client.activate.0123.taken");
        var links = new List<string?>();

        // Left behind by an instance that was exiting, and by a crash.
        File.WriteAllText(request, ClientInstanceLock.FormatRequest(DateTimeOffset.UtcNow - TimeSpan.FromMinutes(5), Link));
        File.WriteAllText(crashed, ClientInstanceLock.FormatRequest(DateTimeOffset.UtcNow - TimeSpan.FromMinutes(5), Link));
        File.SetLastWriteTimeUtc(crashed, DateTime.UtcNow - TimeSpan.FromMinutes(5));
        running.WatchActivationRequests(links.Add);

        Assert.Empty(links);
        Assert.False(File.Exists(request));
        Assert.False(File.Exists(crashed));
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (Exception)
        {
        }
    }
}
