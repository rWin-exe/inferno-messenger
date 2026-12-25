using System.Net.Http;
using System.Security.Authentication;
using Microsoft.AspNetCore.SignalR;
using Inferno.Client.Localization;
using Inferno.Shared;
using Inferno.Shared.Crypto;
using Inferno.Shared.Realtime;

namespace Inferno.Client.Services;

public sealed class ApiException(int statusCode, string code, string detail) : Exception(detail)
{
    public int StatusCode { get; } = statusCode;
    public string Code { get; } = code;
    public string DetailValue { get; } = detail;
}

/// <summary>The server speaks another protocol than this app (see <see cref="InfernoInfo.ProtocolVersion"/>).</summary>
public sealed class ProtocolMismatchException(int serverProtocol, string serverVersion)
    : Exception($"Remote protocol {serverProtocol} (Inferno {serverVersion}), local protocol {InfernoInfo.ProtocolVersion}.")
{
    public int ServerProtocol { get; } = serverProtocol;
    public string ServerVersion { get; } = serverVersion;
}

public static class ErrorMessages
{
    /// <summary>A screen share belongs to the call: shared and watched only in the voice of its room.</summary>
    public const string ScreenShareNeedsVoiceText =
        "Die Bildschirmfreigabe gehört zum Gespräch und ist Ende-zu-Ende-verschlüsselt: Tritt dem Voice dieses Raums bei, um zu teilen oder zuzusehen.";

    /// <summary>The TLS handshake failed for another reason than a key in question.</summary>
    public const string NoTlsText =
        "Keine sichere Verbindung: Unter dieser Adresse antwortet kein Inferno-Server über HTTPS. Prüfe Adresse und Port (Standard: 5443).";

    public static string For(Exception exception) =>
        AppLocalization.Translate(ForCore(exception));

    private static string ForCore(Exception exception) => exception switch
    {
        ApiException api => ForCode(api.Code, api.DetailValue),
        ProtocolMismatchException mismatch => mismatch.ServerProtocol < InfernoInfo.ProtocolVersion
            ? AppLocalization.Format(
                "Dieser Server ist älter als deine App (Server: Inferno {0}, App: Inferno {1}). Bitte den Betreiber, den Server zu aktualisieren.",
                mismatch.ServerVersion,
                InfernoInfo.Version)
            : AppLocalization.Format(
                "Deine App ist älter als der Server (App: Inferno {1}, Server: Inferno {0}). Bitte aktualisiere Inferno.",
                mismatch.ServerVersion,
                InfernoInfo.Version),
        // A key in question is asked about at sign-in (LoginViewModel); what
        // remains is no TLS at that address at all.
        AuthenticationException or HttpRequestException { InnerException: AuthenticationException } => NoTlsText,
        HttpRequestException { Message: var message } when message.Contains("SSL", StringComparison.OrdinalIgnoreCase) || message.Contains("certificate", StringComparison.OrdinalIgnoreCase) =>
            NoTlsText,
        HttpRequestException => "Der Server ist nicht erreichbar. Prüfe Adresse, Port und Netzwerk.",
        TaskCanceledException or TimeoutException => "Der Server hat zu lange nicht geantwortet.",
        HubException hub => ForCode(HubError.ExtractCode(hub.Message)),
        E2eeException e2ee => ForE2eeCode(e2ee.Code) ?? e2ee.Message,
        VoiceServiceException voice => voice.Message,
        ScreenCaptureException screen => screen.Message,
        InvalidOperationException invalid => invalid.Message,
        _ => "Etwas ist schiefgelaufen. Bitte versuche es noch einmal."
    };

    /// <summary>
    /// Failures of the shared crypto code carry a code instead of a text in
    /// the user's language (it has none); what the client throws itself is
    /// German already and has no code.
    /// </summary>
    private static string? ForE2eeCode(string? code) => code switch
    {
        null => null,
        E2eeErrorCodes.PayloadTooLong => "Die Nachricht ist zu lang, um sie zu verschlüsseln. Kürze den Text.",
        E2eeErrorCodes.NoUsableRecipient =>
            "Für dieses Gespräch ist kein Gerät angemeldet, das verschlüsselte Nachrichten lesen kann.",
        E2eeErrorCodes.EnvelopeTooLarge =>
            "Die verschlüsselte Nachricht ist zu groß. Kürze den Text oder sende weniger Anhänge auf einmal.",
        E2eeErrorCodes.MemberListTooLong => "Der Raum hat zu viele Mitglieder für eine verschlüsselte Mitgliederliste.",
        _ => "Die Verschlüsselung ist fehlgeschlagen. Versuche es noch einmal."
    };

    public static string ForCode(string? code, string? fallback = null) =>
        AppLocalization.Translate(ForCodeCore(code, fallback));

    private static string ForCodeCore(string? code, string? fallback = null) => code switch
    {
        "invalid_credentials" => "Benutzername oder Passwort ist falsch.",
        "totp_required" => "Bitte gib deinen Zwei-Faktor-Code ein.",
        "totp_invalid" => "Der Zwei-Faktor-Code ist ungültig oder bereits verwendet.",
        "totp_locked" => "Zu viele falsche Zwei-Faktor-Codes. Bitte warte 15 Minuten.",
        "password_change_required" => "Lege zuerst ein eigenes Passwort fest (Einstellungen › Sicherheit).",
        "passkey_code_invalid" => "Der Code stimmt nicht mit dem im Browser überein.",
        "passkey_ceremony_invalid" => "Die Passkey-Anfrage ist abgelaufen oder ungültig. Starte die Anmeldung erneut.",
        "passkey_unavailable" => "Für dieses Konto ist kein Passkey registriert.",
        "login_throttled" => "Zu viele fehlgeschlagene Anmeldungen bei diesem Konto. Warte 15 Minuten oder melde dich mit einem Passkey an.",
        "server_busy" => "Der Server prüft gerade viele Anmeldungen. Versuche es gleich noch einmal.",
        "redirected" => "Der Server leitet auf eine andere Adresse um. Prüfe die Serveradresse (zum Beispiel https:// statt http://).",
        "password_unchanged" => "Wähle ein Passwort, das sich vom bisherigen unterscheidet.",
        "current_password_invalid" => "Das aktuelle Passwort ist nicht korrekt.",
        "two_factor_already_enabled" => "Zwei-Faktor-Anmeldung ist schon an.",
        "two_factor_not_enabled" => "Zwei-Faktor-Anmeldung ist aus.",
        "two_factor_not_setup" => "Bitte starte zuerst die Zwei-Faktor-Einrichtung.",
        "two_factor_invalid_secret" => "Die Zwei-Faktor-Einrichtung ist ungültig. Bitte richte sie erneut ein.",
        "two_factor_unavailable" => "Der Server kann deine Authenticator-App gerade nicht prüfen. Verwende einen Notfall-Code oder bitte einen Admin, die Zwei-Faktor-Anmeldung zurückzusetzen.",
        "invite_required" => "Dieser Server benötigt einen Einladungscode.",
        "invite_invalid" => "Der Einladungscode ist ungültig oder wurde bereits aufgebraucht.",
        "username_taken" => "Dieser Benutzername ist bereits vergeben.",
        "invalid_username" => "Der Benutzername entspricht nicht der Serverrichtlinie.",
        "invalid_password" => "Das Passwort entspricht nicht der Serverrichtlinie.",
        "invalid_display_name" => "Der Anzeigename entspricht nicht der Serverrichtlinie.",
        "invalid_refresh_token" => "Deine Sitzung ist abgelaufen. Bitte melde dich erneut an.",
        "account_banned" => "Dieses Konto wurde gesperrt.",
        "banned" => "Dein Konto wurde gesperrt.",
        "muted" => "Du wurdest von einem Moderator stummgeschaltet.",
        "moderation_self" => "Du kannst diese Aktion nicht auf dich selbst anwenden.",
        "last_admin" => "Der letzte Admin kann nicht herabgestuft werden.",
        "role_invalid" => "Diese Rolle ist ungültig.",
        "whisper_self" => "Du kannst dir nicht selbst flüstern.",
        "whisper_not_found" => "Diese Unterhaltung existiert nicht mehr.",
        "timer_outdated" => "Jemand hat den Timer gerade geändert. Sieh nach, was jetzt gilt, und versuche es dann noch einmal.",
        "timer_clock_ahead" => "Die Uhr dieses Geräts geht vor. Stelle sie richtig und versuche es dann noch einmal.",
        "timer_private_only" => "Selbstlöschende Nachrichten gibt es nur in Flüstern und privaten Räumen.",
        "timer_signature_invalid" => "Der Timer ließ sich nicht mit deiner Konto-Identität signieren. Bestätige dieses Gerät zuerst.",
        "user_not_found" => "Dieser Benutzer existiert nicht.",
        "contact_self" => "Du kannst dich nicht selbst als Kontakt hinzufügen.",
        "rate_limited" => "Zu viele Versuche. Warte einen Moment und versuche es dann erneut.",
        "session_expired" => "Deine Sitzung ist abgelaufen. Bitte melde dich erneut an.",
        "channel_not_found" => "Dieser Raum existiert nicht mehr.",
        "channel_name_taken" => "Ein Raum mit diesem Namen existiert bereits.",
        "channel_name_invalid" => "Der Raumname ist ungültig.",
        "channel_topic_invalid" => "Das Raumthema ist zu lang.",
        "room_code_invalid" or "room_proof_invalid" => "Der Raumcode ist ungültig.",
        "channel_id_invalid" or "room_code_taken" => "Der Server hat den neuen Raum oder Code abgelehnt. Versuche es noch einmal.",
        "member_list_invalid" => "Der Server hat die signierte Mitgliederliste abgelehnt. Prüfe in den Einstellungen unter Sicherheit, ob dieses Gerät bestätigt ist.",
        "member_list_outdated" => "Die Mitgliederliste hat sich gerade geändert. Versuche es noch einmal.",
        "identity_missing" => "Dein Konto hat noch keine Konto-Identität. Sie entsteht, sobald sich dein erstes Gerät anmeldet.",
        "room_full" => "Dieser private Raum ist voll.",
        "private_room_limit" => "Du besitzt zu viele private Räume. Lösche zuerst einen.",
        "attachment_quota" => "Zu viele hochgeladene Dateien wurden noch nicht gesendet. Sende oder entferne sie zuerst.",
        "attachment_storage_quota" => "Dein Speicher für Anhänge auf diesem Server ist voll. Lösche ältere Nachrichten mit Anhängen oder bitte die Administration um mehr Platz.",
        "attachment_storage_full" => "Auf dem Server ist kein Platz mehr für Anhänge. Bitte die Administration, Speicher freizugeben.",
        "room_removed" => "Der Owner hat dich aus diesem Raum entfernt. Nur er kann dich wieder hinzufügen.",
        "last_channel" => "Der letzte Raum kann nicht gelöscht werden.",
        "attachment_limit" => "Es sind zu viele Anhänge.",
        "attachment_too_large" => "Die Datei ist zu groß.",
        "attachment_empty" => "Die Datei ist leer.",
        "attachment_infected" => "Die Datei wurde vom Virenscanner blockiert.",
        "attachment_scan_failed" => "Die Datei konnte nicht geprüft werden.",
        "attachment_unavailable" => "Anhänge sind derzeit nicht verfügbar.",
        "attachment_not_found" => "Der Anhang ist nicht verfügbar.",
        "attachment_missing" => "Die Datei ist nicht mehr verfügbar.",
        "attachment_integrity" => "Die Datei ist beschädigt.",
        "response_too_large" => "Der Server hat eine unerwartet große Antwort gesendet.",
        "reaction_invalid" => "Diese Reaktion ist nicht erlaubt.",
        "reply_not_found" => "Die ausgewählte Nachricht ist nicht mehr verfügbar.",
        "search_invalid" => "Der Suchbegriff ist ungültig.",
        "display_name_invalid" => "Der Anzeigename entspricht nicht der Serverrichtlinie.",
        "encrypted_content_conflict" => "Verschlüsselte Nachrichten dürfen keinen Klartext enthalten.",
        "encrypted_content_too_large" => "Die verschlüsselte Nachricht ist zu groß.",
        "encrypted_message_readonly" => "Eine verschlüsselte Nachricht lässt sich nur verschlüsselt bearbeiten. Lade das Gespräch neu und versuche es noch einmal.",
        "protocol_mismatch" => "Server und App passen nicht zusammen. Aktualisiere Inferno, oder bitte den Betreiber, den Server zu aktualisieren.",
        "encryption_required" => "Hier wird nur verschlüsselt geschrieben. Die Nachricht wurde nicht gesendet.",
        "owner_cannot_leave" => "Der Besitzer kann den Raum nicht verlassen.",
        "not_private_room" => "Dies ist kein privater Raum.",
        "device_id_invalid" => "Die Geräte-ID ist ungültig.",
        "device_key_invalid" => "Der Geräteschlüssel ist ungültig.",
        "device_limit_reached" => "Es sind zu viele Geräte registriert.",
        "device_not_found" => "Das Gerät wurde nicht gefunden.",
        "device_remove_invalid" => "Wähle genau ein Gerät oder eine Anmeldung aus.",
        "device_is_current" => "Dieses Gerät kannst du hier nicht entfernen. Melde dich auf ihm ab.",
        "session_not_found" => "Diese Anmeldung gibt es nicht mehr.",
        "device_not_confirmed" => "Bestätige dieses Gerät zuerst mit einem deiner anderen Geräte.",
        "session_proof_invalid" => "Dieses Gerät konnte sich nicht ausweisen. Melde dich ab und wieder an.",
        "device_signing_key_invalid" => "Der Signaturschlüssel ist ungültig.",
        "e2ee_public_room_unsupported" => "Öffentliche Räume sind nicht verschlüsselt.",
        "invite_generation_failed" => "Der Einladungscode konnte nicht erstellt werden.",
        "read_target_invalid" => "Das Lesestand-Ziel ist ungültig.",
        "screen_frame_invalid" => "Der Bildschirmrahmen ist ungültig.",
        "screen_share_needs_voice" => ScreenShareNeedsVoiceText,
        "setup_code_invalid" => "Der Setup-Code stimmt nicht. Der Server schreibt ihn beim Start in sein Log („Setup code for the first account“).",
        "screen_share_active" => "Es läuft bereits eine Bildschirmfreigabe.",
        "screen_share_not_found" => "Es ist keine Bildschirmfreigabe aktiv.",
        "voice_key_invalid" => "Der Voice-Schlüssel ist ungültig.",
        "message_invalid" => "Die Nachricht ist leer oder zu lang.",
        "nonce_conflict" => "Die Nachricht konnte nicht eindeutig zugeordnet werden.",
        "message_not_found" => "Diese Nachricht existiert nicht mehr.",
        "edit_window_expired" => "Diese Nachricht kann nicht mehr bearbeitet werden.",
        "forbidden" => "Du hast dafür keine Berechtigung.",
        "unauthorized" => "Deine Anmeldung ist nicht mehr gültig.",
        "status_invalid" => "Der Status ist zu lang.",
        "voice_channel_full" => "Dieser Voice-Raum ist voll.",
        "not_in_voice" => "Du bist nicht mit einem Voice-Raum verbunden.",
        "voice_unavailable" => "Voice konnte nicht gestartet werden. Versuch es gleich noch mal.",
        "backup_failed" => "Das Backup ist fehlgeschlagen. Den Grund zeigt „Serverzustand“.",
        "internal_error" => "Auf dem Server ist ein unerwarteter Fehler aufgetreten.",
        "connection_lost" => "Die Verbindung zum Server wurde unterbrochen.",
        _ => fallback is { Length: > 0 } ? fallback : "Unbekannter Fehler."
    };
}
