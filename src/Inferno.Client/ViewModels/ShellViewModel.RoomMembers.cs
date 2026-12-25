using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Inferno.Client.Localization;
using Inferno.Client.Models;
using Inferno.Client.Services;

namespace Inferno.Client.ViewModels;

/// <summary>
/// Members of private rooms in the main window. Whoever joins with the code
/// is a member at once; a member the server lists otherwise gets no
/// encrypted messages. The owner sees who that is and can admit them; the
/// others learn who is left out.
/// </summary>
public partial class ShellViewModel
{
    private readonly HashSet<Guid> _notAdmittedNoticeShown = [];
    private readonly HashSet<Guid> _selfNotAdmittedNoticeShown = [];
    private readonly HashSet<string> _withoutDeviceNoticeShown = new(StringComparer.Ordinal);
    private (Guid ChannelId, Guid[] MemberIds)? _membersToAdmit;
    private int _roomMemberRefresh;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasRoomMemberBanner))]
    public partial string? RoomMemberBannerText { get; set; }

    [ObservableProperty]
    public partial bool CanAdmitRoomMembers { get; set; }

    public bool HasRoomMemberBanner => !string.IsNullOrEmpty(RoomMemberBannerText);

    private void OnRoomMembersNotAdmitted(Guid channelId, IReadOnlyList<string> names) =>
        Dispatcher.UIThread.Post(() =>
        {
            if (_detached)
            {
                return;
            }

            var room = Rooms.FirstOrDefault(item => item.Id == channelId);
            if (room?.OwnerId is { } ownerId && ownerId == _session.User?.Id)
            {
                _ = RefreshRoomMemberBannerAsync(room);
                return;
            }

            // Once per room and session: it is the owner's to change.
            if (_notAdmittedNoticeShown.Add(channelId))
            {
                ShowToast(
                    AppLocalization.Format(
                        "Verschlüsselte Nachrichten gehen nicht an {0}: nicht mit dem Raumcode beigetreten und nicht vom Besitzer aufgenommen.",
                        string.Join(", ", names)),
                    error: true);
            }
        });

    private void OnRoomMembersWithoutDevice(Guid channelId, IReadOnlyList<string> names) =>
        Dispatcher.UIThread.Post(() =>
        {
            // Once per room, session and set of names: the sender cannot
            // change it, but should know who will not be able to read along.
            var shown = string.Join('\n', names.Order(StringComparer.Ordinal).Prepend(channelId.ToString("N")));
            if (_detached || !_withoutDeviceNoticeShown.Add(shown))
            {
                return;
            }

            ShowToast(
                AppLocalization.Format(
                    names.Count == 1
                        ? "{0} hat sich noch auf keinem Gerät angemeldet und kann diese Nachrichten nicht lesen, auch später nicht."
                        : "{0} haben sich noch auf keinem Gerät angemeldet und können diese Nachrichten nicht lesen, auch später nicht.",
                    string.Join(", ", names)),
                error: true);
        });

    private void OnSelfNotAdmittedInRoom(Guid channelId) =>
        Dispatcher.UIThread.Post(() =>
        {
            if (!_detached && _selfNotAdmittedNoticeShown.Add(channelId))
            {
                ShowToast(
                    "Du bist nicht mit dem Raumcode beigetreten, und der Besitzer hat dich nicht aufgenommen: Die anderen verschlüsseln nicht für dich; deine Nachrichten kommen an. Tritt mit dem Raumcode bei, oder bitte den Besitzer, dich aufzunehmen.",
                    error: true);
            }
        });

    /// <summary>For a private room this account owns: whom the server lists without the code.</summary>
    private async Task RefreshRoomMemberBannerAsync(RoomItemViewModel? room)
    {
        var refresh = Interlocked.Increment(ref _roomMemberRefresh);
        if (room is null ||
            !room.IsPrivate ||
            room.OwnerId != _session.User?.Id)
        {
            ClearRoomMemberBanner();
            return;
        }

        try
        {
            var admission = await _e2ee.GetRoomAdmissionAsync(room.Id);
            if (refresh != Volatile.Read(ref _roomMemberRefresh) || SelectedRoom?.Id != room.Id || IsWhisperActive)
            {
                return;
            }

            var notAdmitted = admission.NotAdmitted;
            if (notAdmitted.Count == 0)
            {
                ClearRoomMemberBanner();
                return;
            }

            _membersToAdmit = (room.Id, notAdmitted.Select(member => member.UserId).ToArray());
            CanAdmitRoomMembers = true;
            RoomMemberBannerText = AppLocalization.Format(
                "Diese Mitglieder führt der Server, ohne dass sie mit dem Raumcode beigetreten sind oder du sie aufgenommen hast. Sie bekommen keine verschlüsselten Nachrichten: {0}. Nimm nur auf, wen du kennst; einzeln geht es unter „Raum verwalten“.",
                string.Join(", ", notAdmitted.Select(member => member.DisplayName)));
        }
        catch (Exception exception)
        {
            ClientLog.Warning(exception, "Could not check the room's member list.");
        }
    }

    /// <summary>After the room's members were managed (on mobile, outside this view model).</summary>
    public void RefreshRoomMembers() => _ = RefreshRoomMemberBannerAsync(SelectedRoom);

    private void ClearRoomMemberBanner()
    {
        _membersToAdmit = null;
        CanAdmitRoomMembers = false;
        RoomMemberBannerText = null;
    }

    [RelayCommand]
    private async Task AdmitRoomMembersAsync()
    {
        if (_membersToAdmit is not { } pending)
        {
            return;
        }

        CanAdmitRoomMembers = false;
        try
        {
            await _e2ee.ConfirmRoomMembersAsync(pending.ChannelId, pending.MemberIds, []);
            ShowToast("Aufgenommen. Sie bekommen jetzt verschlüsselte Nachrichten.");
            _notAdmittedNoticeShown.Remove(pending.ChannelId);
        }
        catch (Exception exception)
        {
            ShowToast(ErrorMessages.For(exception), error: true);
        }
        finally
        {
            await RefreshRoomMemberBannerAsync(Rooms.FirstOrDefault(room => room.Id == pending.ChannelId));
        }
    }
}
