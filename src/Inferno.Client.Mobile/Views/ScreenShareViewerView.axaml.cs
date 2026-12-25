using Avalonia.Controls;
using Avalonia.Interactivity;
using Inferno.Client.ViewModels;

namespace Inferno.Client.Mobile.Views;

public partial class ScreenShareViewerView : UserControl
{
    public event Action? CloseRequested;

    public ScreenShareViewerView(ScreenShareViewerViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;
    }

    public ScreenShareViewerView() : this(null!)
    {
    }

    private void OnCloseClick(object? sender, RoutedEventArgs e) =>
        CloseRequested?.Invoke();
}
