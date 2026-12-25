# Entwicklung

## Voraussetzungen

- .NET 10 SDK ab 10.0.111 (siehe `global.json`) inkl. ASP.NET Core Runtime
- Linux, Windows oder macOS für Server, Desktop-Client und Tests; unter Linux
  ALSA/PulseAudio/PipeWire und ein funktionierendes Mikrofon/Ausgabegerät
- für die Android-App zusätzlich Android-Workload, JDK 17 und Android SDK
  (siehe [ANDROID.md](ANDROID.md))
- für die iOS-App macOS mit Xcode und iOS-Workload (siehe [IOS.md](IOS.md))
- optional Docker für Container-Betrieb

Alle Abhängigkeiten sind in den Projektdateien gepinnt. Die zentrale Version
steht in `Directory.Build.props`.

## Build & Tests

```bash
dotnet restore Inferno.slnx
dotnet build Inferno.slnx -c Release

# Unit-Tests
dotnet test tests/Inferno.Tests/Inferno.Tests.csproj -c Release

# Tests der mobilen Oberfläche (Logik der mobilen Shell)
dotnet test tests/Inferno.Client.Mobile.Tests/Inferno.Client.Mobile.Tests.csproj -c Release

# Integrationstests (starten den echten Server in-process)
dotnet test tests/Inferno.IntegrationTests/Inferno.IntegrationTests.csproj -c Release
```

Die Tests der mobilen Shell (`MobileShellViewModel.cs`, ein Teil von
`ShellViewModel`, den nur die Android- und iOS-App kompilieren) liegen in
einem eigenen Projekt: `tests/Inferno.Tests` bindet den Desktop-Client ein,
und dessen `ShellViewModel` lässt sich aus einer anderen Assembly nicht
ergänzen. `tests/Inferno.Client.Mobile.Tests` verweist deshalb auf
`tests/Inferno.Client.Mobile.BuildCheck`, das die mobile Oberfläche ohnehin
ohne Android-/iOS-Workload kompiliert, baut die Shell aus dem Container der
mobilen App und lässt sie gegen einen Stub-Server laufen, auf dem
UI-Thread von Avalonia Headless.

Alle Suites müssen grün sein (ohne installierten `clamd` werden die drei
ClamAV-Tests übersprungen), und der Release-Build bleibt ohne Warnungen.
Beide benötigen die **ASP.NET Core Runtime** (`Microsoft.AspNetCore.App`),
nicht nur `Microsoft.NETCore.App` – ohne sie bricht der Testhost mit „You
must install or update .NET to run this application" ab. Die Unit-Tests
nutzen temporäre SQLite-Datenbanken für Service- und Persistenzprüfungen.

Die Integrationstests fahren über `WebApplicationFactory<Program>` den realen
Server hoch (HTTP-Pipeline, EF Core/SQLite, SignalR-Hub, UDP-Voice-Relay) und
laufen bewusst **sequenziell**: Die Factory übergibt Datenverzeichnis und Ports
als Umgebungsvariablen, weil `Program.cs` diese Werte schon vor `Build()` liest.
Pro Lauf entstehen Temp-Verzeichnisse unter `/tmp/inferno-it-*`, die nach jedem
Test entfernt werden; `INFERNO_IT_KEEP_DATA=1` behält sie für die Fehlersuche
(inklusive `logs/inferno-*.log`). Details: [ARCHITECTURE.md](ARCHITECTURE.md).

Was zwei Geräte oder zwei Konten einander antun (Konto-Identität, Bestätigen
von Geräten, Schlüsselspeicher), prüfen die Integrationstests mit dem
**echten Client**: `ClientDevice` baut pro Gerät Sitzung, API-Client und
`E2eeService` mit eigenem Konfigurationsverzeichnis und spricht über den
In-Memory-Handler der Factory mit dem Server.

Die ClamAV-Tests starten einen eigenen `clamd` mit einer einzeiligen
Test-Signatur (kein Internet, keine Virenproben). Ist `clamd` nicht
installiert (`apt-get install clamav-daemon`), werden sie übersprungen;
`INFERNO_REQUIRE_CLAMD=1` macht daraus einen Fehler (so läuft die Linux-CI).
Ein abweichender Pfad lässt sich über `INFERNO_CLAMD` angeben.

Statische XAML-Texte werden mit `loc:AppLocalization.Translate="True"` markiert; die
englischen Übersetzungen liegen in einer Liste,
`Localization/EnglishTranslations.cs` (der deutsche Text ist der Schlüssel).
Wörter und Ton regelt das Glossar in [DESIGN.md](DESIGN.md#sprache).
Sprachwechsel erfordern einen Neustart. Die Lokalisierung wird statisch geprüft:

```bash
python3 scripts/check-localization.py
```

Der Check schlägt fehl bei fehlenden `loc:AppLocalization.Translate`-Markern,
doppelten Dictionary-Keys und deutschen C#-Literalen ohne Übersetzung.

### Statische Prüfungen

```bash
# Formatierung (Whitespace/Charset) – in der CI als harte Grenze
dotnet format whitespace Inferno.slnx --verify-no-changes

# Bekannte Schwachstellen in Abhängigkeiten, inklusive transitiver
dotnet list Inferno.slnx package --vulnerable --include-transitive
```

`NuGetAudit` läuft zusätzlich bei jedem Restore (`Directory.Build.props`) und
ist über `WarningsAsErrors` für `NU1901`–`NU1904` scharf gestellt: Eine bekannte
verwundbare Abhängigkeit lässt den Restore fehlschlagen. Der Audit braucht
Netzzugriff auf nuget.org.

Die Stilregeln aus `.editorconfig` werden im Build geprüft
(`EnforceCodeStyleInBuild`): fehlende Klammern um einzeilige `if`/`foreach`
(`IDE0011`) und blockweise Namespaces (`IDE0161`) sind Build-Fehler.
`dotnet format style Inferno.slnx --diagnostics IDE0011 IDE0161` behebt sie
automatisch, sortiert dabei aber auch `using`-Direktiven alphabetisch um –
diese Umsortierung nicht mit committen (Konvention: System, Microsoft/
Drittanbieter, dann Inferno). EF-Core-Migrationen gelten als generierter
Code und sind ausgenommen. Die Regeln gelten auch für die Android-/iOS-Heads
(eigene Workflows); deren gemeinsame Mobile-UI wird zusätzlich in jedem
CI-Build über `tests/Inferno.Client.Mobile.BuildCheck` geprüft.

Die CI
baut und testet zusätzlich nativ auf Windows; Audio, globales PTT und Screen
Capture benötigen dort weiterhin einen manuellen Runtime-Test. Der aktuelle
Stand und alle bewusst offenen Punkte stehen in [OPEN-ITEMS.md](OPEN-ITEMS.md).

## Lokal starten

```bash
# Server (Development-Profil, data-dev)
dotnet run --project src/Inferno.Server

# Client
dotnet run --project src/Inferno.Client
```

Der Server bindet standardmäßig HTTPS `5443` und Voice-UDP `5444`; HTTP
`5080` ist nur Loopback (der Client verbindet sich nur über HTTPS). Beim
ersten Start erzeugt er Zertifikat und JWT-Schlüssel in
`src/Inferno.Server/data-dev/`. Die Konsole zeigt den Fingerprint des
TLS-Schlüssels und, solange es kein Konto gibt, den Setup-Code für das
erste Konto.

## Projektstruktur

```text
src/Inferno.Client
  Services/       API, SignalR, TLS-Pinning, Voice, Theme, Settings
  ViewModels/     Login, Shell, Settings, Admin, Voice
  Views/          Avalonia-Fenster
  Models/         Item-ViewModels für Avalonia
  Styles/         Theme-Paletten, Icons, Controls
src/Inferno.Server
  Auth/           Argon2id, JWT, Refresh-Token
  Configuration/  Options inkl. Limits, Ressourcen, Rate-Limits, Logging
  Data/           EF Core SQLite + Migrationen
  Endpoints/      Minimal APIs
  Hubs/           SignalR-Hub (`ChatHub`), HubErrorFilter
  Security/       Rate-Limits, Anhänge-Keyring, Dateirechte
  Services/       Präsenz, Chat, Whisper, Kontakte, Moderation, Voice-Relay
src/Inferno.Shared
  Contracts/      DTOs
  Crypto/         E2EE-Primitive
  Realtime/       SignalR-Namen, Hub-Fehlercode-Extraktion
  Voice/          Paketformat und AES-GCM
  Validation/     serverseitig wiederverwendete Regeln
src/Inferno.Client.Mobile        gemeinsame Oberfläche der Android- und iOS-App
                                 (kein eigenes Projekt, über Inferno.Client.Mobile.props eingebunden)
src/Inferno.Client.Android       Android-Plattformschicht
src/Inferno.Client.iOS           iOS-Plattformschicht
tests/Inferno.Tests              Unit-Tests
tests/Inferno.IntegrationTests   Integrationstests (echter In-Process-Server)
tests/Inferno.Client.Mobile.BuildCheck
                                 kompiliert die Mobile-Oberfläche ohne Android-/iOS-Workload
tests/Inferno.Client.Mobile.Tests
                                 Tests der mobilen Shell, auf dem BuildCheck aufgebaut
deploy/                          Beispielkonfigurationen, systemd-Unit, Reverse Proxy
scripts/                         Publish-, Paket- und Build-Skripte, Lokalisierungsprüfung
website/                         statische Projektwebsite
altstore/                        AltStore-Quelle für die iOS-App
```

`Dockerfile` und `docker-compose.yml` liegen im Repository-Root, nicht unter
`deploy/` – Begründung in [`deploy/README.md`](../deploy/README.md).

## Kein Rückwärtsblick bis 1.0

Bis zur ersten stabilen Version enthält Inferno nichts, was nur für ältere
Server, Apps oder Daten da wäre (Leitlinie „Kein Blick zurück“ in
[ROADMAP.md](ROADMAP.md)). Für jede Änderung gilt:

- **Eine Protokollnummer:** Server und App sprechen genau ein Protokoll,
  `InfernoInfo.ProtocolVersion`. Die Nummer steigt mit jeder Änderung an
  dem, was zwischen ihnen läuft: REST-API, Hub, Voice-Pakete und die
  Formate von Schlüsseln und verschlüsselten Inhalten. Jede Anfrage an API
  und Hub trägt sie im Header `Inferno-Protocol`. Es gibt keine Aushandlung
  und keinen Rückfall: Weicht die Nummer ab, lehnt der Server mit
  `protocol_mismatch` ab, und die App sagt vor dem Anmelden, welche Seite zu
  aktualisieren ist (siehe [ARCHITECTURE.md](ARCHITECTURE.md), „API“).
- **Eine Migration:** genau eine EF-Migration `Initial`, die bei jeder
  Schemaänderung neu erzeugt wird (siehe „Datenbank“).
- **Eine Formatnummer für die Dateien der App:**
  `ClientProfile.CurrentFormat` (siehe „App-Dateien“).
- **Kein Code für alte Wege:** keine Übergangslogik, keine Übernahme oder
  Umwandlung alter Daten, keine Verzweigung nach der Version der
  Gegenseite. Wer ein Format ändert, entfernt den alten Weg samt seinen
  Tests; Tests für alte Pfade gibt es nicht.
- **Doku ohne Versionsvermerke:** Anleitungen und Sicherheitsdoku
  beschreiben den aktuellen Stand, ohne „seit …“, „bis …“ oder „ältere
  Clients“. Die Geschichte steht nur im [CHANGELOG](../CHANGELOG.md); was
  ein Release beim Update verlangt, steht dort unter „Hinweise zum Update“.

### Datenbank

Es gibt genau **eine** Migration (`Initial` in
`src/Inferno.Server/Data/Migrations`). Ändert sich das Schema, wird sie neu
erzeugt, statt eine weitere anzuhängen:

```bash
dotnet tool restore
git rm -q src/Inferno.Server/Data/Migrations/*.cs
dotnet ef migrations add Initial --project src/Inferno.Server --startup-project src/Inferno.Server --output-dir Data/Migrations
```

Beim Start legt der Server eine leere Datenbank an oder öffnet eine mit
derselben Migration. Nennt `__EFMigrationsHistory` eine Migration, die
dieser Server nicht kennt, baut er die Datenbank nicht um: Er startet nicht
und nennt `--reset-data` (verschiebt die alten Daten in einen Unterordner,
löscht nichts). Für die Entwicklung heißt das: Nach einer Schemaänderung
einmal `--reset-data` oder ein frisches Datenverzeichnis. SQLite läuft im
WAL-Modus mit Busy-Timeout und Foreign Keys.

### App-Dateien

Die Dateien der App (Einstellungen, Sitzung, Schlüssel) tragen ein Format
(`ClientProfile.CurrentFormat`, Datei `profile-format` im
Konfigurationsverzeichnis). Ändert sich eines davon so, dass vorhandene
Dateien falsch gelesen würden, steigt die Zahl. Findet die App beim Start
ein anderes Format, legt sie die Dateien in `alt-<Zeit>/` und beginnt neu;
gelöscht wird nichts.

## Konfiguration & Secrets

- Server: `src/Inferno.Server/appsettings.json`, Umgebungsvariablen mit
  `Inferno__`-Präfix, siehe [CONFIGURATION.md](CONFIGURATION.md).
- Client: `~/.config/Inferno/` unter Linux, `%APPDATA%\Inferno\` unter Windows,
  oder `INFERNO_CONFIG_DIR` für portable Tests.
- Client-Logs: `<Config-Verzeichnis>/logs/client-YYYYMMDD.log`, täglich
  rollierend, 7 Dateien Aufbewahrung. Enthalten Verbindungs- und
  Voice-Diagnosen, Geräte- und PTT-Hook-Fehler sowie E2EE-/Speicherprobleme,
  aber **keine** Nachrichteninhalte, Tokens oder Schlüssel. Fehler innerhalb der
  20-ms-Audioschleife werden gedrosselt (max. einmal pro 30 s und Ursache).
- Schlüsselspeicher, Refresh-Token und Entwürfe: versiegelt mit einem
  Schlüssel aus dem Schlüsselbund des Systems, Dateirechte `0600`. Die Tests
  nehmen einen Schlüsselbund im Speicher (`tests/Shared/TestKeychain.cs`);
  den echten Secret Service prüft ein eigener Test, der nur mit
  `INFERNO_TEST_SECRET_SERVICE=1` unter `dbus-run-session` läuft (siehe CI).
- Keine Secrets im Repository; der Server generiert JWT-Key und TLS-Zertifikat
  beim ersten Start.

## UI-Designsystem

- Farben, Schriftskala, Radien und Dauern stehen in
  [DESIGN.md](DESIGN.md); Views benutzen nur diese Ressourcen und Klassen.
- Akzente, Schriftgrößen und „Bewegung reduzieren“ setzt `ThemeService` zur
  Laufzeit.
- Icons sind Lucide-Pfade in `Styles/Icons.axaml`.
- Neue Views nutzen `x:CompileBindings="True"` und `x:DataType`.
- Fenster und Views mit DI-Konstruktoren brauchen zusätzlich einen
  parameterlosen Konstruktor für den Avalonia-XAML-Loader.
- Dialoge sind Views (`UserControl`), die `DialogService` über die
  Dialogebene des Fensters öffnet; neue Dialoge sind keine `Window`
  (siehe „Dialoge“ in [DESIGN.md](DESIGN.md)).

## Voice-Tests

Der UDP-Relay lässt sich zuverlässig mit zwei Testkonten prüfen:

1. Zwei Clients mit getrennten `INFERNO_CONFIG_DIR` starten.
2. In beiden Clients in denselben Raum einwählen. Ein Gerät ohne bestätigten
   Schlüssel kann nicht beitreten; die App sagt dann, wie es bestätigt wird.
3. Die Voice-Karte muss auf beiden Seiten grün **Ende-zu-Ende-verschlüsselt**
   zeigen. Fehlt einer Seite der Schlüssel, steht nach acht Sekunden auf
   beiden Seiten ein roter Hinweis, auf der anderen mit ihrem Namen;
   unverschlüsselt geht nichts hinaus.
4. Über die Voice-Karte RTT/Paketverlust/Jitter beobachten; für einen
   akustischen Test ein Headset an beiden Clients verwenden.
5. Für den Reconnect-Test den Server bei aktiver Voice-Session neu starten:
   Der Client muss **Voice wiederherstellen** anzeigen und nach dem Neustart
   automatisch mit **Ende-zu-Ende-verschlüsselt** zurückkehren.

Den Protokollpfad – Ticket über SignalR, Hello und Pong, Verwerfen fremder
Schlüssel, wiederholter und zurückgespiegelter Pakete, Relay zwischen zwei
Teilnehmern – prüfen die Integrationstests in
`tests/Inferno.IntegrationTests/VoiceSignalingTests.cs`; dass alle im Raum
sehen, wem der Schlüssel fehlt, prüft `VoiceKeyPresenceTests` (in
`PresenceFlowTests.cs`). Die Krypto-/Manager-Tests decken Key-Wrapping,
Roster-Rotation, Frame-Roundtrips, die Frische der Key-Hüllen, Mitglieder
ohne Gerät, die Wartefrist der Statusanzeige und Replay-Schutz über Rejoins
ab; die echte Zwei-Client-Key-Verteilung und ein synthetischer
440-Hz-Audiopfad inklusive Rejoin-Rotation wurden gegen den laufenden Server
geprüft. Ein akustischer Einwegtest mit USB-Webcam-Mikrofon und
Lautsprecherausgabe bestätigte den 440-Hz-Ton nach E2EE-Entschlüsselung.

## Code-Konventionen

- `async`/`await` konsequent, keine `.Result`/`.Wait()` im App-Code.
- Server ist autoritativ: Rollen, Mute, Ban, Raum- und Nachrichtenrechte werden
  dort geprüft.
- MVP bleibt bei einer SQLite-Datei und einem Serverprozess.
- Keine TODO-Platzhalter als „fertig“ markieren.

## Bekannte Einschränkungen

Siehe [SECURITY.md](SECURITY.md#bekannte-grenzen) und
[OPEN-ITEMS.md](OPEN-ITEMS.md). Kurz: E2EE gilt immer für Flüstern und
private Räume (Text und Anhänge) und für Voice in allen Räumen, nicht für
den Text öffentlicher Räume; im Voice bekommt nur ein Mitglied mit Gerät
den Schlüssel. Anhänge in öffentlichen Räumen liegen auf dem Server
at-rest verschlüsselt (AES-256-GCM), aber nicht Ende-zu-Ende. Die
Bildschirmfreigabe (Teil des Gesprächs, Ende-zu-Ende-verschlüsselt) läuft mit
5–15 fps und Fensterauswahl unter X11 und Windows; Multi-Node ist vorerst
zurückgestellt.
