# Inferno selbst hosten – Einsteigeranleitung

Diese Anleitung führt dich von einem frischen Linux-Server bis zum ersten
Inferno-Login. Sie ist für Leute geschrieben, die noch nicht viel mit
Serveradministration gemacht haben. Du brauchst keine Programmierkenntnisse.

Wenn du nur mit Freunden im selben Netzwerk chatten willst, kannst du den
Server auch auf einem Heim-PC starten. Für Voice über das Internet ist ein
kleiner VPS mit öffentlicher IP-Adresse am zuverlässigsten.

## Was du brauchst

- Einen **Linux-VPS** (empfohlen: Ubuntu 24.04 oder Debian 12, x86_64)
  mit mindestens **1 GB RAM** und **5 GB freiem Speicher**
- **SSH-Zugang** oder eine Server-Konsole deines Hosters
- Optional: eine **Domain**, z. B. `chat.deine-domain.de`
- Die Inferno-Release-Datei für Linux: `Inferno-<version>-linux-x64.tar.gz`
  (`<version>` steht in dieser Anleitung für die Versionsnummer im
  Dateinamen; ersetze es in den Befehlen durch diese Nummer)
- Einen Inferno-Client für Windows, Linux oder macOS

Wichtig: Ein klassisches **Shared Webhosting** reicht nicht. Inferno braucht
einen dauerhaft laufenden Prozess, einen eigenen TCP-Port **5443**, einen
UDP-Port **5444** und ein beschreibbares Datenverzeichnis.

## Die drei wichtigen Ports

| Port | Zweck | Öffentlich? |
| --- | --- | --- |
| `5443/tcp` | HTTPS und Echtzeit-Chat (SignalR) | Ja |
| `5444/udp` | Voice-Relay | Ja |
| `5080/tcp` | Interner HTTP-Port, z. B. für Reverse Proxy | **Nein**, nur Loopback |

Wenn dein Hoster zusätzlich eine Firewall oder „Security Group“ hat, müssen
`5443/tcp` und `5444/udp` auch dort freigegeben werden. Die Firewall auf dem
Server allein reicht nicht.

## Schritt 1: Mit dem Server verbinden

Ersetze `SERVER_IP` durch die IP-Adresse deines Servers:

```bash
ssh root@SERVER_IP
```

Wenn du einen normalen Benutzer mit `sudo` verwendest, funktionieren die
folgenden Befehle genauso – stelle dann einfach `sudo` voran. Bei den meisten
VPS-Anbietern bekommst du zunächst den Benutzer `root`.

## Schritt 2: System aktualisieren

```bash
apt update
apt full-upgrade -y
apt install -y curl tar ufw
```

Bei Debian/Ubuntu kann `ufw` bereits installiert sein. Das ist kein Problem.

## Schritt 3: Eigenen Benutzer und Verzeichnisse anlegen

Inferno soll nicht als `root` laufen. Lege deshalb einen Systembenutzer an:

```bash
useradd --system --user-group \
  --home-dir /var/lib/inferno \
  --shell /usr/sbin/nologin \
  inferno

mkdir -p /opt/inferno /var/lib/inferno
chown -R inferno:inferno /var/lib/inferno
```

- `/opt/inferno` enthält später das Programm.
- `/var/lib/inferno` enthält Datenbank, Zertifikate, Schlüssel und Anhänge.

Das Datenverzeichnis bleibt bei Updates erhalten. Das ist wichtig.

## Schritt 4: Release-Datei hochladen

Lade die Linux-Datei von deinem Rechner auf den Server. Auf deinem **eigenen
Rechner** (nicht auf dem Server) ausführen:

```bash
scp Inferno-<version>-linux-x64.tar.gz root@SERVER_IP:/tmp/
```

Wenn du WinSCP, FileZilla oder die Dateiverwaltung deines Hosters verwendest,
kannst du die Datei auch nach `/tmp/` hochladen.

Auf dem Server:

```bash
cd /tmp
tar -xzf Inferno-<version>-linux-x64.tar.gz
ls Inferno-<version>-linux-x64
```

Du solltest die Ordner `client`, `server` und `deploy` sehen.

## Schritt 5: Serverdateien installieren

```bash
cp -a /tmp/Inferno-<version>-linux-x64/server/. /opt/inferno/
chown -R root:root /opt/inferno
chmod +x /opt/inferno/Inferno.Server
```

`Inferno.Server` ist die startbare Datei. Der komplette Ordner wird benötigt,
nicht nur diese eine Datei.

## Schritt 6: Konfiguration vorbereiten

Kopiere die Beispielkonfiguration:

```bash
cp /tmp/Inferno-<version>-linux-x64/deploy/appsettings.Production.json \
  /opt/inferno/appsettings.Production.json

nano /opt/inferno/appsettings.Production.json
```

Passe mindestens diese Werte an:

```json
{
  "Inferno": {
    "DataDirectory": "/var/lib/inferno",
    "PublicHost": "chat.deine-domain.de"
  }
}
```

- `DataDirectory` muss `/var/lib/inferno` bleiben, wenn du die systemd-Vorlage
  verwendest.
- `PublicHost` ist der Name oder die IP, die deine Mitspieler im Client
  eingeben. Am einfachsten nimmst du zunächst die öffentliche IP des Servers.
- Wenn du eine Domain verwendest, trage diese ein. Das TLS-Zertifikat wird beim
  ersten Start dafür erzeugt.
- Wenn du Passkeys später nutzen willst, müssen `Passkeys:RpId` und
  `Passkeys:Origin` zur tatsächlich verwendeten Adresse passen. Für den ersten
  Start mit einer IP kannst du Passkeys notfalls deaktivieren.

Speichern in `nano`: `Strg+O`, `Enter`, dann `Strg+X`.

## Schritt 7: systemd-Dienst einrichten

Kopiere die Vorlage:

```bash
cp /tmp/Inferno-<version>-linux-x64/deploy/inferno.service \
  /etc/systemd/system/inferno.service

nano /etc/systemd/system/inferno.service
```

`PublicHost` hast du in Schritt 6 in der `appsettings.Production.json`
eingetragen; in der Vorlage ist die entsprechende Zeile deshalb
auskommentiert. Lass sie so: Eine `Environment=`-Zeile im Dienst hätte Vorrang
vor der Datei, und zwei Stellen mit unterschiedlichen Werten sind eine
häufige Fehlerquelle.

Prüfe, dass diese Zeile vorhanden ist:

```ini
ExecStart=/opt/inferno/Inferno.Server
```

Dann den Dienst aktivieren:

```bash
systemctl daemon-reload
systemctl enable --now inferno
systemctl status inferno
```

Mit `q` verlässt du die Statusanzeige wieder.

## Schritt 8: Firewall öffnen

```bash
ufw allow OpenSSH
ufw allow 5443/tcp
ufw allow 5444/udp
ufw enable
ufw status
```

`5080` wird **nicht** geöffnet.

Falls dein Hoster eine eigene Firewall hat, öffne dort ebenfalls `5443/tcp`
und `5444/udp`.

## Schritt 9: Prüfen, ob der Server läuft

```bash
curl -k https://127.0.0.1:5443/healthz
curl -k https://127.0.0.1:5443/readyz
```

Erwartete Antworten:

```json
{"status":"ok"}
{"status":"ready"}
```

Logs ansehen:

```bash
journalctl -u inferno -f
```

Im Log steht unter anderem der Schlüsselcode des Servers
(`Server key code`, acht Vierergruppen): Ihn zeigt die App, wenn sie dich
fragt, ob sie dem Server vertrauen soll. Mit `Strg+C` beendest du die Live-Logs.

Solange es noch kein Konto gibt, steht dort außerdem der **Setup-Code** für
das erste Konto:

```text
No account yet. Setup code for the first account, which becomes the administrator: XXXX-XXXX-XXXX-XXXX
```

Nur mit ihm lässt sich das erste Konto anlegen. Bei jedem Neustart vor dem
ersten Konto gibt es einen neuen Code; es gilt immer der letzte.
Wiederfinden lässt er sich im Log oder in der Datei `setup-code.txt` im
Datenverzeichnis, die nur das Konto des Servers lesen kann und die mit dem
ersten Konto verschwindet:

```bash
journalctl -u inferno | grep "Setup code"
sudo cat /var/lib/inferno/setup-code.txt
```

Ports prüfen:

```bash
ss -lntup | grep -E '5443|5444|5080'
```

## Schritt 10: Client starten und ersten Admin anlegen

### Windows

1. `Inferno-<version>-win-x64.zip` entpacken.
2. Im Ordner `client` die Datei `Inferno.Client.exe` starten.
3. Als Serveradresse eintragen:
   - mit Domain: `https://chat.deine-domain.de:5443`
   - ohne Domain: `https://203.0.113.10:5443`
4. Die App zeigt den Schlüsselcode des Servers und fragt, ob sie dem
   Server vertrauen soll. Vergleiche ihn mit `Server key code` aus
   Schritt 9 und klicke dann auf **„Vertrauen“**.
5. Auf **„Konto erstellen“** wechseln (bei einem neuen Server tut die App
   das selbst), den Setup-Code aus Schritt 9 eintragen und das erste Konto
   anlegen.

Das erste Konto wird automatisch **Administrator**. Danach gilt der
Setup-Code nicht mehr.

Windows zeigt bei nicht signierten Programmen möglicherweise einen
SmartScreen-Hinweis. Das Release ist derzeit nicht signiert.

### Linux

```bash
tar -xzf Inferno-<version>-linux-x64.tar.gz
cd Inferno-<version>-linux-x64/client
./Inferno.Client
```

Falls die Datei nicht startbar ist:

```bash
chmod +x Inferno.Client
./Inferno.Client
```

### macOS

Das Archiv enthält den Client als `Inferno.app` (Intel: `macos-x64`):

```bash
tar -xzf Inferno-<version>-macos-arm64.tar.gz
open Inferno-<version>-macos-arm64/Inferno.app
```

Die App ist nicht signiert: Beim ersten Start verlangt Gatekeeper eine
Freigabe (Systemeinstellungen → Datenschutz & Sicherheit). Am besten liegt
sie unter „Programme“; von dort aus öffnet macOS auch `inferno:`-Links mit
ihr.

Weitere Accounts einladen:

1. Als Admin anmelden.
2. Das Kronen-Symbol oben öffnen.
3. Unter **Einladungen** auf **„Einladung erstellen“** klicken.
4. **„Einladung kopieren“** und die Zeile an die nächste Person schicken.
   Mit der Android-App kann sie stattdessen den QR-Code scannen.

Die Einladung ist eine Zeile wie `INFERNO:J:…`. Wer sie in das Serverfeld
der Anmeldung einfügt, bekommt Adresse, Einladungscode und den Schlüssel des
Servers auf einmal; die Frage nach dem Vertrauen entfällt. Sie wird nur
direkt nach dem Erstellen angezeigt.

Die Zeile ist zugleich ein `inferno:`-Link. Die Apps melden das Schema beim
System an (Windows und Linux beim Start der App für den angemeldeten
Benutzer, macOS über `Inferno.app`, Android und iOS bei der Installation).
Ein Klick auf die Zeile, wo ein Programm sie als Link anzeigt, oder der
QR-Code, mit der Kamera-App des Telefons gescannt, öffnet Inferno mit
allem ausgefüllt; das Konto legt die Person danach selbst an. Ist die App
schon angemeldet, sagt sie, dass es derselbe Server ist, oder bietet an,
sich abzumelden, um der Einladung zu folgen.

Die Standardkonfiguration lässt keine offene Registrierung zu. Das ist
beabsichtigt.

## Optional: Domain und „normales“ HTTPS auf Port 443

Der direkte Weg über `https://deine-domain:5443` funktioniert sofort, verwendet
aber ein selbstsigniertes Zertifikat. Wenn du bereits einen Reverse Proxy wie
Caddy verwendest, kannst du Inferno auf Port 443 veröffentlichen.

Dann gilt:

- Inferno lauscht intern auf `127.0.0.1:5080`.
- Caddy terminiert TLS auf `443`.
- `Inferno__Https__Enabled=false` setzen.
- `Inferno__PublicHost` auf deine Domain setzen.
- `Passkeys:Origin` auf `https://chat.deine-domain.de` setzen.
- **UDP 5444 muss trotzdem direkt erreichbar bleiben.**
- In der Firewall `ufw allow 80/tcp` und `ufw allow 443/tcp` freigeben (Port
  80 braucht Caddy meist für das Let's-Encrypt-Zertifikat); TCP `5443` wird
  in dieser Variante nicht mehr gebraucht.

Beispiel für Caddy:

```caddyfile
chat.deine-domain.de {
    reverse_proxy 127.0.0.1:5080 {
        header_up X-Real-IP {remote_host}
    }
}
```

Ein HTTP-Reverse-Proxy kann Voice nicht übernehmen. Voice bleibt immer der
UDP-Port `5444`.

## Optional: Docker

Wenn du Docker lieber verwendest und den Quellcode auf dem Server hast:

```bash
docker compose up -d --build
docker compose logs -f inferno
```

Fingerprint und Setup-Code zeigt `docker compose logs` wie in Schritt 9. Das
Compose-File veröffentlicht `5443/tcp` und `5444/udp` und legt die Daten im
Volume `inferno-data` ab. Für Docker brauchst du kein separates .NET auf dem
Host. Details stehen in [`DEPLOYMENT.md`](DEPLOYMENT.md).

## Updates einspielen

Vor jedem Update eine Sicherung machen (siehe unten), dann:

```bash
systemctl stop inferno

# Deine Konfiguration liegt im Programmordner – vor dem Leeren sichern
cp /opt/inferno/appsettings.Production.json /root/appsettings.Production.json
rm -rf /opt/inferno/*

# Neue Release-Datei entpacken
cd /tmp
tar -xzf Inferno-<neue-version>-linux-x64.tar.gz
cp -a Inferno-<neue-version>-linux-x64/server/. /opt/inferno/
cp /root/appsettings.Production.json /opt/inferno/appsettings.Production.json
chown -R root:root /opt/inferno
chmod +x /opt/inferno/Inferno.Server

systemctl start inferno
systemctl status inferno
```

Das Datenverzeichnis `/var/lib/inferno` bleibt unangetastet. Deshalb bleiben
Konten, Nachrichten, Zertifikate und Anhänge erhalten. Ohne das Zurückkopieren
der `appsettings.Production.json` gingen dagegen alle dort gesetzten Werte
verloren (`PublicHost`, Reverse-Proxy-Einstellungen, Passkeys, Limits,
Aufbewahrung).

## Backup

Der Server sichert die Datenbank täglich im laufenden Betrieb unter
`/var/lib/inferno/backups` (siehe [DEPLOYMENT.md](DEPLOYMENT.md#backup)); das
Datei-Backup unten bleibt trotzdem nötig, weil es auch Schlüssel und Anhänge
enthält.

Das komplette Datenverzeichnis sichern:

```bash
systemctl stop inferno
tar -czf /root/inferno-backup-$(date +%F).tar.gz \
  -C /var/lib inferno
systemctl start inferno
```

Das Backup enthält auch geheime Schlüssel. Bewahre es sicher auf und gib es
nicht weiter. Besonders wichtig:

- SQLite-Datenbank
- TLS-Zertifikat und privater Schlüssel
- JWT-Schlüssel
- Attachment-Verschlüsselungsschlüssel
- Key-Ring (`keys/`) samt Key-Ring-Zertifikat (`secrets/keyring-*.pem`) für
  die gespeicherten 2FA-Geheimnisse
- verschlüsselte Anhänge

### Datenbank wiederherstellen

Zurückgespielt wird immer eine ganze Datenbankdatei: ein automatischer
Snapshot (`backups/inferno-<Zeitstempel>.db`) oder die Datei aus einem
Datei-Backup derselben Inferno-Version. Was seit diesem Stand geschrieben wurde, ist danach weg;
Anhänge, die seither hochgeladen wurden, bleiben als unbenutzte Dateien
liegen.

```bash
systemctl stop inferno
cd /var/lib/inferno

# Den jetzigen Stand aufheben, nicht löschen
mkdir -p /root/inferno-vor-wiederherstellung
mv inferno.db inferno.db-wal inferno.db-shm /root/inferno-vor-wiederherstellung/ 2>/dev/null

# Snapshot an die Stelle der Datenbank setzen
cp backups/inferno-<Zeitstempel>.db inferno.db
chown inferno:inferno inferno.db
chmod 600 inferno.db

systemctl start inferno
journalctl -u inferno -n 30
```

Die beiden Dateien `inferno.db-wal` und `inferno.db-shm` gehören zum alten
Stand und dürfen nicht neben der zurückgespielten Datenbank liegen bleiben.

**Updates bis 1.0:** Inferno baut keine Datenbank um. Startet der Server
nach einem Update nicht und nennt `--reset-data`, verlangt die neue Version
einen Neuanfang: Einmal mit `--reset-data` starten (als Dienstnutzer, bei
gestopptem Dienst) schiebt Datenbank, Anhänge, Snapshots und gemerkte
Anmeldenetze nach `reset-<Zeitstempel>/` im Datenverzeichnis; gelöscht wird
nichts. Der Server behält sein Zertifikat, die Apps vertrauen ihm also
weiter; Konten und Räume werden neu angelegt, das erste Konto wieder mit dem
Setup-Code aus dem Log. Wer zurück will, legt die vorige Version wieder nach
`/opt/inferno` und die Dateien aus `reset-<Zeitstempel>/` an ihren Platz.

**Auf einem neuen Rechner:** das Datenverzeichnis aus dem Datei-Backup
einspielen (`secrets/`, `keys/`, `certificates/`, `attachments/`), einen
Snapshot als `inferno.db` dazulegen, Besitzer und Rechte setzen wie bei der
Installation, starten. Ohne `secrets/` und `keys/` lassen sich Anhänge,
Authenticator-Geheimnisse und Recovery-Codes nicht mehr lesen, und alle
Geräte müssen sich neu anmelden.

Danach in einem Client prüfen: anmelden, einen Raum öffnen, einen älteren
Anhang herunterladen. Ende-zu-Ende-verschlüsselte Nachrichten liegen auch im
Snapshot nur verschlüsselt; lesen können sie weiterhin nur die Geräte der
Mitglieder.

Wenn `secrets/attachments.key` verloren geht, sind bereits verschlüsselte
Anhänge nicht mehr lesbar – es sei denn, es gibt ein Schlüssel-Backup. Am
einfachsten ist `Inferno__Attachments__KeyBackupPassphrase` in der
Dienstkonfiguration: Dann legt der Server selbst eine verschlüsselte Kopie
bei den Anhängen ab und stellt die Schlüssel daraus wieder her. Details und
den manuellen Export stehen in
[DEPLOYMENT.md](DEPLOYMENT.md#anhangsschlüssel-sichern-und-wiederherstellen).

## Sicherheits-Checkliste

- [ ] Starke, einzigartige Admin-Passwörter verwenden
- [ ] Registrierung geschlossen lassen und Einladungscodes nutzen
- [ ] `5080` nicht aus dem Internet erreichbar machen
- [ ] Nur `5443/tcp` und `5444/udp` öffnen
- [ ] SSH möglichst nur mit Schlüssel, nicht mit Passwort
- [ ] Systemupdates regelmäßig einspielen
- [ ] Backups des Datenverzeichnisses anlegen
- [ ] `PublicHost` vor dem ersten Start korrekt setzen
- [ ] Inferno nicht als `root` betreiben

## Wenn etwas nicht funktioniert

### Der Dienst startet nicht

```bash
systemctl status inferno
journalctl -u inferno -n 100 --no-pager
```

Häufige Ursachen:

- `Permission denied`: `/var/lib/inferno` gehört nicht dem Benutzer `inferno`.
- `203/EXEC`: `Inferno.Server` ist nicht ausführbar → `chmod +x` ausführen.
- `Address already in use`: Ein anderer Prozess belegt bereits einen Port.

### Der Client kann keine Verbindung aufbauen

- Ist der Dienst aktiv?
- Ist `5443/tcp` in der Server- und Hoster-Firewall offen?
- Stimmt die Adresse im Client?
- Läuft der Server wirklich auf `0.0.0.0:5443`?

```bash
ss -lntp | grep 5443
```

### Voice funktioniert nicht

- Ist `5444/udp` in der Firewall und beim Hoster offen?
- Ist die öffentliche IP im Client erreichbar?
- Wird der UDP-Port durch NAT/Router korrekt weitergeleitet?
- Ein HTTP-Reverse-Proxy reicht für Voice **nicht** aus.

### Das TLS-Zertifikat wird nicht akzeptiert

- Die Adresse muss mit `https://` beginnen; `http://` lehnt die App ab.
- Beim ersten Verbinden fragt die App, ob sie dem Serverschlüssel vertrauen
  soll. Erst nach **„Vertrauen“** verbindet sie sich; mit einer Einladung
  entfällt die Frage. Unter einer neuen Adresse fragt sie wie bei einem
  neuen Server.
- Hast du ein neues Zertifikat mit neuem Schlüssel erzeugt, warnt die App und
  zeigt den alten und den neuen Schlüsselcode. Stimmt der neue mit
  `Server key code` im Log überein, wähle
  **„Neuem Schlüssel vertrauen“**.
- Mit einer Domain und einem richtigen Zertifikat (z. B. Caddy) entfällt
  diese Frage.

## Und Windows als Server?

Der Inferno-Server kann auch als Windows-Anwendung laufen:

1. `Inferno-<version>-win-x64.zip` entpacken.
2. **Vor dem ersten Start** die Umgebungsvariablen `Inferno__DataDirectory`
   und `Inferno__PublicHost` setzen (als Systemvariablen). Später gesetzt,
   legt der Server ein neues, leeres Datenverzeichnis an, und das bereits
   erzeugte Zertifikat enthält den Namen nicht.
3. `server\Inferno.Server.exe` starten.
4. TCP `5443` und UDP `5444` in der Windows-Firewall freigeben.
5. Für Dauerbetrieb den Server als Windows-Dienst einrichten, siehe
   [DEPLOYMENT.md](DEPLOYMENT.md#windows-dienst). Als Dienst liest er seine
   Konfiguration aus der `appsettings.Production.json` neben
   `Inferno.Server.exe`. Unter Windows ist das noch nicht ausprobiert.

Für Einsteiger ist der Linux-Weg mit systemd besser dokumentiert und
reproduzierbarer. Das Windows-Paket ist self-contained und benötigt keine
separate .NET-Installation.
