using Avalonia.Controls;
using Avalonia.Interactivity;
using Inferno.Client.ViewModels;

namespace Inferno.Client.Views;

public partial class ScreenShareViewerWindow : Window
{
    public ScreenShareViewerWindow()
    {
        InitializeComponent();
    }

    public ScreenShareViewerWindow(ScreenShareViewerViewModel viewModel) : this()
    {
        ViewModel = viewModel;
        DataContext = viewModel;
        viewModel.CloseRequested += Close;
        Closed += async (_, _) => await viewModel.StopAsync();
    }

    public ScreenShareViewerViewModel ViewModel { get; private set; } = null!;

    private void OnCloseClick(object? sender, RoutedEventArgs e) => Close();
}
