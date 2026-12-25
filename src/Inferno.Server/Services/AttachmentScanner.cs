using System.Buffers.Binary;
using System.Net.Sockets;
using System.Runtime.ExceptionServices;
using System.Text;
using Inferno.Server.Configuration;
using Inferno.Shared.Contracts;

namespace Inferno.Server.Services;

public interface IAttachmentScanner
{
    /// <summary>
    /// Scans the upload read from <paramref name="content"/>, chunk by chunk;
    /// throws <see cref="ChatException"/> when it is to be refused.
    /// </summary>
    Task ScanAsync(Stream content, CancellationToken cancellationToken);
}

/// <summary>
/// Optional ClamAV scanner using the clamd INSTREAM protocol. If no host is
/// configured the scanner is a no-op, unless RequireScan is on: then every
/// upload is rejected, because nothing can scan it (before, the setting
/// was silently ignored without a host). Infected files are always rejected when
/// clamd answers FOUND. Anything that is not a verdict – clamd unreachable,
/// a timeout, or an ERROR answer such as "INSTREAM size limit exceeded" for a
/// file above clamd's StreamMaxLength – follows RequireScan: with true the
/// upload is rejected (fail-closed), with false it is logged and allowed.
/// <para>
/// A configured scanner reports each scan to
/// <see cref="ServerJobIds.MalwareScanner"/>: a verdict is a success, no
/// verdict a failure. Required without a host, the scanner is failing from
/// the start.
/// </para>
/// </summary>
public sealed class ClamAvAttachmentScanner(
    InfernoOptions options,
    ServerJobStatus status,
    ILogger<ClamAvAttachmentScanner> logger) : IAttachmentScanner
{
    private const int ChunkSize = 8192;
    private const int MaxResponseLength = 1024;

    /// <summary>Null when no scanner is configured and none is required: there is nothing to watch.</summary>
    private readonly ServerJob? _job = JobFor(options, status);

    private static ServerJob? JobFor(InfernoOptions options, ServerJobStatus status)
    {
        if (!string.IsNullOrWhiteSpace(options.Attachments.ClamAvHost))
        {
            return status.Job(ServerJobIds.MalwareScanner);
        }

        if (!options.Attachments.RequireScan)
        {
            return null;
        }

        var job = status.Job(ServerJobIds.MalwareScanner);
        job.Failed(ServerJobFailures.ScannerMissing);
        return job;
    }

    public async Task ScanAsync(Stream content, CancellationToken cancellationToken)
    {
        var host = options.Attachments.ClamAvHost;
        if (string.IsNullOrWhiteSpace(host))
        {
            if (options.Attachments.RequireScan)
            {
                ScannerUnavailable(null, "no scanner is configured (Inferno:Attachments:ClamAvHost is empty)");
            }

            return;
        }

        string response;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(options.Attachments.ScanTimeoutSeconds, 1, 120)));
            response = await ScanWithClamdAsync(host, options.Attachments.ClamAvPort, content, timeout.Token);
        }
        catch (UnreadableContentException exception)
        {
            // The upload itself could not be read (back from the disk). That
            // says nothing about clamd, so RequireScan has no say in it.
            ExceptionDispatchInfo.Capture(exception.InnerException!).Throw();
            throw;
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _job?.Failed(ServerJobFailures.ScannerUnreachable);
            ScannerUnavailable(exception, "clamd could not be reached or did not answer in time");
            return;
        }

        // "stream: OK", "stream: <signature> FOUND" or "<reason> ERROR".
        if (response.EndsWith(" FOUND", StringComparison.Ordinal))
        {
            _job?.Succeeded();
            logger.LogWarning("Attachment rejected by ClamAV: {Verdict}", response);
            throw new ChatException("attachment_infected", "The attachment was blocked by the malware scanner.");
        }

        if (response == "OK" || response.EndsWith(": OK", StringComparison.Ordinal))
        {
            _job?.Succeeded();
            return;
        }

        _job?.Failed(ServerJobFailures.ScannerError);
        ScannerUnavailable(null, $"clamd did not scan the attachment: {response}");
    }

    private void ScannerUnavailable(Exception? exception, string reason)
    {
        if (options.Attachments.RequireScan)
        {
            logger.LogWarning(exception, "Attachment rejected because RequireScan is enabled and {Reason}.", reason);
            throw new ChatException("attachment_scan_failed", "The attachment could not be scanned.");
        }

        logger.LogWarning(exception, "Attachment allowed without a scan because RequireScan is disabled and {Reason}.", reason);
    }

    private static async Task<string> ScanWithClamdAsync(
        string host,
        int port,
        Stream content,
        CancellationToken cancellationToken)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(host, port, cancellationToken);
        await using var stream = client.GetStream();
        await stream.WriteAsync("zINSTREAM\0"u8.ToArray(), cancellationToken);

        // Each chunk goes out with its length in front, as it is read; the
        // chunk of length zero at the end closes the stream.
        var chunk = new byte[4 + ChunkSize];
        try
        {
            int length;
            do
            {
                length = await ReadChunkAsync(content, chunk.AsMemory(4), cancellationToken);
                BinaryPrimitives.WriteInt32BigEndian(chunk, length);
                await stream.WriteAsync(chunk.AsMemory(0, 4 + length), cancellationToken);
            }
            while (length > 0);

            await stream.FlushAsync(cancellationToken);
        }
        catch (IOException)
        {
            // clamd stops reading once a limit is reached and closes the
            // connection after its answer; read what it said.
        }

        // The answer ends with a NUL byte ("z" command) or the connection.
        var response = new StringBuilder();
        var buffer = new byte[256];
        while (response.Length < MaxResponseLength)
        {
            int read;
            try
            {
                read = await stream.ReadAsync(buffer, cancellationToken);
            }
            catch (IOException) when (response.Length > 0)
            {
                break;
            }

            if (read <= 0)
            {
                break;
            }

            var end = Array.IndexOf(buffer, (byte)0, 0, read);
            response.Append(Encoding.ASCII.GetString(buffer, 0, end < 0 ? read : end));
            if (end >= 0)
            {
                break;
            }
        }

        if (response.Length == 0)
        {
            throw new IOException("clamd closed the connection without an answer.");
        }

        return response.ToString().Trim();
    }

    /// <summary>Fills <paramref name="buffer"/> from the upload, short only at its end.</summary>
    private static async Task<int> ReadChunkAsync(Stream content, Memory<byte> buffer, CancellationToken cancellationToken)
    {
        try
        {
            return await content.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            throw new UnreadableContentException(exception);
        }
    }

    /// <summary>Reading the upload failed, as opposed to talking to clamd.</summary>
    private sealed class UnreadableContentException(Exception inner) : Exception(inner.Message, inner);
}
