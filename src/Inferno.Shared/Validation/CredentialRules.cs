using System.Text.RegularExpressions;

namespace Inferno.Shared.Validation;

public static partial class CredentialRules
{
    // Length bounds are checked against InfernoLimits rather than baked into the
    // quantifier, because the server may publish different limits per instance.
    public static bool IsValidUsername(string? username, InfernoLimits? limits = null)
    {
        if (string.IsNullOrWhiteSpace(username))
        {
            return false;
        }

        var effective = limits ?? InfernoLimits.Default;
        if (username.Length < effective.UsernameMinLength ||
            username.Length > effective.UsernameMaxLength)
        {
            return false;
        }

        return UsernamePattern().IsMatch(username);
    }

    public static bool IsValidPassword(string? password, InfernoLimits? limits = null)
    {
        var effective = limits ?? InfernoLimits.Default;
        return password is not null &&
               password.Length >= effective.PasswordMinLength &&
               password.Length <= effective.PasswordMaxLength;
    }

    [GeneratedRegex("^[a-zA-Z0-9][a-zA-Z0-9_-]*$", RegexOptions.CultureInvariant)]
    private static partial Regex UsernamePattern();
}
