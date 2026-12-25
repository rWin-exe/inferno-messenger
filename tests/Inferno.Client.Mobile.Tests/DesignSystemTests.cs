using Avalonia.Animation;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Headless;
using Avalonia.VisualTree;
using Inferno.Client.Services;
using Xunit;

namespace Inferno.Client.Mobile.Tests;

/// <summary>
/// The shared styles (src/Inferno.Client/Styles) take their sizes and
/// durations from resources that <see cref="ThemeService"/> sets, so the
/// settings "text size" and "reduce motion" reach every control. These tests
/// run the phone app's styles, which include the shared ones.
/// </summary>
public sealed class DesignSystemTests
{
    [Fact]
    public Task Reduce_motion_stops_the_transitions_of_buttons() => RunAsync(() =>
    {
        var button = new Button { Content = "Weiter", Classes = { "secondary" } };
        var window = new Window { Width = 200, Height = 100, Content = button };
        window.Show();
        try
        {
            var transition = BackgroundTransition(button);
            Assert.Equal(TimeSpan.FromMilliseconds(120), transition.Duration);

            new ThemeService().Apply(new AppSettings { ReduceMotion = true });
            Assert.Equal(TimeSpan.Zero, BackgroundTransition(button).Duration);

            new ThemeService().Apply(new AppSettings());
            Assert.Equal(TimeSpan.FromMilliseconds(120), BackgroundTransition(button).Duration);
        }
        finally
        {
            window.Close();
            new ThemeService().Apply(new AppSettings());
        }
    });

    [Fact]
    public Task The_text_size_setting_reaches_text_with_a_style() => RunAsync(() =>
    {
        var title = new TextBlock { Text = "Einstellungen", Classes = { "title" } };
        var body = new TextBlock { Text = "Hallo" };
        var window = new Window { Width = 300, Height = 200, Content = new StackPanel { Children = { title, body } } };
        window.Show();
        try
        {
            var normal = ThemeService.TypeScale("normal", mobile: true);
            new ThemeService().Apply(new AppSettings());
            Assert.Equal(normal["FontSizeTitle"], title.FontSize);
            Assert.Equal(normal["FontSizeBody"], body.FontSize);

            var large = ThemeService.TypeScale("large", mobile: true);
            new ThemeService().Apply(new AppSettings { FontScale = "large" });
            Assert.Equal(large["FontSizeTitle"], title.FontSize);
            Assert.Equal(large["FontSizeBody"], body.FontSize);
        }
        finally
        {
            window.Close();
            new ThemeService().Apply(new AppSettings());
        }
    });

    private static BrushTransition BackgroundTransition(Button button)
    {
        var presenter = button.GetVisualDescendants()
            .OfType<ContentPresenter>()
            .First(candidate => candidate.Name == "PART_ContentPresenter");
        return Assert.Single(
            presenter.Transitions!.OfType<BrushTransition>(),
            transition => transition.Property?.Name == "Background");
    }

    private static Task RunAsync(Action test) =>
        HeadlessUnitTestSession.GetOrStartForAssembly(typeof(DesignSystemTests).Assembly).Dispatch(
            () =>
            {
                test();
                return true;
            },
            CancellationToken.None);
}
