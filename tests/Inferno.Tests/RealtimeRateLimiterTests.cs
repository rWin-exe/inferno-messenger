using Inferno.Server.Services;
using Xunit;

namespace Inferno.Tests;

public sealed class RealtimeRateLimiterTests
{
    [Fact]
    public void Reconnecting_in_a_loop_runs_out_of_budget_per_account()
    {
        var limiter = new RealtimeRateLimiter();
        var looping = Guid.NewGuid();

        var allowed = Enumerable.Range(0, 50).Count(_ => limiter.AllowConnect(looping));

        Assert.Equal(12, allowed);
        // Another account is not affected.
        Assert.True(limiter.AllowConnect(Guid.NewGuid()));
    }

    [Fact]
    public void A_weighted_read_push_needs_its_full_cost()
    {
        var limiter = new RealtimeRateLimiter();

        Assert.True(limiter.AllowRead("connection", cost: 20));
        Assert.False(limiter.AllowRead("connection", cost: 20));
        Assert.True(limiter.AllowRead("connection", cost: 10));
    }

    [Fact]
    public void Voice_key_traffic_has_a_budget_of_its_own()
    {
        var limiter = new RealtimeRateLimiter();
        for (var call = 0; call < 30; call++)
        {
            limiter.AllowVoiceControl("connection");
        }

        Assert.False(limiter.AllowVoiceControl("connection"));
        Assert.True(limiter.AllowVoiceKeys("connection"));
    }

    [Fact]
    public void The_message_budget_belongs_to_the_account_not_to_a_connection()
    {
        var limiter = new RealtimeRateLimiter();
        var sender = Guid.NewGuid();

        // Hub connections and the HTTP send endpoints draw from the same
        // budget; a reconnect or a second device does not refill it.
        var sent = Enumerable.Range(0, 40).Count(_ => limiter.AllowMessage(sender));
        limiter.RemoveConnection("any-connection");

        Assert.Equal(8, sent);
        Assert.False(limiter.AllowMessage(sender));
        Assert.True(limiter.AllowMessage(Guid.NewGuid()));
    }
}
