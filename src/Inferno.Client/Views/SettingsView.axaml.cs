using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Inferno.Client.Localization;
using Inferno.Client.Models;
using Inferno.Client.Services;
using Inferno.Client.ViewModels;

namespace Inferno.Client.Views;

/// <summary>The settings, as a large dialog in the main window with the sections on the left.</summary>
public partial class SettingsView : UserControl
{
    private SettingsSection? _pendingSection;
    private bool _initialized;

    public SettingsView()
    {
        InitializeComponent();
    }

    public SettingsView(SettingsViewModel viewModel) : this()
    {
        ViewModel = viewModel;
        viewModel.PickDownloadFolderAsync = PickDownloadFolderAsync;
        viewModel.UriLauncher = uri => TopLevel.GetTopLevel(this)!.Launcher.LaunchUriAsync(uri);
        viewModel.SectionRequested += ShowSection;
        DataContext = viewModel;
        AttachedToVisualTree += async (_, _) =>
        {
            await viewModel.InitializeAsync();
            _initialized = true;
            if (_pendingSection is { } section)
            {
                _pendingSection = null;
                ShowSection(section);
            }
        };
        KeyDown += OnKeyDown;
        DetachedFromVisualTree += async (_, _) =>
        {
            viewModel.SectionRequested -= ShowSection;
            await viewModel.CleanupAsync();
        };
    }

    public SettingsViewModel ViewModel { get; private set; } = null!;

    /// <summary>
    /// Opens the tab of <paramref name="section"/> and, once the page has
    /// its content, scrolls it into view and puts the cursor into its first
    /// field. Asked before the window opens, the scrolling waits for that.
    /// </summary>
    public void ShowSection(SettingsSection section)
    {
        if (section == SettingsSection.General)
        {
            return;
        }

        Tabs.SelectedItem = SecurityTab;
        if (!_initialized)
        {
            _pendingSection = section;
            return;
        }

        var (target, field) = section switch
        {
            SettingsSection.Devices => ((Control)DevicesSection, (Control?)null),
            SettingsSection.Password => (PasswordSection, PasswordField),
            SettingsSection.RecoveryKey => (RecoveryKeySection, RecoveryKeyField),
            SettingsSection.TwoFactor => (TwoFactorSection, null),
            SettingsSection.Passkeys => (PasskeysSection, null),
            _ => (SecurityTop, null)
        };

        // After the layout of the newly selected tab: before it, the target
        // has no place to scroll to.
        Dispatcher.UIThread.Post(() =>
        {
            target.BringIntoView();
            field?.Focus();
        }, DispatcherPriority.Background);
    }

    private async Task<DownloadFolderChoice?> PickDownloadFolderAsync()
    {
        var folders = await TopLevel.GetTopLevel(this)!.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = AppLocalization.Translate("Download-Ordner auswählen"),
            AllowMultiple = false
        });
        var folder = folders.FirstOrDefault();
        if (folder is null)
        {
            return null;
        }

        var localPath = folder.TryGetLocalPath();
        return new DownloadFolderChoice(
            localPath ?? folder.Path.ToString(),
            localPath ?? folder.Name);
    }

    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (!ViewModel.IsCapturingPushToTalkKey)
        {
            return;
        }

        if (e.Key == Key.Escape)
        {
            ViewModel.IsCapturingPushToTalkKey = false;
            e.Handled = true;
            return;
        }

        ViewModel.CapturePushToTalkKey(e.Key.ToString());
        e.Handled = true;
    }
}
