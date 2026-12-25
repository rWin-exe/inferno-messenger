namespace Inferno.Shared.Contracts;

public sealed record PasskeySummaryDto(
    Guid Id,
    string Nickname,
    DateTimeOffset CreatedAt,
    DateTimeOffset? LastUsedAt);

public sealed record PasskeyCeremonyDto(
    Guid CeremonyId,
    string PollSecret,
    string BrowserPath);

public sealed record PasskeyStatusDto(
    string State,
    string? Message,
    AuthResponse? Auth = null,
    PasskeySummaryDto? Passkey = null);

public sealed record PasskeyLoginBeginRequest(string Username);

/// <summary>
/// Finishes a passkey sign-in: the six-digit code the browser showed after
/// the passkey was verified. Status <c>confirm</c> asks for it.
/// </summary>
public sealed record PasskeyLoginClaimRequest(string PollSecret, string Code);
/// <summary>
/// Starts adding a passkey. A passkey signs in without password and second
/// factor, so the server asks for both again (the code only when two-factor
/// authentication is on).
/// </summary>
public sealed record PasskeyRegisterBeginRequest(
    string? Nickname,
    string? CurrentPassword = null,
    string? TotpCode = null);
