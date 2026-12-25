namespace Inferno.Server.Auth;

/// <summary>
/// The name a session shows in the account's device list and in its
/// sign-in notice: the first product of the request's User-Agent, as
/// "name version" ("Inferno/0.1.0" becomes "Inferno 0.1.0", "curl/8.5.0"
/// becomes "curl 8.5.0"). Only that product: the rest of a browser's header
/// describes the machine in more detail than the list needs, and nothing
/// about the network (no address) is kept at all.
/// </summary>
public static class ClientNames
{
    public const int MaxLength = 64;

    /// <summary>The program's name, or an empty string when the header names none.</summary>
    public static string FromUserAgent(string? userAgent)
    {
        var value = (userAgent ?? string.Empty).AsSpan().TrimStart();
        var name = Token(value);
        if (name.IsEmpty)
        {
            return string.Empty;
        }

        var rest = value[name.Length..];
        var version = rest.StartsWith("/") ? Token(rest[1..]) : [];
        var text = version.IsEmpty ? name.ToString() : $"{name} {version}";
        return text.Length <= MaxLength ? text : text[..MaxLength];
    }

    /// <summary>The leading HTTP token (RFC 9110 <c>tchar</c>, ASCII only) of <paramref name="value"/>.</summary>
    private static ReadOnlySpan<char> Token(ReadOnlySpan<char> value)
    {
        var length = 0;
        while (length < value.Length && IsTokenChar(value[length]))
        {
            length++;
        }

        return value[..length];
    }

    private static bool IsTokenChar(char c) =>
        char.IsAsciiLetterOrDigit(c) || "!#$%&'*+-.^_`|~".Contains(c);
}
