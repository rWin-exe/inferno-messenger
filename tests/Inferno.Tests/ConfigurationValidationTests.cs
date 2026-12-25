using Microsoft.Extensions.Configuration;
using Inferno.Server.Configuration;
using Inferno.Shared;
using Xunit;

namespace Inferno.Tests;

/// <summary>
/// Guards the shipped sample configuration and the configuration binding that
/// <c>Program.cs</c> performs before the host is built. A typo in
/// <c>deploy/appsettings.Production.json</c> would otherwise only surface on a
/// production server.
/// </summary>
public sealed class ConfigurationValidationTests
{
    [Fact]
    public void The_shipped_production_sample_binds_to_strongly_typed_options()
    {
        var repositoryRoot = FindRepositoryRoot();
        var sample = Path.Combine(repositoryRoot, "deploy", "appsettings.Production.json");
        Assert.True(File.Exists(sample), $"Expected the deployment sample at {sample}.");

        var configuration = new ConfigurationBuilder().AddJsonFile(sample, optional: false).Build();
        var options = configuration.GetSection(InfernoOptions.SectionName).Get<InfernoOptions>();

        Assert.NotNull(options);
        Assert.Equal("/var/lib/inferno", options.DataDirectory);
        Assert.Equal("inferno.example.com", options.PublicHost);
        Assert.Equal(5443, options.Https.Port);
        Assert.Equal(5444, options.Voice.Port);
        Assert.Equal("127.0.0.1", options.Http.BindAddress);
        Assert.False(options.Registration.Open);

        // Every documented section must actually bind, not silently fall back
        // to a default because of a misspelled key.
        Assert.Equal(2000, options.Limits.MessageMaxLength);
        Assert.Equal(25L * 1024 * 1024, options.Limits.MaxAttachmentBytes);
        Assert.Equal(512, options.Resources.MaxConcurrentConnections);
        Assert.Equal(32768, options.Resources.MaxSignalRReceiveBytes);
        Assert.Equal(12, options.RateLimits.AuthPermit);
        Assert.Equal(120, options.RateLimits.PublicTokenLimit);
        Assert.Equal("Information", options.Logging.Level);
        Assert.Equal(14, options.Logging.RetainedFileCountLimit);
    }

    [Fact]
    public void The_shipped_production_sample_is_unchanged_by_normalization()
    {
        var repositoryRoot = FindRepositoryRoot();
        var sample = Path.Combine(repositoryRoot, "deploy", "appsettings.Production.json");

        var configuration = new ConfigurationBuilder().AddJsonFile(sample, optional: false).Build();
        var options = configuration.GetSection(InfernoOptions.SectionName).Get<InfernoOptions>()!;
        var before = options.Limits.Clone();

        options.Normalize();

        // The sample documents real defaults, so clamping must not alter it.
        Assert.Equal(before.MessageMaxLength, options.Limits.MessageMaxLength);
        Assert.Equal(before.MaxAttachmentBytes, options.Limits.MaxAttachmentBytes);
        Assert.Equal(before.PasswordMinLength, options.Limits.PasswordMinLength);
        Assert.Equal(before.UsernameMinLength, options.Limits.UsernameMinLength);
        Assert.Equal(before.InviteCodeLength, options.Limits.InviteCodeLength);
    }

    [Fact]
    public void The_repository_appsettings_exposes_every_documented_section()
    {
        var repositoryRoot = FindRepositoryRoot();
        var appsettings = Path.Combine(
            repositoryRoot, "src", "Inferno.Server", "appsettings.json");

        var configuration = new ConfigurationBuilder().AddJsonFile(appsettings, optional: false).Build();
        var options = configuration.GetSection(InfernoOptions.SectionName).Get<InfernoOptions>();

        Assert.NotNull(options);
        Assert.Equal(InfernoLimits.Default.MessageMaxLength, options.Limits.MessageMaxLength);
        Assert.Equal(InfernoLimits.Default.MaxConnectionsPerUser, options.Limits.MaxConnectionsPerUser);
        Assert.Equal(512, options.Resources.MaxConcurrentConnections);
        Assert.Equal("Information", options.Logging.Level);
    }

    [Theory]
    [InlineData("deploy/appsettings.Production.json")]
    [InlineData("src/Inferno.Server/appsettings.json")]
    [InlineData("src/Inferno.Server/appsettings.Development.json")]
    public void The_shipped_configuration_has_no_unknown_settings(string file)
    {
        var path = Path.Combine([FindRepositoryRoot(), .. file.Split('/')]);
        var configuration = new ConfigurationBuilder().AddJsonFile(path, optional: false).Build();

        Assert.Empty(UnknownSettings.Find(configuration.GetSection(InfernoOptions.SectionName), typeof(InfernoOptions)));
    }

    [Fact]
    public void Misspelt_and_misplaced_settings_are_named()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Inferno:$comment"] = "a comment",
            ["Inferno:Retention:$comment"] = "another one",
            ["Inferno:http:port"] = "5080",
            ["Inferno:RateLimits:TrustedProxies:0"] = "10.0.0.1",
            ["Inferno:Backup:IntervalHours"] = "24",
            ["Inferno:Atachments:RequireScan"] = "true",
            ["Inferno:Attachments:RequireScann"] = "true",
            ["Inferno:Https:Port:Number"] = "5443",
            ["Inferno:RateLimits:TrustedProxies:first"] = "10.0.0.2"
        }).Build();

        var unknown = UnknownSettings.Find(configuration.GetSection(InfernoOptions.SectionName), typeof(InfernoOptions));

        Assert.Equal(
            ["Inferno:Atachments", "Inferno:Attachments:RequireScann", "Inferno:Https:Port:Number", "Inferno:RateLimits:TrustedProxies:first"],
            unknown.Order(StringComparer.Ordinal));
    }

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Inferno.slnx")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName
               ?? throw new InvalidOperationException("Could not locate the repository root from the test output.");
    }
}
