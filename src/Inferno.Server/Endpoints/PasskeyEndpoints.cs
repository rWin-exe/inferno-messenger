using System.Globalization;
using System.Security.Cryptography;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.AspNetCore.SignalR;
using Inferno.Server.Auth;
using Inferno.Server.Hubs;
using Inferno.Server.Services;
using Inferno.Shared;
using Inferno.Shared.Contracts;

namespace Inferno.Server.Endpoints;

public static class PasskeyEndpoints
{
    private static readonly JsonSerializerOptions HtmlJsonOptions = new(JsonSerializerDefaults.Web)
    {
        Encoder = JavaScriptEncoder.Default
    };

    public static IEndpointRouteBuilder MapPasskeyEndpoints(this IEndpointRouteBuilder app)
    {
        var me = app.MapGroup("/api/me/passkeys")
            .RequireAuthorization()
            .RequireRateLimiting("public")
            .WithTags("Passkeys");

        me.MapGet("", async (
            HttpContext context,
            PasskeyService passkeys,
            CancellationToken cancellationToken) =>
        {
            var userId = context.User.UserId;
            if (userId is null)
            {
                return Results.Unauthorized();
            }

            return Results.Ok(await passkeys.ListAsync(userId.Value, cancellationToken));
        });

        me.MapDelete("/{passkeyId:guid}", async (
            Guid passkeyId,
            HttpContext context,
            PasskeyService passkeys,
            CancellationToken cancellationToken) =>
        {
            if (context.User.UserId is not { } userId || context.User.SessionId is not { } sessionId)
            {
                return Results.Unauthorized();
            }

            await passkeys.DeleteAsync(userId, sessionId, passkeyId, cancellationToken);
            return Results.NoContent();
        });

        me.MapPost("/register/begin", async (
            PasskeyRegisterBeginRequest request,
            HttpContext context,
            PasskeyService passkeys,
            CancellationToken cancellationToken) =>
        {
            if (context.User.UserId is not { } userId || context.User.SessionId is not { } sessionId)
            {
                return Results.Unauthorized();
            }

            return Results.Ok(await passkeys.BeginRegistrationAsync(
                userId,
                sessionId,
                request,
                cancellationToken));
        })
        // Verifies the password (and the second factor): same budget as login.
        .RequireRateLimiting("auth");

        me.MapGet("/register/status", (
            Guid ceremonyId,
            string pollSecret,
            HttpContext context,
            PasskeyService passkeys) =>
        {
            var userId = context.User.UserId;
            if (userId is null)
            {
                return Results.Unauthorized();
            }

            var status = passkeys.GetRegistrationStatus(ceremonyId, pollSecret, userId.Value);
            return status is null ? Results.NotFound() : Results.Ok(status);
        });

        var auth = app.MapGroup("/api/passkeys")
            .AllowAnonymous()
            .RequireRateLimiting("auth")
            .WithTags("Passkeys");

        auth.MapPost("/login/begin", async (
            PasskeyLoginBeginRequest request,
            PasskeyService passkeys,
            CancellationToken cancellationToken) =>
        {
            return Results.Ok(await passkeys.BeginLoginAsync(request.Username, cancellationToken));
        });

        auth.MapGet("/login/status", (
            Guid ceremonyId,
            string pollSecret,
            PasskeyService passkeys) =>
        {
            var status = passkeys.GetLoginStatus(ceremonyId, pollSecret);
            return status is null ? Results.NotFound() : Results.Ok(status);
        })
        // Polled once a second while the browser is open. In the strict
        // "auth" budget (12 a minute per address), the polls used up what
        // the browser's completion and the app's claim needed, and the
        // password sign-ins of everyone behind the same address with them.
        // The 256-bit poll secret is what protects this endpoint.
        .RequireRateLimiting("public");

        auth.MapPost("/register/{ceremonyId:guid}/complete", async (
            Guid ceremonyId,
            string? secret,
            JsonElement response,
            PasskeyService passkeys,
            CancellationToken cancellationToken) =>
        {
            var ok = await passkeys.CompleteRegistrationAsync(
                ceremonyId,
                secret,
                response.GetRawText(),
                cancellationToken);
            return Results.Ok(new { ok, message = ok ? "Passkey registriert." : "Registrierung fehlgeschlagen." });
        });

        auth.MapPost("/login/{ceremonyId:guid}/complete", async (
            Guid ceremonyId,
            string? secret,
            JsonElement response,
            PasskeyService passkeys,
            CancellationToken cancellationToken) =>
        {
            var code = await passkeys.CompleteLoginAsync(
                ceremonyId,
                secret,
                response.GetRawText(),
                cancellationToken);
            return code is null
                ? Results.Ok(new { ok = false, message = "Anmeldung fehlgeschlagen." })
                : Results.Ok(new { ok = true, message = "Passkey bestätigt.", code });
        });

        auth.MapPost("/login/{ceremonyId:guid}/claim", async (
            Guid ceremonyId,
            PasskeyLoginClaimRequest request,
            PasskeyService passkeys,
            HttpContext context,
            CancellationToken cancellationToken) =>
            Results.Ok(await passkeys.ClaimLoginAsync(
                ceremonyId,
                request,
                AuthEndpoints.ClientNameOf(context),
                cancellationToken)));

        app.MapGet("/passkeys/ceremony/{ceremonyId:guid}", (
            Guid ceremonyId,
            string? secret,
            PasskeyCeremonyStore ceremonies,
            HttpContext context) =>
        {
            var ceremony = ceremonies.Get(ceremonyId);
            if (ceremony is null || !ceremonies.ValidatePollSecret(ceremony, secret))
            {
                return Results.NotFound();
            }

            var completePath = ceremony.Type == PasskeyCeremonyType.Register
                ? $"/api/passkeys/register/{ceremonyId}/complete"
                : $"/api/passkeys/login/{ceremonyId}/complete";
            completePath += $"?secret={Uri.EscapeDataString(secret!)}";
            var config = new
            {
                type = ceremony.Type == PasskeyCeremonyType.Register ? "register" : "login",
                options = JsonDocument.Parse(ceremony.OptionsJson).RootElement.Clone(),
                completeUrl = completePath
            };
            var configJson = JsonSerializer.Serialize(config, HtmlJsonOptions);
            var title = ceremony.Type == PasskeyCeremonyType.Register ? "Passkey registrieren" : "Mit Passkey anmelden";
            var action = ceremony.Type == PasskeyCeremonyType.Register ? "Passkey erstellen" : "Passkey verwenden";
            var html = """
<!doctype html>
<html lang="de">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width,initial-scale=1">
<title>__TITLE__ · Inferno</title>
<style nonce="__NONCE__">
:root { color-scheme: dark; font-family: system-ui, sans-serif; }
body { margin:0; min-height:100vh; display:grid; place-items:center; background:#0d0e12; color:#f5efe7; }
main { width:min(460px, calc(100vw - 32px)); padding:28px; border:1px solid #2d2a34; border-radius:18px; background:#171820; }
h1 { margin:0 0 8px; font-size:22px; } p { color:#a9a3ad; line-height:1.5; }
button { width:100%; padding:12px 16px; border:0; border-radius:10px; background:#f2a65a; color:#181109; font-weight:700; font-size:15px; cursor:pointer; }
button:disabled { opacity:.5; cursor:wait; } #status { margin-top:16px; min-height:22px; color:#a9a3ad; font-size:13px; }
code { color:#f2a65a; } .ok { color:#6ee7a8 !important; } .error { color:#ff7b7b !important; }
.warn { color:#f2a65a; font-size:13px; } .code { font-size:34px; letter-spacing:6px; font-weight:700; color:#f5efe7; text-align:center; margin:8px 0; font-variant-numeric:tabular-nums; }
</style>
</head>
<body><main>
<h1>__TITLE__</h1>
<p>Inferno öffnet die Passkey-Abfrage deines Browsers. Es werden keine Passwörter an die Seite übertragen.</p>
__WARNING__
<button id="go" type="button">__ACTION__</button>
<div id="status" role="status">Bereit.</div>
<div id="handoff" hidden>
<p>Gib diesen Code in der Inferno-App ein, in der du die Anmeldung gestartet hast:</p>
<p id="code" class="code"></p>
<p class="warn">Gib den Code niemals an andere weiter. Inferno fragt dich nie per Nachricht danach.</p>
</div>
<script id="config" type="application/json">__CONFIG__</script>
<script nonce="__NONCE__">
const config = JSON.parse(document.getElementById('config').textContent);
const button = document.getElementById('go');
const status = document.getElementById('status');
button.addEventListener('click', async () => {
  button.disabled = true;
  status.className = '';
  status.textContent = 'Warte auf den Browser-Dialog…';
  try {
    if (!window.PublicKeyCredential) throw new Error('Dieser Browser unterstützt keine Passkeys.');
    const options = config.type === 'register'
      ? PublicKeyCredential.parseCreationOptionsFromJSON(config.options)
      : PublicKeyCredential.parseRequestOptionsFromJSON(config.options);
    const credential = config.type === 'register'
      ? await navigator.credentials.create({ publicKey: options })
      : await navigator.credentials.get({ publicKey: options });
    if (!credential) throw new Error('Kein Passkey erhalten.');
    const result = await fetch(config.completeUrl, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json', 'Accept': 'application/json', '__PROTOCOL_HEADER__': '__PROTOCOL__' },
      body: JSON.stringify(credential.toJSON())
    });
    const data = await result.json();
    if (!result.ok || !data.ok) throw new Error(data.message || 'Verifizierung fehlgeschlagen.');
    status.className = 'ok';
    if (data.code) {
      document.getElementById('code').textContent = data.code.slice(0, 3) + ' ' + data.code.slice(3);
      document.getElementById('handoff').hidden = false;
      button.hidden = true;
      status.textContent = 'Passkey bestätigt.';
    } else {
      status.textContent = 'Erfolgreich. Du kannst dieses Fenster schließen und zu Inferno zurückkehren.';
    }
  } catch (error) {
    status.className = 'error';
    status.textContent = error && error.message ? error.message : String(error);
    button.disabled = false;
  }
});
</script>
</main></body></html>
""";
            // A fresh nonce per page: only this page's own style and script
            // run, never markup that might have slipped into the options.
            var nonce = Convert.ToBase64String(RandomNumberGenerator.GetBytes(18));
            // A sign-in link can be sent to someone else ("please confirm your
            // passkey"); say plainly when not to continue.
            var warning = ceremony.Type == PasskeyCeremonyType.Login
                ? "<p class=\"warn\">Fahre nur fort, wenn du die Anmeldung gerade selbst in der Inferno-App gestartet hast.</p>"
                : string.Empty;
            html = html
                .Replace("__WARNING__", warning, StringComparison.Ordinal)
                .Replace("__TITLE__", title, StringComparison.Ordinal)
                .Replace("__ACTION__", action, StringComparison.Ordinal)
                .Replace("__NONCE__", nonce, StringComparison.Ordinal)
                .Replace("__PROTOCOL_HEADER__", InfernoInfo.ProtocolHeader, StringComparison.Ordinal)
                .Replace("__PROTOCOL__", InfernoInfo.ProtocolVersion.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)
                .Replace("__CONFIG__", configJson, StringComparison.Ordinal);
            context.Response.Headers.ContentSecurityPolicy =
                $"default-src 'none'; style-src 'nonce-{nonce}'; script-src 'nonce-{nonce}'; connect-src 'self'; " +
                "base-uri 'none'; form-action 'none'; frame-ancestors 'none'";
            return Results.Content(html, "text/html; charset=utf-8");
        })
        .AllowAnonymous()
        .RequireRateLimiting("public");

        return app;
    }
}
