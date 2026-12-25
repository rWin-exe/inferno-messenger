using System.Diagnostics;
using System.Xml.Linq;
using Xunit;

namespace Inferno.Tests;

/// <summary>
/// The macOS client ships as Inferno.app (scripts/macos-app-bundle.sh, run by
/// both release scripts on Linux). A Mac is needed to start it; what can be
/// checked anywhere with a shell is the layout and the Info.plist that names
/// the executable and the inferno: scheme.
/// </summary>
public sealed class MacAppBundleTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"inferno-bundle-{Guid.NewGuid():N}");

    [Fact]
    public async Task The_published_client_becomes_an_app_bundle_that_opens_inferno_links()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var publish = Path.Combine(_directory, "publish");
        Directory.CreateDirectory(Path.Combine(publish, "runtimes"));
        await File.WriteAllTextAsync(Path.Combine(publish, "Inferno.Client"), "app host");
        await File.WriteAllTextAsync(Path.Combine(publish, "libAvaloniaNative.dylib"), "library");
        var stage = Path.Combine(_directory, "stage");
        Directory.CreateDirectory(stage);

        var (exitCode, output) = await RunBundleScriptAsync(publish, stage, "0.1.0-beta.2");

        if (exitCode != 0)
        {
            Assert.Fail(output);
        }

        var contents = Path.Combine(stage, "Inferno.app", "Contents");
        var executable = Path.Combine(contents, "MacOS", "Inferno.Client");
        Assert.True(File.Exists(executable));
        Assert.True(File.Exists(Path.Combine(contents, "MacOS", "libAvaloniaNative.dylib")));
        Assert.True(Directory.Exists(Path.Combine(contents, "MacOS", "runtimes")));
        Assert.True(File.GetUnixFileMode(executable).HasFlag(UnixFileMode.UserExecute));

        var plist = ReadPlist(Path.Combine(contents, "Info.plist"));
        Assert.Equal("Inferno.Client", plist["CFBundleExecutable"]);
        Assert.Equal("Inferno", plist["CFBundleName"]);
        Assert.Equal("APPL", plist["CFBundlePackageType"]);
        Assert.Equal("0.1.0", plist["CFBundleShortVersionString"]);
        Assert.Equal("0.1.0", plist["CFBundleVersion"]);
        Assert.Equal("12.0", plist["LSMinimumSystemVersion"]);
        Assert.True(plist["NSHighResolutionCapable"] is true);
        Assert.False(string.IsNullOrWhiteSpace(plist["NSMicrophoneUsageDescription"] as string));

        // The same family of identifiers as the iOS app.
        var ios = ReadPlist(Path.Combine(VersionConsistencyTests.RepositoryRoot(), "src", "Inferno.Client.iOS", "Info.plist"));
        Assert.Equal("net.inferno.messenger.macos", plist["CFBundleIdentifier"]);
        Assert.Equal("net.inferno.messenger.ios", ios["CFBundleIdentifier"]);

        // Both apps open inferno: links.
        Assert.Equal(new[] { "inferno" }, UrlSchemes(plist));
        Assert.Equal(new[] { "inferno" }, UrlSchemes(ios));
    }

    [Fact]
    public async Task Without_a_published_client_the_script_stops()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        Directory.CreateDirectory(_directory);

        var (exitCode, output) = await RunBundleScriptAsync(Path.Combine(_directory, "missing"), _directory, "0.1.0");

        Assert.NotEqual(0, exitCode);
        Assert.Contains("Missing macOS client executable", output, StringComparison.Ordinal);
        Assert.False(Directory.Exists(Path.Combine(_directory, "Inferno.app")));
    }

    private static async Task<(int ExitCode, string Output)> RunBundleScriptAsync(string publish, string destination, string version)
    {
        var start = new ProcessStartInfo("bash")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        start.ArgumentList.Add(Path.Combine(VersionConsistencyTests.RepositoryRoot(), "scripts", "macos-app-bundle.sh"));
        start.ArgumentList.Add(publish);
        start.ArgumentList.Add(destination);
        start.ArgumentList.Add(version);

        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(60));
        return (process.ExitCode, await output + await error);
    }

    /// <summary>The top-level dictionary of a property list: strings, booleans, and arrays and dictionaries as elements.</summary>
    private static Dictionary<string, object> ReadPlist(string path)
    {
        var dict = XDocument.Load(path).Root!.Element("dict")!;
        var values = new Dictionary<string, object>(StringComparer.Ordinal);
        foreach (var key in dict.Elements("key"))
        {
            var value = (XElement)key.NextNode!;
            values[key.Value] = value.Name.LocalName switch
            {
                "true" => true,
                "false" => false,
                "string" => value.Value,
                _ => value
            };
        }

        return values;
    }

    private static string[] UrlSchemes(Dictionary<string, object> plist) =>
        ((XElement)plist["CFBundleURLTypes"])
            .Elements("dict")
            .SelectMany(type => type.Elements("key").Where(key => key.Value == "CFBundleURLSchemes"))
            .SelectMany(key => ((XElement)key.NextNode!).Elements("string").Select(scheme => scheme.Value))
            .ToArray();

    public void Dispose()
    {
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (Exception)
        {
        }
    }
}
