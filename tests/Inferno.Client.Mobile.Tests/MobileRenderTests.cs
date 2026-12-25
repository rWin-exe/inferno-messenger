using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Logging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using Inferno.Client.Models;
using Inferno.Client.Services;
using Inferno.Shared;
using Inferno.Shared.Contracts;
using Xunit;

namespace Inferno.Client.Mobile.Tests;

/// <summary>
/// Every page of the phone app, rendered with sample data in the dark and
/// the light theme: a binding or template that fails at run time (a missing
/// property, a resource that is not there) breaks the build here instead
/// of showing an empty spot on a phone. Alone, so that what the log
/// collects comes from these pages only.
/// </summary>
[Collection(RenderCollection.Name)]
public sealed class MobileRenderTests
{
    [Theory]
    [InlineData("dark")]
    [InlineData("light")]
    public Task Every_page_renders_without_binding_errors(string theme) =>
        MobileShellViewModelTests.RunAsync(async shell =>
        {
            var lobby = new ChannelDto(Guid.NewGuid(), "Lobby", "Hier trifft sich die Crew.", 0, IsDefault: true,
                CreatedAt: DateTimeOffset.UtcNow.AddDays(-2), UnreadCount: 2, NewestUnreadAt: DateTimeOffset.UtcNow.AddMinutes(-4));
            var raid = new ChannelDto(Guid.NewGuid(), "Raid Night", string.Empty, 1, IsDefault: false,
                CreatedAt: DateTimeOffset.UtcNow.AddDays(-1));
            shell.Server.Channels.AddRange([lobby, raid]);
            var bert = Guid.NewGuid();
            for (var index = 0; index < 4; index++)
            {
                shell.Server.Messages.Add(new MessageDto(
                    Guid.NewGuid(), lobby.Id, bert, "Bert", "#7C9CF5", InfernoRoles.Member, $"Nachricht {index}",
                    DateTimeOffset.UtcNow.AddMinutes(-10 + index), null, null));
            }

            var settings = shell.Settings.Current;
            settings.Theme = theme;
            shell.Settings.Save(settings);
            shell.Services.GetRequiredService<ThemeService>().Apply(settings);

            using var errors = BindingErrors.Capture();
            var view = shell.CreateView();
            var window = new Window { Width = 400, Height = 800, Content = view };
            window.Show();
            var vm = shell.ViewModel;
            vm.SetWindowActive(true);
            await vm.OpenRoomFromMobileAsync(lobby.Id);
            Settle(window);

            // The tabs.
            var tabs = view.GetVisualDescendants().OfType<TabbedPage>().Single();
            for (var tab = 0; tab < 3; tab++)
            {
                tabs.SelectedIndex = tab;
                Settle(window);
            }

            tabs.SelectedIndex = 0;
            Settle(window);

            // The conversation, its message sheet and the member list.
            var navigation = view.FindControl<NavigationPage>("Navigation")!;
            var row = view.GetVisualDescendants().OfType<Button>()
                .First(button => button.Classes.Contains("chatRow") && button.DataContext is RoomItemViewModel { Name: "Lobby" });
            row.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await UntilAsync(window, () => navigation.StackDepth == 2 && !navigation.IsNavigating);
            await UntilAsync(window, () => view.GetVisualDescendants().OfType<Border>().Any(border => border.Classes.Contains("message")));
            view.GetVisualDescendants().OfType<Border>().First(border => border.Classes.Contains("message"))
                .RaiseEvent(new ContextRequestedEventArgs());
            Settle(window);
            Assert.True(MobileBackNavigation.TryHandle());
            vm.IsMemberPanelOpen = true;
            Settle(window);
            vm.IsMemberPanelOpen = false;

            // The settings and every part of them.
            var dialogs = shell.Services.GetRequiredService<DialogService>();
            _ = dialogs.ShowSettingsAsync();
            await UntilAsync(window, () => navigation.StackDepth == 3 && !navigation.IsNavigating);
            foreach (var part in view.GetVisualDescendants().OfType<Button>()
                         .Where(button => button.Classes.Contains("listRow") && button.Tag is string)
                         .ToList())
            {
                part.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                await UntilAsync(window, () => navigation.StackDepth == 4 && !navigation.IsNavigating);
                Assert.True(MobileBackNavigation.TryHandle());
                await UntilAsync(window, () => navigation.StackDepth == 3 && !navigation.IsNavigating);
            }

            window.Close();
            Assert.True(errors.All.Count == 0, string.Join(Environment.NewLine, errors.All.Distinct()));
        });

    [Fact]
    public Task A_broken_binding_is_caught() =>
        MobileShellViewModelTests.RunAsync(_ =>
        {
            using var errors = BindingErrors.Capture();
            var text = new TextBlock { DataContext = new object() };
            text.Bind(TextBlock.TextProperty, new Avalonia.Data.Binding("NoSuchProperty"));
            var window = new Window { Content = text };
            window.Show();
            Settle(window);
            window.Close();

            Assert.NotEmpty(errors.All);
            return Task.CompletedTask;
        });

    private static void Settle(Window window)
    {
        for (var pass = 0; pass < 3; pass++)
        {
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
        }
    }

    private static async Task UntilAsync(Window window, Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (true)
        {
            Settle(window);
            if (condition())
            {
                return;
            }

            Assert.True(DateTime.UtcNow < deadline, "The view did not get there in time.");
            await Task.Delay(20);
        }
    }
}

/// <summary>
/// Collects what Avalonia logs about failed bindings while it is alive, so a
/// render test can check that a window showed without any.
/// </summary>
internal sealed class BindingErrors : ILogSink, IDisposable
{
    private readonly ILogSink? _previous;
    private readonly List<string> _entries = [];

    private BindingErrors()
    {
        _previous = Logger.Sink;
        Logger.Sink = this;
    }

    public static BindingErrors Capture() => new();

    /// <summary>What failed since <see cref="Capture"/>.</summary>
    public IReadOnlyList<string> All
    {
        get
        {
            lock (_entries)
            {
                return [.. _entries];
            }
        }
    }

    public bool IsEnabled(LogEventLevel level, string area) =>
        (level >= LogEventLevel.Warning && area == LogArea.Binding) || _previous?.IsEnabled(level, area) == true;

    public void Log(LogEventLevel level, string area, object? source, string messageTemplate) =>
        Log(level, area, source, messageTemplate, []);

    public void Log(LogEventLevel level, string area, object? source, string messageTemplate, params object?[] propertyValues)
    {
        if (level >= LogEventLevel.Warning && area == LogArea.Binding && source is Visual)
        {
            var message = $"{source.GetType().Name}: {string.Format(System.Globalization.CultureInfo.InvariantCulture, ToFormat(messageTemplate), propertyValues)}";
            lock (_entries)
            {
                _entries.Add(message);
            }
        }

        if (_previous?.IsEnabled(level, area) == true)
        {
            _previous.Log(level, area, source, messageTemplate, propertyValues);
        }
    }

    /// <summary>"{Expression} {Property}" templates as composite format strings.</summary>
    private static string ToFormat(string template)
    {
        var index = 0;
        return System.Text.RegularExpressions.Regex.Replace(template.Replace("{{", "(").Replace("}}", ")"), @"\{[^}]+\}", _ => "{" + index++ + "}");
    }

    public void Dispose() => Logger.Sink = _previous;
}

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class RenderCollection
{
    public const string Name = "Render";
}
