using Inferno.Client.Models;
using Inferno.Client.Services;
using Inferno.Shared;
using Inferno.Shared.Contracts;
using Inferno.Shared.Crypto;
using Xunit;

namespace Inferno.Tests;

/// <summary>
/// How an encrypted message shows edits: only a signed, higher revision of
/// exactly this message replaces its text, and "edited" comes from that
/// revision, not from the server.
/// </summary>
public sealed class EncryptedEditViewTests
{
    private static readonly Guid Me = Guid.NewGuid();
    private static readonly E2eeFileInfo File = new(Guid.NewGuid(), "plan.pdf", "key", "sha", 42);

    private static readonly E2eeWhisperPayload Original = new(
        "Treffen um acht",
        [File],
        Nonce: "0123456789abcdef0123456789abcdef",
        SentAtUnixMs: DateTimeOffset.UtcNow.AddMinutes(-5).ToUnixTimeMilliseconds());

    [Fact]
    public void An_edit_keeps_what_binds_it_to_the_message_and_counts_up()
    {
        var editedAt = DateTimeOffset.UtcNow;
        var first = Original.EditedTo("Treffen um neun", editedAt);
        var second = first.EditedTo("Treffen um zehn", editedAt.AddMinutes(1));

        Assert.Equal((Original.Nonce, Original.SentAtUnixMs), (first.Nonce, first.SentAtUnixMs));
        Assert.Equal(Original.Files, first.Files);
        Assert.Equal((1, editedAt.ToUnixTimeMilliseconds()), (first.Revision, first.EditedAtUnixMs));
        Assert.Equal(("Treffen um zehn", 2), (second.Text, second.Revision));
        Assert.True(second.IsMessage);

        // A text shown in place of a message is none and cannot be edited.
        Assert.False(new E2eeWhisperPayload("Nachricht kann nicht entschlüsselt werden.").IsMessage);
        Assert.Throws<E2eeException>(() => E2eeService.EditOf(new E2eeWhisperPayload("Platzhalter"), "neu"));
    }

    [Fact]
    public void Only_the_author_edits_an_encrypted_message_and_only_once_it_is_opened()
    {
        var own = Encrypted(Me, editedAtByServer: null);
        Assert.False(own.CanEdit);

        own.SignedPayload = Original;
        Assert.True(own.CanEdit);

        var someoneElses = Encrypted(Guid.NewGuid(), editedAtByServer: null, canModerate: true);
        someoneElses.SignedPayload = Original;
        Assert.False(someoneElses.CanEdit);
        Assert.True(someoneElses.CanDelete);

        // A text shown in place of the message (not opened) is no payload.
        var unopened = Encrypted(Me, editedAtByServer: null);
        unopened.SignedPayload = new E2eeWhisperPayload("Nachricht kann nicht entschlüsselt werden.");
        Assert.Null(unopened.SignedPayload);
        Assert.False(unopened.CanEdit);
    }

    [Fact]
    public void Only_a_higher_revision_replaces_the_text()
    {
        var message = Encrypted(Me, editedAtByServer: null);
        message.SignedPayload = Original;
        var first = Original.EditedTo("Treffen um neun", DateTimeOffset.UtcNow);
        var second = first.EditedTo("Treffen um zehn", DateTimeOffset.UtcNow);

        Assert.True(message.MarkEncryptedEdit(first));
        Assert.Equal("Treffen um neun", message.Content);
        Assert.True(message.MarkEncryptedEdit(second));

        // The same or an older revision (a server replaying it) changes nothing.
        Assert.False(message.MarkEncryptedEdit(second));
        Assert.False(message.MarkEncryptedEdit(first));
        Assert.False(message.MarkEncryptedEdit(Original));
        Assert.Equal("Treffen um zehn", message.Content);
        Assert.Equal(2, message.SignedPayload?.Revision);

        // Plaintext from the server never replaces the decrypted text.
        Assert.False(message.MarkEdited("vom Server", DateTimeOffset.UtcNow));
        Assert.Equal("Treffen um zehn", message.Content);
    }

    [Fact]
    public void Edited_is_shown_for_a_signed_revision_not_for_the_servers_word()
    {
        var claimed = Encrypted(Me, editedAtByServer: DateTimeOffset.UtcNow);
        claimed.SignedPayload = Original;
        Assert.Equal(string.Empty, claimed.EditedLabel);
        Assert.Null(claimed.EditedAt);

        var editedAt = DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        claimed.SignedPayload = Original.EditedTo("neu", editedAt);
        Assert.NotEqual(string.Empty, claimed.EditedLabel);
        Assert.Equal(editedAt, claimed.EditedAt);
    }

    [Fact]
    public void An_edit_waiting_for_its_message_keeps_the_highest_revision()
    {
        var edits = new PendingEdits(4);
        var id = Guid.NewGuid();
        var first = Original.EditedTo("eins", DateTimeOffset.UtcNow);
        var second = first.EditedTo("zwei", DateTimeOffset.UtcNow);

        edits.RememberEncrypted(id, second);
        edits.RememberEncrypted(id, first);
        edits.RememberEncrypted(id, Original);

        Assert.True(edits.TryGetEncrypted(id, out var kept));
        Assert.Equal("zwei", kept.Text);

        // The store stays bounded across both kinds of edits.
        for (var index = 0; index < 8; index++)
        {
            edits.RememberEncrypted(Guid.NewGuid(), first);
            edits.Remember(Guid.NewGuid(), "plain", DateTimeOffset.UtcNow);
        }

        Assert.False(edits.TryGetEncrypted(id, out _));
    }

    private static MessageViewModel Encrypted(Guid authorId, DateTimeOffset? editedAtByServer, bool canModerate = false) =>
        new(
            new MessageDto(
                Guid.NewGuid(),
                Guid.NewGuid(),
                authorId,
                "Anna",
                "#ff6600",
                InfernoRoles.Member,
                "Treffen um acht",
                DateTimeOffset.UtcNow.AddMinutes(-5),
                editedAtByServer,
                Original.Nonce,
                EncryptedContent: "{}"),
            Me,
            canModerate,
            Original.Nonce,
            isEncrypted: true);
}
