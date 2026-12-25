# Installer und Pakete für Inferno

Inferno wird als **self-contained .NET-10-Anwendung** veröffentlicht. Das
bedeutet: Die .NET-Runtime und die nativen Abhängigkeiten liegen im
Publish-Ordner. Ein Installer muss deshalb im einfachsten Fall nur diesen
Ordner kopieren, eine Startmenü-Verknüpfung anlegen und einen Deinstaller
mitbringen.

`dotnet publish` erzeugt **keinen** Installer. Das war bei .NET Framework 4
mit den Visual-Studio-„Installer Projects“ anders; für .NET 10 gibt es kein
eingebautes MSI-Projekt. Es gibt aber mehrere erprobte Wege.

## Windows

| Werkzeug | Ergebnis | Geeignet für |
| --- | --- | --- |
| **Inno Setup** | `Setup.exe` | Einfacher Client-Installer, empfohlen für Inferno |
| **WiX Toolset** | `.msi` | Unternehmen, Gruppenrichtlinien, Windows-Dienste |
| **MSIX** | `.msix` | Microsoft Store oder modernes App-Installer-Paket |
| **NSIS** | `Setup.exe` | Sehr kleine, flexible Installer |
| **Velopack** | Setup + Auto-Updates | Moderne Desktop-Updates |
| **Advanced Installer** | MSI/EXE | Kommerziell, aufwendige Enterprise-Setups |

### Empfehlung für den Inferno-Client: Inno Setup

Inno Setup ist für diesen Fall am schnellsten verständlich. Der Installer
enthält den kompletten Inhalt von `bin/publish/win-x64/client` und muss keine
.NET-Runtime nachinstallieren.

Beispiel für `packaging/windows/Inferno.iss` (nur ein Muster, die Datei liegt
nicht im Repository). Die Version kommt beim Kompilieren aus
`Directory.Build.props`:

```ini
#ifndef MyAppVersion
  #error MyAppVersion fehlt: ISCC mit /DMyAppVersion=<Version> aufrufen
#endif
#define MyAppName "Inferno"
#define MyAppPublisher "Inferno"
#define MyAppExeName "Inferno.Client.exe"

[Setup]
AppId={{8F4C2B1E-9D7A-4E63-B1A5-3C7D9E2F6A10}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppPublisher={#MyAppPublisher}
DefaultDirName={autopf}\Inferno
DefaultGroupName=Inferno
OutputDir=..\..\bin\installer
OutputBaseFilename=Inferno-{#MyAppVersion}-Setup-x64
Compression=lzma2
SolidCompression=yes
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
WizardStyle=modern
PrivilegesRequired=admin

[Files]
Source: "..\..\bin\publish\win-x64\client\*"; DestDir: "{app}"; \
  Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\Inferno"; Filename: "{app}\{#MyAppExeName}"
Name: "{autodesktop}\Inferno"; Filename: "{app}\{#MyAppExeName}"; \
  Tasks: desktopicon

[Tasks]
Name: "desktopicon"; Description: "Desktop-Verknüpfung erstellen"; \
  GroupDescription: "Zusätzliche Symbole:"

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "Inferno starten"; \
  Flags: nowait postinstall skipifsilent
```

Kompilieren auf einem Windows-Rechner, im Hauptverzeichnis des Repositorys:

```powershell
$version = ([xml](Get-Content Directory.Build.props)).Project.PropertyGroup.Version |
    Where-Object { $_ } | Select-Object -First 1
& "C:\Program Files (x86)\Inno Setup 6\ISCC.exe" "/DMyAppVersion=$version" packaging\windows\Inferno.iss
```

Das Ergebnis liegt anschließend unter `bin/installer`.

Wichtig:

- Der Installer enthält den **kompletten** Client-Ordner.
- Die Binaries sind derzeit **nicht signiert**. Windows SmartScreen wird bei
  einem frischen Download warnen.
- Für eine Warnung ohne SmartScreen braucht es ein Code-Signing-Zertifikat
  (z. B. EV- oder OV-Zertifikat) und eine Signatur der EXE und des Installers.
- Der Client braucht keine separate .NET-Installation.

### MSI mit WiX

WiX eignet sich, wenn du tatsächlich eine `.msi` für kontrollierte
Unternehmensverteilung brauchst. Ein WiX-Projekt beschreibt Dateien,
Startmenü-Verknüpfungen und optional einen Windows-Dienst. Das Erstellen
erfolgt üblicherweise auf Windows mit dem WiX-Toolset (`Inferno.wxs` ist ein
Beispielname, die Datei liegt nicht im Repository):

```powershell
dotnet tool install --global wix
wix build packaging\windows\Inferno.wxs -o bin\installer\Inferno.msi
```

Ein MSI ist nicht automatisch „besser“ als ein Setup-EXE. Es ist vor allem
dann sinnvoll, wenn Software zentral per Gruppenrichtlinie oder MDM verteilt
wird. Für normale Spieler ist ein signierter Inno-Setup-EXE einfacher.

### MSIX

MSIX ist das moderne Windows-App-Paket. Es unterstützt saubere Installation,
Deinstallation und Updates über den App Installer. Für Inferno wäre es für
den Client möglich, hat aber Einschränkungen:

- erfordert ein Paketmanifest und eine Signatur
- Windows-Dienste und einige Hintergrund-Szenarien sind schwieriger
- die Voice-/UDP-Konfiguration muss weiterhin außerhalb des Pakets funktionieren
- nicht jede portable Eigenheit lässt sich unverändert übernehmen

Für den ersten Release ist Inno Setup der pragmatischere Weg.

### Windows-Server

Der Server wird nicht als Client-Installer verteilt. Für Dauerbetrieb:

1. `bin/publish/win-x64/server` auf den Server kopieren.
2. Datenverzeichnis und `PublicHost` **vor dem ersten Start** in
   `appsettings.Production.json` neben `Inferno.Server.exe` eintragen: Das
   Zertifikat entsteht beim ersten Start, und ein später gesetztes
   Datenverzeichnis wäre leer.
3. `Inferno.Server.exe` als Windows-Dienst einrichten (`sc.exe create`, siehe
   [DEPLOYMENT.md](DEPLOYMENT.md#windows-dienst)); als Dienst liest der
   Server seine Konfiguration aus dem Verzeichnis der ausführbaren Datei.
4. TCP `5443` und UDP `5444` in der Windows-Firewall öffnen.

Ein MSI kann den Dienst mitinstallieren, ist aber erst für eine verwaltete
Windows-Umgebung sinnvoll. Die ausführliche Linux-Anleitung ist für die
meisten Selbsthoster der einfachere Weg.

## Linux

Unter Linux gibt es keinen universellen „Setup.exe“-Standard. Die üblichen
Formate sind:

| Format | Vorteil | Nachteil |
| --- | --- | --- |
| **`.tar.gz`** | Funktioniert überall, einfach, behält Rechte | keine automatische Integration |
| **`.deb`** | Gut für Debian/Ubuntu, Paketverwaltung | nur eine Distributionfamilie |
| **`.rpm`** | Gut für Fedora/openSUSE | nur eine Distributionfamilie |
| **AppImage** | Eine portable Datei | Audio/Desktop-Integration muss getestet werden |
| **Flatpak** | Sandbox, Updates, Softwarecenter | mehr Manifest- und Berechtigungsaufwand |
| **Snap** | Updates, Store | Canonical-Infrastruktur, Sandbox |
| **Docker** | Ideal für den Server | nicht für den Desktop-Client gedacht |

### Empfehlung für den Client: `.tar.gz`

Für den Anfang ist ein Tarball die ehrlichste und robusteste Lösung (im
Hauptverzeichnis des Repositorys; die Version kommt aus
`Directory.Build.props`):

```bash
version=$(sed -n 's/.*<Version>\(.*\)<\/Version>.*/\1/p' Directory.Build.props | head -1)
cd bin/publish
tar -czf "../Inferno-$version-linux-x64.tar.gz" \
  -C . linux-x64/client linux-x64/server
```

Beim Entpacken bleiben die Ausführungsrechte erhalten. Die offiziellen
Release-Archive (siehe „Release-Artefakte lokal packen“) haben einen eigenen
Ordner pro Version und Plattform (`<Version>` steht für die Versionsnummer im
Dateinamen):

```bash
tar -xzf Inferno-<Version>-linux-x64.tar.gz
cd Inferno-<Version>-linux-x64/client
./Inferno.Client
```

Wenn du zusätzlich eine Desktop-Verknüpfung mitliefern willst, kannst du eine
`.desktop`-Datei beilegen. Beispiel für eine systemweite Installation unter
`/opt/inferno`:

```ini
[Desktop Entry]
Type=Application
Name=Inferno
Comment=Squad Voice & Chat
Exec=/opt/inferno/client/Inferno.Client
Icon=inferno
Terminal=false
Categories=Network;InstantMessaging;
StartupWMClass=Inferno
```

Diese Datei gehört nach `~/.local/share/applications/inferno.desktop` oder
`/usr/share/applications/inferno.desktop`. Das Icon wird zusätzlich nach
`~/.local/share/icons/hicolor/256x256/apps/inferno.png` bzw. nach
`/usr/share/icons/...` kopiert.

Für `inferno:`-Links legt die App beim Start selbst eine Desktop-Datei an
(siehe „`inferno:`-Links“ unten). Wer eine eigene beilegt, sieht Inferno
deshalb zweimal im Menü.

Wichtig: Wenn du ein ZIP statt eines Tarballs verwendest, gehen die
Unix-Ausführungsrechte oft verloren. Dann muss der Empfänger
`chmod +x Inferno.Client` ausführen. Für Linux ist `.tar.gz` deshalb die
bessere Wahl.

### `.deb` und `.rpm`

Ein `.deb` ist sinnvoll, wenn du deinen Squad direkt mit
`sudo apt install ./Inferno.deb` versorgen willst. Typische Struktur:

```text
Inferno-<Version>/
├── DEBIAN/control
├── opt/inferno/...
└── usr/share/applications/inferno.desktop
```

Paket bauen:

```bash
dpkg-deb --build Inferno-<Version>
```

Für `.rpm` wird üblicherweise eine Spec-Datei mit `rpmbuild` verwendet. Beide
Wege lohnen sich erst, wenn du regelmäßig viele Linux-Nutzer versorgst. Für
den Anfang ist der Tarball weniger Arbeit und weniger fehleranfällig.

### AppImage

AppImage bündelt die App in eine portable Datei. Das ist für erfahrene
Linux-Nutzer attraktiv, aber der Aufwand ist höher:

- `AppRun`-Starter und `.desktop`-Datei mitliefern
- Icon und Metadaten einbetten
- native Audio-, X11-/Wayland- und Font-Abhängigkeiten testen
- AppImage mit `appimagetool` bauen

Für Inferno ist ein getestetes AppImage ein sinnvoller späterer Zusatz, aber
kein Ersatz für den einfachen Tarball.

### Flatpak/Snap

Diese Formate sind interessant, wenn Inferno in einem Softwarecenter landen
soll. Sie bringen Sandboxing und Update-Infrastruktur mit, erfordern aber
zusätzliche Manifeste und Tests für:

- Mikrofon- und Audiozugriff
- X11- und Wayland-Zugriff
- globale Push-to-Talk-Hooks
- Benachrichtigungen
- Screen Capture

Das ist ein eigenes Packaging-Projekt und sollte nicht mit dem ersten Release
vermischt werden.

## macOS

`dotnet publish` erzeugt für macOS lauffähige, self-contained Client- und
Server-Bundles. Beide Architekturen werden veröffentlicht:

```bash
dotnet publish src/Inferno.Client/Inferno.Client.csproj -c Release \
  -r osx-x64 --self-contained true -o bin/publish/osx-x64/client
dotnet publish src/Inferno.Client/Inferno.Client.csproj -c Release \
  -r osx-arm64 --self-contained true -o bin/publish/osx-arm64/client
```

Das Release macht daraus `Inferno.app`:
`scripts/macos-app-bundle.sh <Publish-Ordner> <Ziel> <Version>` legt den
Publish-Ordner nach `Inferno.app/Contents/MacOS/` und schreibt
`Contents/Info.plist` (`CFBundleExecutable` `Inferno.Client`,
`CFBundleIdentifier` `net.inferno.messenger.macos` neben
`net.inferno.messenger.ios`, die Version ohne Zusatz wie `-beta.1`,
`LSMinimumSystemVersion` 12.0 wie .NET 10 und Avalonia, Mikrofontext und
`CFBundleURLTypes` für `inferno:`). Erst als Bundle hat der Client Namen und
Mikrofontext für macOS und bekommt `inferno:`-Links, die macOS als
Aktivierung zustellt. Das Skript läuft auch unter Linux (Release-CI);
`package-release.sh` und `scripts/ci/release-desktop.sh` rufen es auf. Ein
eigenes Icon (`.icns`) hat das Bundle noch nicht.

Die macOS-Bundles sind derzeit **nicht signiert und nicht notarisiert**.
Gatekeeper kann deshalb beim ersten Start einen expliziten Freigabeschritt
verlangen. Für eine verteilbare `.app`/`.dmg` ist zusätzlich ein Apple-
Developer-Zertifikat und eine Notarisierung erforderlich.

## FreeBSD

Der FreeBSD-Server ist **experimentell**: Er wird automatisch gebaut und
gepackt, aber nicht auf FreeBSD getestet. Ziel ist FreeBSD 14 oder neuer
(amd64). FreeBSD ist kein offizieller .NET-10- oder Avalonia-Zielplattform-Support.
Microsoft liefert keine FreeBSD-Runtime-Pakete; die Community baut sie
([dotnet-freebsd-crossbuild](https://github.com/Thefrank/dotnet-freebsd-crossbuild))
und stellt sie über einen öffentlichen NuGet-Feed bereit. Damit baut das
Skript den Server unter Linux ebenso wie auf FreeBSD:

```bash
version=$(sed -n 's/.*<Version>\(.*\)<\/Version>.*/\1/p' Directory.Build.props | head -1)
./scripts/build-freebsd.sh               # nach bin/publish/freebsd-x64/server
./scripts/package-freebsd.sh . "$version" bin/release
```

Das SDK verlangt die Runtime-Pakete der Runtime, die es mitbringt. Hinkt der
Feed nach einem .NET-Servicing-Release hinterher, nimmt das Skript die neueste
Runtime, die der Feed hat (`FREEBSD_RUNTIME_VERSION` erzwingt eine Version).
Die native SQLite-Bibliothek von SQLitePCLRaw gibt es für FreeBSD nicht;
`server/libe_sqlite3.so` verweist deshalb auf `/usr/local/lib/libsqlite3.so`
aus dem Paket `sqlite3`. Auf dem Zielsystem werden außerdem `icu`,
`libinotify` und `libunwind` gebraucht (`README-FreeBSD.md` im Archiv).

Der FreeBSD-Client wird nicht als offizielles Release-Artefakt ausgeliefert,
weil Avalonia für FreeBSD keine mitgelieferten nativen SkiaSharp-/HarfBuzz-
Bibliotheken besitzt. Der Build kann auf einem FreeBSD-Host mit diesen
nativen Abhängigkeiten optional mit `FREEBSD_BUILD_CLIENT=1` erzeugt werden.

## `inferno:`-Links

Eine Einladung (`INFERNO:J:…`) ist ein Link mit dem Schema `inferno:`. Damit
ein Klick oder ein gescannter QR-Code die App öffnet, meldet jede Plattform
das Schema anders an:

| Plattform | Wo | Wann |
| --- | --- | --- |
| Windows | `HKCU\Software\Classes\inferno` (`URL Protocol`, `DefaultIcon`, `shell\open\command` = `"<exe>" "%1"`) | bei jedem Start, nur die veröffentlichte `Inferno.Client.exe`; geschrieben wird nur, was abweicht (ein verschobener Ordner) |
| Linux | `$XDG_DATA_HOME/applications/inferno-messenger.desktop` (`Exec="<exe>" %u`, `MimeType=x-scheme-handler/inferno;`), Standard in `$XDG_CONFIG_HOME/mimeapps.list` unter `[Default Applications]` | bei jedem Start, nur die veröffentlichte `Inferno.Client`, nicht in Flatpak oder Snap; der Rest von `mimeapps.list` bleibt, ein Symlink wird verfolgt |
| macOS | `CFBundleURLTypes` in `Inferno.app/Contents/Info.plist` | wenn macOS die App findet (beim ersten Start) |
| Android | Intent-Filter der `MainActivity` (`VIEW`, `DEFAULT`, `BROWSABLE`, `inferno` und `INFERNO`) | bei der Installation |
| iOS | `CFBundleURLTypes` in `Info.plist` | bei der Installation |

Unter `dotnet Inferno.Client.dll` (Entwicklung) meldet sich die App nicht
an: Der Prozess ist dann `dotnet`, der allein nichts öffnen kann. Läuft die
App schon, gibt ein zweiter Start den Link an sie weiter (Windows, Linux);
macOS, Android und iOS stellen ihn der laufenden App direkt zu.

## Was für Inferno empfohlen wird

| Ziel | Empfehlung |
| --- | --- |
| Windows-Client für normale Nutzer | Inno Setup `Setup.exe` |
| Windows-Unternehmen | WiX MSI |
| Windows-Store | MSIX |
| Linux-Client | `.tar.gz` mit vollständigem Ordner |
| Linux-Client mit Systemintegration | zusätzlich `.desktop`-Datei und Icon |
| Linux-Server | self-contained `.tar.gz` + systemd |
| Server mit Container | Docker Compose |
| Server auf Windows | self-contained ZIP + Windows-Dienst |

## Release über GitHub Actions

Ein Release entsteht nur auf einem Weg: Die Version in
`Directory.Build.props` wird auf `main` erhöht, vorher heißt der Abschnitt
„Unveröffentlicht“ im CHANGELOG `## X.Y.Z – Titel` (ohne passenden Abschnitt
bricht der Release-Job ab). Sobald der Build dieses Commits (`ci.yml`,
„build“) grün ist, startet `.github/workflows/release.yml`:

1. Es legt das Release `vX.Y.Z` als **Entwurf** an, mit Notizen aus dem
   CHANGELOG (0.x als Vorabversion). Ein Entwurf hat noch keinen Tag; ein
   Entwurf von einem abgebrochenen Lauf wird ersetzt, ein veröffentlichtes
   Release bleibt unberührt.
2. Es baut und hängt an: die Server-/Desktop-Archive für Linux, Windows und
   macOS, den FreeBSD-Server (`freebsd.yml`), das Android-APK und die iOS-IPA
   (`ios.yml`), jeweils mit `.sha256`. Keine Datei ersetzt eine vorhandene.
3. Erst wenn alles angehängt ist, veröffentlicht es das Release; der Tag
   entsteht dabei auf genau dem getesteten Commit.

Andere Branches, rote Builds und schon veröffentlichte Versionen lösen kein
Release aus. `freebsd.yml` und `ios.yml` lassen sich von Hand starten, um ein
Archiv als Artifact zu bauen; an ein Release hängen sie nur an, was dort noch
fehlt.

Das APK signiert der feste Release-Schlüssel aus den Repository-Secrets
`ANDROID_KEYSTORE_BASE64`, `ANDROID_KEYSTORE_PASSWORD`, `ANDROID_KEY_ALIAS`
und `ANDROID_KEY_PASSWORD`. Fehlen sie, bekommt eine Vorabversion (0.x) einen
Wegwerfschlüssel und einen Hinweis im Release; ab 1.0 schlägt der Job dann
fehl, und es gibt kein Release. Android installiert ein Update nur, wenn es
mit demselben Schlüssel signiert ist wie die installierte Version.

## Release-Artefakte lokal packen

Wenn `bin/publish` alle Plattformen enthält, erzeugt das Release-Skript die
Archive inklusive FreeBSD-Server und SHA256SUMS (ohne Argument gilt die
Version aus `Directory.Build.props`):

```bash
./scripts/publish.sh
./scripts/build-android.sh          # legt die APK unter bin/publish/android/ ab
./scripts/build-freebsd.sh          # unter Linux oder FreeBSD
./scripts/package-release.sh
```

Die Reihenfolge der drei Build-Skripte ist beliebig: `publish.sh` ersetzt nur
die vier Desktop-Plattformen und lässt APK und FreeBSD-Server stehen. Jedes
Desktop-Archiv enthält einen Ordner `Inferno-<Version>-<Plattform>/` mit
`client/` (macOS: `Inferno.app`), `server/`, `deploy/`
(Beispielkonfiguration, systemd-Unit, Caddyfile), `README.md`,
`README.de.md`, `LICENSE` und `THIRD-PARTY-NOTICES.md`. Das FreeBSD-Archiv
enthält nur den Server und eine `README-FreeBSD.md`.

Das Packaging-Skript bricht ab, sobald eine Eingabe fehlt – auch die APK unter
`bin/publish/android/Inferno-Android-<Version>.apk`. Die iOS-IPA entsteht nur in
GitHub Actions (`ios.yml`).

## Release-Artefakte prüfen

Nach dem Packen (`package-release.sh` legt alles unter `bin/release` ab und
schreibt die Prüfsummen aller Archive zusätzlich nach `SHA256SUMS`):

```bash
version=$(sed -n 's/.*<Version>\(.*\)<\/Version>.*/\1/p' Directory.Build.props | head -1)
sha256sum "bin/release/Inferno-$version-linux-x64.tar.gz"
sha256sum "bin/release/Inferno-$version-win-x64.zip"
```

Die Prüfsummen sollten zusammen mit dem Release veröffentlicht werden. Unter
Windows kann der Empfänger sie mit PowerShell prüfen (`<Version>` steht für
die Versionsnummer im Dateinamen):

```powershell
Get-FileHash .\Inferno-<Version>-win-x64.zip -Algorithm SHA256
```

## Kurz gesagt

- **.NET 10 kann keine MSI/Setup-Datei von sich aus erzeugen.**
- **Self-contained Publish + Inno Setup** ist der einfachste Windows-Installer.
- **WiX** ist der Weg, wenn es wirklich eine MSI sein muss.
- **Linux** bekommt am einfachsten ein `.tar.gz`; `.deb`, AppImage, Flatpak
  und Snap sind optionale Ausbaustufen.
- Der Server braucht keinen grafischen Installer: Tarball, systemd oder Docker
  sind die üblichen Wege.
