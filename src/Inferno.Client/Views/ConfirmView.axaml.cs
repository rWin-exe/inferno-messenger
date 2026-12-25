using Avalonia.Controls;
using Avalonia.Interactivity;
using Inferno.Client.Controls;
using Inferno.Client.Localization;

namespace Inferno.Client.Views;

/// <summary>
/// A question with two answers, shown inside the window by
/// <see cref="Services.DialogService.ConfirmAsync"/>. One that removes or
/// ends something says so with a warning sign and a red button.
/// </summary>
public partial class ConfirmView : UserControl
{
    public ConfirmView()
    {
        InitializeComponent();
    }

    public ConfirmView(string title, string message, string confirmText, string cancelText, bool danger) : this()
    {
        TitleText.Text = AppLocalization.Translate(title);
        MessageText.Text = AppLocalization.Translate(message);
        ConfirmButton.Content = AppLocalization.Translate(confirmText);
        CancelButton.Content = AppLocalization.Translate(cancelText);

        if (danger)
        {
            Classes.Add("danger");
            ConfirmButton.Classes.Remove("primary");
            ConfirmButton.Classes.Add("dangerSolid");
        }
    }

    private void OnCancel(object? sender, RoutedEventArgs e) => DialogLayer.Close(this, false);

    private void OnConfirm(object? sender, RoutedEventArgs e) => DialogLayer.Close(this, true);
}
