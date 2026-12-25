namespace Inferno.Shared.Contracts;

/// <param name="Session">The number the client puts in every datagram to the relay.</param>
/// <param name="Key">The session key (Base64Url); the MAC keys of both directions are derived from it.</param>
public sealed record VoiceTicketDto(
    Guid ChannelId,
    string UdpHost,
    int UdpPort,
    uint Session,
    string Key,
    Guid SessionId,
    int SampleRate,
    int FrameSizeMs,
    int Bitrate);

/// <param name="SessionId">
/// Changes every time the member joins the voice room. It is part of the
/// roster the key is bound to, so that a member who comes back (after a
/// restart, for example) always gets a new key instead of the one whose audio
/// it may already have heard.
/// </param>
/// <param name="Index">The member's number in the audio the relay hands on.</param>
public sealed record VoicePeerDto(
    Guid UserId,
    string DisplayName,
    IReadOnlyList<ChannelDeviceKeyDto> Devices,
    Guid SessionId,
    int Index);

public sealed record VoiceKeyDeliveryDto(
    Guid TargetUserId,
    string Envelope);

public sealed record VoiceKeyReceivedDto(
    Guid ChannelId,
    Guid FromUserId,
    string Envelope);

/// <summary>
/// Sent to a connection whose voice session was replaced by the same user's
/// join on another device. The connection must not rejoin on its own.
/// </summary>
public sealed record VoiceSessionReplacedDto(Guid ChannelId);

/// <param name="Nonce">
/// The requester's nonce (see <c>VoiceE2eeCrypto.NewRequestNonce</c>); the
/// leader signs it into the envelope it answers with.
/// </param>
public sealed record VoiceKeyRequestedDto(
    Guid ChannelId,
    Guid RequesterUserId,
    string Nonce);
