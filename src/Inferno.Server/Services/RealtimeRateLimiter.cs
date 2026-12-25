using System.Collections.Concurrent;

namespace Inferno.Server.Services;

public sealed class RealtimeRateLimiter
{
    private readonly ConcurrentDictionary<string, Counter> _messages = new();
    private readonly ConcurrentDictionary<string, Counter> _typing = new();
    private readonly ConcurrentDictionary<string, Counter> _voiceControl = new();
    private readonly ConcurrentDictionary<string, Counter> _voiceKeys = new();
    private readonly ConcurrentDictionary<string, Counter> _readStates = new();
    private readonly ConcurrentDictionary<string, Counter> _status = new();
    private readonly ConcurrentDictionary<string, Counter> _renewals = new();
    private readonly ConcurrentDictionary<string, Counter> _screenFrames = new();
    private readonly ConcurrentDictionary<string, Counter> _connects = new();

    // Per account, not per connection, and shared by the hub and the HTTP
    // send endpoints (quick replies). Per connection, every reconnect and
    // every further device started with a full budget, and the HTTP
    // endpoints had none at all: fifteen times the burst, into every client
    // of the room.
    public bool AllowMessage(Guid userId) =>
        Allow(_messages, userId.ToString("N"), capacity: 8, refillPerSecond: 1.0);

    public bool AllowTyping(string connectionId) =>
        Allow(_typing, connectionId, capacity: 4, refillPerSecond: 0.5);

    public bool AllowVoiceControl(string connectionId) =>
        Allow(_voiceControl, connectionId, capacity: 30, refillPerSecond: 1.0);

    // Voice E2EE key traffic (SendVoiceKeys, RequestVoiceKey) has its own
    // budget: sharing the voice-control bucket with joins, peer refreshes and
    // mute toggles, a busy room's key exchange ran it dry and the leader
    // failed to deliver keys.
    public bool AllowVoiceKeys(string connectionId) =>
        Allow(_voiceKeys, connectionId, capacity: 60, refillPerSecond: 4.0);

    // A client renews once per access token (every few minutes). Each call
    // checks a signature and reads the account.
    public bool AllowRenewal(string connectionId) =>
        Allow(_renewals, connectionId, capacity: 4, refillPerSecond: 1.0 / 60);

    public bool AllowRead(string connectionId, int cost = 1) =>
        Allow(_readStates, connectionId, capacity: 30, refillPerSecond: 1.0, cost);

    // Status changes are rare user actions, but each one is a database write
    // plus a broadcast to every online client.
    public bool AllowStatus(string connectionId) =>
        Allow(_status, connectionId, capacity: 6, refillPerSecond: 0.2);

    // Screen frame reads are HTTP, keyed by account rather than by IP so that
    // several viewers behind one NAT are not throttled together. A viewer
    // polls about 12 times a second; this leaves room for a second window.
    public bool AllowScreenFrame(Guid userId) =>
        Allow(_screenFrames, userId.ToString("N"), capacity: 60, refillPerSecond: 30.0);

    // Realtime connections per account. Every connect and disconnect is
    // broadcast to all online clients (and writes "last seen"); without a
    // budget, one member reconnecting in a loop flooded everyone. Generous
    // for real reconnects (backoff 0, 2, 10, 30 s, a few devices).
    public bool AllowConnect(Guid userId) =>
        Allow(_connects, userId.ToString("N"), capacity: 12, refillPerSecond: 0.2);

    public void RemoveConnection(string connectionId)
    {
        _typing.TryRemove(connectionId, out _);
        _voiceControl.TryRemove(connectionId, out _);
        _voiceKeys.TryRemove(connectionId, out _);
        _readStates.TryRemove(connectionId, out _);
        _status.TryRemove(connectionId, out _);
        _renewals.TryRemove(connectionId, out _);
    }

    private static bool Allow(
        ConcurrentDictionary<string, Counter> counters,
        string key,
        int capacity,
        double refillPerSecond,
        int cost = 1)
    {
        var now = Environment.TickCount64;
        var counter = counters.GetOrAdd(key, _ => new Counter(capacity, now));

        lock (counter)
        {
            var elapsedSeconds = Math.Max(0, now - counter.LastRefill) / 1000.0;
            if (elapsedSeconds > 0)
            {
                counter.Tokens = Math.Min(capacity, counter.Tokens + elapsedSeconds * refillPerSecond);
                counter.LastRefill = now;
            }

            if (counter.Tokens < cost)
            {
                return false;
            }

            counter.Tokens -= cost;
            return true;
        }
    }

    private sealed class Counter(int tokens, long lastRefill)
    {
        public double Tokens { get; set; } = tokens;
        public long LastRefill { get; set; } = lastRefill;
    }
}
