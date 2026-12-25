using System.Text.RegularExpressions;
using Inferno.Client.Services;
using Inferno.Shared;
using Xunit;

namespace Inferno.Tests;

/// <summary>
/// The version is set once, in Directory.Build.props, and a release is cut by
/// changing it there. The website and the changelog carry copies of the
/// number; these tests keep every copy in step, so that server, apps and
/// website never name different versions.
/// </summary>
public sealed partial class VersionConsistencyTests
{
    [Fact]
    public void The_running_code_reports_the_version_of_the_build()
    {
        var version = ProjectVersion();

        Assert.Equal(version, InfernoInfo.Version);
        Assert.Equal($"Version {version}", AppVersionText.Long);
        Assert.StartsWith($"v{version} ", AppVersionText.Login, StringComparison.Ordinal);
    }

    [Fact]
    public void No_view_carries_a_version_number_of_its_own()
    {
        var root = RepositoryRoot();
        var views = Directory
            .EnumerateFiles(Path.Combine(root, "src"), "*.axaml", SearchOption.AllDirectories)
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .ToArray();
        Assert.NotEmpty(views);

        foreach (var view in views)
        {
            Assert.False(
                VersionLabel().IsMatch(File.ReadAllText(view)),
                $"{Path.GetRelativePath(root, view)} shows a hard-coded version; bind it to AppVersionText or the view model.");
        }
    }

    [Fact]
    public void The_changelog_has_the_section_the_release_notes_are_taken_from()
    {
        // scripts/ci/release-notes.sh fails the release job without it.
        var version = ProjectVersion();
        var changelog = File.ReadAllLines(Path.Combine(RepositoryRoot(), "CHANGELOG.md"));

        Assert.Contains(changelog, line => line == $"## {version}" || line.StartsWith($"## {version} ", StringComparison.Ordinal));
    }

    [Fact]
    public void The_website_shows_the_current_version()
    {
        var version = ProjectVersion();
        var root = RepositoryRoot();
        var index = File.ReadAllText(Path.Combine(root, "website", "index.html"));
        Assert.Contains($"\"softwareVersion\": \"{version}\"", index, StringComparison.Ordinal);

        foreach (var page in Directory.EnumerateFiles(Path.Combine(root, "website"), "*.html"))
        {
            foreach (Match match in VersionLabel().Matches(File.ReadAllText(page)))
            {
                Assert.True(
                    match.Groups["version"].Value == version,
                    $"website/{Path.GetFileName(page)} shows {match.Value}, the build is {version}.");
            }
        }
    }

    private static string ProjectVersion()
    {
        var props = File.ReadAllText(Path.Combine(RepositoryRoot(), "Directory.Build.props"));
        var match = Regex.Match(props, @"<Version>([^<]+)</Version>");
        Assert.True(match.Success, "Directory.Build.props has no <Version>.");
        return match.Groups[1].Value.Trim();
    }

    internal static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Inferno.slnx")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("Repository root not found.");
    }

    // "Version 0.1.0", "v0.1.0"
    [GeneratedRegex(@"(?:\bVersion |\bv)(?<version>\d+\.\d+\.\d+)\b")]
    private static partial Regex VersionLabel();
}
