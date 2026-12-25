using System.Text.Json;
using Inferno.Client.Services;
using Inferno.Shared.Contracts;
using Inferno.Shared.Crypto;
using Xunit;

namespace Inferno.Tests;

public sealed class E2eePayloadTests
{
    [Theory]
    [InlineData('a')]
    [InlineData('ä')]
    [InlineData('я')]
    [InlineData('字')]
    public void A_Message_At_The_Length_Limit_Can_Be_Encrypted(char character)
    {
        var text = new string(character, E2eeCrypto.MaxPlaintextLength);

        Assert.Equal(text, RoundTrip(new E2eeWhisperPayload(text, Nonce: "nonce-1", SentAtUnixMs: 1)).Text);
    }

    [Fact]
    public void Emoji_Do_Not_Use_Up_The_Limit_Several_Times_Over()
    {
        // 500 emoji are 1000 UTF-16 units; escaped as \uXXXX they were 6000.
        var text = string.Concat(Enumerable.Repeat("🔥", 500));

        Assert.Equal(text, RoundTrip(new E2eeWhisperPayload(text, Nonce: "nonce-1", SentAtUnixMs: 1)).Text);
    }

    [Fact]
    public void A_Message_With_The_Maximum_Number_Of_Attachments_Can_Be_Encrypted()
    {
        var files = Enumerable.Range(0, 8).Select(index => FileInfo(Guid.NewGuid(), $"Urlaubsfoto-{index}.jpeg")).ToArray();
        var payload = new E2eeWhisperPayload(
            new string('ä', 500),
            Files: files,
            Nonce: "nonce-1",
            SentAtUnixMs: 1);

        var decrypted = RoundTrip(payload);

        Assert.Equal(8, decrypted.Files!.Count);
        Assert.Equal(files[7].Key, decrypted.Files[7].Key);
    }

    [Fact]
    public void The_Payload_Is_Compact_And_Names_Its_Message()
    {
        var json = E2eeService.SerializePayload(new E2eeWhisperPayload("Grüße", Nonce: "n", SentAtUnixMs: 5));

        Assert.Contains("Grüße", json, StringComparison.Ordinal);
        Assert.DoesNotContain("\n", json, StringComparison.Ordinal);

        var parsed = JsonSerializer.Deserialize<E2eeWhisperPayload>(
            json,
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
        Assert.Equal("Grüße", parsed.Text);
        Assert.Equal("n", parsed.Nonce);
        Assert.Equal(5, parsed.SentAtUnixMs);
    }

    [Fact]
    public void Only_File_Keys_Of_The_Messages_Own_Attachments_Are_Taken()
    {
        var own = Guid.NewGuid();
        var foreign = Guid.NewGuid();
        var attachments = new[] { new AttachmentDto(own, "attachment.bin", "application/octet-stream", 1, "00", DateTimeOffset.UtcNow) };

        // The payload also names an attachment of another message, with a key of the sender's choosing.
        var payload = new E2eeWhisperPayload(
            "Schau mal",
            Files: [FileInfo(own, "eigen.txt"), FileInfo(foreign, "fremd.txt")]);

        var taken = Assert.Single(E2eeService.FilesOfMessage(payload, attachments));
        Assert.Equal(own, taken.AttachmentId);
        Assert.Empty(E2eeService.FilesOfMessage(payload, null));
    }

    [Fact]
    public void A_Payload_With_Empty_File_Entries_Is_Handled()
    {
        var own = Guid.NewGuid();
        var attachments = new[] { new AttachmentDto(own, "attachment.bin", "application/octet-stream", 1, "00", DateTimeOffset.UtcNow) };
        var payload = JsonSerializer.Deserialize<E2eeWhisperPayload>(
            $$"""{"Text":"x","Files":[null,{"AttachmentId":"{{own}}","FileName":"a.txt","Key":"k","Nonce":"n","Tag":"t","Sha256":"s","Size":1}]}""")!;

        Assert.Equal(own, Assert.Single(E2eeService.FilesOfMessage(payload, attachments)).AttachmentId);
    }

    [Fact]
    public void A_Revoked_Device_Is_Only_Trusted_For_What_It_Sent_Before()
    {
        var revokedAt = new DateTimeOffset(2026, 11, 17, 12, 0, 0, TimeSpan.Zero);
        var active = new DeviceKeyDto(Guid.NewGuid(), "Laptop", "pub", "sig", "kem", "identity", revokedAt.AddDays(-30), revokedAt);
        var revoked = active with { RevokedAt = revokedAt };

        Assert.False(E2eeService.IsSentAfterRevocation(active, revokedAt.AddDays(1)));
        Assert.False(E2eeService.IsSentAfterRevocation(revoked, revokedAt.AddMinutes(-1)));
        Assert.True(E2eeService.IsSentAfterRevocation(revoked, revokedAt.AddMinutes(1)));
    }

    private static E2eeFileInfo FileInfo(Guid attachmentId, string name) => new(
        attachmentId,
        name,
        Convert.ToBase64String(new byte[32]),
        new string('a', 64),
        26_214_400);

    /// <summary>Seals under a sender key and opens it again, as a recipient device does.</summary>
    private static E2eeWhisperPayload RoundTrip(E2eeWhisperPayload payload)
    {
        var signing = E2eeCrypto.GenerateSigningKeyPair();
        var conversationId = Guid.NewGuid();
        var senderId = Guid.NewGuid();
        var senderDeviceId = Guid.NewGuid();
        var context = new E2eeSenderKeyContext(conversationId, senderId, senderDeviceId, Guid.NewGuid(), "whisper");
        var chainKey = E2eeV2Crypto.NewChainKey();

        var envelope = E2eeV2Crypto.Encrypt(
            E2eeService.SerializePayload(payload), context, signing.PrivateKey, chainKey, 0);

        var plaintext = E2eeV2Crypto.TryDecrypt(
            envelope, conversationId, senderId, senderDeviceId, signing.PublicKey, chainKey, "whisper");
        Assert.NotNull(plaintext);
        return JsonSerializer.Deserialize<E2eeWhisperPayload>(plaintext)!;
    }
}
