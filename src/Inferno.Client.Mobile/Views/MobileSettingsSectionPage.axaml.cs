using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.VisualTree;

namespace Inferno.Client.Mobile.Views;

/// <summary>
/// A part of the phone settings (audio, devices, password, …) as a page of
/// its own, pushed from the list in <see cref="MobileSettingsView"/>.
/// </summary>
public partial class MobileSettingsSectionPage : UserControl
{
    public MobileSettingsSectionPage() => InitializeComponent();

    public MobileSettingsSectionPage(string title, Control content) : this()
    {
        TitleText.Text = title;
        Card.Child = content;
    }

    private void OnBackClicked(object? sender, RoutedEventArgs e) =>
        _ = this.FindAncestorOfType<NavigationPage>()?.PopAsync();
}
