using Inferno.Client.Services;
using Inferno.Server.Data;
using Inferno.Shared.Contracts;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Inferno.IntegrationTests;

/// <summary>
/// The call of a private room between real client devices and the real
/// server: its members get the key of the call; whom the server puts into the
/// room without the code (and so into its call) gets nothing, and the key that
/// account hands out is not taken; whoever joins with the code during the call
/// gets the key once the others have checked the room's list again.
/// </summary>
public sealed class PrivateRoomVoiceTests : IDisposable
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(45);

    private readonly InfernoServerFactory _factory = new(new Dictionary<string, string?>
    {
        // Several devices sign in from one address, and their realtime
        // connections, in process, go over long polling: a request for every
        // poll and every call, all from that address.
        ["Inferno:RateLimits:AuthPermit"] = "1000",
        ["Inferno:RateLimits:RealtimeTokenLimit"] = "100000",
        ["Inferno:RateLimits:RealtimeTokensPerPeriod"] = "100000"
    });

    private long _sequence;

    public void Dispose() => _factory.Dispose();

    [Fact]
    public async Task Only_members_get_the_key_of_the_call_and_whom_the_server_adds_gets_nothing()
    {
        // The key leader is the lowest account id among those who may lead.
        // The account the server adds gets the lowest of all: only the room's
        // list keeps the others from taking the key it hands out.
        var admin = await _factory.RegisterFirstAdminAsync("user1");
        var accounts = new List<UserDto> { admin.User };
        foreach (var name in new[] { "user2", "user3", "user4" })
        {
            accounts.Add((await _factory.RegisterInvitedUserAsync(admin.AccessToken, name)).User);
        }

        var byId = accounts.OrderBy(account => account.Id).Select(account => account.Username).ToArray();
        using var dora = await ClientDevice.SignInAsync(_factory, byId[0]);
        using var anna = await ClientDevice.SignInAsync(_factory, byId[1]);
        using var bert = await ClientDevice.SignInAsync(_factory, byId[2]);
        using var carl = await ClientDevice.SignInAsync(_factory, byId[3]);
        var (room, code) = await anna.E2ee.CreatePrivateRoomAsync("Bunker", "Nur wir");
        await bert.E2ee.JoinPrivateRoomAsync(code);

        // The server puts Dora into the room, without the code.
        await WithDatabaseAsync(db =>
        {
            db.ChannelMembers.Add(new ChannelMember { ChannelId = room.Id, UserId = dora.UserId, JoinedAt = DateTimeOffset.UtcNow });
            return db.SaveChangesAsync();
        });
        await _factory.WaitForVoiceRelayAsync();

        // Dora's app ignores the list: as the lowest account in the call she
        // leads in her own eyes and hands out her key, also in answer to the
        // others' requests.
        await using var doraCall = await JoinCallAsync(dora, room.Id, privateRoom: false);
        await using var annaCall = await JoinCallAsync(anna, room.Id, privateRoom: true);
        await using var bertCall = await JoinCallAsync(bert, room.Id, privateRoom: true);
        await UntilAsync(() =>
            annaCall.Keys.IsReady &&
            bertCall.Keys.IsReady &&
            bertCall.Keys.CurrentEpoch == annaCall.Keys.CurrentEpoch &&
            bertCall.KeysFrom(dora.UserId) > 0);

        // Anna, the lowest member, leads: Bert hears her, Dora does not.
        AssertHears(bertCall, annaCall, anna.UserId);
        AssertDoesNotHear(doraCall, annaCall, anna.UserId);
        Assert.Equal(0, doraCall.KeysFrom(anna.UserId) + doraCall.KeysFrom(bert.UserId));

        // Dora's key was offered and not taken: nobody hears her.
        Assert.NotEqual(doraCall.Keys.CurrentEpoch, bertCall.Keys.CurrentEpoch);
        AssertDoesNotHear(bertCall, doraCall, dora.UserId);
        AssertDoesNotHear(annaCall, doraCall, dora.UserId);
        Assert.True(annaCall.Keys.IsNotAdmitted(room.Id, dora.UserId));
        Assert.False(annaCall.Keys.IsNotAdmitted(room.Id, bert.UserId));

        // Carl joins with the code during the call. Once the others have
        // checked the list again, he gets the key, and Dora still does not.
        var checks = MemberListRequests(anna, room.Id);
        await carl.E2ee.JoinPrivateRoomAsync(code);
        await using var carlCall = await JoinCallAsync(carl, room.Id, privateRoom: true);
        await UntilAsync(() =>
            carlCall.Keys.IsReady &&
            carlCall.Keys.CurrentEpoch == annaCall.Keys.CurrentEpoch &&
            bertCall.Keys.CurrentEpoch == annaCall.Keys.CurrentEpoch);

        Assert.True(MemberListRequests(anna, room.Id) > checks);
        Assert.False(annaCall.Keys.IsNotAdmitted(room.Id, carl.UserId));
        AssertHears(carlCall, annaCall, anna.UserId);
        AssertHears(bertCall, carlCall, carl.UserId);
        AssertDoesNotHear(doraCall, annaCall, anna.UserId);
        AssertDoesNotHear(carlCall, doraCall, dora.UserId);
        Assert.Equal(0, doraCall.KeysFrom(anna.UserId) + doraCall.KeysFrom(bert.UserId) + doraCall.KeysFrom(carl.UserId));
    }

    [Fact]
    public async Task The_call_counts_whom_the_list_makes_members_among_those_the_server_lists()
    {
        var admin = await _factory.RegisterFirstAdminAsync("anna");
        await _factory.RegisterInvitedUserAsync(admin.AccessToken, "bert");
        await _factory.RegisterInvitedUserAsync(admin.AccessToken, "carl");
        await _factory.RegisterInvitedUserAsync(admin.AccessToken, "dora");
        using var anna = await ClientDevice.SignInAsync(_factory, "anna");
        using var bert = await ClientDevice.SignInAsync(_factory, "bert");
        using var carl = await ClientDevice.SignInAsync(_factory, "carl");
        using var dora = await ClientDevice.SignInAsync(_factory, "dora");
        var (room, code) = await anna.E2ee.CreatePrivateRoomAsync("Bunker", "Nur wir");
        await bert.E2ee.JoinPrivateRoomAsync(code);

        // The owner names Carl in the list; Carl leaves the room again.
        await anna.Api.AddChannelMemberAsync(room.Id, carl.UserId);
        await anna.E2ee.AddToRoomMemberListAsync(room.Id, carl.UserId);
        await carl.Api.RemoveChannelMemberAsync(room.Id, carl.UserId);

        // The server puts Dora into the room, without the code.
        await WithDatabaseAsync(db =>
        {
            db.ChannelMembers.Add(new ChannelMember { ChannelId = room.Id, UserId = dora.UserId, JoinedAt = DateTimeOffset.UtcNow });
            return db.SaveChangesAsync();
        });

        var members = await bert.E2ee.GetRoomMembersAsync(room.Id);

        // Anna by the list, Bert by his proof; Carl is named but gone, Dora
        // is there but not a member.
        Assert.Equal(RoomMemberListState.Verified, members.State);
        Assert.Equal(new HashSet<Guid> { anna.UserId, bert.UserId }, members.Members.ToHashSet());
    }

    /// <summary>Connects the device, joins the voice room and starts the encryption of the call, as the app does.</summary>
    private async Task<CallParticipant> JoinCallAsync(ClientDevice device, Guid roomId, bool privateRoom)
    {
        var realtime = new RealtimeClient(device.Api, new ServerTrust())
        {
            KeeperInterval = TimeSpan.FromMilliseconds(200),
            HandlerOverride = () => _factory.Server.CreateHandler()
        };
        realtime.Configure(_factory.Server.BaseAddress);
        var call = new CallParticipant(realtime, new VoiceE2eeManager(device.E2ee, realtime));
        await realtime.ConnectAsync();
        await realtime.JoinVoiceAsync(roomId);
        await call.Keys.StartAsync(roomId, privateRoom);
        return call;
    }

    private void AssertHears(CallParticipant listener, CallParticipant speaker, Guid speakerId)
    {
        var sequence = Interlocked.Increment(ref _sequence);
        var frame = speaker.Keys.EncryptFrame([1, 2, 3], sequence);
        Assert.NotNull(frame);
        Assert.True(listener.Keys.TryDecryptFrame(speakerId, sequence, frame, out var opus));
        Assert.Equal([1, 2, 3], opus);
    }

    private void AssertDoesNotHear(CallParticipant listener, CallParticipant speaker, Guid speakerId)
    {
        var sequence = Interlocked.Increment(ref _sequence);
        var frame = speaker.Keys.EncryptFrame([1, 2, 3], sequence);
        Assert.NotNull(frame);
        Assert.False(listener.Keys.TryDecryptFrame(speakerId, sequence, frame, out _));
    }

    /// <summary>How often the device asked for the room's signed list and proofs.</summary>
    private static int MemberListRequests(ClientDevice device, Guid roomId)
    {
        var request = $"GET /api/e2ee/channels/{roomId}/member-list";
        lock (device.Requests)
        {
            return device.Requests.Count(made => made == request);
        }
    }

    private static async Task UntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + Patience;
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, $"Not there after {Patience.TotalSeconds:0} s.");
            await Task.Delay(50);
        }
    }

    private async Task WithDatabaseAsync(Func<InfernoDbContext, Task> change)
    {
        var dbFactory = _factory.Services.GetRequiredService<IDbContextFactory<InfernoDbContext>>();
        await using var db = await dbFactory.CreateDbContextAsync();
        await change(db);
    }

    /// <summary>One device in the call: its realtime connection, the encryption of the call, and whose keys reached it.</summary>
    private sealed class CallParticipant : IAsyncDisposable
    {
        private readonly RealtimeClient _realtime;
        private readonly List<Guid> _keysFrom = [];

        public CallParticipant(RealtimeClient realtime, VoiceE2eeManager keys)
        {
            _realtime = realtime;
            Keys = keys;
            realtime.VoiceKeyReceived += message =>
            {
                lock (_keysFrom)
                {
                    _keysFrom.Add(message.FromUserId);
                }
            };
        }

        public VoiceE2eeManager Keys { get; }

        /// <summary>Key envelopes from <paramref name="userId"/> that reached this device.</summary>
        public int KeysFrom(Guid userId)
        {
            lock (_keysFrom)
            {
                return _keysFrom.Count(from => from == userId);
            }
        }

        public async ValueTask DisposeAsync()
        {
            await Keys.StopAsync();
            await _realtime.DisposeAsync();
        }
    }
}
