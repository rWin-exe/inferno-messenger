using Avalonia.Controls;
using Inferno.Client.Controls;
using Inferno.Client.Models;
using Inferno.Client.ViewModels;

namespace Inferno.Client.Views;

/// <summary>
/// The search over the messages of the current room or whisper, near the
/// top of the window. Choosing a result closes it with that result.
/// </summary>
public partial class SearchView : UserControl
{
    private SearchResultViewModel? _selected;

    public SearchView()
    {
        InitializeComponent();
    }

    public SearchView(SearchViewModel viewModel) : this()
    {
        ViewModel = viewModel;
        DataContext = viewModel;
        viewModel.ResultActivated += result => _selected = result;
        viewModel.CloseRequested += () => DialogLayer.Close(this, _selected);
    }

    public SearchViewModel ViewModel { get; private set; } = null!;
}
