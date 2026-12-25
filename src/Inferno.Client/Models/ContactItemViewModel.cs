using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using Inferno.Client.Localization;
using Inferno.Client.Services;
using Inferno.Shared;
using Inferno.Shared.Contracts;

namespace Inferno.Client.Models;

public partial class ContactItemViewModel : ObservableObject
{
    public ContactItemViewModel(
        ContactDto contact,
        ICommand whisperCommand,
        ICommand removeCommand)
    {
        UserId = contact.User.Id;
        Username = contact.User.Username;
        DisplayName = contact.User.DisplayName;
        Accent = contact.User.Accent;
        Role = contact.User.Role;
        Status = contact.User.Status;
        IsOnline = contact.User.IsOnline;
        AddedAt = contact.AddedAt;
        WhisperCommand = whisperCommand;
        RemoveCommand = removeCommand;
    }

    public Guid UserId { get; }
    public string Username { get; private set; }
    public string DisplayName { get; private set; }
    public string Accent { get; private set; }
    public string Role { get; private set; }
    public string Status { get; private set; }
    public DateTimeOffset AddedAt { get; }
    public ICommand WhisperCommand { get; }
    public ICommand RemoveCommand { get; }

    [ObservableProperty]
    public partial bool IsOnline { get; set; }

    /// <summary>Whether the owner compared the safety number with this contact.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsVerified))]
    [NotifyPropertyChangedFor(nameof(IsVerificationChanged))]
    public partial ContactVerification Verification { get; set; }

    public bool IsVerified => Verification == ContactVerification.Verified;
    public bool IsVerificationChanged => Verification == ContactVerification.Changed;

    public bool IsAdmin => InfernoRoles.IsAdmin(Role);
    public bool IsModerator => InfernoRoles.IsModerator(Role);
    public string StatusLine => IsOnline
        ? string.IsNullOrWhiteSpace(Status) ? AppLocalization.Translate("Online") : Status
        : AppLocalization.Translate("Offline");

    public void ApplyPresence(PresenceUserDto? presence)
    {
        if (presence is null)
        {
            // OnIsOnlineChanged already raises StatusLine when this flips to
            // offline, and nothing else changes in this branch.
            IsOnline = false;
            return;
        }

        Username = presence.Username;
        DisplayName = presence.DisplayName;
        Accent = presence.Accent;
        Role = presence.Role;
        Status = presence.Status;
        IsOnline = true;
        OnPropertyChanged(nameof(Username));
        OnPropertyChanged(nameof(DisplayName));
        OnPropertyChanged(nameof(Accent));
        OnPropertyChanged(nameof(Role));
        OnPropertyChanged(nameof(Status));
        OnPropertyChanged(nameof(IsAdmin));
        OnPropertyChanged(nameof(IsModerator));
        // Needed even though IsOnline was just set: when the contact was
        // already online the setter does not fire, but Status may have changed.
        OnPropertyChanged(nameof(StatusLine));
    }

    partial void OnIsOnlineChanged(bool value) => OnPropertyChanged(nameof(StatusLine));
}
