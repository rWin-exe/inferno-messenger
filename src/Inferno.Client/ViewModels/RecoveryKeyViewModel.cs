using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Inferno.Client.Localization;
using Inferno.Client.Services;

namespace Inferno.Client.ViewModels;

/// <summary>
/// The account's recovery key on screen: when this device made it and the
/// owner has not said yet that it is kept somewhere safe, and whenever the
/// owner asks for it in the settings. The desktop shows it in a dialog, the
/// mobile shell over everything else.
/// </summary>
public sealed partial class RecoveryKeyViewModel : ViewModelBase
{
    private readonly Action _confirmKept;
    private readonly Func<string, Task<bool>> _copyText;

    /// <param name="confirmKept">Notes that the key is kept (<see cref="E2eeService.ConfirmRecoveryKeyKept"/>).</param>
    /// <param name="copyText">Puts text on the clipboard; false if there is none.</param>
    public RecoveryKeyViewModel(string recoveryKey, Action confirmKept, Func<string, Task<bool>> copyText)
    {
        RecoveryKey = recoveryKey;
        _confirmKept = confirmKept;
        _copyText = copyText;
    }

    public string RecoveryKey { get; }

    /// <summary>Why this key is new, when it is: said above it, so that nobody wonders where the old one went.</summary>
    public RecoveryKeyReason? Reason { get; init; }

    public string ReasonText => Reason switch
    {
        RecoveryKeyReason.DeviceRemoved => AppLocalization.Translate(
            "Neu, weil ein Gerät entfernt wurde: Es kannte deinen bisherigen Schlüssel. Der bisherige öffnet nichts mehr."),
        RecoveryKeyReason.IdentityRenewed => AppLocalization.Translate(
            "Neu mit deiner neuen Konto-Identität. Der bisherige Schlüssel öffnet nichts mehr."),
        RecoveryKeyReason.Renewed => AppLocalization.Translate(
            "Ein neuer Schlüssel für dein Konto. Der bisherige öffnet nichts mehr."),
        _ => string.Empty
    };

    public bool HasReason => !string.IsNullOrEmpty(ReasonText);

    /// <summary>The key in two lines of four groups, easier to read and to write down.</summary>
    public string RecoveryKeyLines
    {
        get
        {
            var groups = RecoveryKey.Split('-');
            if (groups.Length < 2)
            {
                return RecoveryKey;
            }

            var half = (groups.Length + 1) / 2;
            return string.Join('-', groups[..half]) + "\n" + string.Join('-', groups[half..]);
        }
    }

    /// <summary>The owner ticked "kept safely"; only then "Done" confirms it.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(DoneCommand))]
    public partial bool IsKept { get; set; }

    /// <summary>What the last copy or save did.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasStatus))]
    public partial string Status { get; set; } = string.Empty;

    public bool HasStatus => !string.IsNullOrEmpty(Status);

    /// <summary>
    /// Set by the view: saves text (picker title, suggested file name,
    /// content) and returns false when the user cancelled.
    /// </summary>
    public Func<string, string, string, Task<bool>>? SaveTextFileAsync { get; set; }

    /// <summary>Raised when the dialog closes, by "Done" or "Later".</summary>
    public event Action? CloseRequested;

    /// <summary>The name the file is suggested under: no account details, the key is all it holds.</summary>
    public static string FileName => AppLocalization.Translate("Inferno-Wiederherstellungsschlüssel") + ".txt";

    /// <summary>What the saved file holds: one sentence on what the key is for, then the key.</summary>
    public static string FileContent(string recoveryKey) =>
        AppLocalization.Translate(
            "Mit diesem Wiederherstellungsschlüssel holst du dein Inferno-Konto samt Verlauf auf ein neues Gerät, wenn keines deiner Geräte mehr da ist.") +
        Environment.NewLine + Environment.NewLine + recoveryKey + Environment.NewLine;

    [RelayCommand]
    private async Task CopyAsync()
    {
        bool copied;
        try
        {
            copied = await _copyText(RecoveryKey);
        }
        catch (Exception exception)
        {
            ClientLog.Warning(exception, "Could not copy the recovery key.");
            copied = false;
        }

        Status = AppLocalization.Translate(copied ? "Kopiert." : "Der Schlüssel konnte nicht kopiert werden.");
    }

    [RelayCommand]
    private async Task SaveAsync()
    {
        if (SaveTextFileAsync is not { } save)
        {
            Status = AppLocalization.Translate("Dateien können hier nicht gespeichert werden.");
            return;
        }

        try
        {
            if (await save(AppLocalization.Translate("Wiederherstellungsschlüssel speichern"), FileName, FileContent(RecoveryKey)))
            {
                Status = AppLocalization.Translate("Als Datei gespeichert.");
            }
        }
        catch (NotSupportedException)
        {
            Status = AppLocalization.Translate("Dateien können hier nicht gespeichert werden.");
        }
        catch (Exception exception)
        {
            ClientLog.Warning(exception, "Could not save the recovery key to a file.");
            Status = AppLocalization.Translate("Die Datei konnte nicht gespeichert werden.");
        }
    }

    [RelayCommand(CanExecute = nameof(IsKept))]
    private void Done()
    {
        _confirmKept();
        CloseRequested?.Invoke();
    }

    /// <summary>Closes without confirming: the app asks again on its next start.</summary>
    [RelayCommand]
    private void Later() => CloseRequested?.Invoke();
}
