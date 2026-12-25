using Avalonia.Headless;
using Microsoft.Extensions.DependencyInjection;
using Inferno.Client;
using Inferno.Client.ViewModels;
using Xunit;

// One application for all view tests; the composition tests need it set up too.
[assembly: AvaloniaTestIsolation(AvaloniaTestIsolationLevel.PerAssembly)]

namespace Inferno.Tests;

/// <summary>
/// Builds the desktop client's real service container and resolves every
/// view model, so a constructor that touches a field before assigning it or a
/// missing registration fails here instead of at sign-in.
/// </summary>
[Collection(ClientConfigDirectoryCollection.Name)]
public sealed class ClientCompositionTests : IDisposable
{
    private readonly string _configDirectory = Path.Combine(
        Path.GetTempPath(),
        $"inferno-client-composition-{Guid.NewGuid():N}");
    private readonly string? _previousConfigDirectory = Environment.GetEnvironmentVariable("INFERNO_CONFIG_DIR");

    public ClientCompositionTests()
    {
        HeadlessAvalonia.EnsureInitialized();
        Directory.CreateDirectory(_configDirectory);
        Environment.SetEnvironmentVariable("INFERNO_CONFIG_DIR", _configDirectory);
    }

    [Theory]
    [InlineData(typeof(LoginViewModel))]
    [InlineData(typeof(ShellViewModel))]
    [InlineData(typeof(SettingsViewModel))]
    [InlineData(typeof(AdminViewModel))]
    [InlineData(typeof(SearchViewModel))]
    [InlineData(typeof(PrivateRoomViewModel))]
    [InlineData(typeof(ManageRoomViewModel))]
    [InlineData(typeof(ScreenShareViewerViewModel))]
    public async Task View_model_can_be_created_from_the_app_container(Type viewModelType)
    {
        var services = new ServiceCollection();
        App.ConfigureServices(services);
        await using var provider = services.BuildServiceProvider();

        var viewModel = provider.GetRequiredService(viewModelType);

        (viewModel as IDisposable)?.Dispose();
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

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class ClientConfigDirectoryCollection
{
    public const string Name = "Client config directory";
}

/// <summary>
/// One headless Avalonia for the whole test assembly. View models read
/// embedded assets (emoji data) through Avalonia's asset loader, which only
/// exists once a platform is set up; view tests run on its UI thread.
/// </summary>
internal static class HeadlessAvalonia
{
    private static HeadlessUnitTestSession Session =>
        HeadlessUnitTestSession.GetOrStartForAssembly(typeof(HeadlessAvalonia).Assembly);

    public static void EnsureInitialized() =>
        Session.Dispatch(() => true, CancellationToken.None).GetAwaiter().GetResult();

    /// <summary>Runs <paramref name="test"/> on the UI thread of the headless platform.</summary>
    public static Task RunAsync(Func<Task> test) =>
        Session.Dispatch(
            async () =>
            {
                await test();
                return true;
            },
            CancellationToken.None);
}
