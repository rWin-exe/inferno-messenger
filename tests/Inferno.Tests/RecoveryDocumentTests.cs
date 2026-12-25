using System.Text;
using Inferno.Client.Services;
using Inferno.Shared.Crypto;
using Xunit;

namespace Inferno.Tests;

/// <summary>
/// The record of the recovery key every device of the account reads: the
/// newer key wins on every device alike, and "kept" belongs to the key.
/// </summary>
public sealed class RecoveryDocumentTests
{
    private static readonly DateTimeOffset Noon = new(2026, 12, 14, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void The_newer_key_wins_and_a_tie_is_decided_alike_everywhere()
    {
        var old = new RecoveryKeyState(AccountVaultCrypto.NewRecoveryKey(), Noon, RecoveryKeyReason.Created, Kept: true);
        var renewed = new RecoveryKeyState(AccountVaultCrypto.NewRecoveryKey(), Noon.AddSeconds(1), RecoveryKeyReason.DeviceRemoved, Kept: false);

        Assert.Equal(renewed, RecoveryDocument.Newer(old, renewed));
        Assert.Equal(renewed, RecoveryDocument.Newer(renewed, old));

        var other = old with { Key = AccountVaultCrypto.NewRecoveryKey(), Kept = false };
        var expected = string.CompareOrdinal(old.Key, other.Key) > 0 ? old : other;
        Assert.Equal(expected, RecoveryDocument.Newer(old, other));
        Assert.Equal(expected, RecoveryDocument.Newer(other, old));
    }

    [Fact]
    public void Kept_belongs_to_the_key()
    {
        var key = AccountVaultCrypto.NewRecoveryKey();
        var shown = new RecoveryKeyState(key, Noon, RecoveryKeyReason.Renewed, Kept: false);
        var kept = shown with { Kept = true };

        // Kept on one device is kept for the same key, whichever is newer.
        Assert.True(RecoveryDocument.Newer(shown, kept).Kept);
        Assert.True(RecoveryDocument.Newer(kept, shown).Kept);
        Assert.True(RecoveryDocument.Newer(shown with { At = Noon.AddHours(1) }, kept with { At = DateTimeOffset.MinValue }).Kept);

        // A new key is not kept because the old one was.
        var renewed = new RecoveryKeyState(AccountVaultCrypto.NewRecoveryKey(), Noon.AddHours(1), RecoveryKeyReason.DeviceRemoved, Kept: false);
        Assert.False(RecoveryDocument.Newer(kept, renewed).Kept);
    }

    [Fact]
    public void The_document_keeps_what_it_holds_and_refuses_anything_else()
    {
        var state = new RecoveryKeyState(
            AccountVaultCrypto.NewRecoveryKey(), Noon.AddTicks(1234567).ToOffset(TimeSpan.FromHours(1)), RecoveryKeyReason.IdentityRenewed, Kept: true);

        var json = RecoveryDocument.Serialize(state);
        var read = RecoveryDocument.TryParse(json);

        Assert.NotNull(read);
        Assert.True(RecoveryDocument.SameAs(state, read));
        Assert.Equal(json, RecoveryDocument.Serialize(read));

        var text = Encoding.UTF8.GetString(json);
        Assert.Null(RecoveryDocument.TryParse(Encoding.UTF8.GetBytes(text.Replace("\"v\":1", "\"v\":2", StringComparison.Ordinal))));
        Assert.Null(RecoveryDocument.TryParse(Encoding.UTF8.GetBytes(text.Replace(state.Key, state.Key.ToLowerInvariant(), StringComparison.Ordinal))));
        Assert.Null(RecoveryDocument.TryParse(Encoding.UTF8.GetBytes(text.Replace(state.Key, "ABCD-EFGH", StringComparison.Ordinal))));
        Assert.Null(RecoveryDocument.TryParse(Encoding.UTF8.GetBytes(text.Replace("\"reason\":3", "\"reason\":9", StringComparison.Ordinal))));
        Assert.Null(RecoveryDocument.TryParse("{\"v\":1}"u8));
        Assert.Null(RecoveryDocument.TryParse("not json"u8));
    }
}
