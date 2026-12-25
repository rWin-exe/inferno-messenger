using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Inferno.Client.Services;
using Inferno.Shared.Contracts;
using Inferno.Shared.Crypto;
using Xunit;

namespace Inferno.IntegrationTests;

/// <summary>
/// Confirming a new device between two real client devices: the account
/// identity is handed over only after the owner compared them, by the code
/// both show or by the new device's QR code, and whoever stands between
/// them shows as two different codes.
/// </summary>
public sealed class DevicePairingTests : IDisposable
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private readonly InfernoServerFactory _factory = new(new Dictionary<string, string?>
    {
        ["Inferno:RateLimits:AuthPermit"] = "1000"
    });

    public void Dispose() => _factory.Dispose();

    [Fact]
    public async Task Both_Devices_Show_The_Same_Code_And_The_Identity_Follows_The_Confirmation()
    {
        await _factory.RegisterFirstAdminAsync("anna");
        using var holder = await ClientDevice.SignInAsync(_factory, "anna");
        using var added = await ClientDevice.SignInAsync(_factory, "anna");
        Assert.Equal(AccountIdentityStatus.AwaitingApproval, added.E2ee.IdentityStatus);

        await CompareAsync(holder, added);
        Assert.Equal(DevicePairingStage.Compare, holder.E2ee.Pairing.Stage);
        Assert.Equal(DevicePairingStage.Compare, added.E2ee.Pairing.Stage);
        Assert.Matches("^[0-9]{3} [0-9]{3}$", holder.E2ee.Pairing.Code!);
        Assert.Equal(holder.E2ee.Pairing.Code, added.E2ee.Pairing.Code);
        Assert.True(holder.E2ee.Pairing.IsHolder);
        Assert.False(added.E2ee.Pairing.IsHolder);

        await holder.E2ee.ConfirmDevicePairingAsync();
        Assert.Equal(DevicePairingStage.Done, holder.E2ee.Pairing.Stage);

        // The identity is on its way, but the owner has not said on the
        // new device that the codes are the same: it is not taken yet.
        await added.E2ee.TakeIdentityTransfersAsync();
        Assert.Equal(AccountIdentityStatus.AwaitingApproval, added.E2ee.IdentityStatus);

        await added.E2ee.ConfirmDevicePairingAsync();
        Assert.Equal(AccountIdentityStatus.Certified, added.E2ee.IdentityStatus);
        Assert.Equal(DevicePairingStage.Done, added.E2ee.Pairing.Stage);
        Assert.Equal(holder.E2ee.AccountIdentityFingerprint, added.E2ee.AccountIdentityFingerprint);

        await holder.E2ee.RefreshAccountIdentityAsync();
        Assert.Empty(holder.E2ee.DevicesAwaitingApproval);
    }

    [Fact]
    public async Task The_New_Device_May_Confirm_First()
    {
        await _factory.RegisterFirstAdminAsync("anna");
        using var holder = await ClientDevice.SignInAsync(_factory, "anna");
        using var added = await ClientDevice.SignInAsync(_factory, "anna");
        await CompareAsync(holder, added);

        await added.E2ee.ConfirmDevicePairingAsync();
        Assert.Equal(DevicePairingStage.Waiting, added.E2ee.Pairing.Stage);
        Assert.Equal(AccountIdentityStatus.AwaitingApproval, added.E2ee.IdentityStatus);

        await holder.E2ee.ConfirmDevicePairingAsync();
        await added.E2ee.TakeIdentityTransfersAsync();
        Assert.Equal(AccountIdentityStatus.Certified, added.E2ee.IdentityStatus);
        Assert.Equal(DevicePairingStage.Done, added.E2ee.Pairing.Stage);
    }

    [Fact]
    public async Task An_Identity_Handed_Over_Is_Not_Taken_When_The_Owner_Says_The_Codes_Differ()
    {
        await _factory.RegisterFirstAdminAsync("anna");
        using var holder = await ClientDevice.SignInAsync(_factory, "anna");
        using var added = await ClientDevice.SignInAsync(_factory, "anna");
        await CompareAsync(holder, added);

        await holder.E2ee.ConfirmDevicePairingAsync();
        await added.E2ee.RejectDevicePairingAsync();
        Assert.Equal(DevicePairingStage.Failed, added.E2ee.Pairing.Stage);
        await added.E2ee.TakeIdentityTransfersAsync();
        await added.E2ee.RefreshAccountIdentityAsync();
        Assert.Equal(AccountIdentityStatus.AwaitingApproval, added.E2ee.IdentityStatus);

        // The holder hears of it and tells the owner what to do now.
        await holder.E2ee.ProcessDevicePairingMessagesAsync();
        Assert.Equal(DevicePairingStage.Failed, holder.E2ee.Pairing.Stage);
        Assert.False(string.IsNullOrWhiteSpace(holder.E2ee.Pairing.Message));
    }

    [Fact]
    public async Task An_Identity_Handed_Over_Without_Any_Comparison_Is_Not_Taken()
    {
        await _factory.RegisterFirstAdminAsync("anna");
        using var holder = await ClientDevice.SignInAsync(_factory, "anna");
        using var added = await ClientDevice.SignInAsync(_factory, "anna");
        using var third = await ClientDevice.SignInAsync(_factory, "anna");

        // The holder compares with one device; the other one gets nothing
        // out of it, and a transfer meant for it would need its own.
        await CompareAsync(holder, added);
        await holder.E2ee.ConfirmDevicePairingAsync();
        await third.E2ee.TakeIdentityTransfersAsync();
        await third.E2ee.RefreshAccountIdentityAsync();
        Assert.Equal(AccountIdentityStatus.AwaitingApproval, third.E2ee.IdentityStatus);
    }

    [Fact]
    public async Task Other_Keys_On_The_Way_Show_As_Two_Different_Codes()
    {
        await _factory.RegisterFirstAdminAsync("anna");
        Guid? addedDeviceId = null;
        var other = E2eeCrypto.GenerateKeyPair();

        // Whoever sits between the holder and the server names another
        // encryption key for the new device: the one the identity would
        // be wrapped for.
        using var holder = await ClientDevice.SignInAsync(
            _factory,
            "anna",
            between: server => new RewritingHandler(server, "/api/e2ee/devices", json =>
            {
                var keys = JsonSerializer.Deserialize<List<DeviceKeyDto>>(json, Web)!;
                return JsonSerializer.Serialize(
                    keys.Select(key => key.DeviceId == addedDeviceId ? key with { PublicKey = other.PublicKey } : key),
                    Web);
            }));
        using var added = await ClientDevice.SignInAsync(_factory, "anna");
        var addedId = added.E2ee.DeviceId!.Value;
        addedDeviceId = addedId;

        await holder.E2ee.StartDevicePairingAsync(addedId);
        await added.E2ee.ProcessDevicePairingMessagesAsync();
        await holder.E2ee.ProcessDevicePairingMessagesAsync();
        await added.E2ee.ProcessDevicePairingMessagesAsync();

        Assert.Equal(DevicePairingStage.Compare, holder.E2ee.Pairing.Stage);
        Assert.Equal(DevicePairingStage.Compare, added.E2ee.Pairing.Stage);
        Assert.NotEqual(holder.E2ee.Pairing.Code, added.E2ee.Pairing.Code);
    }

    [Fact]
    public async Task A_Value_Revealed_That_Was_Not_Committed_To_Fails_The_Comparison()
    {
        await _factory.RegisterFirstAdminAsync("anna");
        using var holder = await ClientDevice.SignInAsync(_factory, "anna");
        using var added = await ClientDevice.SignInAsync(_factory, "anna");
        var holderId = holder.E2ee.DeviceId!.Value;
        var addedId = added.E2ee.DeviceId!.Value;
        var session = Guid.NewGuid();
        var committed = DevicePairingCrypto.NewRandom();

        await holder.Api.SendDevicePairingMessageAsync(new DevicePairingMessageRequest(
            holderId,
            addedId,
            JsonSerializer.Serialize(new { t = "start", s = session, c = DevicePairingCrypto.Commit(committed, session, holderId) })));
        await added.E2ee.ProcessDevicePairingMessagesAsync();
        var reply = Assert.Single(await holder.Api.TakeDevicePairingMessagesAsync(holderId));
        Assert.Contains("\"reply\"", reply.Payload, StringComparison.Ordinal);

        // Having seen the new device's value, another one is revealed
        // than the one fixed before.
        await holder.Api.SendDevicePairingMessageAsync(new DevicePairingMessageRequest(
            holderId,
            addedId,
            JsonSerializer.Serialize(new { t = "reveal", s = session, r = Convert.ToBase64String(DevicePairingCrypto.NewRandom()) })));
        await added.E2ee.ProcessDevicePairingMessagesAsync();

        Assert.Equal(DevicePairingStage.Failed, added.E2ee.Pairing.Stage);
        Assert.Null(added.E2ee.Pairing.Code);
    }

    [Fact]
    public async Task The_Holder_Takes_One_Answer_And_No_Second()
    {
        await _factory.RegisterFirstAdminAsync("anna");
        using var holder = await ClientDevice.SignInAsync(_factory, "anna");
        using var added = await ClientDevice.SignInAsync(_factory, "anna");
        var holderId = holder.E2ee.DeviceId!.Value;
        var addedId = added.E2ee.DeviceId!.Value;

        await holder.E2ee.StartDevicePairingAsync(addedId);
        var start = Assert.Single(await added.Api.TakeDevicePairingMessagesAsync(addedId));
        var session = JsonDocument.Parse(start.Payload).RootElement.GetProperty("s").GetGuid();
        await SendReplyAsync();
        await holder.E2ee.ProcessDevicePairingMessagesAsync();
        var code = holder.E2ee.Pairing.Code;
        Assert.Equal(DevicePairingStage.Compare, holder.E2ee.Pairing.Stage);
        Assert.Single(await added.Api.TakeDevicePairingMessagesAsync(addedId));

        // The holder's value is known now. A second answer, chosen to make
        // the codes fit, changes nothing and is not answered.
        await SendReplyAsync();
        await holder.E2ee.ProcessDevicePairingMessagesAsync();
        Assert.Equal(code, holder.E2ee.Pairing.Code);
        Assert.Empty(await added.Api.TakeDevicePairingMessagesAsync(addedId));

        Task SendReplyAsync() => added.Api.SendDevicePairingMessageAsync(new DevicePairingMessageRequest(
            addedId,
            holderId,
            JsonSerializer.Serialize(new { t = "reply", s = session, r = Convert.ToBase64String(DevicePairingCrypto.NewRandom()) })));
    }

    [Fact]
    public async Task Scanning_The_New_Devices_Qr_Code_Confirms_It()
    {
        await _factory.RegisterFirstAdminAsync("anna");
        using var holder = await ClientDevice.SignInAsync(_factory, "anna");
        using var added = await ClientDevice.SignInAsync(_factory, "anna");

        added.E2ee.ShowDevicePairingQr();
        Assert.Equal(DevicePairingStage.ShowQr, added.E2ee.Pairing.Stage);
        var text = added.E2ee.Pairing.QrText;
        Assert.NotNull(DevicePairingCrypto.ParseQr(text));

        await holder.E2ee.ApproveDeviceByQrAsync(text);
        Assert.Equal(DevicePairingStage.Done, holder.E2ee.Pairing.Stage);
        Assert.Empty(holder.E2ee.DevicesAwaitingApproval);

        await added.E2ee.TakeIdentityTransfersAsync();
        Assert.Equal(AccountIdentityStatus.Certified, added.E2ee.IdentityStatus);
        Assert.Equal(DevicePairingStage.Done, added.E2ee.Pairing.Stage);
        Assert.Equal(holder.E2ee.AccountIdentityFingerprint, added.E2ee.AccountIdentityFingerprint);
    }

    [Fact]
    public async Task A_Qr_Code_With_Other_Keys_Than_The_Server_Names_Confirms_Nothing()
    {
        var anna = await _factory.RegisterFirstAdminAsync("anna");
        await _factory.RegisterInvitedUserAsync(anna.AccessToken, "bert");
        using var holder = await ClientDevice.SignInAsync(_factory, "anna");
        using var added = await ClientDevice.SignInAsync(_factory, "anna");
        using var bert = await ClientDevice.SignInAsync(_factory, "bert");
        var addedId = added.E2ee.DeviceId!.Value;
        var secret = DevicePairingCrypto.NewQrSecret();

        var otherKeys = DevicePairingCrypto.QrText(
            holder.UserId,
            addedId,
            E2eeCrypto.GenerateKeyPair().PublicKey,
            E2eeCrypto.GenerateSigningKeyPair().PublicKey,
            HybridKem.GenerateKemKeyPair().PublicKey,
            secret);
        await Assert.ThrowsAsync<E2eeException>(() => holder.E2ee.ApproveDeviceByQrAsync(otherKeys));

        var bertKeys = (await bert.Api.GetMyDeviceKeysAsync()).Single();
        var otherAccount = DevicePairingCrypto.QrText(
            bert.UserId, bertKeys.DeviceId, bertKeys.PublicKey, bertKeys.SigningPublicKey, bertKeys.KemPublicKey, secret);
        await Assert.ThrowsAsync<E2eeException>(() => holder.E2ee.ApproveDeviceByQrAsync(otherAccount));
        var ownCode = DevicePairingCrypto.QrText(
            holder.UserId,
            holder.E2ee.DeviceId!.Value,
            E2eeCrypto.GenerateKeyPair().PublicKey,
            E2eeCrypto.GenerateSigningKeyPair().PublicKey,
            HybridKem.GenerateKemKeyPair().PublicKey,
            secret);
        await Assert.ThrowsAsync<E2eeException>(() => holder.E2ee.ApproveDeviceByQrAsync(ownCode));
        await Assert.ThrowsAsync<E2eeException>(() => holder.E2ee.ApproveDeviceByQrAsync("https://example.org/"));

        await added.E2ee.TakeIdentityTransfersAsync();
        await holder.E2ee.RefreshAccountIdentityAsync();
        Assert.Equal(AccountIdentityStatus.AwaitingApproval, added.E2ee.IdentityStatus);
        Assert.Single(holder.E2ee.DevicesAwaitingApproval);
    }

    [Fact]
    public async Task An_Identity_With_A_Proof_For_Another_Secret_Is_Not_Taken()
    {
        await _factory.RegisterFirstAdminAsync("anna");
        using var holder = await ClientDevice.SignInAsync(_factory, "anna");
        using var added = await ClientDevice.SignInAsync(_factory, "anna");
        var addedId = added.E2ee.DeviceId!.Value;
        added.E2ee.ShowDevicePairingQr();

        // A code with the new device's real keys (the server names them to
        // every device of the account) but not the secret on its screen:
        // the holder was shown a picture, not the device.
        var listed = (await holder.Api.GetMyDeviceKeysAsync()).Single(key => key.DeviceId == addedId);
        var forged = DevicePairingCrypto.QrText(
            holder.UserId,
            addedId,
            listed.PublicKey,
            listed.SigningPublicKey,
            listed.KemPublicKey,
            DevicePairingCrypto.NewQrSecret());
        await holder.E2ee.ApproveDeviceByQrAsync(forged);

        await added.E2ee.TakeIdentityTransfersAsync();
        await added.E2ee.RefreshAccountIdentityAsync();
        Assert.Equal(AccountIdentityStatus.AwaitingApproval, added.E2ee.IdentityStatus);
    }

    [Fact]
    public async Task The_Server_Passes_Messages_Only_Between_Devices_Of_One_Account()
    {
        var anna = await _factory.RegisterFirstAdminAsync("anna");
        await _factory.RegisterInvitedUserAsync(anna.AccessToken, "bert");
        using var first = await ClientDevice.SignInAsync(_factory, "anna");
        using var second = await ClientDevice.SignInAsync(_factory, "anna");
        using var bert = await ClientDevice.SignInAsync(_factory, "bert");
        var firstId = first.E2ee.DeviceId!.Value;
        var secondId = second.E2ee.DeviceId!.Value;
        var bertId = bert.E2ee.DeviceId!.Value;
        using var http = _factory.CreateClientWithToken(first.Session.AccessToken!);

        Assert.Equal("device_pairing_invalid", await PostAsync(firstId, bertId, "{}"));
        Assert.Equal("device_pairing_invalid", await PostAsync(bertId, secondId, "{}"));
        Assert.Equal("device_pairing_invalid", await PostAsync(firstId, firstId, "{}"));
        Assert.Equal("device_pairing_invalid", await PostAsync(firstId, secondId, " "));
        Assert.Equal("device_pairing_invalid", await PostAsync(firstId, secondId, new string('x', DevicePairingCrypto.MaxMessageLength + 1)));
        Assert.Empty(await second.Api.TakeDevicePairingMessagesAsync(secondId));
        Assert.Empty(await bert.Api.TakeDevicePairingMessagesAsync(bertId));

        Assert.Null(await PostAsync(firstId, secondId, "{}"));

        // Another account does not get at it, even naming the device.
        Assert.Empty(await bert.Api.TakeDevicePairingMessagesAsync(secondId));
        var message = Assert.Single(await second.Api.TakeDevicePairingMessagesAsync(secondId));
        Assert.Equal(firstId, message.FromDeviceId);
        Assert.Equal("{}", message.Payload);
        Assert.Empty(await second.Api.TakeDevicePairingMessagesAsync(secondId));

        async Task<string?> PostAsync(Guid from, Guid target, string payload)
        {
            using var response = await http.PostAsJsonAsync("/api/e2ee/pairing", new DevicePairingMessageRequest(from, target, payload));
            if (response.StatusCode == HttpStatusCode.NoContent)
            {
                return null;
            }

            return await TestHttp.ReadErrorCodeAsync(response);
        }
    }

    /// <summary>Runs the comparison up to the point where both screens show a code.</summary>
    private static async Task CompareAsync(ClientDevice holder, ClientDevice added)
    {
        await holder.E2ee.RefreshAccountIdentityAsync();
        var waiting = holder.E2ee.DevicesAwaitingApproval.Single(key => key.DeviceId == added.E2ee.DeviceId);
        await holder.E2ee.StartDevicePairingAsync(waiting.DeviceId);
        Assert.Equal(DevicePairingStage.Waiting, holder.E2ee.Pairing.Stage);
        await added.E2ee.ProcessDevicePairingMessagesAsync();
        await holder.E2ee.ProcessDevicePairingMessagesAsync();
        await added.E2ee.ProcessDevicePairingMessagesAsync();
    }

    /// <summary>Rewrites the body of the answers to one path.</summary>
    private sealed class RewritingHandler(HttpMessageHandler inner, string path, Func<string, string> rewrite) : DelegatingHandler(inner)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = await base.SendAsync(request, cancellationToken);
            if (request.Method != HttpMethod.Get || request.RequestUri?.AbsolutePath != path || !response.IsSuccessStatusCode)
            {
                return response;
            }

            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            response.Content = new StringContent(rewrite(body), System.Text.Encoding.UTF8, "application/json");
            return response;
        }
    }
}
