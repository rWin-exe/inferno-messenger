using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Inferno.Shared.Contracts;

namespace Inferno.Server.Auth;

public enum PasskeyCeremonyType
{
    Register,
    Login
}

public enum PasskeyCeremonyState
{
    Pending,
    /// <summary>A completion request is being verified; others are refused.</summary>
    Verifying,

    /// <summary>
    /// Sign-in only: the passkey was verified in the browser, which shows a
    /// one-time code. The session goes to whoever types that code into the
    /// app (<see cref="PasskeyCeremony.TryClaim"/>).
    /// </summary>
    AwaitingCode,
    Completed,
    Failed
}

/// <summary>Outcome of <see cref="PasskeyCeremony.TryClaim"/>.</summary>
public enum PasskeyClaimResult
{
    /// <summary>The ceremony is not waiting for a code (any more).</summary>
    NotAwaiting,
    WrongCode,

    /// <summary>Too many wrong codes; the ceremony has failed.</summary>
    Exhausted,

    /// <summary>The code matched; the caller issues the session and completes the ceremony.</summary>
    Claimed
}

/// <summary>
/// One registration or sign-in ceremony. Its result is written once and then
/// published by the state change, so a status poll that sees
/// <see cref="PasskeyCeremonyState.Completed"/> also sees the session or
/// passkey that belongs to it.
/// </summary>
public sealed class PasskeyCeremony
{
    private int _state = (int)PasskeyCeremonyState.Pending;
    private byte[]? _handoffCodeHash;
    private int _handoffFailures;

    public Guid Id { get; init; }
    public PasskeyCeremonyType Type { get; init; }
    public Guid UserId { get; init; }
    public required string Username { get; init; }
    public required string OptionsJson { get; init; }
    public required byte[] PollSecretHash { get; init; }
    public string? Nickname { get; init; }
    public DateTimeOffset ExpiresAt { get; init; }

    /// <summary>
    /// Registration only: the state of the account's credentials when the
    /// ceremony was authorized with password (and second factor).
    /// </summary>
    public byte[]? CredentialStamp { get; init; }

    /// <summary>
    /// Registration only: the session that began it. The passkey is stored
    /// only while that session is active (a sign-in the owner removed must
    /// not finish what it started), and its notice is not shown there.
    /// </summary>
    public Guid? SessionId { get; init; }

    public PasskeyCeremonyState State => (PasskeyCeremonyState)Volatile.Read(ref _state);
    public bool IsFinished => State is PasskeyCeremonyState.Completed or PasskeyCeremonyState.Failed;
    public string? Message { get; private set; }
    public AuthResponse? Auth { get; private set; }
    public PasskeySummaryDto? Passkey { get; private set; }

    /// <summary>The passkey that signed the assertion (sign-in only); the session is handed out only while it exists.</summary>
    public Guid? VerifiedPasskeyId { get; private set; }

    /// <summary>
    /// Sign-in only: the account's credentials when the passkey was
    /// verified. The session is handed out only while they are unchanged.
    /// </summary>
    public byte[]? VerifiedCredentialStamp { get; private set; }

    /// <summary>
    /// Claims the ceremony for one completion attempt. Only the first caller
    /// wins, so one ceremony can never yield two sessions or two passkeys.
    /// </summary>
    public bool TryBeginVerification() =>
        Interlocked.CompareExchange(
            ref _state,
            (int)PasskeyCeremonyState.Verifying,
            (int)PasskeyCeremonyState.Pending) == (int)PasskeyCeremonyState.Pending;

    /// <summary>
    /// The browser showed the user a one-time code; only the app that types it
    /// receives the session. Without this, the status poll handed the session
    /// to whoever had started the ceremony – also to someone who had sent the
    /// victim the ceremony link ("please confirm your passkey").
    /// </summary>
    public void AwaitHandoff(byte[] codeHash, string message, Guid passkeyId, byte[] credentialStamp)
    {
        _handoffCodeHash = codeHash;
        VerifiedPasskeyId = passkeyId;
        VerifiedCredentialStamp = credentialStamp;
        Message = message;
        Volatile.Write(ref _state, (int)PasskeyCeremonyState.AwaitingCode);
    }

    /// <summary>
    /// Checks a code typed into the app. One check at a time; after
    /// <paramref name="maxFailures"/> wrong codes the ceremony fails for good.
    /// </summary>
    public PasskeyClaimResult TryClaim(string? code, int maxFailures)
    {
        if (Interlocked.CompareExchange(
                ref _state,
                (int)PasskeyCeremonyState.Verifying,
                (int)PasskeyCeremonyState.AwaitingCode) != (int)PasskeyCeremonyState.AwaitingCode)
        {
            return PasskeyClaimResult.NotAwaiting;
        }

        var normalized = PasskeyCeremonyStore.NormalizeHandoffCode(code);
        if (normalized is not null &&
            _handoffCodeHash is { } expected &&
            CryptographicOperations.FixedTimeEquals(PasskeyCeremonyStore.HashHandoffCode(normalized), expected))
        {
            return PasskeyClaimResult.Claimed;
        }

        if (++_handoffFailures >= maxFailures)
        {
            Fail("Zu viele falsche Codes. Starte die Passkey-Anmeldung erneut.");
            return PasskeyClaimResult.Exhausted;
        }

        Volatile.Write(ref _state, (int)PasskeyCeremonyState.AwaitingCode);
        return PasskeyClaimResult.WrongCode;
    }

    public void Complete(string message, AuthResponse? auth = null, PasskeySummaryDto? passkey = null)
    {
        Message = message;
        Auth = auth;
        Passkey = passkey;
        Volatile.Write(ref _state, (int)PasskeyCeremonyState.Completed);
    }

    public void Fail(string message)
    {
        Message = message;
        Volatile.Write(ref _state, (int)PasskeyCeremonyState.Failed);
    }
}

public sealed class PasskeyCeremonyStore(TimeProvider timeProvider)
{
    /// <summary>
    /// Upper bound for ceremonies in flight. Sign-in ceremonies can be started
    /// anonymously; the auth rate limit is per address, this bound is global.
    /// </summary>
    internal const int MaxPendingCeremonies = 10_000;

    /// <summary>Unfinished ceremonies of one kind that an account can have at a time.</summary>
    internal const int MaxPendingPerAccount = 5;

    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);
    private readonly ConcurrentDictionary<Guid, PasskeyCeremony> _ceremonies = new();

    public int Count => _ceremonies.Count;

    /// <summary>Wrong codes before a sign-in ceremony fails.</summary>
    internal const int MaxHandoffFailures = 5;

    /// <summary>Six digits, typed by the user from the browser into the app.</summary>
    public static string CreateHandoffCode() =>
        RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6", System.Globalization.CultureInfo.InvariantCulture);

    public static byte[] HashHandoffCode(string normalizedCode) =>
        SHA256.HashData(Encoding.UTF8.GetBytes(normalizedCode));

    /// <summary>Digits only, so "123 456" and "123-456" are accepted.</summary>
    public static string? NormalizeHandoffCode(string? code)
    {
        if (string.IsNullOrWhiteSpace(code) || code.Length > 32)
        {
            return null;
        }

        var digits = new string(code.Where(char.IsAsciiDigit).ToArray());
        return digits.Length == 6 ? digits : null;
    }

    /// <summary>Forgets a ceremony whose result was handed out or that failed for good.</summary>
    public void Remove(Guid id) => _ceremonies.TryRemove(id, out _);

    public (PasskeyCeremony Ceremony, string PollSecret) Create(
        PasskeyCeremonyType type,
        Guid userId,
        string username,
        string optionsJson,
        string? nickname = null,
        byte[]? credentialStamp = null,
        Guid? sessionId = null)
    {
        PruneExpired();
        if (_ceremonies.Count >= MaxPendingCeremonies)
        {
            throw new AuthException(
                "rate_limited",
                "Too many passkey requests are in progress. Try again in a few minutes.",
                StatusCodes.Status429TooManyRequests);
        }

        // Sign-in ceremonies are started anonymously for any account that
        // has a passkey. Without a bound per account, one such name and a
        // few hundred addresses filled the global limit above and locked
        // every passkey user of the server out. The oldest ones give way.
        var ofAccount = _ceremonies.Values
            .Where(item => item.UserId == userId && item.Type == type && !item.IsFinished)
            .OrderBy(item => item.ExpiresAt)
            .ToArray();
        for (var index = 0; index <= ofAccount.Length - MaxPendingPerAccount; index++)
        {
            _ceremonies.TryRemove(ofAccount[index].Id, out _);
        }

        var pollSecret = System.Buffers.Text.Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
        var ceremony = new PasskeyCeremony
        {
            Id = Guid.NewGuid(),
            Type = type,
            UserId = userId,
            Username = username,
            OptionsJson = optionsJson,
            PollSecretHash = SHA256.HashData(Encoding.UTF8.GetBytes(pollSecret)),
            Nickname = nickname,
            CredentialStamp = credentialStamp,
            SessionId = sessionId,
            ExpiresAt = timeProvider.GetUtcNow().Add(Lifetime)
        };
        _ceremonies[ceremony.Id] = ceremony;
        return (ceremony, pollSecret);
    }

    public PasskeyCeremony? Get(Guid id)
    {
        // No sweep here: status polls and the anonymous ceremony page call
        // this, and each call walked every ceremony in flight.
        var ceremony = _ceremonies.GetValueOrDefault(id);
        if (ceremony is not null && ceremony.ExpiresAt < timeProvider.GetUtcNow())
        {
            _ceremonies.TryRemove(id, out _);
            return null;
        }

        return ceremony;
    }

    public bool ValidatePollSecret(PasskeyCeremony ceremony, string? pollSecret)
    {
        if (string.IsNullOrWhiteSpace(pollSecret))
        {
            return false;
        }

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(pollSecret));
        return CryptographicOperations.FixedTimeEquals(hash, ceremony.PollSecretHash);
    }

    /// <summary>
    /// The ceremony's status for the client that polls it. A finished
    /// ceremony is removed when <paramref name="consume"/> is set, so its
    /// session is handed out exactly once.
    /// </summary>
    public PasskeyStatusDto ToStatus(PasskeyCeremony ceremony, bool consume = false)
    {
        // Read the state first: it publishes the result fields.
        var state = ceremony.State;
        var status = new PasskeyStatusDto(
            state switch
            {
                PasskeyCeremonyState.Completed => "completed",
                PasskeyCeremonyState.Failed => "failed",
                PasskeyCeremonyState.AwaitingCode => "confirm",
                _ => "pending"
            },
            ceremony.Message,
            state == PasskeyCeremonyState.Completed ? ceremony.Auth : null,
            state == PasskeyCeremonyState.Completed ? ceremony.Passkey : null);
        var finished = state is PasskeyCeremonyState.Completed or PasskeyCeremonyState.Failed;
        if (consume && finished && !_ceremonies.TryRemove(ceremony.Id, out _))
        {
            // Another poll consumed it in the meantime; never hand the
            // session out twice.
            return new PasskeyStatusDto("failed", ceremony.Message);
        }

        return status;
    }

    private void PruneExpired()
    {
        var now = timeProvider.GetUtcNow();
        foreach (var (id, ceremony) in _ceremonies)
        {
            if (ceremony.ExpiresAt < now)
            {
                _ceremonies.TryRemove(id, out _);
            }
        }
    }
}
