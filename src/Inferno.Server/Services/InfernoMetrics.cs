using System.Diagnostics.Metrics;

namespace Inferno.Server.Services;

/// <summary>
/// The server's figures as a <see cref="Meter"/> named <c>Inferno.Server</c>,
/// for <c>dotnet-counters</c> and any OpenTelemetry exporter an operator
/// attaches. Everything is read from counters the server keeps anyway, and
/// only when somebody listens.
/// </summary>
public sealed class InfernoMetrics : IDisposable
{
    public const string MeterName = "Inferno.Server";

    private readonly Meter _meter;

    public InfernoMetrics(
        IMeterFactory meterFactory,
        PresenceService presence,
        VoiceSessionManager voiceSessions,
        VoiceRelayStats voiceRelay)
    {
        _meter = meterFactory.Create(MeterName);

        _meter.CreateObservableGauge(
            "inferno.users.online",
            () => presence.OnlineCount,
            unit: "{user}",
            description: "Members with at least one connection.");
        _meter.CreateObservableGauge(
            "inferno.voice.sessions",
            () => voiceSessions.Count,
            unit: "{session}",
            description: "Members in a voice room.");
        _meter.CreateObservableCounter(
            "inferno.voice.relay.packets.received",
            () => voiceRelay.PacketsReceived,
            unit: "{packet}",
            description: "Authenticated voice packets accepted from clients.");
        _meter.CreateObservableCounter(
            "inferno.voice.relay.packets.relayed",
            () => voiceRelay.PacketsRelayed,
            unit: "{packet}",
            description: "Audio packets sent on to listeners.");
        _meter.CreateObservableCounter(
            "inferno.voice.relay.packets.dropped",
            () => voiceRelay.PacketsDropped,
            unit: "{packet}",
            description: "Datagrams the relay did not accept.");
        _meter.CreateObservableCounter(
            "inferno.voice.relay.bytes.received",
            () => voiceRelay.BytesReceived,
            unit: "By",
            description: "Bytes of accepted voice packets.");
        _meter.CreateObservableCounter(
            "inferno.voice.relay.bytes.relayed",
            () => voiceRelay.BytesRelayed,
            unit: "By",
            description: "Bytes of audio packets sent on to listeners.");
    }

    public void Dispose() => _meter.Dispose();
}
