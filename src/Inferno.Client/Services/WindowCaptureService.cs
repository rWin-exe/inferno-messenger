using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Inferno.Client.Localization;
using Inferno.Client.Models;

namespace Inferno.Client.Services;

public sealed class WindowCaptureService
{
    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int GetWindowText(IntPtr hWnd, StringBuilder text, int count);

    [DllImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool GetWindowRect(IntPtr hWnd, out NativeRect rect);

    public async Task<IReadOnlyList<ScreenShareSourceOption>> ListSourcesAsync(
        CancellationToken cancellationToken = default)
    {
        var sources = new List<ScreenShareSourceOption>
        {
            new(AppLocalization.Translate("Gesamter Bildschirm"), null, true)
        };

        if (OperatingSystem.IsWindows())
        {
            EnumWindows((hWnd, _) =>
            {
                if (!IsWindowVisible(hWnd) || IsIconic(hWnd))
                {
                    return true;
                }

                var title = new StringBuilder(256);
                if (GetWindowText(hWnd, title, title.Capacity) <= 0 ||
                    !GetWindowRect(hWnd, out var rect))
                {
                    return true;
                }

                var width = rect.Right - rect.Left;
                var height = rect.Bottom - rect.Top;
                if (width < 240 || height < 160 || title.Length > 120)
                {
                    return true;
                }

                sources.Add(new ScreenShareSourceOption(
                    $"{title} · {width}×{height}",
                    new ScreenCaptureRegion(rect.Left, rect.Top, width, height),
                    false));
                return true;
            }, IntPtr.Zero);

            return sources
                .GroupBy(source => source.Label)
                .Select(group => group.First())
                .ToArray();
        }

        if (!OperatingSystem.IsLinux() ||
            string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DISPLAY")))
        {
            return sources;
        }

        try
        {
            var ids = await RunAsync("xdotool", ["search", "--onlyvisible", "--name", ".*"], cancellationToken);
            foreach (var line in ids.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (!uint.TryParse(line, NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id == 0)
                {
                    continue;
                }

                var name = (await RunAsync("xdotool", ["getwindowname", line], cancellationToken)).Trim();
                if (string.IsNullOrWhiteSpace(name) || name.Length > 120)
                {
                    continue;
                }

                var geometry = await RunAsync(
                    "xdotool",
                    ["getwindowgeometry", "--shell", line],
                    cancellationToken);
                var values = ParseShellVariables(geometry);
                if (!values.TryGetValue("X", out var x) ||
                    !values.TryGetValue("Y", out var y) ||
                    !values.TryGetValue("WIDTH", out var width) ||
                    !values.TryGetValue("HEIGHT", out var height) ||
                    width < 240 || height < 160)
                {
                    continue;
                }

                // The window itself, not the rectangle it covers now: a
                // moved window used to leave the share showing whatever
                // took its place.
                sources.Add(new ScreenShareSourceOption(
                    $"{name} · {width}×{height}",
                    new ScreenCaptureRegion(x, y, width, height),
                    false,
                    id));
            }
        }
        catch (Exception exception)
        {
            ClientLog.Warning(exception, "Could not enumerate windows for capture.");
        }

        return sources
            .GroupBy(source => source.Label)
            .Select(group => group.First())
            .ToArray();
    }

    private static readonly TimeSpan ToolTimeout = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Where an X11 window stands now: closed, hidden (minimized, on another
    /// desktop) or on screen, with its size. <see cref="X11WindowVisibility.Unknown"/>
    /// when xdotool could not tell.
    /// </summary>
    public static async Task<X11WindowState> ProbeX11WindowAsync(
        uint windowId,
        bool checkVisibility,
        CancellationToken cancellationToken)
    {
        try
        {
            var id = windowId.ToString(CultureInfo.InvariantCulture);
            var (exitCode, geometry) = await RunForExitCodeAsync(
                "xdotool",
                ["getwindowgeometry", "--shell", id],
                cancellationToken);
            if (exitCode != 0)
            {
                // "BadWindow" once the window is closed.
                return new X11WindowState(X11WindowVisibility.Gone);
            }

            var values = ParseShellVariables(geometry);
            if (!values.TryGetValue("WIDTH", out var width) || !values.TryGetValue("HEIGHT", out var height))
            {
                return new X11WindowState(X11WindowVisibility.Unknown);
            }

            if (!checkVisibility)
            {
                return new X11WindowState(X11WindowVisibility.Visible, width, height);
            }

            var (_, visible) = await RunForExitCodeAsync(
                "xdotool",
                ["search", "--onlyvisible", "--name", ".*"],
                cancellationToken);
            return new X11WindowState(
                ContainsWindowId(visible, windowId) ? X11WindowVisibility.Visible : X11WindowVisibility.Hidden,
                width,
                height);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            ClientLog.WarningThrottled("x11-window-probe", exception, "Could not look up the shared window.");
            return new X11WindowState(X11WindowVisibility.Unknown);
        }
    }

    internal static bool ContainsWindowId(string xdotoolOutput, uint windowId)
    {
        foreach (var line in xdotoolOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (uint.TryParse(line, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id == windowId)
            {
                return true;
            }
        }

        return false;
    }

    internal static Dictionary<string, int> ParseShellVariables(string output)
    {
        var values = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var separator = line.IndexOf('=');
            if (separator <= 0)
            {
                continue;
            }

            var key = line[..separator].Trim();
            if (key is not ("X" or "Y" or "WIDTH" or "HEIGHT"))
            {
                continue;
            }

            if (int.TryParse(line[(separator + 1)..].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value))
            {
                values[key] = value;
            }
        }
        return values;
    }

    private static async Task<string> RunAsync(
        string fileName,
        string[] arguments,
        CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = fileName,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = Process.Start(startInfo)
                            ?? throw new InvalidOperationException("Window enumeration failed.");
        var output = await process.StandardOutput.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(cancellationToken);
        return output;
    }

    private static async Task<(int ExitCode, string Output)> RunForExitCodeAsync(
        string fileName,
        string[] arguments,
        CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = fileName,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = Process.Start(startInfo)
                            ?? throw new InvalidOperationException($"{fileName} could not be started.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(ToolTimeout);
        try
        {
            var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var errors = process.StandardError.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token);
            var text = await output;
            await errors;
            return (process.ExitCode, text);
        }
        catch (OperationCanceledException)
        {
            try
            {
                process.Kill();
            }
            catch (Exception)
            {
            }

            throw;
        }
    }
}

public enum X11WindowVisibility
{
    Unknown,
    Gone,
    Hidden,
    Visible
}

public readonly record struct X11WindowState(X11WindowVisibility Visibility, int Width = 0, int Height = 0);
