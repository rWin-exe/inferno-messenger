using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Inferno.Server.Data;
using Inferno.Shared;
using Xunit;

namespace Inferno.Tests;

/// <summary>
/// Uses the server's own connection string and pragmas, not the test
/// factory's, and puts it under the kind of parallel load a busy server
/// produces: many requests reading and writing at the same time.
/// </summary>
public sealed class DatabaseConcurrencyTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"inferno-db-{Guid.NewGuid():N}");

    public DatabaseConcurrencyTests() => Directory.CreateDirectory(_directory);

    [Fact]
    public void The_Server_Does_Not_Use_Shared_Cache_With_Wal()
    {
        // SQLite discourages shared-cache mode, and Microsoft.Data.Sqlite
        // advises against combining it with write-ahead logging.
        var builder = new SqliteConnectionStringBuilder(DatabaseSetup.BuildConnectionString(_directory));

        Assert.NotEqual(SqliteCacheMode.Shared, builder.Cache);
    }

    [Fact]
    public async Task Parallel_Reads_And_Writes_Do_Not_Fail_With_Locks()
    {
        var options = new DbContextOptionsBuilder<InfernoDbContext>()
            .UseSqlite(DatabaseSetup.BuildConnectionString(_directory))
            .AddInterceptors(new SqlitePragmaInterceptor())
            .Options;
        var channelId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        await using (var db = new InfernoDbContext(options))
        {
            await db.Database.EnsureCreatedAsync();
            db.Users.Add(new User
            {
                Id = userId,
                Username = "load",
                DisplayName = "Load",
                PasswordHash = "not-used",
                Role = InfernoRoles.Member,
                Accent = "#F2A65A",
                CreatedAt = DateTimeOffset.UtcNow,
                LastSeenAt = DateTimeOffset.UtcNow
            });
            db.Channels.Add(new Channel { Id = channelId, Name = "load", CreatedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync();
        }

        var failures = new List<Exception>();
        await Parallel.ForEachAsync(Enumerable.Range(0, 400), new ParallelOptions { MaxDegreeOfParallelism = 16 }, async (index, cancellationToken) =>
        {
            try
            {
                await using var db = new InfernoDbContext(options);
                if (index % 2 == 0)
                {
                    db.Messages.Add(new Message
                    {
                        Id = Guid.NewGuid(),
                        ChannelId = channelId,
                        AuthorId = userId,
                        Content = $"Nachricht {index}",
                        SentAt = DateTimeOffset.UtcNow
                    });
                    await db.SaveChangesAsync(cancellationToken);
                }
                else
                {
                    await db.Messages.Where(message => message.ChannelId == channelId).CountAsync(cancellationToken);
                    await db.Users.Where(user => user.Id == userId)
                        .ExecuteUpdateAsync(setters => setters.SetProperty(user => user.LastSeenAt, DateTimeOffset.UtcNow), cancellationToken);
                }
            }
            catch (Exception exception)
            {
                lock (failures)
                {
                    failures.Add(exception);
                }
            }
        });

        Assert.True(
            failures.Count == 0,
            $"{failures.Count} operations failed, e.g.: {failures.FirstOrDefault()?.GetBaseException().Message}");
        await using var check = new InfernoDbContext(options);
        Assert.Equal(200, await check.Messages.CountAsync());
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch
        {
        }
    }
}
