using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;

namespace Inferno.Client.Mobile.Views;

public partial class MobilePrivateRoomView : UserControl
{
    private bool _focusJoinCodeWhenShown;

    public MobilePrivateRoomView() => InitializeComponent();

    /// <summary>
    /// Puts the cursor into the room code field, for "Mit Raumcode beitreten". The page is pushed after
    /// the current transition, so this waits until it is on screen.
    /// </summary>
    public void FocusJoinCode()
    {
        if (IsLoaded)
        {
            FocusJoinCodeNow();
            return;
        }

        _focusJoinCodeWhenShown = true;
    }

    protected override void OnLoaded(RoutedEventArgs e)
    {
        base.OnLoaded(e);
        if (_focusJoinCodeWhenShown)
        {
            _focusJoinCodeWhenShown = false;
            Dispatcher.UIThread.Post(FocusJoinCodeNow, DispatcherPriority.Background);
        }
    }

    private void FocusJoinCodeNow()
    {
        JoinCodeBox.BringIntoView();
        JoinCodeBox.Focus();
    }
}
