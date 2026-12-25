using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Inferno.Client.ViewModels;

namespace Inferno.Client.Mobile.Views;

/// <summary>
/// Signing in on a phone: a welcome with the two ways in (an invitation,
/// or an existing account), then the server and the account as steps of
/// their own (<see cref="LoginStep"/>).
/// </summary>
public partial class LoginView : UserControl
{
    public LoginView(LoginViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;
        if (viewModel is null)
        {
            return;
        }

        viewModel.PropertyChanged += OnViewModelPropertyChanged;
        AddHandler(KeyDownEvent, OnKeyDown, RoutingStrategies.Bubble);
    }

    public LoginView() : this(null!)
    {
    }

    private LoginViewModel ViewModel => (LoginViewModel)DataContext!;

    /// <summary>"Paste invitation": what the clipboard holds, if it is one.</summary>
    private async void OnPasteInviteClicked(object? sender, RoutedEventArgs e)
    {
        string? text = null;
        try
        {
            if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
            {
                text = await clipboard.TryGetTextAsync();
            }
        }
        catch (Exception)
        {
            // No clipboard to read: the server step asks for the address.
        }

        await ViewModel.PasteInviteAsync(text);
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(LoginViewModel.Step) && ViewModel.IsServerStep)
        {
            Dispatcher.UIThread.Post(() => ServerBox.Focus(), DispatcherPriority.Loaded);
        }
    }

    // The keyboard's Go/Done key: on to the next step, or sign in.
    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
        {
            return;
        }

        if (ViewModel.IsServerStep && ViewModel.ProbeServerCommand.CanExecute(null)
            && !string.IsNullOrWhiteSpace(ViewModel.ServerUrl))
        {
            ViewModel.ProbeServerCommand.Execute(null);
            e.Handled = true;
        }
        else if (ViewModel.IsAccountStep && ViewModel.CanSubmit && ViewModel.ConnectCommand.CanExecute(null))
        {
            ViewModel.ConnectCommand.Execute(null);
            e.Handled = true;
        }
    }
}
