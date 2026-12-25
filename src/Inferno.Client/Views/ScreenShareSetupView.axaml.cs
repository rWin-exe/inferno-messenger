using Avalonia.Controls;
using Inferno.Client.Controls;
using Inferno.Client.Models;
using Inferno.Client.ViewModels;

namespace Inferno.Client.Views;

public partial class ScreenShareSetupView : UserControl
{
    public ScreenShareSetupView()
    {
        InitializeComponent();
    }

    public ScreenShareSetupView(ScreenShareSetupViewModel viewModel) : this()
    {
        ViewModel = viewModel;
        DataContext = viewModel;
        AttachedToVisualTree += async (_, _) => await viewModel.InitializeAsync();
        viewModel.CloseRequested += result => DialogLayer.Close(this, result);
    }

    public ScreenShareSetupViewModel ViewModel { get; private set; } = null!;
}
