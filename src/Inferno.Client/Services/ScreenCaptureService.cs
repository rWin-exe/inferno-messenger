using System.Diagnostics;
using System.Globalization;
using Inferno.Client.Localization;
using Inferno.Client.Models;

namespace Inferno.Client.Services;

public sealed class ScreenCaptureException(string message) : Exception(message);

public sealed class ScreenCaptureService : IAsyncDisposable
{
    private const int MaxFrameBytes = 4 * 1024 * 1024;

    private const int MaxConsecutiveFailedUploads = LatestFrameUploader.DefaultMaxConsecutiveFailures;

    /// <summary>
    /// Captures in a row that ended without a frame although the shared window
    /// was on screen (FFmpeg cannot read a window that reaches past the edge
    /// of the screen), after which the share ends: about five minutes.
    /// </summary>
    internal const int MaxBlindRestarts = 60;

    /// <summary>How often a hidden shared window is looked at for its return.</summary>
    private static readonly TimeSpan WindowCheckInterval = TimeSpan.FromSeconds(1);

    /// <summary>How often a captured window is looked at for a new size.</summary>
    private static readonly TimeSpan WindowSizeCheckInterval = TimeSpan.FromSeconds(2);

    /// <summary>
    /// While a shared window cannot be captured its last frame goes out again
    /// this often: the server ends a share that sends nothing for 12 seconds,
    /// and viewers keep seeing the window as it was.
    /// </summary>
    internal static readonly TimeSpan KeepAliveInterval = TimeSpan.FromSeconds(4);

    private readonly Lock _gate = new();
    private Process? _process;
    private CancellationTokenSource? _cts;
    private Task? _runTask;
    private bool _disposed;

    public bool IsRunning
    {
        get
        {
            lock (_gate)
            {
                return _runTask is { IsCompleted: false };
            }
        }
    }

    public event Action<string>? Ended;

    /// <summary>
    /// A shared window cannot be captured for now (with the reason), or it is
    /// captured again (null). Raised on a pool thread.
    /// </summary>
    public event Action<string?>? Paused;

    public async Task StartAsync(
        ScreenCaptureOptions options,
        Func<byte[], CancellationToken, Task> onFrame,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        lock (_gate)
        {
            if (_runTask is { IsCompleted: false })
            {
                throw new ScreenCaptureException(AppLocalization.Translate("Eine Bildschirmfreigabe läuft bereits."));
            }
        }

        if (OperatingSystem.IsLinux() &&
            string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DISPLAY")) &&
            !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY")))
        {
            throw new ScreenCaptureException(
                AppLocalization.Translate("Bildschirmfreigabe unter Wayland wird noch nicht unterstützt. Bitte eine X11-Sitzung verwenden."));
        }

        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux())
        {
            throw new ScreenCaptureException(AppLocalization.Translate("Bildschirmfreigabe wird auf dieser Plattform nicht unterstützt."));
        }

        // A window is followed by its id where FFmpeg can (5.1 and later);
        // an older one gets the rectangle the window covered, as before.
        SharedWindow? window = null;
        if (OperatingSystem.IsLinux() &&
            options.X11WindowId is { } requested &&
            await SupportsX11WindowIdAsync())
        {
            var state = await WindowCaptureService.ProbeX11WindowAsync(requested, checkVisibility: false, cancellationToken);
            if (state.Visibility == X11WindowVisibility.Gone)
            {
                throw new ScreenCaptureException(AppLocalization.Translate("Das gewählte Fenster gibt es nicht mehr."));
            }

            window = new SharedWindow(requested, state.Width, state.Height);
        }

        var process = StartFfmpeg(options, window?.Id);
        var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        lock (_gate)
        {
            _process = process;
            _cts = cts;

            // Off the UI thread: the loop looks at every byte of an MJPEG
            // stream (StartAsync is called from a command, so the awaits in
            // it used to come back to the UI thread for each read).
            _runTask = Task.Run(() => RunAsync(process, options, window, onFrame, cts));
        }
    }

    private static Task<bool>? s_windowIdProbe;

    /// <summary>Whether the installed FFmpeg's x11grab knows <c>-window_id</c> (asked once).</summary>
    private static Task<bool> SupportsX11WindowIdAsync() =>
        s_windowIdProbe ??= Task.Run(async () =>
        {
            try
            {
                if (FfmpegLocator.Find() is not { } ffmpeg)
                {
                    return false;
                }

                var startInfo = new ProcessStartInfo
                {
                    FileName = ffmpeg,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                startInfo.ArgumentList.Add("-hide_banner");
                startInfo.ArgumentList.Add("-h");
                startInfo.ArgumentList.Add("demuxer=x11grab");
                using var process = Process.Start(startInfo);
                if (process is null)
                {
                    return false;
                }

                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
                var errors = process.StandardError.ReadToEndAsync(timeout.Token);
                await process.WaitForExitAsync(timeout.Token);
                return (await output + await errors).Contains("window_id", StringComparison.Ordinal);
            }
            catch (Exception exception)
            {
                ClientLog.Warning(exception, "Could not ask FFmpeg whether it can capture a window by id.");
                return false;
            }
        });

    public async Task StopAsync()
    {
        Process? process;
        CancellationTokenSource? cts;
        Task? run;
        lock (_gate)
        {
            process = _process;
            cts = _cts;
            run = _runTask;
            _process = null;
            _cts = null;
            _runTask = null;
        }

        cts?.Cancel();
        KillQuietly(process);

        try
        {
            if (run is not null)
            {
                await run;
            }
        }
        catch (Exception)
        {
        }

        cts?.Dispose();
        process?.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        await StopAsync();
    }

    /// <param name="capturesWindow">
    /// FFmpeg delivers the window alone: its region must not be cropped out
    /// a second time.
    /// </param>
    internal static string BuildVideoFilter(ScreenCaptureOptions options, bool capturesWindow = false)
    {
        var scale = $"scale={Math.Clamp(options.MaxWidth, 640, 1920)}:-2";
        if (capturesWindow || options.Region is not { } region)
        {
            return scale;
        }

        var x = Math.Max(0, region.X);
        var y = Math.Max(0, region.Y);
        var width = Math.Max(2, region.Width - (x - region.X));
        var height = Math.Max(2, region.Height - (y - region.Y));
        return $"crop={width}:{height}:{x}:{y},{scale}";
    }

    private static Process StartFfmpeg(ScreenCaptureOptions options, uint? windowId)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = FfmpegLocator.Find()
                       ?? throw new ScreenCaptureException(AppLocalization.Translate(FfmpegLocator.MissingText)),
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        startInfo.ArgumentList.Add("-hide_banner");
        startInfo.ArgumentList.Add("-loglevel");
        startInfo.ArgumentList.Add("error");
        if (OperatingSystem.IsWindows())
        {
            startInfo.ArgumentList.Add("-f");
            startInfo.ArgumentList.Add("gdigrab");
            startInfo.ArgumentList.Add("-framerate");
            startInfo.ArgumentList.Add(options.Fps.ToString(CultureInfo.InvariantCulture));
            startInfo.ArgumentList.Add("-i");
            startInfo.ArgumentList.Add("desktop");
        }
        else
        {
            startInfo.ArgumentList.Add("-f");
            startInfo.ArgumentList.Add("x11grab");
            startInfo.ArgumentList.Add("-framerate");
            startInfo.ArgumentList.Add(options.Fps.ToString(CultureInfo.InvariantCulture));
            if (windowId is { } id)
            {
                startInfo.ArgumentList.Add("-window_id");
                startInfo.ArgumentList.Add(id.ToString(CultureInfo.InvariantCulture));
            }

            startInfo.ArgumentList.Add("-i");
            startInfo.ArgumentList.Add(Environment.GetEnvironmentVariable("DISPLAY") ?? ":0");
        }

        startInfo.ArgumentList.Add("-vf");
        startInfo.ArgumentList.Add(BuildVideoFilter(options, capturesWindow: windowId is not null));
        startInfo.ArgumentList.Add("-q:v");
        startInfo.ArgumentList.Add("6");
        startInfo.ArgumentList.Add("-f");
        startInfo.ArgumentList.Add("mjpeg");
        startInfo.ArgumentList.Add("-");

        try
        {
            return Process.Start(startInfo)
                   ?? throw new ScreenCaptureException(AppLocalization.Translate("FFmpeg konnte nicht gestartet werden."));
        }
        catch (Exception exception) when (exception is not ScreenCaptureException)
        {
            throw new ScreenCaptureException(
                AppLocalization.Translate("FFmpeg ist nicht verfügbar. Installiere FFmpeg, um den Bildschirm zu teilen."));
        }
    }

    /// <summary>
    /// Runs the share: reads FFmpeg's frames and hands them to the uploader.
    /// FFmpeg ends a window capture by itself when the window is closed,
    /// hidden (minimized, moved to another desktop), made smaller or pushed
    /// partly past the edge of the screen, and never records more than the
    /// window's size at the start. A shared window is therefore captured
    /// again whenever that works again or its size has changed. Meanwhile
    /// viewers keep its last frame, and <see cref="Paused"/> says why.
    /// </summary>
    private async Task RunAsync(
        Process process,
        ScreenCaptureOptions options,
        SharedWindow? window,
        Func<byte[], CancellationToken, Task> onFrame,
        CancellationTokenSource run)
    {
        string? endReason = null;

        // Frames that arrive while one is being uploaded replace each other,
        // so viewers get the newest one instead of a backlog.
        using var reading = CancellationTokenSource.CreateLinkedTokenSource(run.Token);
        var uploader = new LatestFrameUploader(
            onFrame,
            MaxConsecutiveFailedUploads,
            _ => CancelQuietly(reading),
            reading.Token);
        var frames = new FrameRelay(uploader, reason => Paused?.Invoke(reason));
        var blindRestarts = 0;
        try
        {
            while (true)
            {
                int delivered;
                try
                {
                    delivered = await CaptureAsync(process, window, frames.Offer, reading.Token);
                }
                finally
                {
                    process.Dispose();
                }

                if (reading.IsCancellationRequested || window is null)
                {
                    break;
                }

                blindRestarts = delivered > 0 ? 0 : blindRestarts + 1;
                if (blindRestarts >= MaxBlindRestarts)
                {
                    endReason = AppLocalization.Format(
                        "Bildschirmfreigabe beendet: {0}",
                        AppLocalization.Translate("Das geteilte Fenster ließ sich nicht mehr aufnehmen. Es muss ganz auf dem Bildschirm liegen."));
                    break;
                }

                var next = await WaitForWindowAsync(window, blindRestarts, frames, reading.Token);
                if (next is null)
                {
                    endReason = AppLocalization.Format(
                        "Bildschirmfreigabe beendet: {0}",
                        AppLocalization.Translate("Das geteilte Fenster wurde geschlossen."));
                    break;
                }

                window = next;
                process = StartFfmpeg(options, window.Id);
                if (!TryAdopt(process, run))
                {
                    KillQuietly(process);
                    process.Dispose();
                    break;
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            endReason = AppLocalization.Format("Bildschirmfreigabe beendet: {0}", exception.Message);
        }
        finally
        {
            await uploader.DisposeAsync();
            if (uploader.Failure is { } failure)
            {
                endReason = AppLocalization.Format("Bildschirmfreigabe beendet: {0}", ErrorMessages.For(failure));
            }

            // Raise Ended exactly once; it used to fire twice after an error.
            if (!run.IsCancellationRequested)
            {
                Ended?.Invoke(endReason ?? AppLocalization.Translate("FFmpeg wurde beendet."));
            }
        }
    }

    /// <summary>
    /// Makes <paramref name="process"/> the one <see cref="StopAsync"/> ends,
    /// unless the share was stopped while it started.
    /// </summary>
    private bool TryAdopt(Process process, CancellationTokenSource run)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(_cts, run) || run.IsCancellationRequested)
            {
                return false;
            }

            _process = process;
            return true;
        }
    }

    /// <summary>
    /// Reads one FFmpeg run to its end and returns the number of frames it
    /// delivered. For a window, FFmpeg is ended early when the window's size
    /// changes, so the next run records it whole.
    /// </summary>
    private static async Task<int> CaptureAsync(
        Process process,
        SharedWindow? window,
        Action<byte[]> onFrame,
        CancellationToken cancellationToken)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var errors = Task.Run(() => ReadErrorsAsync(process, window is not null, cancellationToken), CancellationToken.None);
        var watcher = window is null
            ? Task.CompletedTask
            : Task.Run(() => WatchWindowSizeAsync(process, window, stop.Token), CancellationToken.None);
        try
        {
            return await ReadFramesAsync(process.StandardOutput.BaseStream, onFrame, cancellationToken);
        }
        finally
        {
            stop.Cancel();
            KillQuietly(process);
            await watcher;
            await errors;
        }
    }

    private static async Task WatchWindowSizeAsync(Process process, SharedWindow window, CancellationToken cancellationToken)
    {
        // Unknown when xdotool could not tell at the start.
        var expected = (window.Width, window.Height);
        try
        {
            while (true)
            {
                await Task.Delay(WindowSizeCheckInterval, cancellationToken);
                var state = await WindowCaptureService.ProbeX11WindowAsync(window.Id, checkVisibility: false, cancellationToken);
                if (state.Visibility != X11WindowVisibility.Visible)
                {
                    continue;
                }

                if (expected == (0, 0))
                {
                    expected = (state.Width, state.Height);
                }
                else if (expected != (state.Width, state.Height))
                {
                    ClientLog.Information(
                        "The shared window changed size to {Width}x{Height}; capturing it again.",
                        state.Width,
                        state.Height);
                    KillQuietly(process);
                    return;
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>
    /// Waits until the shared window can be captured again and returns it
    /// with its current size, or null once it is closed. Meanwhile the last
    /// frame keeps the share alive.
    /// </summary>
    private static async Task<SharedWindow?> WaitForWindowAsync(
        SharedWindow window,
        int blindRestarts,
        FrameRelay frames,
        CancellationToken cancellationToken)
    {
        // A window that was hidden or made smaller is captured again as soon
        // as it can be; one that FFmpeg could not read although it was on
        // screen is not tried again in a tight loop.
        var retryLater = blindRestarts > 0;
        while (true)
        {
            var state = await WindowCaptureService.ProbeX11WindowAsync(window.Id, checkVisibility: true, cancellationToken);
            switch (state.Visibility)
            {
                case X11WindowVisibility.Gone:
                    ClientLog.Information("The shared window was closed.");
                    return null;
                case X11WindowVisibility.Hidden:
                    // That is why the capture ended: once the window is back,
                    // it is captured at once.
                    frames.Pause(AppLocalization.Translate("Freigabe pausiert: Das Fenster ist ausgeblendet. Zuschauer sehen das letzte Bild."));
                    retryLater = false;
                    await DelayKeepingAliveAsync(WindowCheckInterval, frames, cancellationToken);
                    continue;
            }

            if (retryLater)
            {
                frames.Pause(AppLocalization.Translate("Freigabe pausiert: Das Fenster muss ganz auf dem Bildschirm liegen."));
                await DelayKeepingAliveAsync(RetryDelay(blindRestarts), frames, cancellationToken);
                retryLater = false;
                continue;
            }

            // Unknown when xdotool could not tell: FFmpeg then shows whether
            // the window is there (a capture without frames counts as failed).
            return state.Visibility == X11WindowVisibility.Visible
                ? window with { Width = state.Width, Height = state.Height }
                : window;
        }
    }

    internal static TimeSpan RetryDelay(int blindRestarts) =>
        TimeSpan.FromSeconds(Math.Clamp(blindRestarts, 1, 5));

    private static async Task DelayKeepingAliveAsync(TimeSpan delay, FrameRelay frames, CancellationToken cancellationToken)
    {
        var until = Stopwatch.GetTimestamp() + (long)(delay.TotalSeconds * Stopwatch.Frequency);
        while (true)
        {
            frames.KeepAlive();
            var left = Stopwatch.GetElapsedTime(Stopwatch.GetTimestamp(), until);
            if (left <= TimeSpan.Zero)
            {
                return;
            }

            await Task.Delay(left < WindowCheckInterval ? left : WindowCheckInterval, cancellationToken);
        }
    }

    /// <summary>Splits FFmpeg's MJPEG stream into JPEG images; returns how many it found.</summary>
    internal static async Task<int> ReadFramesAsync(Stream stream, Action<byte[]> onFrame, CancellationToken cancellationToken)
    {
        var buffer = new byte[64 * 1024];
        using var frame = new MemoryStream();
        var inFrame = false;
        var previous = -1;
        var frames = 0;
        while (true)
        {
            var read = await stream.ReadAsync(buffer, cancellationToken);
            if (read == 0)
            {
                return frames;
            }

            for (var index = 0; index < read; index++)
            {
                var value = buffer[index];
                if (!inFrame)
                {
                    if (previous == 0xFF && value == 0xD8)
                    {
                        frame.SetLength(0);
                        frame.WriteByte(0xFF);
                        frame.WriteByte(0xD8);
                        inFrame = true;
                    }
                }
                else
                {
                    frame.WriteByte(value);
                    if (frame.Length > MaxFrameBytes)
                    {
                        // A malformed/restarted ffmpeg stream must not grow
                        // an unbounded buffer in the client process.
                        frame.SetLength(0);
                        inFrame = false;
                        ClientLog.WarningThrottled(
                            "screen-frame-overflow",
                            null,
                            "Screen capture frame exceeded {MaxBytes} bytes; dropping the frame.",
                            MaxFrameBytes);
                    }
                    else if (previous == 0xFF && value == 0xD9)
                    {
                        onFrame(frame.ToArray());
                        frames++;
                        frame.SetLength(0);
                        inFrame = false;
                    }
                }

                previous = value;
            }
        }
    }

    private static void CancelQuietly(CancellationTokenSource source)
    {
        try
        {
            source.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private static void KillQuietly(Process? process)
    {
        try
        {
            if (process is { HasExited: false })
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception)
        {
            // Exited or disposed meanwhile.
        }
    }

    private static async Task ReadErrorsAsync(Process process, bool window, CancellationToken cancellationToken)
    {
        try
        {
            var error = await process.StandardError.ReadToEndAsync(cancellationToken);
            if (string.IsNullOrWhiteSpace(error))
            {
                return;
            }

            // ffmpeg stderr can be long; keep the head, which carries the
            // actual failure reason.
            var head = error.Length > 2000 ? error[..2000] : error;
            if (window)
            {
                // Expected whenever the window is hidden or resized, and
                // repeated while it cannot be read.
                ClientLog.WarningThrottled("screen-window-capture", null, "Window capture ended: {Error}", head);
            }
            else
            {
                ClientLog.Warning("Screen capture reported an error: {Error}", head);
            }
        }
        catch (Exception)
        {
        }
    }

    /// <summary>An X11 window being shared, with the size FFmpeg records.</summary>
    private sealed record SharedWindow(uint Id, int Width, int Height);

    /// <summary>
    /// Passes frames to the uploader, remembers the last one to send again
    /// while the capture pauses, and reports pauses and their end.
    /// </summary>
    internal sealed class FrameRelay(LatestFrameUploader uploader, Action<string?> onPauseChanged, TimeProvider? timeProvider = null)
    {
        private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;
        private byte[]? _last;
        private long _lastSent;
        private string? _pause;

        public void Offer(byte[] frame)
        {
            _last = frame;
            _lastSent = _time.GetTimestamp();
            uploader.Offer(frame);
            if (_pause is not null)
            {
                _pause = null;
                onPauseChanged(null);
            }
        }

        public void Pause(string reason)
        {
            if (_pause != reason)
            {
                _pause = reason;
                ClientLog.Information("Screen share paused: {Reason}", reason);
                onPauseChanged(reason);
            }
        }

        /// <summary>
        /// Sends the last frame again when nothing went out for a while: the
        /// server ends a share that sends nothing for 12 seconds.
        /// </summary>
        public void KeepAlive()
        {
            if (_last is { } frame && _time.GetElapsedTime(_lastSent) >= KeepAliveInterval)
            {
                _lastSent = _time.GetTimestamp();
                uploader.Offer(frame);
            }
        }
    }
}
