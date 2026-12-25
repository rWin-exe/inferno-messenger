using System.Text;

namespace Inferno.Server.Services;

/// <summary>
/// Prevents two Inferno server processes from sharing the same data directory.
/// Presence, voice sessions, screen frames, passkey ceremonies, and the SQLite
/// connection are currently single-node state. Multi-node is deferred, not a
/// final architectural rejection.
/// </summary>
public sealed class InfernoInstanceLock : IDisposable
{
    private readonly FileStream _stream;
    private readonly string _path;
    private bool _disposed;

    private InfernoInstanceLock(FileStream stream, string path)
    {
        _stream = stream;
        _path = path;
    }

    public static InfernoInstanceLock Acquire(string dataDirectory)
    {
        var path = Path.Combine(dataDirectory, "inferno.lock");
        FileStream stream;
        try
        {
            stream = new FileStream(
                path,
                FileMode.OpenOrCreate,
                FileAccess.ReadWrite,
                FileShare.None);
        }
        catch (IOException exception)
        {
            throw new IOException(
                $"The Inferno data directory '{dataDirectory}' is already in use by another server process. " +
                "Inferno currently runs in single-node mode; multi-node is not implemented yet. Stop the other instance before starting a second one.",
                exception);
        }

        try
        {
            stream.SetLength(0);
            using var writer = new StreamWriter(
                stream,
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
                leaveOpen: true);
            writer.Write($"pid={Environment.ProcessId} started={DateTimeOffset.UtcNow:O}\n");
            writer.Flush();
            stream.Flush(flushToDisk: true);
            return new InfernoInstanceLock(stream, path);
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _stream.Dispose();
    }
}
