using System.Globalization;
using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using Inferno.Client.Localization;
using Inferno.Shared.Contracts;

namespace Inferno.Client.Models;

public sealed class AdminRoomItemViewModel(ChannelDto channel, ICommand deleteCommand)
{
    public Guid Id { get; } = channel.Id;
    public string Name { get; } = channel.Name;
    public string Topic { get; } = channel.Topic;
    public bool IsDefault { get; } = channel.IsDefault;
    public string Meta { get; } = AppLocalization.Format("Position {0}", channel.Position + 1) +
        (channel.IsDefault ? AppLocalization.Translate(" · Standardraum") : string.Empty);
    public ICommand DeleteCommand { get; } = deleteCommand;
}

public sealed class InviteItemViewModel(InviteDto invite, ICommand revokeCommand)
{
    public Guid Id { get; } = invite.Id;
    public string Uses { get; } = AppLocalization.Format("{0} / {1} verwendet", invite.Uses, invite.MaxUses);
    public string Created { get; } = invite.CreatedAt.ToLocalTime().ToString("dd.MM.yyyy", CultureInfo.CurrentCulture);
    public string Expires { get; } = invite.ExpiresAt.ToLocalTime().ToString("dd.MM.yyyy", CultureInfo.CurrentCulture);
    public string ExpiresLabel => AppLocalization.Format("Gültig bis {0}", Expires);
    public string CreatedBy { get; } = invite.CreatedByName;
    public string CreatedByLabel => AppLocalization.Format("Erstellt von {0}", CreatedBy);
    public bool IsActive { get; } = invite.IsActive;
    public bool CanRevoke => invite.IsActive;
    public ICommand RevokeCommand { get; } = revokeCommand;
    public string Status => IsActive
        ? AppLocalization.Translate("Aktiv")
        : AppLocalization.Translate("Inaktiv");
}

public sealed record AdminRoleOption(string Value, string Label)
{
    public override string ToString() => Label;
}

public static class AdminRoles
{
    public static readonly IReadOnlyList<AdminRoleOption> All =
    [
        new("member", AppLocalization.Translate("Mitglied")),
        new("moderator", AppLocalization.Translate("Moderator")),
        new("admin", AppLocalization.Translate("Admin"))
    ];

    public static AdminRoleOption For(string? role) =>
        All.FirstOrDefault(option => string.Equals(option.Value, role, StringComparison.Ordinal))
        ?? All[0];
}

public partial class AdminUserItemViewModel : ObservableObject
{
    private readonly Guid _actorId;

    public AdminUserItemViewModel(AdminUserDto user, Guid actorId, string actorRole)
    {
        Id = user.Id;
        Username = user.Username;
        DisplayName = user.DisplayName;
        _actorId = actorId;
        Role = user.Role;
        Accent = user.Accent;
        IsOnline = user.IsOnline;
        MutedUntil = user.MutedUntil;
        IsBanned = user.IsBanned;
        BanReason = user.BanReason;
        CreatedAt = user.CreatedAt;
        LastSeenAt = user.LastSeenAt;
        SelectedRole = AdminRoles.For(user.Role);
        RoleOptions = AdminRoles.All;

        var actorIsAdmin = Inferno.Shared.InfernoRoles.IsAdmin(actorRole);
        var actorCanModerate = Inferno.Shared.InfernoRoles.CanModerate(actorRole);
        var targetIsAdmin = Inferno.Shared.InfernoRoles.IsAdmin(user.Role);
        var targetIsModerator = Inferno.Shared.InfernoRoles.IsModerator(user.Role);
        var self = user.Id == actorId;

        IsSelf = self;
        CanManageRole = actorIsAdmin && !self;
        CanMuteOrKick = actorCanModerate && !self && !targetIsAdmin && (actorIsAdmin || !targetIsModerator);
        CanBan = actorIsAdmin && !self && !targetIsAdmin;
        CanResetPassword = actorIsAdmin && !self && !targetIsAdmin;
    }

    public Guid Id { get; }
    public string Username { get; }
    public string DisplayName { get; }
    public string Accent { get; }
    public DateTimeOffset CreatedAt { get; }
    public DateTimeOffset LastSeenAt { get; }
    public bool IsSelf { get; }
    public bool CanManageRole { get; }
    public bool CanMuteOrKick { get; }
    public bool CanBan { get; }
    public bool CanResetPassword { get; }
    public IReadOnlyList<AdminRoleOption> RoleOptions { get; }

    [ObservableProperty]
    public partial string Role { get; set; }

    [ObservableProperty]
    public partial AdminRoleOption? SelectedRole { get; set; }

    [ObservableProperty]
    public partial bool IsOnline { get; set; }

    [ObservableProperty]
    public partial DateTimeOffset? MutedUntil { get; set; }

    [ObservableProperty]
    public partial bool IsBanned { get; set; }

    [ObservableProperty]
    public partial string? BanReason { get; set; }

    public ICommand? ApplyRoleCommand { get; set; }
    public ICommand? MuteCommand { get; set; }
    public ICommand? KickCommand { get; set; }
    public ICommand? BanCommand { get; set; }
    public ICommand? ResetPasswordCommand { get; set; }

    public bool IsAdmin => Inferno.Shared.InfernoRoles.IsAdmin(Role);
    public bool IsModerator => Inferno.Shared.InfernoRoles.IsModerator(Role);
    public bool IsMuted => MutedUntil > DateTimeOffset.UtcNow;
    public string RoleLabel => AdminRoles.For(Role).Label;
    public string MemberSince => AppLocalization.Format("Dabei seit {0}", CreatedAt.ToLocalTime().ToString("dd.MM.yyyy"));
    public string PresenceLabel => AppLocalization.Translate(IsOnline ? "Online" : "Offline");
    public string LastSeenLabel => AppLocalization.Format(
        "Zuletzt {0}", LastSeenAt.ToLocalTime().ToString("dd.MM. HH:mm"));
    public string MuteActionLabel => AppLocalization.Translate(IsMuted ? "Stummschaltung aufheben" : "30 Min. stumm");
    public string BanActionLabel => AppLocalization.Translate(IsBanned ? "Entsperren" : "Sperren");
    public string ModerationState
    {
        get
        {
            if (IsBanned)
            {
                return string.IsNullOrWhiteSpace(BanReason)
                    ? AppLocalization.Translate("Gesperrt")
                    : AppLocalization.Format("Gesperrt · {0}", BanReason);
            }

            if (IsMuted)
            {
                return AppLocalization.Format("Stumm bis {0}", MutedUntil!.Value.ToLocalTime().ToString("HH:mm"));
            }

            return PresenceLabel;
        }
    }

    public void Update(AdminUserDto user)
    {
        Role = user.Role;
        SelectedRole = AdminRoles.For(user.Role);
        IsOnline = user.IsOnline;
        MutedUntil = user.MutedUntil;
        IsBanned = user.IsBanned;
        BanReason = user.BanReason;
        OnPropertyChanged(nameof(IsMuted));
        OnPropertyChanged(nameof(IsAdmin));
        OnPropertyChanged(nameof(IsModerator));
        OnPropertyChanged(nameof(RoleLabel));
        OnPropertyChanged(nameof(MuteActionLabel));
        OnPropertyChanged(nameof(BanActionLabel));
        OnPropertyChanged(nameof(ModerationState));
    }

    partial void OnRoleChanged(string value)
    {
        OnPropertyChanged(nameof(IsAdmin));
        OnPropertyChanged(nameof(IsModerator));
        OnPropertyChanged(nameof(RoleLabel));
    }

    partial void OnIsOnlineChanged(bool value) => OnPropertyChanged(nameof(ModerationState));

    partial void OnMutedUntilChanged(DateTimeOffset? value)
    {
        OnPropertyChanged(nameof(IsMuted));
        OnPropertyChanged(nameof(MuteActionLabel));
        OnPropertyChanged(nameof(ModerationState));
    }

    partial void OnIsBannedChanged(bool value)
    {
        OnPropertyChanged(nameof(BanActionLabel));
        OnPropertyChanged(nameof(ModerationState));
    }
}

public sealed class ModerationLogItemViewModel
{
    public ModerationLogItemViewModel(ModerationLogDto log)
    {
        Id = log.Id;
        ActorName = log.ActorName;
        TargetName = log.TargetName;
        CreatedAt = log.CreatedAt.ToLocalTime();
        Reason = log.Reason;
        Action = log.Action;
        ActionLabel = log.Action switch
        {
            "role_changed" => AppLocalization.Format("Rolle geändert: {0}", RoleLabel(log.Role)),
            "muted" => AppLocalization.Translate("Stummgeschaltet"),
            "unmuted" => AppLocalization.Translate("Stummschaltung aufgehoben"),
            "kicked" => AppLocalization.Translate("Vom Server gekickt"),
            "banned" => AppLocalization.Translate("Gesperrt"),
            "unbanned" => AppLocalization.Translate("Entsperrt"),
            "password_reset" => AppLocalization.Translate("Passwort zurückgesetzt"),
            "password_and_2fa_reset" => AppLocalization.Translate("Passwort und Zwei-Faktor-Anmeldung zurückgesetzt"),
            _ => log.Action
        };
        Summary = $"{ActorName} → {TargetName}";
        Timestamp = CreatedAt.ToString("dd.MM.yyyy HH:mm");
        Expires = log.ExpiresAt is { } expires
            ? AppLocalization.Format("bis {0}", expires.ToLocalTime().ToString("dd.MM. HH:mm"))
            : string.Empty;
    }

    public Guid Id { get; }
    public string ActorName { get; }
    public string TargetName { get; }
    public string Action { get; }
    public string ActionLabel { get; }
    public string Summary { get; }
    public string Timestamp { get; }
    public string? Reason { get; }
    public string? Expires { get; }
    public bool HasReason => !string.IsNullOrWhiteSpace(Reason);
    public DateTimeOffset CreatedAt { get; }

    private static string RoleLabel(string? role) => role switch
    {
        "admin" => AppLocalization.Translate("Admin"),
        "moderator" => AppLocalization.Translate("Moderator"),
        "member" => AppLocalization.Translate("Mitglied"),
        _ => role ?? "—"
    };
}

public sealed partial class ChannelMemberItemViewModel : ObservableObject
{
    public ChannelMemberItemViewModel(ChannelMemberDto member)
    {
        UserId = member.UserId;
        Username = member.Username;
        DisplayName = member.DisplayName;
        Accent = member.Accent;
        Role = member.Role;
        IsOnline = member.IsOnline;
        IsOwner = member.IsOwner;
        Joined = member.JoinedAt.ToLocalTime().ToString("dd.MM.yyyy");
        JoinedLabel = AppLocalization.Format("seit {0}", Joined);
    }

    public Guid UserId { get; }
    public string Username { get; }
    public string DisplayName { get; }
    public string Accent { get; }
    public string Role { get; }
    public string Joined { get; }
    public string JoinedLabel { get; }
    public bool IsOwner { get; }
    public bool IsOnline { get; }
    public ICommand? RemoveCommand { get; set; }
    public bool CanRemove { get; set; }

    /// <summary>
    /// The room's signed list does not make this member one: added without
    /// the code (by the server, or the list could not be signed), or removed
    /// before. Gets no copies until the owner admits them.
    /// </summary>
    public bool AwaitsAdmission { get; set; }

    public ICommand? AdmitCommand { get; set; }
}

/// <summary>A database snapshot listed in the server administration.</summary>
public sealed class DatabaseBackupItemViewModel(DatabaseBackupDto backup)
{
    public string FileName { get; } = backup.FileName;
    public string CreatedLabel { get; } = backup.CreatedAt.ToLocalTime().ToString("g", CultureInfo.CurrentCulture);
    public string SizeLabel { get; } = FormatSize(backup.SizeBytes);
    public string Summary => $"{CreatedLabel} · {SizeLabel}";

    internal static string FormatSize(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => string.Create(CultureInfo.CurrentCulture, $"{bytes / 1024d:0.#} KB"),
        < 1024L * 1024 * 1024 => string.Create(CultureInfo.CurrentCulture, $"{bytes / (1024d * 1024d):0.#} MB"),
        // Free space on a data volume, and the relay's bytes after a while.
        _ => string.Create(CultureInfo.CurrentCulture, $"{bytes / (1024d * 1024d * 1024d):0.#} GB")
    };
}
