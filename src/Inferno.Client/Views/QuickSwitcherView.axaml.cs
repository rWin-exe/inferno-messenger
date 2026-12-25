using Avalonia.Controls;
using Avalonia.Input;
using Inferno.Client.Controls;
using Inferno.Client.ViewModels;

namespace Inferno.Client.Views;

/// <summary>
/// Ctrl+K: type part of a name, Up/Down to choose, Enter to open. The
/// keys work in the field, so the cursor never has to leave it.
/// </summary>
public partial class QuickSwitcherView : UserControl
{
    public QuickSwitcherView()
    {
        InitializeComponent();
    }

    public QuickSwitcherView(QuickSwitcherViewModel viewModel) : this()
    {
        ViewModel = viewModel;
        DataContext = viewModel;
        viewModel.Opened += () => DialogLayer.Close(this);
        QueryBox.AddHandler(KeyDownEvent, OnQueryKeyDown, Avalonia.Interactivity.RoutingStrategies.Tunnel);
    }

    public QuickSwitcherViewModel ViewModel { get; private set; } = null!;

    private void OnQueryKeyDown(object? sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Down:
                ViewModel.Move(1);
                e.Handled = true;
                break;
            case Key.Up:
                ViewModel.Move(-1);
                e.Handled = true;
                break;
            case Key.Enter:
                ViewModel.OpenSelectedCommand.Execute(null);
                e.Handled = true;
                break;
        }

        if (e.Handled && ResultList.SelectedItem is { } selected)
        {
            ResultList.ScrollIntoView(selected);
        }
    }

    private void OnResultTapped(object? sender, TappedEventArgs e)
    {
        if (sender is Control { DataContext: QuickSwitchItem item })
        {
            ViewModel.OpenCommand.Execute(item);
        }
    }
}
