using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Inferno.Server.Auth;
using Inferno.Server.Data;
using Inferno.Shared.Contracts;
using Xunit;

namespace Inferno.IntegrationTests;

/// <summary>
/// Passkey sign-in end to end with a software authenticator: the server
/// verifies a real WebAuthn assertion. Before the handoff code, whoever had
/// started the ceremony received the session from the status poll – also an
/// attacker who had sent the ceremony link to the victim.
/// </summary>
public sealed class PasskeyLoginHandoffTests
{
    private const string Origin = "http://localhost:5080";

    [Fact]
    public async Task The_session_is_only_released_for_the_code_the_browser_showed()
    {
        await using var factory = CreateFactory();
        var admin = await factory.RegisterFirstAdminAsync();
        using var authenticator = await SoftwareAuthenticator.RegisterAsync(factory, admin.User.Id);
        using var client = factory.CreateClient();

        var ceremony = await BeginAsync(client, admin.User.Username);
        var code = await authenticator.CompleteAsync(factory, client, ceremony);
        Assert.Matches("^[0-9]{6}$", code);

        // The poll alone no longer yields a session.
        var status = await client.GetFromJsonAsync<PasskeyStatusDto>(
            $"/api/passkeys/login/status?ceremonyId={ceremony.CeremonyId}&pollSecret={Uri.EscapeDataString(ceremony.PollSecret)}");
        Assert.NotNull(status);
        Assert.Equal("confirm", status.State);
        Assert.Null(status.Auth);

        var wrongCode = code == "000000" ? "111111" : "000000";
        using var wrong = await ClaimAsync(client, ceremony, wrongCode);
        Assert.Equal(HttpStatusCode.BadRequest, wrong.StatusCode);
        Assert.Equal("passkey_code_invalid", await TestHttp.ReadErrorCodeAsync(wrong));

        using var claimed = await ClaimAsync(client, ceremony, $"{code[..3]} {code[3..]}");
        claimed.EnsureSuccessStatusCode();
        var auth = await InfernoServerFactory.ReadJsonAsync<AuthResponse>(claimed);
        Assert.Equal(admin.User.Id, auth.User.Id);
        using var authorized = factory.CreateClientWithToken(auth.AccessToken);
        Assert.Equal(HttpStatusCode.OK, (await authorized.GetAsync("/api/channels")).StatusCode);

        // Handed out once.
        using var again = await ClaimAsync(client, ceremony, code);
        Assert.Equal("passkey_ceremony_invalid", await TestHttp.ReadErrorCodeAsync(again));
    }

    [Fact]
    public async Task Too_many_wrong_codes_end_the_ceremony()
    {
        await using var factory = CreateFactory();
        var admin = await factory.RegisterFirstAdminAsync();
        using var authenticator = await SoftwareAuthenticator.RegisterAsync(factory, admin.User.Id);
        using var client = factory.CreateClient();
        var ceremony = await BeginAsync(client, admin.User.Username);
        var code = await authenticator.CompleteAsync(factory, client, ceremony);
        var wrongCode = code == "000000" ? "111111" : "000000";

        for (var attempt = 1; attempt < PasskeyCeremonyStore.MaxHandoffFailures; attempt++)
        {
            using var wrong = await ClaimAsync(client, ceremony, wrongCode);
            Assert.Equal("passkey_code_invalid", await TestHttp.ReadErrorCodeAsync(wrong));
        }

        using var last = await ClaimAsync(client, ceremony, wrongCode);
        Assert.Equal("passkey_ceremony_invalid", await TestHttp.ReadErrorCodeAsync(last));

        using var tooLate = await ClaimAsync(client, ceremony, code);
        Assert.Equal("passkey_ceremony_invalid", await TestHttp.ReadErrorCodeAsync(tooLate));
    }

    [Fact]
    public async Task A_code_needs_the_poll_secret_of_the_ceremony()
    {
        await using var factory = CreateFactory();
        var admin = await factory.RegisterFirstAdminAsync();
        using var authenticator = await SoftwareAuthenticator.RegisterAsync(factory, admin.User.Id);
        using var client = factory.CreateClient();
        var ceremony = await BeginAsync(client, admin.User.Username);
        var code = await authenticator.CompleteAsync(factory, client, ceremony);

        using var response = await client.PostAsJsonAsync(
            $"/api/passkeys/login/{ceremony.CeremonyId}/claim",
            new PasskeyLoginClaimRequest("not-the-secret", code));

        Assert.Equal("passkey_ceremony_invalid", await TestHttp.ReadErrorCodeAsync(response));
    }

    [Theory]
    [InlineData("passkey removed")]
    [InlineData("signed out everywhere")]
    [InlineData("password changed")]
    public async Task A_verified_sign_in_ends_when_the_owner_locks_the_account_down(string change)
    {
        await using var factory = CreateFactory();
        var admin = await factory.RegisterFirstAdminAsync();
        using var authenticator = await SoftwareAuthenticator.RegisterAsync(factory, admin.User.Id);
        using var client = factory.CreateClient();
        var ceremony = await BeginAsync(client, admin.User.Username);
        var code = await authenticator.CompleteAsync(factory, client, ceremony);

        // The owner reacts before the code reaches the app.
        using var owner = factory.CreateClientWithToken(admin.AccessToken);
        using var response = change switch
        {
            "passkey removed" => await owner.DeleteAsync($"/api/me/passkeys/{authenticator.PasskeyId}"),
            "signed out everywhere" => await owner.PostAsJsonAsync(
                "/api/me/sessions/revoke",
                new SignOutOtherSessionsRequest("a-very-long-test-password")),
            _ => await owner.PostAsJsonAsync(
                "/api/me/password",
                new ChangePasswordRequest("a-very-long-test-password", "another-very-long-password"))
        };
        response.EnsureSuccessStatusCode();

        using var claim = await ClaimAsync(client, ceremony, code);
        Assert.Equal("passkey_ceremony_invalid", await TestHttp.ReadErrorCodeAsync(claim));
    }

    [Fact]
    public async Task The_ceremony_page_warns_against_links_from_others()
    {
        await using var factory = CreateFactory();
        var admin = await factory.RegisterFirstAdminAsync();
        using var authenticator = await SoftwareAuthenticator.RegisterAsync(factory, admin.User.Id);
        using var client = factory.CreateClient();
        var ceremony = await BeginAsync(client, admin.User.Username);

        var page = await client.GetStringAsync($"{ceremony.BrowserPath}?secret={Uri.EscapeDataString(ceremony.PollSecret)}");

        Assert.Contains("Fahre nur fort, wenn du die Anmeldung gerade selbst", page, StringComparison.Ordinal);
    }

    private static InfernoServerFactory CreateFactory() => new(new Dictionary<string, string?>
    {
        ["Inferno:Passkeys:Enabled"] = "true",
        ["Inferno:Passkeys:Origin"] = Origin,
        ["Inferno:Passkeys:RpId"] = "localhost"
    });

    private static async Task<PasskeyCeremonyDto> BeginAsync(HttpClient client, string username)
    {
        using var begin = await client.PostAsJsonAsync("/api/passkeys/login/begin", new PasskeyLoginBeginRequest(username));
        begin.EnsureSuccessStatusCode();
        return await InfernoServerFactory.ReadJsonAsync<PasskeyCeremonyDto>(begin);
    }

    private static Task<HttpResponseMessage> ClaimAsync(HttpClient client, PasskeyCeremonyDto ceremony, string code) =>
        client.PostAsJsonAsync(
            $"/api/passkeys/login/{ceremony.CeremonyId}/claim",
            new PasskeyLoginClaimRequest(ceremony.PollSecret, code));

    /// <summary>A P-256 passkey stored for the user, signing like a platform authenticator.</summary>
    private sealed class SoftwareAuthenticator : IDisposable
    {
        private readonly ECDsa _key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        private readonly byte[] _credentialId = RandomNumberGenerator.GetBytes(16);
        private Guid _userId;

        public Guid PasskeyId { get; } = Guid.NewGuid();

        public static async Task<SoftwareAuthenticator> RegisterAsync(InfernoServerFactory factory, Guid userId)
        {
            var authenticator = new SoftwareAuthenticator { _userId = userId };
            var parameters = authenticator._key.ExportParameters(includePrivateParameters: false);
            await using var scope = factory.Services.CreateAsyncScope();
            var dbFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<InfernoDbContext>>();
            await using var db = await dbFactory.CreateDbContextAsync();
            db.Passkeys.Add(new PasskeyCredential
            {
                Id = authenticator.PasskeyId,
                UserId = userId,
                CredentialId = authenticator._credentialId,
                PublicKey = CoseKey(parameters.Q.X!, parameters.Q.Y!),
                SignCount = 0,
                Transports = "internal",
                Nickname = "Test key",
                CreatedAt = DateTimeOffset.UtcNow
            });
            await db.SaveChangesAsync();
            return authenticator;
        }

        /// <summary>Signs the ceremony's challenge and posts it like the ceremony page; returns the code it shows.</summary>
        public async Task<string> CompleteAsync(InfernoServerFactory factory, HttpClient client, PasskeyCeremonyDto ceremony)
        {
            var options = factory.Services.GetRequiredService<PasskeyCeremonyStore>().Get(ceremony.CeremonyId)!.OptionsJson;
            using var document = JsonDocument.Parse(options);
            var challenge = document.RootElement.GetProperty("challenge").GetString()!;

            var clientData = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
            {
                type = "webauthn.get",
                challenge,
                origin = Origin,
                crossOrigin = false
            }));
            var authenticatorData = new byte[37];
            SHA256.HashData("localhost"u8).CopyTo(authenticatorData, 0);
            authenticatorData[32] = 0x05; // user present + user verified
            authenticatorData[36] = 1; // sign count 1, big endian
            var signed = authenticatorData.Concat(SHA256.HashData(clientData)).ToArray();
            var signature = _key.SignData(signed, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);

            var assertion = new
            {
                id = Base64Url(_credentialId),
                rawId = Base64Url(_credentialId),
                type = "public-key",
                response = new
                {
                    authenticatorData = Base64Url(authenticatorData),
                    clientDataJSON = Base64Url(clientData),
                    signature = Base64Url(signature),
                    userHandle = Base64Url(_userId.ToByteArray())
                }
            };

            using var response = await client.PostAsJsonAsync(
                $"/api/passkeys/login/{ceremony.CeremonyId}/complete?secret={Uri.EscapeDataString(ceremony.PollSecret)}",
                assertion);
            response.EnsureSuccessStatusCode();
            using var result = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.True(result.RootElement.GetProperty("ok").GetBoolean(), result.RootElement.ToString());
            return result.RootElement.GetProperty("code").GetString()!;
        }

        public void Dispose() => _key.Dispose();

        /// <summary>COSE_Key for ES256: {1: 2, 3: -7, -1: 1, -2: x, -3: y}.</summary>
        private static byte[] CoseKey(byte[] x, byte[] y) =>
        [
            0xA5,
            0x01, 0x02,
            0x03, 0x26,
            0x20, 0x01,
            0x21, 0x58, 0x20, .. x,
            0x22, 0x58, 0x20, .. y
        ];

        private static string Base64Url(byte[] value) => System.Buffers.Text.Base64Url.EncodeToString(value);
    }
}
