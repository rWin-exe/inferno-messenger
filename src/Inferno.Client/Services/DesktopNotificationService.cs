using System.Diagnostics;
using System.Text;
using Inferno.Client.Localization;

namespace Inferno.Client.Services;

/// <summary>
/// Best-effort operating-system notifications. Linux uses notify-send, Windows
/// uses a short-lived PowerShell NotifyIcon process, macOS uses terminal-notifier
/// when available (for click actions) and falls back to osascript.
/// Notifications are intentionally fire-and-forget and never affect messaging.
/// </summary>
public sealed class DesktopNotificationService
{
    private const int MaxTitleLength = 96;
    private const int MaxBodyLength = 420;
    private readonly string? _notifySendPath;
    private readonly string? _powershellPath;
    private readonly string? _osascriptPath;
    private readonly string? _terminalNotifierPath;
    private readonly string? _iconPath;
    private readonly string? _soundPlayerPath;
    private readonly string? _afplayPath;

    public DesktopNotificationService()
    {
        _notifySendPath = OperatingSystem.IsLinux() ? FindExecutable("notify-send") : null;
        _powershellPath = OperatingSystem.IsWindows()
            ? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.System),
                "WindowsPowerShell",
                "v1.0",
                "powershell.exe")
            : null;
        if (_powershellPath is not null && !File.Exists(_powershellPath))
        {
            _powershellPath = null;
        }

        _osascriptPath = OperatingSystem.IsMacOS() ? FindExecutable("osascript") : null;
        _terminalNotifierPath = OperatingSystem.IsMacOS() ? FindExecutable("terminal-notifier") : null;
        _soundPlayerPath = FindExecutable("paplay") ?? FindExecutable("pw-play") ??
                           FindExecutable("aplay") ?? FindExecutable("ffplay");
        _afplayPath = OperatingSystem.IsMacOS() ? FindExecutable("afplay") : null;

        var iconCandidate = Path.Combine(AppContext.BaseDirectory, "Assets", "inferno.png");
        _iconPath = File.Exists(iconCandidate) ? iconCandidate : null;

        IsSupported = _notifySendPath is not null || _powershellPath is not null ||
                      _osascriptPath is not null || _terminalNotifierPath is not null;
        SupportText = IsSupported
            ? AppLocalization.Translate("Systembenachrichtigungen sind auf diesem Gerät verfügbar.")
            : AppLocalization.Translate("Systembenachrichtigungen werden auf diesem System nicht unterstützt.");
    }

    public bool IsSupported { get; }
    public string SupportText { get; }

    /// <summary>
    /// Raised when the desktop environment reports that the user activated a
    /// notification. The target string is the opaque tag passed to <see cref="ShowAsync"/>.
    /// </summary>
    public event Action<string>? ActionActivated;

    /// <summary>
    /// Plays the softer foreground chime used for incoming messages while the
    /// window is active. Best effort: a missing audio player must never affect
    /// message delivery.
    /// </summary>
    public Task PlayMessageSoundAsync() => PlaySoundAsync(soft: true);

    public async Task<bool> ShowAsync(
        string title,
        string body,
        string? actionTarget = null,
        NotificationReplyContext? replyContext = null)
    {
        if (!IsSupported)
        {
            return false;
        }

        title = Normalize(title, MaxTitleLength);
        body = Normalize(body, MaxBodyLength);
        if (title.Length == 0 || body.Length == 0)
        {
            return false;
        }

        _ = PlayNotificationSoundAsync();

        try
        {
            if (_notifySendPath is not null)
            {
                if (actionTarget is not null)
                {
                    return await ShowLinuxActionAsync(title, body, actionTarget);
                }

                return await ShowLinuxAsync(title, body);
            }
            if (_powershellPath is not null)
            {
                return await ShowWindowsAsync(title, body, actionTarget);
            }

            if (_terminalNotifierPath is not null)
            {
                if (actionTarget is not null)
                {
                    return await ShowMacOsActionAsync(title, body, actionTarget);
                }

                return await ShowMacOsAsync(title, body);
            }
            if (_osascriptPath is not null)
            {
                return await ShowMacOsAsync(title, body);
            }
        }
        catch (Exception exception)
        {
            ClientLog.Warning(exception, "Showing a desktop notification failed.");
        }

        return false;
    }

    public Task PlayNotificationSoundAsync() => PlaySoundAsync(soft: false);

    private async Task PlaySoundAsync(bool soft)
    {
        try
        {
            if (OperatingSystem.IsWindows() && _powershellPath is not null)
            {
                var startInfo = new ProcessStartInfo(_powershellPath)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                startInfo.ArgumentList.Add("-NoProfile");
                startInfo.ArgumentList.Add("-NonInteractive");
                startInfo.ArgumentList.Add("-Command");
                startInfo.ArgumentList.Add(soft
                    ? "[console]::beep(660,90); [console]::beep(880,120)"
                    : "[console]::beep(880,110); [console]::beep(1175,160)");
                using var process = Process.Start(startInfo);
                if (process is not null)
                {
                    await process.WaitForExitAsync(new CancellationTokenSource(TimeSpan.FromSeconds(3)).Token);
                }

                return;
            }

            var player = OperatingSystem.IsMacOS() ? _afplayPath : _soundPlayerPath;
            if (player is null)
            {
                return;
            }

            var path = Path.Combine(Path.GetTempPath(), $"inferno-notify-{Guid.NewGuid():N}.wav");
            try
            {
                await File.WriteAllBytesAsync(path, CreateChimeWav(soft));
                var startInfo = new ProcessStartInfo(player)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                if (Path.GetFileName(player).StartsWith("ffplay", StringComparison.OrdinalIgnoreCase))
                {
                    startInfo.ArgumentList.Add("-nodisp");
                    startInfo.ArgumentList.Add("-autoexit");
                    startInfo.ArgumentList.Add("-loglevel");
                    startInfo.ArgumentList.Add("quiet");
                }
                startInfo.ArgumentList.Add(path);
                using var process = Process.Start(startInfo);
                if (process is not null)
                {
                    await process.WaitForExitAsync(new CancellationTokenSource(TimeSpan.FromSeconds(4)).Token);
                }
            }
            finally
            {
                try { File.Delete(path); } catch { }
            }
        }
        catch (Exception exception)
        {
            ClientLog.Warning(exception, "Could not play the notification sound.");
        }
    }

    private static byte[] CreateChimeWav(bool soft)
    {
        const int sampleRate = 44_100;
        var duration = soft ? 0.24 : 0.34;
        var count = (int)(sampleRate * duration);
        var data = new byte[count * 2];
        for (var i = 0; i < count; i++)
        {
            var t = (double)i / sampleRate;
            var split = soft ? 0.09 : 0.13;
            var frequency = t < split ? (soft ? 659.25 : 880.0) : (soft ? 880.0 : 1174.66);
            var local = t < split ? t / split : (t - split) / (duration - split);
            var envelope = Math.Sin(Math.PI * Math.Clamp(local, 0, 1));
            var gain = soft ? 0.07 : 0.22;
            var sample = (short)(Math.Sin(2 * Math.PI * frequency * t) * envelope * short.MaxValue * gain);
            data[i * 2] = (byte)(sample & 0xff);
            data[i * 2 + 1] = (byte)((sample >> 8) & 0xff);
        }

        using var stream = new MemoryStream(44 + data.Length);
        using var writer = new BinaryWriter(stream);
        writer.Write("RIFF"u8.ToArray());
        writer.Write(36 + data.Length);
        writer.Write("WAVE"u8.ToArray());
        writer.Write("fmt "u8.ToArray());
        writer.Write(16);
        writer.Write((short)1);
        writer.Write((short)1);
        writer.Write(sampleRate);
        writer.Write(sampleRate * 2);
        writer.Write((short)2);
        writer.Write((short)16);
        writer.Write("data"u8.ToArray());
        writer.Write(data.Length);
        writer.Write(data);
        writer.Flush();
        return stream.ToArray();
    }

    private async Task<bool> ShowLinuxAsync(string title, string body) =>
        await RunWithTimeoutAsync(LinuxNotification(_notifySendPath!, _iconPath, title, body, actionLabel: null), TimeSpan.FromSeconds(5));

    private async Task<bool> ShowLinuxActionAsync(string title, string body, string actionTarget)
    {
        var startInfo = LinuxNotification(_notifySendPath!, _iconPath, title, body, AppLocalization.Translate("Öffnen"));

        Process? process = null;
        try
        {
            process = Process.Start(startInfo);
            if (process is null)
            {
                return false;
            }

            // notify-send may not support actions on very old libnotify builds.
            // Give it a moment to fail, then fall back to a plain notification.
            await Task.Delay(350);
            if (process.HasExited && process.ExitCode != 0)
            {
                process.Dispose();
                return await ShowLinuxAsync(title, body);
            }

            _ = WatchLinuxActionAsync(process, actionTarget);
            return true;
        }
        catch (Exception exception)
        {
            process?.Dispose();
            ClientLog.Warning(exception, "Linux notification with click action failed; falling back to a plain notification.");
            return await ShowLinuxAsync(title, body);
        }
    }

    private async Task WatchLinuxActionAsync(Process process, string actionTarget)
    {
        using (process)
        using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60)))
        {
            try
            {
                var output = await process.StandardOutput.ReadToEndAsync(cts.Token);
                await process.WaitForExitAsync(cts.Token);
                if (process.ExitCode == 0 &&
                    string.Equals(output.Trim(), "default", StringComparison.OrdinalIgnoreCase))
                {
                    ActionActivated?.Invoke(actionTarget);
                }
            }
            catch (OperationCanceledException)
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (Exception)
                {
                }
            }
            catch (Exception exception)
            {
                ClientLog.Warning(exception, "The Linux notification action watcher failed; click-to-open is unavailable.");
            }
        }
    }

    private async Task<bool> ShowWindowsAsync(string title, string body, string? actionTarget)
    {
        if (actionTarget is null)
        {
            return await ShowWindowsPlainAsync(title, body);
        }

        var signalPath = Path.Combine(
            Path.GetTempPath(),
            $"inferno-notify-click-{Guid.NewGuid():N}");
        var startInfo = WindowsBalloon(_powershellPath!, title, body, signalPath);

        Process? process = null;
        try
        {
            process = Process.Start(startInfo);
            if (process is null)
            {
                return false;
            }

            await Task.Delay(350);
            if (process.HasExited && process.ExitCode != 0)
            {
                process.Dispose();
                return await ShowWindowsPlainAsync(title, body);
            }

            _ = WatchWindowsActionAsync(process, signalPath, actionTarget);
            return true;
        }
        catch (Exception exception)
        {
            process?.Dispose();
            ClientLog.Warning(exception, "Windows notification with click action failed; falling back to a plain notification.");
            return await ShowWindowsPlainAsync(title, body);
        }
    }

    private async Task<bool> ShowWindowsPlainAsync(string title, string body) =>
        await RunWithTimeoutAsync(WindowsBalloon(_powershellPath!, title, body, signalPath: null), TimeSpan.FromSeconds(8));

    private async Task WatchWindowsActionAsync(Process process, string signalPath, string actionTarget)
    {
        using (process)
        using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(12)))
        {
            try
            {
                while (!cts.IsCancellationRequested)
                {
                    if (File.Exists(signalPath))
                    {
                        ActionActivated?.Invoke(actionTarget);
                        break;
                    }
                    await Task.Delay(150, cts.Token);
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception exception)
            {
                ClientLog.Warning(exception, "The Windows notification action watcher failed; click-to-open is unavailable.");
            }
            finally
            {
                try
                {
                    File.Delete(signalPath);
                }
                catch
                {
                }
            }
        }
    }

    private async Task<bool> ShowMacOsActionAsync(string title, string body, string actionTarget)
    {
        var signalPath = Path.Combine(
            Path.GetTempPath(),
            $"inferno-notify-click-{Guid.NewGuid():N}");
        var startInfo = MacOsTerminalNotifier(_terminalNotifierPath!, title, body, signalPath);

        Process? process = null;
        try
        {
            process = Process.Start(startInfo);
            if (process is null)
            {
                return false;
            }

            _ = WatchSignalActionAsync(process, signalPath, actionTarget);
            return true;
        }
        catch (Exception exception)
        {
            process?.Dispose();
            ClientLog.Warning(exception, "macOS notification with click action failed; falling back to a plain notification.");
            return await ShowMacOsAsync(title, body);
        }
    }

    private async Task WatchSignalActionAsync(Process process, string signalPath, string actionTarget)
    {
        using (process)
        using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(12)))
        {
            try
            {
                while (!cts.IsCancellationRequested)
                {
                    if (File.Exists(signalPath))
                    {
                        ActionActivated?.Invoke(actionTarget);
                        break;
                    }
                    await Task.Delay(150, cts.Token);
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception exception)
            {
                ClientLog.Warning(exception, "The macOS notification action watcher failed; click-to-open is unavailable.");
            }
            finally
            {
                try
                {
                    File.Delete(signalPath);
                }
                catch
                {
                }
            }
        }
    }

    private async Task<bool> ShowMacOsAsync(string title, string body) =>
        await RunWithTimeoutAsync(MacOsScript(_osascriptPath!, title, body), TimeSpan.FromSeconds(5));

    // The commands are built here, apart from running them, so that tests
    // can check what a message turns into. The rule for all of them: the
    // text of a message (which another member wrote) only ever travels as a
    // whole argument or in an environment variable, never inside a script
    // or a command line that a shell or an interpreter reads.

    /// <summary>notify-send, plain or with a click action that waits (<paramref name="actionLabel"/>).</summary>
    internal static ProcessStartInfo LinuxNotification(string notifySendPath, string? iconPath, string title, string body, string? actionLabel)
    {
        var startInfo = Hidden(notifySendPath);
        startInfo.ArgumentList.Add("--app-name=Inferno");
        startInfo.ArgumentList.Add("--urgency=normal");
        if (actionLabel is null)
        {
            startInfo.ArgumentList.Add("--category=im.received");
            startInfo.ArgumentList.Add("--expire-time=5000");
        }
        else
        {
            startInfo.ArgumentList.Add("--expire-time=8000");
            startInfo.ArgumentList.Add($"--action=default={actionLabel}");
            startInfo.ArgumentList.Add("--wait");
        }

        if (iconPath is not null)
        {
            startInfo.ArgumentList.Add($"--icon={iconPath}");
        }

        AddLinuxText(startInfo, title, body);
        return startInfo;
    }

    /// <summary>
    /// A balloon tip from PowerShell; with <paramref name="signalPath"/> a
    /// click writes that file. The script is fixed; title, text and path
    /// come in through the environment.
    /// </summary>
    internal static ProcessStartInfo WindowsBalloon(string powershellPath, string title, string body, string? signalPath)
    {
        const string plainScript = """
            Add-Type -AssemblyName System.Windows.Forms
            Add-Type -AssemblyName System.Drawing
            $notify = New-Object System.Windows.Forms.NotifyIcon
            $notify.Icon = [System.Drawing.SystemIcons]::Information
            $notify.BalloonTipTitle = $env:INFERNO_NOTIFY_TITLE
            $notify.BalloonTipText = $env:INFERNO_NOTIFY_BODY
            $notify.Visible = $true
            $notify.ShowBalloonTip(5000)
            Start-Sleep -Seconds 6
            $notify.Dispose()
            """;
        const string clickScript = """
            Add-Type -AssemblyName System.Windows.Forms
            Add-Type -AssemblyName System.Drawing
            $notify = New-Object System.Windows.Forms.NotifyIcon
            $notify.Icon = [System.Drawing.SystemIcons]::Information
            $notify.BalloonTipTitle = $env:INFERNO_NOTIFY_TITLE
            $notify.BalloonTipText = $env:INFERNO_NOTIFY_BODY
            $notify.Visible = $true
            $notify.add_BalloonTipClicked({
                [System.IO.File]::WriteAllText($env:INFERNO_NOTIFY_SIGNAL, 'click')
                $notify.Dispose()
            })
            $notify.ShowBalloonTip(5000)
            for ($i = 0; $i -lt 50; $i++) {
                [System.Windows.Forms.Application]::DoEvents()
                Start-Sleep -Milliseconds 200
            }
            $notify.Dispose()
            """;
        var startInfo = Hidden(powershellPath);
        startInfo.ArgumentList.Add("-NoProfile");
        startInfo.ArgumentList.Add("-NonInteractive");
        startInfo.ArgumentList.Add("-WindowStyle");
        startInfo.ArgumentList.Add("Hidden");
        startInfo.ArgumentList.Add("-Command");
        startInfo.ArgumentList.Add(signalPath is null ? plainScript : clickScript);
        startInfo.Environment["INFERNO_NOTIFY_TITLE"] = title;
        startInfo.Environment["INFERNO_NOTIFY_BODY"] = body;
        if (signalPath is not null)
        {
            startInfo.Environment["INFERNO_NOTIFY_SIGNAL"] = signalPath;
        }

        return startInfo;
    }

    /// <summary>
    /// terminal-notifier with a click action. Its <c>-execute</c> line goes
    /// through a shell, so only the path this app made goes there, quoted.
    /// </summary>
    internal static ProcessStartInfo MacOsTerminalNotifier(string terminalNotifierPath, string title, string body, string signalPath)
    {
        var startInfo = Hidden(terminalNotifierPath);
        startInfo.ArgumentList.Add("-title");
        startInfo.ArgumentList.Add(title);
        startInfo.ArgumentList.Add("-message");
        startInfo.ArgumentList.Add(body);
        startInfo.ArgumentList.Add("-group");
        startInfo.ArgumentList.Add("inferno");
        startInfo.ArgumentList.Add("-execute");
        startInfo.ArgumentList.Add($"/usr/bin/touch {ShellQuote(signalPath)}");
        return startInfo;
    }

    /// <summary>osascript with a fixed script; title and text come in through the environment.</summary>
    internal static ProcessStartInfo MacOsScript(string osascriptPath, string title, string body)
    {
        const string script =
            "display notification (system attribute \"INFERNO_NOTIFY_BODY\") " +
            "with title (system attribute \"INFERNO_NOTIFY_TITLE\")";
        var startInfo = Hidden(osascriptPath);
        startInfo.ArgumentList.Add("-e");
        startInfo.ArgumentList.Add(script);
        startInfo.Environment["INFERNO_NOTIFY_TITLE"] = title;
        startInfo.Environment["INFERNO_NOTIFY_BODY"] = body;
        return startInfo;
    }

    private static ProcessStartInfo Hidden(string path) => new(path)
    {
        UseShellExecute = false,
        CreateNoWindow = true,
        RedirectStandardOutput = true,
        RedirectStandardError = true
    };

    /// <summary>One word for a POSIX shell: in single quotes, a single quote as '\''.</summary>
    internal static string ShellQuote(string value) => "'" + value.Replace("'", "'\\''", StringComparison.Ordinal) + "'";

    private static async Task<bool> RunWithTimeoutAsync(ProcessStartInfo startInfo, TimeSpan timeout)
    {
        using var process = Process.Start(startInfo);
        if (process is null)
        {
            return false;
        }

        using var cts = new CancellationTokenSource(timeout);
        try
        {
            await process.WaitForExitAsync(cts.Token);
            return process.ExitCode == 0;
        }
        catch (OperationCanceledException)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (Exception)
            {
            }
            return false;
        }
    }

    private static string? FindExecutable(string name)
    {
        var path = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var directory in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.Combine(directory.Trim(), name);
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        return null;
    }

    /// <summary>
    /// Title and body are other people's text. GLib parses options anywhere on
    /// the command line, so a message such as "-1" made notify-send fail and
    /// "--urgency=critical" changed the notification; "--" ends option parsing.
    /// Most notification servers render body markup, so escape it as well
    /// (no clickable links or images from a chat message).
    /// </summary>
    private static void AddLinuxText(ProcessStartInfo startInfo, string title, string body)
    {
        startInfo.ArgumentList.Add("--");
        startInfo.ArgumentList.Add(title);
        startInfo.ArgumentList.Add(EscapeMarkup(body));
    }

    internal static string EscapeMarkup(string value) => value
        .Replace("&", "&amp;", StringComparison.Ordinal)
        .Replace("<", "&lt;", StringComparison.Ordinal)
        .Replace(">", "&gt;", StringComparison.Ordinal);

    /// <summary>
    /// One line of at most <paramref name="maxLength"/> characters: control
    /// characters and runs of white space become one space. A text that was
    /// cut ends in "…".
    /// </summary>
    internal static string Normalize(string value, int maxLength)
    {
        var builder = new StringBuilder(Math.Min(value.Length, maxLength + 1));
        var previousWhitespace = false;
        var cut = false;
        foreach (var character in value)
        {
            if (char.IsControl(character) || char.IsWhiteSpace(character))
            {
                if (!previousWhitespace && builder.Length > 0)
                {
                    builder.Append(' ');
                }

                previousWhitespace = true;
                continue;
            }

            if (builder.Length >= maxLength)
            {
                // There is more to show than fits.
                cut = true;
                break;
            }

            builder.Append(character);
            previousWhitespace = false;
        }

        var normalized = builder.ToString().Trim();
        if (cut || normalized.Length > maxLength)
        {
            normalized = normalized[..Math.Min(normalized.Length, maxLength - 1)].TrimEnd() + "…";
        }

        return normalized;
    }
}
