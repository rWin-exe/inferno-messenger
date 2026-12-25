namespace Inferno.Shared.Util;

public static class AccentPalette
{
    public static readonly IReadOnlyList<string> Colors =
    [
        "#F2A65A",
        "#5CE1E6",
        "#A78BFA",
        "#6EE7A8",
        "#FB7185",
        "#60A5FA",
        "#FBBF24",
        "#F472B6"
    ];

    public static string ForId(Guid id)
    {
        var hash = BitConverter.ToUInt32(id.ToByteArray(), 0);
        return Colors[(int)(hash % (uint)Colors.Count)];
    }

    public static bool IsValid(string? accent)
    {
        return !string.IsNullOrWhiteSpace(accent) &&
               Colors.Contains(accent, StringComparer.OrdinalIgnoreCase);
    }
}
