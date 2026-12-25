using Inferno.Shared;

namespace Inferno.Server.Configuration;

/// <summary>
/// <c>--help</c> and <c>--version</c>: answered before anything is read or
/// locked, so that they also work beside a running server.
/// </summary>
public static class ServerCommandLine
{
    /// <summary>
    /// Handles the argument if it is one of the two; returns the exit code,
    /// or null when the server should start.
    /// </summary>
    public static int? TryHandle(IReadOnlyList<string> arguments, TextWriter output)
    {
        if (arguments.Any(argument => Is(argument, "--version")))
        {
            output.WriteLine($"Inferno.Server {InfernoInfo.Version}");
            return 0;
        }

        if (arguments.Any(argument => Is(argument, "--help") || Is(argument, "-h") || Is(argument, "-?")))
        {
            output.WriteLine(Usage);
            return 0;
        }

        return null;
    }

    private static bool Is(string argument, string option) =>
        string.Equals(argument, option, StringComparison.OrdinalIgnoreCase);

    public const string Usage =
        """
        Inferno.Server - self-hosted chat and voice server

        Usage:
          Inferno.Server [--Inferno:<Setting>=<value> ...]
              Starts the server. Settings come from appsettings.json,
              appsettings.<Environment>.json, environment variables
              (Inferno__Section__Key) and the command line, in that order.

          Inferno.Server --healthcheck
              Asks the running server whether it is ready; exit code 0 or 1.

          Inferno.Server --reset-password <username> [--reset-2fa]
              Sets a temporary password for the account, ends its sessions
              and removes its passkeys. The server must be stopped.

          Inferno.Server --export-attachment-keys <file>
          Inferno.Server --import-attachment-keys <file>
              Writes or restores a passphrase-protected copy of the
              attachment keys. The server must be stopped.

          Inferno.Server --version
          Inferno.Server --help

        Documentation: docs/DEPLOYMENT.md and docs/CONFIGURATION.md
        """;
}
