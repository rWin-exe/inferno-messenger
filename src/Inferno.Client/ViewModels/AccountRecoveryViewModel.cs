using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Inferno.Client.Services;

namespace Inferno.Client.ViewModels;

/// <summary>
/// A device that waits for confirmation and has no other device of the
/// account left: the recovery key confirms it (see
/// <see cref="E2eeService.RecoverWithKeyAsync"/>). The main window offers
/// it where it says that the device waits, the security settings before
/// the last way out, a new account identity.
/// </summary>
/// <param name="recover">Confirms this device with the key as typed; throws with the reason if that fails.</param>
public sealed partial class AccountRecoveryViewModel(Func<string, Task> recover) : ViewModelBase
{
    /// <summary>The key as typed: case, spaces and dashes do not matter.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RecoverCommand))]
    public partial string RecoveryKeyInput { get; set; } = string.Empty;

    /// <summary>Why the last attempt failed, or null.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError))]
    public partial string? Error { get; set; }

    public bool HasError => !string.IsNullOrEmpty(Error);

    /// <summary>Forgets what was typed: it is the key to the account.</summary>
    public void Reset()
    {
        RecoveryKeyInput = string.Empty;
        Error = null;
    }

    private bool CanRecover() => !string.IsNullOrWhiteSpace(RecoveryKeyInput);

    [RelayCommand(CanExecute = nameof(CanRecover))]
    private async Task RecoverAsync()
    {
        Error = null;
        try
        {
            await recover(RecoveryKeyInput);
            RecoveryKeyInput = string.Empty;
        }
        catch (Exception exception)
        {
            Error = ErrorMessages.For(exception);
        }
    }
}
