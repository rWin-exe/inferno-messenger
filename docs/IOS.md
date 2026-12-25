# iOS-Client bauen

Der iOS-Head liegt unter `src/Inferno.Client.iOS`. Die Oberfläche teilt er
sich mit dem Android-Client (`src/Inferno.Client.Mobile`, siehe
[Architektur](ARCHITECTURE.md#mobile-clients)); im Head liegen nur die
iOS-Plattformschicht und `Platform/MobilePlatform.cs`.

## Voraussetzungen

- macOS mit der Xcode-Version, die der iOS-Workload verlangt (die CI nutzt
  .NET SDK 10.0.302 mit Xcode 26.6)
- .NET 10 SDK
- iOS-Workload: `dotnet workload install ios`
- Zielgeräte: iOS 15.0 oder neuer (arm64)
- Für echte Geräte/App-Store: Apple-Developer-Konto, Zertifikat und
  Provisioning Profile

Ein iOS-Build ist **auf Linux/Windows nicht möglich**. Das Projekt lässt sich
dort anzeigen, aber nicht kompilieren oder signieren.

## GitHub Actions / AltStore

Der Workflow `.github/workflows/ios.yml` baut auf einem macOS-26-Runner eine
unsignierte IPA und hängt sie an das Release. Ein manueller Lauf kann über die
Eingabe `runner` ein anderes Image wählen (z. B. `macos-15`, wenn für
`macos-26` kein Runner frei ist). Dort fehlt das vom Workload verlangte Xcode;
der Lauf kompiliert dann nur C# und XAML zur Verifikation und erzeugt keine
IPA. Die AltStore-Quelle liegt unter
[`altstore/source.json`](../altstore/source.json); Details stehen in
[ALTSTORE.md](ALTSTORE.md). Eine IPA vor dem Release testen lässt sich mit
`./scripts/serve-altstore.sh` im LAN.

## Lokaler Build

Einen Simulator-Build gibt es nicht (siehe „Stand und Grenzen“): Ein
einfaches `dotnet build` zielt auf den Simulator und scheitert an SoundFlow.
Für einen Debug-Build fürs Gerät:

```bash
./scripts/build-ios.sh
```

Ohne Signaturidentität baut das Skript unsigniert – das prüft den Code, lässt
sich aber nicht installieren. Mit `CODESIGN_KEY="Apple Development: …"` und
`CODESIGN_PROVISION="…"` entsteht ein signierter Build.

## Gerät / Release

```bash
dotnet publish src/Inferno.Client.iOS/Inferno.Client.iOS.csproj \
  -f net10.0-ios -c Release \
  -p:ArchiveOnBuild=true \
  -p:RuntimeIdentifier=ios-arm64 \
  -p:CodesignKey="Apple Distribution: …" \
  -p:CodesignProvision="…"
```

Die Bundle-ID ist `net.inferno.messenger.ios`.

## Stand und Grenzen

- Die mobilen Views, Login, Chat, Flüstern, Einstellungen, Admin, Suche,
  private Räume und Bildvorschau sind aus dem Android-Client übernommen.
- Die App verbindet sich nur über HTTPS; die `Info.plist` enthält keine
  Ausnahme von App Transport Security. Eine Einladung wird in das
  Serverfeld eingefügt oder als `inferno:`-Link geöffnet: Die `Info.plist`
  meldet das Schema an (`CFBundleURLTypes`), Avalonia reicht den Link als
  Aktivierung an die App weiter. Ein Tipp auf den Link oder der QR-Code in
  der Kamera-App sollte Inferno mit allem ausgefüllt öffnen; geprüft ist das
  auf einem iPhone noch nicht. Einen eigenen QR-Scanner hat die iOS-App
  noch nicht (siehe [OPEN-ITEMS.md](OPEN-ITEMS.md#bedienung)).
- Voice nutzt dieselbe SoundFlow-/Opus-Pipeline; AVAudioSession ist mit
  `PlayAndRecord`/`VoiceChat`, Bluetooth und Background-Audio konfiguriert.
  Die Mikrofonfreigabe wird nach der Anmeldung angefragt.
- Native lokale Benachrichtigungen (`UserNotifications`) mit Ton,
  Berechtigungsdialog und Text-Schnellantwort sind implementiert. Eine
  Nachrichtenzustellung per APNs bei beendeter App ist nicht enthalten.
- ReplayKit-Bildschirmfreigabe funktioniert im Vordergrund. Für Aufnahme bei
  gesperrter/beendeter App wäre eine Broadcast-Extension nötig.
- Downloads liegen in `Documents/Inferno` und sind dank File-Sharing in der
  Dateien-App sichtbar; Safe-Area-Padding ist auf dem Root-View aktiv.
- Globales Push-to-Talk ist in der iOS-Sandbox nicht umsetzbar.
- Ein Simulator-Build ist mit dem aktuellen Voice-Stack nicht möglich:
  `SoundFlow 1.4.2` enthält für iOS nur `ios-arm64`-Natividateien und kein
  `iossimulator`-Slice. Der Geräte-Build (`ios-arm64`) funktioniert; für
  Laufzeittests ist ein physisches Gerät nötig.
- Der Build läuft auf GitHub Actions (macOS 26, Xcode 26.6, .NET 10.0.302)
  erfolgreich durch und erzeugt eine unsignierte IPA. Die IPA wurde noch nicht
  auf echter iOS-Hardware installiert oder zur Laufzeit getestet.
