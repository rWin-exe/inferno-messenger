using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Inferno.Client.Localization;
using Inferno.Client.Models;
using Inferno.Client.Services;
using Inferno.Shared;
using Inferno.Shared.Contracts;

namespace Inferno.Client.ViewModels;

public partial class AdminViewModel(
    InfernoApiClient api,
    AppSession session,
    DialogService dialogs,
    ClipboardService clipboard,
    ServerHealthViewModel serverHealth) : ViewModelBase
{
    public IReadOnlyList<int> InviteDayOptions { get; } = [1, 7, 14, 30, 90];
    public IReadOnlyList<int> InviteUseOptions { get; } = [1, 3, 5, 10, 25, 100];

    [ObservableProperty]
    public partial ObservableCollection<AdminRoomItemViewModel> Rooms { get; set; } = [];

    [ObservableProperty]
    public partial ObservableCollection<InviteItemViewModel> Invites { get; set; } = [];

    [ObservableProperty]
    public partial ObservableCollection<AdminUserItemViewModel> Users { get; set; } = [];

    [ObservableProperty]
    public partial ObservableCollection<ModerationLogItemViewModel> ModerationLog { get; set; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasBackups))]
    public partial ObservableCollection<DatabaseBackupItemViewModel> Backups { get; set; } = [];

    [ObservableProperty]
    public partial string NewRoomName { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string NewRoomTopic { get; set; } = string.Empty;

    [ObservableProperty]
    public partial int InviteDays { get; set; } = 7;

    [ObservableProperty]
    public partial int InviteUses { get; set; } = 5;

    [ObservableProperty]
    public partial string? NewInviteCode { get; set; }

    /// <summary>
    /// The new invitation in one line (server, its key and the code) for the
    /// sign-in screen to paste or scan; null if this device has no pin.
    /// </summary>
    [ObservableProperty]
    public partial string? NewInviteLink { get; set; }

    [ObservableProperty]
    public partial bool IsBusy { get; set; }

    [ObservableProperty]
    public partial string? ErrorMessage { get; set; }

    [ObservableProperty]
    public partial string? StatusMessage { get; set; }

    [ObservableProperty]
    public partial int OnlineUsers { get; set; }

    [ObservableProperty]
    public partial int RoomCount { get; set; }

    [ObservableProperty]
    public partial int VoiceSessions { get; set; }

    [ObservableProperty]
    public partial string UptimeLabel { get; set; } = "—";

    /// <summary>
    /// What the voice relay has handled since the server started; null for
    /// moderators and for a server that does not report it.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasVoiceRelayStats))]
    public partial string? VoiceRelayText { get; set; }

    public event Action? CloseRequested;

    /// <summary>"Serverzustand" at the top: what goes wrong on the server (administrators only).</summary>
    public ServerHealthViewModel ServerHealth { get; } = serverHealth;

    public bool IsAdmin => InfernoRoles.IsAdmin(session.User?.Role);
    public bool CanModerate => InfernoRoles.CanModerate(session.User?.Role);
    public string Title => AppLocalization.Translate(IsAdmin ? "Serververwaltung" : "Moderation");
    public string Subtitle => AppLocalization.Translate(IsAdmin
        ? "Räume, Einladungen, Mitglieder und Voice an einem Ort."
        : "Mitglieder verwalten, Stimmen zur Ruhe bringen, Gemeinschaft schützen.");
    public bool HasError => !string.IsNullOrWhiteSpace(ErrorMessage);
    public bool HasStatus => !string.IsNullOrWhiteSpace(StatusMessage);
    public bool HasNewInvite => !string.IsNullOrWhiteSpace(NewInviteCode);
    public bool HasNewInviteLink => !string.IsNullOrWhiteSpace(NewInviteLink);
    public bool HasBackups => Backups.Count > 0;
    public string UptimeText => AppLocalization.Format("Server läuft seit {0}", UptimeLabel);
    public bool HasVoiceRelayStats => VoiceRelayText is not null;

    public async Task InitializeAsync()
    {
        // On mobile this view model lives as long as the sign-in: the last
        // temporary password or invite code must not greet whoever opens
        // the page next.
        StatusMessage = null;
        NewInviteCode = null;
        NewInviteLink = null;

        if (!CanModerate)
        {
            ErrorMessage = AppLocalization.Translate("Du hast keine Berechtigung für die Moderation.");
            return;
        }

        await RefreshAllAsync();
    }

    [RelayCommand]
    private async Task CreateRoomAsync()
    {
        if (IsBusy || !IsAdmin)
        {
            return;
        }

        ErrorMessage = null;
        StatusMessage = null;

        if (string.IsNullOrWhiteSpace(NewRoomName))
        {
            ErrorMessage = AppLocalization.Translate("Bitte gib einen Raumnamen ein.");
            return;
        }

        IsBusy = true;
        try
        {
            var channel = await api.CreateChannelAsync(new CreateChannelRequest(NewRoomName.Trim(), NewRoomTopic.Trim()));
            NewRoomName = string.Empty;
            NewRoomTopic = string.Empty;
            await RefreshRoomsAsync();
            StatusMessage = AppLocalization.Format("Raum „{0}“ wurde erstellt.", channel.Name);
        }
        catch (Exception exception)
        {
            ErrorMessage = ErrorMessages.For(exception);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task CreateInviteAsync()
    {
        if (IsBusy || !IsAdmin)
        {
            return;
        }

        ErrorMessage = null;
        StatusMessage = null;
        IsBusy = true;

        try
        {
            var invite = await api.CreateInviteAsync(new CreateInviteRequest(InviteDays, InviteUses));
            NewInviteLink = InviteLink.For(session.ServerUri, session.CertificateFingerprint, invite.Code ?? string.Empty)?.ToText();
            NewInviteCode = invite.Code;
            await RefreshInvitesAsync();
            StatusMessage = AppLocalization.Translate("Einladung erstellt. Sie wird nur jetzt angezeigt.");
        }
        catch (Exception exception)
        {
            ErrorMessage = ErrorMessages.For(exception);
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>Copies the invitation: the whole line where there is one, else the code.</summary>
    [RelayCommand]
    private async Task CopyNewInviteAsync()
    {
        var text = NewInviteLink ?? NewInviteCode;
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        if (await clipboard.SetTextAsync(text))
        {
            StatusMessage = AppLocalization.Translate("Einladung kopiert.");
        }
        else
        {
            ErrorMessage = AppLocalization.Translate("Die Einladung konnte nicht kopiert werden.");
        }
    }

    [RelayCommand]
    private void Close() => CloseRequested?.Invoke();

    private async Task RefreshAllAsync()
    {
        IsBusy = true;
        ErrorMessage = null;
        try
        {
            var tasks = new List<Task> { RefreshStatsAsync(), RefreshUsersAsync() };
            if (IsAdmin)
            {
                tasks.Add(ServerHealth.RefreshAsync());
                tasks.Add(RefreshRoomsAsync());
                tasks.Add(RefreshInvitesAsync());
                tasks.Add(RefreshModerationLogAsync());
                tasks.Add(RefreshBackupsAsync());
            }

            await Task.WhenAll(tasks);
        }
        catch (Exception exception)
        {
            ErrorMessage = ErrorMessages.For(exception);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task RefreshStatsAsync()
    {
        var stats = await api.GetStatsAsync();
        OnlineUsers = stats.OnlineUsers;
        RoomCount = stats.Rooms;
        VoiceSessions = stats.VoiceSessions;
        UptimeLabel = ServerHealthViewModel.FormatUptime(stats.Uptime);
        VoiceRelayText = DescribeVoiceRelay(stats.VoiceRelay);
    }

    /// <summary>
    /// The relay's counters as one line. "Dropped" is the figure to look at
    /// when voice stays silent for someone: packets that were refused, for
    /// example from a client the relay could not validate the address of.
    /// </summary>
    internal static string? DescribeVoiceRelay(VoiceRelayStatsDto? relay) =>
        relay is null
            ? null
            : AppLocalization.Format(
                "Voice-Relay: {0} Pakete weitergeleitet ({1}), {2} verworfen",
                relay.PacketsRelayed.ToString("N0", System.Globalization.CultureInfo.CurrentCulture),
                DatabaseBackupItemViewModel.FormatSize(relay.BytesRelayed),
                relay.PacketsDropped.ToString("N0", System.Globalization.CultureInfo.CurrentCulture));

    private async Task RefreshRoomsAsync()
    {
        var channels = await api.GetChannelsAsync();
        Rooms.Clear();
        RoomCount = channels.Count;
        foreach (var channel in channels.OrderBy(channel => channel.Position))
        {
            var item = new AdminRoomItemViewModel(channel, new AsyncRelayCommand(() => DeleteRoomAsync(channel)));
            Rooms.Add(item);
        }
    }

    private async Task RefreshInvitesAsync()
    {
        var invites = await api.GetInvitesAsync();
        Invites.Clear();
        foreach (var invite in invites.OrderByDescending(invite => invite.CreatedAt))
        {
            var item = new InviteItemViewModel(invite, new AsyncRelayCommand(() => RevokeInviteAsync(invite)));
            Invites.Add(item);
        }
    }

    private async Task RefreshUsersAsync()
    {
        var users = await api.GetAdminUsersAsync();
        var actorId = session.User?.Id ?? Guid.Empty;
        var actorRole = session.User?.Role ?? InfernoRoles.Member;
        Users.Clear();

        foreach (var user in users)
        {
            var item = new AdminUserItemViewModel(user, actorId, actorRole);
            item.ApplyRoleCommand = new AsyncRelayCommand(() => ApplyRoleAsync(item));
            item.MuteCommand = new AsyncRelayCommand(() => ToggleMuteAsync(item));
            item.KickCommand = new AsyncRelayCommand(() => KickAsync(item));
            item.BanCommand = new AsyncRelayCommand(() => ToggleBanAsync(item));
            item.ResetPasswordCommand = new AsyncRelayCommand(() => ResetPasswordAsync(item));
            Users.Add(item);
        }
    }

    private async Task RefreshModerationLogAsync()
    {
        if (!IsAdmin)
        {
            ModerationLog.Clear();
            return;
        }

        var log = await api.GetModerationLogAsync();
        ModerationLog.Clear();
        foreach (var entry in log)
        {
            ModerationLog.Add(new ModerationLogItemViewModel(entry));
        }
    }

    private async Task RefreshBackupsAsync()
    {
        var backups = await api.GetDatabaseBackupsAsync();
        Backups = [.. backups.Select(backup => new DatabaseBackupItemViewModel(backup))];
    }

    [RelayCommand]
    private async Task CreateBackupAsync()
    {
        if (!IsAdmin || IsBusy)
        {
            return;
        }

        ErrorMessage = null;
        StatusMessage = null;
        IsBusy = true;
        try
        {
            var backup = await api.CreateDatabaseBackupAsync();
            await RefreshBackupsAsync();
            StatusMessage = AppLocalization.Format("Datenbank gesichert: {0}", backup.FileName);
        }
        catch (Exception exception)
        {
            ErrorMessage = ErrorMessages.For(exception);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task ApplyRoleAsync(AdminUserItemViewModel item)
    {
        if (!item.CanManageRole || item.SelectedRole is null)
        {
            return;
        }

        ErrorMessage = null;
        try
        {
            await api.SetUserRoleAsync(item.Id, item.SelectedRole.Value);
            await RefreshUsersAsync();
            await RefreshStatsAsync();
            await RefreshModerationLogAsync();
            StatusMessage = AppLocalization.Format("Rolle von {0} gespeichert.", item.DisplayName);
        }
        catch (Exception exception)
        {
            ErrorMessage = ErrorMessages.For(exception);
        }
    }

    private async Task ToggleMuteAsync(AdminUserItemViewModel item)
    {
        if (!item.CanMuteOrKick)
        {
            return;
        }

        ErrorMessage = null;
        try
        {
            if (item.IsMuted)
            {
                await api.UnmuteUserAsync(item.Id);
                StatusMessage = AppLocalization.Format("{0} ist nicht mehr stumm.", item.DisplayName);
            }
            else
            {
                var confirmed = await dialogs.ConfirmAsync(
                    AppLocalization.Translate("Mitglied stummschalten"),
                    AppLocalization.Format("{0} kann 30 Minuten lang keine Nachrichten senden und keinen Voice-Raum betreten.", item.DisplayName),
                    AppLocalization.Translate("Stummschalten"));
                if (!confirmed)
                {
                    return;
                }

                await api.MuteUserAsync(item.Id, 30, "Moderation");
                StatusMessage = AppLocalization.Format("{0} wurde für 30 Minuten stummgeschaltet.", item.DisplayName);
            }

            await RefreshUsersAsync();
            await RefreshModerationLogAsync();
        }
        catch (Exception exception)
        {
            ErrorMessage = ErrorMessages.For(exception);
        }
    }

    private async Task KickAsync(AdminUserItemViewModel item)
    {
        if (!item.CanMuteOrKick)
        {
            return;
        }

        var confirmed = await dialogs.ConfirmAsync(
            AppLocalization.Translate("Mitglied kicken"),
            AppLocalization.Format("{0} wird vom Server getrennt und kann sich danach wieder anmelden.", item.DisplayName),
            AppLocalization.Translate("Kicken"));
        if (!confirmed)
        {
            return;
        }

        ErrorMessage = null;
        try
        {
            await api.KickUserAsync(item.Id, AppLocalization.Translate("Durch die Moderation entfernt."));
            await RefreshUsersAsync();
            await RefreshStatsAsync();
            await RefreshModerationLogAsync();
            StatusMessage = AppLocalization.Format("{0} wurde vom Server getrennt.", item.DisplayName);
        }
        catch (Exception exception)
        {
            ErrorMessage = ErrorMessages.For(exception);
        }
    }

    private async Task ResetPasswordAsync(AdminUserItemViewModel item)
    {
        if (!item.CanResetPassword)
        {
            return;
        }

        var confirmed = await dialogs.ConfirmAsync(
            AppLocalization.Translate("Passwort zurücksetzen"),
            AppLocalization.Format(
                "{0} erhält ein temporäres Passwort und wird überall abgemeldet. Gib es auf einem sicheren Weg weiter; nach der Anmeldung wird ein neues Passwort verlangt.",
                item.DisplayName),
            AppLocalization.Translate("Zurücksetzen"),
            danger: true);
        if (!confirmed)
        {
            return;
        }

        // Second question: only needed when the authenticator is lost too.
        var resetTwoFactor = await dialogs.ConfirmAsync(
            AppLocalization.Translate("Auch Zwei-Faktor entfernen?"),
            AppLocalization.Format(
                "Nur nötig, wenn {0} auch keinen Zugriff mehr auf die Authenticator-App oder die Recovery-Codes hat.",
                item.DisplayName),
            AppLocalization.Translate("Zwei-Faktor-Anmeldung entfernen"),
            AppLocalization.Translate("Zwei-Faktor-Anmeldung behalten"),
            danger: true);

        ErrorMessage = null;
        try
        {
            var temporary = await api.ResetUserPasswordAsync(item.Id, resetTwoFactor);
            var copied = await clipboard.SetTextAsync(temporary);
            StatusMessage = AppLocalization.Format(
                copied
                    ? "Temporäres Passwort für {0}: {1} (in die Zwischenablage kopiert)"
                    : "Temporäres Passwort für {0}: {1}",
                item.DisplayName,
                temporary);
            await RefreshModerationLogAsync();
        }
        catch (Exception exception)
        {
            ErrorMessage = ErrorMessages.For(exception);
        }
    }

    private async Task ToggleBanAsync(AdminUserItemViewModel item)
    {
        if (!item.CanBan)
        {
            return;
        }

        var confirmTitle = AppLocalization.Translate(item.IsBanned ? "Mitglied entsperren" : "Mitglied sperren");
        var confirmText = item.IsBanned
            ? AppLocalization.Format("{0} darf wieder beitreten.", item.DisplayName)
            : AppLocalization.Format("{0} wird dauerhaft gesperrt und verliert alle Sitzungen.", item.DisplayName);
        var confirmed = await dialogs.ConfirmAsync(confirmTitle, confirmText, item.BanActionLabel, danger: !item.IsBanned);
        if (!confirmed)
        {
            return;
        }

        ErrorMessage = null;
        try
        {
            if (item.IsBanned)
            {
                await api.UnbanUserAsync(item.Id);
                StatusMessage = AppLocalization.Format("{0} wurde entsperrt.", item.DisplayName);
            }
            else
            {
                await api.BanUserAsync(item.Id, AppLocalization.Translate("Durch die Serververwaltung gesperrt."));
                StatusMessage = AppLocalization.Format("{0} wurde gesperrt.", item.DisplayName);
            }

            await RefreshUsersAsync();
            await RefreshStatsAsync();
            await RefreshModerationLogAsync();
        }
        catch (Exception exception)
        {
            ErrorMessage = ErrorMessages.For(exception);
        }
    }

    private async Task DeleteRoomAsync(ChannelDto channel)
    {
        var confirmed = await dialogs.ConfirmAsync(
            AppLocalization.Translate("Raum löschen"),
            AppLocalization.Format("„{0}“ und alle Nachrichten darin werden dauerhaft gelöscht.", channel.Name),
            AppLocalization.Translate("Raum löschen"),
            danger: true);
        if (!confirmed)
        {
            return;
        }

        ErrorMessage = null;
        try
        {
            await api.DeleteChannelAsync(channel.Id);
            await RefreshRoomsAsync();
            await RefreshStatsAsync();
            StatusMessage = AppLocalization.Format("Raum „{0}“ wurde gelöscht.", channel.Name);
        }
        catch (Exception exception)
        {
            ErrorMessage = ErrorMessages.For(exception);
        }
    }

    [RelayCommand]
    private async Task RotateAttachmentKeyAsync()
    {
        if (!IsAdmin || IsBusy)
        {
            return;
        }

        var confirmed = await dialogs.ConfirmAsync(
            AppLocalization.Translate("Anhangsschlüssel rotieren"),
            AppLocalization.Translate("Alle Anhänge werden mit einem neuen Schlüssel neu verschlüsselt. Der alte Schlüssel bleibt als Wiederherstellungsschlüssel erhalten. Uploads und Downloads funktionieren währenddessen weiter."),
            AppLocalization.Translate("Schlüssel rotieren"),
            danger: true);
        if (!confirmed)
        {
            return;
        }

        ErrorMessage = null;
        StatusMessage = null;
        IsBusy = true;
        try
        {
            var result = await api.RotateAttachmentKeyAsync();
            if (result.Failed > 0)
            {
                StatusMessage = null;
                ErrorMessage = AppLocalization.Format(
                    "{0} Dateien neu verschlüsselt, {1} ließen sich nicht lesen oder schreiben. Die Rotation ist noch nicht abgeschlossen und wird beim nächsten Lauf fortgesetzt; Details stehen im Server-Log.",
                    result.Reencrypted,
                    result.Failed);
                return;
            }

            StatusMessage = AppLocalization.Format(
                "Anhangsschlüssel rotiert: {0} Dateien neu verschlüsselt.",
                result.Reencrypted);
            if (result.Unreadable > 0)
            {
                ErrorMessage = AppLocalization.Format(
                    "{0} Dateien ließen sich mit keinem bekannten Schlüssel lesen und blieben unverändert. Details stehen im Server-Log.",
                    result.Unreadable);
            }
        }
        catch (Exception exception)
        {
            ErrorMessage = ErrorMessages.For(exception);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task RevokeInviteAsync(InviteDto invite)
    {
        var confirmed = await dialogs.ConfirmAsync(
            AppLocalization.Translate("Einladung widerrufen"),
            AppLocalization.Translate("Der Einladungscode kann danach nicht mehr verwendet werden."),
            AppLocalization.Translate("Widerrufen"),
            danger: true);
        if (!confirmed)
        {
            return;
        }

        ErrorMessage = null;
        try
        {
            await api.RevokeInviteAsync(invite.Id);
            await RefreshInvitesAsync();
            StatusMessage = AppLocalization.Translate("Die Einladung wurde widerrufen.");
        }
        catch (Exception exception)
        {
            ErrorMessage = ErrorMessages.For(exception);
        }
    }
    partial void OnErrorMessageChanged(string? value) => OnPropertyChanged(nameof(HasError));

    partial void OnStatusMessageChanged(string? value) => OnPropertyChanged(nameof(HasStatus));

    partial void OnUptimeLabelChanged(string value) => OnPropertyChanged(nameof(UptimeText));

    partial void OnNewInviteCodeChanged(string? value) => OnPropertyChanged(nameof(HasNewInvite));

    partial void OnNewInviteLinkChanged(string? value) => OnPropertyChanged(nameof(HasNewInviteLink));
}
