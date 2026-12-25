using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Inferno.Server.Configuration;
using Inferno.Server.Data;
using Inferno.Server.Services;
using Inferno.Shared;
using Xunit;

namespace Inferno.Tests;

/// <summary>
/// Storage bounds for attachments, the scan requirement, overwriting deleted
/// rows, and the fresh start an update may require.
/// </summary>
public sealed class ServerHardeningTests : IDisposable
{
    private readonly SqliteTestFactory _factory = new();
    private readonly string _directory = Path.Combine(
        Path.GetTempPath(),
        $"inferno-hardening-test-{Guid.NewGuid():N}");
    private readonly Guid _member = Guid.NewGuid();
    private readonly Guid _other = Guid.NewGuid();
    private readonly Guid _channel = Guid.NewGuid();

    public ServerHardeningTests()
    {
        Directory.CreateDirectory(_directory);
        using var db = _factory.CreateDbContext();
        db.Users.AddRange(NewUser(_member, "member"), NewUser(_other, "other"));
        db.Channels.Add(new Channel
        {
            Id = _channel,
            Name = "lobby",
            Topic = "Test",
            Position = 0,
            IsDefault = true,
            CreatedAt = DateTimeOffset.UtcNow
        });
        db.SaveChanges();
    }

    [Fact]
    public async Task Sent_attachments_count_against_what_a_member_may_store()
    {
        var service = CreateAttachmentService(options => options.Attachments.MaxStoredMegabytesPerMember = 1);
        await AddSentAttachmentAsync(_member, 900 * 1024);

        var refused = await Assert.ThrowsAsync<ChatException>(() => service.EnsureUploadAllowedAsync(
            _member,
            200 * 1024 + AttachmentService.MultipartOverheadAllowance,
            CancellationToken.None));
        Assert.Equal("attachment_storage_quota", refused.Code);

        // What still fits is accepted, and another member has room of their own.
        await service.EnsureUploadAllowedAsync(
            _member,
            100 * 1024 + AttachmentService.MultipartOverheadAllowance,
            CancellationToken.None);
        await service.EnsureUploadAllowedAsync(
            _other,
            900 * 1024 + AttachmentService.MultipartOverheadAllowance,
            CancellationToken.None);
    }

    [Fact]
    public async Task Without_a_limit_per_member_only_the_free_space_counts()
    {
        var service = CreateAttachmentService(options =>
        {
            options.Attachments.MaxStoredMegabytesPerMember = 0;
            options.Attachments.MinFreeDiskMegabytes = 0;
        });
        await AddSentAttachmentAsync(_member, 50L * 1024 * 1024 * 1024);

        await service.EnsureUploadAllowedAsync(_member, 1024 * 1024, CancellationToken.None);
    }

    [Fact]
    public async Task Uploads_stop_before_the_data_volume_runs_full()
    {
        var service = CreateAttachmentService(options => options.Attachments.MinFreeDiskMegabytes = 100);
        long? free = 100L * 1024 * 1024 + 4096;
        string? asked = null;
        service.FreeDiskProbe = directory =>
        {
            asked = directory;
            return free;
        };

        var refused = await Assert.ThrowsAsync<ChatException>(() => service.EnsureUploadAllowedAsync(
            _member,
            1024 * 1024 + AttachmentService.MultipartOverheadAllowance,
            CancellationToken.None));
        Assert.Equal("attachment_storage_full", refused.Code);
        Assert.Equal(507, refused.StatusCode);
        Assert.Equal(_directory, asked);

        free = 200L * 1024 * 1024;
        await service.EnsureUploadAllowedAsync(_member, 1024 * 1024, CancellationToken.None);

        // A volume that cannot be measured does not block uploads.
        free = null;
        await service.EnsureUploadAllowedAsync(_member, 1024 * 1024, CancellationToken.None);
    }

    [Fact]
    public void The_free_space_of_the_data_directory_can_be_measured()
    {
        var service = CreateAttachmentService(_ => { });

        var free = service.FreeDiskProbe(_directory);

        Assert.NotNull(free);
        Assert.True(free > 0);
    }

    [Fact]
    public async Task A_required_scan_without_a_scanner_rejects_the_upload()
    {
        var required = new InfernoOptions();
        required.Attachments.RequireScan = true;
        var scanner = new ClamAvAttachmentScanner(required, new ServerJobStatus(TimeProvider.System), NullLogger<ClamAvAttachmentScanner>.Instance);

        var refused = await Assert.ThrowsAsync<ChatException>(() => scanner.ScanAsync(new MemoryStream([1, 2, 3]), CancellationToken.None));
        Assert.Equal("attachment_scan_failed", refused.Code);

        // Without the requirement, no host still means: not scanned, accepted.
        var optional = new ClamAvAttachmentScanner(new InfernoOptions(), new ServerJobStatus(TimeProvider.System), NullLogger<ClamAvAttachmentScanner>.Instance);
        await optional.ScanAsync(new MemoryStream([1, 2, 3]), CancellationToken.None);
    }

    [Fact]
    public async Task Deleted_content_is_overwritten_in_the_database_file()
    {
        const string marker = "ZINNOBERROT-7f3a9c41-GEHEIM";
        var path = Path.Combine(_directory, "inferno.db");
        var options = new DbContextOptionsBuilder<InfernoDbContext>()
            .UseSqlite(DatabaseSetup.BuildConnectionString(_directory))
            .AddInterceptors(new SqlitePragmaInterceptor())
            .Options;
        var messageId = Guid.NewGuid();
        await using (var db = new InfernoDbContext(options))
        {
            await db.Database.MigrateAsync();
            Assert.Equal(1L, await ScalarAsync(db, "PRAGMA secure_delete"));

            db.Users.Add(NewUser(_member, "member"));
            db.Channels.Add(new Channel
            {
                Id = _channel,
                Name = "lobby",
                Topic = "Test",
                Position = 0,
                CreatedAt = DateTimeOffset.UtcNow
            });
            db.Messages.Add(new Message
            {
                Id = messageId,
                ChannelId = _channel,
                AuthorId = _member,
                Content = marker,
                SentAt = DateTimeOffset.UtcNow
            });
            await db.SaveChangesAsync();
            await db.Database.ExecuteSqlRawAsync("PRAGMA wal_checkpoint(TRUNCATE)");
            Assert.True(FileContains(path, marker));

            await db.Messages.Where(message => message.Id == messageId).ExecuteDeleteAsync();
            await db.Database.ExecuteSqlRawAsync("PRAGMA wal_checkpoint(TRUNCATE)");
        }

        SqliteConnection.ClearAllPools();
        Assert.False(FileContains(path, marker));
    }

    [Fact]
    public async Task A_snapshot_put_in_place_of_the_database_opens_again()
    {
        // VACUUM INTO writes a database in rollback mode, not in WAL mode.
        var path = Path.Combine(_directory, "inferno.db");
        await using (var source = _factory.CreateDbContext())
        {
            await source.Database.ExecuteSqlRawAsync("VACUUM INTO {0}", [path]);
        }

        var options = new DbContextOptionsBuilder<InfernoDbContext>()
            .UseSqlite(DatabaseSetup.BuildConnectionString(_directory))
            .AddInterceptors(new SqlitePragmaInterceptor())
            .Options;
        await using (var db = new InfernoDbContext(options))
        {
            // EF checks for the database over a read-only connection first.
            Assert.True(await db.GetService<Microsoft.EntityFrameworkCore.Storage.IRelationalDatabaseCreator>().ExistsAsync());
            Assert.Equal(2, await db.Users.CountAsync());
            Assert.Equal("wal", await ScalarAsync(db, "PRAGMA journal_mode"));
        }

        SqliteConnection.ClearAllPools();
    }

    [Fact]
    public async Task A_migration_lock_left_by_an_interrupted_start_does_not_block_the_next_one()
    {
        var options = new DbContextOptionsBuilder<InfernoDbContext>()
            .UseSqlite(DatabaseSetup.BuildConnectionString(_directory))
            .AddInterceptors(new SqlitePragmaInterceptor())
            .Options;
        await using (var db = new InfernoDbContext(options))
        {
            await DatabaseSetup.InitializeAsync(db, NullLogger.Instance, CancellationToken.None);

            // What a start killed during its migration leaves behind.
            await db.Database.ExecuteSqlRawAsync(
                "INSERT INTO \"__EFMigrationsLock\" (\"Id\", \"Timestamp\") VALUES (1, '2026-12-09 10:00:00')");
        }

        await using (var db = new InfernoDbContext(options))
        {
            // Waited without end before.
            await DatabaseSetup.InitializeAsync(db, NullLogger.Instance, CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(30));
            Assert.Equal(0L, await ScalarAsync(db, "SELECT COUNT(*) FROM \"__EFMigrationsLock\""));
        }

        SqliteConnection.ClearAllPools();
    }

    [Fact]
    public async Task A_database_from_an_earlier_version_is_refused_and_left_as_it_was()
    {
        var options = new DbContextOptionsBuilder<InfernoDbContext>()
            .UseSqlite(DatabaseSetup.BuildConnectionString(_directory))
            .AddInterceptors(new SqlitePragmaInterceptor())
            .Options;
        await using (var db = new InfernoDbContext(options))
        {
            await DatabaseSetup.InitializeAsync(db, NullLogger.Instance, CancellationToken.None);
            db.Users.Add(NewUser(Guid.NewGuid(), "kept"));
            await db.SaveChangesAsync();

            // A schema step this version does not know: an earlier version wrote it.
            await db.Database.ExecuteSqlRawAsync(
                "INSERT INTO \"__EFMigrationsHistory\" (\"MigrationId\", \"ProductVersion\") VALUES ('20261028185406_TwoFactor', '10.0.0')");
        }

        await using (var db = new InfernoDbContext(options))
        {
            var refused = await Assert.ThrowsAsync<IncompatibleDatabaseException>(() =>
                DatabaseSetup.InitializeAsync(db, NullLogger.Instance, CancellationToken.None));
            Assert.Equal("20261028185406_TwoFactor", refused.Migration);
            Assert.Contains(DataReset.Option, refused.Message, StringComparison.Ordinal);

            // Nothing was changed: the data is still there and no rooms were added.
            Assert.Equal(1, await db.Users.CountAsync());
        }

        SqliteConnection.ClearAllPools();
    }

    [Fact]
    public void A_reset_moves_the_data_aside_and_keeps_the_server_identity()
    {
        var data = Path.Combine(_directory, "data");
        void Put(string relative)
        {
            var path = Path.Combine(data, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, relative);
        }

        Put("inferno.db");
        Put("inferno.db-wal");
        Put("attachments/ab/file.bin");
        Put("backups/inferno-20261201T000000000Z.db");
        Put("secrets/login-networks.json");
        Put("secrets/jwt.key");
        Put("secrets/attachments.key");
        Put("certificates/server-key.pem");
        Put("keys/key-1.xml");
        var time = new FixedTime(new DateTimeOffset(2026, 12, 9, 10, 0, 0, TimeSpan.Zero));

        var aside = DataReset.MoveAside(data, new BackupOptions(), time);

        Assert.Equal(Path.Combine(data, "reset-20261209T100000Z"), aside);
        foreach (var moved in new[] { "inferno.db", "inferno.db-wal", "attachments/ab/file.bin", "backups/inferno-20261201T000000000Z.db", "login-networks.json" })
        {
            Assert.True(File.Exists(Path.Combine(aside!, moved)), moved);
        }

        Assert.False(File.Exists(Path.Combine(data, "inferno.db")));
        Assert.False(Directory.Exists(Path.Combine(data, "attachments")));
        foreach (var kept in new[] { "secrets/jwt.key", "secrets/attachments.key", "certificates/server-key.pem", "keys/key-1.xml" })
        {
            Assert.True(File.Exists(Path.Combine(data, kept)), kept);
        }

        // A second reset finds nothing left to move.
        Assert.Null(DataReset.MoveAside(data, new BackupOptions(), time));
    }

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    public void Dispose()
    {
        _factory.Dispose();
        try
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(_directory, recursive: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }

    private AttachmentService CreateAttachmentService(Action<InfernoOptions> configure)
    {
        var options = new InfernoOptions { DataDirectory = _directory };
        configure(options);
        return new AttachmentService(_factory, options, TimeProvider.System, NullLogger<AttachmentService>.Instance);
    }

    private async Task AddSentAttachmentAsync(Guid uploader, long size)
    {
        await using var db = _factory.CreateDbContext();
        var message = new Message
        {
            Id = Guid.NewGuid(),
            ChannelId = _channel,
            AuthorId = uploader,
            Content = "mit Anhang",
            SentAt = DateTimeOffset.UtcNow
        };
        db.Messages.Add(message);
        db.Attachments.Add(new Attachment
        {
            Id = Guid.NewGuid(),
            UploaderId = uploader,
            MessageId = message.Id,
            FileName = "bild.png",
            ContentType = "image/png",
            StorageName = Guid.NewGuid().ToString("N") + ".bin",
            Size = size,
            Sha256 = new string('0', 64),
            CreatedAt = DateTimeOffset.UtcNow
        });
        await db.SaveChangesAsync();
    }

    private static async Task<object?> ScalarAsync(InfernoDbContext db, string sql)
    {
        // Opened through EF, so the pragma interceptor has run on it.
        await db.Database.OpenConnectionAsync();
        try
        {
            await using var command = db.Database.GetDbConnection().CreateCommand();
            command.CommandText = sql;
            return await command.ExecuteScalarAsync();
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
    }

    private static bool FileContains(string path, string text)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        return memory.ToArray().AsSpan().IndexOf(System.Text.Encoding.UTF8.GetBytes(text)) >= 0;
    }

    private static User NewUser(Guid id, string username) => new()
    {
        Id = id,
        Username = username,
        DisplayName = username,
        PasswordHash = "hash",
        Role = InfernoRoles.Member,
        Accent = "#ffffff",
        CreatedAt = DateTimeOffset.UtcNow,
        LastSeenAt = DateTimeOffset.UtcNow
    };
}
