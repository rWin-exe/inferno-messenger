using Inferno.Client.Models;
using Inferno.Client.ViewModels;
using Inferno.Shared.Contracts;
using Xunit;

namespace Inferno.Tests;

/// <summary>
/// The cards security notices become in the main area: what they say, how
/// they look and what their buttons do.
/// </summary>
public sealed class SecurityNoticeCardTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;

    public static TheoryData<string, SecurityNoticeAction, SecurityNoticeAction?> Buttons => new()
    {
        { SecurityNoticeKinds.SignedIn, SecurityNoticeAction.Handled, SecurityNoticeAction.RemoveSignIn },
        { SecurityNoticeKinds.DeviceKeyAdded, SecurityNoticeAction.ConfirmDevice, SecurityNoticeAction.RemoveDevice },
        { SecurityNoticeKinds.PasskeyAdded, SecurityNoticeAction.Handled, SecurityNoticeAction.OpenPasskeys },
        { SecurityNoticeKinds.TwoFactorDisabled, SecurityNoticeAction.Handled, SecurityNoticeAction.OpenTwoFactor },
        // Changes that need the password: whoever made them knows it.
        { SecurityNoticeKinds.PasskeyRemoved, SecurityNoticeAction.Handled, SecurityNoticeAction.NotMeChangePassword },
        { SecurityNoticeKinds.TwoFactorEnabled, SecurityNoticeAction.Handled, SecurityNoticeAction.NotMeChangePassword },
        { SecurityNoticeKinds.AccountIdentityReplaced, SecurityNoticeAction.Handled, SecurityNoticeAction.NotMeChangePassword },

        // Only a confirmed device of the account removes one: nothing to ask.
        { SecurityNoticeKinds.DeviceRemoved, SecurityNoticeAction.Handled, null }
    };

    [Theory]
    [MemberData(nameof(Buttons))]
    public void Every_kind_the_owner_sees_has_a_text_and_its_buttons(
        string kind,
        SecurityNoticeAction primary,
        SecurityNoticeAction? secondary)
    {
        var card = SecurityNoticeItemViewModel.For(Notice(kind, "Laptop"), Now);

        Assert.NotNull(card);
        Assert.False(string.IsNullOrWhiteSpace(card.Text));
        Assert.Equal(primary, card.PrimaryAction);
        Assert.False(string.IsNullOrWhiteSpace(card.PrimaryLabel));
        Assert.Equal(secondary, card.SecondaryAction);
        Assert.Equal(secondary is not null, card.HasSecondary);
        Assert.Equal(secondary is not null, !string.IsNullOrWhiteSpace(card.SecondaryLabel));
        Assert.Equal(42, card.Id);
        Assert.False(card.IsLocal);
    }

    [Fact]
    public void The_buttons_say_what_they_do()
    {
        var signIn = SecurityNoticeItemViewModel.For(Notice(SecurityNoticeKinds.SignedIn), Now)!;
        Assert.Equal("Das war ich", signIn.PrimaryLabel);
        Assert.Equal("Nicht ich", signIn.SecondaryLabel);

        var device = SecurityNoticeItemViewModel.For(Notice(SecurityNoticeKinds.DeviceKeyAdded), Now)!;
        Assert.Equal("Bestätigen", device.PrimaryLabel);
        Assert.Equal("Entfernen", device.SecondaryLabel);

        var info = SecurityNoticeItemViewModel.For(Notice(SecurityNoticeKinds.DeviceRemoved), Now)!;
        Assert.Equal("OK", info.PrimaryLabel);
    }

    [Fact]
    public void A_sign_in_names_the_program_and_the_subject_is_its_session()
    {
        var session = Guid.NewGuid();
        var card = SecurityNoticeItemViewModel.For(
            new SecurityNoticeDto(7, SecurityNoticeKinds.SignedIn, Now, "curl 8.5.0", session, session),
            Now)!;

        Assert.Contains("curl 8.5.0", card.Text, StringComparison.Ordinal);
        Assert.Equal(session, card.SubjectId);
    }

    [Fact]
    public void What_asks_the_owner_is_a_warning_and_what_only_tells_is_not()
    {
        Assert.True(SecurityNoticeItemViewModel.For(Notice(SecurityNoticeKinds.SignedIn), Now)!.IsWarning);
        Assert.True(SecurityNoticeItemViewModel.For(Notice(SecurityNoticeKinds.DeviceKeyAdded), Now)!.IsWarning);
        Assert.True(SecurityNoticeItemViewModel.For(Notice(SecurityNoticeKinds.TwoFactorDisabled), Now)!.IsWarning);
        Assert.True(SecurityNoticeItemViewModel.For(Notice(SecurityNoticeKinds.TwoFactorEnabled), Now)!.IsWarning);
        Assert.False(SecurityNoticeItemViewModel.For(Notice(SecurityNoticeKinds.DeviceRemoved), Now)!.IsWarning);
    }

    [Theory]
    [InlineData(SecurityNoticeKinds.IdentityTransferAvailable)]
    [InlineData(SecurityNoticeKinds.DevicePairingMessage)]
    [InlineData("future_kind")]
    public void Signals_between_devices_and_unknown_kinds_get_no_card(string kind)
    {
        Assert.Null(SecurityNoticeItemViewModel.For(Notice(kind), Now));
    }

    [Fact]
    public void After_not_me_the_password_follow_up_leads_to_the_password_and_is_only_local()
    {
        var card = SecurityNoticeItemViewModel.PasswordFollowUp(Now);

        Assert.True(card.IsLocal);
        Assert.True(card.IsWarning);
        Assert.Equal(SecurityNoticeAction.OpenPassword, card.PrimaryAction);
        Assert.Equal(SecurityNoticeAction.Handled, card.SecondaryAction);
        Assert.Equal(SecurityNoticeItemViewModel.PasswordFollowUpKind, card.Kind);
    }

    [Fact]
    public void A_notice_this_device_caused_is_not_shown_here()
    {
        var ownSession = Guid.NewGuid();
        var ownDevice = Guid.NewGuid();
        var otherSession = Guid.NewGuid();

        Assert.True(ShellViewModel.IsOwnSecurityNotice(
            Notice(SecurityNoticeKinds.PasskeyAdded, actor: ownSession), ownSession, ownDevice));
        Assert.False(ShellViewModel.IsOwnSecurityNotice(
            Notice(SecurityNoticeKinds.PasskeyAdded, actor: otherSession), ownSession, ownDevice));
        Assert.False(ShellViewModel.IsOwnSecurityNotice(
            Notice(SecurityNoticeKinds.PasskeyAdded), ownSession, ownDevice));

        // Its own encryption key, registered in an earlier session.
        Assert.True(ShellViewModel.IsOwnSecurityNotice(
            Notice(SecurityNoticeKinds.DeviceKeyAdded, subject: ownDevice, actor: otherSession), ownSession, ownDevice));
        Assert.False(ShellViewModel.IsOwnSecurityNotice(
            Notice(SecurityNoticeKinds.DeviceKeyAdded, subject: Guid.NewGuid(), actor: otherSession), ownSession, ownDevice));
        Assert.False(ShellViewModel.IsOwnSecurityNotice(
            Notice(SecurityNoticeKinds.DeviceRemoved, subject: ownDevice, actor: otherSession), ownSession, ownDevice));
    }

    [Fact]
    public void A_new_device_is_one_card_with_its_sign_in_and_none_while_the_banner_asks_about_it()
    {
        var device = Guid.NewGuid();
        var deviceSession = Guid.NewGuid();
        var script = Guid.NewGuid();
        SecurityNoticeDto[] notices =
        [
            new(1, SecurityNoticeKinds.SignedIn, Now, "Inferno 0.1.0", deviceSession, deviceSession),
            new(2, SecurityNoticeKinds.DeviceKeyAdded, Now, "Laptop", device, deviceSession),
            new(3, SecurityNoticeKinds.SignedIn, Now, "curl 8.5.0", script, script)
        ];

        // The device's card answers its sign-in too; the script's sign-in
        // stands alone. Newest first.
        var cards = ShellViewModel.CardsFor(notices, new HashSet<Guid>());
        Assert.Equal([3L, 2L], cards.Select(card => card.Notice.Id));
        Assert.Equal([1L], cards.Single(card => card.Notice.Id == 2).Companions);
        Assert.Empty(cards.Single(card => card.Notice.Id == 3).Companions);

        // While the device waits for this one, the banner asks about it.
        var waiting = ShellViewModel.CardsFor(notices, new HashSet<Guid> { device });
        Assert.Equal([3L], waiting.Select(card => card.Notice.Id));
    }

    [Fact]
    public void The_time_is_short_for_today_and_carries_the_date_otherwise()
    {
        var now = new DateTimeOffset(2026, 12, 10, 15, 0, 0, TimeSpan.Zero);

        Assert.Equal(
            now.AddHours(-1).ToLocalTime().ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture),
            SecurityNoticeItemViewModel.TimeLabelOf(now.AddHours(-1), now));
        Assert.Equal(
            now.AddDays(-3).ToLocalTime().ToString("dd.MM. HH:mm", System.Globalization.CultureInfo.InvariantCulture),
            SecurityNoticeItemViewModel.TimeLabelOf(now.AddDays(-3), now));
    }

    private static SecurityNoticeDto Notice(string kind, string? detail = null, Guid? subject = null, Guid? actor = null) =>
        new(42, kind, Now, detail, subject ?? Guid.NewGuid(), actor);
}
