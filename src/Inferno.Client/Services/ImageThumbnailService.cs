using System.Security.Cryptography;
using Avalonia.Media.Imaging;

namespace Inferno.Client.Services;

/// <summary>
/// The small pictures of image attachments in the history. The app loads,
/// decrypts and decodes them itself: images up to <see cref="MaxBytes"/>,
/// at most two at a time, decoded at most <see cref="Width"/> pixels wide by
/// <see cref="SafeImageDecoder"/>. They are kept in memory only, never on
/// disk; the decrypted bytes are wiped once decoded. On a metered connection
/// (a phone on mobile data) nothing is loaded: the attachment keeps its
/// buttons, and a tap still opens it.
/// </summary>
public sealed class ImageThumbnailService(IConnectionCost connection)
{
    /// <summary>Larger images are only loaded when asked for.</summary>
    public const long MaxBytes = 10L * 1024 * 1024;

    /// <summary>Width of the decoded picture: sharp at 320 points on a 2x display.</summary>
    public const int Width = 640;

    /// <summary>How many pictures stay in memory beyond the messages that show them.</summary>
    internal const int CacheSize = 64;

    private readonly SemaphoreSlim _gate = new(2);
    private readonly Lock _cacheGate = new();
    private readonly LinkedList<(Guid Id, Bitmap Bitmap)> _order = new();
    private readonly Dictionary<Guid, LinkedListNode<(Guid Id, Bitmap Bitmap)>> _cache = [];

    /// <summary>Whether pictures may be loaded now: not on a metered connection.</summary>
    public bool MayLoad => !connection.IsMetered;

    /// <summary>A picture this session already has, without loading anything.</summary>
    public Bitmap? Cached(Guid attachmentId)
    {
        lock (_cacheGate)
        {
            if (!_cache.TryGetValue(attachmentId, out var node))
            {
                return null;
            }

            _order.Remove(node);
            _order.AddFirst(node);
            return node.Value.Bitmap;
        }
    }

    /// <summary>
    /// The picture of an attachment: from memory, or loaded with
    /// <paramref name="load"/> (the plaintext of the file, null when there is
    /// none) and decoded. Null when it cannot be shown as a picture.
    /// </summary>
    public async Task<Bitmap?> GetAsync(Guid attachmentId, Func<Task<byte[]?>> load)
    {
        if (Cached(attachmentId) is { } cached)
        {
            return cached;
        }

        await _gate.WaitAsync();
        try
        {
            if (Cached(attachmentId) is { } loaded)
            {
                return loaded;
            }

            var bytes = await load();
            if (bytes is null)
            {
                return null;
            }

            try
            {
                var bitmap = await Task.Run(() => SafeImageDecoder.TryDecode(bytes, Width));
                if (bitmap is not null)
                {
                    Remember(attachmentId, bitmap);
                }

                return bitmap;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(bytes);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private void Remember(Guid attachmentId, Bitmap bitmap)
    {
        lock (_cacheGate)
        {
            if (_cache.ContainsKey(attachmentId))
            {
                return;
            }

            _cache[attachmentId] = _order.AddFirst((attachmentId, bitmap));
            while (_order.Count > CacheSize && _order.Last is { } oldest)
            {
                // Not disposed: a message on screen may still show it.
                _order.RemoveLast();
                _cache.Remove(oldest.Value.Id);
            }
        }
    }
}
