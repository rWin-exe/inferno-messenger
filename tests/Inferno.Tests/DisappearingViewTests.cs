using Inferno.Client.Models;
using Inferno.Client.ViewModels;
using Inferno.Shared;
using Inferno.Shared.Contracts;
using Inferno.Shared.Crypto;
using Xunit;

namespace Inferno.Tests;

public sealed class DisappearingViewTests
{
    private static readonly Guid Me = Guid.NewGuid();
    private static readonly Guid Bert = Guid.NewGuid();
    private const string Nonce = "nonce-1";

    private static MessageViewModel Encrypted(DateTimeOffset sentAt, DateTimeOffset? serverExpiresAt) =>
        new(
            new WhisperMessageDto(Guid.NewGuid(), Guid.NewGuid(), Bert, "Bert", "#00ff00", InfernoRoles.Member, "{}",
                sentAt, null, Nonce, ExpiresAt: serverExpiresAt),
            "geheim",
            Me,
            false,
            Nonce);

    [Fact]
    public void A_message_disappears_at_the_earlier_of_server_and_signed_time()
    {
        var sent = DateTimeOffset.UtcNow.AddMinutes(-1);
        var message = Encrypted(sent, sent.AddDays(1));
        Assert.True(message.IsDisappearing);
        Assert.Equal(sent.AddDays(1), message.ExpiresAt);

        // The sender signed one hour: that holds, whatever the server says.
        message.SignedPayload = new E2eeWhisperPayload(
            "geheim", Nonce: Nonce, SentAtUnixMs: sent.ToUnixTimeMilliseconds(), ExpiresInSeconds: 3600);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(sent.ToUnixTimeMilliseconds()).AddHours(1), message.ExpiresAt);
        Assert.False(message.IsExpiredAt(sent.AddMinutes(59)));
        Assert.True(message.IsExpiredAt(sent.AddHours(1).AddSeconds(1)));
        Assert.NotEmpty(message.ExpiryLabel);
    }

    [Fact]
    public void A_signed_timer_counts_without_the_server_and_none_means_it_stays()
    {
        var sent = DateTimeOffset.UtcNow;
        var signedOnly = Encrypted(sent, null);
        Assert.False(signedOnly.IsDisappearing);
        signedOnly.SignedPayload = new E2eeWhisperPayload(
            "geheim", Nonce: Nonce, SentAtUnixMs: sent.ToUnixTimeMilliseconds(), ExpiresInSeconds: 300);
        Assert.True(signedOnly.IsDisappearing);

        var lasting = Encrypted(sent, null);
        lasting.SignedPayload = new E2eeWhisperPayload("geheim", Nonce: Nonce, SentAtUnixMs: sent.ToUnixTimeMilliseconds());
        Assert.False(lasting.IsDisappearing);
        Assert.False(lasting.IsExpiredAt(sent.AddYears(1)));

        // An edit keeps the timer and the send time it started from.
        var edited = new E2eeWhisperPayload(
                "geheim", Nonce: Nonce, SentAtUnixMs: sent.ToUnixTimeMilliseconds(), ExpiresInSeconds: 300)
            .EditedTo("neu", sent.AddMinutes(2));
        Assert.Equal(300, edited.ExpiresInSeconds);
        Assert.Equal(sent.ToUnixTimeMilliseconds(), edited.SentAtUnixMs);
    }

    [Fact]
    public void Timer_labels_read_like_the_menu()
    {
        Assert.Equal("5 Minuten", ShellViewModel.DisappearingLabel(300));
        Assert.Equal("1 Stunde", ShellViewModel.DisappearingLabel(3600));
        Assert.Equal("1 Tag", ShellViewModel.DisappearingLabel(86_400));
        Assert.Equal("1 Woche", ShellViewModel.DisappearingLabel(7 * 86_400));
        Assert.Equal("4 Wochen", ShellViewModel.DisappearingLabel(28 * 86_400));
        Assert.All(InfernoDisappearing.Choices.Where(seconds => seconds > 0), seconds =>
            Assert.False(string.IsNullOrWhiteSpace(ShellViewModel.DisappearingLabel(seconds))));
    }

    [Fact]
    public void A_preview_goes_with_its_message()
    {
        var item = new WhisperItemViewModel(
            new WhisperConversationDto(
                Guid.NewGuid(),
                new UserSummaryDto(Bert, "bert", "Bert", InfernoRoles.Member, "#00ff00", string.Empty, true),
                null,
                null,
                DateTimeOffset.UtcNow),
            new CommunityToolkit.Mvvm.Input.RelayCommand(() => { }));
        var now = DateTimeOffset.UtcNow;

        item.UpdatePreview("bald weg", now, now.AddMinutes(5));
        Assert.Equal("bald weg", item.LastMessagePreview);

        item.ForgetExpiredPreview(now.AddMinutes(4));
        Assert.Equal("bald weg", item.LastMessagePreview);
        item.ForgetExpiredPreview(now.AddMinutes(6));
        Assert.Equal(string.Empty, item.LastMessagePreview);

        // One already gone is never shown.
        item.UpdatePreview("schon weg", now.AddMinutes(-10), now.AddMinutes(-1));
        Assert.Equal(string.Empty, item.LastMessagePreview);
    }

    [Fact]
    public void A_private_room_joined_later_starts_its_history_at_the_join()
    {
        var created = DateTimeOffset.UtcNow.AddDays(-3);
        RoomItemViewModel Room(bool isPrivate, DateTimeOffset? memberSince) => new(
            new ChannelDto(Guid.NewGuid(), "Raid Night", string.Empty, 0, false, created, isPrivate, Guid.NewGuid(),
                MemberSince: memberSince),
            new CommunityToolkit.Mvvm.Input.RelayCommand(() => { }));

        Assert.True(Room(true, created.AddDays(1)).JoinedAfterCreation);
        // The owner joins as the room is made; a public room has no membership.
        Assert.False(Room(true, created.AddSeconds(1)).JoinedAfterCreation);
        Assert.False(Room(false, null).JoinedAfterCreation);
        Assert.False(Room(true, null).JoinedAfterCreation);
    }

    [Fact]
    public void An_own_whisper_shows_as_from_you_in_the_list()
    {
        var item = new WhisperItemViewModel(
            new WhisperConversationDto(
                Guid.NewGuid(),
                new UserSummaryDto(Bert, "bert", "Bert", InfernoRoles.Member, "#00ff00", string.Empty, true),
                null,
                null,
                DateTimeOffset.UtcNow),
            new CommunityToolkit.Mvvm.Input.RelayCommand(() => { }));
        var now = DateTimeOffset.UtcNow;

        item.UpdatePreview("bis gleich\nim Voice", now, fromMe: true);
        Assert.Equal($"{Inferno.Client.Localization.AppLocalization.Translate("Du")}: bis gleich im Voice", item.LastMessagePreview);

        item.UpdatePreview("komme", now.AddSeconds(1));
        Assert.Equal("komme", item.LastMessagePreview);
    }

    [Fact]
    public void A_pasted_image_is_sent_under_a_readable_name()
    {
        var name = Inferno.Client.Views.ShellWindow.PastedImageName(new DateTime(2026, 12, 15, 12, 49, 7));

        Assert.Equal($"{Inferno.Client.Localization.AppLocalization.Translate("Bild")} 2026-12-15 12.49.07.png", name);
    }
}
