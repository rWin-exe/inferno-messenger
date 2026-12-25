using Avalonia.Controls;
using Inferno.Client.ViewModels;

namespace Inferno.Client.Views;

/// <summary>The server administration, as a large dialog in the main window.</summary>
public partial class AdminView : UserControl
{
    public AdminView()
    {
        InitializeComponent();
    }

    public AdminView(AdminViewModel viewModel) : this()
    {
        ViewModel = viewModel;
        DataContext = viewModel;
        AttachedToVisualTree += async (_, _) => await viewModel.InitializeAsync();
    }

    public AdminViewModel ViewModel { get; private set; } = null!;
}
