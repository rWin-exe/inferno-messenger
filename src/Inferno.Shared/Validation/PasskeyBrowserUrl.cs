namespace Inferno.Shared.Validation;

/// <summary>
/// Builds the browser URL for a passkey ceremony from the server-supplied
/// path. The result is handed to the operating system's URL handler, so it
/// must never be anything but a page on the configured Inferno server: a path
/// such as <c>search-ms:…</c>, <c>file:///…</c> or <c>//evil.example</c>
/// would otherwise resolve to an absolute URI of the server's choosing.
/// </summary>
public static class PasskeyBrowserUrl
{
    public static Uri Build(Uri serverBaseUri, string? browserPath, string? pollSecret)
    {
        ArgumentNullException.ThrowIfNull(serverBaseUri);

        var path = (browserPath ?? string.Empty).TrimStart('/');
        var separator = path.Contains('?', StringComparison.Ordinal) ? '&' : '?';
        var candidate = new Uri(
            serverBaseUri,
            $"{path}{separator}secret={Uri.EscapeDataString(pollSecret ?? string.Empty)}");

        if (!IsSameServer(serverBaseUri, candidate))
        {
            throw new InvalidOperationException("The server returned an invalid passkey address.");
        }

        return candidate;
    }

    public static bool IsSameServer(Uri serverBaseUri, Uri candidate) =>
        candidate.IsAbsoluteUri &&
        candidate.Scheme is "https" or "http" &&
        string.Equals(candidate.Scheme, serverBaseUri.Scheme, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(candidate.IdnHost, serverBaseUri.IdnHost, StringComparison.OrdinalIgnoreCase) &&
        candidate.Port == serverBaseUri.Port &&
        string.IsNullOrEmpty(candidate.UserInfo);
}
