using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Inferno.Client.Localization;
using Inferno.Client.Models;
using Inferno.Client.Services;
using Inferno.Shared.Contracts;

namespace Inferno.Client.ViewModels;

public partial class ManageRoomViewModel(
    InfernoApiClient api,
    AppSession session,
    DialogService dialogs,
    ClipboardService clipboard,
    E2eeService e2ee) : ViewModelBase
{
    private RoomItemViewModel? _room;

    [ObservableProperty]
    public partial ObservableCollection<ChannelMemberItemViewModel> Members { get; set; } = [];

    [ObservableProperty]
    public partial string RoomName { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string RoomTopic { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsOwner { get; set; }

    [ObservableProperty]
    public partial string NewJoinCode { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string ErrorMessage { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string StatusMessage { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsBusy { get; set; }

    [ObservableProperty]
    public partial ObservableCollection<RoomInviteCandidateViewModel> InviteCandidates { get; set; } = [];

    [ObservableProperty]
    public partial RoomInviteCandidateViewModel? SelectedInviteCandidate { get; set; }

    public event Action<bool>? CloseRequested;
    public bool HasInviteCandidates => InviteCandidates.Count > 0;
    public bool CanInviteMember => IsOwner && SelectedInviteCandidate is not null && !IsBusy;
    public bool HasNewCode => !string.IsNullOrWhiteSpace(NewJoinCode);
    public bool HasError => !string.IsNullOrWhiteSpace(ErrorMessage);
    public bool HasStatus => !string.IsNullOrWhiteSpace(StatusMessage);
    public bool CanLeave => !IsOwner;

    private int _loadGeneration;

    public void Initialize(RoomItemViewModel room)
    {
        _room = room;

        // On mobile one instance serves every room. Whatever the previous
        // room left behind must go, above all its new join code: it stayed
        // on screen under the next room's title and was handed out for it,
        // granting access to the other room.
        NewJoinCode = string.Empty;
        StatusMessage = string.Empty;
        ErrorMessage = string.Empty;
        Members.Clear();
        InviteCandidates.Clear();
        SelectedInviteCandidate = null;
        OnPropertyChanged(nameof(HasInviteCandidates));

        RoomName = room.Name;
        RoomTopic = room.Topic;
        IsOwner = room.OwnerId == session.User?.Id;
        OnPropertyChanged(nameof(CanLeave));
        _ = LoadAsync();
    }

    public async Task LoadAsync()
    {
        if (_room is not { } room)
        {
            return;
        }

        // The newest load wins. A load still running for the room shown
        // before must not fill in that room's members here, where "remove"
        // would then act on this room.
        var generation = ++_loadGeneration;
        IsBusy = true;
        ErrorMessage = string.Empty;
        try
        {
            var membersTask = api.GetChannelMembersAsync(room.Id);
            var contactsTask = api.GetContactsAsync();
            await Task.WhenAll(membersTask, contactsTask);
            var members = await membersTask;
            var contacts = await contactsTask;
            if (generation != _loadGeneration)
            {
                return;
            }

            var admission = IsOwner ? await GetAdmissionAsync(room.Id, members) : RoomAdmission.None;
            if (generation != _loadGeneration)
            {
                return;
            }

            Members.Clear();
            var memberIds = members.Select(member => member.UserId).ToHashSet();
            foreach (var member in members)
            {
                var item = new ChannelMemberItemViewModel(member)
                {
                    CanRemove = IsOwner && !member.IsOwner,
                    AwaitsAdmission = admission.Applies && !admission.Admitted.Contains(member.UserId)
                };
                item.RemoveCommand = new AsyncRelayCommand(() => RemoveMemberAsync(item));
                item.AdmitCommand = new AsyncRelayCommand(() => AdmitMemberAsync(item));
                Members.Add(item);
            }

            InviteCandidates.Clear();
            foreach (var contact in contacts
                         .Where(contact => !memberIds.Contains(contact.User.Id))
                         .OrderBy(contact => contact.User.DisplayName))
            {
                InviteCandidates.Add(new RoomInviteCandidateViewModel(contact.User));
            }

            SelectedInviteCandidate = null;
            OnPropertyChanged(nameof(HasInviteCandidates));
            InviteMemberCommand.NotifyCanExecuteChanged();
        }
        catch (Exception exception)
        {
            if (generation == _loadGeneration)
            {
                ErrorMessage = ErrorMessages.For(exception);
            }
        }
        finally
        {
            if (generation == _loadGeneration)
            {
                IsBusy = false;
            }
        }
    }

    [RelayCommand(CanExecute = nameof(CanInviteMember))]
    private async Task InviteMemberAsync()
    {
        if (_room is null || !IsOwner || SelectedInviteCandidate is null)
        {
            return;
        }

        var candidate = SelectedInviteCandidate;
        ErrorMessage = string.Empty;
        StatusMessage = string.Empty;

        // Added from here by the owner: the signed list names the new member
        // at once, which takes the account identity on this device.
        if (!e2ee.CanSignRoomMemberLists)
        {
            ErrorMessage = AppLocalization.Translate("Bestätige dieses Gerät zuerst mit einem deiner anderen Geräte.");
            return;
        }

        try
        {
            await api.AddChannelMemberAsync(_room.Id, candidate.UserId);
            e2ee.ForgetSendKeys(_room.Id);
            string? listProblem = null;
            try
            {
                await e2ee.AddToRoomMemberListAsync(_room.Id, candidate.UserId);
            }
            catch (Exception exception)
            {
                // In the room, but not on the list yet: the member list shows
                // them as not admitted, with a button to try again.
                ClientLog.Warning(exception, "Could not sign the room's member list.");
                listProblem = AppLocalization.Translate("Die Mitgliederliste ließ sich nicht neu signieren. Versuche es noch einmal.");
            }

            await LoadAsync();
            StatusMessage = AppLocalization.Format("{0} wurde eingeladen.", candidate.DisplayName);
            ErrorMessage = listProblem ?? string.Empty;
        }
        catch (Exception exception)
        {
            ErrorMessage = ErrorMessages.For(exception);
        }
    }

    /// <summary>Who the room's signed list makes members; without it the members still show.</summary>
    private async Task<RoomAdmission> GetAdmissionAsync(Guid channelId, IReadOnlyList<ChannelMemberDto> members)
    {
        try
        {
            return await e2ee.GetRoomAdmissionAsync(channelId, members);
        }
        catch (Exception exception)
        {
            ClientLog.Warning(exception, "Could not check the room's member list.");
            return RoomAdmission.None;
        }
    }

    /// <summary>
    /// The owner takes in one member the server lists without the code. Only
    /// this one: the server could list others nobody invited.
    /// </summary>
    private async Task AdmitMemberAsync(ChannelMemberItemViewModel member)
    {
        if (_room is null || !IsOwner || !member.AwaitsAdmission)
        {
            return;
        }

        ErrorMessage = string.Empty;
        StatusMessage = string.Empty;
        try
        {
            await e2ee.ConfirmRoomMembersAsync(_room.Id, [member.UserId], []);
            await LoadAsync();
            StatusMessage = AppLocalization.Format("{0} bekommt jetzt verschlüsselte Nachrichten.", member.DisplayName);
        }
        catch (Exception exception)
        {
            ErrorMessage = ErrorMessages.For(exception);
        }
    }

    [RelayCommand]
    private async Task RotateCodeAsync()
    {
        if (_room is null || !IsOwner)
        {
            return;
        }

        ErrorMessage = string.Empty;
        try
        {
            NewJoinCode = await e2ee.RotateRoomCodeAsync(_room.Id);
            StatusMessage = AppLocalization.Translate("Neuer Raumcode erstellt. Der alte Code ist ab sofort ungültig.");
            OnPropertyChanged(nameof(HasNewCode));
        }
        catch (Exception exception)
        {
            ErrorMessage = ErrorMessages.For(exception);
        }
    }

    [RelayCommand]
    private async Task CopyCodeAsync()
    {
        if (string.IsNullOrWhiteSpace(NewJoinCode))
        {
            return;
        }

        if (!await clipboard.SetTextAsync(NewJoinCode))
        {
            ErrorMessage = AppLocalization.Translate("Der Raumcode konnte nicht kopiert werden.");
        }
    }

    [RelayCommand]
    private async Task DeleteRoomAsync()
    {
        if (_room is null || !IsOwner)
        {
            return;
        }

        var confirmed = await dialogs.ConfirmAsync(
            AppLocalization.Translate("Privaten Raum löschen"),
            AppLocalization.Format("„{0}“ und alle Nachrichten werden dauerhaft entfernt.", _room.Name),
            AppLocalization.Translate("Raum löschen"),
            danger: true);
        if (!confirmed)
        {
            return;
        }

        ErrorMessage = string.Empty;
        try
        {
            await api.DeletePrivateRoomAsync(_room.Id);
            CloseRequested?.Invoke(true);
        }
        catch (Exception exception)
        {
            ErrorMessage = ErrorMessages.For(exception);
        }
    }

    [RelayCommand]
    private async Task LeaveRoomAsync()
    {
        if (_room is null || IsOwner)
        {
            return;
        }

        var confirmed = await dialogs.ConfirmAsync(
            AppLocalization.Translate("Raum verlassen"),
            AppLocalization.Format("Du verlässt „{0}“. Der Raumcode ist danach erforderlich, um wieder beizutreten.", _room.Name),
            AppLocalization.Translate("Verlassen"));
        if (!confirmed)
        {
            return;
        }

        ErrorMessage = string.Empty;
        try
        {
            var userId = session.User?.Id;
            if (userId is null)
            {
                return;
            }

            await api.RemoveChannelMemberAsync(_room.Id, userId.Value);
            CloseRequested?.Invoke(true);
        }
        catch (Exception exception)
        {
            ErrorMessage = ErrorMessages.For(exception);
        }
    }

    [RelayCommand]
    private void Close() => CloseRequested?.Invoke(false);

    private async Task RemoveMemberAsync(ChannelMemberItemViewModel member)
    {
        if (_room is null || !IsOwner || !member.CanRemove)
        {
            return;
        }

        var confirmed = await dialogs.ConfirmAsync(
            AppLocalization.Translate("Mitglied entfernen"),
            AppLocalization.Format("{0} verliert den Zugriff auf diesen Raum.", member.DisplayName),
            AppLocalization.Translate("Entfernen"),
            danger: true);
        if (!confirmed)
        {
            return;
        }

        ErrorMessage = string.Empty;
        try
        {
            // The signed list first: it is what keeps them out for the
            // members' apps, also with a proof they still hold. Should the
            // server not remove them after that, they stay listed here, get
            // no copies, and removing them works again.
            await e2ee.RemoveFromRoomMemberListAsync(_room.Id, member.UserId);
            await api.RemoveChannelMemberAsync(_room.Id, member.UserId);
            e2ee.ForgetSendKeys(_room.Id);
            await LoadAsync();
            StatusMessage = AppLocalization.Format("{0} wurde entfernt.", member.DisplayName);
        }
        catch (Exception exception)
        {
            ErrorMessage = ErrorMessages.For(exception);
        }
    }

    partial void OnSelectedInviteCandidateChanged(RoomInviteCandidateViewModel? value) =>
        InviteMemberCommand.NotifyCanExecuteChanged();

    partial void OnNewJoinCodeChanged(string value) => OnPropertyChanged(nameof(HasNewCode));
    partial void OnErrorMessageChanged(string value) => OnPropertyChanged(nameof(HasError));
    partial void OnStatusMessageChanged(string value) => OnPropertyChanged(nameof(HasStatus));
    partial void OnIsOwnerChanged(bool value)
    {
        OnPropertyChanged(nameof(CanLeave));
        OnPropertyChanged(nameof(CanInviteMember));
        InviteMemberCommand.NotifyCanExecuteChanged();
    }
}
