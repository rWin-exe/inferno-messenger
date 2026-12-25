using System.Text.RegularExpressions;
using Xunit;

namespace Inferno.Tests;

/// <summary>
/// The shared mobile UI calls Inferno.Client.Mobile.MobilePlatform, which
/// exists three times: once per head and as a stub in the Linux build check.
/// The heads only compile in their own workflows, so a member added to one
/// file but not the others would surface late; this keeps the three in step.
/// </summary>
public sealed partial class MobilePlatformContractTests
{
    private static readonly string[] Files =
    [
        "src/Inferno.Client.Android/Platform/MobilePlatform.cs",
        "src/Inferno.Client.iOS/Platform/MobilePlatform.cs",
        "tests/Inferno.Client.Mobile.BuildCheck/MobilePlatform.cs"
    ];

    [Fact]
    public void Android_iOS_and_the_build_check_stub_declare_the_same_members()
    {
        var root = RepositoryRoot();
        var signatures = Files.ToDictionary(
            file => file,
            file => PublicMembers(File.ReadAllText(Path.Combine(root, file))));

        var expected = signatures[Files[0]];
        Assert.NotEmpty(expected);
        foreach (var (file, members) in signatures)
        {
            Assert.True(
                expected.SetEquals(members),
                $"{file} declares [{string.Join(", ", members.Order())}], expected [{string.Join(", ", expected.Order())}].");
        }
    }

    private static HashSet<string> PublicMembers(string source) =>
        MemberPattern().Matches(source)
            .Select(match => Regex.Replace(match.Value, @"\s+", " ").Trim())
            .ToHashSet(StringComparer.Ordinal);

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Inferno.slnx")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("Repository root not found.");
    }

    // "public static bool IsIos", "public const string Name",
    // "public static void KeepFolderAccess(string location)"
    [GeneratedRegex(@"public\s+(?:static|const)\s+[\w<>?,\s]+?\s+\w+(?:\([^)]*\))?(?=\s*(?:=>|=|\{|$))", RegexOptions.Multiline)]
    private static partial Regex MemberPattern();
}
