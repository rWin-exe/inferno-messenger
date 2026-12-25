using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using Inferno.Client.ViewModels;

namespace Inferno.Client.Views;

/// <summary>
/// Signing in on the desktop: what Inferno is on the left, the steps on the
/// right (the server, then the account; see <see cref="LoginStep"/>).
/// </summary>
public partial class LoginWindow : Window
{
    public LoginWindow()
    {
        InitializeComponent();
    }

    public LoginWindow(LoginViewModel viewModel) : this()
    {
        ViewModel = viewModel;
        DataContext = viewModel;
        Opened += OnOpened;
        KeyDown += OnKeyDown;
        viewModel.PropertyChanged += OnViewModelPropertyChanged;
    }

    public LoginViewModel ViewModel { get; private set; } = null!;

    private async void OnOpened(object? sender, EventArgs e)
    {
        await ViewModel.OnOpenedAsync();
        FocusStep();
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(LoginViewModel.Step))
        {
            FocusStep();
        }
    }

    /// <summary>The cursor goes where the step starts: the server field, or the user name.</summary>
    private void FocusStep() => Dispatcher.UIThread.Post(
        () =>
        {
            if (ViewModel.IsAccountStep)
            {
                // The first empty field: a known user name leaves the password.
                if (ViewModel.IsRegisterMode)
                {
                    DisplayNameBox.Focus();
                }
                else if (string.IsNullOrEmpty(ViewModel.Username))
                {
                    UsernameBox.Focus();
                }
                else
                {
                    PasswordBox.Focus();
                }
            }
            else
            {
                ServerBox.Focus();
            }
        },
        DispatcherPriority.Loaded);

    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || e.KeyModifiers.HasFlag(KeyModifiers.Shift) || DialogLayer.HasOpenDialog)
        {
            return;
        }

        // While the code from the browser is asked for, Enter confirms the
        // code. It used to run the password sign-in instead, which replaced
        // the hint by "enter user name and password".
        if (ViewModel.IsPasskeyCodeRequired)
        {
            if (ViewModel.ConfirmPasskeyCodeCommand.CanExecute(null))
            {
                ViewModel.ConfirmPasskeyCodeCommand.Execute(null);
            }

            e.Handled = true;
            return;
        }

        if (!ViewModel.IsAccountStep)
        {
            if (!string.IsNullOrWhiteSpace(ViewModel.ServerUrl) && ViewModel.ProbeServerCommand.CanExecute(null))
            {
                ViewModel.ProbeServerCommand.Execute(null);
            }

            e.Handled = true;
            return;
        }

        if (ViewModel.CanSubmit && ViewModel.ConnectCommand.CanExecute(null))
        {
            ViewModel.ConnectCommand.Execute(null);
            e.Handled = true;
        }
    }
}
