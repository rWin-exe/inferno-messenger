using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Inferno.Client.Localization;
using Inferno.Client.Models;
using Inferno.Client.ViewModels;

namespace Inferno.Client.Mobile.Views;

/// <summary>
/// The phone settings: a list in groups, each entry a page of its own
/// (<see cref="MobileSettingsSectionPage"/>) pushed onto the app's
/// NavigationPage. Leaving the list saves (ShellView).
/// </summary>
public partial class MobileSettingsView : UserControl
{
    private static readonly Dictionary<string, string> Titles = new(StringComparer.Ordinal)
    {
        ["AppearancePart"] = "Darstellung",
        ["AudioPart"] = "Audio und Voice",
        ["NotificationsPart"] = "Benachrichtigungen",
        ["DownloadsPart"] = "Downloads",
        ["EncryptionPart"] = "Verschlüsselung und Identität",
        ["DevicesPart"] = "Geräte und Anmeldungen",
        ["PasswordPart"] = "Passwort",
        ["TwoFactorPart"] = "Zwei-Faktor-Anmeldung",
        ["PasskeysPart"] = "Passkeys",
        ["ConnectionPart"] = "Verbindung",
        ["AboutPart"] = "Über Inferno",
    };

    private readonly Dictionary<string, ContentPage> _pages = new(StringComparer.Ordinal);
    private SettingsViewModel? _viewModel;

    public MobileSettingsView() => InitializeComponent();

    /// <summary>
    /// Follows the page's own requests (the guide for a lost device) while
    /// it is shown. The view model outlives the page on mobile; a page that
    /// was closed must not keep listening.
    /// </summary>
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (_viewModel is null && DataContext is SettingsViewModel viewModel)
        {
            _viewModel = viewModel;
            _viewModel.SectionRequested += ShowSection;
        }
    }

    /// <summary>Stops following the view model once the settings are left for good.</summary>
    public void Release()
    {
        if (_viewModel is not null)
        {
            _viewModel.SectionRequested -= ShowSection;
            _viewModel = null;
        }
    }

    private NavigationPage? Navigation => this.FindAncestorOfType<NavigationPage>();

    private void OnSectionClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { Tag: string part })
        {
            _ = OpenPartAsync(part, field: null);
        }
    }

    /// <summary>Back from the list: the settings are left (and saved).</summary>
    private void OnCloseClicked(object? sender, RoutedEventArgs e) => _ = Navigation?.PopAsync();

    /// <summary>Opens a part of the settings: a notice leads to what it is about.</summary>
    public void ShowSection(SettingsSection section)
    {
        var (part, field) = section switch
        {
            SettingsSection.General => ((string?)null, (Control?)null),
            SettingsSection.Devices => ("DevicesPart", null),
            SettingsSection.Password => ("PasswordPart", PasswordField),
            SettingsSection.RecoveryKey => ("EncryptionPart", RecoveryKeyField),
            SettingsSection.TwoFactor => ("TwoFactorPart", null),
            SettingsSection.Passkeys => ("PasskeysPart", null),
            _ => ("EncryptionPart", null)
        };
        if (part is not null)
        {
            _ = OpenPartAsync(part, field);
        }
    }

    private async Task OpenPartAsync(string part, Control? field)
    {
        // A page is pushed only once the one before it has arrived: a push
        // during a transition is dropped.
        var navigation = Navigation;
        for (var wait = 0; navigation is null && wait < 50; wait++)
        {
            await Task.Delay(20);
            navigation = Navigation;
        }

        if (navigation is null)
        {
            return;
        }

        for (var wait = 0; navigation.IsNavigating && wait < 100; wait++)
        {
            await Task.Delay(20);
        }

        var page = PageFor(part);
        if (!navigation.NavigationStack.Contains(page))
        {
            await navigation.PushAsync(page);
        }

        if (field is not null)
        {
            Dispatcher.UIThread.Post(
                () =>
                {
                    field.BringIntoView();
                    field.Focus();
                },
                DispatcherPriority.Background);
        }
    }

    private ContentPage PageFor(string part)
    {
        if (_pages.TryGetValue(part, out var page))
        {
            return page;
        }

        var content = SectionParts.Children.OfType<Control>().First(child => child.Name == part);
        SectionParts.Children.Remove(content);
        page = new ContentPage
        {
            Content = new MobileSettingsSectionPage(AppLocalization.Translate(Titles[part]), content) { DataContext = DataContext },
        };
        NavigationPage.SetHasNavigationBar(page, false);
        _pages[part] = page;
        return page;
    }

    /// <summary>The pages of this settings view (to take them off the stack when it closes).</summary>
    public IReadOnlyCollection<ContentPage> SectionPages => _pages.Values;
}
