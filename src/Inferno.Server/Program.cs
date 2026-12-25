using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.SignalR;
using Fido2NetLib;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting.WindowsServices;
using Serilog;
using Serilog.Events;
using Inferno.Server;
using Inferno.Server.Auth;
using Inferno.Server.Configuration;
using Inferno.Server.Data;
using Inferno.Server.Endpoints;
using Inferno.Server.Hubs;
using Inferno.Server.Security;
using Inferno.Server.Services;
using Inferno.Shared;
using Inferno.Shared.Realtime;

if (ServerCommandLine.TryHandle(args, Console.Out) is { } commandLineExitCode)
{
    return commandLineExitCode;
}

var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    // A Windows service starts in System32; the configuration lies beside
    // the executable.
    ContentRootPath = WindowsServiceHelpers.IsWindowsService() ? AppContext.BaseDirectory : null
});

// Under systemd (Type=notify) the unit only counts as started once the
// server is ready, and learns about a shutdown in progress. As a Windows
// service the server answers the service control manager. Both do nothing
// when the server runs in a console or a container.
builder.Services.AddSystemd();
builder.Services.AddWindowsService(service => service.ServiceName = "Inferno");

if (args.Any(argument => string.Equals(argument, "--healthcheck", StringComparison.OrdinalIgnoreCase)))
{
    var healthPort = builder.Configuration.GetValue("Inferno:Http:Port", 5080);
    using var healthClient = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
    try
    {
        using var healthRequest = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{healthPort}/readyz");
        if (HealthCheckProbe.ResolveHostHeader(builder.Configuration["AllowedHosts"]) is { } healthHost)
        {
            healthRequest.Headers.Host = healthHost;
        }

        using var response = await healthClient.SendAsync(healthRequest);
        Console.WriteLine(response.IsSuccessStatusCode ? "ready" : "not_ready");
        return response.IsSuccessStatusCode ? 0 : 1;
    }
    catch (Exception exception)
    {
        Console.Error.WriteLine($"healthcheck failed: {exception.Message}");
        return 1;
    }
}

var unknownSettings = UnknownSettings.Find(
    builder.Configuration.GetSection(InfernoOptions.SectionName),
    typeof(InfernoOptions));
if (unknownSettings.Count > 0)
{
    Console.Error.WriteLine("Inferno does not know these settings (misspelt or no longer used, see docs/CONFIGURATION.md):");
    foreach (var key in unknownSettings)
    {
        Console.Error.WriteLine($"  {key}");
    }

    return 1;
}

var options = builder.Configuration
    .GetSection(InfernoOptions.SectionName)
    .Get<InfernoOptions>() ?? new InfernoOptions();

options.Normalize();

var dataDirectory = DatabaseSetup.ResolveDataDirectory(builder.Configuration, builder.Environment);
options.DataDirectory = dataDirectory;

InfernoInstanceLock? instanceLock = null;
try
{
    instanceLock = InfernoInstanceLock.Acquire(dataDirectory);
}
catch (IOException exception)
{
    Console.Error.WriteLine(exception.Message);
    return 1;
}

if (DataReset.IsRequested(args))
{
    // A fresh start after an update that cannot take the old database over.
    using (instanceLock)
    {
        var aside = DataReset.MoveAside(dataDirectory, options.Backup, TimeProvider.System);
        Console.WriteLine(aside is null
            ? $"Nothing to move: {dataDirectory} holds no database. Start the server without {DataReset.Option}."
            : $"The previous data is now in {aside}. Start the server without {DataReset.Option}; it begins with an empty database.");
        return 0;
    }
}

if (AttachmentKeyCommands.IsCommand(args))
{
    // Operator commands for the attachment keys; the lock above keeps them
    // away from a running server.
    using (instanceLock)
    {
        return AttachmentKeyCommands.Run(
            args,
            dataDirectory,
            options.Attachments.KeyBackupPassphrase,
            AttachmentKeyCommands.ReadHiddenLine,
            Console.Out,
            Console.Error);
    }
}

var connectionString = DatabaseSetup.BuildConnectionString(dataDirectory);
var jwtKey = SecretFiles.LoadOrCreateJwtKey(dataDirectory, options.Auth.JwtKey);

ServerCertificateMaterial? certificateMaterial = null;
X509Certificate2? serverCertificate = null;
ServerCertificateHolder? certificateHolder = null;
var certificateRenewedAtStart = false;
if (options.Https.Enabled)
{
    certificateMaterial = SecretFiles.EnsureServerCertificate(dataDirectory, options.PublicHost);
    // Renewed before it is loaded: a certificate that expires soon (or did)
    // is replaced with one for the same key, which pinning clients accept.
    certificateRenewedAtStart = SecretFiles.RenewSelfSignedIfDue(certificateMaterial, options.PublicHost, DateTimeOffset.UtcNow);
    serverCertificate = SecretFiles.LoadCertificate(certificateMaterial);
    certificateHolder = new ServerCertificateHolder(serverCertificate);
}

var passkeysEnabled = options.Passkeys.Enabled;
var passkeyRpId = ResolvePasskeyRpId(options);
var passkeyOrigin = ResolvePasskeyOrigin(options, serverCertificate is not null);
var passkeyOrigins = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
{
    passkeyOrigin,
    $"https://localhost:{options.Https.Port}",
    $"http://localhost:{options.Http.Port}"
};

var logsDirectory = Path.Combine(dataDirectory, "logs");
Directory.CreateDirectory(logsDirectory);
FileSystemSecurity.RestrictDirectory(logsDirectory);

builder.Host.UseSerilog((_, _, loggerConfiguration) => loggerConfiguration
    .MinimumLevel.Is(LoggingOptions.ParseLevel(options.Logging.Level))
    .MinimumLevel.Override("Microsoft", LogEventLevel.Warning)
    .MinimumLevel.Override("Microsoft.Hosting.Lifetime", LogEventLevel.Information)
    .Enrich.FromLogContext()
    .WriteTo.Console(
        outputTemplate: "[{Timestamp:HH:mm:ss} {Level:u3}] {Message:lj}{NewLine}{Exception}")
    .WriteTo.File(
        Path.Combine(logsDirectory, "inferno-.log"),
        rollingInterval: RollingInterval.Day,
        retainedFileCountLimit: options.Logging.RetainedFileCountLimit,
        outputTemplate: "[{Timestamp:yyyy-MM-dd HH:mm:ss.fff} {Level:u3}] {Message:lj}{NewLine}{Exception}"));

builder.WebHost.ConfigureKestrel(kestrel =>
{
    kestrel.AddServerHeader = false;
    kestrel.Limits.MaxRequestBodySize = options.Limits.MaxAttachmentBytes + (1024 * 1024);
    kestrel.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(options.Resources.RequestHeadersTimeoutSeconds);
    kestrel.Limits.KeepAliveTimeout = TimeSpan.FromSeconds(options.Resources.KeepAliveTimeoutSeconds);
    kestrel.Limits.MaxConcurrentConnections = options.Resources.MaxConcurrentConnections;

    kestrel.Listen(
        ParseBindAddress(options.Http.BindAddress),
        options.Http.Port,
        listen =>
        {
            listen.Protocols = Microsoft.AspNetCore.Server.Kestrel.Core.HttpProtocols.Http1;
            listen.Use(next => listen.ApplicationServices.GetRequiredService<ConnectionsPerNetwork>().Middleware(next));
        });

    if (serverCertificate is not null)
    {
        kestrel.Listen(
            ParseBindAddress(options.Https.BindAddress),
            options.Https.Port,
            listen =>
            {
                listen.Protocols = Microsoft.AspNetCore.Server.Kestrel.Core.HttpProtocols.Http1AndHttp2;
                listen.Use(next => listen.ApplicationServices.GetRequiredService<ConnectionsPerNetwork>().Middleware(next));
                // Asked on every handshake, so a renewal takes effect
                // without a restart.
                listen.UseHttps(https => https.ServerCertificateSelector = (_, _) => certificateHolder!.Current);
            });
    }
});

builder.Services.AddSingleton(options);
builder.Services.AddSingleton(options.Limits);
if (certificateHolder is not null && certificateMaterial is not null)
{
    builder.Services.AddSingleton(certificateHolder);
    builder.Services.AddSingleton(certificateMaterial);
    builder.Services.AddHostedService<ServerCertificateRenewalService>();
}

builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<ServerJobStatus>();
builder.Services.AddSingleton<ServerStatusNotifier>();
if (passkeysEnabled)
{
    builder.Services.AddFido2(fido =>
    {
        fido.RPID = passkeyRpId;
        fido.RPName = options.Name;
        fido.Origins = passkeyOrigins;
        fido.TimestampDriftTolerance = 300_000;
    });
    builder.Services.AddSingleton<PasskeyCeremonyStore>();
    builder.Services.AddScoped<PasskeyService>();
}
builder.Services.AddSingleton<ServerRuntime>();
builder.Services.AddSingleton<IPasswordHasher, Argon2PasswordHasher>();
builder.Services.AddSingleton(new RecoveryCodeHasher(
    SecretFiles.LoadOrCreateSecret(dataDirectory, "recovery-codes.key")));
builder.Services.AddSingleton<TwoFactorService>();
builder.Services.AddSingleton(sp => new JwtTokenService(
    jwtKey,
    options.Auth,
    sp.GetRequiredService<TimeProvider>()));
builder.Services.AddSingleton<RegistrationGate>();
builder.Services.AddSingleton(services => new SetupCode(dataDirectory, services.GetRequiredService<ILogger<SetupCode>>()));
builder.Services.AddSingleton(services => new LoginThrottle(
    services.GetRequiredService<TimeProvider>(),
    new LoginNetworkFileStore(dataDirectory, services.GetRequiredService<ILogger<LoginNetworkFileStore>>()),
    SecretFiles.LoadOrCreateSecret(dataDirectory, "login-networks.key")));
builder.Services.AddSingleton<AuthService>();
builder.Services.AddSingleton(services => new PresenceService(
    options.Limits,
    services.GetRequiredService<TimeProvider>(),
    TimeSpan.FromSeconds(options.Resources.PresenceGraceSeconds)));
builder.Services.AddHostedService<PresenceSweeper>();
builder.Services.AddHostedService<HubAuthenticationSweeper>();
builder.Services.AddSingleton<HubConnectionRegistry>();
builder.Services.AddSingleton<PresenceNotifier>();
builder.Services.AddSingleton<SecurityNotifier>();
builder.Services.AddSingleton<VoiceSessionManager>();
builder.Services.AddSingleton<VoiceEndpoint>();
builder.Services.AddSingleton<VoiceRelayStats>();
builder.Services.AddSingleton<InfernoMetrics>();
builder.Services.AddSingleton<RealtimeRateLimiter>();
builder.Services.AddSingleton<HubConnectionGate>();
builder.Services.AddSingleton<SearchGate>();
builder.Services.AddSingleton<ChatService>();
builder.Services.AddSingleton<ChannelService>();
builder.Services.AddSingleton<InviteService>();
builder.Services.AddSingleton<UserService>();
builder.Services.AddSingleton<WhisperService>();
builder.Services.AddSingleton<ReadStateService>();
builder.Services.AddSingleton<ContactService>();
builder.Services.AddSingleton<IAttachmentScanner, ClamAvAttachmentScanner>();
builder.Services.AddSingleton<AttachmentService>();
builder.Services.AddSingleton<AttachmentDownloadSlots>();
builder.Services.AddSingleton<AttachmentKeyRotationService>();
builder.Services.AddHostedService(services => services.GetRequiredService<AttachmentKeyRotationService>());
builder.Services.AddHostedService<RetentionService>();
builder.Services.AddHostedService<DiskSpaceMonitor>();
builder.Services.AddSingleton<DeviceKeyService>();
builder.Services.AddSingleton<AccountDeviceService>();
builder.Services.AddSingleton<IdentityTransferStore>();
builder.Services.AddSingleton<DevicePairingRelay>();
builder.Services.AddSingleton<SenderKeyService>();
builder.Services.AddSingleton<VaultService>();
builder.Services.AddSingleton<DisappearingMessageSweeper>();
builder.Services.AddHostedService(services => services.GetRequiredService<DisappearingMessageSweeper>());
builder.Services.AddSingleton<RoomMemberListService>();
builder.Services.AddSingleton<ScreenShareService>();
builder.Services.AddHostedService<ScreenShareSweeper>();
builder.Services.AddSingleton<ModerationService>();
builder.Services.AddHostedService<VoiceRelayService>();
builder.Services.AddSingleton<DatabaseBackupService>();
builder.Services.AddHostedService(services => services.GetRequiredService<DatabaseBackupService>());

builder.Services.AddDbContextFactory<InfernoDbContext>(dbOptions =>
{
    dbOptions.UseSqlite(connectionString);
    dbOptions.EnableDetailedErrors(false);
    dbOptions.AddInterceptors(new SqlitePragmaInterceptor());
});

builder.Services.AddSignalR(signalR =>
    {
        signalR.MaximumReceiveMessageSize = options.Resources.MaxSignalRReceiveBytes;
        // Detailed errors are required so the stable error codes thrown as
        // HubException reach the client and can be localized. HubErrorFilter
        // keeps that safe by collapsing anything unexpected to internal_error.
        signalR.EnableDetailedErrors = true;
        signalR.AddFilter<HubErrorFilter>();
        signalR.KeepAliveInterval = TimeSpan.FromSeconds(10);
        signalR.ClientTimeoutInterval = TimeSpan.FromSeconds(30);
    })
    .AddJsonProtocol(json =>
    {
        json.PayloadSerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
        json.PayloadSerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull;
    });

// After AddSignalR, so that it replaces the default: a client that has
// stopped reading no longer holds up the calls that announce something.
builder.Services.AddSingleton(typeof(HubLifetimeManager<>), typeof(NonBlockingHubLifetimeManager<>));

builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(jwt =>
    {
        jwt.MapInboundClaims = false;
        jwt.TokenValidationParameters = JwtTokenService.CreateValidationParameters(jwtKey);
        jwt.Events = new JwtBearerEvents
        {
            OnMessageReceived = context =>
            {
                var accessToken = context.Request.Query["access_token"];
                if (!string.IsNullOrEmpty(accessToken) &&
                    context.HttpContext.Request.Path.StartsWithSegments(RealtimeNames.HubPath))
                {
                    context.Token = accessToken;
                }

                return Task.CompletedTask;
            },
            OnTokenValidated = async context =>
            {
                var userId = context.Principal?.UserId;
                var sessionId = context.Principal?.SessionId;
                if (userId is null || sessionId is null)
                {
                    context.Fail("invalid_user");
                    return;
                }

                // One lookup by primary key per request: the token's session
                // must still be active (signing out, removal from the device
                // list or a password change end it at once), and the account
                // not banned. Role and display name come along, so a
                // demotion takes effect even for an older token.
                var factory = context.HttpContext.RequestServices
                    .GetRequiredService<IDbContextFactory<InfernoDbContext>>();
                await using var db = await factory.CreateDbContextAsync();
                var current = await db.UserSessions.AsNoTracking()
                    .Where(session =>
                        session.Id == sessionId.Value &&
                        session.UserId == userId.Value &&
                        session.RevokedAt == null)
                    .Select(session => new
                    {
                        session.TokensNotBefore,
                        session.User.BannedAt,
                        session.User.Role,
                        session.User.DisplayName
                    })
                    .FirstOrDefaultAsync();
                if (current is null ||
                    AuthService.IsBeforeCutOff(current.TokensNotBefore, context.SecurityToken.ValidFrom))
                {
                    context.Fail("session_revoked");
                    return;
                }

                if (current.BannedAt is not null)
                {
                    context.Fail("account_unavailable");
                    return;
                }

                if (context.Principal?.Identity is not ClaimsIdentity identity)
                {
                    return;
                }

                foreach (var claim in identity.FindAll("role").ToArray())
                {
                    identity.RemoveClaim(claim);
                }

                identity.AddClaim(new Claim("role", current.Role));

                foreach (var claim in identity.FindAll("display_name").ToArray())
                {
                    identity.RemoveClaim(claim);
                }

                identity.AddClaim(new Claim("display_name", current.DisplayName));
            }
        };
    });

builder.Services.AddAuthorization(authorization =>
{
    authorization.AddPolicy("admin", policy =>
        policy.RequireRole(InfernoRoles.Admin));
    authorization.AddPolicy("moderator", policy =>
        policy.RequireRole(InfernoRoles.Admin, InfernoRoles.Moderator));
});

builder.Services.AddInfernoRateLimiting(options.RateLimits);
builder.Services.AddSingleton(services => new ConnectionsPerNetwork(
    options.Resources.MaxConnectionsPerNetwork,
    services.GetRequiredService<TrustedProxies>(),
    services.GetRequiredService<ILogger<ConnectionsPerNetwork>>()));
builder.Services.AddProblemDetails();

builder.Services.AddInfernoDataProtection(dataDirectory);

builder.Services.ConfigureHttpJsonOptions(json =>
{
    json.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
    json.SerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull;
});

var app = builder.Build();

// Created now, so that the uptime counts from the start and not from the
// first request that asked for it.
app.Services.GetRequiredService<ServerRuntime>();

// Created now, so that its instruments exist for whoever attaches later.
app.Services.GetRequiredService<InfernoMetrics>();

// Created now, so that it hears the first job that starts failing.
app.Services.GetRequiredService<ServerStatusNotifier>();

// Loaded now (the networks accounts signed in from), and written once more on
// the way out: a sign-in seconds before an update is not forgotten.
var loginThrottle = app.Services.GetRequiredService<LoginThrottle>();
app.Lifetime.ApplicationStopping.Register(loginThrottle.SaveNow);

await using (var scope = app.Services.CreateAsyncScope())
{
    var db = scope.ServiceProvider.GetRequiredService<InfernoDbContext>();
    try
    {
        await DatabaseSetup.InitializeAsync(db, app.Logger, CancellationToken.None);
    }
    catch (IncompatibleDatabaseException exception)
    {
        app.Logger.LogCritical("{Message}", exception.Message);
        Console.Error.WriteLine(exception.Message);
        return 1;
    }
}

var resetPasswordIndex = Array.FindIndex(
    args,
    argument => string.Equals(argument, "--reset-password", StringComparison.OrdinalIgnoreCase));
if (resetPasswordIndex >= 0)
{
    // Operator recovery, e.g. when the only administrator forgot the password.
    // Runs against the stopped server's data directory and exits.
    return await ResetPasswordFromCommandLineAsync(app.Services, args.ElementAtOrDefault(resetPasswordIndex + 1), args);
}

await DatabaseSetup.SeedAdminFromEnvironmentAsync(
    app.Services,
    app.Configuration,
    app.Logger,
    CancellationToken.None);

// A server without accounts says in its log how to create the first one.
await using (var scope = app.Services.CreateAsyncScope())
{
    var setupCode = app.Services.GetRequiredService<SetupCode>();
    if (await scope.ServiceProvider.GetRequiredService<InfernoDbContext>().Users.AnyAsync())
    {
        // A code file left behind by a stop right after the first registration.
        setupCode.Consume();
    }
    else
    {
        setupCode.EnsureLogged();
    }
}

app.UseMiddleware<ApiExceptionMiddleware>();
app.UseInfernoSecurityHeaders();
app.UseProtocolGate();
app.UseEndpointRequestBodyLimits();
app.UseRateLimiter();
app.UseAuthentication();
app.UseAuthorization();
app.UseHubConnectionGate();

app.MapHub<ChatHub>(RealtimeNames.HubPath).RequireAuthorization().RequireRateLimiting("realtime");
app.MapAuthEndpoints();
app.MapServerEndpoints();
app.MapProfileEndpoints();
app.MapChannelEndpoints();
app.MapWhisperEndpoints();
app.MapContactEndpoints();
app.MapAttachmentEndpoints();
app.MapDeviceKeyEndpoints();
app.MapAccountEndpoints();
app.MapVaultEndpoints();
app.MapScreenShareEndpoints();
if (passkeysEnabled)
{
    app.MapPasskeyEndpoints();
}

app.MapModerationEndpoints();
app.MapBackupEndpoints();
app.MapServerStatusEndpoints();

app.MapGet("/", () => Results.Text("Inferno server is running. Connect with the Inferno desktop client."))
    .AllowAnonymous()
    .WithTags("Server");

var scheme = serverCertificate is not null ? "https" : "http";
var publicPort = serverCertificate is not null ? options.Https.Port : options.Http.Port;
var displayHost = string.IsNullOrWhiteSpace(options.PublicHost) ? "localhost" : options.PublicHost;

// The relay binds its socket when hosted services start, which happens after
// this line. With Inferno:Voice:Port=0 the effective port is only known from the
// relay's own "Voice relay listening on ..." message and /api/server/info.
app.Logger.LogInformation(
    "{Product} {Version} started. API {Scheme}://{Host}:{Port}, voice UDP {VoicePort}.",
    InfernoInfo.Name,
    InfernoInfo.Version,
    scheme,
    displayHost,
    publicPort,
    options.Voice.Port == 0 ? "ephemeral" : options.Voice.Port.ToString());
app.Logger.LogInformation("Data directory: {DataDirectory}", dataDirectory);

if (serverCertificate is not null)
{
    if (certificateRenewedAtStart)
    {
        app.Logger.LogInformation(
            "Renewed the self-signed TLS certificate with the same key; valid until {NotAfter:yyyy-MM-dd}. Apps keep trusting it.",
            serverCertificate.NotAfter);
    }

    // What the apps show before they trust this server (they pin the whole
    // hash): it stays the same when the self-signed certificate is renewed.
    app.Logger.LogInformation(
        "Server key code: {Code}",
        ServerKeyCode.Format(SecretFiles.PublicKeyHash(serverCertificate)));

    // Apps pin the key and keep connecting after the expiry date; browsers
    // (the passkey page) do not.
    var remaining = serverCertificate.NotAfter.ToUniversalTime() - DateTime.UtcNow;
    if (SecretFiles.IsOwnSelfSigned(serverCertificate))
    {
        // Renewed automatically (see ServerCertificateRenewalService).
    }
    else if (remaining <= TimeSpan.Zero)
    {
        app.Logger.LogError(
            "The TLS certificate expired on {NotAfter:yyyy-MM-dd}. Replace it, or delete the generated certificate and its key to have a new one created (clients then have to confirm the new fingerprint).",
            serverCertificate.NotAfter);
    }
    else if (remaining <= TimeSpan.FromDays(60))
    {
        app.Logger.LogWarning(
            "The TLS certificate expires on {NotAfter:yyyy-MM-dd} ({Days} days). Replace it, or delete the generated certificate and its key to have a new one created (clients then have to confirm the new fingerprint).",
            serverCertificate.NotAfter,
            (int)remaining.TotalDays);
    }
}
else
{
    app.Logger.LogWarning(
        "HTTPS is disabled. Only run without TLS behind a trusted reverse proxy or on a trusted loopback interface.");
}

if (options.Attachments.RequireScan && string.IsNullOrWhiteSpace(options.Attachments.ClamAvHost))
{
    app.Logger.LogError(
        "Inferno:Attachments:RequireScan is on, but Inferno:Attachments:ClamAvHost is empty: every upload is rejected until a scanner is configured or RequireScan is switched off.");
}

try
{
    await app.RunAsync();
}
catch (Exception exception)
{
    Log.Fatal(exception, "Inferno server terminated unexpectedly.");
    return 1;
}
finally
{
    instanceLock?.Dispose();
    await Log.CloseAndFlushAsync();
}

return 0;

static async Task<int> ResetPasswordFromCommandLineAsync(IServiceProvider services, string? username, string[] arguments)
{
    if (string.IsNullOrWhiteSpace(username) || username.StartsWith("--", StringComparison.Ordinal))
    {
        Console.Error.WriteLine("Usage: Inferno.Server --reset-password <username> [--reset-2fa]");
        return 2;
    }

    var resetTwoFactor = arguments.Any(argument => string.Equals(argument, "--reset-2fa", StringComparison.OrdinalIgnoreCase));
    await using var scope = services.CreateAsyncScope();
    var db = scope.ServiceProvider.GetRequiredService<InfernoDbContext>();
    var normalized = AuthRules.NormalizeUsername(username);
    var user = await db.Users.AsNoTracking().FirstOrDefaultAsync(item => item.Username == normalized);
    if (user is null)
    {
        Console.Error.WriteLine($"No user named '{normalized}'.");
        return 1;
    }

    var temporary = await scope.ServiceProvider.GetRequiredService<AuthService>()
        .ResetPasswordAsync(user.Id, resetTwoFactor, CancellationToken.None);
    Console.WriteLine($"Temporary password for '{user.Username}': {temporary}");
    Console.WriteLine("All sessions of this account were signed out. The user is asked to choose a new password after signing in.");
    if (resetTwoFactor)
    {
        Console.WriteLine("Two-factor authentication was removed.");
    }

    return 0;
}

static string ResolvePasskeyRpId(InfernoOptions options)
{
    var value = options.Passkeys.RpId ?? options.PublicHost ?? "localhost";
    if (Uri.TryCreate(value.Contains("://") ? value : "https://" + value, UriKind.Absolute, out var uri))
    {
        return uri.Host;
    }

    return "localhost";
}

static string ResolvePasskeyOrigin(InfernoOptions options, bool tls)
{
    if (!string.IsNullOrWhiteSpace(options.Passkeys.Origin))
    {
        return options.Passkeys.Origin.TrimEnd('/');
    }

    var host = string.IsNullOrWhiteSpace(options.PublicHost) ? "localhost" : options.PublicHost.Trim();
    if (Uri.TryCreate(host.Contains("://") ? host : "https://" + host, UriKind.Absolute, out var uri))
    {
        host = uri.Host;
    }

    var port = tls ? options.Https.Port : options.Http.Port;
    var scheme = tls ? "https" : "http";
    return $"{scheme}://{host}:{port}";
}

static IPAddress ParseBindAddress(string? value)
{
    if (string.IsNullOrWhiteSpace(value) || value is "*" or "0.0.0.0")
    {
        return IPAddress.Any;
    }

    if (value == "::")
    {
        return IPAddress.IPv6Any;
    }

    if (IPAddress.TryParse(value, out var address))
    {
        return address;
    }

    throw new InvalidOperationException($"Invalid bind address '{value}' in Inferno configuration.");
}

