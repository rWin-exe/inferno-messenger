using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Inferno.Client.Controls;
using Xunit;

namespace Inferno.Tests;

/// <summary>
/// Dialogs inside the window (<see cref="DialogLayer"/>): what they give
/// back, what closes them, where the keyboard goes, and that only the
/// topmost one takes input.
/// </summary>
public sealed class DialogLayerTests
{
    [Fact]
    public Task A_dialog_gives_back_what_closed_it() => HeadlessAvalonia.RunAsync(async () =>
    {
        var (window, layer, _) = Show();
        var content = new Button { Content = "OK" };

        var shown = layer.ShowAsync(content, new DialogOptions());
        Assert.True(layer.HasOpenDialog);

        DialogLayer.Close(content, 42);
        Assert.Equal(42, await UntilDone(shown));
        Assert.False(layer.HasOpenDialog);
        window.Close();
    });

    [Fact]
    public Task Esc_closes_a_dialog_with_its_dismiss_result() => HeadlessAvalonia.RunAsync(async () =>
    {
        var (window, layer, _) = Show();
        var field = new TextBox();

        var shown = layer.ShowAsync(field, new DialogOptions(DismissResult: false));
        Dispatcher.UIThread.RunJobs();
        window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);

        Assert.Equal(false, await UntilDone(shown));
        window.Close();
    });

    [Fact]
    public Task Esc_does_nothing_where_a_dialog_does_not_allow_it() => HeadlessAvalonia.RunAsync(async () =>
    {
        var (window, layer, _) = Show();
        var content = new Button { Content = "OK" };

        var shown = layer.ShowAsync(content, new DialogOptions(CloseOnEscape: false));
        Dispatcher.UIThread.RunJobs();
        window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
        Dispatcher.UIThread.RunJobs();
        Assert.False(shown.IsCompleted);

        DialogLayer.Close(content);
        await UntilDone(shown);
        window.Close();
    });

    [Fact]
    public Task Keys_the_dialog_does_not_use_stay_unhandled() => HeadlessAvalonia.RunAsync(async () =>
    {
        // A key marked as handled gets no text input on some platforms
        // (X11): typing in a field of a dialog would do nothing.
        var (window, layer, _) = Show();
        var field = new TextBox();
        var handled = new List<bool>();
        window.AddHandler(
            InputElement.KeyDownEvent,
            (_, e) => handled.Add(e.Handled),
            RoutingStrategies.Bubble,
            handledEventsToo: true);

        var shown = layer.ShowAsync(field, new DialogOptions());
        Dispatcher.UIThread.RunJobs();
        Assert.True(field.IsFocused);
        window.KeyPressQwerty(PhysicalKey.R, RawInputModifiers.None);
        window.KeyTextInput("R");

        Assert.Equal([false], handled);
        Assert.Equal("R", field.Text);

        DialogLayer.Close(field);
        await UntilDone(shown);
        window.Close();
    });

    [Fact]
    public Task The_focus_goes_to_the_marked_element_and_back_after_closing() => HeadlessAvalonia.RunAsync(async () =>
    {
        var (window, layer, outside) = Show();
        outside.Focus();
        var first = new TextBox();
        var marked = new TextBox();
        DialogLayer.SetFocusOnOpen(marked, true);
        var content = new StackPanel { Children = { first, marked } };

        var shown = layer.ShowAsync(content, new DialogOptions());
        Dispatcher.UIThread.RunJobs();
        Assert.True(marked.IsFocused);

        DialogLayer.Close(content);
        await UntilDone(shown);
        Assert.True(outside.IsFocused);
        window.Close();
    });

    [Fact]
    public Task Only_the_topmost_dialog_takes_input() => HeadlessAvalonia.RunAsync(async () =>
    {
        var (window, layer, _) = Show();
        var lower = new Button { Content = "unten" };
        var upper = new Button { Content = "oben" };

        var lowerShown = layer.ShowAsync(lower, new DialogOptions());
        var upperShown = layer.ShowAsync(upper, new DialogOptions());
        Dispatcher.UIThread.RunJobs();
        Assert.False(Frame(lower).IsHitTestVisible);
        Assert.True(Frame(upper).IsHitTestVisible);

        DialogLayer.Close(upper);
        await UntilDone(upperShown);
        Assert.True(layer.HasOpenDialog);
        Assert.True(Frame(lower).IsHitTestVisible);

        DialogLayer.Close(lower);
        await UntilDone(lowerShown);
        Assert.False(layer.HasOpenDialog);
        window.Close();
    });

    private static (Window Window, DialogLayer Layer, Button Outside) Show()
    {
        var outside = new Button { Content = "Hauptfenster" };
        var layer = new DialogLayer();
        var window = new Window
        {
            Width = 800,
            Height = 600,
            Content = new Panel { Children = { outside, layer } }
        };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        return (window, layer, outside);
    }

    private static Control Frame(Control content) =>
        content.Parent is Border { Parent: Control frame } ? frame : throw new InvalidOperationException("Not in a dialog.");

    private static async Task<object?> UntilDone(Task<object?> shown)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (!shown.IsCompleted)
        {
            Assert.True(DateTime.UtcNow < deadline, "The dialog did not close in time.");
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(10);
        }

        return await shown;
    }
}
