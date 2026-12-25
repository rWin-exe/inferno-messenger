# Konfiguration

## Server

Die Standardwerte stehen im Code (`InfernoOptions`, `BackupOptions`);
`src/Inferno.Server/appsettings.json` enthält die wichtigsten davon. Jeder
Schlüssel kann über Umgebungsvariablen überschrieben werden:
`Inferno:Https:Port` → `Inferno__Https__Port`. Werte außerhalb des erlaubten
Bereichs klemmt der Server beim Start auf die nächste Grenze
(`InfernoOptions.Normalize`). Einen Schlüssel unter `Inferno`, den er nicht
kennt (vertippt oder entfallen), meldet er beim Start und beendet sich, statt
still den Standardwert zu nehmen. Schlüssel, die mit `$` beginnen, gelten als
Kommentar.

Inferno liest `appsettings*.json` und relative Pfade wie `data` aus dem
**Arbeitsverzeichnis** des Prozesses (Content Root), nicht aus dem
Programmordner. Die systemd-Unit setzt dafür `WorkingDirectory=/opt/inferno`;
Betreiberbefehle wie `--reset-password` deshalb ebenfalls aus diesem Ordner
starten.

| Schlüssel | Default | Beschreibung |
| --- | --- | --- |
| `Inferno:Name` | `Inferno` | Anzeigename in Server-Info/Client |
| `Inferno:Motd` | Willkommenstext | Statischer Willkommenstext |
| `Inferno:DataDirectory` | `data` | DB, TLS, Keys, Logs, Anhänge; relativ zum Arbeitsverzeichnis |
| `Inferno:PublicHost` | – | Öffentlicher DNS-Name oder IP für TLS-SAN und Anzeige |
| `Inferno:Http:Port` | `5080` | HTTP-Port |
| `Inferno:Http:BindAddress` | `127.0.0.1` | HTTP-Bind; Loopback für Reverse Proxy |
| `Inferno:Https:Enabled` | `true` | Auto-TLS mit selbstsigniertem Zertifikat |
| `Inferno:Https:Port` | `5443` | HTTPS/SignalR-Port |
| `Inferno:Https:BindAddress` | `0.0.0.0` | HTTPS-Bind |
| `Inferno:Voice:Port` | `5444` | UDP-Voice-Port; `0` = freier Port, den der Server beim Start wählt |
| `Inferno:Voice:BindAddress` | `0.0.0.0` | Voice-Bind; `::` bedient IPv4 und IPv6 (wie bei den HTTP-Listenern) |
| `Inferno:Voice:AdvertisedHost` | – | Optionaler Host im Voice-Ticket; ohne Wert der Host, über den der Client die API erreicht |
| `Inferno:Voice:MaxUsersPerChannel` | `32` | Limit pro Voice-Raum (2–64) |
| `Inferno:Voice:Bitrate` | `32000` | Opus-Bitrate (16–64 kbps) |
| `Inferno:Auth:JwtKey` | generiert | Base64, mindestens 32 Byte (sonst bricht der Start ab); ohne Wert ein persistierter Zufallsschlüssel unter `secrets/jwt.key` |
| `Inferno:Auth:AccessTokenMinutes` | `15` | Access-Token-Lebensdauer (5–120) |
| `Inferno:Auth:RefreshTokenDays` | `30` | Refresh-Token-Lebensdauer (1–90) |
| `Inferno:Registration:Open` | `false` | Registrierung ohne Einladung erlauben; das erste Konto braucht immer den Setup-Code aus dem Log |
| `Inferno:Passkeys:Enabled` | `true` | Passkey-Endpunkte und WebAuthn aktivieren |
| `Inferno:Passkeys:RpId` | `PublicHost`/`localhost` | WebAuthn-RP-ID (DNS-Host, keine IP) |
| `Inferno:Passkeys:Origin` | abgeleitet | Erlaubte WebAuthn-Origin, z. B. `https://inferno.example.com:5443` |
| `Inferno:Retention:ChatDays` | `0` | Raum-Nachrichten nach N Tagen löschen; 0 = unbegrenzt |
| `Inferno:Retention:WhisperDays` | `0` | Flüsternachrichten nach N Tagen löschen; 0 = unbegrenzt |
| `Inferno:Retention:SweepMinutes` | `60` | Intervall des Retention-Cleanups (5–1440 Minuten) |
| `Inferno:Attachments:ClamAvHost` | leer | optionaler ClamAV-/clamd-Host; leer = kein Scan |
| `Inferno:Attachments:ClamAvPort` | `3310` | clamd-INSTREAM-Port |
| `Inferno:Attachments:RequireScan` | `false` | Upload blockieren, wenn der Scanner kein Ergebnis liefert (nicht erreichbar, Timeout, `ERROR`) oder keiner konfiguriert ist (`ClamAvHost` leer) |
| `Inferno:Attachments:MaxStoredMegabytesPerMember` | `10240` | Megabyte an Anhängen, die ein Mitglied auf dem Server liegen haben darf, gesendete eingeschlossen (`attachment_storage_quota`); `0` = unbegrenzt |
| `Inferno:Attachments:MinFreeDiskMegabytes` | `1024` | Uploads ablehnen, solange auf dem Datenlaufwerk weniger frei ist (`attachment_storage_full`, 507); `0` = nicht prüfen |
| `Inferno:Attachments:ScanTimeoutSeconds` | `15` | Timeout pro Scan (1–120 Sekunden) |
| `Inferno:Attachments:KeyRotationDays` | `0` | Anhangsschlüssel automatisch rotieren, sobald er älter als N Tage ist (0–3650); 0 = nur manuell |
| `Inferno:Attachments:KeyBackupPassphrase` | leer | Passphrase (mind. 10 Zeichen) für eine automatische, verschlüsselte Kopie der Anhangsschlüssel unter `attachments/key-backup/`; leer = keine Kopie. Eine kürzere Passphrase verhindert den Start nicht, es wird dann aber keine Kopie geschrieben (Fehler im Log). Siehe [DEPLOYMENT.md](DEPLOYMENT.md#anhangsschlüssel-sichern-und-wiederherstellen) |

### Inhalts- und Protokollgrenzen (`Inferno:Limits`)

Diese Werte sind **keine** reinen Servereinstellungen: Der Server publiziert sie
nach dem Start in `/api/server/info` (`limits`), und der Client validiert
Nachrichten, Namen, Status und Anhanggrößen gegen genau diese Zahlen statt gegen
eine einkompilierte Kopie. Änderungen wirken also auf beide Seiten. Jeder Wert
wird beim Start in einen sicheren Bereich geklemmt (`InfernoOptions.Normalize`);
ein falsch gesetzter Wert führt nicht zu einem unsicheren Server, sondern wird
auf die nächste erlaubte Grenze korrigiert. Die Obergrenzen entsprechen den
persistierten Spalten in `InfernoDbContext`; höhere Werte würden von SQLite zwar
nicht immer abgelehnt, wären aber kein gültiger Schema-Vertrag.

| Schlüssel | Standard | Bereich | Bedeutung |
| --- | --- | --- | --- |
| `UsernameMinLength` / `UsernameMaxLength` | `3` / `24` | 1–24 / min–24 | Länge des Benutzernamens |
| `DisplayNameMinLength` / `DisplayNameMaxLength` | `2` / `32` | 1–32 / min–32 | Länge des Anzeigenamens |
| `PasswordMinLength` / `PasswordMaxLength` | `10` / `128` | 8–256 / min–1024 | Passwortrichtlinie; gilt auch für den `INFERNO_ADMIN_*`-Seed |
| `ChannelNameMinLength` / `ChannelNameMaxLength` | `2` / `32` | 1–32 / min–32 | Raumname |
| `ChannelTopicMaxLength` | `120` | 0–120 | Raumthema |
| `MessageMaxLength` | `2000` | 1–20000 | Maximale Nachrichtenlänge |
| `MessagePageSize` | `50` | 1–200 | Nachrichten pro Historienseite und Obergrenze für `limit` |
| `MaxAttachmentsPerMessage` | `8` | 0–32 | Anhänge pro Nachricht |
| `MaxAttachmentBytes` | `26214400` (25 MB) | 1 MB–4 GB | Maximale Dateigröße; bestimmt auch `MaxRequestBodySize`. Hochladen, Ausliefern und beide Verschlüsselungen laufen blockweise, große Dateien kosten nur Platz und Zeit |
| `StatusMaxLength` | `64` | 0–64 | Länge des persönlichen Status |
| `InviteCodeLength` | `12` | 8–64 | Länge des Einladungscodes (Ausgabe in 4er-Blöcken gruppiert) |
| `MaxConnectionsPerUser` | `5` | 1–64 | Gleichzeitige SignalR-Verbindungen pro Konto |

Die Obergrenze für Voice-Teilnehmer liegt bewusst nicht hier, sondern unter
`Inferno:Voice:MaxUsersPerChannel`, weil sie zusammen mit Bitrate und Port
konfiguriert wird.

### Ressourcengrenzen (`Inferno:Resources`)

Serverlokal, nicht Teil des Client-Protokolls.

| Schlüssel | Standard | Bedeutung |
| --- | --- | --- |
| `MaxConcurrentConnections` | `512` | Kestrel-Limit für gleichzeitige Verbindungen |
| `MaxConnectionsPerNetwork` | `64` | Gleichzeitige Verbindungen je Client-Netz (IPv4-Adresse, IPv6 /64), geprüft vor dem TLS-Handshake. Ein Client braucht zwei bis drei. Vertrauenswürdige Proxies (`TrustedProxies`, Loopback) zählen nicht (4 bis `MaxConcurrentConnections`) |
| `RequestHeadersTimeoutSeconds` | `20` | Timeout für Request-Header |
| `KeepAliveTimeoutSeconds` | `120` | Keep-Alive-Timeout |
| `MaxSignalRReceiveBytes` | `32768` | Maximale Größe einer empfangenen SignalR-Nachricht |
| `PresenceGraceSeconds` | `12` | So lange bleibt ein Mitglied als online gelistet, nachdem seine letzte Echtzeitverbindung abgerissen ist (nicht: beendet wurde). Clients verbinden sich binnen Sekunden neu; ohne Karenz ginge jeder Wackler als Offline- und Online-Meldung an alle. `0` schaltet sie ab (0–120) |

### Rate Limits (`Inferno:RateLimits`)

| Schlüssel | Standard | Bedeutung |
| --- | --- | --- |
| `AuthPermit` / `AuthWindowSeconds` | `12` / `60` | Auth-Endpunkte pro IP und Fenster |
| `UploadPermit` / `UploadWindowSeconds` | `10` / `60` | Anhang-Uploads pro IP und Fenster |
| `ScreenTokenLimit` / `ScreenTokensPerPeriod` | `120` / `30` | Token-Bucket pro IP für das Hochladen von Bildschirmfreigabe-Frames (1 s Periode); der Abruf ist pro Konto begrenzt |
| `PublicTokenLimit` / `PublicTokensPerPeriod` | `120` / `60` | Allgemeiner Token-Bucket pro IP (IPv6: pro /64) für fast alle REST-Endpunkte inkl. `/healthz`: bis 120 Anfragen am Stück, danach 60 pro Minute. Clients hinter derselben IP teilen ihn |
| `RealtimeTokenLimit` / `RealtimeTokensPerPeriod` | `120` / `60` | Token-Bucket pro IP (IPv6: pro /64) für den Echtzeit-Hub: Aushandlung und Verbindungsaufbau kosten je ein Token |
| `TrustedProxies` | `[]` | Reverse Proxies (IP oder CIDR, z. B. `172.18.0.0/16`), deren `X-Real-IP`/`X-Forwarded-For` die Client-Adresse nennen dürfen. Loopback ist immer vertrauenswürdig |

Hinter einem Reverse Proxy kommen alle Anfragen von dessen Adresse. Inferno
glaubt den Weiterleitungs-Headern nur, wenn die Verbindung von Loopback oder
einem Eintrag aus `TrustedProxies` kommt – sonst könnte ein Client seine
Rate-Limit-Partition frei wählen. `X-Forwarded-For` wird von rechts gelesen:
Vertrauenswürdige Proxies werden übersprungen, die erste andere Adresse ist
der Client. Einträge weiter links stammen vom Client selbst und zählen nicht.
Läuft der Proxy in einem eigenen Container, dessen Netz eintragen, z. B.
`Inferno__RateLimits__TrustedProxies__0=172.18.0.0/16`, und den HTTP-Listener
im Inferno-Container mit `Inferno__Http__BindAddress=0.0.0.0` für das
Container-Netz öffnen (Port 5080 nicht auf dem Host veröffentlichen). Ein
ungültiger Eintrag verhindert den Start.

### Protokollierung (`Inferno:Logging`)

| Schlüssel | Standard | Bedeutung |
| --- | --- | --- |
| `Level` | `Information` | Serilog-Mindestlevel: `Verbose`, `Debug`, `Information`, `Warning`, `Error`, `Fatal`. Ein unbekannter Wert fällt auf `Information` zurück |
| `RetainedFileCountLimit` | `14` | Anzahl aufbewahrter Tages-Logdateien unter `<DataDirectory>/logs` (1–365) |

`Level` gilt für alle Kategorien außer `Microsoft.*`. Ab `Warning` fehlen im
Log die Startzeile mit Version und Ports sowie der TLS-Fingerprint, den die
Anleitungen beim ersten Start abfragen, ab `Error` auch der Setup-Code für
das erste Konto (eine Warnung); er steht dann nur noch in `setup-code.txt`
im Datenverzeichnis. `Microsoft` bleibt unabhängig davon auf
`Warning`, damit Kestrel-/EF-Core-Rauschen die Datei-Logs nicht verdrängt;
`Microsoft.Hosting.Lifetime` bleibt auf `Information`, sodass die
Startzeilen („Now listening on", „Application started") auch bei
`Level=Error` sichtbar bleiben. Zum Debuggen des Framework-Verhaltens die
Override-Zeilen in `Program.cs` anpassen.

Die Anhang-Schlüsselrotation läuft automatisch, wenn
`Inferno:Attachments:KeyRotationDays` gesetzt ist (Prüfung zwei Minuten nach
dem Start und dann alle sechs Stunden), oder manuell als geschützter
Admin-Aufruf:

```bash
curl -X POST https://inferno.example.com:5443/api/admin/attachments/rotate-key \
  -H "Authorization: Bearer <admin-access-token>"
```

Die Administration bietet denselben Vorgang im Tab **Wartung**. Der Endpunkt
gibt `{"reencrypted": n, "unreadable": m, "failed": k}` zurück; `unreadable`
zählt Dateien, die schon vorher mit keinem Schlüssel des Key-Rings lesbar
waren (sie bleiben unverändert und stehen im Server-Log). `failed` zählt
Dateien, die sich wegen eines Lese-, Schreib- oder Rechtefehlers nicht neu
verschlüsseln ließen: Dann bleibt die Rotation offen (der vorherige Schlüssel
wird nicht verworfen) und wird bei der nächsten Prüfung oder dem nächsten
manuellen Aufruf fortgesetzt; die betroffenen Pfade stehen als Warnung im Log.

Eine Wartungsphase ist nicht nötig: Neue Uploads verwenden sofort den neuen
Schlüssel, die Rotation wartet auf Uploads, die noch mit dem alten Schlüssel
begonnen haben, Downloads lesen mit allen Schlüsseln des Rings, und
zwischenzeitlich gelöschte Dateien werden übersprungen. Während der Rotation
bleiben `attachments.key` und `attachments.key.next`/`.previous` als Key-Ring
erhalten; ein abgebrochener Lauf (z. B. Neustart) wird nach dem nächsten Start
automatisch abgeschlossen, auch ohne `KeyRotationDays`.

Weitere Env-Variablen:

| Variable | Zweck |
| --- | --- |
| `INFERNO_ADMIN_USERNAME`, `INFERNO_ADMIN_PASSWORD` | optionaler Admin-Seed beim Start, solange es kein Konto gibt; der Setup-Code entfällt dann |
| `INFERNO_KEY_BACKUP_PASSPHRASE` | Passphrase für `--export-attachment-keys` / `--import-attachment-keys`, wenn sie nicht aus der Konfiguration kommen oder abgefragt werden soll |
| `ASPNETCORE_ENVIRONMENT` | `Development` nutzt `appsettings.Development.json` / `data-dev` |
| `AllowedHosts` | ASP.NET-Core-Einstellung (Standard `*`): optional alle Namen und IPs, über die Clients den Server erreichen, durch `;` getrennt; jede andere Adresse erhält HTTP 400 |

Bei konfiguriertem ClamAV wird der Klartext geprüft, bevor die Datei abgelegt
wird: clamd bekommt die verschlüsselte temporäre Datei blockweise
entschlüsselt. E2EE-Anhänge liegen für den Server nur als Ciphertext vor und können
nicht inhaltlich gescannt werden. Ein Fund (`FOUND`) wird immer abgelehnt.
Liefert clamd kein Ergebnis – nicht erreichbar, Timeout oder eine
`ERROR`-Antwort –, entscheidet `RequireScan`: `false` lässt den Upload zu und
protokolliert eine Warnung, `true` lehnt ihn ab (`attachment_scan_failed`).

clamd nimmt per INSTREAM standardmäßig höchstens 25 MB an
(`StreamMaxLength` in `clamd.conf`). Wer `MaxAttachmentBytes` darüber setzt,
muss `StreamMaxLength` mit anheben; sonst antwortet clamd bei größeren Dateien
mit `ERROR`, und mit `RequireScan=true` werden sie abgelehnt.

`PublicHost` muss **vor dem ersten Start** gesetzt sein, damit es im
TLS-Zertifikat als SAN landet. Eine spätere Änderung erfordert ein neues
Zertifikat (siehe [DEPLOYMENT.md](DEPLOYMENT.md)).

### Rollen

- `admin`: Serververwaltung, Rollen, Ban/Unban, Einladungen, Räume.
- `moderator`: Benutzerliste, Mute, Kick; Moderationsfenster.
- `member`: Chat, Flüstern, Voice, Kontakte, eigene Nachrichten bearbeiten.

Rollen werden in der Datenbank gespeichert; die JWT-Validierung liest bei jedem
Request die aktuelle Rolle und den Ban-Status aus der Datenbank.

## Client

Der Client speichert Einstellungen und Session unter:

- Linux: `$XDG_CONFIG_HOME/Inferno` bzw. `~/.config/Inferno`
- macOS: `~/.config/Inferno`
- Windows: `%APPDATA%\Inferno`
- Override: `INFERNO_CONFIG_DIR`

Der Client schreibt ein strukturiertes Protokoll nach
`<Config-Verzeichnis>/logs/client-YYYYMMDD.log` (täglich rollierend, 7 Dateien
Aufbewahrung, `0700` unter Unix). Es enthält Verbindungsstatuswechsel,
Voice-Start/-Stopp, Audio- und PTT-Hook-Fehler, E2EE- und Speicherprobleme,
aber keine Nachrichteninhalte, Tokens oder Schlüssel. Für Fehlerberichte ist
diese Datei die wichtigste Quelle; Fehler in der 20-ms-Audioschleife werden
gedrosselt, damit ein Daueraussetzer das Protokoll nicht flutet.

`settings.json` enthält keine Passwörter. Gespeichert werden unter anderem:

| Feld | Bedeutung |
| --- | --- |
| `ServerUrl` | zuletzt verwendete Serveradresse |
| `TrustedFingerprints` | gepinnte Schlüssel je Serveradresse (SHA-256 über die SubjectPublicKeyInfo, hexadezimal); ein selbstsignierter kommt aus einer Einladung oder nach der Rückfrage beim ersten Verbinden hinzu |
| `InputDevice` / `OutputDevice` | Gerätenamen (Fallback: Systemstandard) |
| `VoiceMode` | `vad` oder `ptt` |
| `PushToTalkKey` | z. B. `F7`, `LeftAlt` |
| `InputGain`, `VadThreshold`, `OutputVolume` | Audio-Feintuning |
| `Theme` | `dark`, `light`, `system` |
| `Accent` | `amber`, `cyan`, `violet`, `emerald`, `rose` |
| `FontScale` | `small`, `normal`, `large` |
| `MonitorInput` | Eigenes Mikrofon lokal mithören (nur aktive Voice-Sitzung) |
| `Language` | `de` oder `en`; Änderung wird nach Neustart angewendet |
| `DesktopNotificationsEnabled` | Systembenachrichtigungen bei inaktivem Inferno-Fenster |

Systembenachrichtigungen nutzen unter Linux `notify-send`, unter Windows
PowerShell/NotifyIcon und unter macOS `terminal-notifier` (für Klick-Aktionen)
mit `osascript`-Fallback. Fehlt die jeweilige Unterstützung, bleibt das In-App-
Benachrichtigungszentrum verfügbar. Das Zentrum ist flüchtig und speichert
maximal 50 Einträge.

Das Refresh-Token liegt separat in `session.json` und wird beim Logout
gelöscht. Die privaten E2EE-Geräteschlüssel liegen in `device-keys.json` und
verlassen das Gerät nie unverschlüsselt; Entwürfe liegen in `drafts.json`.
Alle drei Dateien sind mit einem Schlüssel aus dem Schlüsselbund des Systems
versiegelt (Windows: DPAPI, macOS und iOS: Keychain, Linux: Secret Service
über libsecret, Android: Android Keystore) und haben die Rechte `0600`. Hat
ein Linux-System keinen Secret Service (etwa GNOME Keyring oder KWallet),
schützen nur die Dateirechte sie; die App sagt das einmal im Hauptfenster und
dauerhaft unter **Einstellungen → Sicherheit**.

2FA wird pro Konto in den Einstellungen unter **Sicherheit** verwaltet. Das
TOTP-Secret wird mit dem Data-Protection-Schlüssel des Servers verschlüsselt
gespeichert; Recovery-Codes werden nur gehasht abgelegt. Die Einrichtung liefert
Secret und `otpauth://`-URI für gängige Authenticator-Apps.

## Bildschirmfreigabe

Die Bildschirmfreigabe gehört zum Gespräch und ist Ende-zu-Ende-verschlüsselt;
auf dem Desktop benötigt sie **FFmpeg** im `PATH` des Clients. Im
Setup werden 5/10/15 fps, eine maximale Breite von 960/1280/1600 px und unter X11
ein Fenster oder der gesamte Bildschirm gewählt. Übertragen wird nur der jeweils
letzte Frame; Linux/X11 und Windows werden unterstützt, Wayland derzeit nicht. Details und Grenzen: [SCREENSHARE.md](SCREENSHARE.md).

## Passkeys

Passkeys benötigen einen modernen Browser und eine erreichbare HTTPS-Adresse,
die zur RP-ID/Origin passt. Bei LAN-Nutzung `Inferno:PublicHost` auf den
DNS-Namen setzen und die Clients diesen Namen verwenden lassen; WebAuthn-
Origins mit IP-Adressen sind je nach Browser unzuverlässig. Der Server hält die
Ceremonies nur im Arbeitsspeicher; ein Serverneustart bricht laufende
Passkey-Anfragen ab.

## Ports und Firewall

| Port | Richtung | Protokoll |
| --- | --- | --- |
| `5443` | Client → Server | HTTPS + WebSocket/SignalR |
| `5444` | Client ↔ Server | UDP Voice |
| `5080` | Proxy → Server | HTTP (standardmäßig Loopback) |

## E2EE

Flüstern und private Räume sind immer Ende-zu-Ende-verschlüsselt; eine
Einstellung dafür gibt es nicht. Der Text öffentlicher Räume ist offen und
über dem Verlauf als „TEXT UNVERSCHLÜSSELT“ gekennzeichnet, mobil als
„Öffentlich · Text unverschlüsselt“. Geräteschlüssel werden beim ersten
Login lokal erzeugt und öffentlich registriert. Lässt sich eine
Nachricht nicht verschlüsseln (etwa weil der Kontakt im Flüstern noch kein
Gerät hat), sendet der Client nicht, statt auf Klartext zurückzufallen.
Datei-Anhänge werden clientseitig mitverschlüsselt und unter einem neutralen
Namen hochgeladen; der Server sieht nur Größe und Zeitpunkt. Verschlüsselte
Nachrichten können nicht bearbeitet, aber gelöscht werden. Details stehen in
[SECURITY.md](SECURITY.md).

**Voice:** Jedes Gespräch ist Ende-zu-Ende-verschlüsselt, in allen Räumen;
eine Einstellung dafür gibt es nicht. Beitreten kann nur ein Gerät mit
bestätigtem Schlüssel. Ein Key-Leader verteilt pro Teilnehmerliste einen
zufälligen Gruppenkey über opake, signierte Hüllen; der Server sieht nur
Chiffrat und Metadaten. Die Voice-Karte zeigt den Status, und fehlt einem
Teilnehmer der Schlüssel, sehen das alle im Raum. Details stehen in
[VOICE.md](VOICE.md).

## Dateien

Datei-Anhänge werden unter `<DataDirectory>/attachments` gespeichert
(Dateimodus `0600`, Verzeichnis `0700` auf Unix). Das Standardlimit liegt bei 25 MB pro
Datei (über `Inferno:Limits:MaxAttachmentBytes` konfigurierbar); es gibt derzeit keine MIME-Whitelist. Der Client speichert Downloads im
Downloads-Ordner des Benutzers (`~/Downloads` unter Linux). Neue Anhänge
werden serverseitig at-rest mit AES-256-GCM verschlüsselt; ein Malware-Scan
findet nur statt, wenn ClamAV konfiguriert ist (siehe oben).

### Datenbank-Backups (`Inferno:Backup`)

| Schlüssel | Standard | Bedeutung |
| --- | --- | --- |
| `IntervalHours` | `24` | Abstand der automatischen Snapshots in Stunden (0–720); `0` schaltet sie ab |
| `RetainCount` | `7` | Anzahl aufbewahrter Snapshots (1–365); ältere werden gelöscht |
| `Directory` | `backups` | Zielordner; relativ zum Datenverzeichnis oder absolut (z. B. eine zweite Platte) |

Liegt `Directory` außerhalb von `/var/lib/inferno`, muss der Ordner dem
Benutzer `inferno` gehören und in der systemd-Unit zusätzlich unter
`ReadWritePaths=` stehen (Docker: als Volume, beschreibbar für UID 1654);
sonst schlagen die Snapshots fehl. Das zeigt die Serververwaltung
Administratoren unter „Serverzustand“ (siehe
[DEPLOYMENT.md](DEPLOYMENT.md#serverzustand)); die Einzelheiten stehen im
Log.

Der Server erstellt im laufenden Betrieb konsistente Kopien der Datenbank
(`VACUUM INTO`, kein `sqlite3`-Binary und keine Downtime nötig) als
`inferno-<Zeitstempel>.db` mit Modus `0600`. Der erste Snapshot folgt frühestens
fünf Minuten nach dem Start; der Zeitplan setzt beim jüngsten vorhandenen
Snapshot fort. Admins können in der Serververwaltung (Wartung) zusätzlich
sofort sichern (`POST /api/admin/backups`). Die API liefert die Dateien nie
aus. Ein Snapshot enthält nur die Datenbank: `secrets/`, `keys/` und
`attachments/` gehören zusätzlich ins Backup.

## Datenbank

Die SQLite-Datei liegt unter `<DataDirectory>/inferno.db`. Sie enthält Konten,
Nachrichten, Flüsternachrichten, private Räume, Kontakte, Einladungen, Tokens,
Anhang-Metadaten, öffentliche E2EE-Geräteschlüssel und Moderationsstatus.
Raumcodes privater Räume kennt der Server nicht; er speichert nur den SHA-256-Hash eines daraus abgeleiteten Suchwerts. Kontakte sind persönliche Lesezeichen und keine
beidseitigen Freundschaftsanfragen.
