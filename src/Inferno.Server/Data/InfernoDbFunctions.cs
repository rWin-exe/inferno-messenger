namespace Inferno.Server.Data;

/// <summary>
/// SQL functions Inferno registers on every SQLite connection.
/// </summary>
public static class InfernoDbFunctions
{
    public const string UnicodeLowerName = "inferno_lower";

    /// <summary>
    /// Lower-cases text with .NET's invariant Unicode rules. SQLite's built-in
    /// <c>lower()</c> (and case-insensitive <c>LIKE</c>) only handle ASCII, so a
    /// search for "über" missed "Über". Only usable inside EF Core queries.
    /// </summary>
    public static string UnicodeLower(string value) =>
        throw new NotSupportedException("Only translatable inside a database query.");
}
