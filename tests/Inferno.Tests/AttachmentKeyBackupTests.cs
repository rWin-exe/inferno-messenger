using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Inferno.Server.Configuration;
using Inferno.Server.Security;
using Inferno.Server.Services;
using Xunit;

namespace Inferno.Tests;

public sealed class AttachmentKeyBackupTests : IDisposable
{
    private const string Passphrase = "korrekt-pferd-batterie";
    private static readonly byte[] Content = Encoding.UTF8.GetBytes("Rechnung März");

    private readonly string _dataDirectory = Path.Combine(Path.GetTempPath(), $"inferno-keys-{Guid.NewGuid():N}");
    private readonly List<string> _directories = [];

    public AttachmentKeyBackupTests() => _directories.Add(_dataDirectory);

    [Fact]
    public void A_Backup_Opens_Only_With_Its_Passphrase_And_Cannot_Be_Altered()
    {
        var keys = new AttachmentKeySet(Key(1), Key(2), null, [Key(3)]);
        var backup = AttachmentKeyBackup.Create(keys, Passphrase, DateTimeOffset.UtcNow, iterations: 100_000);

        var opened = AttachmentKeyBackup.Open(backup, Passphrase);
        Assert.Equal(keys.Current, opened.Current);
        Assert.Equal(keys.Previous, opened.Previous);
        Assert.Equal(keys.Archive[0], Assert.Single(opened.Archive));

        Assert.Throws<AttachmentKeyBackupException>(() => AttachmentKeyBackup.Open(backup, "falsches-passwort"));
        var altered = backup.Replace("\"createdAt\": \"20", "\"createdAt\": \"19", StringComparison.Ordinal);
        Assert.NotEqual(backup, altered);
        Assert.Throws<AttachmentKeyBackupException>(() => AttachmentKeyBackup.Open(altered, Passphrase));
        Assert.Throws<AttachmentKeyBackupException>(() =>
            AttachmentKeyBackup.Create(keys, "zu-kurz", DateTimeOffset.UtcNow));
    }

    [Fact]
    public async Task With_A_Passphrase_The_Ring_Keeps_A_Current_Copy_Through_A_Rotation()
    {
        var ring = AttachmentKeyRing.LoadOrCreate(_dataDirectory, Passphrase);
        Assert.Equal(ring.CurrentKey, ReadBackup().Current);

        await ring.BeginRotationAsync(CancellationToken.None);
        Assert.Equal(ring.CurrentKey, ReadBackup().Next);

        ring.CommitRotation();
        var afterCommit = ReadBackup();
        Assert.Equal(ring.CurrentKey, afterCommit.Current);
        Assert.Null(afterCommit.Next);
        Assert.NotNull(afterCommit.Previous);
    }

    [Fact]
    public void A_changed_passphrase_seals_the_copy_again()
    {
        const string replaced = "ein-neues-langes-kennwort";
        var before = AttachmentKeyRing.LoadOrCreate(_dataDirectory, Passphrase).CurrentKey;

        // The operator replaces a leaked or forgotten passphrase and
        // restarts. The keys are unchanged, so the copy looked "up to
        // date" and stayed sealed with the old passphrase: the leaked one
        // still opened it, and the configured one would have failed on the
        // day the keys had to be restored.
        AttachmentKeyRing.LoadOrCreate(_dataDirectory, replaced);

        var backup = File.ReadAllText(AttachmentKeyRing.BackupPath(_dataDirectory));
        Assert.Equal(before, AttachmentKeyBackup.Open(backup, replaced).Current);
        Assert.Throws<AttachmentKeyBackupException>(() => AttachmentKeyBackup.Open(backup, Passphrase));
    }

    [Fact]
    public void An_unchanged_passphrase_leaves_the_copy_alone()
    {
        AttachmentKeyRing.LoadOrCreate(_dataDirectory, Passphrase);
        var first = File.ReadAllText(AttachmentKeyRing.BackupPath(_dataDirectory));

        AttachmentKeyRing.LoadOrCreate(_dataDirectory, Passphrase);

        Assert.Equal(first, File.ReadAllText(AttachmentKeyRing.BackupPath(_dataDirectory)));
    }

    [Theory]
    [InlineData("salt")]
    [InlineData("nonce")]
    public void A_backup_without_salt_or_nonce_is_reported_as_no_backup(string missing)
    {
        AttachmentKeyRing.LoadOrCreate(_dataDirectory, Passphrase);
        var document = System.Text.Json.Nodes.JsonNode.Parse(
            File.ReadAllText(AttachmentKeyRing.BackupPath(_dataDirectory)))!;
        var header = document.AsObject().First(pair => pair.Value is System.Text.Json.Nodes.JsonObject).Value!.AsObject();
        Assert.True(header.Remove(header.First(pair =>
            string.Equals(pair.Key, missing, StringComparison.OrdinalIgnoreCase)).Key));

        // A cut-off or hand-edited file ended in an unhandled exception.
        var refused = Assert.Throws<AttachmentKeyBackupException>(() =>
            AttachmentKeyBackup.Open(document.ToJsonString(), Passphrase));
        Assert.Contains("not an Inferno attachment key backup", refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Without_A_Passphrase_No_Copy_Is_Written()
    {
        AttachmentKeyRing.LoadOrCreate(_dataDirectory);

        Assert.False(File.Exists(AttachmentKeyRing.BackupPath(_dataDirectory)));
    }

    [Fact]
    public async Task Lost_Key_Files_Are_Restored_From_The_Copy()
    {
        var stored = await EncryptAsync(AttachmentKeyRing.LoadOrCreate(_dataDirectory, Passphrase));

        DeleteKeyFiles(_dataDirectory);
        var restored = AttachmentKeyRing.LoadOrCreate(_dataDirectory, Passphrase);

        Assert.Equal(Content, await DecryptAsync(stored, restored));
        Assert.True(File.Exists(Path.Combine(_dataDirectory, "secrets", "attachments.key")));
    }

    [Fact]
    public void Lost_Key_Files_Stop_The_Start_When_The_Copy_Cannot_Be_Opened()
    {
        AttachmentKeyRing.LoadOrCreate(_dataDirectory, Passphrase);
        DeleteKeyFiles(_dataDirectory);

        // A new key would leave every stored attachment unreadable.
        Assert.Throws<InvalidOperationException>(() => AttachmentKeyRing.LoadOrCreate(_dataDirectory));
        Assert.Throws<InvalidOperationException>(() =>
            AttachmentKeyRing.LoadOrCreate(_dataDirectory, "nicht-die-passphrase"));
        Assert.False(File.Exists(Path.Combine(_dataDirectory, "secrets", "attachments.key")));
    }

    [Fact]
    public async Task Keys_Only_The_Copy_Has_Are_Kept_When_Older_Key_Files_Come_Back()
    {
        var stored = await EncryptAsync(AttachmentKeyRing.LoadOrCreate(_dataDirectory, Passphrase));

        // An older secrets/ from another backup replaces the current one.
        DeleteKeyFiles(_dataDirectory);
        File.WriteAllBytes(Path.Combine(_dataDirectory, "secrets", "attachments.key"), Key(7));
        var ring = AttachmentKeyRing.LoadOrCreate(_dataDirectory, Passphrase);

        Assert.Equal(Key(7), ring.CurrentKey);
        Assert.Equal(Content, await DecryptAsync(stored, ring));
        Assert.Single(ReadBackup().Archive);
    }

    [Fact]
    public async Task Export_And_Import_Move_The_Keys_To_Another_Server()
    {
        var stored = await EncryptAsync(AttachmentKeyRing.LoadOrCreate(_dataDirectory));
        var file = Path.Combine(_dataDirectory, "export", "keys" + AttachmentKeyBackup.FileExtension);
        var output = new StringWriter();
        var error = new StringWriter();

        Assert.Equal(0, AttachmentKeyCommands.Run(
            [AttachmentKeyCommands.ExportOption, file], _dataDirectory, null, _ => Passphrase, output, error));
        Assert.True(File.Exists(file), error.ToString());
        // An existing file is never overwritten.
        Assert.Equal(1, AttachmentKeyCommands.Run(
            [AttachmentKeyCommands.ExportOption, file], _dataDirectory, null, _ => Passphrase, output, error));

        // A new server without keys gets the ring as it was.
        var fresh = NewDirectory();
        Assert.Equal(0, AttachmentKeyCommands.Run(
            [AttachmentKeyCommands.ImportOption, file], fresh, Passphrase, null, output, error));
        Assert.Equal(Content, await DecryptAsync(stored, AttachmentKeyRing.LoadOrCreate(fresh)));

        // A server that already made a new key keeps it and adds the old ones.
        var started = NewDirectory();
        var ownKey = AttachmentKeyRing.LoadOrCreate(started).CurrentKey;
        Assert.Equal(0, AttachmentKeyCommands.Run(
            [AttachmentKeyCommands.ImportOption, file], started, Passphrase, null, output, error));
        var merged = AttachmentKeyRing.LoadOrCreate(started);
        Assert.Equal(ownKey, merged.CurrentKey);
        Assert.Equal(Content, await DecryptAsync(stored, merged));

        Assert.Equal(1, AttachmentKeyCommands.Run(
            [AttachmentKeyCommands.ImportOption, file], NewDirectory(), "falsche-passphrase", null, output, error));
    }

    [Fact]
    public async Task The_Copy_Survives_Rotation_And_Orphan_Cleanup()
    {
        using var database = new SqliteTestFactory();
        var service = new AttachmentService(
            database,
            new InfernoOptions
            {
                DataDirectory = _dataDirectory,
                Attachments = { KeyBackupPassphrase = Passphrase }
            },
            TimeProvider.System,
            NullLogger<AttachmentService>.Instance);

        await service.RotateKeyAsync(CancellationToken.None);
        await service.CleanupOrphanFilesAsync(CancellationToken.None);

        Assert.True(File.Exists(AttachmentKeyRing.BackupPath(_dataDirectory)));
    }

    private AttachmentKeySet ReadBackup() =>
        AttachmentKeyBackup.Open(File.ReadAllText(AttachmentKeyRing.BackupPath(_dataDirectory)), Passphrase);

    private static async Task<byte[]> EncryptAsync(AttachmentKeyRing ring)
    {
        using var lease = ring.BeginWrite();
        var stored = new MemoryStream();
        await AttachmentAtRestCrypto.EncryptAsync(new MemoryStream(Content), stored, lease.Key, null, CancellationToken.None);
        return stored.ToArray();
    }

    private static async Task<byte[]> DecryptAsync(byte[] stored, AttachmentKeyRing ring)
    {
        await using var plaintext = await AttachmentAtRestCrypto.OpenAsync(
            new MemoryStream(stored), ring.DecryptKeys, CancellationToken.None);
        var content = new MemoryStream();
        await plaintext.CopyToAsync(content);
        return content.ToArray();
    }

    private static void DeleteKeyFiles(string dataDirectory)
    {
        foreach (var file in Directory.GetFiles(Path.Combine(dataDirectory, "secrets"), "attachments.key*"))
        {
            File.Delete(file);
        }
    }

    private static byte[] Key(byte value) => Enumerable.Repeat(value, 32).ToArray();

    private string NewDirectory()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"inferno-keys-{Guid.NewGuid():N}");
        _directories.Add(directory);
        return directory;
    }

    public void Dispose()
    {
        foreach (var directory in _directories)
        {
            try
            {
                Directory.Delete(directory, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }
}
