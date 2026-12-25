using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Inferno.Server.Configuration;
using Inferno.Server.Data;
using Inferno.Server.Security;
using Inferno.Server.Services;
using Inferno.Shared;
using Inferno.Shared.Contracts;
using Inferno.Shared.Crypto;
using Xunit;

namespace Inferno.Tests;

public sealed class AttachmentTests : IDisposable
{
    private readonly SqliteTestFactory _factory = new();
    private readonly string _dataDirectory = Path.Combine(
        Path.GetTempPath(),
        $"inferno-attachment-test-{Guid.NewGuid():N}");
    private readonly Guid _author = Guid.NewGuid();
    private readonly Guid _outsider = Guid.NewGuid();
    private readonly Guid _third = Guid.NewGuid();
    private readonly Guid _channel = Guid.NewGuid();
    private readonly Guid _privateChannel = Guid.NewGuid();

    public AttachmentTests()
    {
        Directory.CreateDirectory(_dataDirectory);
        using var db = _factory.CreateDbContext();
        db.Users.AddRange(
            CreateUser(_author, "author"),
            CreateUser(_outsider, "outsider"),
            CreateUser(_third, "third"));
        db.Channels.AddRange(
            new Channel
            {
                Id = _channel,
                Name = "lobby",
                Topic = "Test",
                Position = 0,
                IsDefault = true,
                CreatedAt = DateTimeOffset.UtcNow
            },
            new Channel
            {
                Id = _privateChannel,
                Name = "bunker",
                Topic = "Private",
                Position = 1,
                IsPrivate = true,
                OwnerId = _author,
                CreatedAt = DateTimeOffset.UtcNow
            });
        db.ChannelMembers.Add(new ChannelMember
        {
            ChannelId = _privateChannel,
            UserId = _author,
            JoinedAt = DateTimeOffset.UtcNow
        });
        db.SaveChanges();
    }

    [Fact]
    public async Task Uploads_that_are_never_sent_are_limited_per_member()
    {
        var attachmentService = CreateAttachmentService();
        async Task UploadAsync(Guid uploader, int index)
        {
            var bytes = System.Text.Encoding.UTF8.GetBytes($"pending {index}");
            await attachmentService.UploadAsync(
                uploader, new MemoryStream(bytes), $"datei-{index}.txt", "text/plain", CancellationToken.None);
        }

        for (var index = 0; index < attachmentService.MaxPendingUploads; index++)
        {
            await UploadAsync(_author, index);
        }

        var refused = await Assert.ThrowsAsync<ChatException>(() => UploadAsync(_author, 999));
        Assert.Equal("attachment_quota", refused.Code);

        // The endpoint asks the same question before it reads the body.
        var early = await Assert.ThrowsAsync<ChatException>(() =>
            attachmentService.EnsureUploadAllowedAsync(_author, 1024, CancellationToken.None));
        Assert.Equal("attachment_quota", early.Code);

        // Another member has a budget of their own.
        await attachmentService.EnsureUploadAllowedAsync(_outsider, 1024, CancellationToken.None);
        await UploadAsync(_outsider, 1);
    }

    [Fact]
    public async Task The_announced_size_is_checked_before_the_body_is_read()
    {
        var attachmentService = CreateAttachmentService();
        var max = new InfernoOptions().Limits.MaxAttachmentBytes;

        // Multipart framing is allowed on top of the largest file.
        await attachmentService.EnsureUploadAllowedAsync(_author, max + 1000, CancellationToken.None);
        await attachmentService.EnsureUploadAllowedAsync(_author, null, CancellationToken.None);

        var tooLarge = await Assert.ThrowsAsync<ChatException>(() => attachmentService.EnsureUploadAllowedAsync(
            _author,
            max + AttachmentService.MultipartOverheadAllowance + 1,
            CancellationToken.None));
        Assert.Equal("attachment_too_large", tooLarge.Code);

    }

    [Fact]
    public async Task The_unsent_byte_budget_is_checked_before_the_body_is_read()
    {
        // Smallest file limit (1 MiB): the unsent budget is four of them.
        var options = new InfernoOptions { DataDirectory = _dataDirectory };
        options.Limits.MaxAttachmentBytes = 1024 * 1024;
        var attachmentService = new AttachmentService(_factory, options, TimeProvider.System, NullLogger<AttachmentService>.Instance);
        async Task UploadAsync(int index)
        {
            var bytes = new byte[1024 * 1024];
            bytes[0] = (byte)index;
            await attachmentService.UploadAsync(
                _author, new MemoryStream(bytes), $"voll-{index}.bin", "application/octet-stream", CancellationToken.None);
        }

        for (var index = 0; index < 3; index++)
        {
            await UploadAsync(index);
        }

        // A full-size file with its framing still fits.
        await attachmentService.EnsureUploadAllowedAsync(_author, (1024 * 1024) + 1000, CancellationToken.None);
        await UploadAsync(3);

        // Now even the smallest one does not, announced or not.
        var announced = await Assert.ThrowsAsync<ChatException>(() =>
            attachmentService.EnsureUploadAllowedAsync(_author, 2000, CancellationToken.None));
        Assert.Equal("attachment_quota", announced.Code);
        var chunked = await Assert.ThrowsAsync<ChatException>(() =>
            attachmentService.EnsureUploadAllowedAsync(_author, null, CancellationToken.None));
        Assert.Equal("attachment_quota", chunked.Code);
    }

    [Fact]
    public async Task Only_an_own_unsent_upload_can_be_discarded()
    {
        var attachmentService = CreateAttachmentService();
        Task<AttachmentDto> UploadAsync(string name) => attachmentService.UploadAsync(
            _author, new MemoryStream(System.Text.Encoding.UTF8.GetBytes(name)), name, "text/plain", CancellationToken.None);

        var discarded = await UploadAsync("weg.txt");
        var sent = await UploadAsync("gesendet.txt");
        var chats = new ChatService(_factory, TimeProvider.System, NullLogger<ChatService>.Instance, attachmentService);
        await chats.SendWithAttachmentsAsync(_author, _channel, "mit Anhang", "discard-sent", [sent.Id], null, null, CancellationToken.None);
        var directory = Path.Combine(_dataDirectory, "attachments");
        Assert.Equal(2, Directory.GetFiles(directory).Length);

        // Someone else's id and a sent upload are left alone.
        await attachmentService.DiscardPendingAsync(_outsider, discarded.Id, CancellationToken.None);
        await attachmentService.DiscardPendingAsync(_author, sent.Id, CancellationToken.None);
        Assert.Equal(2, Directory.GetFiles(directory).Length);

        await attachmentService.DiscardPendingAsync(_author, discarded.Id, CancellationToken.None);
        Assert.Single(Directory.GetFiles(directory));
        await using var db = _factory.CreateDbContext();
        Assert.False(await db.Attachments.AnyAsync(item => item.Id == discarded.Id));
        Assert.True(await db.Attachments.AnyAsync(item => item.Id == sent.Id));

        // Twice is fine.
        await attachmentService.DiscardPendingAsync(_author, discarded.Id, CancellationToken.None);
    }

    [Fact]
    public async Task Attachment_IsHashed_Attached_AndAccessControlled()
    {
        var attachmentService = CreateAttachmentService();
        var bytes = "Hallo Inferno"u8.ToArray();

        var uploaded = await attachmentService.UploadAsync(
            _author, new MemoryStream(bytes), "notizen.txt", "text/plain", CancellationToken.None);
        Assert.Equal(bytes.Length, uploaded.Size);
        Assert.Equal("notizen.txt", uploaded.FileName);
        Assert.Equal(64, uploaded.Sha256.Length);

        var chats = new ChatService(
            _factory,
            TimeProvider.System,
            NullLogger<ChatService>.Instance,
            attachmentService);

        var delivery = await chats.SendAsync(
            _author,
            _channel,
            string.Empty,
            null,
            uploaded.Id,
            CancellationToken.None);
        var attachment = Assert.Single(delivery.Message.Attachments!);
        Assert.Equal(uploaded.Id, attachment.Id);

        var page = await chats.GetHistoryAsync(_author, _channel, null, 50, CancellationToken.None);
        Assert.Single(page.Messages);
        Assert.Single(page.Messages[0].Attachments!);

        using (var download = await attachmentService.GetDownloadAsync(_author, uploaded.Id, CancellationToken.None))
        {
            Assert.Equal(bytes, await ReadAllAsync(download));
            Assert.Equal("notizen.txt", download.FileName);
        }

        using (var outsiderDownload = await attachmentService.GetDownloadAsync(
                   _outsider,
                   uploaded.Id,
                   CancellationToken.None))
        {
            Assert.Equal(bytes, await ReadAllAsync(outsiderDownload));
        }

        var storedPath = Assert.Single(Directory.GetFiles(Path.Combine(_dataDirectory, "attachments")));
        Assert.NotEqual(bytes, await File.ReadAllBytesAsync(storedPath));

        await chats.DeleteAsync(_author, delivery.Message.Id, CancellationToken.None);
        Assert.False(File.Exists(storedPath));
        await Assert.ThrowsAsync<ChatException>(() =>
            attachmentService.GetDownloadAsync(_author, uploaded.Id, CancellationToken.None));
    }

    [Fact]
    public async Task Cleanup_Does_Not_Delete_A_Fresh_Temporary_Upload()
    {
        var directory = Path.Combine(_dataDirectory, "attachments");
        Directory.CreateDirectory(directory);
        var fresh = Path.Combine(directory, "active.bin.tmp");
        var stale = Path.Combine(directory, "abandoned.bin.tmp");
        var freshFinal = Path.Combine(directory, "active-final.bin");
        var staleFinal = Path.Combine(directory, "abandoned-final.bin");
        await File.WriteAllBytesAsync(fresh, "active"u8.ToArray());
        await File.WriteAllBytesAsync(stale, "stale"u8.ToArray());
        await File.WriteAllBytesAsync(freshFinal, "active"u8.ToArray());
        await File.WriteAllBytesAsync(staleFinal, "stale"u8.ToArray());
        File.SetLastWriteTimeUtc(stale, DateTime.UtcNow.AddHours(-2));
        File.SetLastWriteTimeUtc(staleFinal, DateTime.UtcNow.AddHours(-2));

        await CreateAttachmentService().CleanupOrphanFilesAsync(CancellationToken.None);

        Assert.True(File.Exists(fresh));
        Assert.False(File.Exists(stale));
        Assert.True(File.Exists(freshFinal));
        Assert.False(File.Exists(staleFinal));
    }

    [Fact]
    public async Task Upload_Is_Rejected_When_Scanner_Finds_Malware()
    {
        var attachmentService = new AttachmentService(
            _factory,
            new InfernoOptions { DataDirectory = _dataDirectory },
            TimeProvider.System,
            NullLogger<AttachmentService>.Instance,
            new RejectingScanner());
        var bytes = "malware"u8.ToArray();

        var exception = await Assert.ThrowsAsync<ChatException>(() =>
            attachmentService.UploadAsync(
                _author, new MemoryStream(bytes), "bad.bin", "application/octet-stream", CancellationToken.None));
        Assert.Equal("attachment_infected", exception.Code);
    }

    [Fact]
    public async Task Attachment_Key_Can_Be_Rotated_Without_Losing_Files()
    {
        var attachmentService = CreateAttachmentService();
        var bytes = "rotate me"u8.ToArray();

        var uploaded = await attachmentService.UploadAsync(
            _author, new MemoryStream(bytes), "rotate.txt", "text/plain", CancellationToken.None);
        var rotated = await attachmentService.RotateKeyAsync(CancellationToken.None);
        Assert.Equal(new AttachmentKeyRotationResult(1, 0), rotated);
        using var download = await attachmentService.GetDownloadAsync(_author, uploaded.Id, CancellationToken.None);
        Assert.Equal(bytes, await ReadAllAsync(download));
    }

    [Fact]
    public async Task Rotation_Waits_For_Writes_That_Started_With_The_Old_Key()
    {
        var ring = AttachmentKeyRing.LoadOrCreate(_dataDirectory);
        var oldKey = ring.CurrentKey;
        var oldWrite = ring.BeginWrite();
        Assert.Same(oldKey, oldWrite.Key);

        var rotation = ring.BeginRotationAsync(CancellationToken.None);
        Assert.False(rotation.IsCompleted);

        // New writes use the new key at once and do not hold the rotation up.
        using var newWrite = ring.BeginWrite();
        Assert.NotEqual(oldKey, newWrite.Key);
        Assert.Same(ring.CurrentKey, newWrite.Key);
        Assert.False(rotation.IsCompleted);

        oldWrite.Dispose();
        await rotation.WaitAsync(TimeSpan.FromSeconds(5));
        ring.CommitRotation();

        var reloaded = AttachmentKeyRing.LoadOrCreate(_dataDirectory);
        Assert.Equal(newWrite.Key, reloaded.CurrentKey);
        Assert.Contains(reloaded.DecryptKeys, key => key.AsSpan().SequenceEqual(oldKey));
    }

    [Fact]
    public async Task Key_Snapshot_Survives_A_Rotation_Starting_While_It_Is_Enumerated()
    {
        var ring = AttachmentKeyRing.LoadOrCreate(_dataDirectory);
        var seen = 0;
        foreach (var _ in ring.DecryptKeys)
        {
            seen++;
            await ring.BeginRotationAsync(CancellationToken.None);
        }

        Assert.Equal(1, seen);
        Assert.Equal(2, ring.DecryptKeys.Count);
    }

    [Fact]
    public async Task Rotation_Leaves_Unreadable_Files_Alone_And_Still_Completes()
    {
        var attachmentService = CreateAttachmentService();
        var bytes = "keep me"u8.ToArray();
        var uploaded = await attachmentService.UploadAsync(
            _author, new MemoryStream(bytes), "keep.txt", "text/plain", CancellationToken.None);

        // Encrypted with a key that is not in the ring (lost or foreign).
        var foreign = Path.Combine(_dataDirectory, "attachments", "foreign.bin");
        var foreignBytes = await EncryptAsync("not ours"u8.ToArray(), RandomNumberGenerator.GetBytes(32));
        await File.WriteAllBytesAsync(foreign, foreignBytes);

        var rotated = await attachmentService.RotateKeyAsync(CancellationToken.None);

        Assert.Equal(new AttachmentKeyRotationResult(1, 1), rotated);
        Assert.False(attachmentService.KeyRotationPending);
        Assert.Equal(foreignBytes, await File.ReadAllBytesAsync(foreign));
        using var download = await attachmentService.GetDownloadAsync(_author, uploaded.Id, CancellationToken.None);
        Assert.Equal(bytes, await ReadAllAsync(download));
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(_dataDirectory, "attachments"), "*.migrate"));
    }

    [Fact]
    public async Task Rotation_Skips_A_File_It_Cannot_Read_And_Stays_Pending()
    {
        var attachmentService = CreateAttachmentService();
        var bytes = "rotate me"u8.ToArray();
        var uploaded = await attachmentService.UploadAsync(
            _author, new MemoryStream(bytes), "rotate.txt", "text/plain", CancellationToken.None);

        // A second stored file that cannot be opened while the rotation runs
        // (held exclusively, standing in for a disk or permission error).
        var attachmentsDirectory = Path.Combine(_dataDirectory, "attachments");
        var stored = Assert.Single(Directory.EnumerateFiles(attachmentsDirectory));
        var blocked = Path.Combine(attachmentsDirectory, "blocked.bin");
        File.Copy(stored, blocked);

        AttachmentKeyRotationResult rotated;
        await using (new FileStream(blocked, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            rotated = await attachmentService.RotateKeyAsync(CancellationToken.None);
        }

        // The readable file was rotated, the other one is retried later, and
        // the previous key is not retired meanwhile.
        Assert.Equal(new AttachmentKeyRotationResult(1, 0, 1), rotated);
        Assert.False(rotated.Completed);
        Assert.True(attachmentService.KeyRotationPending);
        Assert.True(File.Exists(Path.Combine(_dataDirectory, "secrets", "attachments.key.next")));
        using (var download = await attachmentService.GetDownloadAsync(_author, uploaded.Id, CancellationToken.None))
        {
            Assert.Equal(bytes, await ReadAllAsync(download));
        }

        var resumed = await attachmentService.RotateKeyAsync(CancellationToken.None);
        Assert.Equal(new AttachmentKeyRotationResult(2, 0), resumed);
        Assert.False(attachmentService.KeyRotationPending);
        using var after = await attachmentService.GetDownloadAsync(_author, uploaded.Id, CancellationToken.None);
        Assert.Equal(bytes, await ReadAllAsync(after));
    }

    [Fact]
    public async Task Scheduled_Rotation_Runs_Only_When_The_Key_Is_Old_Enough()
    {
        var attachmentService = CreateAttachmentService();
        var keyPath = Path.Combine(_dataDirectory, "secrets", "attachments.key");
        var oldKey = await File.ReadAllBytesAsync(keyPath);
        var now = DateTimeOffset.UtcNow;

        var disabled = CreateRotationService(attachmentService, keyRotationDays: 0, now.AddDays(400));
        Assert.False(await disabled.RunIfDueAsync(CancellationToken.None));

        var scheduled = CreateRotationService(attachmentService, keyRotationDays: 30, now);
        Assert.False(await scheduled.RunIfDueAsync(CancellationToken.None));
        Assert.Equal(oldKey, await File.ReadAllBytesAsync(keyPath));

        File.SetLastWriteTimeUtc(keyPath, now.AddDays(-31).UtcDateTime);
        Assert.True(await scheduled.RunIfDueAsync(CancellationToken.None));

        Assert.NotEqual(oldKey, await File.ReadAllBytesAsync(keyPath));
        Assert.Equal(oldKey, await File.ReadAllBytesAsync(keyPath + ".previous"));
        Assert.False(await scheduled.RunIfDueAsync(CancellationToken.None));
    }

    [Fact]
    public async Task An_Interrupted_Rotation_Is_Resumed_Even_Without_A_Schedule()
    {
        var bytes = "half rotated"u8.ToArray();
        Guid uploadedId;
        {
            var before = CreateAttachmentService();
            uploadedId = (await before.UploadAsync(
                _author, new MemoryStream(bytes), "half.txt", "text/plain", CancellationToken.None)).Id;
        }

        // A crash after the new key was written but before it was promoted.
        var ring = AttachmentKeyRing.LoadOrCreate(_dataDirectory);
        await ring.BeginRotationAsync(CancellationToken.None);
        Assert.True(File.Exists(Path.Combine(_dataDirectory, "secrets", "attachments.key.next")));

        var restarted = CreateAttachmentService();
        Assert.True(restarted.KeyRotationPending);
        var service = CreateRotationService(restarted, keyRotationDays: 0, DateTimeOffset.UtcNow);
        Assert.True(await service.RunIfDueAsync(CancellationToken.None));

        Assert.False(restarted.KeyRotationPending);
        Assert.False(File.Exists(Path.Combine(_dataDirectory, "secrets", "attachments.key.next")));
        using var download = await restarted.GetDownloadAsync(_author, uploadedId, CancellationToken.None);
        Assert.Equal(bytes, await ReadAllAsync(download));
    }

    [Fact]
    public async Task WhisperAttachment_IsOnlyDownloadableByParticipants()
    {
        var attachmentService = CreateAttachmentService();
        var bytes = "whisper"u8.ToArray();

        var uploaded = await attachmentService.UploadAsync(
            _author, new MemoryStream(bytes), "leise.txt", "text/plain", CancellationToken.None);
        var whispers = new WhisperService(
            _factory,
            new PresenceService(),
            TimeProvider.System,
            NullLogger<WhisperService>.Instance,
            attachmentService);
        var conversation = (await whispers.GetOrCreateAsync(
            _author,
            _outsider,
            CancellationToken.None)).Conversation;
        var delivery = await whispers.SendEnvelopeAsync(
            _author,
            conversation.Id,
            TestEnvelopes.For(_author),
            null,
            CancellationToken.None,
            uploaded.Id);
        Assert.Single(delivery.Message.Attachments!);

        await attachmentService.GetDownloadAsync(_outsider, uploaded.Id, CancellationToken.None);
        await Assert.ThrowsAsync<ChatException>(() =>
            attachmentService.GetDownloadAsync(_third, uploaded.Id, CancellationToken.None));
    }

    [Theory]
    [InlineData("text/plain; note=\u00e4")]
    [InlineData("not a media type")]
    [InlineData("text/pl\u00e4in")]
    public async Task A_Content_Type_That_Cannot_Be_Sent_As_A_Header_Is_Replaced(string declared)
    {
        var attachmentService = CreateAttachmentService();
        var bytes = "payload"u8.ToArray();

        // The stored type becomes the Content-Type header of every download.
        // Kestrel refuses non-ASCII header values, which made such an
        // attachment undownloadable (HTTP 500) for everyone.
        var uploaded = await attachmentService.UploadAsync(
            _author, new MemoryStream(bytes), "notes.txt", declared, CancellationToken.None);
        Assert.Equal("application/octet-stream", uploaded.ContentType);

        using var download = await attachmentService.GetDownloadAsync(_author, uploaded.Id, CancellationToken.None);
        Assert.Equal("application/octet-stream", download.ContentType);
        Assert.Equal(bytes, await ReadAllAsync(download));
    }

    [Theory]
    [InlineData("image/png", "image/png")]
    [InlineData(" text/plain; charset=utf-8 ", "text/plain; charset=utf-8")]
    [InlineData("image/png\u0007", "image/png")]
    public async Task A_Valid_Content_Type_Is_Kept(string declared, string expected)
    {
        var attachmentService = CreateAttachmentService();
        var bytes = "payload"u8.ToArray();

        var uploaded = await attachmentService.UploadAsync(
            _author, new MemoryStream(bytes), "notes.txt", declared, CancellationToken.None);
        Assert.Equal(expected, uploaded.ContentType);
    }

    [Fact]
    public async Task PrivateRoomAttachment_IsHiddenFromNonMembers()
    {
        var attachmentService = CreateAttachmentService();
        var bytes = "secret"u8.ToArray();

        var uploaded = await attachmentService.UploadAsync(
            _author, new MemoryStream(bytes), "secret.txt", "text/plain", CancellationToken.None);
        var chats = new ChatService(
            _factory,
            TimeProvider.System,
            NullLogger<ChatService>.Instance,
            attachmentService);
        await chats.SendAsync(
            _author,
            _privateChannel,
            string.Empty,
            null,
            uploaded.Id,
            TestEnvelopes.For(_author),
            CancellationToken.None);

        await Assert.ThrowsAsync<ChatException>(() =>
            attachmentService.GetDownloadAsync(_outsider, uploaded.Id, CancellationToken.None));
    }

    [Fact]
    public async Task A_File_Of_Several_Blocks_Survives_Upload_Rotation_And_Download()
    {
        var attachmentService = CreateAttachmentService();
        var bytes = RandomNumberGenerator.GetBytes((3 * ChunkedAead.ChunkSize) + 4321);

        var uploaded = await attachmentService.UploadAsync(
            _author, new MemoryStream(bytes), "gross.bin", "application/octet-stream", CancellationToken.None);

        Assert.Equal(bytes.Length, uploaded.Size);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(bytes)), uploaded.Sha256);
        var storedPath = StoredPath(uploaded);
        var stored = await File.ReadAllBytesAsync(storedPath);
        Assert.Equal(AttachmentAtRestCrypto.HeaderLength + ChunkedAead.EncryptedLength(bytes.Length), stored.Length);
        Assert.Equal("INFATT02"u8.ToArray(), stored[..8]);
        using (var download = await attachmentService.GetDownloadAsync(_author, uploaded.Id, CancellationToken.None))
        {
            Assert.Equal(bytes.Length, download.Size);
            Assert.Equal(bytes, await ReadAllAsync(download));
        }

        Assert.Equal(new AttachmentKeyRotationResult(1, 0), await attachmentService.RotateKeyAsync(CancellationToken.None));
        Assert.NotEqual(stored, await File.ReadAllBytesAsync(storedPath));
        using var rotated = await attachmentService.GetDownloadAsync(_author, uploaded.Id, CancellationToken.None);
        Assert.Equal(bytes, await ReadAllAsync(rotated));
    }

    [Fact]
    public async Task The_Scanner_Reads_The_Upload_Decrypted_From_Its_Temporary_File()
    {
        var directory = Path.Combine(_dataDirectory, "attachments");
        var scanner = new RecordingScanner(directory);
        var attachmentService = new AttachmentService(
            _factory,
            new InfernoOptions { DataDirectory = _dataDirectory },
            TimeProvider.System,
            NullLogger<AttachmentService>.Instance,
            scanner);
        var bytes = RandomNumberGenerator.GetBytes((2 * ChunkedAead.ChunkSize) + 99);

        var uploaded = await attachmentService.UploadAsync(
            _author, new MemoryStream(bytes), "scan.bin", "application/octet-stream", CancellationToken.None);

        // While it was scanned, the upload was only its temporary file, and
        // that is encrypted; it takes its place afterwards.
        var temporary = Assert.Single(scanner.FilesDuringScan);
        Assert.EndsWith(".bin.tmp", temporary, StringComparison.Ordinal);
        Assert.Equal(bytes, scanner.Scanned);
        Assert.Equal(StoredPath(uploaded) + ".tmp", temporary);
        Assert.Single(Directory.GetFiles(directory));
    }

    [Fact]
    public async Task A_Rejected_Upload_Leaves_No_File_Behind()
    {
        var directory = Path.Combine(_dataDirectory, "attachments");
        var options = new InfernoOptions { DataDirectory = _dataDirectory };
        options.Limits.MaxAttachmentBytes = 1024 * 1024;
        var rejecting = new AttachmentService(
            _factory, options, TimeProvider.System, NullLogger<AttachmentService>.Instance, new RejectingScanner());
        var plain = new AttachmentService(_factory, options, TimeProvider.System, NullLogger<AttachmentService>.Instance);

        var infected = await Assert.ThrowsAsync<ChatException>(() => rejecting.UploadAsync(
            _author, new MemoryStream(new byte[1000]), "bad.bin", null, CancellationToken.None));
        Assert.Equal("attachment_infected", infected.Code);

        // Refused while it arrives: the size is only known once it is read.
        var tooLarge = await Assert.ThrowsAsync<ChatException>(() => plain.UploadAsync(
            _author, new MemoryStream(new byte[(1024 * 1024) + 1]), "gross.bin", null, CancellationToken.None));
        Assert.Equal("attachment_too_large", tooLarge.Code);

        var empty = await Assert.ThrowsAsync<ChatException>(() => plain.UploadAsync(
            _author, new MemoryStream(), "leer.bin", null, CancellationToken.None));
        Assert.Equal("attachment_empty", empty.Code);

        Assert.Empty(Directory.GetFiles(directory));
        await using (var db = _factory.CreateDbContext())
        {
            Assert.False(await db.Attachments.AnyAsync());
        }

        // Exactly the limit is fine.
        await plain.UploadAsync(_author, new MemoryStream(new byte[1024 * 1024]), "voll.bin", null, CancellationToken.None);
        Assert.Single(Directory.GetFiles(directory));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(-1)]
    public async Task A_Stored_File_Swapped_For_Another_Is_Not_Handed_Out_To_Its_End(int sizeDifference)
    {
        var attachmentService = CreateAttachmentService();
        var size = (2 * ChunkedAead.ChunkSize) + 10;
        var original = await attachmentService.UploadAsync(
            _author, new MemoryStream(RandomNumberGenerator.GetBytes(size)), "echt.bin", null, CancellationToken.None);
        var other = await attachmentService.UploadAsync(
            _author,
            new MemoryStream(RandomNumberGenerator.GetBytes(size + sizeDifference)),
            "anders.bin",
            null,
            CancellationToken.None);

        // It opens with the server's key, but it is not what was uploaded.
        File.Copy(StoredPath(other), StoredPath(original), overwrite: true);

        using var download = await attachmentService.GetDownloadAsync(_author, original.Id, CancellationToken.None);
        long handedOut = 0;
        await Assert.ThrowsAnyAsync<CryptographicException>(async () =>
        {
            await foreach (var block in download.ReadBlocksAsync())
            {
                handedOut += block.Length;
            }
        });
        Assert.True(handedOut < size, $"{handedOut} of {size} bytes were handed out.");
    }

    [Fact]
    public async Task A_Stored_File_No_Key_Opens_Is_An_Integrity_Error()
    {
        var attachmentService = CreateAttachmentService();
        var uploaded = await attachmentService.UploadAsync(
            _author, new MemoryStream("echt"u8.ToArray()), "echt.txt", "text/plain", CancellationToken.None);
        await File.WriteAllBytesAsync(
            StoredPath(uploaded),
            await EncryptAsync("echt"u8.ToArray(), RandomNumberGenerator.GetBytes(32)));

        var refused = await Assert.ThrowsAsync<ChatException>(() =>
            attachmentService.GetDownloadAsync(_author, uploaded.Id, CancellationToken.None));
        Assert.Equal("attachment_integrity", refused.Code);
    }

    [Fact]
    public async Task Rotation_Leaves_A_File_Damaged_After_Its_First_Block_Alone()
    {
        var attachmentService = CreateAttachmentService();
        var uploaded = await attachmentService.UploadAsync(
            _author,
            new MemoryStream(RandomNumberGenerator.GetBytes((2 * ChunkedAead.ChunkSize) + 1)),
            "kaputt.bin",
            null,
            CancellationToken.None);
        var storedPath = StoredPath(uploaded);
        var damaged = await File.ReadAllBytesAsync(storedPath);
        damaged[AttachmentAtRestCrypto.HeaderLength + ChunkedAead.ChunkSize + ChunkedAead.TagSize + 1] ^= 0x01;
        await File.WriteAllBytesAsync(storedPath, damaged);

        // The first block finds the key, the second does not open: the
        // re-encryption stops there and the file stays as it was.
        var rotated = await attachmentService.RotateKeyAsync(CancellationToken.None);

        Assert.Equal(new AttachmentKeyRotationResult(0, 1), rotated);
        Assert.False(attachmentService.KeyRotationPending);
        Assert.Equal(damaged, await File.ReadAllBytesAsync(storedPath));
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(_dataDirectory, "attachments"), "*.migrate"));
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dataDirectory, recursive: true);
        }
        catch
        {
        }

        _factory.Dispose();
    }

    private sealed class RejectingScanner : IAttachmentScanner
    {
        public Task ScanAsync(Stream content, CancellationToken cancellationToken) =>
            throw new ChatException("attachment_infected", "blocked");
    }

    /// <summary>
    /// Reads what it is given to the end, and notes what the attachment
    /// folder held meanwhile.
    /// </summary>
    private sealed class RecordingScanner(string directory) : IAttachmentScanner
    {
        public byte[] Scanned { get; private set; } = [];
        public string[] FilesDuringScan { get; private set; } = [];

        public async Task ScanAsync(Stream content, CancellationToken cancellationToken)
        {
            FilesDuringScan = Directory.GetFiles(directory);
            var scanned = new MemoryStream();
            await content.CopyToAsync(scanned, cancellationToken);
            Scanned = scanned.ToArray();
        }
    }

    private static async Task<byte[]> ReadAllAsync(AttachmentDownload download)
    {
        var content = new MemoryStream();
        await foreach (var block in download.ReadBlocksAsync())
        {
            content.Write(block.Span);
        }

        return content.ToArray();
    }

    private static async Task<byte[]> EncryptAsync(byte[] content, byte[] ringKey)
    {
        var stored = new MemoryStream();
        await AttachmentAtRestCrypto.EncryptAsync(new MemoryStream(content), stored, ringKey, null, CancellationToken.None);
        return stored.ToArray();
    }

    private string StoredPath(AttachmentDto attachment)
    {
        using var db = _factory.CreateDbContext();
        var storageName = db.Attachments.AsNoTracking().Single(item => item.Id == attachment.Id).StorageName;
        return Path.Combine(_dataDirectory, "attachments", storageName);
    }

    private AttachmentService CreateAttachmentService() => new(
        _factory,
        new InfernoOptions { DataDirectory = _dataDirectory },
        TimeProvider.System,
        NullLogger<AttachmentService>.Instance);

    private AttachmentKeyRotationService CreateRotationService(
        AttachmentService attachments,
        int keyRotationDays,
        DateTimeOffset now) => new(
        attachments,
        new InfernoOptions
        {
            DataDirectory = _dataDirectory,
            Attachments = new AttachmentsOptions { KeyRotationDays = keyRotationDays }
        },
        new FixedClock(now),
        new ServerJobStatus(TimeProvider.System),
        NullLogger<AttachmentKeyRotationService>.Instance);

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private static User CreateUser(Guid id, string username) => new()
    {
        Id = id,
        Username = username,
        DisplayName = char.ToUpperInvariant(username[0]) + username[1..],
        PasswordHash = "not-used",
        Role = InfernoRoles.Member,
        Accent = "#F2A65A",
        Status = string.Empty,
        CreatedAt = DateTimeOffset.UtcNow,
        LastSeenAt = DateTimeOffset.UtcNow
    };
}
