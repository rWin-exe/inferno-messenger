using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Inferno.Client.Controls;
using Inferno.Client.Localization;
using Inferno.Client.Services;
using Inferno.Client.ViewModels;
using Inferno.Shared;
using Inferno.Shared.Contracts;
using Inferno.Shared.Crypto;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Inferno.Tests;

public sealed class InviteLinkTests
{
    private static readonly string Pin = Convert.ToHexString(SHA256.HashData("server key"u8));

    [Theory]
    [InlineData("https://chat.example.com:5443", "chat.example.com", 5443)]
    [InlineData("https://Chat.Example.com", "chat.example.com", 443)]
    [InlineData("https://192.168.1.20:5443", "192.168.1.20", 5443)]
    [InlineData("https://[2001:db8::7]:5443", "2001:db8::7", 5443)]
    public void An_invitation_survives_the_round_trip_through_its_text(string server, string host, int port)
    {
        var link = InviteLink.For(new Uri(server), ServerTrust.FormatFingerprint(Pin).ToLowerInvariant(), "abcd-efgh-jkmn");

        Assert.NotNull(link);
        Assert.Equal(new InviteLink(host, port, Pin, "ABCDEFGHJKMN"), link);
        var text = link.ToText();

        // Capitals only (and no brackets around an IPv6 address): the QR
        // code stays in alphanumeric mode.
        Assert.StartsWith(InviteLink.Prefix, text);
        Assert.Equal(text.ToUpperInvariant(), text);
        Assert.DoesNotContain('[', text);

        Assert.True(InviteLink.TryParse(text, out var parsed));
        Assert.Equal(link, parsed);
        Assert.Equal(new Uri(server), parsed!.ServerUri);
        Assert.Equal("ABCD-EFGH-JKMN", parsed.DisplayCode);

        // Pasted with stray spaces or in lower case, it still reads.
        Assert.True(InviteLink.TryParse("  " + text.ToLowerInvariant() + "\n", out var lower));
        Assert.Equal(link, lower);
    }

    [Theory]
    [InlineData("")]
    [InlineData("https://chat.example.com:5443")]
    [InlineData("INFERNO:J:")]
    [InlineData("INFERNO:J:AAAA:ABCD:5443:chat.example.com")]
    [InlineData("INFERNO:J:{key}:ABCD:0:chat.example.com")]
    [InlineData("INFERNO:J:{key}:ABCD:70000:chat.example.com")]
    [InlineData("INFERNO:J:{key}:ABCD:+5443:chat.example.com")]
    [InlineData("INFERNO:J:{key}::5443:chat.example.com")]
    [InlineData("INFERNO:J:{key}:ABCD:5443:")]
    [InlineData("INFERNO:J:{key}:ABCD:5443:bad host")]
    [InlineData("INFERNO:J:{key}:ABCD:5443")]
    public void Anything_else_is_no_invitation(string text)
    {
        var key = Base32.Encode(Convert.FromHexString(Pin));

        Assert.False(InviteLink.TryParse(text.Replace("{key}", key, StringComparison.Ordinal), out var link));
        Assert.Null(link);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("AB:CD")]
    public void Without_a_complete_key_pin_there_is_no_invitation(string? pin) =>
        Assert.Null(InviteLink.For(new Uri("https://chat.example.com:5443"), pin, "ABCD-EFGH-JKMN"));

    [Fact]
    public void An_invitation_fits_a_small_qr_code()
    {
        var link = InviteLink.For(new Uri("https://inferno.example-community.org:5443"), Pin, "ABCD-EFGH-JKMN")!;

        var modules = QrCodeView.Encode(link.ToText());

        // Version 5 (37 modules) plus the quiet zone: in alphanumeric mode
        // a phone reads it from a screen at arm's length.
        Assert.NotNull(modules);
        Assert.True(modules.GetLength(0) <= 37 + 8, $"{modules.GetLength(0)} modules");
    }
}

/// <summary>
/// The sign-in screen against a real TLS server with a self-signed
/// certificate: an unknown key is asked about, a changed key is a warning,
/// and an invitation needs no question.
/// </summary>
[Collection(ClientConfigDirectoryCollection.Name)]
public sealed class LoginTrustTests : IAsyncLifetime
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"inferno-login-{Guid.NewGuid():N}");
    private readonly string? _previous = Environment.GetEnvironmentVariable("INFERNO_CONFIG_DIR");
    private readonly X509Certificate2 _certificate = ServerCertificate();
    private WebApplication? _server;
    private Uri _serverUri = null!;
    private bool _setupRequired;

    private string KeyPin => ServerTrust.KeyPin(_certificate);

    private string Authority => _serverUri.Authority;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_directory);
        Environment.SetEnvironmentVariable("INFERNO_CONFIG_DIR", _directory);

        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options =>
            options.Listen(IPAddress.Loopback, 0, listen => listen.UseHttps(_certificate)));
        _server = builder.Build();
        _server.MapGet("/api/server/info", () => Results.Json(new ServerInfoDto(
            "Inferno Test", "1.0.0", InfernoInfo.ProtocolVersion, _setupRequired, !_setupRequired, false, null, 5444, 10,
            DateTimeOffset.UtcNow, InfernoLimits.Default)));
        await _server.StartAsync();
        _serverUri = new Uri(_server.Urls.Single());
    }

    [Fact]
    public async Task An_unknown_server_key_is_asked_about_and_remembered_on_yes()
    {
        await using var client = new LoginClient();
        var login = client.Login;

        login.ServerUrl = _serverUri.GetLeftPart(UriPartial.Authority);
        await login.ProbeServerCommand.ExecuteAsync(null);

        Assert.True(login.HasPendingTrust);
        Assert.False(login.PendingTrustIsChange);
        Assert.Equal(ServerKeyCode.FromFingerprint(KeyPin), login.PendingTrustFingerprint);
        Assert.Null(login.PendingTrustPreviousFingerprint);
        Assert.Contains(Authority, login.PendingTrustText);
        Assert.Null(login.ErrorMessage);
        Assert.False(login.ServerReachable);
        Assert.Empty(new SettingsStore(new AppPaths()).Current.TrustedFingerprints);

        await login.ConfirmTrustCommand.ExecuteAsync(null);

        Assert.False(login.HasPendingTrust);
        Assert.Null(login.PendingTrustFingerprint);
        Assert.True(login.ServerReachable);
        Assert.Equal("Inferno Test", login.ServerName);
        Assert.False(login.IsRegisterMode);
        Assert.Equal(KeyPin, new SettingsStore(new AppPaths()).Current.TrustedFingerprints[Authority]);

        // From now on the key is simply trusted.
        await login.ProbeServerCommand.ExecuteAsync(null);
        Assert.False(login.HasPendingTrust);
        Assert.Null(login.ErrorMessage);
    }

    [Fact]
    public async Task Another_key_than_the_pinned_one_is_a_warning_and_no_keeps_the_pin()
    {
        using var previous = ServerTrustTests.CreateSelfSigned("CN=Inferno Server");
        var store = new SettingsStore(new AppPaths());
        var settings = store.Current;
        settings.TrustedFingerprints[Authority] = ServerTrust.KeyPin(previous);
        store.Save(settings);
        await using var client = new LoginClient();
        var login = client.Login;

        login.ServerUrl = _serverUri.GetLeftPart(UriPartial.Authority);
        await login.ProbeServerCommand.ExecuteAsync(null);

        Assert.True(login.HasPendingTrust);
        Assert.True(login.PendingTrustIsChange);
        Assert.Equal(ServerKeyCode.FromFingerprint(ServerTrust.KeyPin(previous)), login.PendingTrustPreviousFingerprint);
        Assert.Equal(ServerKeyCode.FromFingerprint(KeyPin), login.PendingTrustFingerprint);
        Assert.Contains(Authority, login.PendingTrustText);

        login.RejectTrustCommand.Execute(null);

        Assert.False(login.HasPendingTrust);
        Assert.NotNull(login.ErrorMessage);
        Assert.False(login.ServerReachable);
        Assert.Equal(ServerTrust.KeyPin(previous), new SettingsStore(new AppPaths()).Current.TrustedFingerprints[Authority]);
    }

    [Fact]
    public async Task A_new_server_without_accounts_opens_the_registration_with_the_setup_code()
    {
        _setupRequired = true;
        await using var client = new LoginClient();
        var login = client.Login;

        login.ServerUrl = _serverUri.GetLeftPart(UriPartial.Authority);
        await login.ProbeServerCommand.ExecuteAsync(null);
        await login.ConfirmTrustCommand.ExecuteAsync(null);

        Assert.True(login.ServerReachable);
        Assert.True(login.IsSetupRequired);
        Assert.True(login.IsRegisterMode);
        Assert.Equal(AppLocalization.Translate("Server einrichten"), login.ModeTitle);
        Assert.Equal(AppLocalization.Translate("Admin-Konto erstellen"), login.SubmitText);
        Assert.Equal(LoginStep.Account, login.Step);
    }

    [Fact]
    public async Task The_desktop_starts_with_the_server_and_moves_on_once_it_answers()
    {
        await using var client = new LoginClient();
        var login = client.Login;

        await login.OnOpenedAsync();
        Assert.Equal(LoginStep.Server, login.Step);
        Assert.False(login.CanGoBack);

        login.ServerUrl = _serverUri.GetLeftPart(UriPartial.Authority);
        await login.ProbeServerCommand.ExecuteAsync(null);

        // The question about the key belongs to the server step.
        Assert.Equal(LoginStep.Server, login.Step);
        Assert.True(login.HasPendingTrust);

        await login.ConfirmTrustCommand.ExecuteAsync(null);
        Assert.Equal(LoginStep.Account, login.Step);
        Assert.Equal("Inferno Test", login.ServerTitle);
        Assert.Null(login.StatusMessage);
        Assert.True(login.CanGoBack);

        login.BackCommand.Execute(null);
        Assert.Equal(LoginStep.Server, login.Step);
    }

    [Fact]
    public async Task A_phone_starts_with_the_welcome_and_a_pasted_invitation_goes_straight_to_the_account()
    {
        await using var client = new LoginClient();
        var login = client.Login;
        login.UsesWelcomeStep = true;

        await login.OnOpenedAsync();
        Assert.Equal(LoginStep.Welcome, login.Step);
        Assert.False(login.CanGoBack);

        // Nothing usable on the clipboard: the server step, with a hint.
        await login.PasteInviteAsync("hello");
        Assert.Equal(LoginStep.Server, login.Step);
        Assert.Equal(AppLocalization.Translate(LoginViewModel.NoInviteInClipboardText), login.ErrorMessage);
        Assert.True(login.CanGoBack);

        login.BackCommand.Execute(null);
        Assert.Equal(LoginStep.Welcome, login.Step);
        Assert.Null(login.ErrorMessage);

        await login.PasteInviteAsync(InviteLink.For(_serverUri, KeyPin, "ABCD-EFGH-JKMN")!.ToText());
        Assert.Equal(LoginStep.Account, login.Step);
        Assert.True(login.IsRegisterMode);
        Assert.Equal("ABCD-EFGH-JKMN", login.InviteCode);
        Assert.Equal("Inferno Test", login.ServerTitle);
        Assert.Equal(AppLocalization.Translate("Neu in der Crew"), login.ModeTitle);
    }

    [Fact]
    public async Task A_known_server_opens_on_the_account_and_back_leads_to_the_welcome()
    {
        var store = new SettingsStore(new AppPaths());
        var settings = store.Current;
        settings.ServerUrl = _serverUri.GetLeftPart(UriPartial.Authority);
        settings.RememberMe = false;
        store.Save(settings);
        await using var client = new LoginClient();
        var login = client.Login;
        login.UsesWelcomeStep = true;

        await login.OnOpenedAsync();
        Assert.Equal(LoginStep.Account, login.Step);

        // Until the server has answered, the card names its address.
        Assert.Equal(Authority, login.ServerTitle);

        login.BackCommand.Execute(null);
        Assert.Equal(LoginStep.Server, login.Step);
        login.BackCommand.Execute(null);
        Assert.Equal(LoginStep.Welcome, login.Step);
        Assert.False(login.CanGoBack);

        // "I already have an account" skips the server it already knows.
        login.ShowSignInCommand.Execute(null);
        Assert.Equal(LoginStep.Account, login.Step);
        Assert.False(login.IsRegisterMode);
        Assert.Equal(AppLocalization.Translate("Anmelden"), login.SubmitText);
    }

    [Fact]
    public async Task A_pasted_address_is_looked_at_at_once_and_a_typed_one_waits()
    {
        var store = new SettingsStore(new AppPaths());
        var settings = store.Current;
        settings.TrustedFingerprints[Authority] = KeyPin;
        store.Save(settings);
        await using var client = new LoginClient();
        var login = client.Login;
        await login.OnOpenedAsync();
        Assert.Null(login.AutoProbe);

        // Typed letter by letter: nothing happens until Enter or "Weiter".
        var address = _serverUri.GetLeftPart(UriPartial.Authority);
        foreach (var letter in address)
        {
            login.ServerUrl += letter;
        }

        Assert.Null(login.AutoProbe);
        Assert.Equal(LoginStep.Server, login.Step);

        // Pasted into the empty field: looked at right away.
        login.ServerUrl = string.Empty;
        login.ServerUrl = address;
        Assert.NotNull(login.AutoProbe);
        await login.AutoProbe;

        Assert.Equal(LoginStep.Account, login.Step);
        Assert.True(login.ServerReachable);
        Assert.Equal(AppLocalization.Translate("Beitritt nur mit Einladung"), login.ServerMeta);
        Assert.Equal(AppLocalization.Format("Inferno-Server {0}", "1.0.0"), login.ServerVersion);
    }

    [Fact]
    public async Task Enter_right_after_pasting_an_address_asks_about_the_key_once()
    {
        await using var client = new LoginClient();
        var login = client.Login;

        login.ServerUrl = _serverUri.GetLeftPart(UriPartial.Authority);
        await login.ProbeServerCommand.ExecuteAsync(null);
        Assert.True(login.HasPendingTrust);

        login.RejectTrustCommand.Execute(null);
        await login.AutoProbe!;

        // The pasted address was not looked at a second time.
        Assert.False(login.HasPendingTrust);
        Assert.NotNull(login.ErrorMessage);
        Assert.Equal(LoginStep.Server, login.Step);
    }

    [Fact]
    public async Task The_stored_address_is_not_looked_at_as_if_it_had_been_pasted()
    {
        var store = new SettingsStore(new AppPaths());
        var settings = store.Current;
        settings.ServerUrl = _serverUri.GetLeftPart(UriPartial.Authority);
        settings.RememberMe = false;
        store.Save(settings);
        await using var client = new LoginClient();
        var login = client.Login;

        await login.OnOpenedAsync();

        Assert.Null(login.AutoProbe);
        Assert.False(login.HasPendingTrust);
        Assert.Null(login.ErrorMessage);
    }

    [Fact]
    public async Task A_stored_session_is_tried_again_while_the_server_cannot_be_reached()
    {
        // A port nothing listens on: the phone started without network, say.
        using var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        var address = $"https://127.0.0.1:{port}";

        var paths = new AppPaths();
        var store = new SettingsStore(paths);
        var settings = store.Current;
        settings.ServerUrl = address;
        settings.LastUsername = "bert";
        settings.RememberMe = true;
        store.Save(settings);
        new SessionStore(paths).Save(new PersistedSession
        {
            ServerUrl = address,
            Username = "bert",
            DisplayName = "Bert",
            RefreshToken = "stored-refresh-token",
            RefreshTokenExpiresAt = DateTimeOffset.UtcNow.AddDays(30),
            SessionId = Guid.NewGuid()
        });

        await using var client = new LoginClient();
        var login = client.Login;
        var waits = new List<TimeSpan>();
        var gates = new List<TaskCompletionSource>();
        login.RestoreRetryDelay = (delay, token) =>
        {
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            token.Register(() => gate.TrySetCanceled(token));
            lock (waits)
            {
                waits.Add(delay);
                gates.Add(gate);
            }

            return gate.Task;
        };

        await login.OnOpenedAsync();

        // Not stuck at "restoring": it says what failed and that it tries again.
        Assert.NotNull(login.ErrorMessage);
        Assert.Equal(AppLocalization.Translate(LoginViewModel.RestoreRetryText), login.StatusMessage);
        Assert.Equal([LoginViewModel.RestoreRetryDelays[0]], waits);

        // The next attempt fails as well and waits longer.
        gates[0].SetResult();
        await WaitUntilAsync(() => waits.Count == 2);
        Assert.Equal(LoginViewModel.RestoreRetryDelays[1], waits[1]);
        Assert.False(client.Session.IsAuthenticated);

        // Signing in by hand ends the attempts in the background.
        login.Password = "a-very-long-test-password";
        Assert.True(gates[1].Task.IsCanceled);
        Assert.NotEqual(AppLocalization.Translate(LoginViewModel.RestoreRetryText), login.StatusMessage);
        Assert.Equal(2, waits.Count);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var until = DateTime.UtcNow.AddSeconds(20);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < until, "The condition did not become true in time.");
            await Task.Delay(20);
        }
    }

    [Fact]
    public async Task A_pasted_invitation_fills_in_everything_and_connects_without_a_question()
    {
        await using var client = new LoginClient();
        var login = client.Login;
        var link = InviteLink.For(_serverUri, KeyPin, "abcd-efgh-jkmn")!;

        login.ServerUrl = link.ToText();
        Assert.NotNull(login.AutoProbe);
        await login.AutoProbe;

        Assert.Equal(_serverUri.GetLeftPart(UriPartial.Authority), login.ServerUrl);
        Assert.Equal("ABCD-EFGH-JKMN", login.InviteCode);
        Assert.True(login.IsRegisterMode);
        Assert.False(login.HasPendingTrust);
        Assert.Null(login.ErrorMessage);
        Assert.True(login.ServerReachable);
        Assert.True(login.HasAppliedInvite);
        Assert.Equal(LoginStep.Account, login.Step);
        Assert.Null(login.StatusMessage);
        Assert.Equal(KeyPin, new SettingsStore(new AppPaths()).Current.TrustedFingerprints[Authority]);
    }

    [Fact]
    public async Task An_invitation_never_replaces_a_key_this_device_already_trusts()
    {
        // Someone sends an invitation for a known server with the key the
        // server shows now, while this device trusts another one.
        using var previous = ServerTrustTests.CreateSelfSigned("CN=Inferno Server");
        var store = new SettingsStore(new AppPaths());
        var settings = store.Current;
        settings.TrustedFingerprints[Authority] = ServerTrust.KeyPin(previous);
        store.Save(settings);
        await using var client = new LoginClient();
        var login = client.Login;

        login.ServerUrl = InviteLink.For(_serverUri, KeyPin, "ABCD-EFGH-JKMN")!.ToText();
        await login.AutoProbe!;

        // The warning with both keys, as without the invitation.
        Assert.True(login.HasPendingTrust);
        Assert.True(login.PendingTrustIsChange);
        Assert.Equal(ServerKeyCode.FromFingerprint(ServerTrust.KeyPin(previous)), login.PendingTrustPreviousFingerprint);
        Assert.Equal(ServerTrust.KeyPin(previous), new SettingsStore(new AppPaths()).Current.TrustedFingerprints[Authority]);

        await login.ConfirmTrustCommand.ExecuteAsync(null);

        Assert.True(login.ServerReachable);
        Assert.Equal(KeyPin, new SettingsStore(new AppPaths()).Current.TrustedFingerprints[Authority]);
    }

    [Fact]
    public async Task A_typed_invitation_waits_for_the_check_button()
    {
        await using var client = new LoginClient();
        var login = client.Login;
        var text = InviteLink.For(_serverUri, KeyPin, "ABCD-EFGH-JKMN")!.ToText();

        // Letter by letter: "...:<port>:1" already reads as an invitation to
        // host "1", so nothing is taken over while typing.
        foreach (var length in Enumerable.Range(1, text.Length))
        {
            login.ServerUrl = text[..length];
        }

        Assert.Null(login.AutoProbe);
        Assert.Equal(text, login.ServerUrl);

        await login.ProbeServerCommand.ExecuteAsync(null);
        Assert.NotNull(login.AutoProbe);
        await login.AutoProbe;

        Assert.Equal(_serverUri.GetLeftPart(UriPartial.Authority), login.ServerUrl);
        Assert.True(login.IsRegisterMode);
        Assert.True(login.ServerReachable);
        Assert.False(login.HasPendingTrust);
    }

    [Fact]
    public async Task An_invitation_naming_another_key_than_the_server_shows_is_a_warning()
    {
        using var other = ServerTrustTests.CreateSelfSigned("CN=Inferno Server");
        await using var client = new LoginClient();
        var login = client.Login;

        login.ServerUrl = InviteLink.For(_serverUri, ServerTrust.KeyPin(other), "ABCD-EFGH-JKMN")!.ToText();
        await login.AutoProbe!;

        Assert.True(login.HasPendingTrust);
        Assert.True(login.PendingTrustIsChange);
        Assert.False(login.ServerReachable);
        Assert.NotEqual(LoginStep.Account, login.Step);
    }

    [Fact]
    public async Task A_scanned_invitation_is_applied_and_any_other_code_is_refused()
    {
        await using var client = new LoginClient();
        var login = client.Login;
        Assert.False(login.CanScanInvite);

        login.QrScanner = () => Task.FromResult<string?>("https://example.com");
        Assert.True(login.CanScanInvite);
        await login.ScanInviteCommand.ExecuteAsync(null);

        Assert.Equal(AppLocalization.Translate("Dieser QR-Code ist keine Einladung zu einem Inferno-Server."), login.ErrorMessage);
        Assert.False(login.IsRegisterMode);

        var link = InviteLink.For(_serverUri, KeyPin, "ABCD-EFGH-JKMN")!;
        login.QrScanner = () => Task.FromResult<string?>(link.ToText());
        await login.ScanInviteCommand.ExecuteAsync(null);
        await login.AutoProbe!;

        Assert.True(login.IsRegisterMode);
        Assert.True(login.ServerReachable);
        Assert.Null(login.ErrorMessage);
    }

    [Fact]
    public async Task A_clicked_invitation_waits_for_the_sign_in_screen_and_fills_it_in_without_signing_up()
    {
        await using var client = new LoginClient();
        var login = client.Login;
        var link = InviteLink.For(_serverUri, KeyPin, "ABCD-EFGH-JKMN")!;

        // As a browser hands it over, before the window is open (cold start).
        client.InviteLinks.Receive(link.ToText().ToLowerInvariant() + "/");
        Assert.Null(login.AutoProbe);
        Assert.False(login.IsRegisterMode);

        await login.OnOpenedAsync();
        Assert.NotNull(login.AutoProbe);
        await login.AutoProbe;

        Assert.Equal(_serverUri.GetLeftPart(UriPartial.Authority), login.ServerUrl);
        Assert.Equal("ABCD-EFGH-JKMN", login.InviteCode);
        Assert.True(login.IsRegisterMode);
        Assert.True(login.ServerReachable);
        Assert.False(login.HasPendingTrust);
        Assert.Null(login.ErrorMessage);
        Assert.True(login.HasAppliedInvite);
        Assert.Equal(LoginStep.Account, login.Step);
        Assert.Null(login.StatusMessage);
        Assert.Equal(KeyPin, new SettingsStore(new AppPaths()).Current.TrustedFingerprints[Authority]);

        // Nothing is submitted (this server answers only the server info):
        // the account is created with the button.
        Assert.False(client.Session.IsAuthenticated);
    }

    [Fact]
    public async Task A_clicked_invitation_never_replaces_a_key_this_device_already_trusts()
    {
        using var previous = ServerTrustTests.CreateSelfSigned("CN=Inferno Server");
        var store = new SettingsStore(new AppPaths());
        var settings = store.Current;
        settings.TrustedFingerprints[Authority] = ServerTrust.KeyPin(previous);
        store.Save(settings);
        await using var client = new LoginClient();
        var login = client.Login;
        await login.OnOpenedAsync();

        client.InviteLinks.Receive(InviteLink.For(_serverUri, KeyPin, "ABCD-EFGH-JKMN")!.ToText());
        await login.AutoProbe!;

        Assert.True(login.HasPendingTrust);
        Assert.True(login.PendingTrustIsChange);
        Assert.False(login.ServerReachable);
        Assert.Equal(ServerTrust.KeyPin(previous), new SettingsStore(new AppPaths()).Current.TrustedFingerprints[Authority]);
    }

    [Fact]
    public async Task A_clicked_link_that_is_no_invitation_is_only_said()
    {
        await using var client = new LoginClient();
        var login = client.Login;
        await login.OnOpenedAsync();
        var serverUrl = login.ServerUrl;

        client.InviteLinks.Receive("inferno:D:AAAA");

        Assert.Equal(AppLocalization.Translate(LoginViewModel.NoInvitationLinkText), login.ErrorMessage);
        Assert.Null(login.AutoProbe);
        Assert.Equal(serverUrl, login.ServerUrl);
        Assert.False(login.IsRegisterMode);
    }

    [Fact]
    public async Task Plain_http_is_refused_before_anything_is_sent()
    {
        await using var client = new LoginClient();
        var login = client.Login;

        login.ServerUrl = "http://" + Authority;
        await login.ProbeServerCommand.ExecuteAsync(null);

        Assert.Equal(
            AppLocalization.Translate("Inferno verbindet sich nur über HTTPS. Nutze https:// oder eine Einladung des Servers."),
            login.ErrorMessage);
        Assert.False(login.HasPendingTrust);
        Assert.False(login.ServerReachable);
    }

    public async Task DisposeAsync()
    {
        if (_server is not null)
        {
            await _server.StopAsync();
            await _server.DisposeAsync();
        }

        _certificate.Dispose();
        Environment.SetEnvironmentVariable("INFERNO_CONFIG_DIR", _previous);
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch
        {
        }
    }

    private static X509Certificate2 ServerCertificate()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=Inferno Server", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], critical: false));
        var now = DateTimeOffset.UtcNow;
        using var created = request.CreateSelfSigned(now.AddDays(-1), now.AddDays(30));

        // Through PKCS#12: the TLS stack of Windows needs the key in a key store.
        return X509CertificateLoader.LoadPkcs12(created.Export(X509ContentType.Pkcs12), password: null);
    }

    private sealed class LoginClient : IAsyncDisposable
    {
        private readonly RealtimeClient _realtime;

        public LoginClient()
        {
            var paths = new AppPaths();
            var trust = new ServerTrust();
            var sessions = new SessionStore(paths);
            var api = new InfernoApiClient(Session, trust, sessions);
            _realtime = new RealtimeClient(api, trust);
            Login = new LoginViewModel(
                Session, api, _realtime, trust, new SettingsStore(paths), sessions, new PasskeyClientService(api), InviteLinks);
        }

        public LoginViewModel Login { get; }

        public AppSession Session { get; } = new();

        /// <summary>Runs what it is handed at once: the tests are the UI thread.</summary>
        public InviteLinkRouter InviteLinks { get; } = new(action => action());

        public ValueTask DisposeAsync() => _realtime.DisposeAsync();
    }
}
