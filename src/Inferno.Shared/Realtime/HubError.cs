namespace Inferno.Shared.Realtime;

/// <summary>
/// Helpers for the stable error codes that Inferno hub methods throw.
/// </summary>
public static class HubError
{
    private const string Marker = "HubException: ";

    /// <summary>
    /// Recovers the error code from a SignalR hub error message.
    /// </summary>
    /// <remarks>
    /// ASP.NET Core SignalR does not forward a <c>HubException</c> message
    /// verbatim. With detailed errors enabled it sends
    /// <c>"An unexpected error occurred invoking 'SendMessage' on the server.
    /// HubException: message_invalid"</c>, and without them it drops the code
    /// entirely. The server enables detailed errors and normalizes every
    /// escaping exception to a short code (<c>HubErrorFilter</c>), so the code
    /// is the only part worth showing to a user; this extracts it. Unrecognized
    /// shapes are returned unchanged so nothing is silently swallowed.
    /// </remarks>
    public static string ExtractCode(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return string.Empty;
        }

        var index = message.LastIndexOf(Marker, StringComparison.Ordinal);
        if (index < 0)
        {
            return message;
        }

        var code = message[(index + Marker.Length)..].Trim();

        // Detailed errors may append a stack trace after the message.
        var lineBreak = code.IndexOfAny(['\r', '\n']);
        return lineBreak >= 0 ? code[..lineBreak].Trim() : code;
    }
}
