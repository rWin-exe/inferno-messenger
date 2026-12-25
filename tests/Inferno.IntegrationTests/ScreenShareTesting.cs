using System.Security.Cryptography;
using Microsoft.AspNetCore.Http.Connections;
using Inferno.Shared.Contracts;
using Inferno.Shared.Crypto;
using Inferno.Shared.Realtime;

namespace Inferno.IntegrationTests;

/// <summary>
/// A screen share belongs to the call: whoever shares or watches is in the
/// voice of the room, and the images are sealed with a key of the call.
/// </summary>
internal static class ScreenShareTesting
{
    /// <summary>Joins the voice of the room over a connection of its own; the caller keeps it open.</summary>
    public static async Task<HubParticipant> JoinVoiceAsync(InfernoServerFactory factory, string accessToken, Guid roomId)
    {
        var hub = new HubParticipant(factory, accessToken, HttpTransportType.WebSockets);
        await hub.StartAsync();
        await hub.InvokeAsync<VoiceTicketDto>(RealtimeNames.HubMethods.JoinVoice, roomId);
        return hub;
    }

    /// <summary>An image sealed with some key of a call: the server can only check its shape.</summary>
    public static byte[] SealedFrame(Guid roomId, Guid ownerId, byte marker) =>
        ScreenFrameCrypto.Seal(RandomNumberGenerator.GetBytes(32), roomId, Guid.NewGuid(), ownerId, marker, [marker, 1, 2]);
}
