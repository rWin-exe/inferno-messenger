using Inferno.Client.Services;
using Inferno.Server.Services;
using Inferno.Shared.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Inferno.IntegrationTests;

/// <summary>
/// The client's own realtime connection against the real server: it comes
/// back by itself and stays signed in across token renewals.
/// </summary>
public sealed class RealtimeClientTests : IDisposable
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    private readonly InfernoServerFactory _factory = new();

    public void Dispose() => _factory.Dispose();

    [Fact]
    public async Task The_client_hands_a_new_token_to_the_open_connection()
    {
        await _factory.RegisterFirstAdminAsync("anna");
        using var anna = await ClientDevice.SignInAsync(_factory, "anna");
        await using var realtime = Create(anna, () => _factory.Server.CreateHandler());
        var registry = _factory.Services.GetRequiredService<HubConnectionRegistry>();

        await realtime.ConnectAsync();
        var connectionId = realtime.ConnectionId!;
        var before = await UntilAsync(() => registry.AuthenticatedUntil(connectionId), until => until is not null);

        // Token lifetimes are whole seconds. Then the client is made to
        // believe its token is about to run out, as it would after 14 minutes.
        await Task.Delay(TimeSpan.FromSeconds(1.2));
        var session = anna.Session;
        var oldToken = session.AccessToken;
        session.UpdateAuth(new AuthResponse(
            session.AccessToken!,
            DateTimeOffset.UtcNow.AddSeconds(5),
            session.RefreshToken!,
            session.RefreshTokenExpiresAt,
            session.User!,
            session.SessionId!.Value));

        var after = await UntilAsync(() => registry.AuthenticatedUntil(connectionId), until => until > before);

        Assert.NotEqual(oldToken, session.AccessToken);
        Assert.Equal(session.AccessTokenExpiresAt.ToUnixTimeSeconds(), after!.Value.ToUnixTimeSeconds());
        Assert.True(realtime.IsConnected);
        Assert.Equal(connectionId, realtime.ConnectionId);
    }

    [Fact]
    public async Task A_connection_the_server_closed_comes_back_by_itself()
    {
        await _factory.RegisterFirstAdminAsync("anna");
        using var anna = await ClientDevice.SignInAsync(_factory, "anna");
        await using var realtime = Create(anna, () => _factory.Server.CreateHandler());
        var registry = _factory.Services.GetRequiredService<HubConnectionRegistry>();
        var reconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        realtime.Reconnected += () => reconnected.TrySetResult();

        await realtime.ConnectAsync();
        var first = realtime.ConnectionId!;
        await UntilAsync(() => registry.AuthenticatedUntil(first), until => until is not null);

        Assert.Equal(1, registry.AbortUser(anna.UserId));

        await reconnected.Task.WaitAsync(Patience);
        Assert.True(realtime.IsConnected);
        Assert.NotEqual(first, realtime.ConnectionId);
    }

    [Fact]
    public async Task A_client_started_without_the_server_connects_once_it_is_reachable()
    {
        await _factory.RegisterFirstAdminAsync("anna");
        using var anna = await ClientDevice.SignInAsync(_factory, "anna");
        var online = false;
        await using var realtime = Create(
            anna,
            () => online ? _factory.Server.CreateHandler() : new UnreachableHandler());
        var reconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var errors = new List<string>();
        realtime.Reconnected += () => reconnected.TrySetResult();
        realtime.ConnectionError += errors.Add;

        await Assert.ThrowsAnyAsync<Exception>(() => realtime.ConnectAsync());
        Assert.Single(errors);
        Assert.False(realtime.IsConnected);

        // Nobody presses "reconnect".
        online = true;

        await reconnected.Task.WaitAsync(Patience);
        Assert.True(realtime.IsConnected);
    }

    [Fact]
    public async Task After_disconnecting_the_client_stays_away()
    {
        await _factory.RegisterFirstAdminAsync("anna");
        using var anna = await ClientDevice.SignInAsync(_factory, "anna");
        await using var realtime = Create(anna, () => _factory.Server.CreateHandler());
        var reconnects = 0;
        realtime.Reconnected += () => Interlocked.Increment(ref reconnects);

        await realtime.ConnectAsync();
        await realtime.DisconnectAsync();

        // Longer than the first retry would take.
        await Task.Delay(RealtimeClient.RetryDelay(0) + TimeSpan.FromSeconds(1.5));
        Assert.False(realtime.IsConnected);
        Assert.Equal(0, reconnects);
    }

    private RealtimeClient Create(ClientDevice device, Func<HttpMessageHandler> handler)
    {
        var realtime = new RealtimeClient(device.Api, new ServerTrust())
        {
            KeeperInterval = TimeSpan.FromMilliseconds(200),
            HandlerOverride = handler
        };
        realtime.Configure(_factory.Server.BaseAddress);
        return realtime;
    }

    private static async Task<T> UntilAsync<T>(Func<T> read, Func<T, bool> done)
    {
        var deadline = DateTime.UtcNow + Patience;
        while (true)
        {
            var value = read();
            if (done(value))
            {
                return value;
            }

            Assert.True(DateTime.UtcNow < deadline, $"Still {value} after {Patience.TotalSeconds:0} s.");
            await Task.Delay(50);
        }
    }

    private sealed class UnreachableHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new HttpRequestException("The server is not reachable.");
    }
}
