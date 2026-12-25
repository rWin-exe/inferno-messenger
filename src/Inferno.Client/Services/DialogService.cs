using Microsoft.Extensions.DependencyInjection;
using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Inferno.Client.Controls;
using Inferno.Client.Localization;
using Inferno.Client.Models;
using Inferno.Client.ViewModels;
using Inferno.Client.Views;

namespace Inferno.Client.Services;

public sealed class DialogService(IServiceProvider services)
{
    /// <summary>The recovery key offered in this run; a new key (after a device was removed) is offered again.</summary>
    private string? _recoveryKeyShown;

    public Window? Owner { get; set; }

    public void ActivateOwner()
    {
        if (Owner is not { } owner)
        {
            return;
        }

        if (!owner.IsVisible)
        {
            owner.Show();
        }

        if (owner.WindowState == WindowState.Minimized)
        {
            owner.WindowState = WindowState.Normal;
        }

        owner.Activate();
    }

    /// <summary>
    /// The layer of the main window that dialogs open on (Controls/DialogLayer.cs):
    /// inside the window, with what lies behind dimmed.
    /// </summary>
    private DialogLayer Layer =>
        (Owner ?? throw new InvalidOperationException("No dialog owner is available.")).FindControl<DialogLayer>("DialogLayer")
        ?? throw new InvalidOperationException("The window has no dialog layer.");

    public async Task<bool> ConfirmAsync(
        string title,
        string message,
        string confirmText = "Bestätigen",
        string cancelText = "Abbrechen",
        bool danger = false)
    {
        var view = new ConfirmView(title, message, confirmText, cancelText, danger);
        var result = await Layer.ShowAsync(view, new DialogOptions(
            Width: 460,
            Title: AppLocalization.Translate(title),
            DismissResult: false));
        return result is true;
    }

    /// <summary>
    /// Shows the account's recovery key until the owner closes it. Offered by
    /// the app itself (<paramref name="oncePerRun"/>), each key comes once per
    /// run of the app at most, and not at all after the settings showed it; a
    /// new key (a device was removed) comes again. From the settings it opens
    /// every time.
    /// </summary>
    public async Task ShowRecoveryKeyAsync(RecoveryKeyViewModel viewModel, bool oncePerRun = false)
    {
        var owner = Owner ?? throw new InvalidOperationException("No dialog owner is available.");
        if (oncePerRun && _recoveryKeyShown == viewModel.RecoveryKey)
        {
            return;
        }

        if (oncePerRun && !owner.IsVisible)
        {
            // A window in the tray shows no dialog; the next look at the
            // vault offers the key again.
            return;
        }

        _recoveryKeyShown = viewModel.RecoveryKey;
        await Layer.ShowAsync(new RecoveryKeyView(viewModel), new DialogOptions(
            Width: 580,
            Title: AppLocalization.Translate("Dein Wiederherstellungsschlüssel")));
    }

    public async Task<IReadOnlyList<string>> PickFilesAsync()
    {
        var owner = Owner ?? throw new InvalidOperationException("No dialog owner is available.");
        var files = await owner.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = AppLocalization.Translate("Dateien anhängen"),
            AllowMultiple = true
        });
        return files
            .Select(file => file.Path.LocalPath)
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .ToArray();
    }

    public async Task<SearchResultViewModel?> ShowSearchAsync(
        RoomItemViewModel? room,
        WhisperItemViewModel? whisper)
    {
        var view = services.GetRequiredService<SearchView>();
        view.ViewModel.Initialize(room, whisper);
        var result = await Layer.ShowAsync(view, new DialogOptions(
            Width: 680,
            Height: 560,
            Title: AppLocalization.Translate("Nachrichten durchsuchen"),
            Placement: DialogPlacement.Top,
            CloseOnScrimClick: true));
        return result as SearchResultViewModel;
    }

    /// <summary>Ctrl+K: jump to a room or whisper by name.</summary>
    public async Task ShowQuickSwitcherAsync(
        IEnumerable<RoomItemViewModel> rooms,
        IEnumerable<WhisperItemViewModel> whispers)
    {
        var view = new QuickSwitcherView(new QuickSwitcherViewModel(rooms, whispers));
        await Layer.ShowAsync(view, new DialogOptions(
            Width: 560,
            Height: 420,
            Title: AppLocalization.Translate("Raum oder Person suchen"),
            Placement: DialogPlacement.Top,
            CloseOnScrimClick: true));
    }

    /// <summary>F1: the keyboard shortcuts of the main window.</summary>
    public Task ShowShortcutsAsync() =>
        Layer.ShowAsync(new ShortcutsView(), new DialogOptions(
            Width: 640,
            Height: 640,
            Title: AppLocalization.Translate("Tastenkürzel"),
            CloseOnScrimClick: true));

    /// <summary>A shared screen stays a window of its own: it can go to another monitor.</summary>
    public void ShowScreenShare(Guid channelId, Guid ownerId, string ownerName)
    {
        var window = services.GetRequiredService<ScreenShareViewerWindow>();
        window.ViewModel.Start(channelId, ownerId, ownerName);
        var owner = Owner ?? throw new InvalidOperationException("No dialog owner is available.");
        window.Show(owner);
    }

    public async Task<ScreenCaptureOptions?> ShowScreenShareSetupAsync()
    {
        var view = services.GetRequiredService<ScreenShareSetupView>();
        var result = await Layer.ShowAsync(view, new DialogOptions(
            Width: 580,
            Height: 500,
            Title: AppLocalization.Translate("Bildschirm teilen")));
        return result as ScreenCaptureOptions;
    }

    public async Task ShowImagePreviewAsync(string fileName, byte[] content)
    {
        var view = new ImagePreviewView();
        view.Load(fileName, content);
        await Layer.ShowAsync(view, new DialogOptions(
            Title: fileName,
            Placement: DialogPlacement.Lightbox,
            CloseOnScrimClick: true));
    }

    /// <param name="section">The part the settings open at: a notice leads to what it is about.</param>
    public async Task<bool> ShowSettingsAsync(SettingsSection section = SettingsSection.General)
    {
        var view = services.GetRequiredService<SettingsView>();
        view.ShowSection(section);
        view.ViewModel.CloseRequested += saved => DialogLayer.Close(view, saved);
        var result = await Layer.ShowAsync(view, new DialogOptions(
            Width: 980,
            Height: 720,
            Title: AppLocalization.Translate("Einstellungen"),
            DismissResult: false));
        return result is true;
    }

    public async Task<bool> ShowManageRoomAsync(RoomItemViewModel room)
    {
        var view = services.GetRequiredService<ManageRoomView>();
        view.ViewModel.Initialize(room);
        view.ViewModel.CloseRequested += changed => DialogLayer.Close(view, changed);
        var result = await Layer.ShowAsync(view, new DialogOptions(
            Width: 620,
            Height: 680,
            Title: AppLocalization.Translate("Privaten Raum verwalten"),
            DismissResult: false));
        return result is true;
    }

    public async Task<Guid?> ShowPrivateRoomAsync()
    {
        var view = services.GetRequiredService<PrivateRoomView>();
        view.ViewModel.CloseRequested += roomId => DialogLayer.Close(view, roomId);
        var result = await Layer.ShowAsync(view, new DialogOptions(
            Width: 580,
            Height: 640,
            Title: AppLocalization.Translate("Privater Raum")));
        return result as Guid?;
    }

    public async Task ShowAdminAsync()
    {
        var view = services.GetRequiredService<AdminView>();
        view.ViewModel.CloseRequested += () => DialogLayer.Close(view);
        await Layer.ShowAsync(view, new DialogOptions(
            Width: 1000,
            Height: 740,
            Title: AppLocalization.Translate("Serververwaltung")));
    }
}
