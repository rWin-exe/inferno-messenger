using System.Net;
using System.Net.Http.Json;
using Inferno.Client.Services;
using Inferno.Shared.Contracts;
using Inferno.Shared.Crypto;
using Xunit;

namespace Inferno.IntegrationTests;

/// <summary>
/// "Verifiziert" follows the account, between real clients: what one device
/// of Anna's verified or took back shows on her others, a device she adds
/// later inherits it, two devices that change something at once both keep
/// their change, and nobody else reads or writes the record.
/// </summary>
public sealed class VerificationSyncTests : IDisposable
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(15);

    private readonly InfernoServerFactory _factory = new(new Dictionary<string, string?>
    {
        // Several devices sign in from one address and talk to the vault a lot.
        ["Inferno:RateLimits:AuthPermit"] = "1000",
        ["Inferno:RateLimits:PublicTokenLimit"] = "100000",
        ["Inferno:RateLimits:PublicTokensPerPeriod"] = "100000"
    });

    public void Dispose() => _factory.Dispose();

    [Fact]
    public async Task A_verification_shows_on_the_other_device_and_so_does_taking_it_back()
    {
        var (bert, _) = await AccountsAsync();
        using var __ = bert;
        using var phone = await ClientDevice.SignInAsync(_factory, "anna");
        using var tablet = await ClientDevice.SignInAsync(_factory, "anna");
        await PairAsync(phone, tablet);
        Assert.Equal(ContactVerification.Unverified, tablet.E2ee.VerificationOf(bert.UserId));

        await VerifyAsync(phone, bert.UserId);
        await phone.E2ee.SyncVerificationsAsync();
        var record = await phone.Api.GetVaultRecordAsync(VaultRecordKinds.Trust);
        Assert.NotNull(record);
        Assert.Equal(1, record.Revision);

        var told = 0;
        tablet.E2ee.ContactVerificationChanged += () => Interlocked.Increment(ref told);
        await tablet.E2ee.SyncVerificationsAsync();
        Assert.Equal(ContactVerification.Verified, tablet.E2ee.VerificationOf(bert.UserId));
        Assert.True(told > 0);

        // The tablet's first look at Bert: the identity compared on the phone.
        Assert.Equal(await phone.E2ee.GetSafetyNumberAsync(bert.UserId), await tablet.E2ee.GetSafetyNumberAsync(bert.UserId));
        Assert.Equal(ContactVerification.Verified, tablet.E2ee.VerificationOf(bert.UserId));
        Assert.Empty(tablet.E2ee.PendingDeviceChanges);

        // Taken back on the tablet: unverified on the phone.
        Assert.True(tablet.E2ee.WithdrawVerification(bert.UserId));
        await tablet.E2ee.SyncVerificationsAsync();
        await phone.E2ee.SyncVerificationsAsync();
        Assert.Equal(ContactVerification.Unverified, phone.E2ee.VerificationOf(bert.UserId));
        Assert.Equal(2, (await phone.Api.GetVaultRecordAsync(VaultRecordKinds.Trust))!.Revision);
        Assert.Equal(2, phone.E2ee.VerificationRecordRevision);
    }

    [Fact]
    public async Task The_other_devices_hear_of_a_change_at_once()
    {
        var (bert, _) = await AccountsAsync();
        using var __ = bert;
        using var phone = await ClientDevice.SignInAsync(_factory, "anna");
        using var tablet = await ClientDevice.SignInAsync(_factory, "anna");
        await PairAsync(phone, tablet);

        await using var realtime = CreateRealtime(tablet);
        var registered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var heard = new TaskCompletionSource<VaultRecordChangedDto>(TaskCreationOptions.RunContinuationsAsynchronously);
        realtime.PresenceSnapshotReceived += _ => registered.TrySetResult();
        realtime.VaultRecordChanged += change =>
        {
            // As the app does it.
            tablet.E2ee.NoteVaultRecordChanged(change.Kind, change.Revision);
            heard.TrySetResult(change);
        };
        await realtime.ConnectAsync();
        await registered.Task.WaitAsync(Patience);

        // Nothing but the comparison on the phone: the change goes up shortly.
        await VerifyAsync(phone, bert.UserId);

        var change = await heard.Task.WaitAsync(Patience);
        Assert.Equal(VaultRecordKinds.Trust, change.Kind);
        Assert.Equal(1, change.Revision);
        await WaitUntilAsync(() => tablet.E2ee.VerificationOf(bert.UserId) == ContactVerification.Verified);
    }

    [Fact]
    public async Task Changes_made_on_two_devices_at_once_end_up_on_both()
    {
        var (bert, carla) = await AccountsAsync();
        using var _ = bert;
        using var __ = carla;
        var race = new RecordRace();
        using var phone = await ClientDevice.SignInAsync(_factory, "anna");
        using var tablet = await ClientDevice.SignInAsync(_factory, "anna", between: race.Wrap);
        await PairAsync(phone, tablet);

        // Nothing goes up on its own; the test decides when.
        phone.E2ee.VerificationPushDelay = TimeSpan.FromMinutes(10);
        tablet.E2ee.VerificationPushDelay = TimeSpan.FromMinutes(10);
        await VerifyAsync(phone, bert.UserId);
        await VerifyAsync(tablet, carla.UserId);

        // The phone writes while the tablet is between reading and writing.
        race.BeforeNextWrite = () => phone.E2ee.SyncVerificationsAsync();
        await tablet.E2ee.SyncVerificationsAsync();
        await phone.E2ee.SyncVerificationsAsync();

        Assert.Equal([HttpStatusCode.Conflict, HttpStatusCode.OK], race.WriteResults);
        foreach (var device in new[] { phone, tablet })
        {
            Assert.Equal(ContactVerification.Verified, device.E2ee.VerificationOf(bert.UserId));
            Assert.Equal(ContactVerification.Verified, device.E2ee.VerificationOf(carla.UserId));
        }

        Assert.Equal(2, (await phone.Api.GetVaultRecordAsync(VaultRecordKinds.Trust))!.Revision);
    }

    [Fact]
    public async Task A_device_added_later_or_recovered_with_the_key_inherits_the_verifications()
    {
        var (bert, _) = await AccountsAsync();
        using var __ = bert;
        using var phone = await ClientDevice.SignInAsync(_factory, "anna");
        await VerifyAsync(phone, bert.UserId);
        await phone.E2ee.SyncVerificationsAsync();

        using var tablet = await ClientDevice.SignInAsync(_factory, "anna");
        Assert.Equal(ContactVerification.Unverified, tablet.E2ee.VerificationOf(bert.UserId));
        await PairAsync(phone, tablet);
        Assert.Equal(ContactVerification.Verified, tablet.E2ee.VerificationOf(bert.UserId));

        // A device that has none of the others, only the recovery key.
        var recoveryKey = await phone.E2ee.RevealRecoveryKeyAsync(ClientDevice.Password);
        using var replacement = await ClientDevice.SignInAsync(_factory, "anna");
        Assert.Equal(ContactVerification.Unverified, replacement.E2ee.VerificationOf(bert.UserId));
        await replacement.E2ee.RecoverWithKeyAsync(recoveryKey);
        Assert.Equal(ContactVerification.Verified, replacement.E2ee.VerificationOf(bert.UserId));
        Assert.Equal(await phone.E2ee.GetSafetyNumberAsync(bert.UserId), await replacement.E2ee.GetSafetyNumberAsync(bert.UserId));
    }

    [Fact]
    public async Task Nobody_else_reads_or_writes_the_record_and_a_device_without_the_keys_cannot_open_it()
    {
        var (bert, _) = await AccountsAsync();
        using var __ = bert;
        using var phone = await ClientDevice.SignInAsync(_factory, "anna");
        await VerifyAsync(phone, bert.UserId);
        await phone.E2ee.SyncVerificationsAsync();
        var record = await phone.Api.GetVaultRecordAsync(VaultRecordKinds.Trust);
        Assert.NotNull(record);

        // Another account has a vault of its own, and no way into Anna's.
        Assert.Null(await bert.Api.GetVaultRecordAsync(VaultRecordKinds.Trust));
        var foreign = await Assert.ThrowsAsync<ApiException>(() => bert.Api.PutVaultRecordAsync(
            VaultRecordKinds.Trust,
            new PutVaultRecordRequest(phone.E2ee.DeviceId!.Value, record.Revision, record.Version, record.Box)));
        Assert.Equal("device_not_found", foreign.Code);
        var own = await bert.Api.PutVaultRecordAsync(
            VaultRecordKinds.Trust,
            new PutVaultRecordRequest(bert.E2ee.DeviceId!.Value, 0, 1, record.Box));
        Assert.Equal(1, own.Revision);
        var unchanged = await phone.Api.GetVaultRecordAsync(VaultRecordKinds.Trust);
        Assert.Equal((record.Revision, record.Box), (unchanged!.Revision, unchanged.Box));

        // A new device of Anna's that is not confirmed yet holds no vault
        // key: it reads the box, but neither opens nor replaces it.
        using var laptop = await ClientDevice.SignInAsync(_factory, "anna");
        Assert.False(laptop.E2ee.HoldsAccountKeys);
        Assert.Null(laptop.E2ee.NewestVaultKey);
        await laptop.E2ee.SyncVerificationsAsync();
        Assert.Equal(ContactVerification.Unverified, laptop.E2ee.VerificationOf(bert.UserId));
        var unconfirmed = await Assert.ThrowsAsync<ApiException>(() => laptop.Api.PutVaultRecordAsync(
            VaultRecordKinds.Trust,
            new PutVaultRecordRequest(laptop.E2ee.DeviceId!.Value, record.Revision, record.Version, record.Box)));
        Assert.Equal("device_not_certified", unconfirmed.Code);
        Assert.Null(AccountVaultCrypto.TryOpenRecord(
            AccountVaultCrypto.NewVaultKey(record.Version), phone.UserId, VaultRecordKinds.Trust, record.Revision, record.Box));
    }

    [Fact]
    public async Task The_server_keeps_one_record_per_kind_and_refuses_what_does_not_fit()
    {
        await _factory.RegisterFirstAdminAsync("anna");
        using var phone = await ClientDevice.SignInAsync(_factory, "anna");
        var key = phone.E2ee.NewestVaultKey!;
        var device = phone.E2ee.DeviceId!.Value;
        var box = AccountVaultCrypto.SealRecord(key, phone.UserId, VaultRecordKinds.Trust, 1, "{}"u8);

        async Task<string?> RefusedAsync(string kind, PutVaultRecordRequest request) =>
            (await Assert.ThrowsAsync<ApiException>(() => phone.Api.PutVaultRecordAsync(kind, request))).Code;

        Assert.Equal("vault_record_outdated", await RefusedAsync(VaultRecordKinds.Trust, new(device, 3, key.Version, box)));
        Assert.Equal("vault_key_outdated", await RefusedAsync(VaultRecordKinds.Trust, new(device, 0, key.Version + 1, box)));
        Assert.Equal("vault_request_invalid", await RefusedAsync("contacts", new(device, 0, key.Version, box)));
        Assert.Equal("vault_request_invalid", await RefusedAsync(VaultRecordKinds.Trust, new(device, -1, key.Version, box)));
        Assert.Equal("vault_request_invalid", await RefusedAsync(
            VaultRecordKinds.Trust, new(device, 0, key.Version, new string('A', AccountVaultCrypto.MaxRecordLength + 4))));
        Assert.Equal("vault_request_invalid", (await Assert.ThrowsAsync<ApiException>(() => phone.Api.GetVaultRecordAsync("contacts"))).Code);
        Assert.Null(await phone.Api.GetVaultRecordAsync(VaultRecordKinds.Trust));

        var stored = await phone.Api.PutVaultRecordAsync(VaultRecordKinds.Trust, new(device, 0, key.Version, box));
        Assert.Equal((1L, key.Version), (stored.Revision, stored.Version));

        // Expecting none or an older revision is too late now.
        Assert.Equal("vault_record_outdated", await RefusedAsync(VaultRecordKinds.Trust, new(device, 0, key.Version, box)));
        var next = AccountVaultCrypto.SealRecord(key, phone.UserId, VaultRecordKinds.Trust, 2, "{}"u8);
        Assert.Equal(2, (await phone.Api.PutVaultRecordAsync(VaultRecordKinds.Trust, new(device, 1, key.Version, next))).Revision);
        Assert.Equal("vault_record_outdated", await RefusedAsync(VaultRecordKinds.Trust, new(device, 1, key.Version, next)));
        Assert.Equal(next, (await phone.Api.GetVaultRecordAsync(VaultRecordKinds.Trust))!.Box);
    }

    [Fact]
    public async Task An_older_revision_handed_out_again_is_not_taken()
    {
        var (bert, carla) = await AccountsAsync();
        using var _ = bert;
        using var __ = carla;
        var replay = new RecordReplay();
        using var phone = await ClientDevice.SignInAsync(_factory, "anna");
        using var tablet = await ClientDevice.SignInAsync(_factory, "anna", between: replay.Wrap);
        await PairAsync(phone, tablet);

        await VerifyAsync(phone, bert.UserId);
        await phone.E2ee.SyncVerificationsAsync();
        Assert.True(phone.E2ee.WithdrawVerification(bert.UserId));
        await phone.E2ee.SyncVerificationsAsync();
        await tablet.E2ee.SyncVerificationsAsync();
        Assert.Equal(2, tablet.E2ee.VerificationRecordRevision);

        // Sealed with the account's own vault key, as revision 1: it names
        // Carla as verified. Taken as the newest, it would show.
        var key = phone.E2ee.NewestVaultKey!;
        var carlaPin = DeviceKeyLedger.IdentityPinOf((await carla.Api.GetMyDeviceKeysAsync())[0].AccountIdentityKey);
        var document = VerificationDocument.Serialize(new Dictionary<Guid, VerificationEntry>
        {
            [carla.UserId] = new(carlaPin, DateTimeOffset.UtcNow.AddHours(1))
        });
        VaultRecordDto Sealed(long revision) => new(
            VaultRecordKinds.Trust,
            revision,
            key.Version,
            AccountVaultCrypto.SealRecord(key, phone.UserId, VaultRecordKinds.Trust, revision, document),
            DateTimeOffset.UtcNow);

        replay.Next = Sealed(1);
        await tablet.E2ee.SyncVerificationsAsync();
        Assert.Null(replay.Next);
        Assert.Equal(ContactVerification.Unverified, tablet.E2ee.VerificationOf(carla.UserId));
        Assert.Equal(ContactVerification.Unverified, tablet.E2ee.VerificationOf(bert.UserId));
        Assert.Equal(2, tablet.E2ee.VerificationRecordRevision);

        // The same as the next revision counts: what held it back was the revision.
        replay.Next = Sealed(3);
        await tablet.E2ee.SyncVerificationsAsync();
        Assert.Equal(ContactVerification.Verified, tablet.E2ee.VerificationOf(carla.UserId));
    }

    [Fact]
    public async Task After_a_device_is_removed_the_others_still_read_and_change_the_record()
    {
        var (bert, carla) = await AccountsAsync();
        using var _ = bert;
        using var __ = carla;
        using var phone = await ClientDevice.SignInAsync(_factory, "anna");
        using var tablet = await ClientDevice.SignInAsync(_factory, "anna");
        using var laptop = await ClientDevice.SignInAsync(_factory, "anna");
        await PairAsync(phone, tablet);
        await PairAsync(phone, laptop);
        await VerifyAsync(phone, bert.UserId);
        await phone.E2ee.SyncVerificationsAsync();
        await tablet.E2ee.SyncVerificationsAsync();
        Assert.Equal(ContactVerification.Verified, tablet.E2ee.VerificationOf(bert.UserId));
        var laptopKey = laptop.E2ee.NewestVaultKey!;

        // The laptop is lost: removing it makes the next vault key, and the
        // record goes under that one.
        await phone.Api.RemoveAccountDeviceAsync(new RemoveAccountDeviceRequest(DeviceId: laptop.E2ee.DeviceId!.Value));
        await phone.E2ee.RefreshVaultAsync();
        var resealed = await phone.Api.GetVaultRecordAsync(VaultRecordKinds.Trust);
        Assert.Equal(laptopKey.Version + 1, resealed!.Version);

        // The tablet goes on with the new key, reading and writing.
        await VerifyAsync(tablet, carla.UserId);
        await tablet.E2ee.SyncVerificationsAsync();
        await phone.E2ee.SyncVerificationsAsync();
        foreach (var device in new[] { phone, tablet })
        {
            Assert.Equal(ContactVerification.Verified, device.E2ee.VerificationOf(bert.UserId));
            Assert.Equal(ContactVerification.Verified, device.E2ee.VerificationOf(carla.UserId));
        }

        // What the laptop's key opens ends with its removal.
        var record = await phone.Api.GetVaultRecordAsync(VaultRecordKinds.Trust);
        Assert.Equal(resealed.Version, record!.Version);
        Assert.Null(AccountVaultCrypto.TryOpenRecord(laptopKey, phone.UserId, VaultRecordKinds.Trust, record.Revision, record.Box));
    }

    [Fact]
    public async Task A_new_device_does_not_take_another_identity_than_the_one_compared_and_takes_the_one_compared_elsewhere()
    {
        var (bert, _) = await AccountsAsync();
        using var __ = bert;
        using var phone = await ClientDevice.SignInAsync(_factory, "anna");
        await VerifyAsync(phone, bert.UserId);
        await phone.E2ee.SyncVerificationsAsync();

        // Bert starts over with a new identity (or the server names one).
        using var bertTablet = await ClientDevice.SignInAsync(_factory, "bert");
        await bertTablet.E2ee.CreateNewAccountIdentityAsync(ClientDevice.Password);

        // Anna's new tablet meets Bert for the first time: what the server
        // names is not what Anna compared, so it is not taken on trust.
        using var tablet = await ClientDevice.SignInAsync(_factory, "anna");
        await PairAsync(phone, tablet);
        Assert.NotNull(await tablet.E2ee.GetSafetyNumberAsync(bert.UserId));
        Assert.Contains(bert.UserId, tablet.E2ee.PendingDeviceChanges);
        Assert.Equal(ContactVerification.Changed, tablet.E2ee.VerificationOf(bert.UserId));
        var whisper = await tablet.Api.GetOrCreateWhisperAsync(bert.UserId);
        var refused = await Assert.ThrowsAsync<E2eeException>(() =>
            tablet.E2ee.EncryptWhisperAsync(whisper.Id, bert.UserId, "hallo", ClientNonce.Create()));
        Assert.Equal(E2eeService.DevicesChangedText, refused.Message);

        // Anna accepts the change on her phone and compares the new number
        // with Bert: the tablet takes exactly that identity, without asking.
        await phone.E2ee.GetSafetyNumberAsync(bert.UserId);
        Assert.True(phone.E2ee.AcceptPendingDeviceChanges());
        var compared = await phone.E2ee.GetSafetyNumberAsync(bert.UserId);
        Assert.Equal(SafetyNumberCheck.Verified, phone.E2ee.MarkVerified(bert.UserId, compared!));
        await phone.E2ee.SyncVerificationsAsync();

        var accepted = new TaskCompletionSource<IReadOnlyList<Guid>>(TaskCreationOptions.RunContinuationsAsynchronously);
        tablet.E2ee.IdentitiesAcceptedFromVault += accounts => accepted.TrySetResult(accounts);
        await tablet.E2ee.SyncVerificationsAsync();
        Assert.Equal([bert.UserId], await accepted.Task.WaitAsync(Patience));
        Assert.Empty(tablet.E2ee.PendingDeviceChanges);
        Assert.Equal(ContactVerification.Verified, tablet.E2ee.VerificationOf(bert.UserId));
        Assert.Equal(compared, await tablet.E2ee.GetSafetyNumberAsync(bert.UserId));

        var nonce = ClientNonce.Create();
        var envelope = await tablet.E2ee.EncryptWhisperAsync(whisper.Id, bert.UserId, "hallo", nonce);
        var read = await bertTablet.E2ee.TryDecryptWhisperAsync(whisper.Id, tablet.UserId, envelope, nonce, DateTimeOffset.UtcNow);
        Assert.Equal("hallo", read?.Text);
    }

    [Fact]
    public async Task A_change_accepted_without_comparing_holds_on_a_new_device_too()
    {
        var (bert, _) = await AccountsAsync();
        using var __ = bert;
        using var phone = await ClientDevice.SignInAsync(_factory, "anna");
        await VerifyAsync(phone, bert.UserId);

        // Bert starts over with a new identity; Anna accepts the change on
        // her phone without comparing the new number.
        using var bertTablet = await ClientDevice.SignInAsync(_factory, "bert");
        await bertTablet.E2ee.CreateNewAccountIdentityAsync(ClientDevice.Password);
        await phone.E2ee.GetSafetyNumberAsync(bert.UserId);
        Assert.True(phone.E2ee.AcceptPendingDeviceChanges());
        Assert.Equal(ContactVerification.Changed, phone.E2ee.VerificationOf(bert.UserId));
        await phone.E2ee.SyncVerificationsAsync();

        // Her new tablet goes by what she accepted: no second question, and
        // still not verified.
        using var tablet = await ClientDevice.SignInAsync(_factory, "anna");
        await PairAsync(phone, tablet);
        Assert.Equal(ContactVerification.Changed, tablet.E2ee.VerificationOf(bert.UserId));
        Assert.Equal(
            await phone.E2ee.GetSafetyNumberAsync(bert.UserId),
            await tablet.E2ee.GetSafetyNumberAsync(bert.UserId));
        Assert.Empty(tablet.E2ee.PendingDeviceChanges);

        var whisper = await tablet.Api.GetOrCreateWhisperAsync(bert.UserId);
        var nonce = ClientNonce.Create();
        var envelope = await tablet.E2ee.EncryptWhisperAsync(whisper.Id, bert.UserId, "hallo", nonce);
        var read = await bertTablet.E2ee.TryDecryptWhisperAsync(whisper.Id, tablet.UserId, envelope, nonce, DateTimeOffset.UtcNow);
        Assert.Equal("hallo", read?.Text);
    }

    [Fact]
    public async Task A_device_that_met_a_contact_before_it_was_confirmed_goes_by_the_identity_compared_elsewhere()
    {
        var (bert, _) = await AccountsAsync();
        using var __ = bert;
        using var phone = await ClientDevice.SignInAsync(_factory, "anna");
        await VerifyAsync(phone, bert.UserId);
        await phone.E2ee.SyncVerificationsAsync();

        // Another identity under Bert's name writes to Anna.
        using var bertTablet = await ClientDevice.SignInAsync(_factory, "bert");
        await bertTablet.E2ee.CreateNewAccountIdentityAsync(ClientDevice.Password);
        var whisper = await bertTablet.Api.GetOrCreateWhisperAsync(phone.UserId);
        var nonce = ClientNonce.Create();
        var envelope = await bertTablet.E2ee.EncryptWhisperAsync(whisper.Id, phone.UserId, "hallo", nonce);
        var message = await bertTablet.Api.SendWhisperMessageAsync(whisper.Id, new QuickReplyRequest(string.Empty, nonce, envelope));

        // Anna's new tablet, not confirmed yet, looks at the message: its
        // first look at Bert takes the identity the server names.
        using var tablet = await ClientDevice.SignInAsync(_factory, "anna");
        await tablet.E2ee.TryDecryptWhisperAsync(
            message.ConversationId, message.AuthorId, message.EncryptedContent!, message.ClientNonce, message.SentAt);
        Assert.Equal(ContactVerification.Unverified, tablet.E2ee.VerificationOf(bert.UserId));
        Assert.Empty(tablet.E2ee.PendingDeviceChanges);

        // Once confirmed, it learns what Anna compared on her phone and goes
        // by that: the identity it took on trust is a change to decide on.
        await PairAsync(phone, tablet);
        Assert.Contains(bert.UserId, tablet.E2ee.PendingDeviceChanges);
        Assert.Equal(ContactVerification.Changed, tablet.E2ee.VerificationOf(bert.UserId));
        var refused = await Assert.ThrowsAsync<E2eeException>(() =>
            tablet.E2ee.EncryptWhisperAsync(whisper.Id, bert.UserId, "hallo", ClientNonce.Create()));
        Assert.Equal(E2eeService.DevicesChangedText, refused.Message);
    }

    /// <summary>Anna (the first account) and two contacts with a device each, Bert and Carla.</summary>
    private async Task<(ClientDevice Bert, ClientDevice Carla)> AccountsAsync()
    {
        var admin = await _factory.RegisterFirstAdminAsync("anna");
        await _factory.RegisterInvitedUserAsync(admin.AccessToken, "bert");
        await _factory.RegisterInvitedUserAsync(admin.AccessToken, "carla");
        return (await ClientDevice.SignInAsync(_factory, "bert"), await ClientDevice.SignInAsync(_factory, "carla"));
    }

    /// <summary>The owner compares the number on screen with the contact's and says they match.</summary>
    private static async Task VerifyAsync(ClientDevice device, Guid peer)
    {
        var number = await device.E2ee.GetSafetyNumberAsync(peer);
        Assert.NotNull(number);
        Assert.Equal(SafetyNumberCheck.Verified, device.E2ee.MarkVerified(peer, number));
        Assert.Equal(ContactVerification.Verified, device.E2ee.VerificationOf(peer));
    }

    private static async Task PairAsync(ClientDevice holder, ClientDevice added)
    {
        await holder.E2ee.RefreshAccountIdentityAsync();
        added.E2ee.ShowDevicePairingQr();
        await holder.E2ee.ApproveDeviceByQrAsync(added.E2ee.Pairing.QrText);
        await added.E2ee.TakeIdentityTransfersAsync();
        Assert.Equal(AccountIdentityStatus.Certified, added.E2ee.IdentityStatus);
        Assert.True(added.E2ee.HoldsAccountKeys);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + Patience;
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "The condition did not hold in time.");
            await Task.Delay(100);
        }
    }

    private RealtimeClient CreateRealtime(ClientDevice device)
    {
        var realtime = new RealtimeClient(device.Api, new ServerTrust())
        {
            KeeperInterval = TimeSpan.FromMilliseconds(200),
            HandlerOverride = () => _factory.Server.CreateHandler()
        };
        realtime.Configure(_factory.Server.BaseAddress);
        return realtime;
    }

    /// <summary>Between a device and the server: lets something happen right before the device's next write of a record.</summary>
    private sealed class RecordRace
    {
        private Func<Task>? _beforeNextWrite;

        public Func<Task>? BeforeNextWrite
        {
            set => Volatile.Write(ref _beforeNextWrite, value);
        }

        /// <summary>What the server answered to each of the device's writes of a record.</summary>
        public List<HttpStatusCode> WriteResults { get; } = [];

        public HttpMessageHandler Wrap(HttpMessageHandler inner) => new Handler(this, inner);

        private sealed class Handler(RecordRace race, HttpMessageHandler inner) : DelegatingHandler(inner)
        {
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                var write = request.Method == HttpMethod.Put &&
                            request.RequestUri?.AbsolutePath.StartsWith("/api/e2ee/vault/records/", StringComparison.Ordinal) == true;
                if (write && Interlocked.Exchange(ref race._beforeNextWrite, null) is { } before)
                {
                    await before();
                }

                var response = await base.SendAsync(request, cancellationToken);
                if (write)
                {
                    lock (race.WriteResults)
                    {
                        race.WriteResults.Add(response.StatusCode);
                    }
                }

                return response;
            }
        }
    }

    /// <summary>Between a device and the server: answers the device's next read of a record with one of the test's.</summary>
    private sealed class RecordReplay
    {
        private VaultRecordDto? _next;

        /// <summary>Handed out once, at the next read; null once it was.</summary>
        public VaultRecordDto? Next
        {
            get => Volatile.Read(ref _next);
            set => Volatile.Write(ref _next, value);
        }

        public HttpMessageHandler Wrap(HttpMessageHandler inner) => new Handler(this, inner);

        private sealed class Handler(RecordReplay replay, HttpMessageHandler inner) : DelegatingHandler(inner)
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                if (request.Method == HttpMethod.Get &&
                    request.RequestUri?.AbsolutePath.StartsWith("/api/e2ee/vault/records/", StringComparison.Ordinal) == true &&
                    Interlocked.Exchange(ref replay._next, null) is { } record)
                {
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(record) });
                }

                return base.SendAsync(request, cancellationToken);
            }
        }
    }
}
