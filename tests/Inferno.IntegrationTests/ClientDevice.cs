using Inferno.Client.Services;
using Inferno.Shared.Contracts;

namespace Inferno.IntegrationTests;

/// <summary>
/// One device of an account as the real client runs it (session, API client,
/// E2EE service with its key store on disk), talking to the in-process
/// server. What two devices or two accounts do to each other is only visible
/// with both ends real.
/// </summary>
internal sealed class ClientDevice : IDisposable
{
    public const string Password = "a-very-long-test-password";

    private readonly bool _ownsDirectory;

    private ClientDevice(
        string directory,
        bool ownsDirectory,
        AppPaths paths,
        AppSession session,
        InfernoApiClient api,
        E2eeService e2ee,
        List<string> requests)
    {
        Requests = requests;
        Directory = directory;
        _ownsDirectory = ownsDirectory;
        Paths = paths;
        Session = session;
        Api = api;
        E2ee = e2ee;
    }

    /// <summary>The device's configuration directory (settings, session, device keys).</summary>
    public string Directory { get; }
    public AppPaths Paths { get; }
    public AppSession Session { get; }
    public InfernoApiClient Api { get; }
    public E2eeService E2ee { get; }
    public Guid UserId => Session.User!.Id;

    /// <summary>Method and path of every request this device made, in order.</summary>
    public List<string> Requests { get; }

    /// <summary>
    /// Signs in and sets up E2EE, as the client does at start.
    /// <paramref name="directory"/> names an existing configuration
    /// directory: the same device started again. <paramref name="between"/>
    /// puts a handler between this device and the server: what somebody on
    /// the way (or the server itself) would do to its requests.
    /// </summary>
    public static async Task<ClientDevice> SignInAsync(
        InfernoServerFactory factory,
        string username,
        string? directory = null,
        string password = Password,
        Func<HttpMessageHandler, HttpMessageHandler>? between = null,
        bool withoutKeychain = false)
    {
        var ownsDirectory = directory is null;
        directory ??= Path.Combine(Path.GetTempPath(), $"inferno-client-{Guid.NewGuid():N}");
        var paths = PathsIn(directory, withoutKeychain);
        var session = new AppSession();
        var api = new InfernoApiClient(session, new ServerTrust(), new SessionStore(paths));
        var requests = new List<string>();
        var server = factory.Server.CreateHandler();
        api.Configure(factory.Server.BaseAddress, new RecordingHandler(requests, between?.Invoke(server) ?? server));
        var info = await api.GetServerInfoAsync();
        var auth = await api.LoginAsync(new LoginRequest(username, password));
        session.Set(auth, info, factory.Server.BaseAddress, null);
        var e2ee = new E2eeService(api, session, paths);
        await e2ee.InitializeAsync();
        if (e2ee.IsReady)
        {
            // Registration starts this in the background; here it is done
            // before the test looks.
            await e2ee.RefreshAccountIdentityAsync();
        }

        return new ClientDevice(directory, ownsDirectory, paths, session, api, e2ee, requests);
    }

    /// <summary>
    /// <see cref="AppPaths"/> reads its directory from the environment. The
    /// integration tests run one at a time, so setting it for the moment of
    /// construction is safe.
    /// </summary>
    internal static AppPaths PathsIn(string directory, bool withoutKeychain = false)
    {
        var previous = Environment.GetEnvironmentVariable("INFERNO_CONFIG_DIR");
        Environment.SetEnvironmentVariable("INFERNO_CONFIG_DIR", directory);
        try
        {
            // A system without a keychain, if asked for; else the tests' own.
            return withoutKeychain ? new AppPaths { KeyProtector = null } : new AppPaths();
        }
        finally
        {
            Environment.SetEnvironmentVariable("INFERNO_CONFIG_DIR", previous);
        }
    }

    private sealed class RecordingHandler(List<string> requests, HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            lock (requests)
            {
                requests.Add($"{request.Method} {request.RequestUri?.AbsolutePath}");
            }

            return base.SendAsync(request, cancellationToken);
        }
    }

    public void Dispose()
    {
        // As when the app exits: what waits to be saved is saved, and nothing
        // still under way writes into a directory the next device of the
        // test (same folder, possibly another keychain) is using.
        try
        {
            E2ee.FlushPendingAsync().Wait(TimeSpan.FromSeconds(10));
        }
        catch (AggregateException)
        {
        }

        E2ee.StopWriting();
        if (!_ownsDirectory)
        {
            return;
        }

        try
        {
            System.IO.Directory.Delete(Directory, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
