using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Inferno.Shared.Contracts;

namespace Inferno.Client.Mobile.Tests;

/// <summary>
/// The few answers of a server the mobile shell asks for in these tests,
/// handed to the app's <c>InfernoApiClient</c> in place of the network. It
/// remembers every request; anything it does not know is a 404.
/// </summary>
internal sealed class StubServer : HttpMessageHandler
{
    private readonly Lock _gate = new();
    private readonly List<string> _requests = [];

    public List<ChannelDto> Channels { get; } = [];

    /// <summary>The history of every room: each room gets the messages sent in it.</summary>
    public List<MessageDto> Messages { get; } = [];

    /// <summary>The changes of the disappearing-message timer every room reports.</summary>
    public List<DisappearingTimerChangeDto> TimerChanges { get; } = [];

    /// <summary>The room list fails with a server error while set.</summary>
    public volatile bool FailChannels;

    /// <summary>Every request as method and path, in order.</summary>
    public IReadOnlyList<string> Requests
    {
        get
        {
            lock (_gate)
            {
                return [.. _requests];
            }
        }
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var path = request.RequestUri!.AbsolutePath;
        var method = request.Method.Method;
        lock (_gate)
        {
            _requests.Add($"{method} {path}");
        }

        if (method == "GET" && path == "/api/channels")
        {
            return FailChannels
                ? new HttpResponseMessage(HttpStatusCode.InternalServerError)
                {
                    Content = JsonContent.Create(new { code = "internal_error" })
                }
                : Json(Channels);
        }

        if (method == "GET" && path.StartsWith("/api/channels/", StringComparison.Ordinal) && path.EndsWith("/messages", StringComparison.Ordinal))
        {
            return Json(new MessagePageDto(
                [.. Messages.Where(message => path.Contains($"/{message.ChannelId:D}/", StringComparison.Ordinal))],
                HasMore: false));
        }

        if (method == "GET" && path.StartsWith("/api/channels/", StringComparison.Ordinal) && path.EndsWith("/timer/changes", StringComparison.Ordinal))
        {
            return Json(TimerChanges);
        }

        if (method == "PATCH" && path == "/api/me")
        {
            var update = await request.Content!.ReadFromJsonAsync<UpdateProfileRequest>(JsonSerializerOptions.Web, cancellationToken);
            return Json(MobileShellViewModelTests.User with { DisplayName = update!.DisplayName, Status = update.Status });
        }

        if ((method == "GET" && path.StartsWith("/api/screenshare/", StringComparison.Ordinal)) ||
            (method == "POST" && path == "/api/auth/logout"))
        {
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        }

        return new HttpResponseMessage(HttpStatusCode.NotFound)
        {
            Content = JsonContent.Create(new { code = "not_found" })
        };
    }

    private static HttpResponseMessage Json<T>(T value) => new(HttpStatusCode.OK)
    {
        Content = JsonContent.Create(value, options: JsonSerializerOptions.Web)
    };
}
