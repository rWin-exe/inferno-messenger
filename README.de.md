<p align="center">
  <a href="README.md">English</a> · <strong>Deutsch</strong>
</p>

<p align="center">
  <img src="docs/inferno-logo.png" width="144" alt="Inferno-Logo" />
</p>

<h1 align="center">Inferno</h1>

<p align="center">
  <strong>Dein Server. Deine Crew. Keiner hört mit.</strong><br/>
  Selbst gehosteter Messenger für Voice und Chat – für Freundeskreise, Gaming-Crews und Clans.
</p>

<p align="center">
  <img alt=".NET 10" src="https://img.shields.io/badge/.NET-10.0-512BD4?style=flat-square&logo=dotnet&logoColor=white" />
  <img alt="Avalonia 12.2" src="https://img.shields.io/badge/Avalonia-12.2-8B44AC?style=flat-square" />
  <img alt="Voice: Opus 48 kHz" src="https://img.shields.io/badge/Voice-Opus%2048%20kHz-F2A65A?style=flat-square" />
  <img alt="Plattformen: Linux, Windows, macOS, Android, iOS" src="https://img.shields.io/badge/Plattformen-Linux%20%C2%B7%20Windows%20%C2%B7%20macOS%20%C2%B7%20Android%20%C2%B7%20iOS-3B4252?style=flat-square" />
  <img alt="Lizenz: MPL 2.0" src="https://img.shields.io/badge/Lizenz-MPL_2.0-6EE7A8?style=flat-square" />
</p>

<p align="center">
  <a href="#schnellstart">Schnellstart</a> ·
  <a href="#plattformen-und-download">Download</a> ·
  <a href="#funktionen">Funktionen</a> ·
  <a href="#server-betreiben">Server betreiben</a> ·
  <a href="#sicherheit">Sicherheit</a> ·
  <a href="docs/README.md">Dokumentation</a> ·
  <a href="CHANGELOG.md">Changelog</a>
</p>

> [!NOTE]
> **Vorabversion:** Inferno ist in Entwicklung. Releases tragen Versionsnummern
> `0.x` und sind noch nicht als stabile Produktionsversionen gedacht. Dieses
> README beschreibt den Stand von `main`; was nach dem letzten Release dazukommt,
> steht im [CHANGELOG](CHANGELOG.md) unter „Unveröffentlicht“.

Inferno ist kein weiterer Server-Baukasten: **Jeder Raum ist Chat und Voice
zugleich.** Du kommst rein, siehst, wer da ist, und redest los – ohne getrennte
Text- und Sprachkanäle, Rollen-Dschungel oder sieben Klicks bis zum Mikro.

Eure Crew betreibt den Server selbst – als Konsolenprogramm, systemd-Dienst
oder Docker-Container auf eurer eigenen Maschine. Apps gibt es für Linux,
Windows, macOS, Android und iOS. Flüstern, private Räume, Voice und
Bildschirm teilen sind Ende-zu-Ende-verschlüsselt: Der Server kann weder
mitlesen noch mithören.

![Inferno: ein Raum mit Chat und Voice](docs/screenshots/voice.png)

## Warum Inferno?

- **Voice first:** Opus mit 20-ms-Frames über ein schlankes UDP-Relay auf
  eurem Server, ein Jitter-Puffer, der kurze Paketverluste überbrückt, und
  Push-to-Talk – auf Windows, Linux (X11) und Android (Lautstärketaste) auch
  global, während ein Spiel im Vordergrund läuft.
- **Ein Raum für Chat und Voice:** kein Hin und Her zwischen Text- und
  Sprachkanälen.
- **Privat bleibt privat:** Flüstern und private Räume sind immer
  Ende-zu-Ende-verschlüsselt, samt Anhängen und Reaktionen; Voice und
  Bildschirm teilen in jedem Raum. Öffentliche Räume sind nicht
  Ende-zu-Ende-verschlüsselt, dort liest jedes Mitglied des Servers mit –
  die App zeigt das an.
- **Moderation, die schützt:** Rollen, Mute, Kick und Ban setzt der Server
  durch, nicht nur die App.
- **Dein Server:** keine Cloud, kein Tracking, keine Werbung. Alle Daten liegen
  in einer SQLite-Datenbank auf deiner Maschine.

## Funktionen

### Chat

- Räume und Flüstern (1:1) mit Verlauf, Live-Zustellung, Tippanzeige,
  Bearbeiten und Löschen
- Antworten mit Vorschau, Zitate, acht Emoji-Reaktionen, vollständiger
  Emoji-Picker mit Hauttönen, Entwürfe pro Unterhaltung
- Anhänge: standardmäßig bis zu 8 Dateien pro Nachricht und 25 MB pro Datei
  (konfigurierbar), per Dateiauswahl, Drag & Drop oder Zwischenablage, mit
  Bildvorschau
- Private Räume mit Einladungscode oder direkter Einladung, Mitgliederliste
  und Code-Rotation; wer mit dem Code beitritt, liest sofort mit, und wen
  der Server ohne Code hinzufügt, bekommt nichts (den Code kennt nur die App
  des Besitzers, die Mitgliederliste signiert er)
- Kontakte mit Online-Status; Lesestände und Ungelesen-Zähler werden zwischen
  den Geräten eines Kontos abgeglichen
- Suche im Verlauf; Treffer öffnen die Nachricht im Kontext. Öffentliche
  Räume durchsucht der Server, Flüstern und private Räume die App auf dem
  Gerät, ohne dass der Suchbegriff es verlässt
- Nachrichten, die wegen eines Verbindungsabbruchs nicht ankamen, lassen sich
  erneut senden

### Voice und Bildschirm

- Opus 48 kHz mit 20-ms-Frames, Relay über den Server – keine
  Portweiterleitung bei den Clients nötig
- Voice-Aktivierung oder Push-to-Talk, Lautstärke pro Sprecher, Pegel- und
  Sprechanzeigen; Mute und Deafen sehen alle Teilnehmer
- Automatische Wiederverbindung, Live-Diagnose (RTT, Paketverlust, Jitter),
  lokaler Latenztest und optionales Mithören des eigenen Mikrofons
- Wechsel aufs zweite Gerät: Tritt dasselbe Konto woanders bei, übernimmt
  das neue Gerät die Sitzung
- **Gespräche immer Ende-zu-Ende-verschlüsselt** mit rotierenden
  Gruppenschlüsseln und Voice-Sicherheitsnummer; fehlt jemandem der
  Schlüssel, sehen das alle im Raum
- **Bildschirmfreigabe** im Gespräch, Ende-zu-Ende-verschlüsselt, mit 5, 10
  oder 15 fps: ganzer Bildschirm oder ein Fenster unter Windows und
  Linux/X11 (benötigt FFmpeg), außerdem auf Android und – solange die App im
  Vordergrund ist – auf iOS

### Sicherheit und Privatsphäre

- Nur HTTPS: TLS mit automatisch erzeugtem Zertifikat und Pinning des
  Serverschlüssels; einen selbstsignierten Schlüssel übernimmt der Client nur
  aus einer Einladung oder nach einer Rückfrage mit Fingerprint. Zertifikate
  einer öffentlichen CA erkennt er auch nach einer Erneuerung
- Argon2id-Passwörter, kurzlebige Access-Tokens und rotierende Refresh-Tokens
  mit Diebstahlerkennung
- Optionale Zwei-Faktor-Anmeldung (TOTP mit Recovery-Codes) und Passkeys
  (WebAuthn)
- Ende-zu-Ende-Verschlüsselung mit Geräteschlüsseln, Sicherheitsnummern und
  Gerätewiderruf; jede Schlüsselübergabe nutzt ECDH P-256 und ML-KEM-768
  zusammen (Schutz gegen späteres Entschlüsseln durch Quantencomputer), die
  Konto-Identität signiert mit ECDSA P-256 und ML-DSA-65
- Konto-Tresor: Jedes bestätigte Gerät liest den ganzen Verlauf; ein
  Wiederherstellungsschlüssel holt das Konto auf ein neues Gerät, wenn kein
  altes mehr da ist
- Anhänge serverseitig verschlüsselt (AES-256-GCM), optionaler ClamAV-Scan
- Rate-Limits pro Adresse, Konto und Verbindung

Mehr dazu unter [Sicherheit](#sicherheit).

### Verwaltung und Moderation

- Das erste Konto braucht den Setup-Code aus dem Serverlog und wird
  Administrator; danach ist die Registrierung nur mit Einladung möglich
  (umstellbar)
- Rollen Administrator, Moderator und Mitglied; Mute, Kick, Ban und ein
  Moderationsprotokoll mit Grund und Ablauf
- Räume anlegen und löschen, Einladungen mit Ablauf und Nutzungslimit (eine
  Zeile zum Einfügen oder ein QR-Code mit Adresse, Serverschlüssel und Code),
  Passwort-Reset für Mitglieder
- Datenbank-Backups im laufenden Betrieb (standardmäßig täglich), optionale
  Aufbewahrungsfristen für Nachrichten
- Sicherheitshinweise an alle Geräte eines Kontos, etwa bei einer neuen
  Anmeldung oder einem neuen Passkey; sie bleiben stehen, bis ein Gerät sie
  erledigt
- „Geräte und Anmeldungen“: alle Geräte und Anmeldungen eines Kontos in
  einer Liste; „Entfernen“ meldet ein Gerät sofort ab und widerruft seine
  Schlüssel

### Bedienung

- Dark, Light oder System, fünf Akzentfarben, drei Schriftgrößen
- Deutsche und englische Oberfläche
- Tastenkürzel, Kontextmenüs, Favoriten, stummschaltbare Räume und
  Unterhaltungen, „Alle als gelesen“
- Systembenachrichtigungen mit Klick zum Öffnen (Linux und Windows; macOS mit
  `terminal-notifier`), Benachrichtigungszentrum in der App, Tray-Modus
  während eines Voice-Gesprächs
- Barrierefreiheit: sichtbare Tastaturfokusse, Screenreader-Namen,
  reduzierte Bewegung

## Plattformen und Download

Fertige Pakete stehen unter
[GitHub Releases](https://github.com/rWin-exe/inferno-messenger/releases). Die
Desktop- und Server-Archive sind self-contained und brauchen keine
.NET-Installation; neben jeder Datei liegt eine `.sha256`-Prüfsumme.

| Plattform | Client | Server | Paket im Release |
| --- | --- | --- | --- |
| Linux x64 | Desktop | ✓ | `.tar.gz` |
| Windows x64 | Desktop | ✓ | `.zip` |
| macOS (Apple Silicon und Intel) | Desktop (`Inferno.app`), nicht signiert | ✓ | `.tar.gz` |
| FreeBSD x64 | – | experimentell | `.tar.gz` |
| Android 7.0 oder neuer | App | – | `.apk` |
| iOS 15 oder neuer | App, unsigniert | – | `.ipa` für AltStore |

- **Android:** Die APK liegt im Release; selbst bauen beschreibt
  [docs/ANDROID.md](docs/ANDROID.md).
- **iOS:** Die IPA lässt sich mit AltStore installieren, siehe
  [docs/IOS.md](docs/IOS.md) und [docs/ALTSTORE.md](docs/ALTSTORE.md). Dort
  steht auch die Adresse der AltStore-Quelle
  ([`altstore/source.json`](altstore/source.json)).

## Screenshots

| Anmeldung | Flüstern, verifiziert |
| --- | --- |
| ![Anmeldung](docs/screenshots/login.png) | ![Flüstern mit einem verifizierten Kontakt](docs/screenshots/whisper.png) |

| Privater Raum | Bildschirm teilen, auf dem Handy zusehen |
| --- | --- |
| ![Privater Raum mit verschlüsselten Nachrichten](docs/screenshots/private-room.png) | ![Anna teilt ihren Bildschirm, Bert sieht auf dem Handy zu](docs/screenshots/screen-share.png) |

**Auf dem Handy**

| Willkommen | Chats | Gespräch | Einstellungen |
| --- | --- | --- | --- |
| ![Willkommensseite der Handy-App](docs/screenshots/mobile-welcome.png) | ![Chatliste mit Räumen und Flüstern](docs/screenshots/mobile-chats.png) | ![Gespräch im privaten Raum mit einem Bild](docs/screenshots/mobile-chat.png) | ![Einstellungen als Liste](docs/screenshots/mobile-settings.png) |

<details>
<summary><strong>Weitere Screenshots</strong></summary>

| Sicherheitsnummer vergleichen | Neues Gerät bestätigen |
| --- | --- |
| ![Sicherheitsnummer mit QR-Code](docs/screenshots/safety-number.png) | ![Neues Gerät mit Zahlencode bestätigen](docs/screenshots/device-confirm.png) |

| Privaten Raum anlegen | Privaten Raum verwalten |
| --- | --- |
| ![Raumcode eines neuen privaten Raums](docs/screenshots/room-code.png) | ![Mitglieder und Zugang eines privaten Raums](docs/screenshots/private-room-manage.png) |

| Einladung mit QR-Code | Wiederherstellungsschlüssel |
| --- | --- |
| ![Einladung mit QR-Code](docs/screenshots/invite.png) | ![Wiederherstellungsschlüssel nach der Registrierung](docs/screenshots/recovery-key.png) |

| Serververwaltung mit Serverzustand | Einstellungen |
| --- | --- |
| ![Serververwaltung](docs/screenshots/admin.png) | ![Einstellungen: Darstellung](docs/screenshots/settings.png) |

| Helles Design | Bildvorschau |
| --- | --- |
| ![Helles Design](docs/screenshots/light.png) | ![Bildvorschau eines verschlüsselten Anhangs](docs/screenshots/attachment-preview.png) |

| Bildschirmfreigabe einrichten | Tastenkürzel (F1) |
| --- | --- |
| ![Bildschirmfreigabe einrichten](docs/screenshots/screen-share-setup.png) | ![Übersicht der Tastenkürzel](docs/screenshots/shortcuts.png) |

| Bildschirm ansehen auf dem Handy | |
| --- | --- |
| ![Geteilter Bildschirm auf dem Handy](docs/screenshots/mobile-screen-share.png) | |

</details>

## Schnellstart

### Aus dem Quellcode starten

**Voraussetzungen:** .NET 10 SDK (10.0.111 oder neuer, siehe `global.json`)
mit ASP.NET Core Runtime, ein Mikrofon und ein Ausgabegerät; unter Linux
ALSA, PulseAudio oder PipeWire.

```bash
dotnet restore Inferno.slnx

# Terminal 1 – Server
dotnet run --project src/Inferno.Server

# Terminal 2 – Desktop-Client
dotnet run --project src/Inferno.Client
```

Der Server lauscht standardmäßig auf:

| Zweck | Adresse |
| --- | --- |
| HTTPS für Clients (auch im LAN) | `https://0.0.0.0:5443` |
| HTTP nur lokal, z. B. für einen Reverse Proxy | `http://127.0.0.1:5080` |
| Voice | `0.0.0.0:5444/udp` |

### Erste Schritte

1. Beim ersten Start erzeugt der Server ein selbstsigniertes TLS-Zertifikat
   und schreibt den Schlüsselcode seines öffentlichen Schlüssels ins Log
   („Server key code“, acht Vierergruppen). Vor dem Ablauf erneuert er es selbst, mit
   demselben Schlüssel. Solange es kein Konto gibt, steht im Log auch ein
   Setup-Code („Setup code for the first account“), bei jedem Start ein
   neuer; dazu liegt er in `setup-code.txt` im Datenverzeichnis.
2. Beim ersten Verbinden zeigt der Client die Serveradresse und den
   Fingerprint und fragt einmal: **Vertrauen** oder **Abbrechen**. Stimmt der
   Fingerprint mit dem im Log überein, vertrauen. Inferno pinnt danach den
   Schlüssel dieses Servers; der Fingerprint steht in den Einstellungen unter
   **Verbindung**. Ein Zertifikat einer öffentlichen CA (z. B. Let's Encrypt)
   akzeptiert der Client ohne diese Frage.
3. Der Client erkennt einen frischen Server und wechselt in die Registrierung
   mit dem Feld **SETUP-CODE**. Wer den Code aus dem Log eingibt, legt das
   erste Konto an: **Es wird Administrator.** Danach ist die Registrierung
   nur mit Einladung möglich. Einladungen und Räume legen Admins über die
   Krone oben links an.
4. Für den Zugriff aus dem LAN die Firewall öffnen – TCP `5443` (HTTPS und
   SignalR) und UDP `5444` (Voice) – und im Client
   `https://<server-ip>:5443` eintragen. Der Client verbindet sich nur über
   HTTPS.
5. Weitere Mitglieder einladen: in der Serververwaltung unter **Einladungen**
   auf **Einladung erstellen**, dann **Einladung kopieren** und die Zeile
   (`INFERNO:J:…`) verschicken. Eingefügt in das Serverfeld der Anmeldung,
   trägt sie Adresse, Serverschlüssel und Einladungscode ein; die Frage nach
   dem Vertrauen entfällt. Die Zeile ist auch ein Link: Ein Klick darauf
   (wo das Programm sie als Link zeigt) oder der QR-Code, mit der Kamera des
   Telefons gescannt, öffnet Inferno mit allem ausgefüllt. Das Konto legt
   man danach selbst an; wer schon angemeldet ist, erfährt, ob die
   Einladung zu seinem Server gehört oder ob er sich erst abmelden muss. Die
   Android-App kann den QR-Code auch selbst scannen.

## Server betreiben

**Self-contained Pakete** für Linux, Windows und macOS:

```bash
./scripts/publish.sh                          # Version aus Directory.Build.props
./bin/publish/linux-x64/server/Inferno.Server # Server starten, ohne .NET-Installation
```

Unter Windows entsprechend `.\scripts\publish.ps1` und danach
`.\bin\publish\win-x64\server\Inferno.Server.exe`.

**Docker** (Dockerfile und Compose-Datei liegen bei):

```bash
docker compose up -d --build
```

Der Container läuft als Nicht-root-Benutzer `app` (UID 1654) mit Healthcheck,
lauscht auf TCP `5443` und UDP `5444` und legt Datenbank, Zertifikate und
Schlüssel im Volume `inferno-data` ab. Bind-Mounts müssen UID 1654 gehören.
Das Image wird nicht in der CI gebaut und ist mit dem aktuellen Stand nicht
im Container geprüft (siehe
[docs/OPEN-ITEMS.md](docs/OPEN-ITEMS.md#hardware-docker-und-freebsd)).

**Öffentliche Adresse vor dem ersten Start setzen:** Erreichen die Clients den
Server über einen DNS-Namen oder eine feste IP, gehört diese ins Zertifikat:

```yaml
environment:
  Inferno__PublicHost: "inferno.example.com"   # oder z. B. 192.168.1.50
```

**Wichtige Einstellungen** in `src/Inferno.Server/appsettings.json` oder als
Umgebungsvariable mit dem Präfix `Inferno__`:

| Schlüssel | Standard | Bedeutung |
| --- | --- | --- |
| `Inferno:Name` | `Inferno` | Anzeigename des Servers |
| `Inferno:Motd` | Willkommenstext | Nachricht des Tages für die Clients |
| `Inferno:DataDirectory` | `data` | Datenbank, Schlüssel, Zertifikate, Logs |
| `Inferno:PublicHost` | – | DNS-Name oder IP für Zertifikat und Anzeige |
| `Inferno:Http:Port` / `BindAddress` | `5080` / `127.0.0.1` | HTTP für Reverse Proxy und Debugging |
| `Inferno:Https:Enabled` / `Port` | `true` / `5443` | Automatisches TLS |
| `Inferno:Voice:Port` | `5444` | UDP-Port für Voice |
| `Inferno:Voice:MaxUsersPerChannel` | `32` | Teilnehmer pro Voice-Raum |
| `Inferno:Auth:AccessTokenMinutes` | `15` | Lebensdauer der Access-Tokens |
| `Inferno:Auth:RefreshTokenDays` | `30` | Lebensdauer der Refresh-Tokens |
| `Inferno:Registration:Open` | `false` | Registrierung ohne Einladung erlauben |

Alle Einstellungen beschreibt [docs/CONFIGURATION.md](docs/CONFIGURATION.md).
Einen ersten Administrator kann der Server auch aus Umgebungsvariablen
anlegen; der Setup-Code entfällt dann:

```bash
INFERNO_ADMIN_USERNAME=admin \
INFERNO_ADMIN_PASSWORD='ein-sehr-langes-passwort' \
dotnet run --project src/Inferno.Server
```

**Weiterlesen:**
[Selbst hosten für Einsteiger](docs/SELF-HOSTING.md) (VPS, systemd, Firewall,
Backup, TLS) ·
[Deployment](docs/DEPLOYMENT.md) (Reverse Proxy, Zertifikate, Backups,
Updates) ·
[Installer und Linux-Pakete](docs/PACKAGING.md)

## Sicherheit

- **Transport:** Nur HTTPS, TLS 1.2/1.3 mit automatisch erzeugtem und
  erneuertem Zertifikat und Schlüssel-Pinning (SHA-256) im Client. Einen
  Schlüssel ohne gültige Kette übernimmt der Client nur aus einer Einladung
  oder nachdem man seinen Fingerprint bestätigt hat; echte CA-Zertifikate am
  besten über einen Reverse Proxy.
- **Passwörter:** Argon2id (64 MiB, 3 Iterationen, 4 Threads) mit zufälligem
  Salt und konstantzeitigem Vergleich.
- **Sitzungen:** Access-Tokens für 15 Minuten, rotierende Refresh-Tokens für
  30 Tage, gespeichert nur als Hash. Wird ein Refresh-Token wiederverwendet,
  widerruft der Server alle Sitzungen und Access-Tokens des Kontos und trennt
  dessen Echtzeitverbindungen.
- **Passkeys:** Die Bestätigung im Browser gibt die Sitzung nur gegen einen
  sechsstelligen Code frei, der in der startenden App eingegeben wird. Ein
  weitergeleiteter Anmeldelink reicht einem Angreifer nicht.
- **Rate-Limits:** Anmeldung pro Adresse (IPv6 pro /64) und pro Kontoname
  (10 Fehlversuche in 15 Minuten; Netze, aus denen sich das Konto schon
  angemeldet hat, sind ausgenommen); Chat, Tippen, Lesestände und
  Voice-Schlüssel pro Verbindung; Verbindungsaufbau pro Konto.
- **Daten auf dem Server:** Datenverzeichnis `0700`, Schlüssel und Zertifikate
  `0600` (Unix). Anhänge liegen AES-256-GCM-verschlüsselt unter
  `<DataDirectory>/attachments`; der Schlüssel unter
  `<DataDirectory>/secrets/attachments.key` gehört ins Backup.
- **Dateien:** Zugriff nur für Mitglieder der Unterhaltung,
  SHA-256-Integritätsprüfung, Auslieferung als Download; nie versendete
  Uploads werden nach 24 Stunden gelöscht. Ein Malware-Scan ist optional
  (ClamAV).
- **Ende-zu-Ende-Verschlüsselung:** Immer an für Flüstern und private
  Räume samt Anhängen; der Text öffentlicher Räume ist offen und so
  gekennzeichnet.
  Jedes Gerät erzeugt lokal P-256-Schlüssel (ECDH und ECDSA) und einen
  ML-KEM-768-Schlüssel. Nachrichten werden mit AES-256-GCM unter einem
  Absenderschlüssel verschlüsselt, den jedes Empfängergerät einmal erhält,
  verpackt mit ECDH P-256 und ML-KEM-768 zusammen. Der Server sieht nur
  signierte Umschläge und Metadaten; Sicherheitsnummern lassen sich
  außerhalb des Messengers vergleichen.
- **Voice:** Immer Ende-zu-Ende-verschlüsselt. Jeder Frame ist mit dem
  Schlüssel des Gesprächs verschlüsselt, den ein Teilnehmer an jedes Gerät
  im Raum einzeln übergibt (ECDH P-256 und ML-KEM-768 zusammen) und alle
  zwei Minuten erneuert. Die äußere Schicht ist AES-256-GCM mit einem
  eigenen Schlüssel pro Voice-Sitzung, authentifiziertem Header (inklusive
  Senderichtung) und Replay-Schutz. Der Relay-Server sieht nur Chiffrat und
  Metadaten. Wer keinen Schlüssel hat, hört nichts und ist nicht zu hören,
  und alle im Raum sehen das.

Was Inferno bewusst nicht schützt – etwa Metadaten wie Lesestände, wer wann
schreibt oder reagiert –, steht mit dem vollständigen Threat Model in
[docs/SECURITY.md](docs/SECURITY.md). Sicherheitslücken bitte vertraulich
melden, siehe [SECURITY.md](SECURITY.md).

## Architektur

```text
┌─────────────────────────────┐      HTTPS / SignalR      ┌──────────────────────────┐
│ Inferno.Client (Avalonia)   │ ────────────────────────▶ │ Inferno.Server (headless)│
│  MVVM · Audio · Opus        │                           │  ASP.NET Core · SignalR  │
│  SignalR · UDP-Voice        │ ◀─────── UDP-Voice ─────▶ │  EF Core · SQLite        │
└─────────────────────────────┘                           │  Voice-Relay             │
                                                          └──────────────────────────┘
```

| Pfad | Inhalt |
| --- | --- |
| `src/Inferno.Server` | Headless-Server: Minimal APIs, SignalR-Hub, Anmeldung, Verwaltung, EF Core mit SQLite, UDP-Voice-Relay |
| `src/Inferno.Client` | Desktop-Client mit Avalonia: MVVM, Audio über SoundFlow/miniaudio, Opus (Concentus), SignalR, globale Hotkeys |
| `src/Inferno.Client.Mobile` | Gemeinsame Oberfläche der Android- und iOS-App |
| `src/Inferno.Client.Android`, `src/Inferno.Client.iOS` | Plattformschicht der beiden Mobile-Apps |
| `src/Inferno.Shared` | Gemeinsame Verträge, SignalR-Namen, Voice-Paketformat und Validierung |
| `tests/Inferno.Tests` | Unit-Tests |
| `tests/Inferno.IntegrationTests` | Integrationstests gegen einen echten Server im selben Prozess (HTTP, SignalR, UDP-Voice) |
| `tests/Inferno.Client.Mobile.BuildCheck` | Kompiliert die mobile Oberfläche ohne Android- oder iOS-Workload |
| `deploy/` | Beispielkonfiguration, systemd-Unit, Caddy-Vorlage |
| `scripts/` | Publish-, Paket- und Build-Skripte, Lokalisierungsprüfung |
| `docs/` | Dokumentation, siehe [docs/README.md](docs/README.md) |
| `website/` | Statische Projektwebsite |
| `altstore/` | AltStore-Quelle für die iOS-App |

Details: [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) und
[docs/VOICE.md](docs/VOICE.md).

## Entwicklung

```bash
dotnet build Inferno.slnx

# Unit-Tests
dotnet test tests/Inferno.Tests/Inferno.Tests.csproj

# Integrationstests gegen einen echten Server im selben Prozess
dotnet test tests/Inferno.IntegrationTests/Inferno.IntegrationTests.csproj

# Statische Prüfungen
python3 scripts/check-localization.py
dotnet format whitespace Inferno.slnx --verify-no-changes
dotnet list Inferno.slnx package --vulnerable --include-transitive
```

Beide Testsuiten brauchen die ASP.NET Core Runtime, nicht nur
`Microsoft.NETCore.App`.

- Serverdaten im Development-Modus liegen unter `src/Inferno.Server/data-dev/`
  (in `.gitignore` ausgeschlossen).
- Der Client respektiert `INFERNO_CONFIG_DIR`, etwa für portable Tests, und
  schreibt Diagnosen nach `<Konfigurationsverzeichnis>/logs/client-*.log`.
- Datenbank: Bis 1.0 gibt es genau eine EF-Migration (`Initial`); ändert
  sich das Schema, wird sie neu erzeugt, siehe
  [Kein Rückwärtsblick bis 1.0](docs/DEVELOPMENT.md#kein-rückwärtsblick-bis-10).
- Die Screenshots in `docs/screenshots/` stammen aus der echten Desktop-App
  (Linux) mit einem Demo-Server. Die Handy-Bilder zeigen die Oberfläche der
  Handy-App in Telefongröße, aufgenommen unter Linux statt auf einem Gerät;
  Statusleiste und Systemschrift des Telefons fehlen deshalb.
- Die Fenster sind frei skalierbar; das Chatfenster braucht mindestens
  1060 × 680 Pixel.

Mehr in [docs/DEVELOPMENT.md](docs/DEVELOPMENT.md).

## Status und bekannte Grenzen

- **Vorabversion:** Die Desktop-Builds für Windows und macOS sind nicht
  code-signiert, die iOS-App ist unsigniert. Native Tests unter Windows und
  macOS sowie der iOS-App auf echter Hardware stehen aus.
- **Ein Server-Knoten:** Inferno läuft auf einem einzelnen Server. Mehrere
  Knoten sind vorerst zurückgestellt
  ([ADR-001](docs/ADR-001-multi-node-deferred.md)); eine Sperre auf dem
  Datenverzeichnis verhindert versehentliche Parallelstarts.
- **Ende-zu-Ende-verschlüsselt sind Flüstern, private Räume und Voice**,
  nicht der Text öffentlicher Räume. Verschlüsselte Nachrichten durchsucht
  nur die App auf dem Gerät; bearbeiten kann sie nur ihr Autor. Im Voice spricht nur
  mit, wessen Gerät bestätigt ist; fehlt jemandem der Schlüssel, sehen das
  alle im Raum. Reaktionen in Flüstern und privaten Räumen sind
  verschlüsselt: Der Server weiß, wer reagiert hat, nicht womit. Lesestände
  und andere Metadaten sind nicht Ende-zu-Ende-verschlüsselt.
- **Bildschirmfreigabe:** nur im Voice des Raums, 5–15 fps, benötigt FFmpeg
  auf dem Desktop, nicht unter Wayland und nicht auf dem macOS-Desktop.
- **Antworten** beziehen sich auf genau eine Nachricht; Threads gibt es nicht.
- **Sprache:** Der Wechsel zwischen Deutsch und Englisch wirkt nach einem
  Neustart; Inhalte der Nutzer werden nicht übersetzt.

Was als Nächstes ansteht und was bewusst offen bleibt:
[docs/OPEN-ITEMS.md](docs/OPEN-ITEMS.md).

## Dokumentation

Ein Überblick über alle Dokumente steht in [docs/README.md](docs/README.md).

| Thema | Dokumente |
| --- | --- |
| Server betreiben | [Selbst hosten für Einsteiger](docs/SELF-HOSTING.md) · [Deployment](docs/DEPLOYMENT.md) · [Konfiguration](docs/CONFIGURATION.md) · [Installer und Pakete](docs/PACKAGING.md) |
| Technik | [Architektur](docs/ARCHITECTURE.md) · [Sicherheit und Threat Model](docs/SECURITY.md) · [Voice](docs/VOICE.md) · [Bildschirmfreigabe](docs/SCREENSHARE.md) |
| Mobile Apps | [Android](docs/ANDROID.md) · [iOS](docs/IOS.md) · [iOS-IPA und AltStore](docs/ALTSTORE.md) |
| Entwicklung | [Entwicklung und Tests](docs/DEVELOPMENT.md) · [Offene Punkte](docs/OPEN-ITEMS.md) · [Entscheidungen (ADR)](docs/ADR-001-multi-node-deferred.md) |
| Projekt | [Changelog](CHANGELOG.md) · [Sicherheitslücken melden](SECURITY.md) · [Drittanbieter-Lizenzen](THIRD-PARTY-NOTICES.md) |

## Website

Die statische Projektwebsite liegt unter [`website/`](website/): Funktionen,
Voice-Pfad, Architektur, Sicherheit, Screenshots, Schnellstart, FAQ sowie
Datenschutz und Impressum. Lokal ansehen:

```bash
cd website
python3 -m http.server 8765
```

Hinweise für die Veröffentlichung stehen in
[`website/README.md`](website/README.md).

## Lizenz

Inferno steht unter der **Mozilla Public License 2.0**, siehe
[LICENSE](LICENSE). Kurz gesagt: Du darfst Inferno nutzen, ändern und
weitergeben, auch zusammen mit eigenem Code unter einer anderen Lizenz.
Dateien von Inferno bleiben dabei unter der MPL 2.0, auch geändert; gibst du
sie weiter, muss ihr Quellcode zugänglich sein. Maßgeblich ist der
Lizenztext.

> This Source Code Form is subject to the terms of the Mozilla Public
> License, v. 2.0. If a copy of the MPL was not distributed with this
> file, You can obtain one at https://mozilla.org/MPL/2.0/.

Dieser Hinweis gilt für alle Quelldateien des Projekts. Ausgenommen sind
Drittanbieter-Komponenten, Schriften und Icons; ihre Lizenzen stehen in
[THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).
