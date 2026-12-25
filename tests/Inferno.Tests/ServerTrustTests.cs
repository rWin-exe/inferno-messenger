using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Inferno.Client.Services;
using Inferno.Shared;
using Inferno.Shared.Contracts;
using Xunit;

namespace Inferno.Tests;

public sealed class ServerTrustTests
{
    [Fact]
    public void An_Unknown_Self_Signed_Key_Is_Refused_Until_The_User_Confirms_It()
    {
        using var server = CreateSelfSigned("CN=Inferno Server");
        using var impostor = CreateSelfSigned("CN=Inferno Server");
        var trust = new ServerTrust();

        // First contact: nothing is trusted silently, the key waits for the
        // question to the user.
        Assert.False(trust.ValidateCertificate(this, server, null, SslPolicyErrors.RemoteCertificateChainErrors));
        Assert.Equal(KeyPin(server), trust.UnconfirmedFingerprint);
        Assert.Null(trust.PinnedFingerprint);
        Assert.Null(trust.LastMismatch);

        // The user compared the fingerprint and said yes.
        trust.PinnedFingerprint = trust.UnconfirmedFingerprint;
        Assert.Null(trust.UnconfirmedFingerprint);

        // Every later handshake (connection pool recycling, SignalR
        // reconnects, the next start) must present the same key.
        Assert.True(trust.ValidateCertificate(this, server, null, SslPolicyErrors.RemoteCertificateChainErrors));
        Assert.False(trust.ValidateCertificate(this, impostor, null, SslPolicyErrors.RemoteCertificateChainErrors));
        Assert.Equal(KeyPin(server), trust.PinnedFingerprint);
        Assert.Null(trust.UnconfirmedFingerprint);
    }

    [Fact]
    public void A_Certificate_With_A_Valid_Chain_Is_Pinned_On_First_Use_As_Well()
    {
        using var server = CreateSelfSigned("CN=chat.example.com");
        using var impostor = CreateSelfSigned("CN=chat.example.com");
        var trust = new ServerTrust();

        Assert.True(trust.ValidateCertificate(this, server, null, SslPolicyErrors.None));
        Assert.Equal(KeyPin(server), trust.PinnedFingerprint);

        // The pin from a valid chain still guards against a certificate the
        // operating system does not accept.
        Assert.False(trust.ValidateCertificate(this, impostor, null, SslPolicyErrors.RemoteCertificateChainErrors));
    }

    [Fact]
    public void A_Refused_Key_Is_Never_Pinned()
    {
        using var server = CreateSelfSigned("CN=Inferno Server");
        using var other = CreateSelfSigned("CN=chat.example.com");
        var trust = new ServerTrust();

        Assert.False(trust.ValidateCertificate(this, server, null, SslPolicyErrors.RemoteCertificateChainErrors));
        Assert.False(trust.ValidateCertificate(this, server, null, SslPolicyErrors.RemoteCertificateChainErrors));
        Assert.Null(trust.PinnedFingerprint);
        Assert.Null(trust.ObservedFingerprint);

        // A certificate from a public CA for another name is a key nobody
        // confirmed either; the question names the latest one.
        Assert.False(trust.ValidateCertificate(this, other, null, SslPolicyErrors.RemoteCertificateNameMismatch));
        Assert.Equal(KeyPin(other), trust.UnconfirmedFingerprint);
        Assert.Null(trust.PinnedFingerprint);
    }

    [Fact]
    public void A_Stored_Pin_Rejects_Any_Other_Certificate_Without_A_Valid_Chain()
    {
        using var server = CreateSelfSigned("CN=Inferno Server");
        using var impostor = CreateSelfSigned("CN=Inferno Server");
        var trust = new ServerTrust { PinnedFingerprint = ServerTrust.FormatFingerprint(KeyPin(server)) };

        Assert.False(trust.ValidateCertificate(this, impostor, null, SslPolicyErrors.RemoteCertificateChainErrors));
        Assert.False(trust.ValidateCertificate(this, impostor, null, SslPolicyErrors.RemoteCertificateNameMismatch));
        Assert.Null(trust.UnconfirmedFingerprint);
        Assert.True(trust.ValidateCertificate(this, server, null, SslPolicyErrors.RemoteCertificateChainErrors));
        Assert.Equal(KeyPin(server), trust.ObservedFingerprint);

        // The pinned key is the trust anchor, not the name in the
        // certificate: reaching the server by IP address or another name
        // works.
        Assert.True(trust.ValidateCertificate(this, server, null, SslPolicyErrors.RemoteCertificateNameMismatch));
    }

    [Fact]
    public void A_Renewed_Certificate_With_A_Valid_Chain_Replaces_The_Pin()
    {
        // Let's Encrypt replaces the certificate every 60-90 days. The strict
        // leaf pin refused every renewal until the user reset the trust.
        using var before = CreateSelfSigned("CN=chat.example.com");
        using var renewed = CreateSelfSigned("CN=chat.example.com");
        var trust = new ServerTrust { PinnedFingerprint = KeyPin(before) };
        (string Previous, string Renewed)? raised = null;
        trust.CertificateRenewed += (previous, current) => raised = (previous, current);

        Assert.True(trust.ValidateCertificate(this, renewed, null, SslPolicyErrors.None));

        Assert.Equal((KeyPin(before), KeyPin(renewed)), raised);
        Assert.Equal(KeyPin(renewed), trust.PinnedFingerprint);
        Assert.Equal(KeyPin(renewed), trust.ObservedFingerprint);

        // The old certificate no longer matches; without a valid chain it is
        // refused now.
        Assert.False(trust.ValidateCertificate(this, before, null, SslPolicyErrors.RemoteCertificateChainErrors));
    }

    [Fact]
    public void The_Same_Certificate_Does_Not_Report_A_Renewal()
    {
        using var server = CreateSelfSigned("CN=chat.example.com");
        var trust = new ServerTrust { PinnedFingerprint = ServerTrust.FormatFingerprint(KeyPin(server)).ToLowerInvariant() };
        var raised = 0;
        trust.CertificateRenewed += (_, _) => raised++;

        Assert.True(trust.ValidateCertificate(this, server, null, SslPolicyErrors.None));
        Assert.True(trust.ValidateCertificate(this, server, null, SslPolicyErrors.None));

        Assert.Equal(0, raised);
    }

    [Fact]
    public void A_Refused_Certificate_Is_Reported_With_Both_Fingerprints()
    {
        using var server = CreateSelfSigned("CN=Inferno Server");
        using var replaced = CreateSelfSigned("CN=Inferno Server");
        var trust = new ServerTrust { PinnedFingerprint = KeyPin(server) };

        Assert.False(trust.ValidateCertificate(this, replaced, null, SslPolicyErrors.RemoteCertificateChainErrors));

        Assert.Equal(new CertificateMismatch(KeyPin(server), KeyPin(replaced)), trust.LastMismatch);

        // Resetting the trust (a new pin) forgets the refusal.
        trust.PinnedFingerprint = null;
        Assert.Null(trust.LastMismatch);
    }

    [Fact]
    public void Concurrent_Handshakes_With_The_Renewed_Certificate_Report_It_Once()
    {
        using var before = CreateSelfSigned("CN=chat.example.com");
        using var renewed = CreateSelfSigned("CN=chat.example.com");
        var trust = new ServerTrust { PinnedFingerprint = KeyPin(before) };
        var raised = 0;
        trust.CertificateRenewed += (_, _) => Interlocked.Increment(ref raised);

        Parallel.For(0, 32, _ =>
            Assert.True(trust.ValidateCertificate(this, renewed, null, SslPolicyErrors.None)));

        Assert.Equal(1, raised);
    }

    [Fact]
    public void A_Key_Pin_Accepts_A_Renewed_Certificate_With_The_Same_Key()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var server = CreateSelfSigned("CN=Inferno Server", key);
        using var renewed = CreateSelfSigned("CN=Inferno Server", key, days: 1_000);
        using var impostor = CreateSelfSigned("CN=Inferno Server");
        Assert.NotEqual(
            server.GetCertHashString(HashAlgorithmName.SHA256),
            renewed.GetCertHashString(HashAlgorithmName.SHA256));
        var trust = new ServerTrust { PinnedFingerprint = KeyPin(server) };
        var raised = 0;
        trust.CertificateRenewed += (_, _) => raised++;

        Assert.True(trust.ValidateCertificate(this, renewed, null, SslPolicyErrors.RemoteCertificateChainErrors));
        Assert.Equal(KeyPin(server), trust.ObservedFingerprint);
        Assert.Equal(0, raised);

        // Another key is refused and reported with both key fingerprints.
        Assert.False(trust.ValidateCertificate(this, impostor, null, SslPolicyErrors.RemoteCertificateChainErrors));
        Assert.Equal(new CertificateMismatch(KeyPin(server), KeyPin(impostor)), trust.LastMismatch);
    }

    [Fact]
    public void Key_Pins_Are_Shown_As_Hex_Pairs_Like_The_Server_Log()
    {
        using var server = CreateSelfSigned("CN=Inferno Server");
        var pin = KeyPin(server);
        var hex = Convert.ToHexString(SHA256.HashData(server.PublicKey.ExportSubjectPublicKeyInfo()));

        Assert.Equal(hex, pin);
        Assert.Equal(
            string.Join(':', Enumerable.Range(0, 32).Select(index => hex.Substring(index * 2, 2))),
            ServerTrust.FormatFingerprint(pin));

        // What people compare: the first 128 bits in eight groups, as the
        // server logs them, from a pin in any of its spellings.
        var code = ServerKeyCode.FromFingerprint(pin);
        Assert.Equal(string.Join(' ', Enumerable.Range(0, 8).Select(index => hex.Substring(index * 4, 4))), code);
        Assert.Equal(code, ServerKeyCode.FromFingerprint(ServerTrust.FormatFingerprint(pin).ToLowerInvariant()));
        Assert.Equal(code, ServerKeyCode.Format(SHA256.HashData(server.PublicKey.ExportSubjectPublicKeyInfo())));
    }

    internal static string KeyPin(X509Certificate2 certificate) => ServerTrust.KeyPin(certificate);

    internal static X509Certificate2 CreateSelfSigned(string subject, ECDsa? key = null, int days = 30)
    {
        using var created = key is null ? ECDsa.Create(ECCurve.NamedCurves.nistP256) : null;
        var request = new CertificateRequest(subject, key ?? created!, HashAlgorithmName.SHA256);
        var now = DateTimeOffset.UtcNow;
        return request.CreateSelfSigned(now.AddDays(-1), now.AddDays(days));
    }
}

[Collection(ClientConfigDirectoryCollection.Name)]
public sealed class TrustedCertificateTrackerTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"inferno-trust-{Guid.NewGuid():N}");
    private readonly string? _previous = Environment.GetEnvironmentVariable("INFERNO_CONFIG_DIR");

    public TrustedCertificateTrackerTests()
    {
        Directory.CreateDirectory(_directory);
        Environment.SetEnvironmentVariable("INFERNO_CONFIG_DIR", _directory);
    }

    [Fact]
    public void A_Renewed_Certificate_Is_Remembered_In_Session_And_Settings()
    {
        using var before = ServerTrustTests.CreateSelfSigned("CN=chat.example.com");
        using var renewed = ServerTrustTests.CreateSelfSigned("CN=chat.example.com");
        var serverUri = new Uri("https://chat.example.com:5443");
        var store = new SettingsStore(new AppPaths());
        var settings = store.Current;
        settings.TrustedFingerprints[serverUri.Authority] = ServerTrustTests.KeyPin(before);
        store.Save(settings);

        var session = new AppSession();
        session.Set(Auth(), Info(), serverUri, ServerTrustTests.KeyPin(before));
        var trust = new ServerTrust { PinnedFingerprint = ServerTrustTests.KeyPin(before) };
        using var tracker = new TrustedCertificateTracker(trust, session, store, action => action());

        Assert.True(trust.ValidateCertificate(this, renewed, null, SslPolicyErrors.None));

        Assert.Equal(ServerTrustTests.KeyPin(renewed), session.CertificateFingerprint);
        Assert.Equal(
            ServerTrustTests.KeyPin(renewed),
            new SettingsStore(new AppPaths()).Current.TrustedFingerprints[serverUri.Authority]);
    }

    [Fact]
    public void A_Disposed_Tracker_No_Longer_Follows_Renewals()
    {
        using var before = ServerTrustTests.CreateSelfSigned("CN=chat.example.com");
        using var renewed = ServerTrustTests.CreateSelfSigned("CN=chat.example.com");
        var session = new AppSession();
        session.Set(Auth(), Info(), new Uri("https://chat.example.com"), ServerTrustTests.KeyPin(before));
        var trust = new ServerTrust { PinnedFingerprint = ServerTrustTests.KeyPin(before) };
        var tracker = new TrustedCertificateTracker(trust, session, new SettingsStore(new AppPaths()), action => action());
        tracker.Dispose();

        Assert.True(trust.ValidateCertificate(this, renewed, null, SslPolicyErrors.None));

        Assert.Equal(ServerTrustTests.KeyPin(before), session.CertificateFingerprint);
    }

    private static AuthResponse Auth() => new(
        "access",
        DateTimeOffset.UtcNow.AddMinutes(15),
        "refresh",
        DateTimeOffset.UtcNow.AddDays(30),
        new UserDto(Guid.NewGuid(), "ada", "Ada", InfernoRoles.Member, "#ff6600", string.Empty, DateTimeOffset.UtcNow, TwoFactorEnabled: false),
        Guid.NewGuid());

    private static ServerInfoDto Info() => new(
        "Inferno", "0.0.0", InfernoInfo.ProtocolVersion, false, false, true, null, 5444, 10, DateTimeOffset.UtcNow, InfernoLimits.Default);

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("INFERNO_CONFIG_DIR", _previous);
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch
        {
        }
    }
}

[Collection(ClientConfigDirectoryCollection.Name)]
public sealed class PrivateFileTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"inferno-private-{Guid.NewGuid():N}");
    private readonly string? _previous = Environment.GetEnvironmentVariable("INFERNO_CONFIG_DIR");

    public PrivateFileTests()
    {
        Directory.CreateDirectory(_directory);
        Environment.SetEnvironmentVariable("INFERNO_CONFIG_DIR", _directory);
    }

    [Fact]
    public void Secret_files_are_private_and_replace_a_stale_temporary_file()
    {
        var paths = new AppPaths();
        var target = Path.Combine(paths.ConfigDirectory, "secret.json");
        // A leftover temporary file from a crash, readable by everyone.
        File.WriteAllText(target + ".tmp", "old");
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(target + ".tmp", UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.OtherRead);
        }

        paths.WritePrivateFile(target, "{\"secret\":true}");

        Assert.Equal("{\"secret\":true}", File.ReadAllText(target));
        Assert.False(File.Exists(target + ".tmp"));
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(target));
        }
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("INFERNO_CONFIG_DIR", _previous);
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch
        {
        }
    }
}
