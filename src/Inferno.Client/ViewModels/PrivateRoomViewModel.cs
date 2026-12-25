using Inferno.Client.Localization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Inferno.Client.Services;

namespace Inferno.Client.ViewModels;

/// <summary>
/// Creating a private room and joining one with its code. The owner's app
/// draws the code and shows it here once; the server never learns it.
/// </summary>
public partial class PrivateRoomViewModel(
    E2eeService e2ee,
    ClipboardService clipboard,
    AppSession session) : ViewModelBase
{
    // Input caps follow the limits published by the connected server so the UI
    // does not reject text the server would accept (or vice versa).
    public int RoomNameMaxLength => session.Limits.ChannelNameMaxLength;
    public int RoomTopicMaxLength => session.Limits.ChannelTopicMaxLength;

    [ObservableProperty]
    public partial string RoomName { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string RoomTopic { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string JoinCodeInput { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string CreatedCode { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string StatusMessage { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string ErrorMessage { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsBusy { get; set; }

    private Guid? _createdRoomId;

    public event Action<Guid?>? CloseRequested;
    public bool HasCreatedCode => !string.IsNullOrWhiteSpace(CreatedCode);
    public bool HasError => !string.IsNullOrWhiteSpace(ErrorMessage);
    public bool HasStatus => !string.IsNullOrWhiteSpace(StatusMessage);

    [RelayCommand]
    private async Task CreateAsync()
    {
        if (IsBusy)
        {
            return;
        }

        ErrorMessage = string.Empty;
        StatusMessage = string.Empty;
        if (string.IsNullOrWhiteSpace(RoomName))
        {
            ErrorMessage = AppLocalization.Translate("Bitte gib einen Raumnamen ein.");
            return;
        }

        IsBusy = true;
        try
        {
            var (room, code) = await e2ee.CreatePrivateRoomAsync(RoomName.Trim(), RoomTopic.Trim());
            _createdRoomId = room.Id;
            CreatedCode = code;
            RoomName = string.Empty;
            RoomTopic = string.Empty;
            StatusMessage = AppLocalization.Translate("Privater Raum erstellt. Teile den Code mit deiner Crew.");
            OnPropertyChanged(nameof(HasCreatedCode));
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
    private void OpenCreatedRoom()
    {
        if (_createdRoomId is { } roomId)
        {
            CloseRequested?.Invoke(roomId);
        }
    }

    [RelayCommand]
    private async Task JoinAsync()
    {
        if (IsBusy)
        {
            return;
        }

        ErrorMessage = string.Empty;
        StatusMessage = string.Empty;
        if (string.IsNullOrWhiteSpace(JoinCodeInput))
        {
            ErrorMessage = AppLocalization.Translate("Bitte gib einen Raumcode ein.");
            return;
        }

        IsBusy = true;
        try
        {
            var room = await e2ee.JoinPrivateRoomAsync(JoinCodeInput);
            CloseRequested?.Invoke(room.Id);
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
    private async Task CopyCodeAsync()
    {
        if (string.IsNullOrWhiteSpace(CreatedCode))
        {
            return;
        }

        if (!await clipboard.SetTextAsync(CreatedCode))
        {
            ErrorMessage = AppLocalization.Translate("Der Raumcode konnte nicht kopiert werden.");
        }
    }

    [RelayCommand]
    private void Close() => CloseRequested?.Invoke(null);

    partial void OnCreatedCodeChanged(string value) => OnPropertyChanged(nameof(HasCreatedCode));
    partial void OnErrorMessageChanged(string value) => OnPropertyChanged(nameof(HasError));
    partial void OnStatusMessageChanged(string value) => OnPropertyChanged(nameof(HasStatus));
}
