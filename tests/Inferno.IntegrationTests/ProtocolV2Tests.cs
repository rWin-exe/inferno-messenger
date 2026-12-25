using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Inferno.Client.Services;
using Inferno.Server.Data;
using Inferno.Shared;
using Inferno.Shared.Contracts;
using Inferno.Shared.Crypto;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Inferno.IntegrationTests;

/// <summary>
/// Protocol version 2 between real client devices and the real server:
/// one sender key per conversation, handed to every device once with ECDH
/// and ML-KEM together, and version 1 for as long as one device cannot
/// take part.
/// </summary>
public sealed partial class ProtocolV2Tests : IDisposable
{
    private readonly InfernoServerFactory _factory = new(new Dictionary<string, string?>
    {
        // Several devices sign in from one address.
        ["Inferno:RateLimits:AuthPermit"] = "1000"
    });

    public void Dispose() => _factory.Dispose();

    [Fact]
    public async Task Updated_Devices_Write_Under_A_Sender_Key_That_Is_Handed_Over_Once()
    {
        var (anna, bert, whisper) = await WhisperAsync();
        using var _ = anna;
        using var __ = bert;

        var first = await SendWhisperAsync(anna, whisper, bert.UserId, "eins");
        anna.Requests.Clear();
        var second = await SendWhisperAsync(anna, whisper, bert.UserId, "zwei");

        // The key went to the server with the first message only.
        Assert.DoesNotContain(anna.Requests, request => request.Contains("sender-keys", StringComparison.Ordinal));
        var firstHeader = E2eeV2Crypto.TryReadHeader(first.EncryptedContent);
        var secondHeader = E2eeV2Crypto.TryReadHeader(second.EncryptedContent);
        Assert.NotNull(firstHeader);
        Assert.NotNull(secondHeader);
        Assert.Equal(firstHeader.KeyId, secondHeader.KeyId);
        Assert.Equal((0, 1), (firstHeader.Counter, secondHeader.Counter));

        // No copy of a key in the message itself: it stays this small
        // however many devices read along.
        Assert.DoesNotContain("recipients", first.EncryptedContent, StringComparison.OrdinalIgnoreCase);

        // Bert reads the later one first; the key is fetched once.
        bert.Requests.Clear();
        Assert.Equal("zwei", (await ReadWhisperAsync(bert, second))?.Text);
        Assert.Equal("eins", (await ReadWhisperAsync(bert, first))?.Text);
        Assert.Single(bert.Requests, request => request.Contains("sender-keys/query", StringComparison.Ordinal));

        // And Anna reads her own messages without asking anyone.
        anna.Requests.Clear();
        Assert.Equal("eins", (await ReadWhisperAsync(anna, first))?.Text);
        Assert.DoesNotContain(anna.Requests, request => request.Contains("sender-keys", StringComparison.Ordinal));

        var dbFactory = _factory.Services.GetRequiredService<IDbContextFactory<InfernoDbContext>>();
        await using var db = await dbFactory.CreateDbContextAsync();
        var shares = await db.SenderKeyShares.AsNoTracking().ToListAsync();
        Assert.Equal(2, shares.Count);
        Assert.All(shares, share => Assert.Equal(firstHeader.KeyId, share.KeyId));
        Assert.Equal(
            new[] { Device(anna), Device(bert) }.Order(),
            shares.Select(share => share.RecipientDeviceId).Order());
    }

    [Fact]
    public async Task A_Device_That_Joins_Gets_The_Next_Key_And_Not_The_One_Before()
    {
        var (anna, bert, whisper) = await WhisperAsync();
        using var _ = anna;
        using var __ = bert;
        var before = await SendWhisperAsync(anna, whisper, bert.UserId, "vorher");

        // Bert's second device, confirmed from his first.
        using var tablet = await ClientDevice.SignInAsync(_factory, "bert");
        await bert.E2ee.RefreshAccountIdentityAsync();
        tablet.E2ee.ShowDevicePairingQr();
        await bert.E2ee.ApproveDeviceByQrAsync(tablet.E2ee.Pairing.QrText);
        await tablet.E2ee.TakeIdentityTransfersAsync();
        Assert.Equal(AccountIdentityStatus.Certified, tablet.E2ee.IdentityStatus);

        anna.E2ee.ForgetSendKeys();
        var after = await SendWhisperAsync(anna, whisper, bert.UserId, "nachher");
        var beforeHeader = E2eeV2Crypto.TryReadHeader(before.EncryptedContent);
        var afterHeader = E2eeV2Crypto.TryReadHeader(after.EncryptedContent);
        Assert.NotNull(beforeHeader);
        Assert.NotNull(afterHeader);
        Assert.NotEqual(beforeHeader.KeyId, afterHeader.KeyId);
        Assert.Equal(0, afterHeader.Counter);

        Assert.Equal("nachher", (await ReadWhisperAsync(tablet, after))?.Text);
        Assert.Null(await ReadWhisperAsync(tablet, before));
        Assert.Equal("vorher", (await ReadWhisperAsync(bert, before))?.Text);
        Assert.Equal("nachher", (await ReadWhisperAsync(bert, after))?.Text);
    }

    [Fact]
    public async Task A_Member_Who_Was_Removed_Gets_Neither_The_Next_Key_Nor_The_Old_One_Again()
    {
        var admin = await _factory.RegisterFirstAdminAsync("anna");
        await _factory.RegisterInvitedUserAsync(admin.AccessToken, "bert");
        await _factory.RegisterInvitedUserAsync(admin.AccessToken, "carl");
        using var anna = await ClientDevice.SignInAsync(_factory, "anna");
        using var bert = await ClientDevice.SignInAsync(_factory, "bert");
        using var carl = await ClientDevice.SignInAsync(_factory, "carl");
        var (room, code) = await anna.E2ee.CreatePrivateRoomAsync("Bunker", "Nur wir");
        await bert.E2ee.JoinPrivateRoomAsync(code);
        await carl.E2ee.JoinPrivateRoomAsync(code);
        var roomId = room.Id;

        var withCarl = await SendRoomAsync(anna, roomId, "zu dritt");
        var oldKey = E2eeV2Crypto.TryReadHeader(withCarl.EncryptedContent);
        Assert.NotNull(oldKey);
        Assert.Equal("zu dritt", (await ReadRoomAsync(bert, roomId, withCarl))?.Text);

        await anna.Api.RemoveChannelMemberAsync(roomId, carl.UserId);
        anna.E2ee.ForgetSendKeys(roomId);
        var withoutCarl = await SendRoomAsync(anna, roomId, "zu zweit");
        var newKey = E2eeV2Crypto.TryReadHeader(withoutCarl.EncryptedContent);
        Assert.NotNull(newKey);
        Assert.NotEqual(oldKey.KeyId, newKey.KeyId);
        Assert.Equal("zu zweit", (await ReadRoomAsync(bert, roomId, withoutCarl))?.Text);

        // Carl never asked for the first key while he was a member. Now
        // the server hands him nothing of this room, old or new.
        Assert.Empty(await carl.Api.QuerySenderKeysAsync(new SenderKeyQueryRequest(
            roomId,
            [new SenderKeyRef(Device(anna), oldKey.KeyId), new SenderKeyRef(Device(anna), newKey.KeyId)],
            [Device(carl)])));
        Assert.Null(await ReadRoomAsync(carl, roomId, withoutCarl));

        var dbFactory = _factory.Services.GetRequiredService<IDbContextFactory<InfernoDbContext>>();
        await using var db = await dbFactory.CreateDbContextAsync();
        Assert.False(await db.SenderKeyShares.AnyAsync(share =>
            share.KeyId == newKey.KeyId && share.RecipientDeviceId == Device(carl)));
    }

    [Fact]
    public async Task History_Stays_Readable_After_A_Restart()
    {
        var admin = await _factory.RegisterFirstAdminAsync("anna");
        await _factory.RegisterInvitedUserAsync(admin.AccessToken, "bert");
        var annaDirectory = Path.Combine(Path.GetTempPath(), $"inferno-client-{Guid.NewGuid():N}");
        using var anna = await ClientDevice.SignInAsync(_factory, "anna", annaDirectory);
        using var bert = await ClientDevice.SignInAsync(_factory, "bert");
        var whisper = await anna.Api.GetOrCreateWhisperAsync(bert.UserId);
        var sent = await SendWhisperAsync(anna, whisper, bert.UserId, "von gestern");
        var firstKey = E2eeV2Crypto.TryReadHeader(sent.EncryptedContent);
        Assert.NotNull(firstKey);

        // Anna's client starts again. Its own share on the server opens the
        // message again, and the next message goes on under the same key
        // from the position the key store reserved: nothing is handed out
        // anew, and no position is used twice.
        using var restarted = await ClientDevice.SignInAsync(_factory, "anna", annaDirectory);
        Assert.Equal(Device(anna), Device(restarted));
        Assert.Equal("von gestern", (await ReadWhisperAsync(restarted, sent))?.Text);
        var next = await SendWhisperAsync(restarted, whisper, bert.UserId, "von heute");
        var nextKey = E2eeV2Crypto.TryReadHeader(next.EncryptedContent);
        Assert.NotNull(nextKey);
        Assert.Equal(firstKey.KeyId, nextKey.KeyId);
        Assert.Equal(E2eeService.SenderKeyReservation, nextKey.Counter);
        Assert.DoesNotContain(restarted.Requests, request => request.Contains("sender-keys", StringComparison.Ordinal) && request.StartsWith("PUT", StringComparison.Ordinal));
        Assert.Equal("von heute", (await ReadWhisperAsync(bert, next))?.Text);
        try
        {
            Directory.Delete(annaDirectory, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public async Task A_Page_Of_History_Fetches_Its_Keys_In_One_Request()
    {
        var (anna, bert, whisper) = await WhisperAsync();
        using var _ = anna;
        using var __ = bert;
        var fromAnna = await SendWhisperAsync(anna, whisper, bert.UserId, "hallo");
        var fromBert = await SendWhisperAsync(bert, whisper, anna.UserId, "hallo zurück");

        // A third device of the conversation would be the usual reader;
        // here Anna's client has started again and knows neither key.
        using var reader = await ClientDevice.SignInAsync(_factory, "anna", anna.Directory);
        reader.Requests.Clear();
        await reader.E2ee.PrepareSenderKeysAsync([fromAnna, fromBert]);
        Assert.Single(reader.Requests, request => request.Contains("sender-keys/query", StringComparison.Ordinal));

        Assert.Equal("hallo", (await ReadWhisperAsync(reader, fromAnna))?.Text);
        Assert.Equal("hallo zurück", (await ReadWhisperAsync(reader, fromBert))?.Text);
        Assert.Single(reader.Requests, request => request.Contains("sender-keys/query", StringComparison.Ordinal));

        // A key nobody has a share of for this device is asked for once.
        var unknown = fromAnna with
        {
            EncryptedContent = fromAnna.EncryptedContent!.Replace(
                E2eeV2Crypto.TryReadHeader(fromAnna.EncryptedContent)!.KeyId.ToString("D"),
                Guid.NewGuid().ToString("D"),
                StringComparison.OrdinalIgnoreCase)
        };
        reader.Requests.Clear();
        Assert.Null(await ReadWhisperAsync(reader, unknown));
        Assert.Null(await ReadWhisperAsync(reader, unknown));
        Assert.Single(reader.Requests, request => request.Contains("sender-keys/query", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_Sender_Key_Is_Replaced_After_Its_Share_Of_Messages_And_After_A_Week()
    {
        var (anna, bert, whisper) = await WhisperAsync();
        using var _ = anna;
        using var __ = bert;

        var keys = new List<E2eeV2Header>();
        string? lastEnvelope = null;
        var lastNonce = string.Empty;
        for (var index = 0; index <= E2eeService.SenderKeyMessages; index++)
        {
            lastNonce = ClientNonce.Create();
            lastEnvelope = await anna.E2ee.EncryptWhisperAsync(whisper.Id, bert.UserId, $"Nachricht {index}", lastNonce);
            keys.Add(E2eeV2Crypto.TryReadHeader(lastEnvelope) ?? throw new InvalidOperationException("Not a version 2 envelope."));
        }

        Assert.Single(keys.Take(E2eeService.SenderKeyMessages).Select(key => key.KeyId).Distinct());
        Assert.Equal(E2eeService.SenderKeyMessages - 1, keys[^2].Counter);
        Assert.NotEqual(keys[0].KeyId, keys[^1].KeyId);
        Assert.Equal(0, keys[^1].Counter);
        var read = await bert.E2ee.TryDecryptWhisperAsync(whisper.Id, anna.UserId, lastEnvelope!, lastNonce, DateTimeOffset.UtcNow);
        Assert.Equal($"Nachricht {E2eeService.SenderKeyMessages}", read?.Text);

        anna.E2ee.SenderKeyClock = () => DateTimeOffset.UtcNow + E2eeService.SenderKeyLifetime + TimeSpan.FromMinutes(1);
        var later = await anna.E2ee.EncryptWhisperAsync(whisper.Id, bert.UserId, "eine Woche später", ClientNonce.Create());
        Assert.NotEqual(keys[^1].KeyId, E2eeV2Crypto.TryReadHeader(later)?.KeyId);
    }

    [Fact]
    public async Task A_Device_Listed_With_Another_Kem_Key_Gets_Nothing()
    {
        var admin = await _factory.RegisterFirstAdminAsync("anna");
        await _factory.RegisterInvitedUserAsync(admin.AccessToken, "bert");
        var annaDirectory = Path.Combine(Path.GetTempPath(), $"inferno-client-{Guid.NewGuid():N}");
        using var anna = await ClientDevice.SignInAsync(_factory, "anna", annaDirectory);
        using var bert = await ClientDevice.SignInAsync(_factory, "bert");
        var whisper = await anna.Api.GetOrCreateWhisperAsync(bert.UserId);
        await SendWhisperAsync(anna, whisper, bert.UserId, "unter einem Absenderschlüssel");

        // From here on the server (or whoever sits in front of it) lists
        // Bert's device with a KEM key of its own: the certificate of Bert's
        // identity does not cover it, so the device gets nothing.
        using var deceived = await ClientDevice.SignInAsync(
            _factory, "anna", annaDirectory, between: inner => new WithOtherKemKey(Device(bert), inner));
        var refused = await Assert.ThrowsAsync<E2eeException>(() =>
            deceived.E2ee.EncryptWhisperAsync(whisper.Id, bert.UserId, "nur klassisch geschützt?", ClientNonce.Create()));
        Assert.Contains("kein bestätigtes Gerät", refused.Message, StringComparison.Ordinal);

        try
        {
            Directory.Delete(annaDirectory, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public async Task The_Server_Takes_Shares_Only_From_A_Participant_For_Participants_And_Returns_Them_To_Their_Owner()
    {
        var (anna, bert, whisper) = await WhisperAsync();
        using var _ = anna;
        using var __ = bert;
        var admin = await anna.Api.GetOrCreateWhisperAsync(bert.UserId);
        Assert.Equal(whisper.Id, admin.Id);
        await _factory.RegisterInvitedUserAsync(anna.Session.AccessToken!, "carl");
        using var carl = await ClientDevice.SignInAsync(_factory, "carl");

        var sent = await SendWhisperAsync(anna, whisper, bert.UserId, "zu zweit");
        var key = E2eeV2Crypto.TryReadHeader(sent.EncryptedContent);
        Assert.NotNull(key);
        var share = new string('A', E2eeV2Crypto.ShareLength);

        // Carl is not in this whisper.
        var stranger = await Assert.ThrowsAsync<ApiException>(() => carl.Api.PutSenderKeyAsync(new PutSenderKeyRequest(
            whisper.Id, Device(carl), Guid.NewGuid(), [new SenderKeyShareDto(Device(carl), share)])));
        Assert.Equal("conversation_not_found", stranger.Code);
        Assert.Empty(await carl.Api.QuerySenderKeysAsync(new SenderKeyQueryRequest(
            whisper.Id, [new SenderKeyRef(Device(anna), key.KeyId)], [Device(bert), Device(carl)])));

        // A share of another length is no box of the one format.
        var wrongLength = await Assert.ThrowsAsync<ApiException>(() => anna.Api.PutSenderKeyAsync(new PutSenderKeyRequest(
            whisper.Id, Device(anna), Guid.NewGuid(), [new SenderKeyShareDto(Device(bert), share[..^4])])));
        Assert.Equal("sender_key_invalid", wrongLength.Code);

        // A share for a device of someone outside the conversation.
        var forStranger = await Assert.ThrowsAsync<ApiException>(() => anna.Api.PutSenderKeyAsync(new PutSenderKeyRequest(
            whisper.Id, Device(anna), Guid.NewGuid(), [new SenderKeyShareDto(Device(carl), share)])));
        Assert.Equal("sender_key_invalid", forStranger.Code);

        // In the name of another account's device.
        var asBert = await Assert.ThrowsAsync<ApiException>(() => anna.Api.PutSenderKeyAsync(new PutSenderKeyRequest(
            whisper.Id, Device(bert), Guid.NewGuid(), [new SenderKeyShareDto(Device(anna), share)])));
        Assert.Equal("sender_key_invalid", asBert.Code);

        // Bert adds to Anna's key: a share of his making under her key id.
        var intoAnnasKey = await Assert.ThrowsAsync<ApiException>(() => bert.Api.PutSenderKeyAsync(new PutSenderKeyRequest(
            whisper.Id, Device(bert), key.KeyId, [new SenderKeyShareDto(Device(bert), share)])));
        Assert.Equal("sender_key_invalid", intoAnnasKey.Code);

        // Anna sends her key again with another content: the first share stands.
        await anna.Api.PutSenderKeyAsync(new PutSenderKeyRequest(
            whisper.Id, Device(anna), key.KeyId, [new SenderKeyShareDto(Device(bert), share)]));
        var bertsShare = Assert.Single(await bert.Api.QuerySenderKeysAsync(new SenderKeyQueryRequest(
            whisper.Id, [new SenderKeyRef(Device(anna), key.KeyId)], [Device(bert), Device(anna)])));
        Assert.Equal(Device(bert), bertsShare.RecipientDeviceId);
        Assert.NotEqual(share, bertsShare.Share);
        Assert.Equal("zu zweit", (await ReadWhisperAsync(bert, sent))?.Text);
    }

    [Fact]
    public async Task New_Sender_Keys_For_One_Conversation_Are_Limited_Per_Hour()
    {
        var (anna, bert, whisper) = await WhisperAsync();
        using var _ = anna;
        using var __ = bert;
        PutSenderKeyRequest NewKey() => new(
            whisper.Id, Device(anna), Guid.NewGuid(), [new SenderKeyShareDto(Device(bert), new string('A', E2eeV2Crypto.ShareLength))]);

        for (var index = 0; index < Inferno.Server.Services.SenderKeyService.MaxNewKeysPerWindow; index++)
        {
            await anna.Api.PutSenderKeyAsync(NewKey());
        }

        var refused = await Assert.ThrowsAsync<ApiException>(() => anna.Api.PutSenderKeyAsync(NewKey()));
        Assert.Equal("rate_limited", refused.Code);

        // The limit is the sender's in this conversation, not everybody's.
        await bert.Api.PutSenderKeyAsync(new PutSenderKeyRequest(
            whisper.Id, Device(bert), Guid.NewGuid(), [new SenderKeyShareDto(Device(anna), new string('A', E2eeV2Crypto.ShareLength))]));
    }

    [Fact]
    public async Task A_Kem_Key_Is_Part_Of_The_Device_And_Of_Its_Certificate()
    {
        await _factory.RegisterFirstAdminAsync("anna");
        using var anna = await ClientDevice.SignInAsync(_factory, "anna");

        // A device of its own, registered by hand.
        var keys = E2eeCrypto.GenerateKeyPair();
        var signing = E2eeCrypto.GenerateSigningKeyPair();
        var kem = HybridKem.GenerateKemKeyPair();
        var otherKem = HybridKem.GenerateKemKeyPair();
        var deviceId = Guid.NewGuid();
        RegisterDeviceKeyRequest Request(string kemPublicKey) => new(
            deviceId,
            "Handarbeit",
            keys.PublicKey,
            signing.PublicKey,
            kemPublicKey,
            SessionProof: SessionBindingCrypto.Sign(signing.PrivateKey, anna.UserId, deviceId, anna.Session.SessionId!.Value));

        // Without a usable one, a device is not taken at all.
        var missing = await Assert.ThrowsAsync<ApiException>(() => anna.Api.RegisterDeviceKeyAsync(Request("AAAA")));
        Assert.Equal("device_kem_key_invalid", missing.Code);

        // A certificate that covers another KEM key does not fit the device.
        var identityKey = (await anna.Api.GetMyDeviceKeysAsync()).First().AccountIdentityKey;
        var stranger = AccountIdentityCrypto.Generate();
        var foreign = await Assert.ThrowsAsync<ApiException>(() => anna.Api.RegisterDeviceKeyAsync(Request(kem.PublicKey) with
        {
            IdentitySignature = AccountIdentityCrypto.CertifyDevice(
                stranger.PrivateKey, anna.UserId, deviceId, keys.PublicKey, signing.PublicKey, otherKem.PublicKey)
        }));
        Assert.Equal("device_certificate_invalid", foreign.Code);

        await anna.Api.RegisterDeviceKeyAsync(Request(kem.PublicKey));
        var stored = (await anna.Api.GetMyDeviceKeysAsync()).Single(key => key.DeviceId == deviceId);
        Assert.Equal(kem.PublicKey, stored.KemPublicKey);
        Assert.Equal(identityKey, stored.AccountIdentityKey);
        Assert.Null(stored.IdentitySignature);

        // After that it is part of what the device is.
        var replaced = await Assert.ThrowsAsync<ApiException>(() => anna.Api.RegisterDeviceKeyAsync(Request(otherKem.PublicKey)));
        Assert.Equal("device_key_mismatch", replaced.Code);
    }

    [Fact]
    public async Task A_Voice_Key_Opens_Only_On_The_Device_It_Is_For_And_Needs_A_Vouched_Kem_Key()
    {
        var (anna, bert, _) = await WhisperAsync();
        using var _ = anna;
        using var __ = bert;
        var channelId = Guid.NewGuid();
        var roster = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(channelId.ToByteArray()));
        var groupKey = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
        VoicePeerDto[] annasView = [await PeerAsync(anna, anna, 1), await PeerAsync(anna, bert, 2)];

        var delivery = Assert.Single(anna.E2ee.CreateVoiceKeyDeliveries(
            channelId, Guid.NewGuid(), DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), roster, groupKey, annasView));
        Assert.Equal(bert.UserId, delivery.TargetUserId);

        VoicePeerDto[] bertsView = [await PeerAsync(bert, anna, 1), await PeerAsync(bert, bert, 2)];
        var received = new VoiceKeyReceivedDto(channelId, anna.UserId, delivery.Envelope);
        Assert.Equal(groupKey, bert.E2ee.TryUnwrapVoiceKey(received, bertsView)?.Key);
        // Not even the device that sealed the box opens it.
        Assert.Null(anna.E2ee.TryUnwrapVoiceKey(received, annasView));

        // A KEM key the device's signing key does not vouch for (one the
        // server put in) gets no voice key.
        var bertsDevice = Assert.Single(annasView[1].Devices);
        VoicePeerDto[] swapped =
        [
            annasView[0],
            annasView[1] with { Devices = [bertsDevice with { KemPublicKey = HybridKem.GenerateKemKeyPair().PublicKey }] }
        ];
        Assert.Empty(anna.E2ee.CreateVoiceKeyDeliveries(
            channelId, Guid.NewGuid(), DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), roster, groupKey, swapped));
    }

    /// <summary>A voice peer as <paramref name="viewer"/> sees <paramref name="member"/>'s devices on the server.</summary>
    /// <param name="index">The member's number in the voice room.</param>
    private static async Task<VoicePeerDto> PeerAsync(ClientDevice viewer, ClientDevice member, int index)
    {
        var keys = await viewer.Api.GetUserDeviceKeysAsync(member.UserId);
        return new VoicePeerDto(
            member.UserId,
            member.UserId.ToString(),
            [
                .. keys.Where(key => key.RevokedAt is null).Select(key => new ChannelDeviceKeyDto(
                    member.UserId,
                    key.DeviceId,
                    key.PublicKey,
                    key.SigningPublicKey,
                    key.KemPublicKey,
                    key.AccountIdentityKey,
                    key.IdentitySignature))
            ],
            Guid.NewGuid(),
            index);
    }

    private static Guid Device(ClientDevice device) =>
        device.E2ee.DeviceId ?? throw new InvalidOperationException("The device has no key.");

    private async Task<(ClientDevice Anna, ClientDevice Bert, WhisperConversationDto Whisper)> WhisperAsync()
    {
        var admin = await _factory.RegisterFirstAdminAsync("anna");
        await _factory.RegisterInvitedUserAsync(admin.AccessToken, "bert");
        var anna = await ClientDevice.SignInAsync(_factory, "anna");
        var bert = await ClientDevice.SignInAsync(_factory, "bert");
        return (anna, bert, await anna.Api.GetOrCreateWhisperAsync(bert.UserId));
    }

    private static async Task<WhisperMessageDto> SendWhisperAsync(
        ClientDevice sender,
        WhisperConversationDto whisper,
        Guid peer,
        string text)
    {
        var nonce = ClientNonce.Create();
        var envelope = await sender.E2ee.EncryptWhisperAsync(whisper.Id, peer, text, nonce);
        return await sender.Api.SendWhisperMessageAsync(whisper.Id, new QuickReplyRequest(string.Empty, nonce, envelope));
    }

    private static Task<E2eeWhisperPayload?> ReadWhisperAsync(ClientDevice reader, WhisperMessageDto message) =>
        reader.E2ee.TryDecryptWhisperAsync(
            message.ConversationId, message.AuthorId, message.EncryptedContent!, message.ClientNonce, message.SentAt);

    private static async Task<MessageDto> SendRoomAsync(ClientDevice sender, Guid roomId, string text)
    {
        var nonce = ClientNonce.Create();
        var envelope = await sender.E2ee.EncryptRoomMessageAsync(roomId, text, nonce);
        return await sender.Api.SendChannelMessageAsync(roomId, new QuickReplyRequest(string.Empty, nonce, envelope));
    }

    private static Task<E2eeWhisperPayload?> ReadRoomAsync(ClientDevice reader, Guid roomId, MessageDto message) =>
        reader.E2ee.TryDecryptRoomMessageAsync(
            roomId, message.AuthorId, message.EncryptedContent!, message.ClientNonce, message.SentAt, null);

    /// <summary>Lists one device without its KEM key, wherever device keys are handed out.</summary>
    private sealed partial class WithOtherKemKey(Guid deviceId, HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        private readonly string _replacement = HybridKem.GenerateKemKeyPair().PublicKey;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = await base.SendAsync(request, cancellationToken);
            if (request.Method == HttpMethod.Get &&
                request.RequestUri?.AbsolutePath.Contains("/api/e2ee/", StringComparison.Ordinal) == true &&
                response.IsSuccessStatusCode)
            {
                var body = await response.Content.ReadAsStringAsync(cancellationToken);
                if (body.Contains(deviceId.ToString("D"), StringComparison.OrdinalIgnoreCase))
                {
                    body = KemField().Replace(body, $"\"kemPublicKey\":\"{_replacement}\"");
                    response.Content = new StringContent(body, Encoding.UTF8, "application/json");
                }
            }

            return response;
        }

        [GeneratedRegex("\"kemPublicKey\":\"[^\"]*\"")]
        private static partial Regex KemField();
    }
}
