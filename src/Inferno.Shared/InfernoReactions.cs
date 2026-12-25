namespace Inferno.Shared;

/// <summary>The reactions a message can get; the server and the apps accept no others.</summary>
public static class InfernoReactions
{
    public static readonly IReadOnlyList<string> Allowed =
    [
        "👍", "🔥", "😂", "❤️", "🎉", "😮", "😢", "👀"
    ];

    private static readonly HashSet<string> AllowedSet = [.. Allowed];

    public static bool IsAllowed(string? emoji) => emoji is not null && AllowedSet.Contains(emoji);
}
