using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;

namespace Inferno.Client.Localization;

/// <summary>
/// Small, dependency-free localization layer. Static XAML labels opt in with
/// <c>loc:AppLocalization.Translate="True"</c>; dynamic messages are translated
/// explicitly at their source where needed.
/// </summary>
public static class AppLocalization
{
    public const string German = "de";
    public const string English = "en";

    public static string CurrentLanguage { get; private set; } = German;

    public static void SetLanguage(string? language)
    {
        CurrentLanguage = string.Equals(language, English, StringComparison.OrdinalIgnoreCase)
            ? English
            : German;
        var culture = CultureInfo.GetCultureInfo(CurrentLanguage == English ? "en-US" : "de-DE");
        CultureInfo.CurrentCulture = culture;
        CultureInfo.CurrentUICulture = culture;
        CultureInfo.DefaultThreadCurrentCulture = culture;
        CultureInfo.DefaultThreadCurrentUICulture = culture;
    }

    public static string Translate(string? text) =>
        text is null
            ? string.Empty
            : ForPlatform(CurrentLanguage == English && EnglishTranslations.Text.TryGetValue(text, out var translated)
                ? translated
                : text);

    /// <summary>Shortcuts on a Mac read with ⌘, ⌥ and ⇧ (the app takes ⌘ there).</summary>
    internal static string ForPlatform(string text, bool? mac = null)
    {
        if (!(mac ?? OperatingSystem.IsMacOS()) ||
            !(text.Contains("Strg+", StringComparison.Ordinal) || text.Contains("Ctrl+", StringComparison.Ordinal)))
        {
            return text;
        }

        return text
            .Replace("Strg+", "⌘", StringComparison.Ordinal)
            .Replace("Ctrl+", "⌘", StringComparison.Ordinal)
            .Replace("Alt+", "⌥", StringComparison.Ordinal)
            .Replace("Shift+", "⇧", StringComparison.Ordinal);
    }

    public static string Format(string template, params object?[] arguments) =>
        string.Format(Translate(template), arguments);

    public static readonly AttachedProperty<bool> TranslateProperty =
        AvaloniaProperty.RegisterAttached<AvaloniaObject, bool>(
            "Translate",
            typeof(AppLocalization));

    static AppLocalization()
    {
        TranslateProperty.Changed.AddClassHandler<AvaloniaObject>((target, args) =>
        {
            if (args.NewValue is true)
            {
                Apply(target);
            }
        });
    }

    public static void SetTranslate(AvaloniaObject target, bool value) =>
        target.SetValue(TranslateProperty, value);

    public static bool GetTranslate(AvaloniaObject target) =>
        target.GetValue(TranslateProperty);

    private static void Apply(AvaloniaObject target)
    {
        if (CurrentLanguage != English)
        {
            return;
        }

        if (target is StyledElement styled)
        {
            var automationName = AutomationProperties.GetName(styled);
            if (!string.IsNullOrWhiteSpace(automationName))
            {
                AutomationProperties.SetName(styled, Translate(automationName));
            }
        }

        if (target is Control control && ToolTip.GetTip(control) is string toolTip)
        {
            ToolTip.SetTip(control, Translate(toolTip));
        }

        switch (target)
        {
            case Window window when window.Title is { } title:
                window.Title = Translate(title);
                break;
            case TextBox textBox when textBox.PlaceholderText is { } placeholder:
                textBox.PlaceholderText = Translate(placeholder);
                break;
            case MenuItem menuItem when menuItem.Header is string header:
                menuItem.Header = Translate(header);
                break;
            case TabItem tabItem when tabItem.Header is string header:
                tabItem.Header = Translate(header);
                break;
            case TextBlock textBlock when textBlock.Text is { } text:
                textBlock.Text = Translate(text);
                break;
            case ContentControl contentControl when contentControl.Content is string content:
                contentControl.Content = Translate(content);
                break;
        }
    }
}
