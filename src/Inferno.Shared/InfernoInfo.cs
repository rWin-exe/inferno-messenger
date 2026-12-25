using System.Reflection;

namespace Inferno.Shared;

public static class InfernoInfo
{
    public const string Name = "Inferno";

    /// <summary>
    /// The version of this build, from <c>&lt;Version&gt;</c> in
    /// <c>Directory.Build.props</c> by way of the assembly attributes. No other
    /// copy of the number exists in the code, so a release cannot report a
    /// version it is not.
    /// </summary>
    public static string Version { get; } = ReadVersion();

    /// <summary>
    /// The one protocol this build speaks: REST API, hub, and the formats of
    /// keys and encrypted content. Server and app accept nothing else; a
    /// change that an older counterpart would misread raises this number.
    /// There is no negotiation and no fallback (see docs/ROADMAP.md).
    /// </summary>
    public const int ProtocolVersion = 17;

    /// <summary>Request header that carries <see cref="ProtocolVersion"/> on every API and hub request.</summary>
    public const string ProtocolHeader = "Inferno-Protocol";
    public const string ProductLine = "Your server. Your crew. Nobody listens in.";

    private static string ReadVersion()
    {
        var assembly = typeof(InfernoInfo).Assembly;
        var informational = assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
            .InformationalVersion;
        if (!string.IsNullOrWhiteSpace(informational))
        {
            // "0.1.0+<commit>": everything after '+' is build metadata.
            var metadata = informational.IndexOf('+');
            return metadata < 0 ? informational : informational[..metadata];
        }

        return assembly.GetName().Version?.ToString(3) ?? "0.0.0";
    }
}

/// <summary>
/// Effective protocol and content limits. The server binds these from
/// configuration, clamps them via <see cref="Normalize"/> and publishes the
/// result in <c>ServerInfoDto.Limits</c> so clients validate against the same
/// numbers instead of a compiled-in copy.
/// </summary>
public sealed class InfernoLimits
{
    public static readonly InfernoLimits Default = new();

    public int UsernameMinLength { get; set; } = 3;
    public int UsernameMaxLength { get; set; } = 24;
    public int DisplayNameMinLength { get; set; } = 2;
    public int DisplayNameMaxLength { get; set; } = 32;
    public int PasswordMinLength { get; set; } = 10;
    public int PasswordMaxLength { get; set; } = 128;
    public int ChannelNameMinLength { get; set; } = 2;
    public int ChannelNameMaxLength { get; set; } = 32;
    public int ChannelTopicMaxLength { get; set; } = 120;
    public int MessageMaxLength { get; set; } = 2000;
    public int MessagePageSize { get; set; } = 50;
    public int MaxAttachmentsPerMessage { get; set; } = 8;
    public long MaxAttachmentBytes { get; set; } = 25L * 1024 * 1024;

    /// <summary>
    /// The highest file limit a server can be configured with. Uploads,
    /// downloads and both encryptions stream in blocks, so the size only
    /// costs disk space and time.
    /// </summary>
    public const long MaxAttachmentBytesLimit = 4L * 1024 * 1024 * 1024;
    public int StatusMaxLength { get; set; } = 64;
    public int InviteCodeLength { get; set; } = 12;
    public int MaxConnectionsPerUser { get; set; } = 5;

    public InfernoLimits Clone() => (InfernoLimits)MemberwiseClone();

    /// <summary>
    /// Clamps every value into a safe range and repairs inverted min/max pairs.
    /// Called by the server before the limits are used or published; a client
    /// that receives limits from an older or hand-edited server re-clamps them
    /// for the same reason.
    /// </summary>
    public void Normalize()
    {
        // The upper bounds intentionally match the persisted columns in
        // InfernoDbContext. A config value above them would only pass because
        // SQLite does not enforce HasMaxLength; it would still be outside the
        // schema contract and break on a stricter provider.
        UsernameMinLength = Math.Clamp(UsernameMinLength, 1, 24);
        UsernameMaxLength = Math.Clamp(UsernameMaxLength, UsernameMinLength, 24);
        DisplayNameMinLength = Math.Clamp(DisplayNameMinLength, 1, 32);
        DisplayNameMaxLength = Math.Clamp(DisplayNameMaxLength, DisplayNameMinLength, 32);
        PasswordMinLength = Math.Clamp(PasswordMinLength, 8, 256);
        PasswordMaxLength = Math.Clamp(PasswordMaxLength, PasswordMinLength, 1024);
        ChannelNameMinLength = Math.Clamp(ChannelNameMinLength, 1, 32);
        ChannelNameMaxLength = Math.Clamp(ChannelNameMaxLength, ChannelNameMinLength, 32);
        ChannelTopicMaxLength = Math.Clamp(ChannelTopicMaxLength, 0, 120);
        MessageMaxLength = Math.Clamp(MessageMaxLength, 1, 20_000);
        MessagePageSize = Math.Clamp(MessagePageSize, 1, 200);
        MaxAttachmentsPerMessage = Math.Clamp(MaxAttachmentsPerMessage, 0, 32);
        MaxAttachmentBytes = Math.Clamp(MaxAttachmentBytes, 1024 * 1024, MaxAttachmentBytesLimit);
        StatusMaxLength = Math.Clamp(StatusMaxLength, 0, 64);
        InviteCodeLength = Math.Clamp(InviteCodeLength, 8, 64);
        MaxConnectionsPerUser = Math.Clamp(MaxConnectionsPerUser, 1, 64);
    }
}

/// <summary>Fixed limits of the realtime hub that client and server share.</summary>
public static class RealtimeLimits
{
    /// <summary>
    /// Most entries one <c>MarkReadMany</c> call accepts. Ten entries cost one
    /// token of the server's read budget (30), so a full call always fits.
    /// </summary>
    public const int MaxReadMarksPerCall = 200;
}

public static class InfernoRoles
{
    public const string Admin = "admin";
    public const string Moderator = "moderator";
    public const string Member = "member";

    public static bool IsAdmin(string? role) =>
        string.Equals(role, Admin, StringComparison.Ordinal);

    public static bool IsModerator(string? role) =>
        string.Equals(role, Moderator, StringComparison.Ordinal);

    public static bool CanModerate(string? role) =>
        IsAdmin(role) || IsModerator(role);

    public static bool IsKnown(string? role) =>
        role is Admin or Moderator or Member;
}
