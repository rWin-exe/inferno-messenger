using Avalonia.Controls;
using Inferno.Client.ViewModels;

namespace Inferno.Client.Views;

public partial class ManageRoomView : UserControl
{
    public ManageRoomView()
    {
        InitializeComponent();
    }

    public ManageRoomView(ManageRoomViewModel viewModel) : this()
    {
        ViewModel = viewModel;
        DataContext = viewModel;
        AttachedToVisualTree += async (_, _) => await viewModel.LoadAsync();
    }

    public ManageRoomViewModel ViewModel { get; private set; } = null!;
}
