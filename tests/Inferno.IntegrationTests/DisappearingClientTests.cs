using Inferno.Client.Services;
using Inferno.Shared;
using Inferno.Shared.Contracts;
using Inferno.Shared.Crypto;
using Xunit;

namespace Inferno.IntegrationTests;

/// <summary>
/// Disappearing messages between real clients and the real server: a timer
/// signed by the member who set it, signed into every message, keys that
/// are ephemeral and stay out of the vault.
/// </summary>
public sealed class DisappearingClientTests : IDisposable
{
    private readonly InfernoServerFactory _factory = new(new Dictionary<string, string?>
    {
        // Several devices sign in from one address.
        ["Inferno:RateLimits:AuthPermit"] = "1000"
    });

    public void Dispose() => _factory.Dispose();

    [Fact]
    public async Task A_whisper_with_a_timer_sends_ephemeral_messages_that_stay_out_of_the_vault()
    {
        var admin = await _factory.RegisterFirstAdminAsync("anna");
        await _factory.RegisterInvitedUserAsync(admin.AccessToken, "bert");
        using var anna = await ClientDevice.SignInAsync(_factory, "anna");
        using var bert = await ClientDevice.SignInAsync(_factory, "bert");
        var whisper = await anna.Api.GetOrCreateWhisperAsync(bert.UserId);

        await anna.E2ee.SetDisappearingTimerAsync(whisper.Id, isWhisper: true, 3600);

        // Bert sees the timer, signed by Anna's identity; one the server
        // changed is not.
        var reported = (await bert.Api.GetWhispersAsync()).Single(item => item.Id == whisper.Id).Timer;
        Assert.NotNull(reported);
        var state = await bert.E2ee.CheckTimerAsync(whisper.Id, true, reported);
        Assert.True(state.Verified);
        Assert.Equal((3600, anna.UserId), (state.Seconds, state.SetByUserId));
        Assert.False((await bert.E2ee.CheckTimerAsync(whisper.Id, true, reported with { Seconds = 300 })).Verified);
        Assert.False((await bert.E2ee.CheckTimerAsync(Guid.NewGuid(), true, reported)).Verified);

        var nonce = ClientNonce.Create();
        var envelope = await anna.E2ee.EncryptWhisperAsync(whisper.Id, bert.UserId, "Gleich weg", nonce);
        var sent = await anna.Api.SendWhisperMessageAsync(whisper.Id, new QuickReplyRequest(string.Empty, nonce, envelope));
        Assert.NotNull(sent.ExpiresAt);
        Assert.InRange(sent.ExpiresAt!.Value - sent.SentAt, TimeSpan.FromSeconds(3599), TimeSpan.FromSeconds(3601));

        var opened = await bert.E2ee.TryDecryptWhisperAsync(whisper.Id, anna.UserId, envelope, sent.ClientNonce, sent.SentAt);
        Assert.Equal("Gleich weg", opened?.Text);
        Assert.Equal(3600, opened?.ExpiresInSeconds);

        // The key is ephemeral in its share and never reaches a vault.
        var header = E2eeV2Crypto.TryReadHeader(envelope)!;
        var share = Assert.Single(
            await bert.Api.QuerySenderKeysAsync(new SenderKeyQueryRequest(
                whisper.Id, [new SenderKeyRef(header.SenderDeviceId, header.KeyId)], [bert.E2ee.DeviceId!.Value])));
        Assert.True(share.Ephemeral);
        await anna.E2ee.FlushPendingAsync();
        await bert.E2ee.FlushPendingAsync();
        Assert.Empty(await anna.Api.QueryVaultEntriesAsync(new VaultEntryQueryRequest(whisper.Id, [new SenderKeyRef(header.SenderDeviceId, header.KeyId)])));
        Assert.Empty(await bert.Api.QueryVaultEntriesAsync(new VaultEntryQueryRequest(whisper.Id, [new SenderKeyRef(header.SenderDeviceId, header.KeyId)])));

        // Off again: a new, ordinary key, no expiry, and the vault has it.
        await anna.E2ee.SetDisappearingTimerAsync(whisper.Id, isWhisper: true, InfernoDisappearing.Off);
        var lasting = ClientNonce.Create();
        var lastingEnvelope = await anna.E2ee.EncryptWhisperAsync(whisper.Id, bert.UserId, "Bleibt", lasting);
        var kept = await anna.Api.SendWhisperMessageAsync(whisper.Id, new QuickReplyRequest(string.Empty, lasting, lastingEnvelope));
        Assert.Null(kept.ExpiresAt);
        var keptHeader = E2eeV2Crypto.TryReadHeader(lastingEnvelope)!;
        Assert.NotEqual(header.KeyId, keptHeader.KeyId);
        Assert.Null((await bert.E2ee.TryDecryptWhisperAsync(whisper.Id, anna.UserId, lastingEnvelope, kept.ClientNonce, kept.SentAt))?.ExpiresInSeconds);
        await anna.E2ee.FlushPendingAsync();
        Assert.Single(await anna.Api.QueryVaultEntriesAsync(new VaultEntryQueryRequest(whisper.Id, [new SenderKeyRef(keptHeader.SenderDeviceId, keptHeader.KeyId)])));
    }

    [Fact]
    public async Task The_history_of_the_timer_is_checked_with_one_look_up_per_member_who_changed_it()
    {
        var admin = await _factory.RegisterFirstAdminAsync("anna");
        await _factory.RegisterInvitedUserAsync(admin.AccessToken, "bert");
        using var anna = await ClientDevice.SignInAsync(_factory, "anna");
        using var bert = await ClientDevice.SignInAsync(_factory, "bert");
        var whisper = await anna.Api.GetOrCreateWhisperAsync(bert.UserId);
        foreach (var seconds in new[] { 3600, InfernoDisappearing.Off, 300 })
        {
            await anna.E2ee.SetDisappearingTimerAsync(whisper.Id, isWhisper: true, seconds);
        }

        await bert.E2ee.SetDisappearingTimerAsync(whisper.Id, isWhisper: true, 86_400);

        bert.Requests.Clear();
        var changes = await bert.Api.GetWhisperTimerChangesAsync(whisper.Id);
        Assert.Equal([3600, InfernoDisappearing.Off, 300, 86_400], changes.Select(change => change.Timer.Seconds));
        Assert.Equal(["Founder", "Founder", "Founder", "bert"], changes.Select(change => change.SetByName));
        var timers = changes.Select(change => change.Timer).ToArray();
        Assert.Equal([true, true, true, true], await bert.E2ee.CheckTimerChangesAsync(whisper.Id, true, timers));

        // One request for the changes and at most one look-up of Anna's
        // keys for her three; Bert's own key is his.
        Assert.Equal($"GET /api/whispers/{whisper.Id}/timer/changes", bert.Requests[0]);
        Assert.InRange(bert.Requests.Count(request => request == $"GET /api/e2ee/users/{anna.UserId}"), 0, 1);
        Assert.DoesNotContain(bert.Requests, request => request.StartsWith("GET /api/e2ee/users/", StringComparison.Ordinal) &&
                                                         request != $"GET /api/e2ee/users/{anna.UserId}");

        // Checked once, not again.
        bert.Requests.Clear();
        Assert.Equal([true, true, true, true], await bert.E2ee.CheckTimerChangesAsync(whisper.Id, true, timers));
        Assert.Empty(bert.Requests);

        // A change the server altered does not verify, the others still do;
        // nor does any of them for another conversation or kind.
        var altered = timers.Select((timer, index) => index == 1 ? timer with { Seconds = 300 } : timer).ToArray();
        Assert.Equal([true, false, true, true], await bert.E2ee.CheckTimerChangesAsync(whisper.Id, true, altered));
        Assert.InRange(bert.Requests.Count, 0, 1);
        Assert.Equal([false, false, false, false], await bert.E2ee.CheckTimerChangesAsync(Guid.NewGuid(), true, timers));
        Assert.Equal([false, false, false, false], await bert.E2ee.CheckTimerChangesAsync(whisper.Id, false, timers));
    }

    [Fact]
    public async Task Only_the_owner_sets_the_timer_of_a_private_room()
    {
        var admin = await _factory.RegisterFirstAdminAsync("anna");
        await _factory.RegisterInvitedUserAsync(admin.AccessToken, "bert");
        using var anna = await ClientDevice.SignInAsync(_factory, "anna");
        using var bert = await ClientDevice.SignInAsync(_factory, "bert");
        var (room, code) = await anna.E2ee.CreatePrivateRoomAsync("Bunker", "Nur wir");
        await bert.E2ee.JoinPrivateRoomAsync(code);

        var refused = await Assert.ThrowsAsync<ApiException>(() =>
            bert.E2ee.SetDisappearingTimerAsync(room.Id, isWhisper: false, 300));
        Assert.Equal(403, refused.StatusCode);

        await anna.E2ee.SetDisappearingTimerAsync(room.Id, isWhisper: false, 86_400);
        var reported = (await bert.Api.GetChannelsAsync()).Single(channel => channel.Id == room.Id).Timer;
        var state = await bert.E2ee.CheckTimerAsync(room.Id, false, reported);
        Assert.True(state.Verified);
        Assert.Equal(86_400, state.Seconds);

        // Signed for a whisper, it is no room's timer.
        Assert.False((await bert.E2ee.CheckTimerAsync(room.Id, true, reported)).Verified);
    }
}
