using System.Globalization;
using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using Inferno.Client.Localization;
using Inferno.Shared.Contracts;

namespace Inferno.Client.Models;

/// <summary>What a button of a security notice does.</summary>
public enum SecurityNoticeAction
{
    /// <summary>„Das war ich“, „OK“, „Später“: handled on every device, nothing else.</summary>
    Handled,

    /// <summary>„Nicht ich“ on a sign-in: that sign-in is removed, then the password should change.</summary>
    RemoveSignIn,

    /// <summary>„Bestätigen“ on a new device: the comparison with it starts.</summary>
    ConfirmDevice,

    /// <summary>„Entfernen“ on a new device: it is removed and signed out.</summary>
    RemoveDevice,

    /// <summary>„Nicht ich“ on a passkey: the passkeys in the settings; the notice stays until it is handled.</summary>
    OpenPasskeys,

    /// <summary>„Nicht ich“ on two-factor sign-in turned off: the settings there; the notice stays.</summary>
    OpenTwoFactor,

    /// <summary>„Passwort ändern“ after „Nicht ich“: the password fields in the settings.</summary>
    OpenPassword,

    /// <summary>
    /// „Nicht ich“ on a change that needed the password: handled, and the
    /// owner is asked to change the password now.
    /// </summary>
    NotMeChangePassword
}

/// <summary>
/// A security notice as a card at the top of the main area. It stays until
/// it is handled on one of the account's devices; its buttons say what the
/// owner can do about it.
/// </summary>
public sealed partial class SecurityNoticeItemViewModel : ObservableObject
{
    /// <summary>Kind of the card the app adds itself after „Nicht ich“: change the password now.</summary>
    public const string PasswordFollowUpKind = "password_follow_up";

    private SecurityNoticeItemViewModel(
        long id,
        string kind,
        Guid? subjectId,
        string text,
        bool isWarning,
        string timeLabel,
        (string Label, SecurityNoticeAction Action) primary,
        (string Label, SecurityNoticeAction Action)? secondary)
    {
        Id = id;
        Kind = kind;
        SubjectId = subjectId;
        Text = text;
        IsWarning = isWarning;
        TimeLabel = timeLabel;
        PrimaryLabel = primary.Label;
        PrimaryAction = primary.Action;
        SecondaryLabel = secondary?.Label;
        SecondaryAction = secondary?.Action;
    }

    /// <summary>The notice on the server; 0 for a card only this device shows.</summary>
    public long Id { get; }
    public string Kind { get; }

    /// <summary>The sign-in, device or passkey the notice is about.</summary>
    public Guid? SubjectId { get; }
    public string Text { get; }
    public bool IsWarning { get; }
    public string TimeLabel { get; }
    public string PrimaryLabel { get; }
    public SecurityNoticeAction PrimaryAction { get; }
    public string? SecondaryLabel { get; }
    public SecurityNoticeAction? SecondaryAction { get; }
    public bool HasSecondary => SecondaryAction is not null;

    /// <summary>Only on this device: not kept on the server, dismissed locally.</summary>
    public bool IsLocal => Id == 0;

    /// <summary>
    /// Notices this card answers along with itself: the sign-in that brought
    /// a new device belongs to the device's card.
    /// </summary>
    public IReadOnlyList<long> CompanionIds { get; set; } = [];

    public ICommand? PrimaryCommand { get; set; }
    public ICommand? SecondaryCommand { get; set; }

    /// <summary>A button was pressed and its request is under way.</summary>
    [ObservableProperty]
    public partial bool IsBusy { get; set; }

    /// <summary>
    /// This device may answer the notice: it is confirmed, or the card is
    /// its own. An unconfirmed one shows the notice without buttons.
    /// </summary>
    [ObservableProperty]
    public partial bool CanAct { get; set; } = true;

    /// <summary>
    /// The card for a notice, or null for a kind this version does not show:
    /// the signals between devices, and kinds of a newer server.
    /// </summary>
    /// <param name="now">The time the notice's time is shown against.</param>
    public static SecurityNoticeItemViewModel? For(SecurityNoticeDto notice, DateTimeOffset now)
    {
        var detail = string.IsNullOrWhiteSpace(notice.Detail) ? null : notice.Detail.Trim();
        var wasMe = (AppLocalization.Translate("Das war ich"), SecurityNoticeAction.Handled);
        var notMe = AppLocalization.Translate("Nicht ich");
        var ok = (AppLocalization.Translate("OK"), SecurityNoticeAction.Handled);
        Card? card = notice.Kind switch
        {
            SecurityNoticeKinds.SignedIn => new Card(
                detail is null
                    ? AppLocalization.Translate("Neue Anmeldung bei deinem Konto. Warst du das?")
                    : AppLocalization.Format("Neue Anmeldung bei deinem Konto mit „{0}“. Warst du das?", detail),
                Warning: true,
                wasMe,
                (notMe, SecurityNoticeAction.RemoveSignIn)),
            SecurityNoticeKinds.DeviceKeyAdded => new Card(
                detail is null
                    ? AppLocalization.Translate("Ein neues Gerät wurde zu deinem Konto hinzugefügt. Bestätige es nur, wenn es dir gehört.")
                    : AppLocalization.Format("Neues Gerät „{0}“ bei deinem Konto. Bestätige es nur, wenn es dir gehört.", detail),
                Warning: true,
                (AppLocalization.Translate("Bestätigen"), SecurityNoticeAction.ConfirmDevice),
                (AppLocalization.Translate("Entfernen"), SecurityNoticeAction.RemoveDevice)),
            SecurityNoticeKinds.PasskeyAdded => new Card(
                detail is null
                    ? AppLocalization.Translate("Deinem Konto wurde ein Passkey hinzugefügt. Warst du das?")
                    : AppLocalization.Format("Deinem Konto wurde der Passkey „{0}“ hinzugefügt. Warst du das?", detail),
                Warning: true,
                wasMe,
                (notMe, SecurityNoticeAction.OpenPasskeys)),
            SecurityNoticeKinds.TwoFactorDisabled => new Card(
                AppLocalization.Translate("Die Zwei-Faktor-Anmeldung wurde ausgeschaltet. Warst du das?"),
                Warning: true,
                wasMe,
                (notMe, SecurityNoticeAction.OpenTwoFactor)),
            // Each of these needs the password; whoever did it without the
            // owner knows it.
            SecurityNoticeKinds.AccountIdentityReplaced => new Card(
                AppLocalization.Translate("Die Konto-Identität wurde ersetzt. Deine Kontakte müssen die Änderung bestätigen. Warst du das?"),
                Warning: true,
                wasMe,
                (notMe, SecurityNoticeAction.NotMeChangePassword)),
            SecurityNoticeKinds.PasskeyRemoved => new Card(
                detail is null
                    ? AppLocalization.Translate("Ein Passkey wurde von deinem Konto entfernt. Warst du das?")
                    : AppLocalization.Format("Der Passkey „{0}“ wurde von deinem Konto entfernt. Warst du das?", detail),
                Warning: true,
                wasMe,
                (notMe, SecurityNoticeAction.NotMeChangePassword)),
            SecurityNoticeKinds.TwoFactorEnabled => new Card(
                AppLocalization.Translate("Die Zwei-Faktor-Anmeldung wurde eingeschaltet. Warst du das?"),
                Warning: true,
                wasMe,
                (notMe, SecurityNoticeAction.NotMeChangePassword)),
            SecurityNoticeKinds.DeviceRemoved => new Card(
                detail is null
                    ? AppLocalization.Translate("Ein Gerät wurde von deinem Konto entfernt und abgemeldet.")
                    : AppLocalization.Format("„{0}“ wurde von deinem Konto entfernt und abgemeldet.", detail),
                Warning: false,
                ok,
                null),
            _ => null
        };

        return card is { } shown
            ? new SecurityNoticeItemViewModel(
                notice.Id,
                notice.Kind,
                notice.SubjectId,
                shown.Text,
                shown.Warning,
                TimeLabelOf(notice.At, now),
                shown.Primary,
                shown.Secondary)
            : null;
    }

    /// <summary>
    /// After „Nicht ich“: whoever did it knows the password. Removing a
    /// sign-in does not keep them from signing in again.
    /// </summary>
    /// <param name="afterRemovedSignIn">The card follows the removal of a sign-in.</param>
    public static SecurityNoticeItemViewModel PasswordFollowUp(DateTimeOffset now, bool afterRemovedSignIn = true) => new(
        0,
        PasswordFollowUpKind,
        null,
        afterRemovedSignIn
            ? AppLocalization.Translate("Die Anmeldung ist entfernt. Ändere jetzt dein Passwort, sonst kann sich die Person wieder anmelden.")
            : AppLocalization.Translate("Ändere jetzt dein Passwort: Wer das getan hat, kennt es."),
        true,
        TimeLabelOf(now, now),
        (AppLocalization.Translate("Passwort ändern"), SecurityNoticeAction.OpenPassword),
        (AppLocalization.Translate("Später"), SecurityNoticeAction.Handled));

    private readonly record struct Card(
        string Text,
        bool Warning,
        (string Label, SecurityNoticeAction Action) Primary,
        (string Label, SecurityNoticeAction Action)? Secondary);

    /// <summary>The time of day for today, else the date with it: the cards stay short.</summary>
    internal static string TimeLabelOf(DateTimeOffset at, DateTimeOffset now)
    {
        var local = at.ToLocalTime();
        return local.Date == now.ToLocalTime().Date
            ? local.ToString("HH:mm", CultureInfo.InvariantCulture)
            : local.ToString("dd.MM. HH:mm", CultureInfo.InvariantCulture);
    }
}
