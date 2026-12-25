namespace Inferno.Shared.Contracts;

public sealed record AttachmentDto(
    Guid Id,
    string FileName,
    string ContentType,
    long Size,
    string Sha256,
    DateTimeOffset CreatedAt);

/// <param name="Failed">
/// Files the server could not read or rewrite; the rotation then stays
/// pending and resumes on its next run.
/// </param>
public sealed record AttachmentKeyRotationDto(int Reencrypted, int Unreadable, int Failed);
