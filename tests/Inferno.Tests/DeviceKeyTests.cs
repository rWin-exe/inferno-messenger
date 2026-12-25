using Microsoft.Extensions.Logging.Abstractions;
using Inferno.Server.Services;
using Inferno.Shared.Contracts;
using Inferno.Shared.Crypto;
using Xunit;

namespace Inferno.Tests;

public sealed class DeviceKeyTests : IDisposable
{
    private readonly SqliteTestFactory _factory = new();
    private readonly Guid _user = Guid.NewGuid();
    private readonly Guid _other = Guid.NewGuid();

    public DeviceKeyTests()
    {
        using var db = _factory.CreateDbContext();
        db.Users.AddRange(CreateUser(_user, "keys"), CreateUser(_other, "other"));
        db.SaveChanges();
    }

    [Fact]
    public async Task DeviceKeys_CanBeRegisteredAndSharedPublicly()
    {
        var service = new DeviceKeyService(
            _factory,
            TimeProvider.System,
            NullLogger<DeviceKeyService>.Instance);
        var pair = E2eeCrypto.GenerateKeyPair();
        var signing = E2eeCrypto.GenerateSigningKeyPair();
        var deviceId = Guid.NewGuid();

        var registered = await service.RegisterAsync(
            _user,
            TestDevices.Request(_user, deviceId, "Testgerät", pair.PublicKey, signing),
            CancellationToken.None);
        Assert.Equal(deviceId, registered.DeviceId);
        Assert.Equal("Testgerät", registered.Name);

        var own = await service.GetMineAsync(_user, CancellationToken.None);
        Assert.Single(own);
        var peer = await service.GetForUserAsync(_user, _user, CancellationToken.None);
        Assert.Single(peer);
        Assert.Equal(pair.PublicKey, peer[0].PublicKey);

        await service.RevokeAsync(_user, deviceId, CancellationToken.None);
        Assert.Empty(await service.GetMineAsync(_user, CancellationToken.None));
        var historical = await service.GetForUserAsync(_user, _user, CancellationToken.None);
        Assert.Single(historical);
        Assert.NotNull(historical[0].RevokedAt);
    }

    [Fact]
    public async Task A_Banned_Authors_Keys_Stay_Available_For_Verifying_Their_History()
    {
        var service = new DeviceKeyService(
            _factory,
            TimeProvider.System,
            NullLogger<DeviceKeyService>.Instance);
        var pair = E2eeCrypto.GenerateKeyPair();
        var signing = E2eeCrypto.GenerateSigningKeyPair();
        await service.RegisterAsync(
            _user,
            TestDevices.Request(_user, Guid.NewGuid(), "Testgerät", pair.PublicKey, signing),
            CancellationToken.None);

        await using (var db = _factory.CreateDbContext())
        {
            var user = db.Users.Single(item => item.Id == _user);
            user.BannedAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync();
        }

        // Their encrypted messages are still in the rooms; readers need the
        // signing key to verify and show them.
        var keys = await service.GetForUserAsync(_user, _user, CancellationToken.None);
        Assert.Equal(signing.PublicKey, Assert.Single(keys).SigningPublicKey);

        await Assert.ThrowsAsync<ChatException>(() => service.GetForUserAsync(Guid.NewGuid(), _user, CancellationToken.None));
    }

    [Fact]
    public async Task A_Device_Id_Cannot_Be_Claimed_By_Another_User()
    {
        var service = new DeviceKeyService(
            _factory,
            TimeProvider.System,
            NullLogger<DeviceKeyService>.Instance);
        var pair = E2eeCrypto.GenerateKeyPair();
        var signing = E2eeCrypto.GenerateSigningKeyPair();
        var deviceId = Guid.NewGuid();

        await service.RegisterAsync(
            _user,
            TestDevices.Request(_user, deviceId, "Owner device", pair.PublicKey, signing),
            CancellationToken.None);

        var exception = await Assert.ThrowsAsync<ChatException>(() =>
            service.RegisterAsync(
                _other,
                TestDevices.Request(_other, deviceId, "Stolen device", pair.PublicKey, signing),
                CancellationToken.None));
        Assert.Equal("device_id_invalid", exception.Code);
    }

    [Fact]
    public async Task A_Revoked_Device_Cannot_Reactivate_Itself_Or_Swap_Keys()
    {
        var service = new DeviceKeyService(
            _factory,
            TimeProvider.System,
            NullLogger<DeviceKeyService>.Instance);
        var pair = E2eeCrypto.GenerateKeyPair();
        var signing = E2eeCrypto.GenerateSigningKeyPair();
        var deviceId = Guid.NewGuid();
        var request = TestDevices.Request(_user, deviceId, "Laptop", pair.PublicKey, signing);
        await service.RegisterAsync(_user, request, CancellationToken.None);

        // Re-registering the same keys is the normal start-up path.
        await service.RegisterAsync(_user, request with { Name = "Laptop (neu)" }, CancellationToken.None);

        // Someone with a session must not rebind the device ID to own keys.
        var otherPair = E2eeCrypto.GenerateKeyPair();
        var swap = await Assert.ThrowsAsync<ChatException>(() => service.RegisterAsync(
            _user,
            request with { PublicKey = otherPair.PublicKey },
            CancellationToken.None));
        Assert.Equal("device_key_mismatch", swap.Code);

        // After a revocation the device stays revoked.
        await service.RevokeAsync(_user, deviceId, CancellationToken.None);
        var revived = await Assert.ThrowsAsync<ChatException>(() =>
            service.RegisterAsync(_user, request, CancellationToken.None));
        Assert.Equal("device_revoked", revived.Code);
        Assert.Empty(await service.GetMineAsync(_user, CancellationToken.None));
    }

    [Fact]
    public async Task InvalidDeviceKey_Is_Rejected()
    {
        var service = new DeviceKeyService(
            _factory,
            TimeProvider.System,
            NullLogger<DeviceKeyService>.Instance);
        await Assert.ThrowsAsync<ChatException>(() =>
            service.RegisterAsync(
                _user,
                new Inferno.Shared.Contracts.RegisterDeviceKeyRequest(
                    Guid.NewGuid(),
                    "Broken",
                    "not-a-public-key",
                    "not-a-signing-key",
                    "not-a-kem-key"),
                CancellationToken.None));
    }

    [Fact]
    public async Task Only_a_new_device_counts_as_created_and_a_revocation_is_reported_once()
    {
        var service = new DeviceKeyService(
            _factory,
            TimeProvider.System,
            NullLogger<DeviceKeyService>.Instance);
        var request = TestDevices.Request(_user, Guid.NewGuid(),
            "Laptop",
            E2eeCrypto.GenerateKeyPair().PublicKey,
            E2eeCrypto.GenerateSigningKeyPair());

        var first = await service.RegisterWithOutcomeAsync(_user, request, CancellationToken.None);
        var again = await service.RegisterWithOutcomeAsync(_user, request, CancellationToken.None);

        Assert.True(first.Created);
        Assert.False(again.Created);
        Assert.Equal("Laptop", await service.RevokeAsync(_user, request.DeviceId, CancellationToken.None));
        Assert.Null(await service.RevokeAsync(_user, request.DeviceId, CancellationToken.None));
    }

    [Fact]
    public async Task Revoking_a_device_again_does_not_move_its_revocation_time()
    {
        var clock = new TestClock(new DateTimeOffset(2026, 11, 19, 10, 0, 0, TimeSpan.Zero));
        var service = new DeviceKeyService(_factory, clock, NullLogger<DeviceKeyService>.Instance);
        var deviceId = Guid.NewGuid();
        await service.RegisterAsync(
            _user,
            TestDevices.Request(_user, deviceId,
                "Stolen laptop",
                E2eeCrypto.GenerateKeyPair().PublicKey,
                E2eeCrypto.GenerateSigningKeyPair()),
            CancellationToken.None);

        await service.RevokeAsync(_user, deviceId, CancellationToken.None);
        var revokedAt = clock.Now;
        clock.Advance(TimeSpan.FromDays(2));
        await service.RevokeAsync(_user, deviceId, CancellationToken.None);

        var key = Assert.Single(await service.GetForUserAsync(_user, _user, CancellationToken.None));
        Assert.Equal(revokedAt, key.RevokedAt);
    }

    [Fact]
    public async Task Another_Member_Gets_The_Keys_Without_The_Device_Name_And_Its_Last_Use()
    {
        var service = new DeviceKeyService(
            _factory,
            TimeProvider.System,
            NullLogger<DeviceKeyService>.Instance);
        var pair = E2eeCrypto.GenerateKeyPair();
        var signing = E2eeCrypto.GenerateSigningKeyPair();
        await service.RegisterAsync(
            _user,
            TestDevices.Request(_user, Guid.NewGuid(), "Annas Laptop", pair.PublicKey, signing),
            CancellationToken.None);

        // Encrypting to a device takes its keys. What it is called and when
        // it was last used stays with its owner.
        var forOthers = Assert.Single(await service.GetForUserAsync(_user, _other, CancellationToken.None));
        Assert.Equal(pair.PublicKey, forOthers.PublicKey);
        Assert.Equal(signing.PublicKey, forOthers.SigningPublicKey);
        Assert.Empty(forOthers.Name);
        Assert.Equal(forOthers.CreatedAt, forOthers.LastSeenAt);

        var forOwner = Assert.Single(await service.GetForUserAsync(_user, _user, CancellationToken.None));
        Assert.Equal("Annas Laptop", forOwner.Name);
    }

    [Fact]
    public async Task The_first_device_brings_the_identity_and_only_a_replacement_changes_it()
    {
        var service = new DeviceKeyService(_factory, TimeProvider.System, NullLogger<DeviceKeyService>.Instance);
        var identity = TestDevices.IdentityOf(_user);
        var pair = E2eeCrypto.GenerateKeyPair();
        var signing = E2eeCrypto.GenerateSigningKeyPair();
        var deviceId = Guid.NewGuid();

        // Without the identity, the first device is refused.
        Assert.Equal("identity_required", (await Assert.ThrowsAsync<ChatException>(() => service.RegisterAsync(
            _user,
            TestDevices.Request(_user, deviceId, "Laptop", pair.PublicKey, signing, certified: false),
            CancellationToken.None))).Code);

        var device = await service.RegisterAsync(
            _user,
            TestDevices.Request(_user, deviceId, "Laptop", pair.PublicKey, signing),
            CancellationToken.None);
        Assert.Equal(identity.PublicKey, device.AccountIdentityKey);
        Assert.True(AccountIdentityCrypto.IsCertified(
            identity.PublicKey, device.IdentitySignature, _user, deviceId, pair.PublicKey, signing.PublicKey, device.KemPublicKey));
        Assert.Equal(identity.PublicKey, Assert.Single(await service.GetForUsersAsync([_user], CancellationToken.None)).AccountIdentityKey);

        // A later device that brings another identity is refused; one
        // without a certificate waits for the first to confirm it.
        var other = AccountIdentityCrypto.Generate();
        var laterId = Guid.NewGuid();
        var later = E2eeCrypto.GenerateKeyPair();
        var laterRequest = TestDevices.Request(_user, laterId, "Phone", later.PublicKey, signing, certified: false);
        Assert.Equal("identity_exists", (await Assert.ThrowsAsync<ChatException>(() => service.RegisterAsync(
            _user,
            laterRequest with
            {
                IdentityKey = other.PublicKey,
                IdentitySignature = AccountIdentityCrypto.CertifyDevice(
                    other.PrivateKey, _user, laterId, later.PublicKey, signing.PublicKey, laterRequest.KemPublicKey)
            },
            CancellationToken.None))).Code);
        Assert.Null((await service.RegisterAsync(_user, laterRequest, CancellationToken.None)).IdentitySignature);

        // A replacement has to come with the new identity's certificate for the calling device.
        var replacement = AccountIdentityCrypto.Generate();
        var forOtherDevice = AccountIdentityCrypto.CertifyDevice(
            replacement.PrivateKey, _user, laterId, later.PublicKey, signing.PublicKey, laterRequest.KemPublicKey);
        Assert.Equal("device_certificate_invalid", (await Assert.ThrowsAsync<ChatException>(() => service.ReplaceIdentityAsync(
            _user,
            new ReplaceAccountIdentityRequest(replacement.PublicKey, deviceId, forOtherDevice, "unused"),
            CancellationToken.None))).Code);
        await Assert.ThrowsAsync<ChatException>(() => service.ReplaceIdentityAsync(
            _user,
            new ReplaceAccountIdentityRequest("not a key", deviceId, forOtherDevice, "unused"),
            CancellationToken.None));

        var certificate = AccountIdentityCrypto.CertifyDevice(
            replacement.PrivateKey, _user, deviceId, pair.PublicKey, signing.PublicKey, device.KemPublicKey);
        Assert.True(await service.ReplaceIdentityAsync(
            _user,
            new ReplaceAccountIdentityRequest(replacement.PublicKey, deviceId, certificate, "unused"),
            CancellationToken.None));
        var after = await service.GetMineAsync(_user, CancellationToken.None);
        Assert.All(after, key => Assert.Equal(replacement.PublicKey, key.AccountIdentityKey));
        Assert.Equal(certificate, after.Single(key => key.DeviceId == deviceId).IdentitySignature);
        Assert.Null(after.Single(key => key.DeviceId == laterId).IdentitySignature);
    }

    [Fact]
    public async Task Only_a_certificate_that_holds_is_stored()
    {
        var service = new DeviceKeyService(_factory, TimeProvider.System, NullLogger<DeviceKeyService>.Instance);
        var identity = TestDevices.IdentityOf(_user);
        var signing = E2eeCrypto.GenerateSigningKeyPair();
        var first = E2eeCrypto.GenerateKeyPair();
        await service.RegisterAsync(
            _user,
            TestDevices.Request(_user, Guid.NewGuid(), "Laptop", first.PublicKey, signing),
            CancellationToken.None);
        var pair = E2eeCrypto.GenerateKeyPair();
        var deviceId = Guid.NewGuid();
        var kem = TestDevices.KemOf(deviceId).PublicKey;
        await service.RegisterAsync(
            _user,
            TestDevices.Request(_user, deviceId, "Phone", pair.PublicKey, signing, certified: false),
            CancellationToken.None);

        // Signed by another identity, for another device or without the KEM key: refused.
        var forged = AccountIdentityCrypto.CertifyDevice(AccountIdentityCrypto.Generate().PrivateKey, _user, deviceId, pair.PublicKey, signing.PublicKey, kem);
        Assert.Equal("device_certificate_invalid", (await Assert.ThrowsAsync<ChatException>(() =>
            service.CertifyAsync(_user, deviceId, forged, CancellationToken.None))).Code);
        var otherDevice = AccountIdentityCrypto.CertifyDevice(identity.PrivateKey, _user, Guid.NewGuid(), pair.PublicKey, signing.PublicKey, kem);
        await Assert.ThrowsAsync<ChatException>(() => service.CertifyAsync(_user, deviceId, otherDevice, CancellationToken.None));
        var otherKem = AccountIdentityCrypto.CertifyDevice(
            identity.PrivateKey, _user, deviceId, pair.PublicKey, signing.PublicKey, HybridKem.GenerateKemKeyPair().PublicKey);
        await Assert.ThrowsAsync<ChatException>(() => service.CertifyAsync(_user, deviceId, otherKem, CancellationToken.None));
        // Not another account's device.
        await Assert.ThrowsAsync<ChatException>(() => service.CertifyAsync(_other, deviceId, otherDevice, CancellationToken.None));
        Assert.Null((await service.GetMineAsync(_user, CancellationToken.None)).Single(key => key.DeviceId == deviceId).IdentitySignature);

        var valid = AccountIdentityCrypto.CertifyDevice(identity.PrivateKey, _user, deviceId, pair.PublicKey, signing.PublicKey, kem);
        await service.CertifyAsync(_user, deviceId, valid, CancellationToken.None);
        Assert.Equal(valid, (await service.GetMineAsync(_user, CancellationToken.None)).Single(key => key.DeviceId == deviceId).IdentitySignature);

        // A registration with a wrong certificate is refused as well.
        var tabletId = Guid.NewGuid();
        Assert.Equal("device_certificate_invalid", (await Assert.ThrowsAsync<ChatException>(() => service.RegisterAsync(
            _user,
            TestDevices.Request(_user, tabletId, "Tablet", pair.PublicKey, signing, forged),
            CancellationToken.None))).Code);
    }

    [Fact]
    public void Identity_transfers_reach_their_device_once_and_expire()
    {
        var clock = new ManualTime(DateTimeOffset.UtcNow);
        var store = new IdentityTransferStore(clock);
        var from = Guid.NewGuid();
        var target = Guid.NewGuid();
        store.Put(_user, new Inferno.Shared.Contracts.IdentityTransferRequest(from, target, "envelope-1"));
        store.Put(_user, new Inferno.Shared.Contracts.IdentityTransferRequest(from, Guid.NewGuid(), "envelope-2"));

        Assert.Empty(store.Take(_other, target));
        Assert.Equal("envelope-1", Assert.Single(store.Take(_user, target)).Envelope);
        Assert.Empty(store.Take(_user, target));

        store.Put(_user, new Inferno.Shared.Contracts.IdentityTransferRequest(from, target, "envelope-3"));
        clock.Advance(IdentityTransferStore.Lifetime + TimeSpan.FromSeconds(1));
        Assert.Empty(store.Take(_user, target));
    }

    private sealed class ManualTime(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }

    [Fact]
    public async Task At_the_registration_limit_revoked_keys_no_message_needs_are_removed()
    {
        var service = new DeviceKeyService(_factory, TimeProvider.System, NullLogger<DeviceKeyService>.Instance);
        var devices = await SeedRevokedDevicesAsync(DeviceKeyService.MaxRegisteredDevicesPerUser);
        var inRoom = devices[3];
        var inWhisper = devices[150];
        await AddEncryptedMessagesAsync(roomSender: inRoom, whisperSender: inWhisper);

        var pair = E2eeCrypto.GenerateKeyPair();
        var signing = E2eeCrypto.GenerateSigningKeyPair();
        var registered = await service.RegisterAsync(
            _user,
            TestDevices.Request(_user, Guid.NewGuid(), "Neu", pair.PublicKey, signing),
            CancellationToken.None);

        // The keys that signed stored messages stay for verifying them.
        await using var db = _factory.CreateDbContext();
        var left = db.DeviceKeys.Where(key => key.UserId == _user).Select(key => key.Id).ToHashSet();
        Assert.Equal(new HashSet<Guid> { inRoom, inWhisper, registered.DeviceId }, left);
        Assert.Equal(2, db.DeviceKeys.Count(key => key.UserId == _other));
    }

    [Fact]
    public async Task The_limit_still_holds_when_every_revoked_key_is_needed()
    {
        var service = new DeviceKeyService(_factory, TimeProvider.System, NullLogger<DeviceKeyService>.Instance);
        var devices = await SeedRevokedDevicesAsync(DeviceKeyService.MaxRegisteredDevicesPerUser);
        await using (var db = _factory.CreateDbContext())
        {
            var channel = await AddChannelAsync(db);
            foreach (var device in devices)
            {
                db.Messages.Add(EncryptedRoomMessage(channel, device));
            }

            await db.SaveChangesAsync();
        }

        var pair = E2eeCrypto.GenerateKeyPair();
        var signing = E2eeCrypto.GenerateSigningKeyPair();
        var error = await Assert.ThrowsAsync<ChatException>(() => service.RegisterAsync(
            _user,
            TestDevices.Request(_user, Guid.NewGuid(), "Neu", pair.PublicKey, signing),
            CancellationToken.None));
        Assert.Equal("device_limit_reached", error.Code);
        await using var verify = _factory.CreateDbContext();
        Assert.Equal(DeviceKeyService.MaxRegisteredDevicesPerUser, verify.DeviceKeys.Count(key => key.UserId == _user));
    }

    [Theory]
    [InlineData("{\"version\":1,\"senderUserId\":\"11111111-1111-1111-1111-111111111111\",\"wraps\":[{\"senderDeviceId\":\"x\"}],\"senderDeviceId\":\"22222222-2222-2222-2222-222222222222\"}", true)]
    [InlineData("{\"senderDeviceId\":\"22222222-2222-2222-2222-222222222222\"}", true)]
    [InlineData("{\"version\":1}", false)]
    [InlineData("{\"senderDeviceId\":42}", false)]
    [InlineData("not json", false)]
    [InlineData("", false)]
    public void The_sender_device_is_read_from_the_envelope(string envelope, bool found)
    {
        Assert.Equal(found, E2eeCrypto.TryGetSenderDeviceId(envelope, out var deviceId));
        Assert.Equal(found ? Guid.Parse("22222222-2222-2222-2222-222222222222") : Guid.Empty, deviceId);
    }

    private async Task<List<Guid>> SeedRevokedDevicesAsync(int count)
    {
        var ids = new List<Guid>(count);
        var pair = E2eeCrypto.GenerateKeyPair();
        var signing = E2eeCrypto.GenerateSigningKeyPair();
        var now = DateTimeOffset.UtcNow;
        await using var db = _factory.CreateDbContext();
        for (var index = 0; index < count; index++)
        {
            var id = Guid.NewGuid();
            ids.Add(id);
            db.DeviceKeys.Add(new Inferno.Server.Data.DeviceKey
            {
                Id = id,
                UserId = _user,
                Name = $"Gerät {index}",
                PublicKey = pair.PublicKey,
                SigningPublicKey = signing.PublicKey,
                KemPublicKey = "kem",
                CreatedAt = now.AddDays(-index - 2),
                LastSeenAt = now.AddDays(-index - 1),
                RevokedAt = now.AddDays(-index - 1)
            });
        }

        // Another account's revoked keys are not touched.
        foreach (var revoked in new[] { true, false })
        {
            db.DeviceKeys.Add(new Inferno.Server.Data.DeviceKey
            {
                Id = Guid.NewGuid(),
                UserId = _other,
                Name = "Fremd",
                PublicKey = pair.PublicKey,
                SigningPublicKey = signing.PublicKey,
                KemPublicKey = "kem",
                CreatedAt = now.AddDays(-5),
                LastSeenAt = now.AddDays(-5),
                RevokedAt = revoked ? now.AddDays(-4) : null
            });
        }

        await db.SaveChangesAsync();
        return ids;
    }

    private async Task AddEncryptedMessagesAsync(Guid roomSender, Guid whisperSender)
    {
        await using var db = _factory.CreateDbContext();
        var channel = await AddChannelAsync(db);
        db.Messages.Add(EncryptedRoomMessage(channel, roomSender));
        var (low, high) = _user.CompareTo(_other) < 0 ? (_user, _other) : (_other, _user);
        var conversation = Guid.NewGuid();
        db.DirectConversations.Add(new Inferno.Server.Data.DirectConversation
        {
            Id = conversation,
            UserLowId = low,
            UserHighId = high,
            CreatedAt = DateTimeOffset.UtcNow
        });
        db.DirectMessages.Add(new Inferno.Server.Data.DirectMessage
        {
            Id = Guid.NewGuid(),
            ConversationId = conversation,
            AuthorId = _user,
            EncryptedContent = Envelope(whisperSender),
            SentAt = DateTimeOffset.UtcNow
        });

        // A plaintext message and another author's envelope name no key of this account.
        db.Messages.Add(new Inferno.Server.Data.Message
        {
            Id = Guid.NewGuid(),
            ChannelId = channel,
            AuthorId = _user,
            Content = "Klartext",
            SentAt = DateTimeOffset.UtcNow
        });
        await db.SaveChangesAsync();
    }

    private static async Task<Guid> AddChannelAsync(Inferno.Server.Data.InfernoDbContext db)
    {
        var channel = new Inferno.Server.Data.Channel
        {
            Id = Guid.NewGuid(),
            Name = $"raum-{Guid.NewGuid():N}"[..12],
            Position = 0,
            CreatedAt = DateTimeOffset.UtcNow
        };
        db.Channels.Add(channel);
        await db.SaveChangesAsync();
        return channel.Id;
    }

    private Inferno.Server.Data.Message EncryptedRoomMessage(Guid channel, Guid senderDevice) => new()
    {
        Id = Guid.NewGuid(),
        ChannelId = channel,
        AuthorId = _user,
        Content = string.Empty,
        EncryptedContent = Envelope(senderDevice),
        SentAt = DateTimeOffset.UtcNow
    };

    private string Envelope(Guid senderDevice) =>
        $"{{\"version\":2,\"senderUserId\":\"{_user}\",\"senderDeviceId\":\"{senderDevice}\",\"keyId\":\"{Guid.NewGuid()}\",\"counter\":0}}";

    public void Dispose() => _factory.Dispose();

    private static Inferno.Server.Data.User CreateUser(Guid id, string username) => new()
    {
        Id = id,
        Username = username,
        DisplayName = username,
        PasswordHash = "not-used",
        Role = Inferno.Shared.InfernoRoles.Member,
        Accent = "#F2A65A",
        Status = string.Empty,
        CreatedAt = DateTimeOffset.UtcNow,
        LastSeenAt = DateTimeOffset.UtcNow
    };
}
