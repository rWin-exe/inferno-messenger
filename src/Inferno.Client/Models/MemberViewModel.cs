using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using Inferno.Client.Localization;
using Inferno.Client.Services;
using Inferno.Shared;
using Inferno.Shared.Contracts;

namespace Inferno.Client.Models;

public partial class MemberViewModel(Guid id) : ObservableObject
{
    public Guid Id { get; } = id;

    [ObservableProperty]
    public partial string Username { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string DisplayName { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string Accent { get; set; } = "#F2A65A";

    [ObservableProperty]
    public partial string Role { get; set; } = InfernoRoles.Member;

    [ObservableProperty]
    public partial string Status { get; set; } = string.Empty;

    [ObservableProperty]
    public partial Guid? VoiceChannelId { get; set; }

    [ObservableProperty]
    public partial string? VoiceChannelName { get; set; }

    [ObservableProperty]
    public partial bool SelfMuted { get; set; }

    [ObservableProperty]
    public partial bool SelfDeafened { get; set; }

    /// <summary>In a call without its key: hears nothing and cannot be heard.</summary>
    [ObservableProperty]
    public partial bool VoiceKeyMissing { get; set; }

    /// <summary>Since when (as this device saw it) <see cref="VoiceKeyMissing"/> holds.</summary>
    public DateTimeOffset? VoiceKeyMissingSince { get; private set; }

    /// <summary>
    /// In this device's call of a private room, but the room's signed list
    /// does not make them a member (the server let them in without the code,
    /// or the owner removed them). Gets no key of the call until the owner
    /// admits them or they join with the code; as
    /// <see cref="ChannelMemberItemViewModel.AwaitsAdmission"/> for the
    /// room's text.
    /// </summary>
    [ObservableProperty]
    public partial bool AwaitsAdmission { get; set; }

    [ObservableProperty]
    public partial bool IsSpeaking { get; set; }

    [ObservableProperty]
    public partial bool IsContact { get; set; }

    /// <summary>Whether the owner compared the safety number with this member; the own account stays unverified.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsVerified))]
    [NotifyPropertyChangedFor(nameof(IsVerificationChanged))]
    public partial ContactVerification Verification { get; set; }

    public bool IsVerified => Verification == ContactVerification.Verified;
    public bool IsVerificationChanged => Verification == ContactVerification.Changed;

    [ObservableProperty]
    public partial double Volume { get; set; } = 1.0;

    public ICommand? StartWhisperCommand { get; set; }
    public ICommand? ToggleContactCommand { get; set; }
    public Action<Guid, double>? VolumeChanged { get; set; }

    public bool IsAdmin => InfernoRoles.IsAdmin(Role);
    public bool IsModerator => InfernoRoles.IsModerator(Role);
    public bool CanModerate => InfernoRoles.CanModerate(Role);
    public bool IsInVoice => VoiceChannelId is not null;
    public string VolumeLabel => AppLocalization.Format("Lautstärke · {0}", DisplayName);

    partial void OnDisplayNameChanged(string value) =>
        OnPropertyChanged(nameof(VolumeLabel));

    public string StatusLine
    {
        get
        {
            if (IsInVoice)
            {
                return string.IsNullOrWhiteSpace(VoiceChannelName)
                    ? AppLocalization.Translate("Im Voice")
                    : AppLocalization.Format("Im Voice · {0}", VoiceChannelName);
            }

            return string.IsNullOrWhiteSpace(Status) ? AppLocalization.Translate("Online") : Status;
        }
    }

    public void Apply(PresenceUserDto user, IReadOnlyDictionary<Guid, string> roomNames)
    {
        Username = user.Username;
        DisplayName = user.DisplayName;
        Accent = user.Accent;
        Role = user.Role;
        Status = user.Status;
        var keyMissing = user.VoiceChannelId is not null && user.VoiceKeyMissing;
        if (!keyMissing || !VoiceKeyMissing || VoiceChannelId != user.VoiceChannelId)
        {
            VoiceKeyMissingSince = keyMissing ? DateTimeOffset.UtcNow : null;
        }

        VoiceKeyMissing = keyMissing;
        VoiceChannelId = user.VoiceChannelId;
        VoiceChannelName = user.VoiceChannelId is { } channelId
            ? roomNames.GetValueOrDefault(channelId)
            : null;
        SelfMuted = user.SelfMuted;
        SelfDeafened = user.SelfDeafened;

        OnPropertyChanged(nameof(IsAdmin));
        OnPropertyChanged(nameof(IsModerator));
        OnPropertyChanged(nameof(CanModerate));
        OnPropertyChanged(nameof(IsInVoice));
        OnPropertyChanged(nameof(StatusLine));
    }

    public void UpdateVoiceRoom(IReadOnlyDictionary<Guid, string> roomNames)
    {
        VoiceChannelName = VoiceChannelId is { } channelId
            ? roomNames.GetValueOrDefault(channelId)
            : null;
        OnPropertyChanged(nameof(IsInVoice));
        OnPropertyChanged(nameof(StatusLine));
    }

    partial void OnIsSpeakingChanged(bool value)
    {
    }

    partial void OnVoiceChannelIdChanged(Guid? value)
    {
        OnPropertyChanged(nameof(IsInVoice));
        OnPropertyChanged(nameof(StatusLine));
    }

    partial void OnVoiceChannelNameChanged(string? value) => OnPropertyChanged(nameof(StatusLine));

    partial void OnStatusChanged(string value) => OnPropertyChanged(nameof(StatusLine));

    partial void OnVolumeChanged(double value) => VolumeChanged?.Invoke(Id, value);

    partial void OnRoleChanged(string value)
    {
        OnPropertyChanged(nameof(IsAdmin));
        OnPropertyChanged(nameof(IsModerator));
        OnPropertyChanged(nameof(CanModerate));
    }
}
