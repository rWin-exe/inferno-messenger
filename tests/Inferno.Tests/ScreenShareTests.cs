using Microsoft.Extensions.Logging.Abstractions;
using Inferno.Server.Data;
using Inferno.Server.Services;
using Inferno.Shared;
using Inferno.Shared.Crypto;
using Xunit;

namespace Inferno.Tests;

public sealed class ScreenShareTests : IDisposable
{
    private readonly SqliteTestFactory _factory = new();
    private readonly Guid _user = Guid.NewGuid();
    private readonly Guid _channel = Guid.NewGuid();

    // A screen share belongs to the call: the member shares from the voice
    // of the room.
    private readonly VoiceSessionManager _voice = new(NullLogger<VoiceSessionManager>.Instance);

    public ScreenShareTests()
    {
        using var db = _factory.CreateDbContext();
        db.Users.Add(new User
        {
            Id = _user,
            Username = "screen",
            DisplayName = "Screen",
            PasswordHash = "not-used",
            Role = InfernoRoles.Member,
            Accent = "#F2A65A",
            Status = string.Empty,
            CreatedAt = DateTimeOffset.UtcNow,
            LastSeenAt = DateTimeOffset.UtcNow
        });
        db.Channels.Add(new Channel
        {
            Id = _channel,
            Name = "lobby",
            Topic = "Screen",
            Position = 0,
            IsDefault = true,
            CreatedAt = DateTimeOffset.UtcNow
        });
        db.SaveChanges();
        _voice.Create(_user, _channel, "connection", 8);
    }

    /// <summary>An image sealed with some key of a call: all the server can check is its shape.</summary>
    private byte[] Frame() => ScreenFrameCrypto.Seal(
        System.Security.Cryptography.RandomNumberGenerator.GetBytes(32), _channel, Guid.NewGuid(), _user, 1, [1, 2, 3]);

    [Fact]
    public async Task ScreenShare_RelaysLatestFrame_AndStops()
    {
        var channelService = new ChannelService(
            _factory,
            new PresenceService(),
            TimeProvider.System,
            NullLogger<ChannelService>.Instance);
        var service = new ScreenShareService(
            channelService,
            _voice,
            TimeProvider.System,
            NullLogger<ScreenShareService>.Instance);
        var sealedFrame = Frame();

        var started = await service.StartAsync(_user, "Screen", _channel, CancellationToken.None);
        Assert.Equal(_channel, started.ChannelId);
        await service.UploadFrameAsync(_user, _channel, sealedFrame, CancellationToken.None);

        var frame = await service.GetFrameAsync(_user, _channel, CancellationToken.None);
        Assert.NotNull(frame);
        Assert.Equal(sealedFrame, frame.Bytes);
        Assert.Equal(1, frame.Info.Version);

        var stopped = service.Stop(_user, _channel);
        Assert.NotNull(stopped);
        Assert.Null(await service.GetInfoAsync(_user, _channel, CancellationToken.None));
    }

    [Fact]
    public async Task InvalidFrames_AreRejected()
    {
        var channelService = new ChannelService(
            _factory,
            new PresenceService(),
            TimeProvider.System,
            NullLogger<ChannelService>.Instance);
        var service = new ScreenShareService(
            channelService,
            _voice,
            TimeProvider.System,
            NullLogger<ScreenShareService>.Instance);
        await service.StartAsync(_user, "Screen", _channel, CancellationToken.None);

        await Assert.ThrowsAsync<ChatException>(() =>
            service.UploadFrameAsync(_user, _channel, [1, 2, 3, 4], CancellationToken.None));
        // A plain image is not taken any more: the server only holds sealed ones.
        await Assert.ThrowsAsync<ChatException>(() =>
            service.UploadFrameAsync(_user, _channel, [0xFF, 0xD8, 0xFF, 0xD9], CancellationToken.None));
        await Assert.ThrowsAsync<ChatException>(() =>
            service.UploadFrameAsync(Guid.NewGuid(), _channel, Frame(), CancellationToken.None));
    }

    public void Dispose() => _factory.Dispose();

    [Fact]
    public async Task Sharing_And_Watching_Need_The_Voice_Of_The_Room()
    {
        var service = new ScreenShareService(
            new ChannelService(_factory, new PresenceService(), TimeProvider.System, NullLogger<ChannelService>.Instance),
            _voice,
            TimeProvider.System,
            NullLogger<ScreenShareService>.Instance);
        var outsider = Guid.NewGuid();
        using (var db = _factory.CreateDbContext())
        {
            db.Users.Add(new User
            {
                Id = outsider,
                Username = "outsider",
                DisplayName = "Outsider",
                PasswordHash = "not-used",
                Role = InfernoRoles.Member,
                Accent = "#F2A65A",
                Status = string.Empty,
                CreatedAt = DateTimeOffset.UtcNow,
                LastSeenAt = DateTimeOffset.UtcNow
            });
            await db.SaveChangesAsync();
        }

        // Not in the call: neither sharing nor the ciphertext.
        var refused = await Assert.ThrowsAsync<ChatException>(() =>
            service.StartAsync(outsider, "Outsider", _channel, CancellationToken.None));
        Assert.Equal(ScreenShareService.NeedsVoiceCode, refused.Code);
        await service.StartAsync(_user, "Screen", _channel, CancellationToken.None);
        await service.UploadFrameAsync(_user, _channel, Frame(), CancellationToken.None);
        var notWatching = await Assert.ThrowsAsync<ChatException>(() =>
            service.GetFrameAsync(outsider, _channel, CancellationToken.None));
        Assert.Equal(ScreenShareService.NeedsVoiceCode, notWatching.Code);

        // In the call it is there.
        _voice.Create(outsider, _channel, "other-connection", 8);
        Assert.NotNull(await service.GetFrameAsync(outsider, _channel, CancellationToken.None));
    }

    [Fact]
    public async Task A_share_without_frames_ends_and_is_announced_once()
    {
        var clock = new TestClock(DateTimeOffset.UtcNow);
        var service = new ScreenShareService(
            new ChannelService(_factory, new PresenceService(), clock, NullLogger<ChannelService>.Instance),
            _voice,
            clock,
            NullLogger<ScreenShareService>.Instance);
        var started = await service.StartAsync(_user, "Screen", _channel, CancellationToken.None);
        await service.UploadFrameAsync(_user, _channel, Frame(), CancellationToken.None);

        clock.Advance(TimeSpan.FromSeconds(11));
        Assert.Empty(service.CollectExpired());

        // The owner's client crashed: no frame for more than 12 seconds.
        clock.Advance(TimeSpan.FromSeconds(2));
        var expired = Assert.Single(service.CollectExpired());
        Assert.Equal(_channel, expired.ChannelId);
        Assert.Equal(_user, expired.OwnerId);
        Assert.Equal(started.StartedAt, expired.StartedAt);
        Assert.Empty(service.CollectExpired());
        Assert.Null(await service.GetInfoAsync(_user, _channel, CancellationToken.None));
    }

    [Fact]
    public async Task A_share_that_ended_while_the_room_was_looked_at_is_still_announced()
    {
        var clock = new TestClock(DateTimeOffset.UtcNow);
        var service = new ScreenShareService(
            new ChannelService(_factory, new PresenceService(), clock, NullLogger<ChannelService>.Instance),
            _voice,
            clock,
            NullLogger<ScreenShareService>.Instance);
        await service.StartAsync(_user, "Screen", _channel, CancellationToken.None);
        clock.Advance(TimeSpan.FromSeconds(13));

        // A viewer's request drops it first, without telling anyone.
        Assert.Null(await service.GetFrameAsync(_user, _channel, CancellationToken.None));

        Assert.Single(service.CollectExpired());
    }

    [Fact]
    public async Task An_ended_share_is_not_announced_over_a_newer_one()
    {
        var clock = new TestClock(DateTimeOffset.UtcNow);
        var service = new ScreenShareService(
            new ChannelService(_factory, new PresenceService(), clock, NullLogger<ChannelService>.Instance),
            _voice,
            clock,
            NullLogger<ScreenShareService>.Instance);
        await service.StartAsync(_user, "Screen", _channel, CancellationToken.None);
        clock.Advance(TimeSpan.FromSeconds(13));

        // The owner restarted the app and shares again before the sweep.
        var restarted = await service.StartAsync(_user, "Screen", _channel, CancellationToken.None);

        Assert.Empty(service.CollectExpired());
        Assert.Equal(restarted.StartedAt, (await service.GetInfoAsync(_user, _channel, CancellationToken.None))?.StartedAt);
    }

    [Fact]
    public async Task Only_the_sharing_member_counts_as_sharing()
    {
        var service = new ScreenShareService(
            new ChannelService(_factory, new PresenceService(), TimeProvider.System, NullLogger<ChannelService>.Instance),
            _voice,
            TimeProvider.System,
            NullLogger<ScreenShareService>.Instance);

        // Checked before a frame upload is read at all.
        Assert.False(service.IsSharing(_user, _channel));
        await service.StartAsync(_user, "Screen", _channel, CancellationToken.None);
        Assert.True(service.IsSharing(_user, _channel));
        Assert.False(service.IsSharing(Guid.NewGuid(), _channel));
        Assert.False(service.IsSharing(_user, Guid.NewGuid()));

        service.Stop(_user, _channel);
        Assert.False(service.IsSharing(_user, _channel));
    }

    [Fact]
    public void An_account_has_a_bounded_number_of_frame_responses_in_flight()
    {
        var service = new ScreenShareService(
            new ChannelService(_factory, new PresenceService(), TimeProvider.System, NullLogger<ChannelService>.Instance),
            _voice,
            TimeProvider.System,
            NullLogger<ScreenShareService>.Instance);

        for (var index = 0; index < ScreenShareService.MaxFrameReadsPerUser; index++)
        {
            Assert.True(service.TryBeginFrameRead(_user));
        }

        // A viewer that polls frames and reads at a trickle must not pile
        // up responses without end.
        Assert.False(service.TryBeginFrameRead(_user));
        Assert.True(service.TryBeginFrameRead(Guid.NewGuid()));

        service.EndFrameRead(_user);
        Assert.True(service.TryBeginFrameRead(_user));
        Assert.False(service.TryBeginFrameRead(_user));
    }

    [Fact]
    public async Task A_frame_is_delivered_in_pieces_and_completely()
    {
        var frame = new byte[300_000];
        Random.Shared.NextBytes(frame);
        var context = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        using var body = new MemoryStream();
        context.Response.Body = body;

        await ScreenShareService.WriteFrameAsync(context, frame);

        Assert.Equal("application/octet-stream", context.Response.ContentType);
        Assert.Equal(frame.Length, context.Response.ContentLength);
        Assert.Equal(frame, body.ToArray());
    }
}
