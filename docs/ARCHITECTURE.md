# Architektur

## Überblick

Inferno besteht aus drei .NET-10-Projekten in der Solution, zwei mobilen
Heads außerhalb davon und drei Prüfprojekten.

```text
Inferno.slnx
├── src/Inferno.Client              Avalonia-Desktop-Client (Linux/Windows/macOS)
├── src/Inferno.Server              ASP.NET Core Minimal API + SignalR + Voice-Relay
├── src/Inferno.Shared              DTOs, Verträge, Voice-Format, Validierung
├── tests/Inferno.Tests             Unit-Tests
├── tests/Inferno.IntegrationTests  Integrationstests gegen einen echten In-Process-Server
└── tests/Inferno.Client.Mobile.BuildCheck
                                    kompiliert die gemeinsame Mobile-UI unter Linux/Windows

src/Inferno.Client.Mobile           gemeinsame Mobile-UI (Views, Styles, App), kein Projekt
src/Inferno.Client.Android          Android-Head: Plattformdienste, Activity, Manifest
src/Inferno.Client.iOS              iOS-Head: Plattformdienste, AppDelegate, Info.plist
```

### Mobile Clients

Android und iOS teilen sich die komplette Oberfläche. `src/Inferno.Client.Mobile`
enthält Views, Styles, `App`, `MobileRootView`, den mobilen Dialogdienst und
`MobileShellViewModel` genau einmal; beide Heads binden den Ordner über
`Inferno.Client.Mobile.props` ein. Dieselbe Datei verlinkt die View-Models und
Dienste, die auch der Desktop-Client nutzt, und die gemeinsamen
Paketreferenzen.

Plattformunterschiede laufen über die statische Klasse
`Inferno.Client.Mobile.MobilePlatform`, die jeder Head in
`Platform/MobilePlatform.cs` selbst implementiert (z. B. ob globales
Push-to-Talk verfügbar ist, ob ein Wisch vom linken Rand Overlays schließt
oder wie ein gewählter Download-Ordner dauerhaft freigegeben wird). XAML
bindet diese Werte per `x:Static`. Die Plattformdienste (Benachrichtigungen,
Zwischenablage, Bildschirmaufnahme, Push-to-Talk, Downloads, Passkeys) liegen
weiterhin in den Heads, unter denselben Klassennamen in
`Inferno.Client.Services`.

Weil die Heads nur mit den jeweiligen Workloads (Android) bzw. auf macOS (iOS)
bauen, kompiliert `tests/Inferno.Client.Mobile.BuildCheck` die gemeinsame
Mobile-UI zusätzlich gegen die Desktop-Dienste und einen `MobilePlatform`-Stub.
XAML-/Binding-Fehler in den Mobile-Views schlagen damit schon im normalen
CI-Build fehl, und die Stilregeln gelten auch für den gemeinsamen Mobile-Code.

Deployment-Assets sind bewusst zweigeteilt: `Dockerfile`, `docker-compose.yml`
und `.dockerignore` liegen im Repository-Root, weil Docker den Build-Kontext
dort erwartet und `docker compose up` ohne `-f`-Pfad funktionieren soll.
`deploy/` enthält zusätzlich Beispielkonfigurationen
(`appsettings.Production.json`, `inferno.service`, `Caddyfile`). Das weicht von
der im Projektauftrag vorgeschlagenen Aufteilung ab, bei der `deploy/` alle
Deployment-Dateien bündelt; die Abweichung ist in
[`deploy/README.md`](../deploy/README.md) begründet.

Der Client spricht zwei unabhängige Transporte:

1. **HTTPS + SignalR** für Auth, Räume, Nachrichten, Präsenz und
   Voice-Signaling.
2. **UDP** für verschlüsselte Opus-Frames im Voice-Betrieb.

Der Server ist zustandslos im HTTP-Sinn; persistenter Zustand liegt in SQLite.
Live-Präsenz und Voice-Sitzungen existieren nur im Speicher.

## Client

- **UI:** Avalonia 12.2, MVVM mit CommunityToolkit.Mvvm, eigenes dunkles
  Designsystem und Lucide-basierte Icons.
- **Netzwerk:** `InfernoApiClient` (REST, automatische Token-Erneuerung) und
  `RealtimeClient` (SignalR, automatische Reconnects).
- **Voice:** `VoiceService` mit SoundFlow/miniaudio für I/O, Concentus für
  Opus, eigenem Jitter-Buffer/Mixer, AES-GCM und UDP-Socket; `VoiceE2eeManager`
  koordiniert Gruppenkey-Epochen, Key-Requests und die innere E2EE-Schicht.
- **Sicherheit:** `ServerTrust` validiert TLS-Zertifikate und pinnt den
  öffentlichen Schlüssel (SHA-256 über die SPKI). Schlüsselspeicher, Sitzung
  und Entwürfe versiegelt `ProtectedFiles` (AES-256-GCM) mit einem Schlüssel
  aus dem Schlüsselbund des Systems (`IDeviceKeyProtector`: DPAPI, macOS- und
  iOS-Keychain, Secret Service, Android Keystore).
- **Eingabe:** globales Push-to-Talk via SharpHook, lokale Tastenbindung als
  Fallback, VAD-Alternative.
- **Darstellung:** `ThemeService` setzt Theme-Variante, Akzentpalette und
  Schriftgrößen zur Laufzeit.
- **Zustellung:** Pending-Nachrichten werden optimistisch angezeigt, erhalten
  eine Client-Nonce und können über eine Retry-Aktion idempotent erneut gesendet
  werden.

### Wichtige Flows

**Anmelden / Auto-Login**

1. Server-Info abrufen (Name, Setup-Zustand, Voice-Port).
2. TLS-Schlüssel prüfen (`ServerTrust`): Ein Zertifikat, das das System für
   den Namen akzeptiert, gilt, und der Pin folgt ihm. Sonst muss der
   Schlüssel gepinnt sein, aus einer Einladung (`InviteLink`, `INFERNO:J:…`)
   oder nach einer Rückfrage mit Fingerprint; bis dahin scheitert der
   Handshake. Einen abweichenden Schlüssel zeigt die App mit beiden
   Fingerprints. Nur `https://`. Eine Einladung kommt eingefügt, gescannt
   oder als `inferno:`-Link vom System: Kommandozeile und zweiter Start
   (`ClientInstanceLock`) unter Windows und Linux, Aktivierung
   (`IActivatableLifetime`) unter macOS, Android und iOS. `InviteLinkRouter`
   hält den Link, bis ein Bildschirm ihn nimmt: die Anmeldung (wie
   eingefügt) oder das Hauptfenster (derselbe Server oder erst abmelden).
3. Login oder Registrierung (das erste Konto mit dem Setup-Code aus dem
   Serverlog, weitere mit Einladungscode, wenn die Registrierung nicht offen
   ist) → Access- und Refresh-Token. Passwort-Anmeldungen sind zusätzlich
   pro Konto begrenzt (`LoginThrottle`): Nach 10 Fehlversuchen in 15 Minuten
   lehnt der Server weitere ab (`login_throttled`), außer aus Netzen, aus
   denen sich das Konto schon angemeldet hat. Die Zähler liegen im Speicher,
   die bekannten Netze überstehen einen Neustart
   (`secrets/login-networks.json`, nur Schlüssel-Hashes).
4. Refresh-Token lokal speichern; beim nächsten Start wird es gegen ein neues
   Token-Paar getauscht.

**Nachricht senden**

1. Client invokes `SendMessage` über SignalR.
2. Server validiert Rate-Limit, Kanal und Nachricht (standardmäßig max. 2000
   Zeichen, siehe „Konfigurierbare Grenzen“).
3. Nachricht wird in SQLite gespeichert; bis zu acht optionale Anhänge werden
   atomar mit der Nachricht verknüpft. Ein optionales `ReplyToMessageId`
   referenziert eine Nachricht aus demselben Raum bzw. derselben Unterhaltung.
4. Server broadcastet `ReceiveMessage` an alle verbundenen Clients.
5. Clients aktualisieren den sichtbaren Raum bzw. den Unread-Zähler. Die
   Raum- und Flüster-Liste des Servers zählt ungelesene Nachrichten höchstens
   bis 100 (`UnreadCounts.Cap`, angezeigt als „99+“). Die neueste Nachricht
   eines Flüstergesprächs und ihre Zeit schreibt der Server in derselben
   Schreibtransaktion wie die Nachricht oder die Löschung, gelesen aus der
   dann neuesten Nachricht.
6. Beim Anzeigen sendet der Client `MarkReadUpTo` mit der Sendezeit der
   neuesten angezeigten Nachricht (Wasserzeichen). Der Server speichert per
   bedingtem `UPDATE` nur vorwärts und nie über seine eigene Uhr hinaus und
   verteilt `ReadStateChanged` an alle Geräte des Nutzers; ein anderes Gerät
   behält Nachrichten, die neuer als das Wasserzeichen sind, als ungelesen.
   „Alle gelesen“ geht als ein `MarkReadMany` (bis 200 Gespräche); ein
   Eintrag ohne Zeit heißt „bis jetzt“.
   Für einen noch nie geöffneten Raum bzw. eine noch nie geöffnete
   Unterhaltung beginnt der Lesestand dort, wo der Zugang begann (Erstellung
   der Unterhaltung, Beitritt zum privaten Raum, Raum- bzw. Kontoerstellung) –
   nicht beim ersten Laden der Liste.

**Datei-Anhang**

1. Client lädt die Datei vor dem Senden per `POST /api/attachments` hoch
   (`multipart/form-data`, Feld `file`; standardmäßig max. 25 MB;
   konfigurierbar). Kontingent und angekündigte Größe prüft der Server, bevor
   er den Body liest; der Client sendet `Expect: 100-continue`. Der Server
   liest den Body als Stream und verschlüsselt die Datei dabei blockweise mit
   AES-256-GCM at-rest (Format `INFATT02`, siehe
   [SECURITY.md](SECURITY.md#data-at-rest)) in eine temporäre Datei; Größe
   und SHA-256-Hash der hochgeladenen Bytes (vor der At-rest-Verschlüsselung;
   bei E2EE-Anhängen also des Client-Ciphertexts) entstehen unterwegs. Danach
   prüft er das Kontingent mit der tatsächlichen Größe, lässt (falls
   konfiguriert) clamd die blockweise entschlüsselte temporäre Datei scannen
   und legt sie erst dann unter `<DataDirectory>/attachments/<uuid>.bin` mit
   Modus `0600` ab. Der Hash wird für die Integritätsprüfung in Server und
   Client gespeichert.
2. Der Upload liefert eine Attachment-ID; `SendMessage`/`SendWhisper` binden
   standardmäßig bis zu acht IDs an die neue Nachricht. Ein Upload kann nur einmal verwendet
   werden. Mehrere Dateien werden nacheinander hochgeladen und gemeinsam gesendet.
3. `GET /api/attachments/{id}` prüft die Raum- bzw. Unterhaltungszugehörigkeit
   und liefert die Datei als Download (`Content-Length` ist die gespeicherte
   Größe), blockweise entschlüsselt, während sie gesendet wird. Dabei prüft
   der Server den SHA-256 und sendet den letzten Block erst, wenn er stimmt;
   sonst bricht er die Verbindung ab. Der Schlüssel liegt unter
   `<DataDirectory>/secrets/attachments.key`.
4. Verwaiste Uploads und Dateien ohne DB-Referenz werden vom Retention-Sweep
   entfernt.

**Private Räume**

1. Die App des Besitzers zieht den Raumcode (`RoomInviteCrypto`, 120 Bit),
   wählt die Raum-ID und signiert mit der Konto-Identität Version 1 der
   Mitgliederliste (der Besitzer und die Einladung des Codes). Sie schickt
   `POST /api/channels/private` (`PrivateRoomCreateRequest`: ID, Name,
   Thema, Suchwert des Codes, Liste). Der Server prüft die Liste mit der
   Konto-Identität des Besitzers, speichert den SHA-256-Hash des Suchwerts
   und die Liste mit dem Raum und trägt den Owner als Mitglied ein. Den
   Code bekommt er nie; die App zeigt ihn einmal dem Besitzer.
2. Beitritt erfolgt über `POST /api/channels/private/join`
   (`JoinPrivateRoomRequest`: Suchwert und Nachweis, die Signatur der
   Einladung über das eigene Konto). Der Server findet den Raum über den
   Suchwert, prüft den Nachweis gegen die Einladungen der Liste und hebt ihn
   bei der Mitgliedschaft auf; danach ist der Raum in der gefilterten
   Raumliste sichtbar und Nachrichten werden nur an die User-Gruppen der
   Mitglieder verteilt. Die Apps der Mitglieder zählen den Neuen über den
   Nachweis mit, ohne dass jemand bestätigt.
3. Der Owner kann Kontakte direkt per `POST /api/channels/{id}/members/{userId}`
   hinzufügen; seine App signiert sie in die Liste, der Zielclient erhält
   `ChannelAccessChanged` und lädt seine Raumliste neu. Entfernt der Owner
   ein Mitglied, signiert seine App es in die Liste der Entfernten, und der
   Server vermerkt es in `channel_removals`: Mit dem alten oder einem neuen
   Code kommt es nicht zurück (`room_removed`), nur wenn der Owner es wieder
   hinzufügt.
4. Einen neuen Code zieht ebenfalls die App des Besitzers
   (`POST /api/channels/{id}/rotate-code`, `RotateRoomCodeRequest`): mit
   einer neueren Liste, die alle Mitglieder nennt und nur die neue
   Einladung trägt. Der Server tauscht den Suchwert und verwirft die
   Nachweise.
5. Verlauf, Voice-Beitritt und Typing prüfen die Mitgliedschaft serverseitig.

**Flüstern**

1. Client ruft `POST /api/whispers/{userId}` auf; der Server ordnet das Paar
   kanonisch und legt bei Bedarf eine Unterhaltung an.
2. Nachrichten werden per SignalR (`SendWhisper`) gesendet und nur an die
   User-Gruppen beider Teilnehmer verteilt.
3. Der Server prüft Teilnahme und Mute/Ban; die Historie ist nur für die
   beiden Teilnehmer abrufbar.
4. Neue Unterhaltungen werden per `WhisperStarted` an beide User-Gruppen
   gemeldet; jede Seite erhält eine eigene Sicht auf den anderen Nutzer.
5. Der Client verschlüsselt jede Flüsternachricht vor dem Senden (siehe
   „E2EE-Flüstern“); der Server speichert nur den Umschlag
   (`EncryptedContent`) als opaken Blob.

**E2EE-Flüstern**

1. Jeder Client erzeugt beim ersten Login lokal einen P-256-ECDH-Schlüssel,
   einen ECDSA-Signaturschlüssel und einen ML-KEM-768-Schlüssel und
   registriert nur die öffentlichen Schlüssel unter `POST /api/e2ee/devices`.
   Das Zertifikat der Konto-Identität deckt alle drei ab.
2. Beim Senden holt der Client die Geräteschlüssel aller Empfänger und der
   eigenen Geräte und verschlüsselt unter seinem Absenderschlüssel für diese
   Unterhaltung (AES-256-GCM, ein Schlüssel je Nachricht aus einer
   HMAC-Kette, ECDSA-Signatur des Geräts). Den Absenderschlüssel übergibt er
   jedem Gerät einmal, verpackt mit ECDH P-256 und ML-KEM-768 zusammen
   (`PUT /api/e2ee/sender-keys`); der Umschlag nennt nur Schlüssel-ID und
   Zähler. Empfänger holen ihren Anteil bei Bedarf
   (`POST /api/e2ee/sender-keys/query`). Anhänge werden zuvor mit je einem
   eigenen AES-256-GCM-Dateischlüssel verschlüsselt; die Dateischlüssel
   stehen in der Liste `Files` des verschlüsselten Inhalts. Details in
   [SECURITY.md](SECURITY.md).
3. Der Server speichert ausschließlich den Umschlag, den Datei-Ciphertext und
   Metadaten. Er nimmt in Flüstern und privaten Räumen nur Umschläge des
   einen Formats an, die ihren Autor nennen, und in öffentlichen Räumen
   keine. Flüstern liegen nur als Umschlag vor; die Gesprächsliste liefert
   die neueste Nachricht mit, und die App entschlüsselt die Vorschau selbst.
   Durchsucht werden nur öffentliche Räume.
4. Empfänger und eigene weitere Geräte prüfen die Signatur gegen den
   registrierten Signing-Key, entschlüsseln lokal und bilden die
   Sicherheitsnummer zur Prüfung außerhalb Infernos.
5. Private Räume verschlüsseln genauso, für alle Geräte der Mitglieder, die
   der Server führt und die signierte Mitgliederliste zu Mitgliedern macht
   (namentlich oder über einen Nachweis des Raumcodes, ohne die Entfernten).
   Nachrichten in öffentlichen Räumen sind nicht Ende-zu-Ende-verschlüsselt.

**Voice-Verschlüsselung**

Jedes Gespräch ist Ende-zu-Ende-verschlüsselt, ohne Schalter.

1. Nach `JoinVoice(channelId)` liefert `GetVoicePeers` die aktiven
   Voice-Teilnehmer samt öffentlichen Geräteschlüsseln.
2. Der Key-Leader (kleinste User-ID unter den Teilnehmern, für die der
   Server mindestens ein Gerät nennt) erzeugt pro Roster-Epoche einen
   Gruppenkey und verpackt ihn für jedes Gerät hybrid (`HybridKem`: ECDH P-256
   und ML-KEM-768, HKDF, AES-GCM). Die Hülle wird mit dem Leader-ECDSA-Key
   signiert und enthält Roster-Hash, Kanal, Epoche und Empfängergerät. Ein
   Mitglied ohne Gerät bekommt keinen Schlüssel. Im Voice eines privaten
   Raums zählen dabei nur die Mitglieder, die seine signierte
   Mitgliederliste gibt: Nur unter ihnen wird der Leader bestimmt, nur sie
   bekommen den Gruppenkey, und nur von ihnen wird er angenommen.
3. `SendVoiceKeys` leitet nur die opaken Hüllen an die Ziel-User-Gruppen weiter;
   `RequestVoiceKey` fordert bei verlorener Hülle eine erneute Zustellung an.
   Ändert sich der Roster, rotiert der Leader die Epoche.
4. Der Client verschlüsselt den Opus-Frame mit dem Gruppenkey (AES-256-GCM,
   Kanal/Epoche/Sender/Sequenz als AAD) und legt ihn in die äußere
   Relay-Verschlüsselung. Der Server sieht nur Chiffrat. Ohne Schlüssel
   sendet der Client nichts, und er spielt nur Frames, die sich mit dem
   Schlüssel des Gesprächs öffnen lassen.
5. Jeder Client meldet mit
   `UpdateVoiceState(selfMuted, selfDeafened, keyMissing)`, ob er den
   Schlüssel hat; die Präsenz trägt das als `VoiceKeyMissing`, und alle im
   Raum sehen, wem er fehlt.

**Passkeys**

1. Der angemeldete Client startet `POST /api/me/passkeys/register/begin` mit
   dem aktuellen Passwort (bei aktiver 2FA zusätzlich einem TOTP-Code). Der
   Server prüft beides unter dem Rate-Limit der Anmeldung, lehnt ein
   temporäres Passwort ab (`password_change_required`) und erzeugt
   Credential-Create-Options und eine kurzlebige Ceremony.
2. Der Client öffnet die Ceremony-Seite im Systembrowser. Die Seite nutzt die
   WebAuthn-API, sendet die Attestation an den Complete-Endpoint; der Server
   verifiziert sie mit FIDO2NetLib und speichert die Credential-ID/Public-Key.
3. Der Client pollt den Status mit einem separaten Poll-Secret.
4. Beim Login startet `POST /api/passkeys/login/begin` mit Benutzername eine
   Assertion-Ceremony. Nach der Verifikation zeigt die Seite einen
   sechsstelligen Einmalcode und der Status meldet `confirm`; die App, die die
   Anmeldung gestartet hat, tauscht Poll-Secret und Code per
   `POST /api/passkeys/login/{id}/claim` gegen die AuthResponse (höchstens fünf
   Versuche). So erhält niemand die Sitzung, der dem Opfer nur den Link zur
   Ceremony geschickt hat. Passwort/TOTP bleiben als Fallback.

**Moderation**

1. Moderation läuft über REST-Endpunkte (`/api/moderation`, `/api/admin/users`).
2. Die aktuelle Rolle wird bei der JWT-Validierung aus der Datenbank gelesen,
   nicht nur aus dem alten Token.
3. Mute setzt `MutedUntil`, entfernt eine aktive Voice-Session und blockiert
   Senden/Bearbeiten in Chat und Flüstern, JoinVoice und Bildschirmfreigabe.
   Kick/Ban sendet `ForceLogout` an die User-Gruppe; `HubConnectionRegistry`
   bricht die offenen Hub-Verbindungen des Ziels danach serverseitig ab. Ein
   Ban beendet außerdem alle Sitzungen des Ziels, sodass sie auch nach dem
   Aufheben nicht zurückkommen.
4. Rollenwechsel aktualisiert die Präsenz und die Rolle des Ziels; laufende
   Clients erhalten eine `ModerationNotice`.
5. Jede Aktion wird in `moderation_logs` persistiert (persistentes Audit statt
   nur flüchtiger Server-Logs).

**Datenbank-Backups**

`DatabaseBackupService` (Hosted Service und Singleton) schreibt im
konfigurierten Abstand mit `VACUUM INTO` einen konsistenten Snapshot nach
`backups/` (erst als versteckte Teildatei, dann umbenannt), setzt Modus `0600`
und löscht Snapshots über `RetainCount` hinaus. Der Zeitplan richtet sich nach
dem jüngsten vorhandenen Snapshot, der erste Lauf folgt frühestens fünf
Minuten nach dem Start. Admins lösen über `POST /api/admin/backups` einen
Snapshot sofort aus.

**Serverzustand**

Die Hintergrundaufgaben melden jeden Lauf an `ServerJobStatus`, einen
Singleton im Speicher: je Aufgabe (stabile IDs in `ServerJobIds`) letzter
Erfolg, letzter Fehler, Fehler in Folge und seit wann. Das sind
`DatabaseBackupService` (auch der Snapshot von Hand; das jüngste Backup im
Ordner zählt beim Start als letzter Erfolg), `RetentionService`,
`DisappearingMessageSweeper`, `AttachmentKeyRotationService` (auch die
Rotation von Hand; eine unvollständige gilt als Fehler),
`ServerCertificateRenewalService` (nur mit HTTPS), der ClamAV-Scanner (nur
eingerichtet oder verlangt), `DiskSpaceMonitor` (alle fünf Minuten: freier
Platz gegen `MinFreeDiskMegabytes`) und `VoiceRelayService` (ein Socket, der
ständig scheitert). Von einem Fehler bleibt nur seine Art
(`ServerJobFailures`, aus der Ausnahme bestimmt, z. B. `disk_full` aus
SQLite-Code 13 oder ENOSPC); der Text der Ausnahme bleibt im Log. Beginnt
eine Aufgabe zu scheitern oder klappt sie wieder, schreibt
`ServerStatusNotifier` das ins Log und sendet `ServerStatusChanged`. Die
Apps zeigen den Zustand in der Serververwaltung und, solange etwas scheitert,
einen roten Punkt an der Krone (`ServerHealthViewModel`).
`PresenceSweeper`, `HubAuthenticationSweeper` und `ScreenShareSweeper`
melden nichts: Sie verteilen nur Ereignisse, und was dort scheitert, betrifft
einen einzelnen Empfänger.

**Retention**

`RetentionService` läuft als Hosted Service. Bei konfigurierten
`ChatDays`/`WhisperDays` löscht er ältere Nachrichten und ebenso alte
Änderungen des Timers selbstlöschender Nachrichten (die eines Raums nach
`ChatDays`, die eines Flüsterns nach `WhisperDays`); abgelaufene Einladungen
und Refresh-Tokens werden unabhängig davon nach sieben Tagen Toleranz entfernt.
Der Standard `0` deaktiviert die Nachrichtenlöschung. Die Absenderschlüssel
gelöschter Nachrichten räumt `DisappearingMessageSweeper` ab (siehe unten).

**Selbstlöschende Nachrichten**

1. Ein Mitglied stellt den Timer eines Flüsterns (jeder der beiden) oder
   eines privaten Raums (nur der Besitzer) und signiert ihn mit seiner
   Konto-Identität (`DisappearingTimerCrypto`):
   `PUT /api/whispers/{id}/timer` bzw. `PUT /api/channels/{id}/timer` mit
   einem `DisappearingTimerDto`. Der Server prüft Wert, Absender, Zeitpunkt
   (später als der gespeicherte, höchstens `MaxClockSkew` voraus) und
   Signatur (`DisappearingTimers.Accept`), speichert ihn mit einem
   bedingten Update (gleichzeitige Änderungen: die spätere gewinnt, die
   andere bekommt `409 timer_outdated`) und in derselben Transaktion die
   Änderung in `disappearing_timer_changes`, antwortet `204` und meldet
   `DisappearingTimerChanged` (`DisappearingTimerChangedDto`) an alle
   Geräte aller Mitglieder. Raum- und Flüsterliste tragen den Timer
   (`ChannelDto.Timer`, `WhisperConversationDto.Timer`).
2. Den Verlauf der Änderungen liefern `GET /api/whispers/{id}/timer/changes`
   und `GET /api/channels/{id}/timer/changes`: die neuesten
   `InfernoDisappearing.TimerHistoryLimit` (200), älteste zuerst, als
   `DisappearingTimerChangeDto` (der signierte Timer und der Anzeigename
   dessen, der ihn gestellt hat), nur an die, die die Nachrichten des
   Gesprächs lesen dürfen. In der App wird jede Änderung eine Zeile im
   Verlauf: Lädt der Verlauf (beim Öffnen, nach dem Wiederverbinden), holt
   `ShellViewModel` die Änderungen einmal, und
   `E2eeService.CheckTimerChangesAsync` prüft ihre Signaturen mit einem
   Nachschlagen der Schlüssel je Mitglied und merkt sich, was stimmte; live
   kommen sie mit `DisappearingTimerChanged` dazu. `ShellViewModel.Messages`
   bleibt die Liste der Nachrichten. Die Views zeigen `HistoryItems`
   (`HistoryTimeline`): die Nachrichten und dazwischen die Zeilen
   (`TimerChangeViewModel`), jede nach der neuesten Nachricht, die zu ihrer
   Zeit oder früher gesendet wurde; vor der ersten geladenen erst, wenn der
   Anfang des Verlaufs erreicht ist, nach der letzten nur, solange keine
   neueren ungeladen sind. Die Liste folgt `Messages` Stück für Stück
   (Einfügen, Entfernen), nicht durch Neuaufbau. Eine Zeile ist keine
   Nachricht: Sie zählt nicht als ungelesen, erscheint nicht in Suche,
   Vorschau und Benachrichtigungen, lässt sich nicht beantworten und
   verschwindet nicht mit dem Timer.
3. Beim Senden (Hub und HTTP) setzt der Server `ExpiresAt` = Sendezeit +
   Timer des Gesprächs und merkt sich den Absenderschlüssel, den der
   Umschlag nennt (`SenderKeyId`, ebenso bei verschlüsselten Reaktionen;
   eine Bearbeitung übernimmt den Schlüssel ihres Umschlags, nicht eine
   neue Ablaufzeit). Den Absenderschlüssel eines solchen Gesprächs
   hinterlegt die App als flüchtig (`PutSenderKeyRequest.Ephemeral`, zurück
   in `SenderKeyShareResult.Ephemeral`); in den Tresor kommt er nicht.
4. Abgelaufene Nachrichten liefert der Server nicht mehr aus (Verlauf,
   Vorschau, Anhänge, Ungelesen-Zähler). `DisappearingMessageSweeper`
   (Hosted Service, `TimeProvider`) löscht sie alle 30 Sekunden und beim
   Start in Batches samt Anhängen (Zeilen und Dateien), Reaktionen und der
   Zusammenfassung des Flüsterns. Alle 10 Minuten und beim Start entfernt er
   Anteile und Tresoreinträge der Unterhaltungen und Konten, die es nicht
   mehr gibt, und der Schlüssel, die keine gespeicherte Nachricht oder
   Reaktion mehr nennt und unter denen kein Gerät mehr schreibt
   (`SenderKeyService.CleanupAsync`, `VaultService.CleanupAsync`). Die
   Prüfung läuft je Schlüssel, Unterhaltung und Konto über Indizes, die
   Löschungen sind kurz.

**Bildschirmfreigabe**

1. Der Client wählt Quelle (ein Fenster unter X11 oder Windows oder den ganzen
   Bildschirm), 5/10/15 fps und maximale Breite; auf dem Desktop erzeugt FFmpeg
   lokal einen kontinuierlichen MJPEG-Stream, auf Android `MediaProjection`,
   auf iOS ReplayKit.
2. Teilen und Zusehen setzt das Voice des Raums voraus. Jeder Frame wird mit
   `ScreenFrameCrypto` unter einem Schlüssel aus der Epoche des Gesprächs
   versiegelt und per `POST /api/screenshare/{channelId}/frame` in den
   Arbeitsspeicher des Servers geladen; der Server prüft Raumzugriff,
   Voice-Mitgliedschaft und die Form des versiegelten Frames und hält nur den
   neuesten.
3. Zuschauer im Voice fragen `GET /api/screenshare/{channelId}/frame` etwa
   alle 80 ms ab, öffnen den Frame mit dem Schlüssel des Gesprächs (nur einen
   neueren als den zuletzt gezeigten) und zeigen ihn im Viewer an; einen
   unveränderten Frame beantwortet
   der Server per ETag mit `304`. `ScreenShareStarted`/`ScreenShareStopped` signalisieren
   Zustandsänderungen.
4. Nach 12 Sekunden ohne Frame verfällt die Freigabe. Es gibt keine Persistenz
   und keine Aufzeichnung.

**Voice**

1. Client ruft `JoinVoice(channelId)` auf, aber nur mit bestätigtem
   Schlüssel (Schlüsselspeicher lesbar, Gerät von der Konto-Identität
   zertifiziert); sonst sagt er, wie das Gerät bestätigt wird.
2. Server erstellt eine Voice-Session mit zufälligem 256-Bit-Key und
   128-Bit-Token und broadcastet den Präsenz-Zustand mit
   `VoiceKeyMissing`: Beim Beitritt hat noch niemand den Schlüssel.
3. Der Client ruft `GetVoicePeers` ab und nimmt am Gruppenkey-Austausch
   teil; der Key-Leader verteilt die Epochen-Hüllen über `SendVoiceKeys`,
   fehlende Hüllen werden per `RequestVoiceKey` erneut angefordert. Ob der
   Client den Schlüssel hat, meldet er mit `UpdateVoiceState(…, keyMissing)`:
   einen erhaltenen sofort, eine Lücke erst nach zwei Sekunden.
4. Client sendet verschlüsselte UDP-Hello-Pakete, danach 20-ms-Opus-Frames,
   jeder zuerst mit dem Gruppenkey des Gesprächs verschlüsselt.
5. Server authentifiziert/entschlüsselt die äußere Uplink-Schicht, prüft Replay
   und Sequenz und verschlüsselt sie für jeden Empfänger mit dessen
   Sitzungsschlüssel neu (Sender-ID + Sequenz + Payload).
6. Empfänger entschlüsselt die Relay-Schicht, dann die innere E2EE-Schicht,
   puffert Pakete kurz, dekodiert und mischt sie auf das Ausgabegerät. Die
   UDP-Schleifen laufen im Threadpool, nicht auf dem UI-Thread. Der
   Jitter-Buffer startet bei drei Frames, überspringt Sequenznummern, die laut
   Kontrollzähler des Relays Keep-Alives waren, verdeckt echte Lücken (FEC aus
   dem nächsten Frame bzw. Opus-PLC, bis vier Frames; längere Lücken springen
   vor) und baut aufgestaute Latenz ab (ein Frame pro Sekunde über fünf Frames
   Tiefe, sofort über zwölf). Decoder werden nur auf dem Audio-Thread
   freigegeben.
7. Bei einem SignalR-/Netzwerkabbruch oder einer verlorenen Voice-Session
   behält der Client den Voice-Intent, stoppt die lokale Wiedergabe und versucht
   mit Backoff (max. fünf Versuche) ein neues Ticket, einen neuen UDP-Socket und
   einen neuen E2EE-Key-Austausch. Der Status ist in der Voice-Karte sichtbar.

## Server

### API

- SignalR-Hub: `/hubs/chat` – Methoden in `RealtimeNames.HubMethods` (u. a.
  `SendMessage`, `SendWhisper`, `ToggleReaction`, `JoinVoice`,
  `GetVoicePeers`, `SendVoiceKeys`, `RequestVoiceKey`, `MarkReadUpTo`,
  `MarkReadMany`), Ereignisse in `RealtimeNames.ClientEvents`
- `POST /api/auth/register|login|refresh|logout`
- `GET /api/server/info`, `GET /healthz` (Liveness), `GET /readyz` (DB-Readiness)
- `GET /api/channels`, `GET /api/channels/{id}/messages`
  (`?before=<Sendezeit>&beforeId=<ID>&limit=n`; ebenso
  `GET /api/whispers/{id}/messages`: blättert ab der ältesten geladenen
  Nachricht, `beforeId` trennt Nachrichten aus demselben Tick;
  `?after=<Sendezeit>&afterId=<ID>` liefert die Seite danach, älteste zuerst)
- `POST /api/channels/{id}/messages`, `POST /api/whispers/{id}/messages`
  (Senden per HTTP, z. B. für Schnellantworten aus Benachrichtigungen)
- `GET /api/contacts`, `PUT|DELETE /api/contacts/{id}`
- `GET /api/channels/{id}/messages/search?q=…` (nur öffentliche Räume)
- `POST /api/attachments`, `GET /api/attachments/{id}`,
  `DELETE /api/attachments/{id}` (eigener, noch nicht versendeter Upload)
- `GET /api/e2ee/devices`, `POST /api/e2ee/devices` (registriert das Gerät
  bei jedem Start und bindet die anfragende Sitzung daran)
- `GET /api/account/devices` (Geräte und Anmeldungen in einer Liste: je
  Gerät mit Bestätigungsstand und aktiver Sitzung, dazu Sitzungen ohne
  Gerät), `POST /api/account/devices/remove` (ein Gerät samt seiner
  Sitzungen oder eine Sitzung entfernen und abmelden; nicht das eigene,
  `device_is_current`)
- `GET /api/account/notices` (unerledigte Sicherheitshinweise, neueste
  zuerst, höchstens 50), `DELETE /api/account/notices/{id}` (für das ganze
  Konto erledigt; Ereignis `SecurityNoticeHandled`)
- `GET /api/e2ee/users/{id}` (öffentliche Geräteschlüssel)
- `GET /api/e2ee/channels/{id}` (Geräteschlüssel aller Mitglieder, nur private Räume)
- `PUT /api/e2ee/identity` (Konto-Identität ersetzen, mit Passwort und dem
  Zertifikat der neuen Identität für das anfragende Gerät; die erste bringt
  das erste Gerät bei seiner Anmeldung mit),
  `PUT /api/e2ee/devices/{id}/certificate` (Gerät mit der Identität bestätigen),
  `PUT /api/e2ee/vault/entries`, `POST /api/e2ee/vault/entries/query`
  (Absenderschlüssel im Tresor des Kontos), `GET`/`PUT /api/e2ee/vault/keys`,
  `GET /api/e2ee/vault/keys/current` (Tresorschlüssel, für jedes Gerät
  versiegelt und von der Identität signiert), `GET`/`PUT
  /api/e2ee/vault/records/{kind}` (ein verschlüsselter Eintrag je Art und
  Konto: `trust`, die Verifizierungen, und `recovery`, welcher
  Wiederherstellungsschlüssel gilt; `GET` mit `204` ohne Eintrag, `PUT`
  nur von einem bestätigten Gerät, unter dem aktuellen Tresorschlüssel und
  mit der zuletzt gelesenen Revision, sonst `409 vault_record_outdated`
  oder `409 vault_key_outdated`; `recovery` nur mit dem Umschlag
  `RecoveryEnvelope`, den der Server im selben Schritt speichert; eine
  neue Version unter `PUT /api/e2ee/vault/keys` bringt die nächste
  Revision von `recovery` mit; Ereignis `VaultRecordChanged`), `GET
  /api/e2ee/vault/recovery` (Schlüsselbund unter dem
  Wiederherstellungsschlüssel), `POST /api/account/password-check`,
  `POST`/`GET /api/e2ee/identity/transfers` (verschlüsselte Übergabe der
  Identität an ein neues eigenes Gerät),
  `POST`/`GET /api/e2ee/pairing` (Schritte des Abgleichs zweier eigener
  Geräte vor dieser Übergabe; der Server leitet nur weiter)
- `PUT /api/e2ee/sender-keys` (Anteile eines Absenderschlüssels hinterlegen,
  je Empfängergerät einer; nur Teilnehmer, nur für Geräte von Teilnehmern;
  `Ephemeral` für den Schlüssel eines selbstlöschenden Gesprächs),
  `POST /api/e2ee/sender-keys/query` (die Anteile für die eigenen Geräte zu
  den genannten Schlüsseln)
- `PUT /api/whispers/{id}/timer`, `PUT /api/channels/{id}/timer` (Timer für
  selbstlöschende Nachrichten, vom Mitglied signiert; im privaten Raum nur
  der Besitzer, öffentliche Räume haben keinen; `204`, Ereignis
  `DisappearingTimerChanged`), `GET /api/whispers/{id}/timer/changes`,
  `GET /api/channels/{id}/timer/changes` (seine neuesten 200 Änderungen,
  älteste zuerst, `DisappearingTimerChangeDto`; wie die Nachrichten nur
  für Teilnehmer und Mitglieder, sonst `404 whisper_not_found`, `403
  forbidden` oder `404 channel_not_found`; ein öffentlicher Raum hat keine)
- `POST /api/channels/private` (privaten Raum mit der ersten signierten
  Liste anlegen), `POST /api/channels/private/join` (mit Suchwert und
  Nachweis des Codes beitreten), `POST /api/channels/{id}/rotate-code`
  (neuer Code mit neuerer Liste, nur der Besitzer; `204`)
- `GET`/`PUT /api/e2ee/channels/{id}/member-list` (vom Besitzer signierte
  Mitgliederliste eines privaten Raums mit den Nachweisen der Mitglieder,
  `RoomMembershipDto`; `204` ohne Liste; `PUT` nur für den Besitzer mit
  gültiger Signatur, höherer Version und denselben Einladungen)
- `POST /api/me/passkeys/register/begin`, `GET /api/me/passkeys`
- `POST /api/passkeys/login/begin`, `POST /api/passkeys/login/{id}/claim`,
  `GET /passkeys/ceremony/{id}`
- `POST /api/screenshare/{channelId}/start`, `POST /frame`, `GET /frame`, `GET /`
- `DELETE /api/screenshare/{channelId}`
- **Eine Protokollversion, keine Aushandlung:** Jede Anfrage an `/api` und
  an den Hub trägt den Header `Inferno-Protocol` mit
  `InfernoInfo.ProtocolVersion`. Fehlt er oder weicht er ab, antwortet der
  Server mit `400` und dem Code `protocol_mismatch` (samt `serverProtocol`
  und `serverVersion`; `ProtocolGate`). Offen ist nur `/api/server/info`:
  Dort liest die App vor dem Anmelden die Protokollversion des Servers und
  sagt bei Abweichung, welche Seite aktualisiert werden muss. Es gibt keine
  optionalen Protokollfunktionen und keine Ausweichwege für ältere
  Gegenstellen.
- Der Client legt der offenen Hub-Verbindung über
  `RenewAuthentication(accessToken)` jedes neue Access-Token vor; der Server
  trennt Verbindungen, deren Token ohne Erneuerung abgelaufen ist
  (`HubAuthenticationSweeper`)
- `GET/PATCH /api/me`, `POST /api/me/password`, `POST /api/me/sessions/revoke`,
  `POST /api/me/2fa/setup|enable|disable`
- Moderation: `/api/moderation/users/{id}/kick|ban|mute`
- Admin: `/api/admin/channels`, `/api/admin/invites`, `/api/admin/users`,
  `/api/admin/stats`, `/api/admin/moderation-log`,
  `POST /api/admin/attachments/rotate-key`, `GET/POST /api/admin/backups`
  (Datenbank-Snapshots), `GET /api/admin/status` (Serverzustand,
  `ServerStatusDto`: je Hintergrundaufgabe Zustand, letzter Erfolg, letzter
  Fehler mit Grund und seit wann, dazu Version, Laufzeit, freier Platz im
  Datenverzeichnis und das letzte Backup)

Alle DTOs liegen in `Inferno.Shared.Contracts`.

### Datenmodell (SQLite, EF Core)

| Tabelle | Inhalt |
| --- | --- |
| `users` | Konto, Argon2id-Hash, Rolle, Akzentfarbe, Status, Mute/Ban, Zeitstempel |
| `refresh_tokens` | SHA-256-Hash, Ablauf, Rotation/Revocation, Sitzung (`SessionId`) |
| `user_sessions` | eine Anmeldung (die `sid` der Access-Tokens): Programmname aus dem User-Agent, gebundenes Gerät, letzte Aktivität, Ende mit Grund |
| `security_notices` | Sicherheitshinweise bis zur Erledigung: Art, Name, Bezug, auslösende Sitzung |
| `channels` | Räume (Position, Thema, Default-/Privat-Flag, Owner, Hash des Code-Suchwerts, signierte Mitgliederliste und Timer privater Räume) |
| `channel_members` | Mitgliedschaften für private Räume, mit Einladung und Nachweis, wer mit dem Code beigetreten ist |
| `messages` | Raum-Nachrichten inkl. idempotenter Client-Nonce, optionalem Antwortbezug, Ablaufzeit (`ExpiresAt`) und dem Absenderschlüssel des Umschlags (`SenderKeyId`) |
| `invites` | gehashte Einladungscodes, Ablauf, Maximalnutzungen |
| `direct_conversations` | kanonisches Paar, neueste Nachricht und ihre Zeit, Timer (signiert) |
| `direct_messages` | Flüsternachrichten als Umschlag inkl. Client-Nonce, optionalem Antwortbezug, Ablaufzeit (`ExpiresAt`) und Absenderschlüssel (`SenderKeyId`) |
| `disappearing_timer_changes` | jede Änderung des Timers selbstlöschender Nachrichten: Flüstern oder privater Raum (je ein Fremdschlüssel, genau einer gesetzt, geht mit dem Gespräch), Wert, wer, wann, Signatur |
| `message_reactions` | Reaktionen pro Nachricht, Nutzer und Raum-/Whisper-Kontext: das Emoji in öffentlichen Räumen, ein Umschlag (`EncryptedContent`, mit `SenderKeyId`) in Flüstern und privaten Räumen |
| `read_states` | letzter Lesestand pro Nutzer, Raum/Flüsterung und Geräte-Sync |
| `contacts` | persönliche Kontakte/Bookmarks pro Owner |
| `attachments` | Datei-Metadaten, SHA-256 der hochgeladenen Bytes, Uploader, Nachricht-/Whisper-Verknüpfung |
| `device_keys` | öffentliche ECDH-/ECDSA-Geräteschlüssel, ML-KEM-768-Schlüssel mit Signatur des Geräts, Name, letzter Kontakt, Revocation |
| `sender_key_shares` | Absenderschlüssel, je Empfängergerät verpackt, mit `Ephemeral` für selbstlöschende Gespräche; der Server kann sie nicht öffnen |
| `vault_entries` | Absenderschlüssel im Tresor eines Kontos, unter dessen Tresorschlüssel versiegelt (nie flüchtige) |
| `vault_records` | ein Eintrag je Konto und Art im Tresor (`trust`: die Verifizierungen; `recovery`: welcher Wiederherstellungsschlüssel gilt), unter einem Tresorschlüssel versiegelt, mit Revision, Version des Tresorschlüssels und Zeit der letzten Änderung |
| `passkeys` | WebAuthn-Credential-ID, Public Key, SignCount, Nickname, letzte Nutzung |
| `messages.EncryptedContent` | Umschlag in privaten Räumen (dort Pflicht, in öffentlichen nie) |
| `recovery_codes` | 2FA-Recovery-Codes als HMAC mit Serverschlüssel |
| `channel_removals` | vom Owner entfernte Mitglieder privater Räume (Rückkehr nur über den Owner) |
| `moderation_logs` | persistente Moderationsaktionen mit Actor/Ziel/Grund |

`DateTimeOffset` wird als UTC-Ticks gespeichert, damit SQLite-Indizes und
Sortierungen korrekt funktionieren. Ein Verbindungs-Interceptor aktiviert
WAL, `busy_timeout` und Foreign Keys auf jeder Verbindung.

### Präsenz & Signale

Der Hub `ChatHub` pflegt Verbindungs- und Präsenzzustand in Singletons:

- `PresenceService` – Online-Nutzer, Verbindungszahl, Voice-Zustand (samt
  `VoiceKeyMissing`), Mute;
  nach einem Verbindungsabriss bleibt ein Mitglied für
  `Resources:PresenceGraceSeconds` gelistet (ein beendetes Schließen wirkt
  sofort)
- `VoiceSessionManager` – aktive Voice-Sessions und Relay-Schlüssel
- `RealtimeRateLimiter` – Budgets für Nachrichten (pro Konto, gemeinsam mit den
  HTTP-Endpunkten zum Senden) sowie Typing und Voice-Control (pro Verbindung)
- `VoiceRelayService` – UDP-Socket (für `::` IPv4 und IPv6) und Empfangsschleife;
  die Arbeit pro Datagramm macht `VoiceRelayEngine` (authentifizieren, Pfad
  prüfen, Steuerpakete beantworten, Audio verteilen) ohne Allokation pro
  Paket, `VoicePathValidator` entscheidet über die Zieladresse,
  `VoiceRelayStats` zählt (Administratoren sehen die Zähler in der
  Serververwaltung, `ServerStatsDto.VoiceRelay`)
- `PresenceSweeper` – meldet Mitglieder offline, deren Karenzzeit nach einem
  Verbindungsabriss abgelaufen ist
- `DisappearingMessageSweeper` – löscht abgelaufene Nachrichten samt Anhängen
  und Reaktionen (alle 30 s) und Absenderschlüssel, die nichts mehr nennt
  (alle 10 min)
- `NonBlockingHubLifetimeManager` – ersetzt SignalRs Standardverwaltung:
  Sendungen an Clients werden gestartet, aber nicht abgewartet, damit ein
  Client, der nicht liest, keinen Aufruf anderer aufhält
- `InfernoMetrics` – der Meter `Inferno.Server` (Online-Mitglieder,
  Voice-Sitzungen, Relay-Zähler) für `dotnet-counters` und OpenTelemetry
- `SearchGate` – begrenzt gleichzeitige Suchen
- `DeviceKeyLedger` (Client) – merkt sich die akzeptierten Geräteschlüssel pro
  Konto; ein neues Gerät sperrt Flüstern, private Räume und Voice-Schlüssel,
  bis der Nutzer es bestätigt. Dazu die Verifizierungen (auch
  zurückgenommene, mit Zeit), die `E2eeService.TrustSync.cs` mit dem
  Eintrag `trust` im Tresor abgleicht (`VerificationDocument`: je Kontakt
  gewinnt der neuere Eintrag)
- `VoiceE2eeManager` (Client) – Roster, Leader, Epochen-Keys, Key-Requests
  und der Verschlüsselungsstatus der Voice-Karte (Wartefrist `KeyWaitGrace`);
  im Voice privater Räume fragt er über `E2eeService.GetRoomMembersAsync`
  nach, wen die signierte Mitgliederliste zum Mitglied macht, und lässt nur
  sie den Schlüssel halten

SignalR-Events: `ReceiveMessage`, `MessageEdited`, `MessageDeleted`,
`DisappearingTimerChanged`, `PresenceSnapshot`, `PresenceChanged`,
`PresenceRemoved`, `Typing`, `ChannelCreated/Updated/Deleted`, `ChannelAccessChanged`,
`ScreenShareStarted/Stopped`, `ReceiveWhisper`, `WhisperEdited`, `WhisperDeleted`,
`WhisperStarted`, `WhisperTyping`, `ReactionUpdated`, `EncryptedReactionUpdated`,
`ReadStateChanged`, `ModerationNotice`, `SecurityNotice`, `SecurityNoticeHandled`, `VoiceKeyReceived`,
`VoiceKeyRequested`, `VoiceSessionReplaced`, `ForceLogout`,
`ServerStatusChanged`, `VaultRecordChanged`. Die vollständige Liste steht in
`RealtimeNames.ClientEvents`; `VoiceStateChanged` ist dort definiert, wird
aber nicht gesendet.

`ServerStatusChanged` (`ServerJobStatusDto`) geht nur an die
Administratoren, die gerade online sind, und nur, wenn eine
Hintergrundaufgabe zu scheitern beginnt oder wieder klappt, nicht bei jedem
weiteren Fehler. Wer Administrator ist, bestimmt der Server beim Senden aus
der Präsenz und erreicht sie über ihre Benutzergruppen: Eine Gruppe, der
eine Verbindung beim Verbinden beitritt, bliebe nach einem Rollenwechsel
ohne neue Verbindung falsch. Die App lädt daraufhin `GET /api/admin/status`,
ebenso nach jedem Wiederverbinden.

`VoiceSessionReplaced` geht an die Verbindung, deren Voice-Sitzung ein
Beitritt desselben Kontos auf einem anderen Gerät ersetzt hat – vor dem
Präsenz-Update, damit das alte Gerät die Sitzung abgibt, statt sie sich per
Reconnect zurückzuholen.

`SecurityNotice` geht an alle Verbindungen des betroffenen Kontos, wenn sich
dort etwas Sicherheitsrelevantes ändert (Anmeldung, Passkey, Gerät, 2FA);
`SecurityNotifier` speichert ihn (außer den Signalen zwischen Geräten) und
sendet ihn best effort nach der erfolgreichen Änderung. Die Apps holen die
unerledigten bei jedem (Wieder-)Verbinden und zeigen sie als Karten, bis
ein Gerät sie erledigt; `SecurityNoticeHandled` nimmt sie dann auch auf den
übrigen Geräten weg.

`VaultRecordChanged` (`VaultRecordChangedDto`: Art und Revision) geht nach
jedem gespeicherten `PUT /api/e2ee/vault/records/{kind}` an alle
Verbindungen des Kontos, best effort. Die übrigen Geräte lesen den Eintrag
daraufhin sofort, wenn sie die Revision noch nicht kennen; wer das
Ereignis verpasst, liest ihn beim nächsten Start oder Wiederverbinden.

`ChatHub.Ping` liefert einen Server-Zeitstempel für die RTT-Messung im Client.
Der Voice-Mixer hält pro Sprecher eine individuelle Lautstärke und liefert
Level-/Diagnosedaten für die UI.

## Voice-Protokoll

Die Relay-Schicht verschlüsselt nicht (der Ton ist Ende-zu-Ende
verschlüsselt), sie beweist nur die Herkunft: HMAC-SHA-256, auf 8 Byte
gekürzt, unter einem Schlüssel je Richtung (HKDF aus dem 32-Byte-Schlüssel
der Voice-Session). Zahlen sind Big Endian.

Client → Relay (11 Byte Kopf):

| Feld | Größe |
| --- | --- |
| Version (2, obere 4 Bit) und Typ (Hello=1, Audio=2, KeepAlive=3, Goodbye=4) | 1 |
| Session-Nummer (aus dem Ticket, zufällig) | 4 |
| Sequenz (48 Bit) | 6 |
| Nutzlast | n |
| MAC | 8 |

Relay → Client (10 Byte Kopf):

| Feld | Größe |
| --- | --- |
| Version (2) und Typ (Audio=2, Pong=5) | 1 |
| Keep-Alives des Sprechers mod 256 (Audio) | 1 |
| Nummer des Sprechers im Raum (`VoicePeerDto.Index`; 0 beim Pong) | 2 |
| Sequenz des Sprechers (Audio) bzw. des Relays (Pong), 48 Bit | 6 |
| Nutzlast | n |
| MAC | 8 |

- Die MAC-Schlüssel der beiden Richtungen sind verschieden: Ein Paket des
  Relays, an das Relay zurückgeschickt, besteht die Prüfung nicht.
- Nutzlast von Audio in beiden Richtungen: der Ende-zu-Ende-Frame
  unverändert. Innenformat: Epochen-Kennung (2 Byte, aus SHA-256 der
  Epoche) + AES-GCM-Ciphertext + Tag (16). Der Schlüssel ist je Sender und
  Epoche abgeleitet (HKDF), die Nonce ist die Sequenz des Senders und reist
  nicht mit; AAD bindet Kanal, Epoche, Sender und Sequenz.
- Gemessener Overhead je Frame: 37 Byte hin (11 + 8 Relay, 2 + 16 innen),
  36 Byte zurück (10 + 8 + 18), statt 105 und 129 Byte im früheren Format.
- Key-Hülle: Kanal, Epoche, Erstellzeit, Roster-Hash, Sender-User/-Device,
  Empfänger-Device, bei einer Antwort die Nonce der Schlüsselanfrage, eine
  `HybridKem`-Box (ephemerer ECDH-Schlüssel 91 Byte, ML-KEM-768-Chiffrat
  1088 Byte, gewrappter Key 32 Byte + Tag 16 Byte) und die ECDSA-Signatur.
- Replay-Schutz: 64-Paket-Fenster pro Session.
- Ratelimit: 100 Pakete/s pro Session.
- Max. Datagramm: 1200 Byte; der Relay nimmt Nutzdaten bis 1181 Byte an,
  ein Ende-zu-Ende-Frame trägt also höchstens 1163 Byte Opus (bei
  32 kbit/s sind es um 80 Byte je Frame).
- Heartbeat: Client-Keepalive alle 4 s; Server antwortet mit einem
  authentifizierten Pong; nach 15 s ohne Pong startet der Client den Reconnect.
- Steuer-Nutzlast (Hello/KeepAlive vom Client): Kennbyte `0x01` + 8 Byte
  Challenge-Antwort (null = keine); Pong vom Relay: Zustands-Byte (Bit 0:
  Challenge folgt, Bit 1: Pfad bestätigt) + 8 Byte Challenge. Ein Steuerpaket
  ohne diese Nutzlast beantwortet das Relay nicht. Details:
  [VOICE.md](VOICE.md).
- Das Relay sendet Audio nur an die Adresse, die die Challenge beantwortet hat
  (`VoicePathValidator`).

Der Server verteilt für jeden Empfänger neu verschlüsselte Pakete. Dadurch
benötigt jeder Client nur seinen eigenen Schlüssel; ein ausgetretener Client
kann zukünftige Pakete nicht entschlüsseln. Die Relay-Schicht kann der Server
technisch entschlüsseln; darunter liegt immer eine zweite, nur den
Teilnehmergeräten bekannte AES-GCM-Schicht. Der Server sieht deshalb nur
Chiffrat und Metadaten.

## Deployment-Topologie

```text
Client ── HTTPS (443/5443) ── Reverse Proxy / Kestrel
   │
   └──── UDP (5444) ──────── Voice-Relay (direkt erreichbar)
```

Ein Reverse Proxy kann TLS terminieren; der Voice-Port muss separat als UDP
erreichbar sein. Der Server läuft derzeit Single-Node; SQLite und In-Memory-Präsenz sind nicht
für horizontale Skalierung ausgelegt. Multi-Node ist vorerst zurückgestellt und
bleibt ein späterer Architekturpfad. Eine Datenverzeichnis-Sperre verhindert
versehentliche Parallelstarts. Der Interimszustand und die Wiederaufnahme-
voraussetzungen stehen in [ADR-001](ADR-001-multi-node-deferred.md).

## Tests

### Unit-Tests (`tests/Inferno.Tests`)

Sie decken insbesondere die sicherheitskritischen Teile ab:

- AES-GCM-Roundtrip, Tamper-Erkennung, Replay-Fenster
- Argon2id-Hashing und Policy-Validierung
- JWT-Signatur/Claims
- Voice-Session-Lifecycle und Kanal-Limits
- Relay-Kern ohne Netzwerk (`VoiceRelayEngine`): Verteilung nur an bestätigte
  Adressen, Challenge und Antwort, verworfene Datagramme und – als
  Regressionsschutz – null Byte Allokation pro weitergeleitetem Frame
- Voice-E2EE-Key-Wrapping, Signatur-/AAD-Bindung, Roster-Rotation,
  Manager-Key-Austausch, Mitglieder ohne Gerät und die Wartefrist der
  Statusanzeige
- Einladungscode-Format, Text-Normalisierung
- Serververtrauen: Rückfrage bei unbekanntem Schlüssel, Warnung bei
  geändertem, Einladungszeile (`InviteLink`) samt QR-Größe, kein `http://`
- Klemmen der konfigurierbaren Grenzen (`InfernoLimits.Normalize`,
  `InfernoOptions.Normalize`) und Log-Level-Parsing
- Extraktion des Fehlercodes aus SignalR-Hub-Fehlern (`HubError`)
- Binden der mitgelieferten Beispielkonfiguration (`deploy/appsettings.Production.json`)
- `VoiceService` ohne Soundkarte und ohne Netz: Geräte aus einem
  Audio-Backend im Speicher (`FakeAudioEngine` hinter der Engine-Naht von
  `AudioDeviceService`), Datagramme über die Relay-Engine des Servers im
  Speicher (`MemoryVoiceRelay` hinter `VoiceService.OpenSocket`): Start,
  Pfadvalidierung, Ende mit Goodbye, Stumm und Taub, Push-to-Talk und
  Voice-Aktivierung, zwei Teilnehmer hören sich, ein ausgefallenes
  Mikrofon wird wieder geöffnet und gemeldet, ein Verbindungsabbruch wird
  einmal gemeldet und ein Neubeitritt beginnt frisch und bleibt stumm,
  Fehler beim Start in Worten
- Serverzustand: Übergänge und Meldungen von `ServerJobStatus`, die Art
  eines Fehlers aus der Ausnahme, Backup, Aufräumen, Virenscanner und
  Speicherplatz melden, Texte der App (`ServerHealthViewModel`)
- Änderungen des Timers im Verlauf (`HistoryTimeline`): wo eine Zeile
  zwischen den Nachrichten steht (gleiche Zeit, vor der ersten geladenen
  erst am Anfang des Verlaufs, nach der letzten nur ohne ungeladene neuere,
  an der Tagesgrenze vor dem Trenner des nächsten Tags und mit ihrem Tag
  unter den Nachrichten eines anderen), dass die Liste beim Anhängen,
  Voranstellen einer älteren Seite und Entfernen nur einfügt und entfernt,
  und was die Zeile sagt (eigene, fremde, aus, ohne gültige Signatur)

### Tests der mobilen Shell (`tests/Inferno.Client.Mobile.Tests`)

Sie bauen `ShellViewModel` mit dem nur mobil kompilierten Teil
(`MobileShellViewModel.cs`) aus dem Container der mobilen App, über
`tests/Inferno.Client.Mobile.BuildCheck`, angemeldet an einem Stub-Server,
und laufen auf dem UI-Thread von Avalonia Headless: Zurück schließt die
oberste Ebene zuerst und überlässt den Rest der Plattform, nur eine
Schublade auf einmal, Profil mit gespeichertem Status und den Grenzen des
Servers, Push-to-Talk aus und in die Einstellungen, ein Raum wird vor dem
Öffnen nachgeladen, Ungelesen als Badge („99+“) und gelesen, was zu sehen
ist, Abmelden und abgelaufene Sitzung melden genau einmal ab. Mit der View
in einem Testfenster: eine Änderung des Timers erscheint als Zeile
zwischen den Nachrichten, ohne gültige Signatur mit dem Hinweis in Worten.

### Integrationstests (`tests/Inferno.IntegrationTests`)

Diese Tests starten den **echten** Server in-process über
`WebApplicationFactory<Program>`: vollständige ASP.NET-Core-Pipeline, EF Core
gegen eine Wegwerf-SQLite-Datenbank, SignalR-Hub und ein real gebundenes
UDP-Voice-Relay. Es wird nichts gemockt.

- `/healthz`, `/readyz`, `/api/server/info` (anonym), Security-Header, 401 auf geschützte Routen
- erstes Konto nur mit dem Setup-Code und als Admin; Registrierung ohne Einladung wird abgelehnt; Login/Refresh inkl. Reuse-Detection
- serverseitige Autorisierung: Mitglied erhält 403 auf `/api/admin/*`, Admin nicht
- Chat über SignalR: Senden → Broadcast → Persistenz; Idempotenz über `clientNonce`; Präsenz-Snapshot
- konfigurierbare Grenzen werden publiziert **und** durchgesetzt (Nachrichtenlänge, Benutzername, Seitengröße, Anhanggröße)
- Refresh-Token-Race: zwei parallele Refreshs desselben Tokens ergeben genau eine Sitzung
- Passkey-Ceremony-Seite und Completion benötigen das Poll-Secret
- Screen-Share-Frame-Limit wird auch bei chunked Uploads während des Einlesens geprüft
- Voice-Signalisierung über echtes UDP: Ticket → `Hello` → `Pong`, Replay-Verwurf, Datagramm mit fremdem Schlüssel wird ignoriert, Audio-Relay zwischen zwei Teilnehmern
- Pfadvalidierung des Relays: Audio erst nach beantworteter Challenge, ein Paket von fremder Adresse lenkt nichts um, Adresswechsel nach Antwort, Clients ohne Challenge-Antwort werden nicht bedient, Relay-Zähler in der Serververwaltung
- Anmeldung und Widerruf: überlange Benutzernamen, eine Anmeldung im Wettlauf mit einer Passwortänderung (angehaltener Hash), ein zurückgehaltener SignalR-Handshake nach dem Widerruf (roher WebSocket), Reset entfernt Passkeys, Sicherheits-Header auf Fehlerantworten
- Echtzeit: Tipp-Anzeige eines Stummgeschalteten, Mitgliedschaftsaufrufe ohne Änderung, Raum anlegen/beitreten erreicht die anderen Geräte, gemeinsames Nachrichtenbudget für Hub und HTTP
- Passkey-Anmeldung nur gegen den Code aus dem Browser (Software-Authenticator), Abbruch nach fünf falschen Codes
- Lesestände als Wasserzeichen, `MarkReadMany` mit Batch-Grenze und `rate_limited`
- Voice-Übergabe an ein zweites Gerät (`VoiceSessionReplaced`)
- Präsenz nennt, wem im Voice der Schlüssel fehlt (`VoiceKeyMissing`)
- Selbstlöschende Nachrichten: Timer nur signiert, neuer, aus der Auswahl und
  im privaten Raum nur vom Besitzer, `DisappearingTimerChanged` an die
  anderen, jede angenommene Änderung im Verlauf (älteste zuerst, höchstens die
  neuesten 200, nur für Teilnehmer und Mitglieder, mit dem Gespräch und von
  der Aufbewahrung je Art gelöscht; die echte App prüft sie mit einem
  Nachschlagen je Mitglied), `ExpiresAt` auf jedem Weg des Sendens, der Sweep
  (direkt und als Hosted Service mit vorgestellter Uhr) löscht Nachricht,
  Datei und Reaktionen, Abgelaufenes wird vorher nicht ausgeliefert, Anteile
  und Tresoreinträge gehen, wenn nichts ihren Schlüssel mehr nennt, flüchtige
  Schlüssel bleiben flüchtig und aus dem Tresor
- Sicherheitshinweise, Datenbank-Snapshots, Moderation, Sitzungsverwaltung und ClamAV (nur mit `clamd`)
- Serverzustand: Mitglieder erhalten 403 auf `/api/admin/status`; ein
  gescheiterter Snapshot (Backup-Ordner nicht anlegbar) steht dort mit
  Grund, erreicht den verbundenen Admin als `ServerStatusChanged` (ein
  Mitglied nicht) und verschwindet mit dem nächsten gelungenen; die echte
  App (`ServerHealthViewModel`) zeigt beides ohne neu zu laden

Weil `Program.cs` Datenverzeichnis und Voice-Port schon **vor** `builder.Build()`
aus der Konfiguration liest, übergibt die Factory ihre Werte als
Umgebungsvariablen, nicht über `ConfigureAppConfiguration`. Umgebungsvariablen
sind prozessweit, deshalb laufen diese Tests sequenziell
(`DisableTestParallelization`). Der Voice-Port wird auf `0` gesetzt; das Relay
meldet den tatsächlich gebundenen Port über `VoiceEndpoint`, und Voice-Tickets
sowie `/api/server/info` publizieren genau diesen Wert.

Zusätzlich wurden Voice-Reconnect nach Server-Neustart und ein akustischer
E2EE-Einwegtest auf dem Entwicklungsrechner manuell verifiziert.

## Konfigurierbare Grenzen

Alle Inhalts- und Protokollgrenzen liegen in `InfernoLimits`
(`src/Inferno.Shared/InfernoInfo.cs`). Der Server bindet sie aus
`Inferno:Limits`, klemmt sie beim Start in sichere Bereiche
(`InfernoOptions.Normalize`) und publiziert das Ergebnis in
`/api/server/info`. Der Client übernimmt sie in `AppSession.Limits` und
validiert dagegen statt gegen eine einkompilierte Kopie – inklusive
`MaxLength` der Eingabefelder und der Anhanggrößen-Hinweise. Damit kann ein
Betreiber Limits ändern, ohne dass Client und Server auseinanderlaufen.

Serverlokale Grenzen (`Inferno:Resources`, `Inferno:RateLimits`) werden nicht
publiziert, weil sie den Hostprozess und nicht das Protokoll beschreiben.

## Fehlercodes über SignalR

Hub-Methoden werfen `HubException` mit kurzen, stabilen Codes
(`message_invalid`, `rate_limited`, `forbidden`, …), die der Client in
`ErrorMessages` übersetzt. ASP.NET Core SignalR leitet den Text einer
`HubException` allerdings nicht unverändert weiter, sondern bettet ihn in eine
generische Meldung ein. Deshalb:

- `HubErrorFilter` normalisiert **jede** aus einer Hub-Methode entkommende
  Ausnahme auf einen sicheren Code; Unerwartetes wird zu `internal_error` und
  zusätzlich serverseitig geloggt.
- `EnableDetailedErrors` ist aktiviert, damit der Code den Client überhaupt
  erreicht. Das ist nur zusammen mit dem Filter vertretbar, weil sonst rohe
  Ausnahmetexte (etwa SQLite-Fehler) an Clients gelangen würden.
- `HubError.ExtractCode` gewinnt den Code clientseitig aus der von SignalR
  erzeugten Meldung zurück; unbekannte Formen bleiben unverändert, damit nichts
  still verschluckt wird.
