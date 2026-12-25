using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Inferno.Client.Services;
using Inferno.Shared;
using Inferno.Shared.Contracts;
using Inferno.Shared.Realtime;
using Xunit;

namespace Inferno.IntegrationTests;

/// <summary>
/// Server and app speak exactly one protocol. A request without this
/// server's protocol number is refused with a code the app can explain; an
/// app that meets a server of another protocol says so before signing in.
/// </summary>
public sealed class ProtocolGateTests
{
    [Fact]
    public async Task An_api_request_without_the_protocol_number_is_refused()
    {
        await using var factory = new InfernoServerFactory();
        var admin = await factory.RegisterFirstAdminAsync();
        using var raw = factory.Server.CreateClient();
        raw.DefaultRequestHeaders.Authorization = new("Bearer", admin.AccessToken);

        using var missing = await raw.GetAsync("/api/channels");
        await AssertMismatchAsync(missing);

        raw.DefaultRequestHeaders.Add(InfernoInfo.ProtocolHeader, (InfernoInfo.ProtocolVersion - 1).ToString(System.Globalization.CultureInfo.InvariantCulture));
        using var older = await raw.GetAsync("/api/channels");
        await AssertMismatchAsync(older);

        // The same request with the right number goes through.
        using var client = factory.CreateClientWithToken(admin.AccessToken);
        using var accepted = await client.GetAsync("/api/channels");
        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
    }

    [Fact]
    public async Task The_server_description_is_open_and_names_the_protocol()
    {
        await using var factory = new InfernoServerFactory();
        using var raw = factory.Server.CreateClient();

        var info = await raw.GetFromJsonAsync<ServerInfoDto>("/api/server/info");

        Assert.NotNull(info);
        Assert.Equal(InfernoInfo.ProtocolVersion, info.ProtocolVersion);
    }

    [Fact]
    public async Task The_hub_refuses_a_connection_without_the_protocol_number()
    {
        await using var factory = new InfernoServerFactory();
        var admin = await factory.RegisterFirstAdminAsync();
        using var raw = factory.Server.CreateClient();
        raw.DefaultRequestHeaders.Authorization = new("Bearer", admin.AccessToken);

        using var negotiate = await raw.PostAsync($"{RealtimeNames.HubPath}/negotiate?negotiateVersion=1", content: null);

        await AssertMismatchAsync(negotiate);
    }

    [Fact]
    public async Task The_app_refuses_a_server_of_another_protocol_before_signing_in()
    {
        await using var factory = new InfernoServerFactory();
        await factory.RegisterFirstAdminAsync();
        var directory = Path.Combine(Path.GetTempPath(), $"inferno-client-{Guid.NewGuid():N}");
        try
        {
            var api = new InfernoApiClient(new AppSession(), new ServerTrust(), new SessionStore(ClientDevice.PathsIn(directory)));
            api.Configure(factory.Server.BaseAddress, new OtherProtocol(factory.Server.CreateHandler()));

            var refused = await Assert.ThrowsAsync<ProtocolMismatchException>(() => api.GetServerInfoAsync());

            Assert.Equal(InfernoInfo.ProtocolVersion + 1, refused.ServerProtocol);
            Assert.Contains("aktualisiere Inferno", ErrorMessages.For(refused), StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    private static async Task AssertMismatchAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("protocol_mismatch", problem.RootElement.GetProperty("code").GetString());
        Assert.Equal(InfernoInfo.ProtocolVersion, problem.RootElement.GetProperty("serverProtocol").GetInt32());
    }

    /// <summary>A server one protocol ahead, as the app sees it.</summary>
    private sealed class OtherProtocol(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = await base.SendAsync(request, cancellationToken);
            if (request.RequestUri?.AbsolutePath.EndsWith("/api/server/info", StringComparison.Ordinal) == true)
            {
                var info = await response.Content.ReadFromJsonAsync<ServerInfoDto>(cancellationToken);
                response.Content = new StringContent(
                    JsonSerializer.Serialize(info! with { ProtocolVersion = InfernoInfo.ProtocolVersion + 1 }, JsonSerializerOptions.Web),
                    Encoding.UTF8,
                    "application/json");
            }

            return response;
        }
    }
}
