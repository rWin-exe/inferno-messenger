namespace Inferno.Server.Services;

/// <summary>
/// Holds the UDP port the voice relay actually bound. This differs from
/// <c>Inferno:Voice:Port</c> when the operator asked for an ephemeral port (0),
/// and it is what voice tickets must advertise so clients dial the right port.
/// </summary>
public sealed class VoiceEndpoint
{
    private int _port;

    public int Port => Volatile.Read(ref _port);

    public bool IsBound => Port != 0;

    public void Set(int port) => Volatile.Write(ref _port, port);
}
