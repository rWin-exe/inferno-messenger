using Microsoft.Extensions.DependencyInjection;
using Inferno.Client.Localization;
using Inferno.Shared.Contracts;

namespace Inferno.Client.Services;

/// <summary>
/// Sends a reply typed into a notification, on Android and iOS alike. While
/// the app runs in this process it goes through the app's own client: a
/// second one refreshed the same stored session (and the server then ended
/// it) and wrote the same key store, sender keys included. Without the app,
/// a client of its own sends it; the app's sign-in waits until it is done
/// (<see cref="StoredSessionGate"/>).
/// </summary>
public static class QuickReplySender
{
    private static IServiceProvider? _appServices;

    /// <summary>The app has built its services; replies use them from now on.</summary>
    public static void AppStarted(IServiceProvider services) => Volatile.Write(ref _appServices, services);

    public static async Task SendAsync(NotificationReplyContext context, string text, CancellationToken cancellationToken = default)
    {
        if (!TryParseTarget(context.Target, out var targetId, out var targetIsWhisper) ||
            targetIsWhisper != context.IsWhisper ||
            targetId == Guid.Empty)
        {
            throw new InvalidOperationException(AppLocalization.Translate("Das Ziel der Benachrichtigung ist ungültig."));
        }

        if (Volatile.Read(ref _appServices) is { } services)
        {
            // The app signs in by itself; doing it behind its back here is
            // what this replaces.
            if (!services.GetRequiredService<AppSession>().IsAuthenticated)
            {
                throw new InvalidOperationException(AppLocalization.Translate("Melde dich in der App an, um zu antworten."));
            }

            await SendThroughAsync(
                services.GetRequiredService<InfernoApiClient>(),
                services.GetRequiredService<E2eeService>(),
                targetId,
                context,
                text,
                cancellationToken);
            return;
        }

        using (await StoredSessionGate.EnterAsync(cancellationToken))
        {
            var paths = new AppPaths();
            if (!ClientLog.IsInitialized)
            {
                ClientLog.Initialize(paths.LogFileTemplate);
            }

            if (!ClientProfile.IsCurrent(paths))
            {
                // The app has not opened since an update that starts over.
                throw new InvalidOperationException(AppLocalization.Translate("Keine gespeicherte Sitzung vorhanden."));
            }

            var settings = new SettingsStore(paths).Current;
            var sessionStore = new SessionStore(paths);
            var persisted = sessionStore.Load()
                ?? throw new InvalidOperationException(AppLocalization.Translate("Keine gespeicherte Sitzung vorhanden."));
            if (!Uri.TryCreate(persisted.ServerUrl, UriKind.Absolute, out var serverUri))
            {
                throw new InvalidOperationException(AppLocalization.Translate("Die gespeicherte Serveradresse ist ungültig."));
            }

            var session = new AppSession();
            var trust = new ServerTrust
            {
                // As at sign-in: the pin in the settings first (it follows renewals
                // and the answer to the trust question), then the session's.
                PinnedFingerprint = settings.TrustedFingerprints.GetValueOrDefault(serverUri.Authority) is { Length: > 0 } pinned
                    ? pinned
                    : persisted.CertificateFingerprint
            };
            var api = new InfernoApiClient(session, trust, sessionStore);
            api.Configure(serverUri);

            var serverInfo = await api.GetServerInfoAsync(cancellationToken);
            var auth = await api.RefreshSessionAsync(persisted.RefreshToken, cancellationToken);
            session.Set(auth, serverInfo, serverUri, trust.ObservedFingerprint ?? persisted.CertificateFingerprint);
            session.PersistAcrossRestarts = true;
            sessionStore.Save(session.CreatePersistedSession());

            var e2ee = new E2eeService(api, session, paths);
            await SendThroughAsync(api, e2ee, targetId, context, text, cancellationToken);

            // Before the app may open the key store: what this client holds
            // back for a moment (the vault entry of a new sender key) is
            // written now.
            await e2ee.FlushPendingAsync(cancellationToken);
        }
    }

    private static async Task SendThroughAsync(
        InfernoApiClient api,
        E2eeService e2ee,
        Guid targetId,
        NotificationReplyContext context,
        string text,
        CancellationToken cancellationToken)
    {
        var nonce = ClientNonce.Create();
        string? encryptedContent = null;
        if (context.IsWhisper || context.IsPrivate)
        {
            if (!e2ee.IsReady)
            {
                await e2ee.InitializeAsync(cancellationToken);
            }

            if (!e2ee.IsReady)
            {
                throw new InvalidOperationException(AppLocalization.Translate(
                    "Die Verschlüsselung ist auf diesem Gerät noch nicht bereit."));
            }

            encryptedContent = context.IsWhisper
                ? await e2ee.EncryptWhisperAsync(
                    targetId,
                    context.PeerUserId ?? throw new InvalidOperationException(AppLocalization.Translate("Der Flüsterpartner fehlt.")),
                    text,
                    nonce,
                    cancellationToken: cancellationToken)
                : await e2ee.EncryptRoomMessageAsync(targetId, text, nonce, cancellationToken: cancellationToken);
        }

        var request = new QuickReplyRequest(
            encryptedContent is null ? text : string.Empty,
            nonce,
            encryptedContent,
            context.MessageId == Guid.Empty ? null : context.MessageId);
        if (context.IsWhisper)
        {
            await api.SendWhisperMessageAsync(targetId, request, cancellationToken);
        }
        else
        {
            await api.SendChannelMessageAsync(targetId, request, cancellationToken);
        }
    }

    internal static bool TryParseTarget(string target, out Guid targetId, out bool isWhisper)
    {
        targetId = Guid.Empty;
        isWhisper = false;
        if (target.StartsWith("room:", StringComparison.Ordinal) &&
            Guid.TryParse(target[5..], out targetId))
        {
            return true;
        }

        if (target.StartsWith("whisper:", StringComparison.Ordinal) &&
            Guid.TryParse(target[8..], out targetId))
        {
            isWhisper = true;
            return true;
        }

        return false;
    }
}
