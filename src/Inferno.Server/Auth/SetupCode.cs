using System.Security.Cryptography;
using System.Text;

namespace Inferno.Server.Auth;

/// <summary>
/// The code that makes the first account the administrator. A server
/// without accounts writes it to its log and to <see cref="FileName"/> in
/// its data directory: whoever runs the server reads it there, whoever
/// merely reaches the address does not. Without it, anybody who found a
/// freshly installed server before its operator became its administrator.
/// </summary>
/// <remarks>
/// The file is there for a log level that hides warnings and for logs
/// nobody kept; it is private to the server's account and removed as soon
/// as the first account exists.
/// </remarks>
public sealed class SetupCode(string dataDirectory, ILogger<SetupCode> logger)
{
    public const string FileName = "setup-code.txt";

    private readonly Lock _gate = new();
    private string? _code;

    public string FilePath => Path.Combine(dataDirectory, FileName);

    /// <summary>The current code; a new one is made and written to the log if there is none.</summary>
    public string EnsureLogged()
    {
        lock (_gate)
        {
            if (_code is null)
            {
                _code = SecureTokens.CreateInviteCode(16);
                logger.LogWarning(
                    "No account yet. Setup code for the first account, which becomes the administrator: {SetupCode} (also in {SetupCodeFile})",
                    _code,
                    FilePath);
                try
                {
                    FileSystemSecurity.WritePrivateFile(FilePath, Encoding.UTF8.GetBytes(_code + Environment.NewLine));
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    logger.LogWarning(exception, "The setup code could not be written to {SetupCodeFile}; it is only in this log.", FilePath);
                }
            }

            return _code;
        }
    }

    /// <summary>Whether <paramref name="candidate"/> is the current code (compared in constant time).</summary>
    public bool Matches(string? candidate)
    {
        string? code;
        lock (_gate)
        {
            code = _code;
        }

        if (code is null || string.IsNullOrWhiteSpace(candidate))
        {
            return false;
        }

        return CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(AuthRules.NormalizeInviteCode(code)),
            Encoding.UTF8.GetBytes(AuthRules.NormalizeInviteCode(candidate)));
    }

    /// <summary>The first account exists: the code is spent.</summary>
    public void Consume()
    {
        lock (_gate)
        {
            _code = null;
            try
            {
                File.Delete(FilePath);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(exception, "The spent setup code could not be removed from {SetupCodeFile}.", FilePath);
            }
        }
    }
}
