using System.Text.Json;
using Inferno.Shared.Crypto;
using Xunit;

namespace Inferno.Tests;

public sealed class E2eeMessageBindingTests
{
    private static readonly DateTimeOffset SentAt = new(2026, 11, 17, 18, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Envelope_Belongs_To_The_Message_With_Its_Nonce_And_Time()
    {
        var payload = new E2eeWhisperPayload("Hallo", Nonce: "n-1", SentAtUnixMs: SentAt.ToUnixTimeMilliseconds());

        Assert.Equal(E2eeMessageBinding.Bound, E2eeMessageBindingCheck.Check(payload, "n-1", SentAt.AddSeconds(2)));
        // Device clocks may be off by minutes or hours.
        Assert.Equal(E2eeMessageBinding.Bound, E2eeMessageBindingCheck.Check(payload, "n-1", SentAt.AddHours(-5)));
    }

    [Fact]
    public void Replayed_Or_Moved_Envelopes_Are_Rejected()
    {
        var payload = new E2eeWhisperPayload("Hallo", Nonce: "n-1", SentAtUnixMs: SentAt.ToUnixTimeMilliseconds());

        // Presented as another message.
        Assert.Equal(E2eeMessageBinding.Mismatch, E2eeMessageBindingCheck.Check(payload, "n-2", SentAt));
        Assert.Equal(E2eeMessageBinding.Mismatch, E2eeMessageBindingCheck.Check(payload, null, SentAt));
        // Presented as new days later under the old nonce.
        Assert.Equal(E2eeMessageBinding.Mismatch, E2eeMessageBindingCheck.Check(payload, "n-1", SentAt.AddDays(3)));
        // A nonce without a time is not a valid bound envelope.
        Assert.Equal(
            E2eeMessageBinding.Mismatch,
            E2eeMessageBindingCheck.Check(payload with { SentAtUnixMs = null }, "n-1", SentAt));
    }

    [Theory]
    [InlineData(long.MaxValue)]
    [InlineData(long.MinValue)]
    [InlineData(253_402_300_800_000)]
    public void A_Send_Time_Outside_The_Calendar_Is_A_Mismatch_Not_A_Crash(long sentAtUnixMs)
    {
        // The value is chosen by the sender. An exception here made the whole
        // history page of a room unloadable for every member.
        var payload = new E2eeWhisperPayload("Hallo", Nonce: "n-1", SentAtUnixMs: sentAtUnixMs);

        Assert.Equal(E2eeMessageBinding.Mismatch, E2eeMessageBindingCheck.Check(payload, "n-1", SentAt));
    }

    [Fact]
    public void An_Envelope_Without_Nonce_Or_Time_Belongs_To_No_Message()
    {
        var unbound = JsonSerializer.Deserialize<E2eeWhisperPayload>("""{"text":"alt"}""", JsonOptions)!;
        Assert.Equal(E2eeMessageBinding.Mismatch, E2eeMessageBindingCheck.Check(unbound, "whatever", SentAt));
        Assert.Equal(E2eeMessageBinding.Mismatch, E2eeMessageBindingCheck.Check(unbound, null, SentAt));
    }

    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };
}
