using Inferno.Client.Services;
using Inferno.Shared.Contracts;
using Inferno.Shared.Crypto;
using Xunit;

namespace Inferno.Tests;

public sealed class DeviceKeyLedgerTests
{
    [Fact]
    public void An_encrypted_message_is_shown_with_the_attachments_its_payload_names()
    {
        var own = Guid.NewGuid();
        var injected = Guid.NewGuid();
        var payload = new E2eeWhisperPayload(
            "hello",
            Files: [new E2eeFileInfo(own, "Urlaub.jpg", "key", "hash", 10)]);
        AttachmentDto[] listed =
        [
            new(own, "file.jpg", "image/jpeg", 10, "hash", DateTimeOffset.UtcNow),
            // Hung on the message by the server; nothing the sender signed.
            new(injected, "invoice.exe", "application/octet-stream", 99, "other", DateTimeOffset.UtcNow)
        ];

        var shown = Assert.Single(E2eeService.AttachmentsOf(payload, listed));

        Assert.Equal(own, shown.Id);
        Assert.Equal("Urlaub.jpg", shown.FileName);
        // Nothing can be said about a message that could not be read.
        Assert.Empty(E2eeService.AttachmentsOf(null, listed));
        Assert.Empty(E2eeService.AttachmentsOf(new E2eeWhisperPayload("text only"), listed));
    }

    [Fact]
    public void Both_sides_of_a_whisper_see_the_same_safety_number_with_one_part_per_account()
    {
        var anna = Guid.Parse("00000000-0000-0000-0000-00000000000a");
        var bert = Guid.Parse("00000000-0000-0000-0000-00000000000b");
        var annas = AccountIdentityCrypto.Generate().PublicKey;
        var berts = AccountIdentityCrypto.Generate().PublicKey;

        var seenByAnna = E2eeService.SafetyNumberOf(anna, annas, bert, berts);
        var seenByBert = E2eeService.SafetyNumberOf(bert, berts, anna, annas);
        Assert.Equal(seenByAnna, seenByBert);

        // Six groups of five digits per account.
        var parts = seenByAnna.Split("  /  ");
        Assert.Equal(2, parts.Length);
        Assert.All(parts, part => Assert.Matches(@"^\d{5}( \d{5}){5}$", part));

        // Another identity for Bert changes Bert's part only.
        var swapped = E2eeService.SafetyNumberOf(anna, annas, bert, AccountIdentityCrypto.Generate().PublicKey).Split("  /  ");
        Assert.Equal(parts[0], swapped[0]);
        Assert.NotEqual(parts[1], swapped[1]);

        // The account id is part of it: the same identity under another account differs.
        Assert.NotEqual(E2eeService.AccountFingerprintOf(anna, berts), E2eeService.AccountFingerprintOf(bert, berts));
    }

    [Fact]
    public void Files_the_server_left_out_of_an_encrypted_message_are_counted()
    {
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var third = Guid.NewGuid();
        E2eeFileInfo File(Guid id) => new(id, "a.bin", "key", "hash", 10);
        var payload = new E2eeWhisperPayload("drei Dateien", [File(first), File(second), File(third)]);
        AttachmentDto Listed(Guid id) => new(id, "attachment.bin", "application/octet-stream", 10, "hash", DateTimeOffset.UtcNow);

        Assert.Equal(0, E2eeService.MissingAttachmentCount(payload, [Listed(first), Listed(second), Listed(third)]));
        Assert.Equal(2, E2eeService.MissingAttachmentCount(payload, [Listed(first)]));
        Assert.Equal(3, E2eeService.MissingAttachmentCount(payload, null));
        Assert.Contains("2", E2eeService.MissingAttachmentsNote(payload, [Listed(third)]), StringComparison.Ordinal);
        Assert.Empty(E2eeService.MissingAttachmentsNote(payload, [Listed(first), Listed(second), Listed(third)]));

        // Nothing to compare for a message that could not be read or names no files.
        Assert.Equal(0, E2eeService.MissingAttachmentCount(null, []));
        Assert.Equal(0, E2eeService.MissingAttachmentCount(new E2eeWhisperPayload("text only"), []));
    }
}
