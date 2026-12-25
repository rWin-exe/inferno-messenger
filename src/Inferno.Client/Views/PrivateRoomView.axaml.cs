using Avalonia.Controls;
using Inferno.Client.ViewModels;

namespace Inferno.Client.Views;

public partial class PrivateRoomView : UserControl
{
    public PrivateRoomView()
    {
        InitializeComponent();
    }

    public PrivateRoomView(PrivateRoomViewModel viewModel) : this()
    {
        ViewModel = viewModel;
        DataContext = viewModel;
    }

    public PrivateRoomViewModel ViewModel { get; private set; } = null!;
}
