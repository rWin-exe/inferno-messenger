using Avalonia;
using Avalonia.Controls;
using Avalonia.Logging;
using Avalonia.Threading;
using Microsoft.Extensions.DependencyInjection;
using Inferno.Client;
using Inferno.Client.Models;
using Inferno.Client.Services;
using Inferno.Client.ViewModels;
using Inferno.Client.Views;
using Xunit;

namespace Inferno.Tests;

/// <summary>
/// The windows and dialogs of the desktop app, rendered in the dark and the
/// light theme at desktop size: a binding or template that fails at run
/// time breaks the build here. Runs in the collection that has the client
/// configuration directory to itself, so the log holds only these errors.
/// </summary>
[Collection(ClientConfigDirectoryCollection.Name)]
public sealed class DesktopRenderTests : IDisposable
{
    private readonly string _configDirectory = Path.Combine(Path.GetTempPath(), $"inferno-render-{Guid.NewGuid():N}");
    private readonly string? _previousConfigDirectory = Environment.GetEnvironmentVariable("INFERNO_CONFIG_DIR");

    public DesktopRenderTests()
    {
        HeadlessAvalonia.EnsureInitialized();
        Directory.CreateDirectory(_configDirectory);
        Environment.SetEnvironmentVariable("INFERNO_CONFIG_DIR", _configDirectory);
    }

    [Theory]
    [InlineData("dark")]
    [InlineData("light")]
    public Task Windows_and_dialogs_render_without_binding_errors(string theme) => HeadlessAvalonia.RunAsync(async () =>
    {
        var services = new ServiceCollection();
        App.ConfigureServices(services);
        await using var provider = services.BuildServiceProvider();
        var settings = provider.GetRequiredService<SettingsStore>().Current;
        settings.Theme = theme;
        provider.GetRequiredService<ThemeService>().Apply(settings);

        using var errors = DesktopBindingErrors.Capture();

        // Signing in: the server, an account, an invitation, a new server.
        var login = provider.GetRequiredService<LoginWindow>();
        login.Show();
        Settle(login);
        var vm = login.ViewModel;
        foreach (var step in new Action[]
                 {
                     () => vm.Step = LoginStep.Account,
                     () => vm.IsRegisterMode = true,
                     () => vm.HasAppliedInvite = true,
                     () => vm.IsSetupRequired = true,
                 })
        {
            step();
            Settle(login);
        }

        login.Close();

        // The main window, before anything is loaded.
        var shell = provider.GetRequiredService<ShellWindow>();
        shell.Show();
        Settle(shell);

        // Every dialog in the window.
        Control[] dialogs =
        [
            provider.GetRequiredService<SettingsView>(),
            provider.GetRequiredService<AdminView>(),
            provider.GetRequiredService<PrivateRoomView>(),
            provider.GetRequiredService<ManageRoomView>(),
            provider.GetRequiredService<ScreenShareSetupView>(),
            provider.GetRequiredService<SearchView>(),
            new ShortcutsView(),
            new QuickSwitcherView(new QuickSwitcherViewModel([], [])),
        ];
        foreach (var dialog in dialogs)
        {
            var window = new Window { Width = 1000, Height = 740, Content = dialog };
            window.Show();
            Settle(window);
            window.Close();
        }

        shell.Close();
        Assert.True(errors.All.Count == 0, string.Join(Environment.NewLine, errors.All.Distinct()));
    });

    [Fact]
    public Task A_broken_binding_is_caught() => HeadlessAvalonia.RunAsync(() =>
    {
        using var errors = DesktopBindingErrors.Capture();
        var text = new TextBlock { DataContext = new object() };
        text.Bind(TextBlock.TextProperty, new Avalonia.Data.Binding("NoSuchProperty"));
        var window = new Window { Content = text };
        window.Show();
        Settle(window);
        window.Close();

        Assert.NotEmpty(errors.All);
        return Task.CompletedTask;
    });

    private static void Settle(TopLevel window)
    {
        for (var pass = 0; pass < 3; pass++)
        {
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
        }
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("INFERNO_CONFIG_DIR", _previousConfigDirectory);
        try
        {
            Directory.Delete(_configDirectory, recursive: true);
        }
        catch
        {
        }
    }
}

/// <summary>Collects what Avalonia logs about failed bindings while it is alive.</summary>
internal sealed class DesktopBindingErrors : ILogSink, IDisposable
{
    private readonly ILogSink? _previous;
    private readonly List<string> _entries = [];

    private DesktopBindingErrors()
    {
        _previous = Logger.Sink;
        Logger.Sink = this;
    }

    public static DesktopBindingErrors Capture() => new();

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
            var index = 0;
            var format = System.Text.RegularExpressions.Regex.Replace(messageTemplate, @"\{[^}]+\}", _ => "{" + index++ + "}");
            var message = $"{source.GetType().Name}: {string.Format(System.Globalization.CultureInfo.InvariantCulture, format, propertyValues)}";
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

    public void Dispose() => Logger.Sink = _previous;
}
