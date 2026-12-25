namespace Inferno.Client.Models;

public sealed record EmojiItem(string Emoji, IReadOnlyList<string> Variants)
{
    public bool HasVariants => Variants.Count > 1;
}

public sealed record EmojiCategory(string Label, IReadOnlyList<EmojiItem> Emojis);
