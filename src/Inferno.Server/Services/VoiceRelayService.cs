using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;
using Inferno.Server.Configuration;
using Inferno.Shared.Contracts;
using Inferno.Shared.Voice;

namespace Inferno.Server.Services;

/// <summary>
/// Owns the relay's UDP socket: receives datagrams, hands each one to
/// <see cref="VoiceRelayEngine"/> and sweeps sessions that went silent. A
/// socket that keeps failing reports to <see cref="ServerJobIds.VoiceRelay"/>
/// (voice is silent for everybody meanwhile), and so does its recovery.
/// </summary>
public sealed class VoiceRelayService(
    VoiceSessionManager sessions,
    PresenceService presence,
    PresenceNotifier presenceNotifier,
    InfernoOptions options,
    VoiceEndpoint endpoint,
    VoiceRelayStats stats,
    TimeProvider timeProvider,
    ServerJobStatus status,
    ILogger<VoiceRelayService> logger) : BackgroundService
{
    private static readonly TimeSpan StaleAfter = TimeSpan.FromSeconds(90);
    private const int MaxSocketFailuresBeforePause = 16;

    private readonly ServerJob _job = status.Job(ServerJobIds.VoiceRelay);

    /// <summary>
    /// Presence changes caused by the relay (Goodbye, stale sessions). The
    /// receive loop must never wait for a SignalR broadcast: a single client
    /// that stops reading can hold <c>Clients.All</c> for SignalR's send
    /// timeout (~10 s), and every voice channel would freeze meanwhile. One
    /// reader keeps the updates in order.
    /// </summary>
    private readonly Channel<PresenceUserDto> _presenceUpdates = Channel.CreateUnbounded<PresenceUserDto>(
        new UnboundedChannelOptions { SingleReader = true });

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var bindAddress = ResolveBindAddress(options.Voice.BindAddress);
        using var socket = CreateSocket(bindAddress, options.Voice.Port, logger);
        var boundPort = ((IPEndPoint)socket.LocalEndPoint!).Port;
        endpoint.Set(boundPort);
        _job.Succeeded();

        logger.LogInformation(
            "Voice relay listening on {Address}:{Port}/udp{DualStack}.",
            bindAddress,
            boundPort,
            socket.AddressFamily == AddressFamily.InterNetworkV6 && socket.DualMode ? " (IPv4 and IPv6)" : string.Empty);
        var engine = new VoiceRelayEngine(
            sessions,
            stats,
            timeProvider,
            logger)
        {
            SessionClosed = OnSessionClosed
        };
        var sender = new SocketDatagramSender(socket);

        using var cleanupCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        var cleanupTask = CleanupLoopAsync(cleanupCts.Token);
        var publishTask = PublishLoopAsync(stoppingToken);

        // One byte more than the largest valid datagram, so that an oversized
        // one is seen as oversized instead of being cut to a valid length.
        var buffer = GC.AllocateUninitializedArray<byte>(VoiceProtocol.MaxDatagramSize + 1, pinned: true);
        var source = new SocketAddress(socket.AddressFamily);
        var failures = 0;

        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                int received;
                try
                {
                    received = await socket.ReceiveFromAsync(buffer, SocketFlags.None, source, stoppingToken);
                    if (failures > MaxSocketFailuresBeforePause)
                    {
                        _job.Succeeded();
                    }

                    failures = 0;
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (SocketException socketException)
                {
                    logger.LogDebug(socketException, "Transient voice socket error.");
                    // A socket that fails every time (no buffers left, say)
                    // must not turn this loop into a busy one.
                    if (++failures > MaxSocketFailuresBeforePause)
                    {
                        if (failures == MaxSocketFailuresBeforePause + 1)
                        {
                            logger.LogWarning(
                                socketException,
                                "The voice socket keeps failing ({Error}); retrying more slowly.",
                                socketException.SocketErrorCode);
                            _job.Failed(ServerJobFailures.VoiceSocket);
                        }

                        try
                        {
                            await Task.Delay(TimeSpan.FromMilliseconds(100), timeProvider, stoppingToken);
                        }
                        catch (OperationCanceledException)
                        {
                            break;
                        }
                    }

                    continue;
                }

                try
                {
                    await engine.ProcessAsync(sender, buffer.AsMemory(0, received), source, stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception exception)
                {
                    // One bad datagram must not end voice for everyone.
                    logger.LogError(exception, "Unexpected error while handling a voice datagram.");
                }
            }
        }
        finally
        {
            cleanupCts.Cancel();
            _presenceUpdates.Writer.TryComplete();
            try
            {
                await cleanupTask;
            }
            catch (OperationCanceledException)
            {
            }

            try
            {
                await publishTask;
            }
            catch (OperationCanceledException)
            {
            }
        }
    }

    private async Task CleanupLoopAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30), timeProvider);
        while (await timer.WaitForNextTickAsync(cancellationToken))
        {
            var stale = sessions.RemoveStale(StaleAfter);
            foreach (var session in stale)
            {
                if (presence.ClearVoice(session.UserId, session.ConnectionId) is { } state)
                {
                    _presenceUpdates.Writer.TryWrite(state);
                }
            }
        }
    }

    private async Task PublishLoopAsync(CancellationToken cancellationToken)
    {
        await foreach (var state in _presenceUpdates.Reader.ReadAllAsync(cancellationToken))
        {
            try
            {
                await presenceNotifier.PublishAsync(state, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                logger.LogWarning(exception, "Could not publish the voice presence of {UserId}.", state.Id);
            }
        }
    }

    private void OnSessionClosed(VoiceSession session)
    {
        if (presence.ClearVoice(session.UserId, session.ConnectionId) is { } state)
        {
            _presenceUpdates.Writer.TryWrite(state);
        }
    }

    internal static Socket CreateSocket(IPAddress bindAddress, int port, ILogger logger)
    {
        var socket = new Socket(bindAddress.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
        try
        {
            if (bindAddress.Equals(IPAddress.IPv6Any))
            {
                // "::" serves IPv4 clients too, as it does for the HTTP
                // listeners (Kestrel). .NET sockets are IPv6-only by default.
                try
                {
                    socket.DualMode = true;
                }
                catch (SocketException exception)
                {
                    logger.LogWarning(exception, "The voice socket could not be opened for IPv4 and IPv6; it serves IPv6 only.");
                }
            }

            if (OperatingSystem.IsWindows())
            {
                // Windows reports an ICMP "port unreachable" for a datagram
                // sent to a client that has gone as a connection reset on the
                // next receive. One departed listener then produced a failed
                // receive for every packet relayed to it.
                const int SioUdpConnReset = unchecked((int)0x9800000C);
                try
                {
                    socket.IOControl(SioUdpConnReset, [0, 0, 0, 0], null);
                }
                catch (SocketException exception)
                {
                    logger.LogDebug(exception, "Could not turn off UDP connection resets.");
                }
            }

            socket.ReceiveBufferSize = 256 * 1024;
            socket.SendBufferSize = 256 * 1024;
            socket.Bind(new IPEndPoint(bindAddress, port));
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private static IPAddress ResolveBindAddress(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value is "*" or "0.0.0.0")
        {
            return IPAddress.Any;
        }

        if (value == "::")
        {
            return IPAddress.IPv6Any;
        }

        if (IPAddress.TryParse(value, out var address))
        {
            return address;
        }

        return Dns.GetHostAddresses(value)
            .FirstOrDefault(x => x.AddressFamily == AddressFamily.InterNetwork)
            ?? IPAddress.Any;
    }

    private sealed class SocketDatagramSender(Socket socket) : IVoiceDatagramSender
    {
        public ValueTask<int> SendAsync(
            ReadOnlyMemory<byte> datagram,
            SocketAddress destination,
            CancellationToken cancellationToken) =>
            socket.SendToAsync(datagram, SocketFlags.None, destination, cancellationToken);
    }
}
