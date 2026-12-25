using Inferno.Client.Models;
using Inferno.Client.Localization;
using Inferno.Client.ViewModels;

namespace Inferno.Client.Services;

/// <summary>
/// Mobile dialog facade. The compact mobile shell keeps transient actions in
/// the current view; operations that still use the desktop dialog contract
/// fail closed instead of silently deleting content.
/// </summary>
public sealed class DialogService(ScreenCaptureService screenCapture)
{
    /// <summary>The recovery key offered in this run; a new key (after a device was removed) is offered again.</summary>
    private string? _recoveryKeyShown;

    /// <summary>
    /// Set by the mobile shell so destructive actions can show a compact
    /// in-app confirmation instead of silently falling back to "no".
    /// </summary>
    /// <summary>Title, message, confirm label, cancel label, danger.</summary>
    public Func<string, string, string, string, bool, Task<bool>>? ConfirmHandler { get; set; }

    public Action<Guid, Guid, string>? ShowScreenShareHandler { get; set; }

    public Action<string, byte[]>? ShowImagePreviewHandler { get; set; }

    /// <summary>Shows the recovery key over everything else until it is closed; the shell view provides it.</summary>
    public Func<RecoveryKeyViewModel, Task>? ShowRecoveryKeyHandler { get; set; }

    public void ActivateOwner()
    {
    }

    public Task<bool> ConfirmAsync(
        string title,
        string message,
        string confirmText = "Bestätigen",
        string cancelText = "Abbrechen",
        bool danger = false) =>
        ConfirmHandler?.Invoke(
            AppLocalization.Translate(title),
            AppLocalization.Translate(message),
            AppLocalization.Translate(confirmText),
            AppLocalization.Translate(cancelText),
            danger) ?? Task.FromResult(false);

    public Task<IReadOnlyList<string>> PickFilesAsync() =>
        Task.FromResult<IReadOnlyList<string>>([]);

    public Task<SearchResultViewModel?> ShowSearchAsync(
        RoomItemViewModel? room,
        WhisperItemViewModel? whisper) => Task.FromResult<SearchResultViewModel?>(null);

    public void ShowScreenShare(Guid channelId, Guid ownerId, string ownerName) =>
        ShowScreenShareHandler?.Invoke(channelId, ownerId, ownerName);

    public Task<ScreenCaptureOptions?> ShowScreenShareSetupAsync() =>
        screenCapture.RequestAsync();

    public Task ShowImagePreviewAsync(string fileName, byte[] content)
    {
        ShowImagePreviewHandler?.Invoke(fileName, content);
        return Task.CompletedTask;
    }

    /// <summary>
    /// Shows the account's recovery key until the owner closes it. Offered by
    /// the app itself (<paramref name="oncePerRun"/>), each key comes once per
    /// run of the app at most, and not at all after the settings showed it; a
    /// new key (a device was removed) comes again. From the settings it opens
    /// every time.
    /// </summary>
    public Task ShowRecoveryKeyAsync(RecoveryKeyViewModel viewModel, bool oncePerRun = false)
    {
        if (ShowRecoveryKeyHandler is not { } show || (oncePerRun && _recoveryKeyShown == viewModel.RecoveryKey))
        {
            return Task.CompletedTask;
        }

        _recoveryKeyShown = viewModel.RecoveryKey;
        return show(viewModel);
    }

    /// <summary>Opens the settings page at a part of it; the shell view provides it.</summary>
    public Action<SettingsSection>? ShowSettingsHandler { get; set; }

    public Task<bool> ShowSettingsAsync(SettingsSection section = SettingsSection.General)
    {
        // Mobile settings save themselves; there is nothing to apply afterwards.
        ShowSettingsHandler?.Invoke(section);
        return Task.FromResult(false);
    }

    public Task<bool> ShowManageRoomAsync(RoomItemViewModel room) => Task.FromResult(false);

    public Task<Guid?> ShowPrivateRoomAsync() => Task.FromResult<Guid?>(null);

    public Task ShowAdminAsync() => Task.CompletedTask;
}
