using System.IO.Pipelines;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Protocol;
using Microsoft.Extensions.Logging.Abstractions;
using Inferno.Server.Hubs;
using Xunit;

namespace Inferno.Tests;

public sealed class NonBlockingHubLifetimeManagerTests
{
    [Fact]
    public async Task A_broadcast_returns_although_one_client_has_stopped_reading()
    {
        var manager = new NonBlockingHubLifetimeManager<Hub>(NullLogger<DefaultHubLifetimeManager<Hub>>.Instance);
        var healthy = new RecordingConnection();
        var stuck = new RecordingConnection { Gate = new TaskCompletionSource() };
        await manager.OnConnectedAsync(healthy);
        await manager.OnConnectedAsync(stuck);

        // The default manager returned a task that only completed once the
        // stuck client had taken the message, and the hub call with it.
        var first = manager.SendAllAsync("PresenceChanged", ["first"]);
        var second = manager.SendAllAsync("PresenceChanged", ["second"]);

        Assert.True(first.IsCompletedSuccessfully);
        Assert.True(second.IsCompletedSuccessfully);
        Assert.Equal(2, healthy.Writes);
        // The writes to the stuck client were started, in order; they are
        // its problem alone.
        Assert.Equal(2, stuck.Writes);

        stuck.Gate.SetResult();
    }

    [Fact]
    public async Task A_write_that_fails_later_does_not_surface_as_an_unobserved_exception()
    {
        var manager = new NonBlockingHubLifetimeManager<Hub>(NullLogger<DefaultHubLifetimeManager<Hub>>.Instance);
        var failing = new RecordingConnection { Gate = new TaskCompletionSource() };
        await manager.OnConnectedAsync(failing);
        var unobserved = 0;
        EventHandler<UnobservedTaskExceptionEventArgs> handler = (_, _) => Interlocked.Increment(ref unobserved);
        TaskScheduler.UnobservedTaskException += handler;
        try
        {
            var send = manager.SendConnectionAsync(failing.ConnectionId, "MessageReceived", ["text"]);
            Assert.True(send.IsCompletedSuccessfully);

            failing.Gate.SetException(new IOException("connection reset"));
            await Task.Delay(50);
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();

            Assert.Equal(0, Volatile.Read(ref unobserved));
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= handler;
        }
    }

    [Fact]
    public async Task The_callers_cancellation_does_not_take_back_what_was_announced()
    {
        var manager = new NonBlockingHubLifetimeManager<Hub>(NullLogger<DefaultHubLifetimeManager<Hub>>.Instance);
        var connection = new RecordingConnection();
        await manager.OnConnectedAsync(connection);
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await manager.SendAllAsync("ChannelCreated", ["room"], cancelled.Token);

        Assert.Equal(1, connection.Writes);
        Assert.False(connection.LastToken.CanBeCanceled);
    }

    private sealed class RecordingConnection() : HubConnectionContext(
        CreateConnection(),
        new HubConnectionContextOptions
        {
            KeepAliveInterval = TimeSpan.FromSeconds(15),
            ClientTimeoutInterval = TimeSpan.FromSeconds(30)
        },
        NullLoggerFactory.Instance)
    {
        public int Writes;

        /// <summary>While set and not completed, the client does not take what is written.</summary>
        public TaskCompletionSource? Gate { get; init; }

        public CancellationToken LastToken { get; private set; }

        public override ValueTask WriteAsync(SerializedHubMessage message, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Writes);
            LastToken = cancellationToken;
            return Gate is null ? ValueTask.CompletedTask : new ValueTask(Gate.Task);
        }

        public override ValueTask WriteAsync(HubMessage message, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Writes);
            LastToken = cancellationToken;
            return Gate is null ? ValueTask.CompletedTask : new ValueTask(Gate.Task);
        }

        private static DefaultConnectionContext CreateConnection()
        {
            var toClient = new Pipe();
            var toServer = new Pipe();
            return new DefaultConnectionContext(
                Guid.NewGuid().ToString("N"),
                new Duplex(toServer.Reader, toClient.Writer),
                new Duplex(toClient.Reader, toServer.Writer));
        }
    }

    private sealed class Duplex(PipeReader input, PipeWriter output) : IDuplexPipe
    {
        public PipeReader Input { get; } = input;
        public PipeWriter Output { get; } = output;
    }
}
