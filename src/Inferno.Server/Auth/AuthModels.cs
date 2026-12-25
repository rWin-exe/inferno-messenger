using Inferno.Shared.Contracts;

namespace Inferno.Server.Auth;

public enum PasswordVerificationResult
{
    Failed,
    Success,
    SuccessRehashNeeded
}

public interface IPasswordHasher
{
    string Hash(string password);
    PasswordVerificationResult Verify(string password, string storedHash);
    string DummyHash { get; }

    /// <summary>
    /// <see cref="Hash"/> for request handlers: waits for one of a few
    /// process-wide slots instead of hashing on the request thread. Throws an
    /// <see cref="AuthException"/> (<c>server_busy</c>, 503) when no slot
    /// frees up in time.
    /// </summary>
    Task<string> HashAsync(string password, CancellationToken cancellationToken);

    /// <summary><see cref="Verify"/> for request handlers; see <see cref="HashAsync"/>.</summary>
    Task<PasswordVerificationResult> VerifyAsync(
        string password,
        string storedHash,
        CancellationToken cancellationToken);
}

public sealed class AuthException(string code, string message, int statusCode = StatusCodes.Status400BadRequest)
    : Exception(message)
{
    public string Code { get; } = code;
    public int StatusCode { get; } = statusCode;
}

public static class AuthRules
{
    public const string Issuer = "inferno-server";
    public const string Audience = "inferno-client";

    public static string NormalizeUsername(string? username) =>
        (username ?? string.Empty).Trim().ToLowerInvariant();

    public static string NormalizeInviteCode(string? code) =>
        (code ?? string.Empty)
            .Trim()
            .Replace("-", string.Empty, StringComparison.Ordinal)
            .Replace(" ", string.Empty, StringComparison.Ordinal)
            .ToUpperInvariant();
}
