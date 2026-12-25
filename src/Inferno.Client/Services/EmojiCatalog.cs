using System.Text;
using Avalonia.Platform;
using Inferno.Client.Localization;
using Inferno.Client.Models;

namespace Inferno.Client.Services;

/// <summary>
/// Loads the complete Unicode emoji set from the embedded UTS #51 test data.
/// Only fully-qualified sequences are shown; component/minimally-qualified
/// forms are not separate user-selectable emojis.
/// </summary>
public static class EmojiCatalog
{
    private const string AssetUri = "avares://Inferno.Client/Assets/emoji-test.txt";

    public static IReadOnlyList<EmojiCategory> All { get; } = Load();

    private static IReadOnlyList<EmojiCategory> Load()
    {
        var groups = new List<(string Key, List<string> Emojis)>();
        List<string>? current = null;

        using var stream = AssetLoader.Open(new Uri(AssetUri));
        using var reader = new StreamReader(stream, Encoding.UTF8);
        while (reader.ReadLine() is { } line)
        {
            if (line.StartsWith("# group: ", StringComparison.Ordinal))
            {
                current = [];
                groups.Add((GroupKey(line[9..].Trim()), current));
                continue;
            }

            if (current is null || !line.Contains("; fully-qualified", StringComparison.Ordinal))
            {
                continue;
            }

            var marker = line.IndexOf('#');
            if (marker < 0)
            {
                continue;
            }

            var description = line[(marker + 1)..].Trim();
            var space = description.IndexOf(' ');
            var emoji = space < 0 ? description : description[..space];
            if (emoji.Length > 0)
            {
                current.Add(emoji);
            }
        }

        return groups
            .Where(group => group.Emojis.Count > 0)
            .Select(group => new EmojiCategory(
                AppLocalization.Translate(group.Key),
                BuildItems(group.Emojis)))
            .ToArray();
    }

    private static IReadOnlyList<EmojiItem> BuildItems(IReadOnlyList<string> emojis)
    {
        var order = new List<string>();
        var variants = new Dictionary<string, List<string>>(StringComparer.Ordinal);

        foreach (var emoji in emojis)
        {
            var key = StripSkinToneModifiers(emoji);
            if (!variants.TryGetValue(key, out var list))
            {
                list = [];
                variants[key] = list;
                order.Add(key);
            }

            if (!list.Contains(emoji, StringComparer.Ordinal))
            {
                list.Add(emoji);
            }
        }

        return order.Select(key =>
        {
            var list = variants[key];
            var original = list.FirstOrDefault(item => !HasSkinToneModifier(item)) ?? list[0];
            var ordered = new[] { original }
                .Concat(list.Where(item => !string.Equals(item, original, StringComparison.Ordinal)))
                .ToArray();
            return new EmojiItem(original, ordered);
        }).ToArray();
    }

    private static string StripSkinToneModifiers(string emoji)
    {
        var builder = new StringBuilder(emoji.Length);
        foreach (var rune in emoji.EnumerateRunes())
        {
            if (!IsSkinToneModifier(rune.Value) && !IsVariationSelector(rune.Value))
            {
                builder.Append(rune.ToString());
            }
        }
        return builder.ToString();
    }

    private static bool HasSkinToneModifier(string emoji) =>
        emoji.EnumerateRunes().Any(rune => IsSkinToneModifier(rune.Value));

    private static bool IsSkinToneModifier(int value) => value is >= 0x1F3FB and <= 0x1F3FF;

    private static bool IsVariationSelector(int value) => value is 0xFE0E or 0xFE0F;

    private static string GroupKey(string group) => group switch
    {
        "Smileys & Emotion" => "GESICHTER",
        "People & Body" => "PERSONEN",
        "Animals & Nature" => "TIERE & NATUR",
        "Food & Drink" => "ESSEN & TRINKEN",
        "Travel & Places" => "REISEN & ORTE",
        "Activities" => "AKTIVITÄTEN",
        "Objects" => "OBJEKTE",
        "Symbols" => "SYMBOLE",
        "Flags" => "FLAGGEN",
        _ => group
    };
}
