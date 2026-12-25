using Inferno.Server.Auth;
using Inferno.Server.Configuration;
using Inferno.Shared;
using Inferno.Shared.Validation;
using Xunit;

namespace Inferno.Tests;

public sealed class InfernoLimitsTests
{
    [Fact]
    public void Defaults_keep_the_historical_values_so_existing_deployments_do_not_shift()
    {
        var limits = new InfernoLimits();

        Assert.Equal(3, limits.UsernameMinLength);
        Assert.Equal(24, limits.UsernameMaxLength);
        Assert.Equal(2, limits.DisplayNameMinLength);
        Assert.Equal(32, limits.DisplayNameMaxLength);
        Assert.Equal(10, limits.PasswordMinLength);
        Assert.Equal(128, limits.PasswordMaxLength);
        Assert.Equal(2, limits.ChannelNameMinLength);
        Assert.Equal(32, limits.ChannelNameMaxLength);
        Assert.Equal(120, limits.ChannelTopicMaxLength);
        Assert.Equal(2000, limits.MessageMaxLength);
        Assert.Equal(50, limits.MessagePageSize);
        Assert.Equal(8, limits.MaxAttachmentsPerMessage);
        Assert.Equal(25L * 1024 * 1024, limits.MaxAttachmentBytes);
        Assert.Equal(64, limits.StatusMaxLength);
        Assert.Equal(12, limits.InviteCodeLength);
        Assert.Equal(5, limits.MaxConnectionsPerUser);
    }

    [Fact]
    public void Normalize_leaves_valid_values_untouched()
    {
        var limits = new InfernoLimits { MessageMaxLength = 500, MaxAttachmentBytes = 4 * 1024 * 1024 };

        limits.Normalize();

        Assert.Equal(500, limits.MessageMaxLength);
        Assert.Equal(4 * 1024 * 1024, limits.MaxAttachmentBytes);
    }

    [Theory]
    [InlineData(99_999_999, 20_000)]
    [InlineData(0, 1)]
    [InlineData(-5, 1)]
    public void Normalize_clamps_the_message_length(int configured, int expected)
    {
        var limits = new InfernoLimits { MessageMaxLength = configured };

        limits.Normalize();

        Assert.Equal(expected, limits.MessageMaxLength);
    }

    [Fact]
    public void Normalize_repairs_an_inverted_username_range()
    {
        var limits = new InfernoLimits { UsernameMinLength = 40, UsernameMaxLength = 5 };

        limits.Normalize();

        // The minimum is clamped first, then the maximum is raised to match it.
        Assert.Equal(24, limits.UsernameMinLength);
        Assert.True(limits.UsernameMaxLength >= limits.UsernameMinLength);
    }

    [Fact]
    public void Normalize_never_allows_a_password_policy_below_eight_characters()
    {
        var limits = new InfernoLimits { PasswordMinLength = 1 };

        limits.Normalize();

        Assert.Equal(8, limits.PasswordMinLength);
    }

    [Fact]
    public void Normalize_caps_values_at_the_persisted_schema_limits()
    {
        var limits = new InfernoLimits
        {
            UsernameMaxLength = 64,
            DisplayNameMaxLength = 128,
            ChannelNameMaxLength = 128,
            ChannelTopicMaxLength = 500,
            StatusMaxLength = 256
        };

        limits.Normalize();

        Assert.Equal(24, limits.UsernameMaxLength);
        Assert.Equal(32, limits.DisplayNameMaxLength);
        Assert.Equal(32, limits.ChannelNameMaxLength);
        Assert.Equal(120, limits.ChannelTopicMaxLength);
        Assert.Equal(64, limits.StatusMaxLength);
    }

    [Fact]
    public void Clone_produces_an_independent_copy()
    {
        var original = new InfernoLimits { MessageMaxLength = 100 };

        var copy = original.Clone();
        copy.MessageMaxLength = 200;

        Assert.Equal(100, original.MessageMaxLength);
        Assert.Equal(200, copy.MessageMaxLength);
    }

    [Fact]
    public void Validators_honour_a_custom_limit_instead_of_the_compiled_in_default()
    {
        var limits = new InfernoLimits { MessageMaxLength = 10, DisplayNameMaxLength = 4 };

        Assert.True(ChatText.IsValidMessage(new string('a', 10), limits));
        Assert.False(ChatText.IsValidMessage(new string('a', 11), limits));

        Assert.True(ChatText.IsValidDisplayName("abcd", limits));
        Assert.False(ChatText.IsValidDisplayName("abcde", limits));

        // Without limits the historical defaults still apply.
        Assert.True(ChatText.IsValidMessage(new string('a', 2000)));
        Assert.False(ChatText.IsValidMessage(new string('a', 2001)));
    }

    [Fact]
    public void Username_validation_follows_the_configured_length_bounds()
    {
        var limits = new InfernoLimits { UsernameMinLength = 9, UsernameMaxLength = 12 };

        Assert.False(CredentialRules.IsValidUsername("founder", limits));
        Assert.True(CredentialRules.IsValidUsername("founderchief", limits));
        Assert.False(CredentialRules.IsValidUsername("founderchiefx", limits));

        // Character rules are unchanged by the length configuration.
        Assert.False(CredentialRules.IsValidUsername("_founderchief", limits));
        Assert.False(CredentialRules.IsValidUsername(null, limits));
    }

    [Fact]
    public void Password_validation_follows_the_configured_bounds()
    {
        var limits = new InfernoLimits { PasswordMinLength = 20, PasswordMaxLength = 24 };

        Assert.False(CredentialRules.IsValidPassword(new string('x', 19), limits));
        Assert.True(CredentialRules.IsValidPassword(new string('x', 20), limits));
        Assert.False(CredentialRules.IsValidPassword(new string('x', 25), limits));
    }

    [Theory]
    [InlineData(12, 14)]
    [InlineData(8, 9)]
    [InlineData(16, 19)]
    public void Invite_codes_use_the_configured_length_grouped_in_blocks_of_four(int configured, int expectedLength)
    {
        var code = SecureTokens.CreateInviteCode(configured);

        Assert.Equal(expectedLength, code.Length);
        Assert.Equal(configured, code.Replace("-", string.Empty, StringComparison.Ordinal).Length);
        Assert.DoesNotContain("--", code, StringComparison.Ordinal);
        Assert.False(code.StartsWith('-'));
        Assert.False(code.EndsWith('-'));
    }

    [Fact]
    public void Invite_codes_remain_unique()
    {
        var codes = Enumerable.Range(0, 200)
            .Select(_ => SecureTokens.CreateInviteCode(12))
            .ToArray();

        Assert.Equal(codes.Length, codes.Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public void Options_normalize_also_clamps_resource_and_rate_limit_settings()
    {
        var options = new InfernoOptions();
        options.Resources.MaxConcurrentConnections = 1;
        options.Resources.MaxSignalRReceiveBytes = 1;
        options.RateLimits.AuthPermit = 0;
        options.RateLimits.ScreenTokensPerPeriod = 999_999;
        options.Logging.Level = "nonsense";
        options.Voice.MaxUsersPerChannel = 9999;
        options.Http.Port = 0;
        options.Https.Port = 0;
        options.Auth.AccessTokenMinutes = 1;
        options.Auth.RefreshTokenDays = 1000;
        options.Attachments.ClamAvPort = 0;
        options.Attachments.ScanTimeoutSeconds = 0;

        options.Normalize();

        Assert.Equal(16, options.Resources.MaxConcurrentConnections);
        Assert.Equal(4 * 1024, options.Resources.MaxSignalRReceiveBytes);
        Assert.Equal(1, options.RateLimits.AuthPermit);
        Assert.True(options.RateLimits.ScreenTokensPerPeriod <= options.RateLimits.ScreenTokenLimit);
        Assert.Equal("Information", options.Logging.Level);
        Assert.Equal(64, options.Voice.MaxUsersPerChannel);
        Assert.Equal(1, options.Http.Port);
        Assert.Equal(1, options.Https.Port);
        Assert.Equal(5, options.Auth.AccessTokenMinutes);
        Assert.Equal(90, options.Auth.RefreshTokenDays);
        Assert.Equal(1, options.Attachments.ClamAvPort);
        Assert.Equal(1, options.Attachments.ScanTimeoutSeconds);
    }

    [Theory]
    [InlineData("Debug", "Debug")]
    [InlineData("warning", "Warning")]
    [InlineData("FATAL", "Fatal")]
    [InlineData("", "Information")]
    [InlineData("nonsense", "Information")]
    public void Log_level_parsing_falls_back_to_information(string configured, string expected) =>
        Assert.Equal(expected, LoggingOptions.ParseLevel(configured).ToString());
}
