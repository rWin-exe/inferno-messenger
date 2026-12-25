using System.Security.Cryptography;

namespace Inferno.Server.Security;

/// <summary>
/// Small file-based key ring for attachment encryption. The current key is
/// <c>attachments.key</c>; a rotation writes the new key to
/// <c>attachments.key.next</c> first, re-encrypts all files, then promotes it
/// and retains the old key as <c>attachments.key.previous</c>. Keys restored
/// from a backup that are none of these are kept, decrypt-only, in
/// <c>attachments.key.archive</c>.
/// </summary>
/// <remarks>
/// With a backup passphrase configured, the ring keeps a passphrase-protected
/// copy of its keys in <c>attachments/key-backup/</c>, so every copy of the
/// attachments carries what is needed to read them. If the key files are
/// missing at start, the keys are restored from that copy instead of
/// replacing them with a new key.
/// <para>
/// Readers get immutable snapshots, so a download that walks
/// <see cref="DecryptKeys"/> while a rotation starts cannot fail. Writers
/// encrypt under a <see cref="WriteLease"/>; a rotation waits until every
/// write that started with an older key has finished before it enumerates the
/// files, so no file written with a key that is about to be retired can slip
/// past the re-encryption.
/// </para>
/// </remarks>
public sealed class AttachmentKeyRing
{
    private readonly Lock _sync = new();
    private readonly KeyPaths _paths;
    private readonly string? _backupPassphrase;
    private readonly ILogger? _logger;
    private readonly Dictionary<long, int> _activeWrites = [];
    private volatile byte[][] _keys;
    private volatile byte[] _current;
    private byte[]? _currentFileKey;
    private byte[]? _previousKey;
    private readonly byte[][] _archive;
    private bool _rotationPending;
    private bool _backupOpensWithPassphrase;
    private long _generation;
    private TaskCompletionSource? _olderWritesDrained;

    private AttachmentKeyRing(KeyPaths paths, AttachmentKeySet keys, string? backupPassphrase, ILogger? logger)
    {
        _paths = paths;
        _backupPassphrase = string.IsNullOrEmpty(backupPassphrase) ? null : backupPassphrase;
        _logger = logger;
        _rotationPending = keys.Next is not null;
        _current = keys.Next ?? keys.Current!;
        _currentFileKey = keys.Current;
        _previousKey = keys.Previous;
        _archive = [.. keys.Archive];
        _keys = [.. keys.All];
    }

    /// <summary>Where the ring keeps its passphrase-protected copy.</summary>
    public static string BackupPath(string dataDirectory) =>
        Path.Combine(dataDirectory, "attachments", "key-backup", "attachment-keys" + AttachmentKeyBackup.FileExtension);

    /// <summary>The keys by role, for a backup.</summary>
    public AttachmentKeySet KeySet
    {
        get
        {
            lock (_sync)
            {
                return KeySetLocked();
            }
        }
    }

    public byte[] CurrentKey => _current;

    public IReadOnlyList<byte[]> DecryptKeys => _keys;

    public bool RotationPending
    {
        get
        {
            lock (_sync)
            {
                return _rotationPending;
            }
        }
    }

    /// <summary>
    /// When the current key file was last written, i.e. when the key was
    /// created or promoted by the last completed rotation.
    /// </summary>
    public DateTimeOffset? CurrentKeyWrittenAt =>
        File.Exists(_paths.Current) ? new DateTimeOffset(File.GetLastWriteTimeUtc(_paths.Current), TimeSpan.Zero) : null;

    /// <param name="backupPassphrase">
    /// Keeps the passphrase-protected copy in <c>attachments/key-backup/</c>
    /// up to date and restores from it; null turns that off.
    /// </param>
    /// <exception cref="InvalidOperationException">
    /// The key files are missing and the copy cannot be opened: starting with
    /// a new key would leave every stored attachment unreadable.
    /// </exception>
    public static AttachmentKeyRing LoadOrCreate(
        string dataDirectory,
        string? backupPassphrase = null,
        ILogger? logger = null)
    {
        var paths = new KeyPaths(dataDirectory);
        Directory.CreateDirectory(paths.Secrets);
        FileSystemSecurity.RestrictDirectory(paths.Secrets);

        var keys = ReadKeys(paths);
        var backupPath = BackupPath(dataDirectory);
        if (keys is null)
        {
            if (File.Exists(backupPath))
            {
                keys = OpenBackupForRestore(backupPath, backupPassphrase);
                WriteKeys(paths, keys);
                logger?.LogWarning(
                    "The attachment keys were missing and have been restored from {Path}.",
                    backupPath);
            }
            else
            {
                var fresh = RandomNumberGenerator.GetBytes(32);
                WriteKey(paths.Current, fresh);
                keys = new AttachmentKeySet(fresh, null, null, []);
                var stored = CountStoredFiles(dataDirectory);
                if (stored > 0)
                {
                    logger?.LogCritical(
                        "No attachment key was found, so a new one was created. The {Count} attachment file(s) already stored cannot be decrypted with it. Restore secrets/attachments.key* from a backup, or import a key backup with --import-attachment-keys.",
                        stored);
                }
            }
        }
        else if (!string.IsNullOrEmpty(backupPassphrase) && File.Exists(backupPath))
        {
            keys = AddKeysOnlyInBackup(paths, keys, backupPath, backupPassphrase, logger);
        }

        var ring = new AttachmentKeyRing(paths, keys, backupPassphrase, logger);
        lock (ring._sync)
        {
            ring.UpdateBackupLocked();
        }

        return ring;
    }

    /// <summary>Reads the keys of a stopped server, e.g. to export them.</summary>
    public static AttachmentKeySet? ReadKeySet(string dataDirectory) => ReadKeys(new KeyPaths(dataDirectory));

    /// <summary>
    /// Brings keys from a backup into the data directory of a stopped server.
    /// Without key files the backup is restored as it is; otherwise its keys
    /// that the ring lacks become decrypt-only archive keys.
    /// </summary>
    /// <returns>True if the ring was restored, false if keys were added.</returns>
    public static (bool Restored, int Added) Import(string dataDirectory, AttachmentKeySet backup)
    {
        var paths = new KeyPaths(dataDirectory);
        Directory.CreateDirectory(paths.Secrets);
        FileSystemSecurity.RestrictDirectory(paths.Secrets);
        var existing = ReadKeys(paths);
        if (existing is null)
        {
            WriteKeys(paths, backup);
            return (true, backup.All.Count());
        }

        var added = MissingKeys(existing, backup);
        if (added.Count > 0)
        {
            WriteArchive(paths, [.. existing.Archive, .. added]);
        }

        return (false, added.Count);
    }

    /// <summary>
    /// Hands out the key for a new encrypted file. Dispose the lease once the
    /// file is in its final place.
    /// </summary>
    public WriteLease BeginWrite()
    {
        lock (_sync)
        {
            var generation = _generation;
            _activeWrites[generation] = _activeWrites.GetValueOrDefault(generation) + 1;
            return new WriteLease(this, generation, _current);
        }
    }

    /// <summary>
    /// Switches new writes to the next key (creating it unless a rotation is
    /// already pending) and completes once all writes that started before
    /// have finished.
    /// </summary>
    public Task BeginRotationAsync(CancellationToken cancellationToken)
    {
        lock (_sync)
        {
            if (!_rotationPending)
            {
                var next = RandomNumberGenerator.GetBytes(32);
                WriteKey(_paths.Next, next);
                _keys = [next, .. _keys];
                _current = next;
                _rotationPending = true;
                UpdateBackupLocked();
            }

            _generation++;
            if (!HasOlderWritesLocked())
            {
                return Task.CompletedTask;
            }

            _olderWritesDrained ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            return _olderWritesDrained.Task.WaitAsync(cancellationToken);
        }
    }

    public void CommitRotation()
    {
        lock (_sync)
        {
            if (!_rotationPending)
            {
                return;
            }

            // On failure the .next key stays in place, so the next start or
            // rotation resumes with it.
            if (File.Exists(_paths.Current))
            {
                File.Move(_paths.Current, _paths.Previous, overwrite: true);
            }

            WriteKey(_paths.Current, _current);
            TryDelete(_paths.Next);
            _previousKey = _currentFileKey;
            _currentFileKey = _current;
            _rotationPending = false;
            UpdateBackupLocked();
        }
    }

    private AttachmentKeySet KeySetLocked() => new(
        _currentFileKey,
        _previousKey,
        _rotationPending ? _current : null,
        _archive);

    /// <summary>Rewrites the backup copy when it no longer matches the ring.</summary>
    private void UpdateBackupLocked()
    {
        if (_backupPassphrase is null)
        {
            return;
        }

        var keys = KeySetLocked();
        var path = BackupPath(_paths.DataDirectory);
        try
        {
            var existing = File.Exists(path) ? File.ReadAllText(path) : null;
            if (existing is not null && AttachmentKeyBackup.ReadFingerprint(existing) == keys.Fingerprint())
            {
                // Same keys, but is it sealed with the configured passphrase?
                // Checked once per start (the key derivation is slow on
                // purpose). An operator who replaced a leaked or forgotten
                // passphrase otherwise kept a backup that the old one still
                // opens and the new one does not, which shows only on the day
                // the keys have to be restored.
                if (_backupOpensWithPassphrase || OpensWith(existing, _backupPassphrase))
                {
                    _backupOpensWithPassphrase = true;
                    return;
                }

                _logger?.LogWarning(
                    "The attachment key backup in {Path} was sealed with a different passphrase; sealing it again with the configured one.",
                    path);
            }

            var directory = Path.GetDirectoryName(path)!;
            Directory.CreateDirectory(directory);
            FileSystemSecurity.RestrictDirectory(directory);
            FileSystemSecurity.WritePrivateFile(path, AttachmentKeyBackup.Create(keys, _backupPassphrase, DateTimeOffset.UtcNow));
            _backupOpensWithPassphrase = true;
            _logger?.LogInformation("Updated the attachment key backup in {Path}.", path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or AttachmentKeyBackupException)
        {
            _logger?.LogError(exception, "Could not update the attachment key backup in {Path}.", path);
        }
    }

    private static bool OpensWith(string backup, string passphrase)
    {
        try
        {
            AttachmentKeyBackup.Open(backup, passphrase);
            return true;
        }
        catch (AttachmentKeyBackupException)
        {
            return false;
        }
    }

    private static AttachmentKeySet OpenBackupForRestore(string backupPath, string? passphrase)
    {
        if (string.IsNullOrEmpty(passphrase))
        {
            throw new InvalidOperationException(
                $"The attachment keys are missing, but {backupPath} holds a backup of them. Set " +
                "Inferno:Attachments:KeyBackupPassphrase to restore it, or move the backup away to start " +
                "with a new key (attachments stored so far then stay unreadable).");
        }

        try
        {
            return AttachmentKeyBackup.Open(File.ReadAllText(backupPath), passphrase);
        }
        catch (AttachmentKeyBackupException exception)
        {
            throw new InvalidOperationException(
                $"The attachment keys are missing and the backup in {backupPath} could not be opened: {exception.Message}");
        }
    }

    /// <summary>
    /// The key files were replaced from elsewhere (e.g. an older copy of
    /// <c>secrets/</c>) while the backup still holds newer keys: keep those.
    /// </summary>
    private static AttachmentKeySet AddKeysOnlyInBackup(
        KeyPaths paths,
        AttachmentKeySet keys,
        string backupPath,
        string passphrase,
        ILogger? logger)
    {
        string content;
        try
        {
            content = File.ReadAllText(backupPath);
        }
        catch (IOException)
        {
            return keys;
        }

        var known = AttachmentKeySet.KeyIds(keys.Fingerprint());
        var inBackup = AttachmentKeyBackup.ReadFingerprint(content) is { } fingerprint
            ? AttachmentKeySet.KeyIds(fingerprint)
            : new HashSet<string>();
        if (inBackup.All(known.Contains))
        {
            return keys;
        }

        AttachmentKeySet backup;
        try
        {
            backup = AttachmentKeyBackup.Open(content, passphrase);
        }
        catch (AttachmentKeyBackupException exception)
        {
            logger?.LogError(
                "The attachment key backup in {Path} holds keys that the key ring lacks, but it could not be opened: {Reason}",
                backupPath,
                exception.Message);
            return keys;
        }

        var added = MissingKeys(keys, backup);
        if (added.Count == 0)
        {
            return keys;
        }

        var archive = new List<byte[]>([.. keys.Archive, .. added]);
        WriteArchive(paths, archive);
        logger?.LogWarning(
            "Added {Count} key(s) from the attachment key backup that the key ring lacked.",
            added.Count);
        return keys with { Archive = archive };
    }

    private static List<byte[]> MissingKeys(AttachmentKeySet existing, AttachmentKeySet backup)
    {
        var known = existing.All.Select(AttachmentKeySet.Id).ToHashSet(StringComparer.Ordinal);
        return [.. backup.All.Where(key => known.Add(AttachmentKeySet.Id(key)))];
    }

    private static AttachmentKeySet? ReadKeys(KeyPaths paths)
    {
        var current = ReadOptional(paths.Current);
        var next = ReadOptional(paths.Next);
        if (current is null && next is null)
        {
            return null;
        }

        return new AttachmentKeySet(current, ReadOptional(paths.Previous), next, ReadArchive(paths.Archive));
    }

    private static void WriteKeys(KeyPaths paths, AttachmentKeySet keys)
    {
        if (keys.Current is not null)
        {
            WriteKey(paths.Current, keys.Current);
        }

        if (keys.Previous is not null)
        {
            WriteKey(paths.Previous, keys.Previous);
        }

        if (keys.Next is not null)
        {
            WriteKey(paths.Next, keys.Next);
        }

        if (keys.Archive.Count > 0)
        {
            WriteArchive(paths, keys.Archive);
        }
    }

    private static List<byte[]> ReadArchive(string path)
    {
        if (!File.Exists(path))
        {
            return [];
        }

        var content = File.ReadAllBytes(path);
        if (content.Length % 32 != 0)
        {
            throw new InvalidOperationException($"Attachment key archive {path} must contain whole 32-byte keys.");
        }

        return [.. content.Chunk(32)];
    }

    private static void WriteArchive(KeyPaths paths, IReadOnlyList<byte[]> keys) =>
        WriteKey(paths.Archive, [.. keys.SelectMany(key => key)]);

    private static int CountStoredFiles(string dataDirectory)
    {
        var directory = Path.Combine(dataDirectory, "attachments");
        return Directory.Exists(directory) ? Directory.EnumerateFiles(directory, "*.bin").Count() : 0;
    }

    private sealed record KeyPaths(string DataDirectory)
    {
        public string Secrets => Path.Combine(DataDirectory, "secrets");
        public string Current => Path.Combine(Secrets, "attachments.key");
        public string Previous => Path.Combine(Secrets, "attachments.key.previous");
        public string Next => Path.Combine(Secrets, "attachments.key.next");
        public string Archive => Path.Combine(Secrets, "attachments.key.archive");
    }

    private void EndWrite(long generation)
    {
        lock (_sync)
        {
            var remaining = _activeWrites[generation] - 1;
            if (remaining == 0)
            {
                _activeWrites.Remove(generation);
            }
            else
            {
                _activeWrites[generation] = remaining;
            }

            if (_olderWritesDrained is not null && !HasOlderWritesLocked())
            {
                _olderWritesDrained.TrySetResult();
                _olderWritesDrained = null;
            }
        }
    }

    private bool HasOlderWritesLocked()
    {
        foreach (var generation in _activeWrites.Keys)
        {
            if (generation < _generation)
            {
                return true;
            }
        }

        return false;
    }

    private static byte[]? ReadOptional(string path)
    {
        if (!File.Exists(path))
        {
            return null;
        }

        var key = File.ReadAllBytes(path);
        if (key.Length != 32)
        {
            throw new InvalidOperationException($"Attachment key file {path} must contain exactly 32 bytes.");
        }

        return key;
    }

    /// <summary>Atomic, so a crash never leaves a truncated (and with it unusable) key.</summary>
    private static void WriteKey(string path, byte[] key) =>
        FileSystemSecurity.WritePrivateFile(path, key);

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
        }
    }

    public sealed class WriteLease : IDisposable
    {
        private readonly AttachmentKeyRing _owner;
        private readonly long _generation;
        private int _disposed;

        internal WriteLease(AttachmentKeyRing owner, long generation, byte[] key)
        {
            _owner = owner;
            _generation = generation;
            Key = key;
        }

        public byte[] Key { get; }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                _owner.EndWrite(_generation);
            }
        }
    }
}
