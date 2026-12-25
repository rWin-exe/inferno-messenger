using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using Inferno.Server.Services;
using Inferno.Shared;
using Inferno.Shared.Contracts;
using Inferno.Shared.Realtime;

namespace Inferno.IntegrationTests;

/// <summary>
/// Boots the real Inferno server in-process: the full ASP.NET Core pipeline,
/// EF Core against a throwaway SQLite database, the SignalR hub and the UDP
/// voice relay. Nothing is mocked, so these tests exercise the same code paths
/// a deployed server runs.
/// </summary>
/// <remarks>
/// Settings are passed as environment variables, not through
/// <c>ConfigureAppConfiguration</c>: <c>Program.cs</c> reads the data directory,
/// TLS and voice settings from <c>builder.Configuration</c> *before* it calls
/// <c>Build()</c>, so host-builder callbacks would arrive too late and every
/// factory would collide on the same <c>data</c> directory and its
/// single-instance lock.
/// <para>
/// Environment variables are process-wide, therefore test parallelization is
/// disabled in <c>AssemblyInfo.cs</c>. Each factory restores the previous values
/// on dispose.
/// </para>
/// </remarks>
public sealed class InfernoServerFactory : WebApplicationFactory<Program>
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly Dictionary<string, string?> _previousEnvironment = [];

    private readonly Action<IServiceCollection>? _configureServices;

    private readonly bool _keepData;

    /// <param name="configureServices">
    /// Replaces services of the real server, for tests that have to hold a
    /// request at a precise point (a race) or count what it does.
    /// </param>
    /// <param name="dataDirectory">
    /// An existing data directory to start on (a restart, a restore). It is
    /// then the caller's to remove.
    /// </param>
    public InfernoServerFactory(
        IReadOnlyDictionary<string, string?>? overrides = null,
        Action<IServiceCollection>? configureServices = null,
        string? dataDirectory = null)
    {
        _configureServices = configureServices;
        _keepData = dataDirectory is not null;
        DataDirectory = dataDirectory ?? Path.Combine(Path.GetTempPath(), $"inferno-it-{Guid.NewGuid():N}");

        var values = new Dictionary<string, string?>
        {
            // "Testing", not "Development": appsettings.Development.json points
            // the data directory at the repository's data-dev folder.
            ["ASPNETCORE_ENVIRONMENT"] = "Testing",
            ["Inferno:DataDirectory"] = DataDirectory,
            ["Inferno:Https:Enabled"] = "false",
            ["Inferno:Http:BindAddress"] = "127.0.0.1",
            ["Inferno:Voice:BindAddress"] = "127.0.0.1",
            ["Inferno:Voice:Port"] = "0",
            ["Inferno:Passkeys:Enabled"] = "false",
            ["Inferno:Logging:Level"] = "Warning",
            ["Inferno:Logging:RetainedFileCountLimit"] = "1"
        };

        foreach (var pair in overrides ?? new Dictionary<string, string?>())
        {
            values[pair.Key] = pair.Value;
        }

        foreach (var pair in values)
        {
            var name = ToEnvironmentVariable(pair.Key);
            _previousEnvironment[name] = Environment.GetEnvironmentVariable(name);
            Environment.SetEnvironmentVariable(name, pair.Value);
        }
    }

    public string DataDirectory { get; }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        if (_configureServices is { } configure)
        {
            builder.ConfigureTestServices(configure);
        }
    }

    /// <summary>Maps a configuration key to its environment variable form.</summary>
    private static string ToEnvironmentVariable(string configurationKey) =>
        configurationKey.Replace(":", "__", StringComparison.Ordinal);

    /// <summary>
    /// UDP port the relay actually bound. The tests configure port 0, so the
    /// value is only known once the hosted service has started.
    /// </summary>
    public async Task<int> WaitForVoiceRelayAsync(TimeSpan? timeout = null)
    {
        var deadline = DateTimeOffset.UtcNow + (timeout ?? TimeSpan.FromSeconds(20));
        while (DateTimeOffset.UtcNow < deadline)
        {
            var port = Services.GetRequiredService<VoiceEndpoint>().Port;
            if (port != 0)
            {
                return port;
            }

            await Task.Delay(25);
        }

        throw new TimeoutException("The voice relay did not bind a UDP port in time.");
    }

    /// <summary>Every test client speaks the server's protocol, like the app does.</summary>
    protected override void ConfigureClient(HttpClient client)
    {
        base.ConfigureClient(client);
        client.DefaultRequestHeaders.Add(InfernoInfo.ProtocolHeader, ProtocolValue);
    }

    public static string ProtocolValue { get; } =
        InfernoInfo.ProtocolVersion.ToString(System.Globalization.CultureInfo.InvariantCulture);

    public HttpClient CreateClientWithToken(string accessToken)
    {
        var client = CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        return client;
    }

    public HubConnection CreateHubConnection(
        string? accessToken,
        HttpTransportType transports = HttpTransportType.WebSockets | HttpTransportType.LongPolling)
    {
        var url = new UriBuilder(Server.BaseAddress) { Path = RealtimeNames.HubPath }.Uri;
        return new HubConnectionBuilder()
            .WithUrl(url, options =>
            {
                options.HttpMessageHandlerFactory = _ => Server.CreateHandler();
                options.Headers[InfernoInfo.ProtocolHeader] = ProtocolValue;
                // SignalR's WebSocket transport builds its own ClientWebSocket and
                // ignores HttpMessageHandlerFactory, so it would dial the real
                // localhost:80. Route it through the in-memory TestServer instead.
                // A custom factory also bypasses the client's own bearer header,
                // so attach it here; without it every hub test silently fell
                // back to long polling.
                options.WebSocketFactory = async (context, cancellationToken) =>
                {
                    var webSockets = Server.CreateWebSocketClient();
                    webSockets.ConfigureRequest = request =>
                    {
                        request.Headers[InfernoInfo.ProtocolHeader] = ProtocolValue;
                        if (!string.IsNullOrEmpty(accessToken))
                        {
                            request.Headers.Authorization = $"Bearer {accessToken}";
                        }
                    };

                    return await webSockets.ConnectAsync(context.Uri, cancellationToken);
                };
                options.AccessTokenProvider = () => Task.FromResult(accessToken);
                options.Transports = transports;
            })
            // Must mirror the server's AddJsonProtocol configuration.
            .AddJsonProtocol(json =>
            {
                json.PayloadSerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
                json.PayloadSerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull;
            })
            .Build();
    }

    public static async Task<T> ReadJsonAsync<T>(HttpResponseMessage response)
    {
        var payload = await response.Content.ReadAsStringAsync();
        return JsonSerializer.Deserialize<T>(payload, JsonOptions)
               ?? throw new InvalidOperationException($"Empty body, expected {typeof(T).Name}.");
    }

    /// <summary>Registers the very first account, which the server promotes to admin.</summary>
    public async Task<AuthResponse> RegisterFirstAdminAsync(
        string username = "founder",
        string password = "a-very-long-test-password")
    {
        using var client = CreateClient();
        // As the operator would: the code the server wrote to its log.
        var setupCode = Services.GetRequiredService<Inferno.Server.Auth.SetupCode>().EnsureLogged();
        using var response = await client.PostAsJsonAsync(
            "/api/auth/register",
            new RegisterRequest(username, "Founder", password, setupCode));

        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException(
                $"Admin registration failed ({(int)response.StatusCode}): {await response.Content.ReadAsStringAsync()}");
        }

        return await ReadJsonAsync<AuthResponse>(response);
    }

    /// <summary>Creates an invite as admin, then registers a second account with it.</summary>
    public async Task<AuthResponse> RegisterInvitedUserAsync(
        string adminToken,
        string username,
        string password = "a-very-long-test-password")
    {
        using var adminClient = CreateClientWithToken(adminToken);
        using var inviteResponse = await adminClient.PostAsJsonAsync(
            "/api/admin/invites",
            new CreateInviteRequest(ExpiresInDays: 1, MaxUses: 5));
        inviteResponse.EnsureSuccessStatusCode();
        var invite = await ReadJsonAsync<InviteDto>(inviteResponse);

        if (string.IsNullOrWhiteSpace(invite.Code))
        {
            throw new InvalidOperationException("The invite response did not contain a usable code.");
        }

        using var client = CreateClient();
        using var response = await client.PostAsJsonAsync(
            "/api/auth/register",
            new RegisterRequest(username, username, password, invite.Code));

        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException(
                $"Invited registration failed ({(int)response.StatusCode}): {await response.Content.ReadAsStringAsync()}");
        }

        return await ReadJsonAsync<AuthResponse>(response);
    }

    protected override void Dispose(bool disposing)
    {
        try
        {
            base.Dispose(disposing);
        }
        finally
        {
            foreach (var pair in _previousEnvironment)
            {
                Environment.SetEnvironmentVariable(pair.Key, pair.Value);
            }

            // Best effort: the instance lock and Serilog file handles are only
            // released on process exit, but unlinking works regardless on Linux.
            // Set INFERNO_IT_KEEP_DATA=1 to keep the directory for inspection.
            try
            {
                var keep = _keepData || Environment.GetEnvironmentVariable("INFERNO_IT_KEEP_DATA") == "1";
                if (!keep && Directory.Exists(DataDirectory))
                {
                    Directory.Delete(DataDirectory, recursive: true);
                }
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }
}
