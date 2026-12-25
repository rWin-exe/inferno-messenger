# Deployment

## Ports

| Port | Protokoll | Zweck |
| --- | --- | --- |
| `5443/tcp` | HTTPS/WSS | Client-API und SignalR |
| `5444/udp` | UDP | Voice-Relay |
| `5080/tcp` | HTTP | Nur Loopback, Reverse Proxy/Debug |

Voice ist **kein WebSocket**. Wer den Server hinter einem Reverse Proxy
betreibt, muss UDP `5444` separat weiterleiten. Ein HTTP-Proxy kann Voice
nicht übernehmen.

## Builds und Zielplattformen

`./scripts/publish.sh` bzw. `.\scripts\publish.ps1` erzeugen **self-contained**
Pakete für Server und Client unter `bin/publish/<rid>/`:

```text
bin/publish/
  linux-x64/server/Inferno.Server
  linux-x64/client/Inferno.Client
  win-x64/server/Inferno.Server.exe
  win-x64/client/Inferno.Client.exe
  osx-x64/server/Inferno.Server
  osx-x64/client/Inferno.Client
  osx-arm64/server/Inferno.Server
  osx-arm64/client/Inferno.Client
```

Self-contained bedeutet: Die passende .NET- und ASP.NET-Core-Runtime sowie die
nativen Abhängigkeiten (u. a. SQLite) liegen im Paket. Auf dem Zielsystem muss
deshalb keine separate .NET-Installation vorhanden sein. Dafür ist jedes Paket
an Betriebssystem und Architektur gebunden. `linux-x64` setzt eine glibc-Distribution
voraus; für Alpine/musl wäre ein eigener `linux-musl-x64`-Publish nötig. Auch
self-contained braucht .NET unter Linux einige Systembibliotheken, u. a. ICU
und OpenSSL (Debian/Ubuntu: `libicu` und `libssl`), die auf
Minimal-Installationen fehlen können.

Der **Quellcode** des Servers ist plattformunabhängig und ASP.NET Core ist
selbst cross-platform. Eine **framework-dependent** DLL (`dotnet Inferno.Server.dll`)
kann daher auf jeder unterstützten Plattform mit der ASP.NET Core Runtime 10
laufen. Ein einziges self-contained Binary für alle Systeme gibt es aber
nicht: Die Runtime, der AppHost und native Bibliotheken sind OS-/CPU-spezifisch.
Deshalb werden `linux-x64`, `win-x64`, `osx-x64` und `osx-arm64` getrennt
veröffentlicht; der FreeBSD-Server (experimentell) entsteht mit
`scripts/build-freebsd.sh`. Das Docker-Image ist ein framework-abhängiger
Linux-Build für die Architektur des bauenden Hosts (z. B. amd64 oder arm64);
Windows-Container gibt es nicht.

## Nativer Dienst (systemd)

```ini
# /etc/systemd/system/inferno.service
[Unit]
Description=Inferno Messenger Server
After=network-online.target
Wants=network-online.target

[Service]
Type=notify
TimeoutStartSec=120
User=inferno
Group=inferno
WorkingDirectory=/opt/inferno
# Self-contained publish (default via scripts/publish.sh):
ExecStart=/opt/inferno/Inferno.Server
# Framework-dependent alternative:
# ExecStart=/usr/bin/dotnet /opt/inferno/Inferno.Server.dll
Restart=on-failure
RestartSec=5
Environment=ASPNETCORE_ENVIRONMENT=Production
Environment=Inferno__DataDirectory=/var/lib/inferno
# Erststart (optional, danach entfernen):
# Environment=INFERNO_ADMIN_USERNAME=admin
# Environment=INFERNO_ADMIN_PASSWORD=...

NoNewPrivileges=true
PrivateTmp=true
ProtectSystem=strict
ProtectHome=true
ReadWritePaths=/var/lib/inferno
UMask=0077
# Standardports brauchen keine Capabilities. Nur für Ports < 1024:
# CapabilityBoundingSet=CAP_NET_BIND_SERVICE
# AmbientCapabilities=CAP_NET_BIND_SERVICE
CapabilityBoundingSet=

[Install]
WantedBy=multi-user.target
```

Die vollständige, stärker gehärtete Unit liegt unter
[`deploy/inferno.service`](../deploy/inferno.service).

```bash
sudo useradd --system --home /var/lib/inferno --shell /usr/sbin/nologin inferno
sudo mkdir -p /var/lib/inferno /opt/inferno
sudo chown -R inferno:inferno /var/lib/inferno
./scripts/publish.sh
sudo cp -r bin/publish/linux-x64/server/. /opt/inferno/
sudo cp deploy/inferno.service /etc/systemd/system/
sudo cp deploy/appsettings.Production.json /opt/inferno/
# Vor dem ersten Start PublicHost (und ggf. die Passkey-Werte) in
# /opt/inferno/appsettings.Production.json anpassen, siehe deploy/README.md.
sudo systemctl daemon-reload
sudo systemctl enable --now inferno
journalctl -u inferno -f
```

Beim ersten Start werden TLS-Zertifikat, JWT-Schlüssel und die
SQLite-Datenbank im Datenverzeichnis erzeugt; der Fingerprint steht im Log.
Das Zertifikat entsteht nur dieses eine Mal – deshalb muss `PublicHost`
vorher stimmen. Es gilt drei Jahre und wird 60 Tage vor dem Ablauf mit
demselben Schlüssel erneuert (siehe „Zertifikate“).

Solange es kein Konto gibt, schreibt der Server bei jedem Start einen neuen
Setup-Code ins Log (Warnung „No account yet. Setup code for the first
account, which becomes the administrator: …“) und in die Datei
`setup-code.txt` im Datenverzeichnis (nur für das Konto des Servers lesbar).
Wer ihn bei der Registrierung eingibt, legt das erste Konto an und wird
Administrator; es gilt der zuletzt geschriebene Code. Mit dem ersten Konto
verschwindet die Datei.

```bash
journalctl -u inferno | grep "Setup code"
```

Mit `INFERNO_ADMIN_*` legt der Server das erste Konto selbst an, und es gibt
keinen Code.

Die Unit ist vom Typ `notify`: Der Server meldet systemd, wann er bereit ist
und wann er herunterfährt. `systemctl start inferno` kehrt also erst zurück,
wenn Clients sich verbinden können, und ein gescheiterter Start steht als
solcher im Status. Mit `Type=simple` läuft der Server ebenso, nur ohne diese
Rückmeldung.

`./Inferno.Server --help` listet die Betreiberbefehle, `--version` die
Version.

## Windows-Dienst

*(Unter Windows noch nicht ausgeführt, siehe
[OPEN-ITEMS.md](OPEN-ITEMS.md#windows).)* Der Server kann als Windows-Dienst
laufen: Er meldet sich beim Dienststeuerungs-Manager, beendet sich bei
„Beenden“ geordnet und liest seine Konfiguration dann aus dem Verzeichnis
der ausführbaren Datei (ein Dienst startet in `System32`).

```powershell
# Als Administrator; das Verzeichnis enthält Inferno.Server.exe und
# appsettings.Production.json (darin mindestens PublicHost und DataDirectory).
sc.exe create Inferno binPath= "C:\Inferno\Inferno.Server.exe" start= auto
sc.exe failure Inferno reset= 86400 actions= restart/5000/restart/5000/restart/60000
sc.exe start Inferno
```

Das Datenverzeichnis gehört in `appsettings.Production.json`
(`Inferno:DataDirectory`) oder in die Umgebung des Dienstes; das Dienstkonto
braucht dort Schreibrechte und sonst nichts.

## Serverzustand

Was im Hintergrund scheitert, sehen Administratoren in der App, nicht erst
im Log. Die Serververwaltung zeigt oben unter „Serverzustand“ entweder eine
Zeile („Alles in Ordnung · letztes Backup heute 03:12“) oder jede Aufgabe,
die gerade scheitert, mit Grund und seit wann („Das Backup ist seit gestern
22:10 fehlgeschlagen: Kein Platz auf dem Datenträger.“), dazu das letzte
erfolgreiche Backup, die Version und den freien Platz im
Datenverzeichnis. Solange etwas scheitert, trägt die Krone einen roten
Punkt, und ihr Tooltip nennt das Problem (mobil: ein Hinweis im Raummenü
und ein roter Punkt am Menüsymbol); das bleibt, bis die Aufgabe wieder
klappt. Beginnt eine Aufgabe zu scheitern
oder klappt sie wieder, erfahren es die angemeldeten Administratoren
sofort, und der Server schreibt es ins Log („Background job … is
failing“ / „… works again“).

| Aufgabe | Was dahintersteht |
| --- | --- |
| `backup` | Datenbank-Snapshots, automatisch und von Hand; das letzte Backup liest der Server beim Start aus dem Backup-Ordner |
| `retention` | Aufbewahrung und Aufräumen (`Inferno:Retention`): alte Nachrichten, abgelaufene Einladungen und Sitzungen, verwaiste Dateien |
| `disappearing_messages` | abgelaufene selbstlöschende Nachrichten und Schlüssel, die nichts mehr braucht |
| `attachment_key_rotation` | Rotation des Anhangsschlüssels, auch das Fortsetzen einer unterbrochenen |
| `certificate_renewal` | Erneuern des eigenen selbstsignierten Zertifikats (nur mit HTTPS) |
| `malware_scanner` | ClamAV (nur wenn eingerichtet oder `RequireScan` gesetzt ist) |
| `disk_space` | freier Platz im Datenverzeichnis gegen `Inferno:Attachments:MinFreeDiskMegabytes`, alle fünf Minuten (bei `0` nicht) |
| `voice_relay` | der UDP-Socket des Voice-Relays |

Der Stand beschreibt den laufenden Server und liegt nur im Speicher; nach
einem Neustart beginnt er neu, nur das letzte Backup bleibt. Die App
erfährt von einem Fehler nur seine Art (etwa kein Platz, keine
Schreibrechte, Datenbank gesperrt), nie den Text der Ausnahme: Pfade, SQL
und Werte bleiben im Log. Eigene Werkzeuge lesen dasselbe über
`GET /api/admin/status` (nur Administratoren).

## Metriken

Der Server veröffentlicht den Meter `Inferno.Server`. Er kostet nichts,
solange niemand zuhört.

| Instrument | Bedeutung |
| --- | --- |
| `inferno.users.online` | Mitglieder mit mindestens einer Verbindung |
| `inferno.voice.sessions` | Mitglieder in einem Voice-Raum |
| `inferno.voice.relay.packets.received` / `.bytes.received` | angenommene Voice-Pakete von Clients |
| `inferno.voice.relay.packets.relayed` / `.bytes.relayed` | an Zuhörer weitergeleitetes Audio |
| `inferno.voice.relay.packets.dropped` | nicht angenommene Datagramme (ungültig, wiederholt, über dem Limit, keiner Sitzung zugeordnet, ohne Pfadvalidierung) |

```bash
dotnet-counters monitor --name Inferno.Server --counters Inferno.Server
```

Ein OpenTelemetry-Exporter lässt sich an denselben Meter hängen; mitgeliefert
wird keiner. Die Relay-Zahlen stehen auch in der Serververwaltung.

## Docker

```bash
docker compose up -d --build
docker compose logs -f inferno
```

Fingerprint und Setup-Code für das erste Konto stehen im Log des Containers
(`docker compose logs inferno | grep "Setup code"`), der Setup-Code außerdem
in `setup-code.txt` im Daten-Volume.

Der Container läuft als Benutzer `app` (UID 1654), nicht als root. Das Image
wird nicht in der CI gebaut und ist mit dem aktuellen Stand nicht im
Container geprüft (siehe
[OPEN-ITEMS.md](OPEN-ITEMS.md#hardware-docker-und-freebsd)). Die
Ende-zu-Ende-Verschlüsselung der Gespräche läuft vollständig über die
vorhandenen TCP-/UDP-Ports und benötigt keine zusätzliche Infrastruktur.
Anhänge liegen unter `/data/attachments`, E2EE-Geräteschlüssel in
SQLite/`/data`; das Image mit `docker compose up -d --build` neu bauen, wenn
die Version aktualisiert wurde. Das Compose-File nutzt das benannte Volume
`inferno-data`; Docker initialisiert es mit den richtigen Besitzrechten. Bei
einem **Bind-Mount** muss das Host-Verzeichnis vorher `chown 1654:1654`
erhalten, sonst kann der Server keine TLS-/JWT-Schlüssel anlegen.

Inferno läuft derzeit Single-Node. Multi-Node ist vorerst zurückgestellt und
bleibt ein späterer Architekturpfad. Das Datenverzeichnis wird beim Start
exklusiv gelockt; eine zweite Instanz auf demselben Verzeichnis wird abgelehnt.
Details: [ADR-001](ADR-001-multi-node-deferred.md).

Vor dem ersten Start `Inferno__PublicHost` auf den Namen/die IP setzen, die
Clients verwenden. Das Zertifikat wird beim ersten Start erzeugt und im Volume
`inferno-data` persistiert. Wird `PublicHost` später geändert, muss das
Zertifikat neu erzeugt werden (Verzeichnis `certificates` im Volume löschen).
Konten mit 2FA sind davon nicht betroffen; siehe [Zertifikate](#zertifikate).

Wichtig für Voice: Die veröffentlichten Ports müssen 1:1 bleiben
(`5443:5443/tcp`, `5444:5444/udp`), sonst zeigt das Voice-Ticket auf den
Container-Port 5444, der von außen nicht erreichbar wäre. Die
Ende-zu-Ende-Verschlüsselung der Gespräche benötigt keinen weiteren Port.

Ports im Compose-File:

```yaml
ports:
  - "5443:5443/tcp"
  - "5444:5444/udp"
```

## Reverse Proxy (optional)

Der Server kann TLS selbst terminieren. Wer ein CA-Zertifikat (z. B. Let's
Encrypt) nutzen möchte, kann einen Reverse Proxy davorschalten und den
Inferno-HTTPS-Listener deaktivieren oder intern weiterverwenden.

Caddy-Beispiel:

```caddyfile
inferno.example.com {
    reverse_proxy 127.0.0.1:5080 {
        header_up X-Real-IP {remote_host}
    }
}
```

Dafür in `appsettings.json`:

```json
{
  "Inferno": {
    "Http": { "BindAddress": "127.0.0.1", "Port": 5080 },
    "Https": { "Enabled": false },
    "PublicHost": "inferno.example.com",
    "Passkeys": {
      "RpId": "inferno.example.com",
      "Origin": "https://inferno.example.com"
    }
  }
}
```

Wichtig:

- UDP `5444` bleibt separat öffentlich erreichbar.
- Der Client pinnt beim ersten Verbinden den Schlüssel des
  Proxy-Zertifikats; vertraut das Betriebssystem dem Zertifikat, ohne
  Rückfrage.
- Der Proxy muss WebSockets für SignalR unterstützen.
- Inferno wertet `X-Real-IP` bzw. `X-Forwarded-For` für Rate-Limits nur aus,
  wenn die Verbindung von Loopback kommt oder aus einem Netz in
  `Inferno:RateLimits:TrustedProxies`. Läuft der Proxy auf demselben
  Host, den HTTP-Listener auf `127.0.0.1` belassen und Port `5080` nicht
  exponieren. Läuft er in einem eigenen Container, im Inferno-Container
  `Inferno__Http__BindAddress=0.0.0.0` setzen (5080 nicht auf dem Host
  veröffentlichen) und das Docker-Netz in `TrustedProxies` eintragen.
- In dieser Variante gibt es keinen Listener auf `5443`: In der Firewall statt
  dessen TCP `443` (und für die Zertifikatsausstellung meist `80`) öffnen;
  UDP `5444` bleibt offen.

## Zertifikate

Self-Signed wird automatisch erzeugt:

```text
<data>/certificates/server-cert.pem
<data>/certificates/server-key.pem
```

Es gilt drei Jahre. 60 Tage vor dem Ablauf ersetzt der Server es durch ein
neues für **denselben Schlüssel** (beim Start und alle zwölf Stunden, ohne
Neustart); das Log meldet „Renewed the self-signed TLS certificate with the
same key“. Clients pinnen den öffentlichen Schlüssel (sein Code steht als
„Server key code“ im Log) und verbinden sich ohne Rückfrage weiter.
Für einen neuen `PublicHost` oder einen neuen Schlüssel die beiden
Dateien löschen, damit der Server beim nächsten Start ein neues Paar erzeugt;
die Clients müssen dem neuen Schlüssel dann einmal vertrauen.

Um ein echtes Zertifikat zu verwenden, Server stoppen, die beiden Dateien durch
passende PEM-Dateien ersetzen (Zertifikat und Key als PKCS#8-PEM) und neu
starten. Aus `server-cert.pem` lädt der Server nur das **erste** Zertifikat;
Zwischenzertifikate in der Datei sendet er nicht mit. Ob Clients die Kette
dann trotzdem prüfen können, hängt davon ab, ob .NET sie auf dem Server selbst
aufbaut. Für Zertifikate einer öffentlichen CA ist deshalb ein Reverse Proxy
(siehe oben) der verlässliche Weg; prüfen lässt sich die ausgelieferte Kette
mit `openssl s_client -connect <host>:5443 -showcerts`. Ein Zertifikat, dem das Betriebssystem des Clients für den
Hostnamen vertraut (öffentliche CA, z. B. Let's Encrypt), übernimmt der Client
automatisch als neuen Pin, auch bei jeder späteren Erneuerung. Bei einem
selbstsignierten Zertifikat bleibt der Schlüssel strikt gepinnt: Nach einem
Schlüsseltausch zeigt die Anmeldung beide Fingerprints; nach dem Abgleich
mit dem Betreiber „Neuem Schlüssel vertrauen“ wählen. Ein eingesetztes
Zertifikat erneuert der Server nie selbst.

Das TLS-Zertifikat lässt sich jederzeit austauschen. Der Key-Ring unter
`keys/`, der die gespeicherten 2FA-Geheimnisse schützt, hat ein eigenes
Zertifikat (`secrets/keyring-cert.pem`, `secrets/keyring-key.pem`) und hängt
nicht am TLS-Zertifikat. `keys/` und `secrets/` gehören zusammen: Fehlt eines von beiden (z. B. nach
einer unvollständigen Wiederherstellung), kann der Server Authenticator-Codes
nicht mehr prüfen. Betroffene Konten melden sich dann mit einem Recovery-Code
an und richten die 2FA neu ein, oder ein Admin setzt sie zurück.

## Passwort eines Kontos zurücksetzen

Normalerweise setzt ein Admin in der Serververwaltung ein temporäres Passwort.
Ist der einzige Admin ausgesperrt, hilft der Betreiber auf dem Server:

```bash
sudo systemctl stop inferno
cd /opt/inferno
sudo -u inferno env Inferno__DataDirectory=/var/lib/inferno \
  ./Inferno.Server --reset-password admin
# optional zusätzlich: --reset-2fa
sudo systemctl start inferno
```

Den Befehl aus `/opt/inferno` starten: Inferno liest seine Konfiguration aus
dem Arbeitsverzeichnis.

Ein Reset (hier wie in der Serververwaltung) beendet alle Sitzungen des Kontos
und entfernt seine Passkeys: Wer das Passwort nicht mehr kennt, soll auch
nicht über einen vielleicht fremden Passkey hineinkommen. Das Konto fügt
seine Passkeys nach der Anmeldung neu hinzu.

Der Befehl gibt das temporäre Passwort aus, beendet alle Sitzungen des Kontos
und verlangt nach der Anmeldung ein neues Passwort. Läuft der Server noch,
bricht er wegen der Instanzsperre des Datenverzeichnisses ab.

## Backup

**Automatisch (Standard):** Der Server legt alle 24 Stunden im laufenden
Betrieb einen konsistenten Snapshot der Datenbank unter
`<DataDirectory>/backups/inferno-<Zeitstempel>.db` an und behält die letzten
sieben (`Inferno:Backup`, siehe [CONFIGURATION.md](CONFIGURATION.md)). Mit
`Inferno:Backup:Directory` lassen sich die Snapshots auf eine andere Platte
legen; in der Serververwaltung (Wartung) kann ein Admin sofort sichern. Die
Snapshots enthalten nur die Datenbank – `secrets/`, `keys/` und `attachments/`
gehören zusätzlich in ein Datei-Backup (das Verzeichnis `backups/` am besten
gleich mit).

**Manuell** bei gestopptem Server, für ein vollständiges, konsistentes Backup:

```bash
systemctl stop inferno
sqlite3 /var/lib/inferno/inferno.db ".backup '/backup/inferno-$(date +%F).db'"
tar -C /var/lib/inferno -czf /backup/inferno-files-$(date +%F).tar.gz certificates secrets keys attachments
systemctl start inferno
```

`secrets/` enthält u. a. den JWT-Schlüssel, den Anhangs-Schlüsselring, den
Schlüssel für Recovery-Codes, das Key-Ring-Zertifikat und die Netze, aus denen
sich Konten angemeldet haben (für das Login-Limit, nur als Hashes); ohne ihn sind
bestehende 2FA-Recovery-Codes, Authenticator-Geheimnisse und verschlüsselte
Anhänge nicht mehr nutzbar. Ihn deshalb immer zusammen mit der Datenbank
sichern. `attachments/` enthält die hochgeladenen Dateien selbst; ohne sie
zeigt der Verlauf nach einer Wiederherstellung Anhänge, die sich nicht mehr
herunterladen lassen.

Die `.db-wal`/`.db-shm`-Dateien gehören zur laufenden SQLite-Datenbank; für
Hot-Backups `sqlite3 .backup` oder das Volume-Snapshot-Verfahren des Hosts
verwenden.

### Anhangsschlüssel sichern und wiederherstellen

Ohne `secrets/attachments.key*` sind verschlüsselte Anhänge unlesbar. Zwei
Wege sichern die Schlüssel zusätzlich, beide mit einer Passphrase
(mindestens 10 Zeichen; PBKDF2-HMAC-SHA256 mit 600.000 Iterationen und
AES-256-GCM):

**Automatisch:** Mit `Inferno:Attachments:KeyBackupPassphrase` (z. B. als
Umgebungsvariable `Inferno__Attachments__KeyBackupPassphrase`, nicht im
Datenverzeichnis) hält der Server eine verschlüsselte Kopie unter
`attachments/key-backup/` aktuell, auch nach jeder Rotation. Jede Kopie der
Anhänge enthält damit, was zum Lesen nötig ist. Fehlen beim Start die
Schlüsseldateien, stellt der Server sie aus dieser Kopie wieder her. Lässt
sie sich nicht öffnen (Passphrase fehlt oder falsch), startet er nicht,
statt einen neuen Schlüssel anzulegen, mit dem die vorhandenen Anhänge
unlesbar blieben.

**Manuell** bei gestopptem Server; die Passphrase kommt aus
`INFERNO_KEY_BACKUP_PASSPHRASE`, aus der Konfiguration oder einer Abfrage:

```bash
sudo systemctl stop inferno
sudo install -d -o inferno -g inferno -m 700 /backup/inferno-keys
cd /opt/inferno
sudo -u inferno env Inferno__DataDirectory=/var/lib/inferno \
  ./Inferno.Server --export-attachment-keys /backup/inferno-keys/inferno-attachment-keys.inferno-attachment-keys
sudo systemctl start inferno
```

Der Export läuft als Benutzer `inferno`; das Zielverzeichnis muss für ihn
beschreibbar sein.

Ein Export muss nach jeder Rotation wiederholt werden. Wiederherstellen mit
`--import-attachment-keys <datei>`: Fehlen die Schlüsseldateien, wird der
Key-Ring so übernommen, wie er gesichert wurde. Hat der Server inzwischen
einen neuen Schlüssel angelegt, bleibt dieser aktuell, und die Schlüssel aus
dem Backup kommen nur zum Entschlüsseln hinzu (`attachments.key.archive`).
Datei bzw. Kopie und Passphrase getrennt aufbewahren: Zusammen entschlüsseln
sie alle gespeicherten Anhänge.

## Updates

```bash
systemctl stop inferno
# neue Binaries nach /opt/inferno kopieren
systemctl start inferno
```

Bis 1.0 baut Inferno keine Datenbank um. Verlangt ein Update einen
Neuanfang, startet der Server nicht und nennt im Log `--reset-data`; das
verschiebt die alten Daten in einen Unterordner des Datenverzeichnisses,
ohne etwas zu löschen (siehe
[SELF-HOSTING.md](SELF-HOSTING.md#datenbank-wiederherstellen)). Server und
Apps müssen dieselbe Protokollversion sprechen; die App sagt sonst vor dem
Anmelden, welche Seite zu aktualisieren ist. Was eine Version beim Update
verlangt, steht im [CHANGELOG](../CHANGELOG.md) jeweils unter „Hinweise zum
Update“.
