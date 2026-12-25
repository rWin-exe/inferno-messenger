using Avalonia.Controls;
using Avalonia.Interactivity;
using Inferno.Client.Controls;

namespace Inferno.Client.Views;

/// <summary>The overview of the keyboard shortcuts (F1), as a dialog in the window.</summary>
public partial class ShortcutsView : UserControl
{
    public ShortcutsView() => InitializeComponent();

    private void OnCloseClicked(object? sender, RoutedEventArgs e) => DialogLayer.Close(this, null);
}
