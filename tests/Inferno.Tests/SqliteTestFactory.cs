using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Inferno.Server.Data;

namespace Inferno.Tests;

internal sealed class SqliteTestFactory : IDbContextFactory<InfernoDbContext>, IDisposable
{
    private readonly string _path;
    private readonly DbContextOptions<InfernoDbContext> _options;

    public SqliteTestFactory(params IInterceptor[] interceptors)
    {
        _path = Path.Combine(Path.GetTempPath(), $"inferno-test-{Guid.NewGuid():N}.db");
        _options = new DbContextOptionsBuilder<InfernoDbContext>()
            .UseSqlite($"Data Source={_path}")
            .AddInterceptors(new SqlitePragmaInterceptor())
            .AddInterceptors(interceptors)
            .Options;

        using var db = CreateDbContext();
        db.Database.EnsureCreated();
    }

    public InfernoDbContext CreateDbContext() => new(_options);

    public void Dispose()
    {
        try
        {
            // The pragma interceptor switches the test database to WAL mode.
            SqliteConnection.ClearAllPools();
            foreach (var path in new[] { _path, _path + "-wal", _path + "-shm" })
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
        }
        catch (Exception)
        {
        }
    }
}
