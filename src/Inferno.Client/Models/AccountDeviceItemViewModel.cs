using System.Globalization;
using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using Inferno.Client.Localization;
using Inferno.Shared.Contracts;

namespace Inferno.Client.Models;

/// <summary>What a row of „Geräte und Anmeldungen“ says about its device or sign-in.</summary>
public enum AccountDeviceState
{
    /// <summary>A confirmed device that is signed in.</summary>
    SignedIn,

    /// <summary>A device without an active sign-in: it can no longer do anything on the server.</summary>
    SignedOut,

    /// <summary>A signed-in device the account identity has not confirmed yet.</summary>
    AwaitingConfirmation,

    /// <summary>A sign-in that never set up encryption: a script, or an app without a key store.</summary>
    WithoutEncryption
}

/// <summary>One row of „Geräte und Anmeldungen“ in the settings.</summary>
public sealed partial class AccountDeviceItemViewModel : ObservableObject
{
    /// <param name="isCurrent">This device's own row; it is not removed here but signed out.</param>
    /// <param name="canRemoveOthers">
    /// This device is confirmed. Only a confirmed device removes others (the
    /// server refuses the rest), so a sign-in with the password alone cannot
    /// sign out the owner's devices.
    /// </param>
    /// <param name="now">The time "zuletzt aktiv" is measured against.</param>
    public AccountDeviceItemViewModel(AccountDeviceDto row, bool isCurrent, bool canRemoveOthers, DateTimeOffset now)
    {
        DeviceId = row.DeviceId;
        SessionId = row.SessionId;
        IsCurrent = isCurrent;
        CanRemove = !isCurrent && canRemoveOthers;
        State = StateOf(row);
        Name = string.IsNullOrWhiteSpace(row.Name)
            ? AppLocalization.Translate(State == AccountDeviceState.WithoutEncryption ? "Unbekanntes Programm" : "Unbenannt")
            : row.Name.Trim();
        StateText = Describe(State, isCurrent, row.SessionLastSeenAt ?? row.LastSeenAt, now);
    }

    public Guid? DeviceId { get; }
    public Guid? SessionId { get; }
    public string Name { get; }
    public bool IsCurrent { get; }
    public AccountDeviceState State { get; }
    public string StateText { get; }

    /// <summary>A row the owner should look at twice: a device nobody confirmed, a sign-in without encryption.</summary>
    public bool IsWarning => State is AccountDeviceState.AwaitingConfirmation or AccountDeviceState.WithoutEncryption;

    public bool CanRemove { get; }
    public ICommand? RemoveCommand { get; set; }

    /// <summary>
    /// The first click arms the removal, the second performs it: a removed
    /// device is signed out at once and gets no more encrypted messages.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RemoveLabel))]
    public partial bool IsConfirmingRemoval { get; set; }

    public string RemoveLabel => AppLocalization.Translate(IsConfirmingRemoval ? "Wirklich entfernen?" : "Entfernen");

    internal static AccountDeviceState StateOf(AccountDeviceDto row) =>
        row.DeviceId is null ? AccountDeviceState.WithoutEncryption
        : row.SessionId is null ? AccountDeviceState.SignedOut
        : row.IsConfirmed ? AccountDeviceState.SignedIn
        : AccountDeviceState.AwaitingConfirmation;

    private static string Describe(AccountDeviceState state, bool isCurrent, DateTimeOffset lastSeen, DateTimeOffset now) =>
        state switch
        {
            AccountDeviceState.SignedOut => AppLocalization.Translate("Abgemeldet"),
            AccountDeviceState.AwaitingConfirmation => AppLocalization.Translate("Wartet auf Bestätigung"),
            AccountDeviceState.WithoutEncryption when isCurrent => AppLocalization.Translate("Anmeldung ohne Verschlüsselung"),
            AccountDeviceState.WithoutEncryption => AppLocalization.Format(
                "Anmeldung ohne Verschlüsselung · {0}", LastActiveText(lastSeen, now)),
            _ when isCurrent => AppLocalization.Translate("Angemeldet"),
            _ => AppLocalization.Format("Angemeldet · {0}", LastActiveText(lastSeen, now))
        };

    /// <summary>„zuletzt aktiv …“: minutes for the last hour, then the time of day, then the date.</summary>
    internal static string LastActiveText(DateTimeOffset lastSeen, DateTimeOffset now)
    {
        var ago = now - lastSeen;
        if (ago < TimeSpan.FromMinutes(2))
        {
            return AppLocalization.Translate("zuletzt aktiv gerade eben");
        }

        if (ago < TimeSpan.FromHours(1))
        {
            return AppLocalization.Format("zuletzt aktiv vor {0} Min.", (int)ago.TotalMinutes);
        }

        var day = lastSeen.ToLocalTime().Date;
        var today = now.ToLocalTime().Date;
        var time = lastSeen.ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture);
        return day == today ? AppLocalization.Format("zuletzt aktiv heute um {0}", time)
            : day == today.AddDays(-1) ? AppLocalization.Format("zuletzt aktiv gestern um {0}", time)
            : AppLocalization.Format("zuletzt aktiv am {0}", lastSeen.ToLocalTime().ToString("dd.MM.yyyy", CultureInfo.InvariantCulture));
    }
}
