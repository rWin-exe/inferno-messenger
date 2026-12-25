using Microsoft.EntityFrameworkCore;
using Inferno.Server.Configuration;
using Inferno.Shared;

namespace Inferno.Server.Data;

public static class DatabaseSetup
{
    public static string ResolveDataDirectory(IConfiguration configuration, IHostEnvironment environment)
    {
        var configured = configuration.GetSection(InfernoOptions.SectionName).Get<InfernoOptions>()?.DataDirectory ?? "data";
        var path = Path.IsPathRooted(configured)
            ? configured
            : Path.Combine(environment.ContentRootPath, configured);

        path = Path.GetFullPath(path);
        Directory.CreateDirectory(path);
        FileSystemSecurity.RestrictDirectory(path);
        return path;
    }

    public static string BuildConnectionString(string dataDirectory)
    {
        var builder = new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(dataDirectory, "inferno.db"),
            Mode = Microsoft.Data.Sqlite.SqliteOpenMode.ReadWriteCreate,
            // No shared cache: SQLite discourages it, and with WAL (see
            // SqlitePragmaInterceptor) Microsoft.Data.Sqlite advises against
            // it. Under parallel load its table locks made requests wait in
            // 150 ms retry steps (p99 ~150 ms instead of a few ms).
            ForeignKeys = true,
            Pooling = true
        };
        return builder.ToString();
    }

    /// <summary>
    /// Creates or opens the database and brings it to this version's schema.
    /// Until 1.0 there is exactly one migration, rebuilt whenever the schema
    /// changes, and no conversion of databases from earlier versions
    /// (docs/ROADMAP.md): a database that records migrations this version
    /// does not have comes from an earlier version and is refused before
    /// anything is changed (<see cref="IncompatibleDatabaseException"/>).
    /// </summary>
    public static async Task InitializeAsync(
        InfernoDbContext db,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        var known = db.Database.GetMigrations().ToHashSet(StringComparer.Ordinal);
        var foreign = (await db.Database.GetAppliedMigrationsAsync(cancellationToken))
            .FirstOrDefault(migration => !known.Contains(migration));
        if (foreign is not null)
        {
            throw new IncompatibleDatabaseException(foreign);
        }

        await RemoveStaleMigrationLockAsync(db, logger, cancellationToken);
        await db.Database.MigrateAsync(cancellationToken);

        if (!await db.Channels.AnyAsync(cancellationToken))
        {
            var now = DateTimeOffset.UtcNow;
            db.Channels.AddRange(
                new Channel
                {
                    Id = Guid.NewGuid(),
                    Name = "Lobby",
                    Topic = "Hier trifft sich die Crew. Wer reinkommt, landet zuerst hier.",
                    Position = 0,
                    IsDefault = true,
                    CreatedAt = now
                },
                new Channel
                {
                    Id = Guid.NewGuid(),
                    Name = "Gaming",
                    Topic = "Mitspieler finden, Builds teilen, Siege feiern.",
                    Position = 1,
                    IsDefault = true,
                    CreatedAt = now
                },
                new Channel
                {
                    Id = Guid.NewGuid(),
                    Name = "AFK",
                    Topic = "Kurz weg? Hier wartest du, ohne jemanden zu stören.",
                    Position = 2,
                    IsDefault = true,
                    CreatedAt = now
                });

            await db.SaveChangesAsync(cancellationToken);
            logger.LogInformation("Created the three default rooms.");
        }
    }

    /// <summary>
    /// EF Core marks a running migration with a row in
    /// <c>__EFMigrationsLock</c>. A start that ended during one (power cut,
    /// <c>kill -9</c>) left the row behind, and every later start waited for
    /// it without end and without a word. The server holds the data
    /// directory's instance lock (<see cref="Services.InfernoInstanceLock"/>) before
    /// it gets here, so no other process can be migrating: the row is stale.
    /// </summary>
    private static async Task RemoveStaleMigrationLockAsync(
        InfernoDbContext db,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        var exists = await db.Database
            .SqlQueryRaw<int>("SELECT COUNT(*) AS \"Value\" FROM sqlite_master WHERE type = 'table' AND name = '__EFMigrationsLock'")
            .SingleAsync(cancellationToken) > 0;
        if (!exists)
        {
            return;
        }

        var removed = await db.Database.ExecuteSqlRawAsync("DELETE FROM \"__EFMigrationsLock\"", cancellationToken);
        if (removed > 0)
        {
            logger.LogWarning("Removed the migration lock of a start that was interrupted during a database migration.");
        }
    }

    public static async Task SeedAdminFromEnvironmentAsync(
        IServiceProvider services,
        IConfiguration configuration,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        var username = Environment.GetEnvironmentVariable("INFERNO_ADMIN_USERNAME");
        var password = Environment.GetEnvironmentVariable("INFERNO_ADMIN_PASSWORD");
        if (string.IsNullOrWhiteSpace(username) || string.IsNullOrWhiteSpace(password))
        {
            return;
        }

        var limits = services.GetService<Inferno.Shared.InfernoLimits>() ?? Inferno.Shared.InfernoLimits.Default;
        if (!Inferno.Shared.Validation.CredentialRules.IsValidUsername(username, limits) ||
            !Inferno.Shared.Validation.CredentialRules.IsValidPassword(password, limits) ||
            !Inferno.Shared.Validation.ChatText.IsValidDisplayName(username.Trim(), limits))
        {
            logger.LogWarning("Ignoring INFERNO_ADMIN_* because the username, display name, or password does not satisfy the policy.");
            return;
        }

        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<InfernoDbContext>();
        var hasher = scope.ServiceProvider.GetRequiredService<Inferno.Server.Auth.IPasswordHasher>();

        var normalized = username.Trim().ToLowerInvariant();
        if (await db.Users.AnyAsync(cancellationToken))
        {
            return;
        }

        var user = new User
        {
            Id = Guid.NewGuid(),
            Username = normalized,
            DisplayName = username.Trim(),
            PasswordHash = hasher.Hash(password),
            Role = InfernoRoles.Admin,
            Accent = Inferno.Shared.Util.AccentPalette.ForId(Guid.NewGuid()),
            CreatedAt = DateTimeOffset.UtcNow,
            LastSeenAt = DateTimeOffset.UtcNow
        };
        db.Users.Add(user);
        await db.SaveChangesAsync(cancellationToken);
        logger.LogInformation("Seeded the initial administrator account '{Username}'.", normalized);
    }
}

/// <summary>
/// The database comes from an earlier Inferno version. It is left exactly as
/// it was; the message says how to start over.
/// </summary>
public sealed class IncompatibleDatabaseException(string migration) : Exception(
    $"The database comes from an earlier Inferno version (schema step '{migration}') and cannot be taken over: " +
    "until Inferno 1.0 an update may require a fresh start. Nothing has been changed. " +
    $"Start the server once with {DataReset.Option} to move the old data into a subfolder of the data directory " +
    "(nothing is deleted; the server keeps its certificate, so apps keep trusting it), or point Inferno:DataDirectory at an empty folder.")
{
    public string Migration { get; } = migration;
}
