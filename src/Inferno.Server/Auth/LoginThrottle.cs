using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Inferno.Server.Security;

namespace Inferno.Server.Auth;

/// <summary>
/// Limits password guesses per account. The "auth" rate limit counts per
/// client network, so guesses spread over many addresses were unlimited for a
/// single account.
/// </summary>
/// <remarks>
/// <para>
/// After <see cref="MaxFailures"/> wrong passwords within
/// <see cref="Window"/>, further password sign-ins to the account are refused
/// until the window has passed – except from networks the account signed in
/// from successfully before (<see cref="KnownNetworks"/>). That keeps an
/// attacker who only knows the user name from locking the owner out of their
/// usual network; passkeys and existing sessions are not affected at all.
/// </para>
/// <para>
/// Failures are counted per user name whether or not the account exists, so
/// the throttle does not reveal which names are taken. They are counted in
/// memory (single node, see ADR-001) of a fixed size: a count-min sketch of
/// leaky buckets (<see cref="SketchRows"/> × <see cref="SketchWidth"/>
/// cells). A name maps to one cell per row through a keyed hash, and its
/// count is the smallest of its cells. Other names sharing a cell can only
/// add to it, so a flood of made-up names never lowers an account's count.
/// The table of names this used to be stopped counting new names once it
/// held 20,000 of them ("fail open"): whoever filled it from many addresses
/// could then guess an account's password limited only by the rate limit
/// per network.
/// </para>
/// <para>
/// The known networks are kept across restarts in an
/// <see cref="ILoginNetworkStore"/>. They used to be in memory as well: after
/// every restart or update, someone who knew only the user name could lock
/// the owner out of password sign-ins from everywhere, again and again, until
/// the owner happened to sign in during a quiet quarter of an hour. They are
/// stored as keyed hashes of account and network
/// (<see cref="Tag"/>), so the file alone tells nobody who signed in from
/// where.
/// </para>
/// </remarks>
public sealed class LoginThrottle
{
    internal const int MaxFailures = 10;
    internal static readonly TimeSpan Window = TimeSpan.FromMinutes(15);

    /// <summary>Networks remembered per account after a successful sign-in.</summary>
    internal const int KnownNetworks = 8;

    internal static readonly TimeSpan KnownNetworkLifetime = TimeSpan.FromDays(30);

    /// <summary>Upper bound for accounts with known networks (only correct passwords add one).</summary>
    internal const int MaxKnownAccounts = 20_000;

    /// <summary>
    /// Rows and cells per row of the failure sketch. With the password hash
    /// limited to a few at a time, a flood of guesses at made-up names adds
    /// far less to a cell than it drains (<see cref="MaxFailures"/> per
    /// <see cref="Window"/>); an account is refused only when all four of its
    /// cells are full.
    /// </summary>
    internal const int SketchRows = 4;

    internal const int SketchWidth = 16_384;

    /// <summary>How long one failure stays in a cell: the window shared out among its failures.</summary>
    private static readonly long TicksPerFailure = Window.Ticks / MaxFailures;

    private static readonly TimeSpan SaveDelay = TimeSpan.FromSeconds(2);

    /// <summary>A known network seen again is written down again after this long.</summary>
    private static readonly TimeSpan RefreshAfter = TimeSpan.FromDays(1);

    private readonly TimeProvider timeProvider;
    private readonly ILoginNetworkStore? _store;
    private readonly byte[] _tagKey;

    /// <summary>The failure sketch: per cell, failures (as time they keep it full) and checks in flight.</summary>
    private readonly Cell[] _cells = new Cell[SketchRows * SketchWidth];

    private readonly Lock _cellsGate = new();

    /// <summary>Known networks by account tag: network tag and when it was last seen.</summary>
    private readonly Dictionary<string, List<(string Network, DateTimeOffset SeenAt)>> _known = new(StringComparer.Ordinal);
    private readonly Lock _knownGate = new();
    private int _savePending;

    /// <param name="store">Where known networks survive a restart; null keeps them in memory.</param>
    /// <param name="tagKey">
    /// Key for the hashes of account and network (32 bytes or more); a random
    /// one when null, which only works for as long as the process runs.
    /// </param>
    public LoginThrottle(TimeProvider timeProvider, ILoginNetworkStore? store = null, byte[]? tagKey = null)
    {
        this.timeProvider = timeProvider;
        _store = store;
        _tagKey = tagKey is { Length: >= 32 } ? tagKey : RandomNumberGenerator.GetBytes(32);
        Load();
    }

    /// <summary>True when a password sign-in to <paramref name="username"/> from this network must be refused.</summary>
    public bool IsThrottled(string username, string network)
    {
        var now = timeProvider.GetUtcNow();
        Span<int> cells = stackalloc int[SketchRows];
        CellsOf(username, cells);
        lock (_cellsGate)
        {
            if (!IsExhausted(cells, now.UtcTicks, countInFlight: false))
            {
                return false;
            }
        }

        return !IsKnown(username, network, now);
    }

    /// <summary>
    /// Reserves one password check for <paramref name="username"/>; false
    /// when the sign-in must be refused. Every reservation is ended with
    /// <see cref="End"/>.
    /// </summary>
    /// <remarks>
    /// Checking the count first and recording the failure after the hash
    /// (which takes a while) let any number of guesses sent at the same
    /// moment pass the check together. Checks in flight count as failures
    /// until they are decided.
    /// </remarks>
    public bool TryBegin(string username, string network)
    {
        var now = timeProvider.GetUtcNow();
        Span<int> cells = stackalloc int[SketchRows];
        CellsOf(username, cells);

        // Looked up outside the sketch's lock; it does not change while held.
        var known = IsKnown(username, network, now);
        lock (_cellsGate)
        {
            if (IsExhausted(cells, now.UtcTicks, countInFlight: true) && !known)
            {
                return false;
            }

            foreach (var cell in cells)
            {
                _cells[cell].InFlight++;
            }

            return true;
        }
    }

    /// <summary>
    /// Ends a reservation made with <see cref="TryBegin"/>.
    /// <paramref name="passwordCorrect"/> is true for a completed sign-in,
    /// false for a wrong password and null when the attempt was not decided
    /// (an error, a missing second factor): that neither counts as a guess
    /// nor makes the network a known one.
    /// </summary>
    public void End(string username, string network, bool? passwordCorrect)
    {
        Span<int> cells = stackalloc int[SketchRows];
        CellsOf(username, cells);
        lock (_cellsGate)
        {
            foreach (var cell in cells)
            {
                if (_cells[cell].InFlight > 0)
                {
                    _cells[cell].InFlight--;
                }
            }
        }

        switch (passwordCorrect)
        {
            case true:
                RecordSuccess(username, network);
                break;
            case false:
                RecordFailure(username);
                break;
        }
    }

    public void RecordFailure(string username)
    {
        var now = timeProvider.GetUtcNow().UtcTicks;
        Span<int> cells = stackalloc int[SketchRows];
        CellsOf(username, cells);
        lock (_cellsGate)
        {
            foreach (var cell in cells)
            {
                ref var entry = ref _cells[cell];
                Drain(ref entry, now);
                entry.Debt += TicksPerFailure;
            }
        }
    }

    /// <summary>
    /// A correct password from <paramref name="network"/>. The failure count
    /// is kept on purpose: the owner signing in must not reset an attacker's
    /// budget. The network is exempt from the throttle from now on.
    /// </summary>
    public void RecordSuccess(string username, string network)
    {
        var now = timeProvider.GetUtcNow();
        var account = Tag("account", username);
        var tag = Tag("network", network);
        bool changed;
        lock (_knownGate)
        {
            if (!_known.TryGetValue(account, out var networks))
            {
                if (_known.Count >= MaxKnownAccounts)
                {
                    PruneKnownLocked(now);
                }

                networks = [];
                _known[account] = networks;
            }

            var index = networks.FindIndex(entry => string.Equals(entry.Network, tag, StringComparison.Ordinal));
            changed = index < 0 || now - networks[index].SeenAt >= RefreshAfter;
            if (index >= 0)
            {
                networks.RemoveAt(index);
            }

            networks.RemoveAll(entry => now - entry.SeenAt >= KnownNetworkLifetime);
            if (networks.Count >= KnownNetworks)
            {
                networks.RemoveAt(0);
            }

            networks.Add((tag, now));
        }

        if (changed)
        {
            ScheduleSave();
        }
    }

    internal int KnownAccounts
    {
        get
        {
            lock (_knownGate)
            {
                return _known.Count;
            }
        }
    }

    /// <summary>
    /// Writes the known networks now: on shutdown, so a sign-in in the last
    /// seconds is not lost (also used by tests).
    /// </summary>
    public void SaveNow()
    {
        if (_store is null)
        {
            return;
        }

        LoginNetworkEntry[] snapshot;
        lock (_knownGate)
        {
            PruneKnownLocked(timeProvider.GetUtcNow());
            snapshot = [.. _known.Select(pair => new LoginNetworkEntry(
                pair.Key,
                [.. pair.Value.Select(entry => new LoginNetworkSeen(entry.Network, entry.SeenAt.ToUnixTimeSeconds()))]))];
        }

        _store.Save(snapshot);
    }

    /// <summary>
    /// A keyed hash of <paramref name="value"/> for one
    /// <paramref name="purpose"/>; 128 bits as hex.
    /// </summary>
    internal string Tag(string purpose, string value) =>
        Convert.ToHexStringLower(HMACSHA256.HashData(_tagKey, Encoding.UTF8.GetBytes($"{purpose}\n{value}")))[..32];

    private bool IsKnown(string username, string network, DateTimeOffset now)
    {
        var account = Tag("account", username);
        lock (_knownGate)
        {
            if (!_known.TryGetValue(account, out var networks))
            {
                return false;
            }

            var tag = Tag("network", network);
            return networks.Exists(entry =>
                string.Equals(entry.Network, tag, StringComparison.Ordinal) &&
                now - entry.SeenAt < KnownNetworkLifetime);
        }
    }

    private void Load()
    {
        if (_store is null)
        {
            return;
        }

        var now = timeProvider.GetUtcNow();
        lock (_knownGate)
        {
            foreach (var entry in _store.Load())
            {
                if (_known.Count >= MaxKnownAccounts)
                {
                    break;
                }

                var networks = entry.Networks
                    .Select(seen => (seen.Network, SeenAt: DateTimeOffset.FromUnixTimeSeconds(seen.SeenAt)))
                    .Where(seen => seen.Network.Length == 32 && now - seen.SeenAt < KnownNetworkLifetime)
                    .OrderBy(seen => seen.SeenAt)
                    .TakeLast(KnownNetworks)
                    .ToList();
                if (entry.Account.Length == 32 && networks.Count > 0)
                {
                    _known[entry.Account] = networks;
                }
            }
        }
    }

    /// <summary>Drops expired networks and accounts left without one.</summary>
    private void PruneKnownLocked(DateTimeOffset now)
    {
        foreach (var account in _known.Keys.ToArray())
        {
            var networks = _known[account];
            networks.RemoveAll(entry => now - entry.SeenAt >= KnownNetworkLifetime);
            if (networks.Count == 0)
            {
                _known.Remove(account);
            }
        }

        // Still full: every one of them signed in within the lifetime. The
        // ones seen longest ago make room.
        if (_known.Count >= MaxKnownAccounts)
        {
            foreach (var account in _known
                         .OrderBy(pair => pair.Value.Max(entry => entry.SeenAt))
                         .Take(MaxKnownAccounts / 10)
                         .Select(pair => pair.Key)
                         .ToArray())
            {
                _known.Remove(account);
            }
        }
    }

    private void ScheduleSave()
    {
        if (_store is null || Interlocked.Exchange(ref _savePending, 1) == 1)
        {
            return;
        }

        // One write for a burst of sign-ins, off the request.
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(SaveDelay);
            }
            finally
            {
                Volatile.Write(ref _savePending, 0);
                SaveNow();
            }
        });
    }

    /// <summary>The name's cell in each row of the sketch.</summary>
    private void CellsOf(string username, Span<int> cells)
    {
        Span<byte> hash = stackalloc byte[32];
        HMACSHA256.HashData(_tagKey, Encoding.UTF8.GetBytes($"failures\n{username}"), hash);
        for (var row = 0; row < SketchRows; row++)
        {
            var column = BinaryPrimitives.ReadUInt32LittleEndian(hash[(row * 4)..]) & (SketchWidth - 1);
            cells[row] = row * SketchWidth + (int)column;
        }
    }

    /// <summary>
    /// True when one more check would not fit: every cell of the name holds
    /// <see cref="MaxFailures"/> or more, counting checks still in flight
    /// when <paramref name="countInFlight"/>. Called under the sketch's lock.
    /// </summary>
    private bool IsExhausted(ReadOnlySpan<int> cells, long now, bool countInFlight)
    {
        var smallest = long.MaxValue;
        foreach (var cell in cells)
        {
            ref var entry = ref _cells[cell];
            Drain(ref entry, now);
            var used = entry.Debt + (countInFlight ? entry.InFlight * TicksPerFailure : 0);
            smallest = Math.Min(smallest, used);
        }

        // A leaky bucket: a burst of MaxFailures, then one more each time a
        // failure has drained.
        return smallest + TicksPerFailure > MaxFailures * TicksPerFailure;
    }

    private static void Drain(ref Cell cell, long now)
    {
        if (now > cell.UpdatedAt)
        {
            cell.Debt = Math.Max(0, cell.Debt - (now - cell.UpdatedAt));
            cell.UpdatedAt = now;
        }
    }

    private struct Cell
    {
        /// <summary>The failures in this cell, as the time they keep it from being empty.</summary>
        public long Debt;

        public long UpdatedAt;

        /// <summary>Password checks that were started and are not decided yet.</summary>
        public int InFlight;
    }
}

/// <summary>The known networks of one account, both as keyed hashes.</summary>
public sealed record LoginNetworkEntry(string Account, IReadOnlyList<LoginNetworkSeen> Networks);

public sealed record LoginNetworkSeen(string Network, long SeenAt);

public interface ILoginNetworkStore
{
    IReadOnlyList<LoginNetworkEntry> Load();

    void Save(IReadOnlyList<LoginNetworkEntry> entries);
}

/// <summary><c>secrets/login-networks.json</c> in the data directory (mode 0600).</summary>
public sealed class LoginNetworkFileStore(string dataDirectory, ILogger<LoginNetworkFileStore> logger) : ILoginNetworkStore
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly Lock _writeGate = new();
    private readonly string _path = Path.Combine(dataDirectory, "secrets", "login-networks.json");

    public IReadOnlyList<LoginNetworkEntry> Load()
    {
        try
        {
            return File.Exists(_path)
                ? JsonSerializer.Deserialize<LoginNetworkEntry[]>(File.ReadAllText(_path), JsonOptions) ?? []
                : [];
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            // The owners sign in once more from their usual network.
            logger.LogWarning(exception, "Could not read the networks accounts signed in from; starting without them.");
            return [];
        }
    }

    public void Save(IReadOnlyList<LoginNetworkEntry> entries)
    {
        lock (_writeGate)
        {
            try
            {
                var directory = Path.GetDirectoryName(_path)!;
                Directory.CreateDirectory(directory);
                FileSystemSecurity.RestrictDirectory(directory);
                FileSystemSecurity.WritePrivateFile(_path, JsonSerializer.Serialize(entries, JsonOptions));
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(exception, "Could not save the networks accounts signed in from.");
            }
        }
    }
}
