using System.Net.Http.Json;
using Inferno.Shared.Contracts;
using Inferno.Shared.Crypto;

namespace Inferno.IntegrationTests;

/// <summary>
/// Private rooms over plain HTTP, made as the apps make them
/// (<see cref="RoomInviteCrypto"/>): the owner's lists are signed with the
/// account identity a test device registers (<see cref="TestDevices.IdentityOf"/>),
/// and a joiner proves the code for their account. Tests with real clients
/// go through <c>E2eeService</c> instead.
/// </summary>
internal static class TestRooms
{
    /// <summary>A list signed by the owner's test identity.</summary>
    public static SignedMemberListDto Sign(
        Guid ownerId,
        Guid channelId,
        long version,
        IEnumerable<Guid> members,
        IEnumerable<string> tickets,
        IEnumerable<Guid>? excluded = null) =>
        RoomMemberListCrypto.Sign(
            TestDevices.IdentityOf(ownerId).PrivateKey,
            channelId,
            ownerId,
            version,
            DateTimeOffset.UtcNow,
            members,
            tickets,
            excluded ?? []);

    /// <summary>What the owner's app sends to create a room, and the code it shows.</summary>
    public static (PrivateRoomCreateRequest Request, string Code) Create(Guid ownerId, string name, string topic = "")
    {
        var code = RoomInviteCrypto.NewCode();
        var channelId = Guid.NewGuid();
        var list = Sign(ownerId, channelId, 1, [ownerId], [TicketOf(code)]);
        return (new PrivateRoomCreateRequest(channelId, name, topic, LookupOf(code), list), code);
    }

    /// <summary>What a member's app sends to join with <paramref name="code"/>.</summary>
    public static JoinPrivateRoomRequest Join(Guid userId, string code) =>
        new(LookupOf(code), RoomInviteCrypto.ProveJoin(RoomInviteCrypto.Parse(code)!, userId));

    /// <summary>The invitation of <paramref name="code"/>, as the room's list names it.</summary>
    public static string TicketOf(string code) => RoomInviteCrypto.Ticket(RoomInviteCrypto.Parse(code)!);

    public static string LookupOf(string code) => RoomInviteCrypto.Lookup(RoomInviteCrypto.Parse(code)!);

    /// <summary>
    /// Creates a room as the owner's app does. The server checks the list with
    /// the account identity, which the account's first device brings: one is
    /// registered for the account if it has none yet.
    /// </summary>
    public static async Task<(ChannelDto Room, string Code)> CreateAsync(
        HttpClient owner,
        AuthResponse account,
        string name,
        string topic = "")
    {
        await EnsureIdentityAsync(owner, account);
        var (request, code) = Create(account.User.Id, name, topic);
        using var response = await owner.PostAsJsonAsync("/api/channels/private", request);
        await EnsureSuccessAsync(response);
        return (await InfernoServerFactory.ReadJsonAsync<ChannelDto>(response), code);
    }

    public static async Task<ChannelDto> JoinAsync(HttpClient client, Guid userId, string code)
    {
        using var response = await client.PostAsJsonAsync("/api/channels/private/join", Join(userId, code));
        await EnsureSuccessAsync(response);
        return await InfernoServerFactory.ReadJsonAsync<ChannelDto>(response);
    }

    /// <summary>Makes sure the server knows the account under its test identity.</summary>
    public static async Task EnsureIdentityAsync(HttpClient client, AuthResponse account)
    {
        var identity = TestDevices.IdentityOf(account.User.Id).PublicKey;
        var devices = await client.GetFromJsonAsync<DeviceKeyDto[]>("/api/e2ee/devices") ?? [];
        if (devices.Length > 0)
        {
            if (devices.Any(device => device.AccountIdentityKey != identity))
            {
                throw new InvalidOperationException("The account has an identity of a real client; create its rooms through E2eeService.");
            }

            return;
        }

        using var registered = await client.PostAsJsonAsync(
            "/api/e2ee/devices",
            TestDevices.Request(
                account.User.Id,
                account.SessionId,
                Guid.NewGuid(),
                "Gerät",
                E2eeCrypto.GenerateKeyPair().PublicKey,
                E2eeCrypto.GenerateSigningKeyPair()));
        await EnsureSuccessAsync(registered);
    }

    private static async Task EnsureSuccessAsync(HttpResponseMessage response)
    {
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException(
                $"{response.RequestMessage?.RequestUri?.AbsolutePath} failed ({(int)response.StatusCode}): {await response.Content.ReadAsStringAsync()}");
        }
    }
}
