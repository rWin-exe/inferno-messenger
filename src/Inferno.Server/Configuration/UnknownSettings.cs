using System.ComponentModel;
using System.Reflection;

namespace Inferno.Server.Configuration;

/// <summary>
/// Finds settings in the <c>Inferno</c> section that no option reads. The
/// binder skips them without a word, so a misspelt key
/// (<c>Inferno__Atachments__RequireScan</c>) left its default in force – for
/// a virus scan or an upload limit, unnoticed. The server refuses to start
/// with them instead. Keys starting with <c>$</c> are comments.
/// </summary>
public static class UnknownSettings
{
    public static IReadOnlyList<string> Find(IConfigurationSection section, Type optionsType)
    {
        var unknown = new List<string>();
        Check(section, optionsType, unknown);
        return unknown;
    }

    private static void Check(IConfigurationSection section, Type type, List<string> unknown)
    {
        foreach (var child in section.GetChildren())
        {
            if (child.Key.StartsWith('$'))
            {
                continue;
            }

            var property = type.GetProperty(child.Key, BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);
            if (property is null)
            {
                unknown.Add(child.Path);
                continue;
            }

            CheckValue(child, property.PropertyType, unknown);
        }
    }

    private static void CheckValue(IConfigurationSection section, Type type, List<string> unknown)
    {
        type = Nullable.GetUnderlyingType(type) ?? type;
        if (IsScalar(type))
        {
            // A scalar with keys below it ("Port:Number") is a typo as well.
            foreach (var child in section.GetChildren())
            {
                unknown.Add(child.Path);
            }

            return;
        }

        if (DictionaryValueType(type) is { } valueType)
        {
            foreach (var child in section.GetChildren())
            {
                CheckValue(child, valueType, unknown);
            }

            return;
        }

        if (ElementType(type) is { } elementType)
        {
            foreach (var child in section.GetChildren())
            {
                if (!int.TryParse(child.Key, out _))
                {
                    unknown.Add(child.Path);
                    continue;
                }

                CheckValue(child, elementType, unknown);
            }

            return;
        }

        Check(section, type, unknown);
    }

    private static bool IsScalar(Type type) =>
        type == typeof(string) ||
        type.IsPrimitive ||
        type.IsEnum ||
        TypeDescriptor.GetConverter(type).CanConvertFrom(typeof(string));

    private static Type? DictionaryValueType(Type type) =>
        Generic(type, typeof(IDictionary<,>)) is { } dictionary ? dictionary.GetGenericArguments()[1] :
        Generic(type, typeof(IReadOnlyDictionary<,>)) is { } readOnly ? readOnly.GetGenericArguments()[1] :
        null;

    private static Type? ElementType(Type type) =>
        type.IsArray ? type.GetElementType() :
        Generic(type, typeof(IEnumerable<>)) is { } enumerable ? enumerable.GetGenericArguments()[0] :
        null;

    private static Type? Generic(Type type, Type definition) =>
        type.IsGenericType && type.GetGenericTypeDefinition() == definition
            ? type
            : type.GetInterfaces().FirstOrDefault(item => item.IsGenericType && item.GetGenericTypeDefinition() == definition);
}
