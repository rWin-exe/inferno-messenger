using System.Globalization;
using Inferno.Shared.Crypto;

namespace Inferno.Client.Services;

/// <summary>
/// An invitation to a server in one line (and one QR code): its address,
/// the SHA-256 of its TLS public key and an invite code. Opening it fills in
/// the server, trusts exactly that key for it and starts the registration:
/// one paste or scan instead of four fields and a question about the
/// certificate.
/// </summary>
/// <remarks>
/// <c>INFERNO:J:&lt;key, Base32&gt;:&lt;code&gt;:&lt;port&gt;:&lt;host&gt;</c>, in capitals so that
/// a QR code holds it in alphanumeric mode (version 5 for a typical host).
/// The host comes last because an IPv6 address contains colons.
/// </remarks>
/// <param name="KeyPin">The SHA-256 of the server's public key, 64 hex digits (as <see cref="ServerTrust"/> pins it).</param>
/// <param name="Code">The invite code without dashes.</param>
public sealed record InviteLink(string Host, int Port, string KeyPin, string Code)
{
    public const string Prefix = "INFERNO:J:";

    /// <summary>The URI scheme of the line: the systems hand <c>inferno:</c> links to the app.</summary>
    public const string Scheme = "inferno";

    public Uri ServerUri => new UriBuilder(Uri.UriSchemeHttps, Host, Port).Uri;

    /// <summary>The invite code in groups of four, as the server shows it.</summary>
    public string DisplayCode => string.Join('-', Enumerable.Range(0, (Code.Length + 3) / 4)
        .Select(index => Code.Substring(index * 4, Math.Min(4, Code.Length - (index * 4)))));

    public string ToText()
    {
        var key = Convert.FromHexString(KeyPin);
        return string.Create(
            CultureInfo.InvariantCulture,
            $"{Prefix}{Base32.Encode(key)}:{Code}:{Port}:{Host.ToUpperInvariant()}");
    }

    /// <summary>The invitation for <paramref name="serverUri"/> as this device trusts it.</summary>
    public static InviteLink? For(Uri? serverUri, string? keyPin, string inviteCode)
    {
        if (serverUri is null || string.IsNullOrWhiteSpace(keyPin))
        {
            return null;
        }

        var pin = keyPin.Replace(":", string.Empty, StringComparison.Ordinal).Trim().ToUpperInvariant();
        var code = NormalizeCode(inviteCode);

        // An IPv6 address without its brackets: they are not in the QR
        // alphanumeric alphabet, and the host is the last field anyway.
        var host = serverUri.HostNameType == UriHostNameType.IPv6
            ? serverUri.Host.Trim('[', ']')
            : serverUri.IdnHost;
        return pin.Length == 64 && pin.All(Uri.IsHexDigit) && code.Length > 0
            ? new InviteLink(host, serverUri.Port, pin, code)
            : null;
    }

    /// <summary>Reads an invitation pasted or scanned; false for anything else.</summary>
    public static bool TryParse(string? text, out InviteLink? link)
    {
        link = null;
        var value = text?.Trim();
        if (value is null || !value.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        // Key, code and port, then the host with whatever colons it has.
        var parts = value[Prefix.Length..].Split(':', 4);
        if (parts.Length != 4 ||
            Base32.Decode(parts[0].ToUpperInvariant()) is not { Length: 32 } key ||
            NormalizeCode(parts[1]) is not { Length: > 0 and <= 32 } code ||
            !int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var port) ||
            port is < 1 or > 65535)
        {
            return false;
        }

        var host = parts[3].Trim().Trim('[', ']').ToLowerInvariant();
        if (Uri.CheckHostName(host) == UriHostNameType.Unknown)
        {
            return false;
        }

        link = new InviteLink(host, port, Convert.ToHexString(key), code);
        return true;
    }

    /// <summary>
    /// Reads an invitation the system handed over as a link (a click, a
    /// scanned QR code, see <see cref="InviteLinkRouter"/>); false for
    /// anything else. What browsers and systems add on the way does not
    /// count (<see cref="NormalizeLinkText"/>).
    /// </summary>
    public static bool TryParseLink(string? text, out InviteLink? link) =>
        TryParse(NormalizeLinkText(text), out link);

    /// <summary>
    /// True for an <c>inferno:</c> link, an invitation or not: only those are
    /// taken from a command line or a second start. Other arguments (macOS
    /// used to pass <c>-psn_…</c>) are no link to complain about.
    /// </summary>
    public static bool IsLinkText(string? text) =>
        NormalizeLinkText(text).StartsWith(Scheme + ":", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The line as it was written, from a link as the system passes it on:
    /// percent-encoded (<c>%3A</c>), with slashes after the scheme
    /// (<c>inferno://</c>) or at the end (a trailing <c>/</c> some Windows
    /// programs add), with spaces around it. The scheme's case does not
    /// matter to <see cref="TryParse"/>.
    /// </summary>
    internal static string NormalizeLinkText(string? text)
    {
        var value = Uri.UnescapeDataString((text ?? string.Empty).Trim()).Trim().TrimEnd('/');
        var scheme = Scheme + ":";
        return value.StartsWith(scheme, StringComparison.OrdinalIgnoreCase)
            ? string.Concat(scheme, value.AsSpan(scheme.Length).TrimStart('/'))
            : value;
    }

    private static string NormalizeCode(string? code) =>
        new((code ?? string.Empty).Where(char.IsAsciiLetterOrDigit).Select(char.ToUpperInvariant).ToArray());
}
