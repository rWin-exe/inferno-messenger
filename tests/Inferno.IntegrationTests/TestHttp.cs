using System.Net.Http.Json;
using System.Text.Json;
using Inferno.Shared.Contracts;

namespace Inferno.IntegrationTests;

internal static class TestHttp
{
    /// <summary>Reads the <c>code</c> extension from an RFC 7807 problem response.</summary>
    public static async Task<string> ReadErrorCodeAsync(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        if (string.IsNullOrWhiteSpace(body))
        {
            return string.Empty;
        }

        using var document = JsonDocument.Parse(body);
        return document.RootElement.TryGetProperty("code", out var code)
            ? code.GetString() ?? string.Empty
            : string.Empty;
    }

    public static async Task<ChannelDto[]> GetChannelsAsync(HttpClient client) =>
        await client.GetFromJsonAsync<ChannelDto[]>("/api/channels") ?? [];

    public static async Task<ChannelDto> CreateRoomAsync(HttpClient adminClient, string name)
    {
        using var response = await adminClient.PostAsJsonAsync(
            "/api/admin/channels",
            new CreateChannelRequest(name, "integration test room"));
        response.EnsureSuccessStatusCode();
        return await InfernoServerFactory.ReadJsonAsync<ChannelDto>(response);
    }
}
