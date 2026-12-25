using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Microsoft.Net.Http.Headers;
using Inferno.Server.Auth;
using Inferno.Server.Configuration;
using Inferno.Server.Data;
using Inferno.Server.Security;
using Inferno.Shared.Contracts;
using Inferno.Shared.Validation;

namespace Inferno.Server.Services;

/// <summary>
/// An attachment opened for sending: its stored file, already known to open
/// with a key of the ring, decrypted block by block as it is read. Dispose
/// it once the response is complete.
/// </summary>
public sealed class AttachmentDownload : IDisposable
{
    private readonly Stream _stored;
    private readonly AttachmentAtRestCrypto.PlaintextStream _plaintext;
    private readonly string _sha256;

    internal AttachmentDownload(Attachment attachment, Stream stored, AttachmentAtRestCrypto.PlaintextStream plaintext)
    {
        AttachmentId = attachment.Id;
        FileName = attachment.FileName;
        ContentType = attachment.ContentType;
        Size = attachment.Size;
        _sha256 = attachment.Sha256;
        _stored = stored;
        _plaintext = plaintext;
    }

    public Guid AttachmentId { get; }
    public string FileName { get; }
    public string ContentType { get; }

    /// <summary>The size recorded at upload, which the response announces.</summary>
    public long Size { get; }

    /// <summary>
    /// The file, block by block as it is decrypted; each block is valid until
    /// the next one is asked for. The block that completes <see cref="Size"/>
    /// comes only once everything up to it matched the SHA-256 recorded at
    /// upload. A stored file that was damaged, cut, extended or swapped for
    /// another throws <see cref="CryptographicException"/> before that, so
    /// whoever passes the blocks on never hands out all bytes of a wrong file.
    /// </summary>
    public async IAsyncEnumerable<ReadOnlyMemory<byte>> ReadBlocksAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long read = 0;
        while (true)
        {
            var block = await _plaintext.ReadBlockAsync(cancellationToken);
            if (block.Length > Size - read)
            {
                throw new CryptographicException("The attachment is longer than it was at upload.");
            }

            hash.AppendData(block.Span);
            read += block.Length;
            if (read == Size)
            {
                if (!string.Equals(Convert.ToHexStringLower(hash.GetHashAndReset()), _sha256, StringComparison.OrdinalIgnoreCase))
                {
                    throw new CryptographicException("The attachment does not match the SHA-256 recorded at upload.");
                }

                if (!block.IsEmpty)
                {
                    yield return block;
                }

                yield break;
            }

            if (block.IsEmpty)
            {
                throw new CryptographicException("The attachment is shorter than it was at upload.");
            }

            yield return block;
        }
    }

    public void Dispose()
    {
        _plaintext.Dispose();
        _stored.Dispose();
    }
}

/// <param name="Reencrypted">Files now encrypted with the new key.</param>
/// <param name="Unreadable">
/// Files that cannot be decrypted: no key in the ring opens them, or a block
/// is damaged. They were unreadable before the rotation as well and are left
/// untouched.
/// </param>
/// <param name="Failed">
/// Files that could not be read or rewritten (an I/O or permission error).
/// The rotation is then left pending, so it resumes on the next run instead
/// of retiring a key such a file may still need.
/// </param>
public sealed record AttachmentKeyRotationResult(int Reencrypted, int Unreadable, int Failed = 0)
{
    public bool Completed => Failed == 0;
}

public sealed class AttachmentService(
    IDbContextFactory<InfernoDbContext> dbFactory,
    InfernoOptions options,
    TimeProvider timeProvider,
    ILogger<AttachmentService> logger,
    IAttachmentScanner? scanner = null)
{
    private const string AttachmentsFolder = "attachments";
    private readonly AttachmentKeyRing _keyRing = AttachmentKeyRing.LoadOrCreate(
        options.DataDirectory,
        options.Attachments.KeyBackupPassphrase,
        logger);
    private readonly SemaphoreSlim _rotationGate = new(1, 1);

    /// <summary>Uploads not yet sent with a message that one member may hold.</summary>
    internal int MaxPendingUploads => Math.Max(8, options.Limits.MaxAttachmentsPerMessage * 3);

    /// <summary>Bytes of uploads not yet sent with a message that one member may hold.</summary>
    internal long MaxPendingBytes => 4 * MaxBytes;

    /// <summary>
    /// Free bytes on the volume that holds the data directory, or null when
    /// it cannot be told. Replaceable in tests.
    /// </summary>
    internal Func<string, long?> FreeDiskProbe { get; set; } = DataVolume.FreeBytes;

    /// <summary>When the current attachment key was created or last rotated.</summary>
    public DateTimeOffset? CurrentKeyWrittenAt => _keyRing.CurrentKeyWrittenAt;

    public bool KeyRotationPending => _keyRing.RotationPending;

    private long MaxBytes => options.Limits.MaxAttachmentBytes;

    public static string FormatSize(long bytes)
    {
        if (bytes < 1024)
        {
            return $"{bytes} B";
        }

        if (bytes < 1024 * 1024)
        {
            return $"{bytes / 1024d:0.#} KB";
        }

        return $"{bytes / (1024d * 1024d):0.#} MB";
    }

    /// <summary>
    /// Stores the upload read from <paramref name="content"/> to its end. It
    /// goes through the at-rest encryption straight into a temporary file
    /// (SHA-256 and size are taken on the way), is scanned from there, and
    /// only then takes its place and gets its row. Never more than a few
    /// blocks of it are in memory.
    /// </summary>
    public async Task<AttachmentDto> UploadAsync(
        Guid userId,
        Stream content,
        string? fileName,
        string? contentType,
        CancellationToken cancellationToken)
    {
        var name = SanitizeFileName(fileName);
        var type = NormalizeContentType(contentType);
        var directory = GetDirectory();
        Directory.CreateDirectory(directory);
        FileSystemSecurity.RestrictDirectory(directory);

        var storageName = Guid.NewGuid().ToString("N") + ".bin";
        var finalPath = Path.Combine(directory, storageName);
        var temporaryPath = finalPath + ".tmp";

        try
        {
            long size;
            string hash;

            // Held until the file is in its place, while it arrives as well:
            // a rotation that starts meanwhile waits for this upload.
            using (var lease = _keyRing.BeginWrite())
            {
                using (var sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
                {
                    var upload = new LimitedUpload(content, MaxBytes);
                    size = await FileSystemSecurity.WriteDurableAsync(
                        temporaryPath,
                        target => AttachmentAtRestCrypto.EncryptAsync(upload, target, lease.Key, sha256, cancellationToken));
                    hash = Convert.ToHexStringLower(sha256.GetHashAndReset());
                }

                if (size == 0)
                {
                    throw new ChatException("attachment_empty", "The file is empty.");
                }

                // Again, now with the size that arrived instead of the one
                // announced, and with what was stored while it arrived.
                await EnsurePendingQuotaAsync(userId, size, incomingOnDisk: true, cancellationToken);
                if (scanner is not null)
                {
                    await ScanTemporaryAsync(scanner, temporaryPath, lease.Key, cancellationToken);
                }

                File.Move(temporaryPath, finalPath);
                FileSystemSecurity.RestrictFile(finalPath);
            }

            await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
            var attachment = new Attachment
            {
                Id = Guid.NewGuid(),
                UploaderId = userId,
                FileName = name,
                ContentType = type,
                StorageName = storageName,
                Size = size,
                Sha256 = hash,
                CreatedAt = timeProvider.GetUtcNow()
            };
            db.Attachments.Add(attachment);
            await db.SaveChangesAsync(cancellationToken);
            logger.LogInformation("Attachment {AttachmentId} uploaded by {UserId} ({Size} bytes).",
                attachment.Id, userId, attachment.Size);
            return DtoMapper.ToAttachmentDto(attachment);
        }
        catch
        {
            TryDelete(finalPath);
            TryDelete(temporaryPath);
            throw;
        }
    }

    /// <summary>
    /// Hands the scanner the plaintext of an upload's temporary file,
    /// decrypted block by block as the scanner reads it.
    /// </summary>
    private static async Task ScanTemporaryAsync(
        IAttachmentScanner scanner,
        string path,
        byte[] key,
        CancellationToken cancellationToken)
    {
        await using var stored = OpenStored(path);
        await using var plaintext = await AttachmentAtRestCrypto.OpenAsync(stored, [key], cancellationToken);
        await scanner.ScanAsync(plaintext, cancellationToken);
    }

    /// <summary>
    /// What a multipart request may carry besides the file: boundaries and
    /// the part headers (at most 16 KiB each by default).
    /// </summary>
    internal const long MultipartOverheadAllowance = 64 * 1024;

    /// <summary>
    /// Refuses an upload before its body is read: when the member's unsent
    /// uploads leave no room for a file of at least the announced size, or the
    /// announced size cannot fit under the file limit. Reading the body first
    /// cost the server a full upload (buffered to disk) for every refusal.
    /// </summary>
    /// <param name="requestLength">The request's Content-Length, if any.</param>
    public async Task EnsureUploadAllowedAsync(Guid userId, long? requestLength, CancellationToken cancellationToken)
    {
        var atLeast = requestLength is { } length ? Math.Max(1, length - MultipartOverheadAllowance) : 1;
        if (atLeast > MaxBytes)
        {
            throw TooLarge(MaxBytes);
        }

        await EnsurePendingQuotaAsync(userId, atLeast, incomingOnDisk: false, cancellationToken);
    }

    private static ChatException TooLarge(long maxBytes) =>
        new("attachment_too_large", $"The file is larger than {FormatSize(maxBytes)}.");

    /// <summary>
    /// Uploads only become useful when a message claims them, and unclaimed
    /// ones are kept for a day. Without a bound per member, one account could
    /// fill the disk with uploads it never sends (ten per minute per address).
    /// <para>
    /// Sent attachments count as well: against what one member may keep on
    /// the server, and against the free space the data volume must retain.
    /// Before these two bounds a single member could add about 15 GB an hour
    /// until the database could no longer write.
    /// </para>
    /// </summary>
    /// <param name="incomingOnDisk">
    /// The upload is on the data volume already (its temporary file), so the
    /// free space no longer has to make room for it.
    /// </param>
    private async Task EnsurePendingQuotaAsync(
        Guid userId,
        long incomingBytes,
        bool incomingOnDisk,
        CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var pending = db.Attachments.AsNoTracking()
            .Where(item => item.UploaderId == userId &&
                           item.MessageId == null &&
                           item.DirectMessageId == null);
        var count = await pending.CountAsync(cancellationToken);
        var bytes = count == 0 ? 0 : await pending.SumAsync(item => item.Size, cancellationToken);
        if (count >= MaxPendingUploads || bytes + incomingBytes > MaxPendingBytes)
        {
            throw new ChatException(
                "attachment_quota",
                "Too many uploads have not been sent yet. Send or remove them first.",
                StatusCodes.Status429TooManyRequests);
        }

        var perMember = options.Attachments.MaxStoredMegabytesPerMember * 1024L * 1024L;
        if (perMember > 0)
        {
            var stored = await db.Attachments.AsNoTracking()
                .Where(item => item.UploaderId == userId)
                .SumAsync(item => (long?)item.Size, cancellationToken) ?? 0;
            if (stored + incomingBytes > perMember)
            {
                throw new ChatException(
                    "attachment_storage_quota",
                    "Your attachment storage on this server is full.",
                    StatusCodes.Status413PayloadTooLarge);
            }
        }

        var floor = options.Attachments.MinFreeDiskMegabytes * 1024L * 1024L;
        var needed = incomingOnDisk ? 0 : incomingBytes;
        if (floor > 0 && FreeDiskProbe(options.DataDirectory) is { } free && free - needed < floor)
        {
            logger.LogWarning(
                "Upload refused: {Free} bytes are free on the data volume, {Floor} must stay free (Inferno:Attachments:MinFreeDiskMegabytes).",
                free,
                floor);
            throw new ChatException(
                "attachment_storage_full",
                "The server has no room for more attachments.",
                StatusCodes.Status507InsufficientStorage);
        }
    }

    /// <summary>
    /// Deletes an upload of <paramref name="userId"/> that no message uses.
    /// Anything else (another member's upload, one already sent, an unknown
    /// id) is left alone without telling which it was.
    /// </summary>
    public async Task DiscardPendingAsync(Guid userId, Guid attachmentId, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var pending = db.Attachments.Where(item =>
            item.Id == attachmentId &&
            item.UploaderId == userId &&
            item.MessageId == null &&
            item.DirectMessageId == null);
        var storageName = await pending.Select(item => item.StorageName).FirstOrDefaultAsync(cancellationToken);
        if (storageName is null)
        {
            return;
        }

        // Conditional: if a message claimed it in the meantime, it stays.
        if (await pending.ExecuteDeleteAsync(cancellationToken) == 1)
        {
            DeleteStoredFiles([storageName]);
            logger.LogInformation("Pending attachment {AttachmentId} discarded by {UserId}.", attachmentId, userId);
        }
    }

    public async Task<Attachment> ClaimAsync(
        InfernoDbContext db,
        Guid uploaderId,
        Guid attachmentId,
        Guid? messageId,
        Guid? directMessageId,
        CancellationToken cancellationToken)
    {
        var attachment = await db.Attachments.FirstOrDefaultAsync(
            item => item.Id == attachmentId && item.UploaderId == uploaderId,
            cancellationToken);
        if (attachment is null ||
            attachment.MessageId is not null ||
            attachment.DirectMessageId is not null)
        {
            throw new ChatException("attachment_not_found", "The attachment is unavailable or already used.");
        }

        if (!File.Exists(GetPath(attachment.StorageName)))
        {
            throw new ChatException("attachment_missing", "The attachment file is no longer available.");
        }

        attachment.MessageId = messageId;
        attachment.DirectMessageId = directMessageId;
        return attachment;
    }

    public async Task<AttachmentDownload> GetDownloadAsync(
        Guid userId,
        Guid attachmentId,
        CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var attachment = await db.Attachments
            .AsNoTracking()
            .Include(item => item.Message)
            .ThenInclude(message => message!.Channel)
            .Include(item => item.DirectMessage)
            .ThenInclude(message => message!.Conversation)
            .FirstOrDefaultAsync(item => item.Id == attachmentId, cancellationToken)
            ?? throw new ChatException("attachment_not_found", "Attachment not found.");

        // A disappearing message's files go with it, also in the seconds
        // before the sweep removes them.
        var now = timeProvider.GetUtcNow();
        if (attachment.Message?.ExpiresAt <= now || attachment.DirectMessage?.ExpiresAt <= now)
        {
            throw new ChatException("attachment_not_found", "Attachment not found.");
        }

        if (attachment.Message is { } message)
        {
            if (message.Channel.IsPrivate &&
                !await db.ChannelMembers.AnyAsync(
                    member => member.ChannelId == message.ChannelId && member.UserId == userId,
                    cancellationToken))
            {
                throw new ChatException("forbidden", "You cannot access this attachment.");
            }
        }
        else if (attachment.DirectMessage is { } directMessage)
        {
            var conversation = directMessage.Conversation;
            if (conversation.UserLowId != userId && conversation.UserHighId != userId)
            {
                throw new ChatException("forbidden", "You cannot access this attachment.");
            }
        }
        else if (attachment.UploaderId != userId)
        {
            throw new ChatException("forbidden", "You cannot access this attachment.");
        }

        FileStream stored;
        try
        {
            stored = OpenStored(GetPath(attachment.StorageName));
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            throw new ChatException("attachment_missing", "The attachment file is no longer available.");
        }

        try
        {
            // Only the first block is read here; the rest as it is sent.
            var plaintext = await AttachmentAtRestCrypto.OpenAsync(stored, _keyRing.DecryptKeys, cancellationToken);
            return new AttachmentDownload(attachment, stored, plaintext);
        }
        catch (CryptographicException exception)
        {
            await stored.DisposeAsync();
            logger.LogError(exception, "Attachment {AttachmentId} cannot be decrypted with any known key.", attachment.Id);
            throw new ChatException(
                "attachment_integrity",
                "The attachment failed its integrity check.",
                StatusCodes.Status500InternalServerError);
        }
        catch
        {
            await stored.DisposeAsync();
            throw;
        }
    }

    /// <summary>
    /// Re-encrypts every stored attachment with a fresh key. Safe while the
    /// server is in use: uploads switch to the new key immediately, the
    /// rotation waits for uploads still using the old one, files deleted in
    /// the meantime are skipped, and an interrupted run resumes with the same
    /// new key.
    /// </summary>
    public async Task<AttachmentKeyRotationResult> RotateKeyAsync(CancellationToken cancellationToken)
    {
        await _rotationGate.WaitAsync(cancellationToken);
        try
        {
            await _keyRing.BeginRotationAsync(cancellationToken);
            var directory = GetDirectory();
            var reencrypted = 0;
            var unreadable = 0;
            var failed = 0;
            if (Directory.Exists(directory))
            {
                foreach (var path in Directory.EnumerateFiles(directory))
                {
                    if (IsTemporaryFile(path))
                    {
                        continue;
                    }

                    ReencryptOutcome outcome;
                    try
                    {
                        outcome = await ReencryptAsync(path, cancellationToken);
                    }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                    {
                        // One bad file (a disk error, wrong permissions) used
                        // to end the whole run, and every later file stayed on
                        // the old key until it was fixed. The others are
                        // rotated; this one is retried on the next run.
                        logger.LogWarning(exception, "Attachment file {Path} could not be re-encrypted.", path);
                        failed++;
                        continue;
                    }

                    switch (outcome)
                    {
                        case ReencryptOutcome.Reencrypted:
                            reencrypted++;
                            break;
                        case ReencryptOutcome.Unreadable:
                            unreadable++;
                            break;
                    }
                }
            }

            if (failed == 0)
            {
                _keyRing.CommitRotation();
                logger.LogInformation(
                    "Rotated attachment encryption key and re-encrypted {Count} file(s).",
                    reencrypted);
            }
            else
            {
                // Committing would retire the previous key, and a file that
                // was skipped here may still be encrypted with it. The new
                // key stays in use for writes; the next run starts over.
                logger.LogError(
                    "Re-encrypted {Count} attachment file(s), but {Failed} could not be read or written. The key rotation stays pending and resumes on the next check; see the warnings above.",
                    reencrypted,
                    failed);
            }

            if (unreadable > 0)
            {
                logger.LogError(
                    "{Count} attachment file(s) could not be decrypted (no key in the key ring opens them, or they are damaged) and were left unchanged.",
                    unreadable);
            }

            return new AttachmentKeyRotationResult(reencrypted, unreadable, failed);
        }
        finally
        {
            _rotationGate.Release();
        }
    }

    private enum ReencryptOutcome
    {
        Reencrypted,
        Skipped,
        Unreadable
    }

    /// <summary>
    /// Decrypts a file with the key of the ring that opens it and encrypts it
    /// with the current key in the same pass, block by block, into a
    /// temporary file that then replaces it in one step. A download that
    /// opened the file before keeps reading the old one to its end.
    /// </summary>
    private async Task<ReencryptOutcome> ReencryptAsync(string path, CancellationToken cancellationToken)
    {
        FileStream stored;
        try
        {
            stored = OpenStored(path);
        }
        catch (FileNotFoundException)
        {
            // Deleted by retention or a message deletion since the listing.
            return ReencryptOutcome.Skipped;
        }

        var temporary = TemporaryPathFor(path);
        try
        {
            await using (stored)
            {
                AttachmentAtRestCrypto.PlaintextStream plaintext;
                try
                {
                    plaintext = await AttachmentAtRestCrypto.OpenAsync(stored, _keyRing.DecryptKeys, cancellationToken);
                }
                catch (CryptographicException exception)
                {
                    logger.LogError(exception, "Attachment file {Path} cannot be decrypted with any known key.", path);
                    return ReencryptOutcome.Unreadable;
                }

                await using (plaintext)
                {
                    try
                    {
                        await FileSystemSecurity.WriteDurableAsync(
                            temporary,
                            target => AttachmentAtRestCrypto.EncryptAsync(plaintext, target, _keyRing.CurrentKey, null, cancellationToken));
                    }
                    catch (CryptographicException exception)
                    {
                        // A key opens it, but a later block does not: damaged
                        // on disk. Left as it is, like a file no key opens.
                        TryDelete(temporary);
                        logger.LogError(exception, "Attachment file {Path} is damaged and cannot be decrypted to its end.", path);
                        return ReencryptOutcome.Unreadable;
                    }
                }
            }

            FileSystemSecurity.RestrictFile(temporary);
            if (!File.Exists(path))
            {
                // Do not bring back a file that was deleted meanwhile.
                TryDelete(temporary);
                return ReencryptOutcome.Skipped;
            }

            File.Move(temporary, path, overwrite: true);
            FileSystemSecurity.RestrictFile(path);
            return ReencryptOutcome.Reencrypted;
        }
        catch
        {
            TryDelete(temporary);
            throw;
        }
    }

    /// <summary>
    /// Opens a stored file for reading. It can still be replaced (a key
    /// rotation) or deleted (a message deletion) meanwhile; the reader keeps
    /// the file it opened.
    /// </summary>
    private static FileStream OpenStored(string path) => new(path, new FileStreamOptions
    {
        Mode = FileMode.Open,
        Access = FileAccess.Read,
        Share = FileShare.Read | FileShare.Delete,
        Options = FileOptions.Asynchronous | FileOptions.SequentialScan,

        // The blocks are read whole; a buffer of the stream's own would only
        // copy them once more.
        BufferSize = 0
    });

    private static bool IsTemporaryFile(string path) =>
        path.EndsWith(".tmp", StringComparison.Ordinal) ||
        path.EndsWith(".migrate", StringComparison.Ordinal);

    /// <summary>
    /// A unique sibling for re-encrypting <paramref name="path"/>, so two
    /// rotations never write the same file.
    /// </summary>
    private static string TemporaryPathFor(string path) =>
        $"{path}.{Guid.NewGuid():N}.migrate";

    public void DeleteStoredFiles(IEnumerable<string> storageNames)
    {
        foreach (var storageName in storageNames)
        {
            TryDelete(GetPath(storageName));
        }
    }

    public async Task CleanupOrphansAsync(CancellationToken cancellationToken)
    {
        var cutoff = timeProvider.GetUtcNow().AddHours(-24);
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var orphans = await db.Attachments
            .Where(item => item.MessageId == null &&
                           item.DirectMessageId == null &&
                           item.CreatedAt < cutoff)
            .ToListAsync(cancellationToken);
        if (orphans.Count == 0)
        {
            return;
        }

        db.Attachments.RemoveRange(orphans);
        await db.SaveChangesAsync(cancellationToken);
        DeleteStoredFiles(orphans.Select(item => item.StorageName));
        logger.LogInformation("Removed {Count} orphaned attachment uploads.", orphans.Count);
    }

    public async Task CleanupOrphanFilesAsync(CancellationToken cancellationToken)
    {
        var directory = GetDirectory();
        if (!Directory.Exists(directory))
        {
            return;
        }

        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var known = (await db.Attachments
                .AsNoTracking()
                .Select(item => item.StorageName)
                .ToListAsync(cancellationToken))
            .ToHashSet(StringComparer.Ordinal);

        var now = timeProvider.GetUtcNow();
        foreach (var path in Directory.EnumerateFiles(directory))
        {
            if (IsTemporaryFile(path))
            {
                // Do not race an in-flight upload or key rotation. Only clean
                // temporary files that have clearly been abandoned.
                try
                {
                    if (File.GetLastWriteTimeUtc(path) < now.AddHours(-1).UtcDateTime)
                    {
                        TryDelete(path);
                    }
                }
                catch (IOException)
                {
                }
                continue;
            }

            if (!known.Contains(Path.GetFileName(path)))
            {
                // A file can be written just before its database row is
                // committed. Treat only clearly abandoned unknown files as
                // orphans, never a fresh in-flight upload.
                try
                {
                    if (File.GetLastWriteTimeUtc(path) < now.AddHours(-1).UtcDateTime)
                    {
                        TryDelete(path);
                    }
                }
                catch (IOException)
                {
                }
            }
        }
    }

    private string GetDirectory() => Path.Combine(options.DataDirectory, AttachmentsFolder);
    private string GetPath(string storageName) => Path.Combine(GetDirectory(), storageName);

    private static string SanitizeFileName(string? raw)
    {
        var name = Path.GetFileName((raw ?? string.Empty).Replace('\\', '/'));
        if (string.IsNullOrWhiteSpace(name))
        {
            name = "attachment";
        }

        var cleaned = new string(name
            .Where(character => !char.IsControl(character) &&
                                !ChatText.IsDirectionalFormatting(character) &&
                                !ChatText.IsDirectionalMark(character) &&
                                character is not '"' and not '<' and not '>' and not '|')
            .ToArray())
            .Trim();
        if (string.IsNullOrWhiteSpace(cleaned))
        {
            cleaned = "attachment";
        }

        return cleaned.Length <= 180 ? cleaned : cleaned[^180..];
    }

    /// <summary>
    /// The declared type is stored and later sent as the <c>Content-Type</c>
    /// header of every download. It comes from the uploader, so anything that
    /// is not a plain ASCII media type falls back to a generic one: Kestrel
    /// refuses non-ASCII header values, and such an attachment could not be
    /// downloaded by anyone (HTTP 500).
    /// </summary>
    internal static string NormalizeContentType(string? raw)
    {
        const string fallback = "application/octet-stream";
        if (string.IsNullOrWhiteSpace(raw))
        {
            return fallback;
        }

        var cleaned = new string(raw
            .Where(character => !char.IsControl(character))
            .ToArray())
            .Trim();
        if (cleaned.Length is 0 or > 120 ||
            cleaned.Any(character => character is < ' ' or > '~') ||
            !MediaTypeHeaderValue.TryParse(cleaned, out _))
        {
            return fallback;
        }

        return cleaned;
    }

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

    /// <summary>
    /// An upload as it arrives, refused as soon as more than the attachment
    /// limit has come: its size is only known once it has been read.
    /// </summary>
    private sealed class LimitedUpload(Stream inner, long maxBytes) : Stream
    {
        private long _total;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            Count(await inner.ReadAsync(buffer, cancellationToken));

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override int Read(byte[] buffer, int offset, int count) => Count(inner.Read(buffer, offset, count));

        private int Count(int read)
        {
            _total += read;
            return _total <= maxBytes ? read : throw TooLarge(maxBytes);
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
