using Inferno.Shared.Contracts;

namespace Inferno.Server.Services;

/// <summary>
/// Counters of the voice relay since the server started, shown to
/// administrators in the server administration. The relay loop is the only
/// writer.
/// </summary>
public sealed class VoiceRelayStats
{
    private long _packetsReceived;
    private long _packetsRelayed;
    private long _packetsDropped;
    private long _bytesReceived;
    private long _bytesRelayed;

    /// <summary>Authenticated packets accepted from clients.</summary>
    public long PacketsReceived => Interlocked.Read(ref _packetsReceived);

    /// <summary>Audio packets sent on to listeners (one per listener).</summary>
    public long PacketsRelayed => Interlocked.Read(ref _packetsRelayed);

    /// <summary>
    /// Datagrams that were not accepted: malformed, unknown session, failed
    /// authentication, replayed, over the packet budget or from an address
    /// that may not take part.
    /// </summary>
    public long PacketsDropped => Interlocked.Read(ref _packetsDropped);

    public long BytesReceived => Interlocked.Read(ref _bytesReceived);

    public long BytesRelayed => Interlocked.Read(ref _bytesRelayed);

    /// <summary>
    /// The counters as one value. Each is read on its own, so under load they
    /// can be a few packets apart; good enough for a display.
    /// </summary>
    public VoiceRelayStatsDto Snapshot() =>
        new(PacketsReceived, PacketsRelayed, PacketsDropped, BytesReceived, BytesRelayed);

    internal void Received(int bytes)
    {
        Interlocked.Increment(ref _packetsReceived);
        Interlocked.Add(ref _bytesReceived, bytes);
    }

    internal void Relayed(int bytes)
    {
        Interlocked.Increment(ref _packetsRelayed);
        Interlocked.Add(ref _bytesRelayed, bytes);
    }

    internal void Dropped() => Interlocked.Increment(ref _packetsDropped);
}
