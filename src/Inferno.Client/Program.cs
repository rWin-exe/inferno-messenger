using Avalonia;
using Avalonia.Media;
using Inferno.Client.Localization;
using Inferno.Client.Services;

namespace Inferno.Client;

internal static class Program
{
    /// <summary>Held for the lifetime of the process; see <see cref="ClientInstanceLock"/>.</summary>
    internal static ClientInstanceLock? InstanceLock { get; private set; }

    /// <summary>Why the app cannot start (its profile is not usable); shown in a window of its own.</summary>
    internal static string? StartupProblem { get; private set; }

    public const string ProfileUnusableText =
        "Inferno kann seinen Datenordner nicht benutzen:\n{0}\n\n{1}\n\nPrüfe, ob der Ordner beschreibbar ist und auf dem Datenträger noch Platz frei ist.";

    [STAThread]
    public static int Main(string[] args)
    {
        AppPaths paths;
        try
        {
            paths = new AppPaths();
            InstanceLock = ClientInstanceLock.TryAcquire(paths.ConfigDirectory, out var problem);
            if (problem is not null)
            {
                return ShowProfileProblem(paths.ConfigDirectory, problem, args);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return ShowProfileProblem(AppPaths.ResolveConfigDirectory(), exception, args);
        }

        if (InstanceLock is null)
        {
            // Checked before logging starts: the running instance owns the log
            // file. A clicked invitation starts the app with the link; the
            // running instance opens it.
            ClientInstanceLock.RequestActivation(paths.ConfigDirectory, InviteLinkRouter.LinkIn(args));
            Console.Error.WriteLine("Inferno is already running; bringing the existing window to the front.");
            return 0;
        }

        // Initialized before Avalonia so that startup failures are captured too.
        ClientLog.Initialize(paths.LogFileTemplate);
        UriSchemeRegistration.RegisterForCurrentUser();

        try
        {
            try
            {
                ClientProfile.EnsureCurrentFormat(paths);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                ClientLog.Error(exception, "The profile cannot be prepared.");
                return ShowProfileProblem(paths.ConfigDirectory, exception, args);
            }

            return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        }
        catch (Exception exception)
        {
            ClientLog.Fatal(exception, "Client terminated unexpectedly.");
            throw;
        }
        finally
        {
            ClientLog.Information("Client shutting down.");
            ClientLog.Shutdown();
            InstanceLock.Dispose();
        }
    }

    /// <summary>
    /// A read-only, full or forbidden profile: said in a window of its own,
    /// not by quitting without one. Nothing is logged before the profile
    /// works: the log lives there too.
    /// </summary>
    private static int ShowProfileProblem(string directory, Exception problem, string[] args)
    {
        Console.Error.WriteLine($"Inferno cannot use its profile {directory}: {problem.Message}");
        StartupProblem = AppLocalization.Format(ProfileUnusableText, directory, problem.Message);
        return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .With(new FontManagerOptions
            {
                DefaultFamilyName = "avares://Avalonia.Fonts.Inter/Assets#Inter",
                FontFallbacks =
                [
                    new FontFallback
                    {
                        FontFamily = new FontFamily("avares://Inferno.Client/Assets#Noto Color Emoji")
                    },
                    new FontFallback { FontFamily = new FontFamily("Noto Sans") },
                    new FontFallback { FontFamily = new FontFamily("DejaVu Sans") }
                ]
            })
            .LogToTrace();
}
