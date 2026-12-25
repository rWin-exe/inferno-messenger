using System.Globalization;
using System.Text;

namespace Inferno.Client.Services;

/// <summary>
/// Keeps one desktop client per configuration directory. Two instances share
/// one session file and both rotate the same refresh token; the server treats
/// the second use of a spent token as theft and revokes every session of the
/// account. A second start therefore only asks the running instance to come to
/// the front (it may be hidden in the tray), handing over the link it was
/// started with (a clicked invitation), and exits.
/// </summary>
public sealed class ClientInstanceLock : IDisposable
{
    private const string LockFileName = "client.lock";
    private const string ActivationFileName = "client.activate";

    /// <summary>
    /// A request is read up to this size: a time and a link of about a
    /// hundred characters. Anything larger was not written by a second start.
    /// </summary>
    internal const int MaxRequestBytes = 4096;

    /// <summary>
    /// A request found when the watch begins is followed only this young: a
    /// second start while this one was starting. One left behind by an
    /// instance that was exiting is not opened at some later start.
    /// </summary>
    internal static readonly TimeSpan MaxLeftoverAge = TimeSpan.FromMinutes(1);

    private readonly FileStream _stream;
    private readonly string _directory;
    private FileSystemWatcher? _watcher;

    private ClientInstanceLock(FileStream stream, string directory)
    {
        _stream = stream;
        _directory = directory;
    }

    /// <summary>
    /// Takes the profile for this process. Null when another instance holds
    /// it (<paramref name="problem"/> null) or when the profile cannot be
    /// used at all: read-only, full, no permission (<paramref name="problem"/>
    /// says why). Only the first is a reason to hand over to the running
    /// instance; the second used to end the app without a word.
    /// </summary>
    public static ClientInstanceLock? TryAcquire(string configDirectory, out Exception? problem)
    {
        problem = null;
        try
        {
            Directory.CreateDirectory(configDirectory);
            var stream = new FileStream(
                Path.Combine(configDirectory, LockFileName),
                FileMode.OpenOrCreate,
                FileAccess.ReadWrite,
                FileShare.None);
            return new ClientInstanceLock(stream, configDirectory);
        }
        catch (IOException exception) when (IsHeldByAnotherProcess(exception))
        {
            return null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            problem = exception;
            return null;
        }
    }

    /// <summary>
    /// The lock file is open in another process: a sharing violation on
    /// Windows, a held advisory lock (EWOULDBLOCK) elsewhere.
    /// </summary>
    internal static bool IsHeldByAnotherProcess(IOException exception) =>
        OperatingSystem.IsWindows()
            ? (exception.HResult & 0xFFFF) is 32 or 33
            : exception.HResult is 11 or 35;

    /// <summary>
    /// Asks the running instance for its window and, with
    /// <paramref name="link"/>, to open that link. The request is written to
    /// a file of its own (private: the link carries an invite code) and then
    /// renamed into place, so the running instance never reads half of one.
    /// </summary>
    public static void RequestActivation(string configDirectory, string? link = null)
    {
        var temporary = Path.Combine(configDirectory, $"{ActivationFileName}.{Guid.NewGuid():N}.tmp");
        try
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows())
            {
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            }

            using (var writer = new StreamWriter(temporary, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), options))
            {
                writer.Write(FormatRequest(DateTimeOffset.UtcNow, link));
            }

            File.Move(temporary, Path.Combine(configDirectory, ActivationFileName), overwrite: true);
        }
        catch (Exception)
        {
            // Best effort: the running instance simply stays where it is.
            TryDelete(temporary);
        }
    }

    /// <summary>
    /// Invokes <paramref name="onActivate"/> when a second start asks for the
    /// window, with the link it brought or null. A young request that is
    /// already waiting (a second start while this one was starting) is
    /// followed at once.
    /// </summary>
    public void WatchActivationRequests(Action<string?> onActivate)
    {
        _watcher?.Dispose();
        RemoveLeftovers();
        if (TakeRequest() is { Link: { } waiting, WrittenAt: { } writtenAt } &&
            DateTimeOffset.UtcNow - writtenAt <= MaxLeftoverAge)
        {
            onActivate(waiting);
        }

        var watcher = new FileSystemWatcher(_directory, ActivationFileName)
        {
            NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.CreationTime
        };

        // One write raises several of these; only the first takes the request.
        void OnChanged(object sender, FileSystemEventArgs e)
        {
            if (TakeRequest() is { } request)
            {
                onActivate(request.Link);
            }
        }

        watcher.Created += OnChanged;
        watcher.Changed += OnChanged;
        watcher.Renamed += OnChanged;
        watcher.EnableRaisingEvents = true;
        _watcher = watcher;
    }

    internal static string FormatRequest(DateTimeOffset writtenAt, string? link) =>
        writtenAt.ToString("O", CultureInfo.InvariantCulture) + "\n" +
        (link is null ? string.Empty : link.Trim() + "\n");

    /// <summary>
    /// Reads a request: the time it was written and the link, if any. What a
    /// second start did not write (too large, not text, no time first, a
    /// second line that is no <c>inferno:</c> link) brings no link; the
    /// window still comes to the front, as for any request.
    /// </summary>
    internal static ActivationRequest ParseRequest(ReadOnlySpan<byte> content)
    {
        if (content.Length > MaxRequestBytes)
        {
            return new ActivationRequest(null, null);
        }

        string text;
        try
        {
            text = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true).GetString(content);
        }
        catch (DecoderFallbackException)
        {
            return new ActivationRequest(null, null);
        }

        var lines = text.Split('\n');
        if (!DateTimeOffset.TryParseExact(
                lines[0].Trim(), "O", CultureInfo.InvariantCulture, DateTimeStyles.None, out var writtenAt))
        {
            return new ActivationRequest(null, null);
        }

        var link = lines.Length > 1 ? lines[1].Trim() : null;
        return new ActivationRequest(writtenAt, InviteLink.IsLinkText(link) ? link : null);
    }

    /// <summary>
    /// Takes the waiting request by renaming it, then reads and deletes it:
    /// of the several events one write raises, only the first finds it, and
    /// the link does not stay in the profile. Null when there is none.
    /// </summary>
    private ActivationRequest? TakeRequest()
    {
        var taken = Path.Combine(_directory, $"{ActivationFileName}.{Guid.NewGuid():N}.taken");
        try
        {
            File.Move(Path.Combine(_directory, ActivationFileName), taken);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        try
        {
            using var stream = new FileStream(taken, FileMode.Open, FileAccess.Read, FileShare.Read);
            var buffer = new byte[MaxRequestBytes + 1];
            var length = stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
            return ParseRequest(buffer.AsSpan(0, length));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return new ActivationRequest(null, null);
        }
        finally
        {
            TryDelete(taken);
        }
    }

    /// <summary>Request files a crash left between writing and renaming, or between taking and deleting.</summary>
    private void RemoveLeftovers()
    {
        try
        {
            var options = new EnumerationOptions { MatchType = MatchType.Simple };
            foreach (var path in Directory.EnumerateFiles(_directory, ActivationFileName + ".*", options))
            {
                if (DateTime.UtcNow - File.GetLastWriteTimeUtc(path) > MaxLeftoverAge)
                {
                    TryDelete(path);
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }

    public void Dispose()
    {
        _watcher?.Dispose();
        _watcher = null;
        _stream.Dispose();
    }
}

/// <summary>A second start's request: when it was written and the link it brought (null for none or a bad one).</summary>
internal readonly record struct ActivationRequest(DateTimeOffset? WrittenAt, string? Link);
