using System.Security.Cryptography;
using System.Text;
using Konscious.Security.Cryptography;

namespace Inferno.Server.Auth;

public sealed class Argon2PasswordHasher : IPasswordHasher
{
    private const int MemoryKb = 64 * 1024;
    private const int Iterations = 3;
    private const int Parallelism = 4;
    private const int HashBytes = 32;
    private const int SaltBytes = 16;

    /// <summary>
    /// Hashes that may run at once in request handlers. Every hash takes
    /// 64 MiB and four cores' worth of work; without a bound, a burst of
    /// sign-ins from many addresses (the rate limit is per address) took
    /// gigabytes at once and starved the thread pool, and with it chat and
    /// voice signalling.
    /// </summary>
    internal static readonly int MaxConcurrentHashes = Math.Clamp(Environment.ProcessorCount / 2, 1, 8);

    /// <summary>How long a request waits for a slot before it is turned away.</summary>
    internal static readonly TimeSpan MaxQueueTime = TimeSpan.FromSeconds(10);

    private readonly SemaphoreSlim _slots;
    private readonly TimeSpan _queueTime;

    private readonly Lazy<string> _dummyHash = new(
        () => CreateHash("inferno-dummy-password", RandomNumberGenerator.GetBytes(SaltBytes)),
        LazyThreadSafetyMode.ExecutionAndPublication);

    public Argon2PasswordHasher()
        : this(MaxConcurrentHashes, MaxQueueTime)
    {
    }

    internal Argon2PasswordHasher(int maxConcurrentHashes, TimeSpan queueTime)
    {
        _slots = new SemaphoreSlim(maxConcurrentHashes, maxConcurrentHashes);
        _queueTime = queueTime;
    }

    public string Hash(string password) =>
        CreateHash(password, RandomNumberGenerator.GetBytes(SaltBytes));

    public async Task<string> HashAsync(string password, CancellationToken cancellationToken)
    {
        var salt = RandomNumberGenerator.GetBytes(SaltBytes);
        await EnterAsync(cancellationToken);
        try
        {
            using var argon = new Argon2id(Encoding.UTF8.GetBytes(password))
            {
                Salt = salt,
                MemorySize = MemoryKb,
                Iterations = Iterations,
                DegreeOfParallelism = Parallelism
            };
            return Format(salt, await argon.GetBytesAsync(HashBytes));
        }
        finally
        {
            _slots.Release();
        }
    }

    public async Task<PasswordVerificationResult> VerifyAsync(
        string password,
        string storedHash,
        CancellationToken cancellationToken)
    {
        if (!TryParse(storedHash, out var parsed))
        {
            return PasswordVerificationResult.Failed;
        }

        await EnterAsync(cancellationToken);
        byte[] computed;
        try
        {
            using var argon = new Argon2id(Encoding.UTF8.GetBytes(password))
            {
                Salt = parsed.Salt,
                MemorySize = parsed.MemoryKb,
                Iterations = parsed.Iterations,
                DegreeOfParallelism = parsed.Parallelism
            };
            computed = await argon.GetBytesAsync(parsed.Hash.Length);
        }
        catch (Exception)
        {
            return PasswordVerificationResult.Failed;
        }
        finally
        {
            _slots.Release();
        }

        return Compare(computed, parsed);
    }

    private async Task EnterAsync(CancellationToken cancellationToken)
    {
        if (!await _slots.WaitAsync(_queueTime, cancellationToken))
        {
            throw new AuthException(
                "server_busy",
                "The server is busy checking other sign-ins. Try again in a moment.",
                StatusCodes.Status503ServiceUnavailable);
        }
    }

    public PasswordVerificationResult Verify(string password, string storedHash)
    {
        if (!TryParse(storedHash, out var parsed))
        {
            return PasswordVerificationResult.Failed;
        }

        byte[] computed;
        try
        {
            using var argon = new Argon2id(Encoding.UTF8.GetBytes(password))
            {
                Salt = parsed.Salt,
                MemorySize = parsed.MemoryKb,
                Iterations = parsed.Iterations,
                DegreeOfParallelism = parsed.Parallelism
            };
            computed = argon.GetBytes(parsed.Hash.Length);
        }
        catch (Exception)
        {
            return PasswordVerificationResult.Failed;
        }

        return Compare(computed, parsed);
    }

    private static PasswordVerificationResult Compare(byte[] computed, ParsedHash parsed)
    {
        if (!CryptographicOperations.FixedTimeEquals(computed, parsed.Hash))
        {
            return PasswordVerificationResult.Failed;
        }

        var needsRehash =
            parsed.MemoryKb != MemoryKb ||
            parsed.Iterations != Iterations ||
            parsed.Parallelism != Parallelism ||
            parsed.Hash.Length != HashBytes;

        return needsRehash
            ? PasswordVerificationResult.SuccessRehashNeeded
            : PasswordVerificationResult.Success;
    }

    public string DummyHash => _dummyHash.Value;

    private static string CreateHash(string password, byte[] salt)
    {
        using var argon = new Argon2id(Encoding.UTF8.GetBytes(password))
        {
            Salt = salt,
            MemorySize = MemoryKb,
            Iterations = Iterations,
            DegreeOfParallelism = Parallelism
        };
        return Format(salt, argon.GetBytes(HashBytes));
    }

    private static string Format(byte[] salt, byte[] hash) =>
        string.Create(
            null,
            $"$argon2id$v=19$m={MemoryKb},t={Iterations},p={Parallelism}${Convert.ToBase64String(salt)}${Convert.ToBase64String(hash)}");

    private static bool TryParse(string? encoded, out ParsedHash parsed)
    {
        parsed = default;
        if (string.IsNullOrWhiteSpace(encoded))
        {
            return false;
        }

        var parts = encoded.Split('$');
        if (parts.Length != 6 || parts[0].Length != 0 || parts[1] != "argon2id")
        {
            return false;
        }

        var parameters = parts[3].Split(',');
        if (parameters.Length != 3)
        {
            return false;
        }

        var values = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var parameter in parameters)
        {
            var pair = parameter.Split('=', 2);
            if (pair.Length != 2 || !int.TryParse(pair[1], out var value) || value <= 0)
            {
                return false;
            }

            values[pair[0]] = value;
        }

        if (!values.TryGetValue("m", out var memory) ||
            !values.TryGetValue("t", out var iterations) ||
            !values.TryGetValue("p", out var parallelism))
        {
            return false;
        }

        if (memory > MemoryKb * 2 || iterations > 10 || parallelism > 16)
        {
            return false;
        }

        try
        {
            var salt = Convert.FromBase64String(parts[4]);
            var hash = Convert.FromBase64String(parts[5]);
            if (salt.Length < 8 || hash.Length is < 16 or > 64)
            {
                return false;
            }

            parsed = new ParsedHash(salt, hash, memory, iterations, parallelism);
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private readonly record struct ParsedHash(
        byte[] Salt,
        byte[] Hash,
        int MemoryKb,
        int Iterations,
        int Parallelism);
}
