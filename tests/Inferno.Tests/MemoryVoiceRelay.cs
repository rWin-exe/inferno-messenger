using System.Net;
using System.Threading.Channels;
using Microsoft.Extensions.Logging.Abstractions;
using Inferno.Client.Services;
using Inferno.Server.Services;
using Inferno.Shared.Contracts;
using Inferno.Shared.Voice;

namespace Inferno.Tests;

/// <summary>
/// The server's relay engine in memory (<c>VoiceService.OpenSocket</c>'s
/// seam): every socket a call opens gets an address of its own, its
/// datagrams go to the engine one at a time as on the relay's socket, and
/// what the engine sends goes to the socket with that address. Path
/// validation, session numbers and the speakers' numbers are the server's.
/// </summary>
internal sealed class MemoryVoiceRelay : IVoiceDatagramSender
{
    private readonly SemaphoreSlim _engineGate = new(1, 1);
    private readonly Lock _gate = new();
    private readonly Dictionary<string, MemoryVoiceSocket> _sockets = new(StringComparer.Ordinal);
    private readonly VoiceRelayEngine _engine;
    private int _nextPort = 40_000;

    public MemoryVoiceRelay() =>
        _engine = new VoiceRelayEngine(Sessions, Stats, TimeProvider.System, NullLogger.Instance);

    public VoiceSessionManager Sessions { get; } = new(NullLogger<VoiceSessionManager>.Instance, TimeProvider.System);

    public VoiceRelayStats Stats { get; } = new();

    /// <summary>Every socket opened so far, the newest last.</summary>
    public IReadOnlyList<MemoryVoiceSocket> Sockets
    {
        get
        {
            lock (_gate)
            {
                return [.. _sockets.Values.OrderBy(socket => socket.Port)];
            }
        }
    }

    /// <summary>A ticket as <c>ChatHub.JoinVoice</c> hands it out, and the session behind it.</summary>
    public (VoiceTicketDto Ticket, VoiceSession Session) Join(Guid userId, Guid channelId)
    {
        var session = Sessions.Create(userId, channelId, Guid.NewGuid().ToString("N"), maxPerChannel: 32);
        var ticket = new VoiceTicketDto(
            channelId,
            "127.0.0.1",
            5444,
            session.Number,
            VoiceProtocol.EncodeKey(session.Key),
            session.SessionId,
            VoiceProtocol.SampleRate,
            VoiceProtocol.FrameSizeMs,
            32_000);
        return (ticket, session);
    }

    /// <summary>For <c>VoiceService.OpenSocket</c>.</summary>
    public IVoiceDatagramSocket Open(IPEndPoint relay)
    {
        var socket = new MemoryVoiceSocket(this, Interlocked.Increment(ref _nextPort));
        lock (_gate)
        {
            _sockets[socket.Address.ToString()] = socket;
        }

        return socket;
    }

    internal async ValueTask ProcessAsync(MemoryVoiceSocket from, ReadOnlyMemory<byte> datagram, CancellationToken cancellationToken)
    {
        await _engineGate.WaitAsync(cancellationToken);
        try
        {
            await _engine.ProcessAsync(this, datagram, from.Address, cancellationToken);
        }
        finally
        {
            _engineGate.Release();
        }
    }

    public ValueTask<int> SendAsync(ReadOnlyMemory<byte> datagram, SocketAddress destination, CancellationToken cancellationToken)
    {
        MemoryVoiceSocket? socket;
        lock (_gate)
        {
            _sockets.TryGetValue(destination.ToString(), out socket);
        }

        socket?.Deliver(datagram.ToArray());
        return ValueTask.FromResult(datagram.Length);
    }
}

/// <summary>One call's socket to <see cref="MemoryVoiceRelay"/>, which can break as a network does.</summary>
internal sealed class MemoryVoiceSocket : IVoiceDatagramSocket
{
    private readonly MemoryVoiceRelay _relay;
    private readonly Channel<byte[]> _inbound = Channel.CreateUnbounded<byte[]>();
    private readonly Lock _gate = new();
    private readonly List<byte[]> _sent = [];

    public MemoryVoiceSocket(MemoryVoiceRelay relay, int port)
    {
        _relay = relay;
        Port = port;
        Address = new IPEndPoint(IPAddress.Parse("192.0.2.1"), port).Serialize();
    }

    public int Port { get; }

    public SocketAddress Address { get; }

    /// <summary>Sending fails from now on, as on a network that went away.</summary>
    public volatile bool FailSends;

    /// <summary>Sends vanish without an error, as on a network that silently drops them.</summary>
    public volatile bool DropSends;

    public bool IsDisposed { get; private set; }

    /// <summary>Every datagram the call sent, in order.</summary>
    public IReadOnlyList<byte[]> Sent
    {
        get
        {
            lock (_gate)
            {
                return [.. _sent];
            }
        }
    }

    /// <summary>The audio packets among <see cref="Sent"/>, opened with the session's key.</summary>
    public int AudioPacketsOf(VoiceSession session) => Sent.Count(datagram =>
        VoiceProtocol.TryOpenClientPacket(datagram, session.ClientToRelayKey, out var header, out _) &&
        header.Type == VoicePacketType.Audio);

    /// <summary>Whether a Goodbye of the session went out.</summary>
    public bool SaidGoodbye(VoiceSession session) => Sent.Any(datagram =>
        VoiceProtocol.TryOpenClientPacket(datagram, session.ClientToRelayKey, out var header, out _) &&
        header.Type == VoicePacketType.Goodbye);

    /// <summary>Receiving fails from now on, as when the socket breaks.</summary>
    public void FailReceives() => _inbound.Writer.TryComplete(new System.Net.Sockets.SocketException(10054));

    public async ValueTask SendAsync(ReadOnlyMemory<byte> datagram, CancellationToken cancellationToken)
    {
        if (FailSends)
        {
            throw new System.Net.Sockets.SocketException(10051);
        }

        // A path that swallows everything without an error: nothing reaches
        // the relay, so nothing comes back either.
        if (DropSends)
        {
            return;
        }

        lock (_gate)
        {
            _sent.Add(datagram.ToArray());
        }

        await _relay.ProcessAsync(this, datagram, cancellationToken);
    }

    public async ValueTask<int> ReceiveAsync(Memory<byte> buffer, CancellationToken cancellationToken)
    {
        var datagram = await _inbound.Reader.ReadAsync(cancellationToken);
        datagram.CopyTo(buffer);
        return datagram.Length;
    }

    internal void Deliver(byte[] datagram) => _inbound.Writer.TryWrite(datagram);

    public void Dispose()
    {
        IsDisposed = true;
        _inbound.Writer.TryComplete();
    }
}
