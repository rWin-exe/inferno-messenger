namespace Inferno.Shared.Contracts;

public sealed record ServerInfoDto(
    string Name,
    string Version,
    int ProtocolVersion,
    bool SetupRequired,
    bool RegistrationRequiresInvite,
    bool RegistrationOpen,
    string? Motd,
    int VoicePort,
    int MaxVoiceUsersPerChannel,
    DateTimeOffset StartedAt,
    InfernoLimits Limits);

/// <param name="VoiceRelay">
/// Counters of the voice relay; only for administrators, and null from a
/// server that does not report them.
/// </param>
public sealed record ServerStatsDto(
    int OnlineUsers,
    int Rooms,
    int VoiceSessions,
    TimeSpan Uptime,
    VoiceRelayStatsDto? VoiceRelay = null);

/// <summary>What the voice relay has handled since the server started.</summary>
/// <param name="PacketsReceived">Authenticated packets accepted from clients.</param>
/// <param name="PacketsRelayed">Audio packets sent on to listeners (one per listener).</param>
/// <param name="PacketsDropped">
/// Datagrams that were not accepted: malformed, unknown session, failed
/// authentication, replayed, over the packet budget or from an address that
/// may not take part.
/// </param>
public sealed record VoiceRelayStatsDto(
    long PacketsReceived,
    long PacketsRelayed,
    long PacketsDropped,
    long BytesReceived,
    long BytesRelayed);
