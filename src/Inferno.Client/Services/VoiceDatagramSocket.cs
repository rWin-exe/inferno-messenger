using System.Net;
using System.Net.Sockets;

namespace Inferno.Client.Services;

/// <summary>
/// The connected datagram socket of a call, to the voice relay. A seam: the
/// tests put the real relay engine in memory in its place, so that a call
/// runs without the network.
/// </summary>
internal interface IVoiceDatagramSocket : IDisposable
{
    ValueTask SendAsync(ReadOnlyMemory<byte> datagram, CancellationToken cancellationToken);

    /// <summary>The next datagram from the relay into <paramref name="buffer"/>; its length.</summary>
    ValueTask<int> ReceiveAsync(Memory<byte> buffer, CancellationToken cancellationToken);
}

/// <summary>The UDP socket a call uses, connected to the relay: it only delivers the relay's datagrams.</summary>
internal sealed class UdpVoiceSocket : IVoiceDatagramSocket
{
    private readonly UdpClient _udp;

    public UdpVoiceSocket(IPEndPoint relay)
    {
        _udp = new UdpClient(relay.AddressFamily);
        try
        {
            _udp.Connect(relay);
        }
        catch
        {
            _udp.Dispose();
            throw;
        }
    }

    public async ValueTask SendAsync(ReadOnlyMemory<byte> datagram, CancellationToken cancellationToken) =>
        await _udp.SendAsync(datagram, cancellationToken);

    public ValueTask<int> ReceiveAsync(Memory<byte> buffer, CancellationToken cancellationToken) =>
        _udp.Client.ReceiveAsync(buffer, SocketFlags.None, cancellationToken);

    public void Dispose() => _udp.Dispose();
}
