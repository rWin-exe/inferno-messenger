using System.Runtime.InteropServices;
using Avalonia.Threading;
using Serilog;
using Inferno.Shared;

namespace Inferno.Client.Services;

/// <summary>
/// Persistent, structured client log.
/// </summary>
/// <remarks>
/// Desktop clients fail in ways that are gone by the time the user describes
/// them: a global push-to-talk hook rejected by the OS, an audio device that
/// disappeared, a TLS pin mismatch after a server certificate change. Debug
/// output does not survive the process, so these events are written to a
/// rolling file under the client config directory (7 days, same shape as the
/// server log) and can be attached to a bug report.
/// <para>
/// A static facade is used deliberately: the call sites are scattered across
/// services, capture callbacks and view models, several of which are not
/// resolved through DI. The logger is assigned once during startup before any
/// component that uses it is constructed.
/// </para>
/// <para>
/// Never log message content, tokens, passwords, E2EE key material or
/// attachment data. Log identifiers and outcomes instead.
/// </para>
/// </remarks>
public static class ClientLog
{
    private const int RetainedFileCountLimit = 7;
    private static readonly TimeSpan ThrottleWindow = TimeSpan.FromSeconds(30);
    private static readonly Lock ThrottleGate = new();
    private static readonly Dictionary<string, DateTime> Throttle = [];

    // Silent until Initialize succeeds, so a failed log setup degrades to the
    // previous behaviour instead of breaking the client.
    private static ILogger _logger = new LoggerConfiguration().CreateLogger();

    public static bool IsInitialized { get; private set; }

    public static string? LogDirectory { get; private set; }

    public static void Initialize(string pathTemplate)
    {
        try
        {
            _logger = new LoggerConfiguration()
                .MinimumLevel.Debug()
                .Enrich.WithProperty("app", "Inferno.Client")
                .WriteTo.File(
                    pathTemplate,
                    rollingInterval: RollingInterval.Day,
                    retainedFileCountLimit: RetainedFileCountLimit,
                    shared: true,
                    outputTemplate:
                    "[{Timestamp:yyyy-MM-dd HH:mm:ss.fff} {Level:u3}] {Message:lj}{NewLine}{Exception}")
                .CreateLogger();

            IsInitialized = true;
            LogDirectory = Path.GetDirectoryName(pathTemplate);

            Information(
                "Inferno client {Version} starting on {OS} ({Architecture})",
                InfernoInfo.Version,
                Environment.OSVersion.VersionString,
                RuntimeInformation.ProcessArchitecture.ToString());
        }
        catch (Exception)
        {
            // Logging must never prevent the client from starting.
            IsInitialized = false;
        }
    }

    public static void Debug(string template, params object?[] values) => _logger.Debug(template, values);

    public static void Information(string template, params object?[] values) => _logger.Information(template, values);

    /// <summary>
    /// Realtime handlers update the UI through <c>Dispatcher.UIThread.Post(async
    /// () => …)</c> and await HTTP calls inside (sender keys, room lists). Such a
    /// lambda is async void: one failed request during a network blip used to
    /// reach the dispatcher and terminate the whole client. Log it and keep
    /// running instead; the next event or reload brings the UI back.
    /// </summary>
    public static void InstallExceptionBackstop()
    {
        Dispatcher.UIThread.UnhandledException += (_, args) =>
        {
            Error(args.Exception, "Unhandled exception on the UI thread; the client keeps running.");
            args.Handled = true;
        };
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            Warning(args.Exception, "Unobserved background task exception.");
            args.SetObserved();
        };
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            // An exception on a thread of its own (audio, capture, a timer)
            // ends the process whatever happens here. It used to end
            // without a word in the log.
            if (args.ExceptionObject is Exception exception)
            {
                Error(exception, "Unhandled exception outside the UI thread; the client is closing.");
            }

            (_logger as IDisposable)?.Dispose();
        };
    }

    public static void Warning(string template, params object?[] values) => _logger.Warning(template, values);

    public static void Warning(Exception exception, string template, params object?[] values) =>
        _logger.Warning(exception, template, values);

    /// <summary>
    /// Logs at most once per <paramref name="key"/> per throttle window.
    /// </summary>
    /// <remarks>
    /// For failure paths inside the 20 ms audio loop: a broken encoder or a
    /// failing seal would otherwise write fifty lines per second and push the
    /// useful history out of the retained files.
    /// </remarks>
    public static void WarningThrottled(string key, Exception? exception, string template, params object?[] values)
    {
        lock (ThrottleGate)
        {
            var now = DateTime.UtcNow;
            if (Throttle.TryGetValue(key, out var lastLogged) && now - lastLogged < ThrottleWindow)
            {
                return;
            }

            Throttle[key] = now;
        }

        if (exception is null)
        {
            _logger.Warning(template, values);
        }
        else
        {
            _logger.Warning(exception, template, values);
        }
    }

    public static void Error(string template, params object?[] values) => _logger.Error(template, values);

    public static void Error(Exception exception, string template, params object?[] values) =>
        _logger.Error(exception, template, values);

    public static void Fatal(Exception exception, string template, params object?[] values) =>
        _logger.Fatal(exception, template, values);

    public static void Shutdown()
    {
        if (!IsInitialized)
        {
            return;
        }

        try
        {
            (_logger as IDisposable)?.Dispose();
        }
        catch (Exception)
        {
        }
        finally
        {
            IsInitialized = false;
        }
    }
}
