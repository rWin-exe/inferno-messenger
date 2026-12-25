using System.Text.Json;
using Inferno.Server.Auth;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Inferno.Tests;

public sealed class LoginThrottleTests
{
    private const string Attacker = "203.0.113.0/64";
    private const string Home = "198.51.100.7";

    [Fact]
    public void Failures_From_Any_Network_Add_Up_Per_Account()
    {
        var clock = new TestClock(DateTimeOffset.Parse("2026-11-20T10:00:00Z"));
        var throttle = new LoginThrottle(clock);

        for (var attempt = 0; attempt < LoginThrottle.MaxFailures - 1; attempt++)
        {
            throttle.RecordFailure("ada");
        }

        Assert.False(throttle.IsThrottled("ada", Attacker));
        throttle.RecordFailure("ada");

        Assert.True(throttle.IsThrottled("ada", Attacker));
        Assert.True(throttle.IsThrottled("ada", "192.0.2.99"));
        Assert.False(throttle.IsThrottled("bob", Attacker));
    }

    [Fact]
    public void The_Throttle_Ends_With_The_Window()
    {
        var clock = new TestClock(DateTimeOffset.Parse("2026-11-20T10:00:00Z"));
        var throttle = new LoginThrottle(clock);
        Fail(throttle, "ada", LoginThrottle.MaxFailures);

        clock.Advance(LoginThrottle.Window);

        Assert.False(throttle.IsThrottled("ada", Attacker));
        throttle.RecordFailure("ada");
        Assert.False(throttle.IsThrottled("ada", Attacker));
    }

    [Fact]
    public void The_Owner_Keeps_Signing_In_From_A_Network_Known_To_The_Account()
    {
        var clock = new TestClock(DateTimeOffset.Parse("2026-11-20T10:00:00Z"));
        var throttle = new LoginThrottle(clock);
        throttle.RecordSuccess("ada", Home);

        Fail(throttle, "ada", LoginThrottle.MaxFailures * 3);

        Assert.True(throttle.IsThrottled("ada", Attacker));
        Assert.False(throttle.IsThrottled("ada", Home));

        // A sign-in by the owner does not hand the attacker a fresh budget.
        throttle.RecordSuccess("ada", Home);
        Assert.True(throttle.IsThrottled("ada", Attacker));
    }

    [Fact]
    public void A_Known_Network_Is_Forgotten_After_Its_Lifetime()
    {
        var clock = new TestClock(DateTimeOffset.Parse("2026-11-20T10:00:00Z"));
        var throttle = new LoginThrottle(clock);
        throttle.RecordSuccess("ada", Home);

        clock.Advance(LoginThrottle.KnownNetworkLifetime);
        Fail(throttle, "ada", LoginThrottle.MaxFailures);

        Assert.True(throttle.IsThrottled("ada", Home));
    }

    [Fact]
    public void Only_The_Most_Recent_Networks_Are_Remembered()
    {
        var clock = new TestClock(DateTimeOffset.Parse("2026-11-20T10:00:00Z"));
        var throttle = new LoginThrottle(clock);
        for (var index = 0; index <= LoginThrottle.KnownNetworks; index++)
        {
            throttle.RecordSuccess("ada", $"192.0.2.{index}");
            clock.Advance(TimeSpan.FromMinutes(1));
        }

        Fail(throttle, "ada", LoginThrottle.MaxFailures);

        Assert.True(throttle.IsThrottled("ada", "192.0.2.0"));
        Assert.False(throttle.IsThrottled("ada", $"192.0.2.{LoginThrottle.KnownNetworks}"));
    }

    [Fact]
    public void A_Flood_Of_Made_Up_Names_Cannot_Switch_The_Throttle_Off()
    {
        var clock = new TestClock(DateTimeOffset.Parse("2026-11-20T10:00:00Z"));
        var throttle = new LoginThrottle(clock);

        // More names than the old table held, all within one window.
        for (var index = 0; index < 50_000; index++)
        {
            throttle.RecordFailure($"ghost-{index}");
        }

        Fail(throttle, "ada", LoginThrottle.MaxFailures);

        Assert.True(throttle.IsThrottled("ada", Attacker));
        Assert.False(throttle.TryBegin("ada", Attacker));
        Assert.False(throttle.IsThrottled("bob", Attacker));
    }

    [Fact]
    public void After_A_Burst_One_Guess_Fits_Each_Time_A_Failure_Has_Drained()
    {
        var clock = new TestClock(DateTimeOffset.Parse("2026-11-20T10:00:00Z"));
        var throttle = new LoginThrottle(clock);
        Fail(throttle, "ada", LoginThrottle.MaxFailures);
        var perFailure = LoginThrottle.Window / LoginThrottle.MaxFailures;

        clock.Advance(perFailure - TimeSpan.FromSeconds(1));
        Assert.True(throttle.IsThrottled("ada", Attacker));

        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.True(throttle.TryBegin("ada", Attacker));
        throttle.End("ada", Attacker, passwordCorrect: false);
        Assert.False(throttle.TryBegin("ada", Attacker));
    }

    [Fact]
    public void Known_networks_survive_a_restart()
    {
        var clock = new TestClock(DateTimeOffset.Parse("2026-11-30T10:00:00Z"));
        var store = new MemoryStore();
        var key = new byte[32];
        new Random(7).NextBytes(key);
        var before = new LoginThrottle(clock, store, key);
        before.RecordSuccess("ada", Home);
        before.SaveNow();

        // The server was updated. Someone who knows only the name tries to
        // lock the owner out.
        clock.Advance(TimeSpan.FromHours(2));
        var after = new LoginThrottle(clock, store, key);
        Fail(after, "ada", LoginThrottle.MaxFailures * 2);

        Assert.True(after.IsThrottled("ada", Attacker));
        Assert.False(after.IsThrottled("ada", Home));
        Assert.True(after.TryBegin("ada", Home));
    }

    [Fact]
    public void The_stored_networks_name_neither_accounts_nor_addresses()
    {
        var clock = new TestClock(DateTimeOffset.Parse("2026-11-30T10:00:00Z"));
        var store = new MemoryStore();
        var throttle = new LoginThrottle(clock, store, new byte[32]);
        throttle.RecordSuccess("ada", Home);
        throttle.SaveNow();

        var json = JsonSerializer.Serialize(store.Entries);
        Assert.DoesNotContain("ada", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("198.51.100", json, StringComparison.Ordinal);
        var entry = Assert.Single(store.Entries);
        Assert.Equal(throttle.Tag("account", "ada"), entry.Account);

        // Without the key (deleted, or another server) nothing matches: the
        // owner has to sign in once more, as after a restart before.
        var stranger = new LoginThrottle(clock, store, Enumerable.Repeat((byte)1, 32).ToArray());
        Fail(stranger, "ada", LoginThrottle.MaxFailures);
        Assert.True(stranger.IsThrottled("ada", Home));
    }

    [Fact]
    public void Expired_networks_are_neither_loaded_nor_written_again()
    {
        var clock = new TestClock(DateTimeOffset.Parse("2026-11-30T10:00:00Z"));
        var store = new MemoryStore();
        var key = new byte[32];
        var throttle = new LoginThrottle(clock, store, key);
        throttle.RecordSuccess("ada", Home);
        throttle.RecordSuccess("bob", Home);
        clock.Advance(LoginThrottle.KnownNetworkLifetime - TimeSpan.FromDays(1));
        throttle.RecordSuccess("bob", "192.0.2.5");
        throttle.SaveNow();
        Assert.Equal(2, store.Entries.Count);

        clock.Advance(TimeSpan.FromDays(2));
        var reloaded = new LoginThrottle(clock, store, key);
        Assert.Equal(1, reloaded.KnownAccounts);
        reloaded.SaveNow();
        var bob = Assert.Single(store.Entries);
        Assert.Single(bob.Networks);
    }

    [Fact]
    public void A_sign_in_is_written_down_without_waiting_for_a_shutdown()
    {
        var clock = new TestClock(DateTimeOffset.Parse("2026-11-30T10:00:00Z"));
        var store = new MemoryStore();
        var throttle = new LoginThrottle(clock, store, new byte[32]);

        throttle.RecordSuccess("ada", Home);

        Assert.True(store.Saved.Wait(TimeSpan.FromSeconds(10)));
        Assert.Single(store.Entries);
    }

    [Fact]
    public void The_file_store_round_trips_and_survives_a_damaged_file()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"inferno-login-networks-{Guid.NewGuid():N}");
        try
        {
            var store = new LoginNetworkFileStore(directory, NullLogger<LoginNetworkFileStore>.Instance);
            Assert.Empty(store.Load());
            store.Save([new LoginNetworkEntry(new string('a', 32), [new LoginNetworkSeen(new string('b', 32), 1_764_496_800)])]);

            var loaded = Assert.Single(store.Load());
            Assert.Equal(new string('a', 32), loaded.Account);
            Assert.Equal(1_764_496_800, Assert.Single(loaded.Networks).SeenAt);
            if (!OperatingSystem.IsWindows())
            {
                Assert.Equal(
                    UnixFileMode.UserRead | UnixFileMode.UserWrite,
                    File.GetUnixFileMode(Path.Combine(directory, "secrets", "login-networks.json")));
            }

            File.WriteAllText(Path.Combine(directory, "secrets", "login-networks.json"), "{ not json");
            Assert.Empty(store.Load());
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private sealed class MemoryStore : ILoginNetworkStore
    {
        public IReadOnlyList<LoginNetworkEntry> Entries { get; private set; } = [];

        public ManualResetEventSlim Saved { get; } = new();

        public IReadOnlyList<LoginNetworkEntry> Load() => Entries;

        public void Save(IReadOnlyList<LoginNetworkEntry> entries)
        {
            Entries = entries;
            Saved.Set();
        }
    }

    private static void Fail(LoginThrottle throttle, string username, int count)
    {
        for (var attempt = 0; attempt < count; attempt++)
        {
            throttle.RecordFailure(username);
        }
    }

    [Fact]
    public void Guesses_sent_at_the_same_moment_cannot_all_pass_the_check()
    {
        var clock = new TestClock(DateTimeOffset.Parse("2026-11-23T10:00:00Z"));
        var throttle = new LoginThrottle(clock);

        // None of them has been decided yet (the hash takes a while), but
        // each one holds a place.
        for (var attempt = 0; attempt < LoginThrottle.MaxFailures; attempt++)
        {
            Assert.True(throttle.TryBegin("ada", Attacker));
        }

        Assert.False(throttle.TryBegin("ada", Attacker));
        Assert.False(throttle.TryBegin("ada", "192.0.2.99"));
        Assert.True(throttle.TryBegin("bob", Attacker));
    }

    [Fact]
    public void A_wrong_password_keeps_its_place_and_an_undecided_attempt_gives_it_back()
    {
        var clock = new TestClock(DateTimeOffset.Parse("2026-11-23T10:00:00Z"));
        var throttle = new LoginThrottle(clock);
        for (var attempt = 0; attempt < LoginThrottle.MaxFailures; attempt++)
        {
            Assert.True(throttle.TryBegin("ada", Attacker));
        }

        // An attempt that was not decided (an error, a missing second
        // factor) is no guess.
        throttle.End("ada", Attacker, passwordCorrect: null);
        Assert.True(throttle.TryBegin("ada", Attacker));

        // A wrong password stays counted after it was decided.
        throttle.End("ada", Attacker, passwordCorrect: false);
        Assert.False(throttle.TryBegin("ada", Attacker));
    }

    [Fact]
    public void A_completed_sign_in_makes_the_network_a_known_one()
    {
        var clock = new TestClock(DateTimeOffset.Parse("2026-11-23T10:00:00Z"));
        var throttle = new LoginThrottle(clock);
        Assert.True(throttle.TryBegin("ada", Home));
        throttle.End("ada", Home, passwordCorrect: true);

        Fail(throttle, "ada", LoginThrottle.MaxFailures * 2);

        Assert.False(throttle.TryBegin("ada", Attacker));
        Assert.True(throttle.TryBegin("ada", Home));
    }
}
