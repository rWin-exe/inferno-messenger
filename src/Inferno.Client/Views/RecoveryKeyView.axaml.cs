using Avalonia.Controls;
using Inferno.Client.Controls;
using Inferno.Client.Services;
using Inferno.Client.ViewModels;

namespace Inferno.Client.Views;

/// <summary>The account's recovery key, to copy, save and confirm as kept (see <see cref="RecoveryKeyViewModel"/>).</summary>
public partial class RecoveryKeyView : UserControl
{
    public RecoveryKeyView()
    {
        InitializeComponent();
    }

    public RecoveryKeyView(RecoveryKeyViewModel viewModel) : this()
    {
        DataContext = viewModel;
        viewModel.SaveTextFileAsync = (title, name, content) =>
            TextFiles.SaveAsync(TopLevel.GetTopLevel(this)!.StorageProvider, title, name, content);
        viewModel.CloseRequested += () => DialogLayer.Close(this);
    }
}
