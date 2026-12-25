using System.Text;

namespace Inferno.Shared.Validation;

public static class ChatText
{
    public static string Normalize(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        return value
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .Trim();
    }

    /// <summary>
    /// Explicit direction overrides, embeddings and isolates (U+202A-U+202E,
    /// U+2066-U+2069). In a name they reorder what is displayed:
    /// "Rechnung\u202Efdp.exe" reads as "Rechnungexe.pdf".
    /// </summary>
    public static bool IsDirectionalFormatting(char character) =>
        character is >= '\u202A' and <= '\u202E' or >= '\u2066' and <= '\u2069';

    /// <summary>The implicit direction marks LRM, RLM and ALM.</summary>
    public static bool IsDirectionalMark(char character) =>
        character is '\u200E' or '\u200F' or '\u061C';

    /// <summary>
    /// A file name as it may be shown and saved: no directional formatting or
    /// marks, so the visible extension is the real one.
    /// </summary>
    public static string WithoutDirectionalFormatting(string value)
    {
        foreach (var character in value)
        {
            if (IsDirectionalFormatting(character) || IsDirectionalMark(character))
            {
                return new string(value
                    .Where(item => !IsDirectionalFormatting(item) && !IsDirectionalMark(item))
                    .ToArray());
            }
        }

        return value;
    }

    /// <summary>
    /// One line of text for names, topics, status and moderation reasons:
    /// whitespace collapsed, directional formatting removed (it could make a
    /// name look like another; right-to-left text itself still displays
    /// correctly) and control characters dropped. Status texts, topics and
    /// reasons were only checked for their length; a vertical tab, a NUL or
    /// an escape sequence went to every client's member list and into the
    /// moderation log.
    /// </summary>
    public static string NormalizeSingleLine(string? value)
    {
        var normalized = Normalize(value);
        var builder = new StringBuilder(normalized.Length);
        var previousWasSpace = false;

        foreach (var character in normalized)
        {
            if (IsDirectionalFormatting(character))
            {
                continue;
            }

            var isSpace = character is ' ' or '\n' or '\t';
            if (!isSpace && char.IsControl(character))
            {
                continue;
            }
            if (isSpace)
            {
                if (!previousWasSpace)
                {
                    builder.Append(' ');
                }
            }
            else
            {
                builder.Append(character);
            }

            previousWasSpace = isSpace;
        }

        return builder.ToString().Trim();
    }

    public static bool IsValidMessage(string content, InfernoLimits? limits = null)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return false;
        }

        if (content.Length > (limits ?? InfernoLimits.Default).MessageMaxLength)
        {
            return false;
        }

        foreach (var rune in content.EnumerateRunes())
        {
            if (Rune.IsControl(rune) && rune.Value is not ('\n' or '\t'))
            {
                return false;
            }
        }

        return true;
    }

    public static bool IsValidDisplayName(string? displayName, InfernoLimits? limits = null)
    {
        if (string.IsNullOrWhiteSpace(displayName))
        {
            return false;
        }

        var effective = limits ?? InfernoLimits.Default;
        var normalized = NormalizeSingleLine(displayName);
        if (normalized.Length < effective.DisplayNameMinLength ||
            normalized.Length > effective.DisplayNameMaxLength)
        {
            return false;
        }

        // A name is refused, not silently repaired, when it carries control
        // characters (line breaks and tabs count as spaces).
        foreach (var rune in Normalize(displayName).EnumerateRunes())
        {
            if (Rune.IsControl(rune) && rune.Value is not ('\n' or '\t'))
            {
                return false;
            }
        }

        return true;
    }
}
