namespace Inferno.Client.Services;

public sealed record VoiceMetrics(
    int PacketsSent,
    int PacketsReceived,
    int PacketsLost,
    double JitterMs)
{
    public double LossPercent
    {
        get
        {
            var total = PacketsReceived + PacketsLost;
            return total == 0 ? 0 : PacketsLost * 100.0 / total;
        }
    }
}
