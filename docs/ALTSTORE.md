# AltStore / iOS-IPA

Der iOS-Client wird über GitHub Actions auf einem macOS-Runner als
**unsignierte IPA** gebaut. AltStore Classic signiert die App beim
Installieren mit dem eigenen Apple-Account.

## Build

Workflow: `.github/workflows/ios.yml`

- automatisch für jedes Release, das `release.yml` nach einer
  Versionsänderung anlegt; die IPA hängt dann am Release
- manuell: Actions → **iOS unsigned IPA** → *Run workflow*; ohne
  Release-Tag entsteht nur das Artifact
- Artifact: `inferno-ios-ipa`
- Release-Asset: `Inferno-<Version>-ios.ipa` und
  `Inferno-<Version>-ios.ipa.sha256` mit der SHA-256-Prüfsumme

Der Build läuft auf `macos-26` mit Xcode 26 und dem .NET-10-iOS-Workload.
Code-Signing ist deaktiviert; die IPA enthält nur `Payload/Inferno.Client.app`.

## AltStore-Quelle

Quelldatei: [`altstore/source.json`](../altstore/source.json)

In AltStore Classic unter **Sources → Add Source** eintragen:

```text
https://raw.githubusercontent.com/rWin-exe/inferno-messenger/main/altstore/source.json
```

Die IPA wird von AltStore mit dem lokalen Entwicklerzertifikat signiert; ein
kostenloser Apple-Account funktioniert (7-Tage-Ablauf), ein bezahlter Account
verlängert die Laufzeit.

### Lokal testen

`scripts/serve-altstore.sh` serviert eine AltStore-Quelle im LAN, etwa um
eine IPA vor dem Release zu prüfen. Es nimmt die IPA unter `artifacts/`; ist
dort keine, lädt es die des GitHub-Release mit `gh` herunter:

```bash
./scripts/serve-altstore.sh
# z. B.:
#   http://192.168.1.50:8787/source.json
```

Das iPhone muss sich im selben Netzwerk befinden. Bei abweichender Adresse:

```bash
ALTSTORE_HOST=192.168.1.50 ALTSTORE_PORT=8787 ./scripts/serve-altstore.sh
```

Falls AltStore die HTTP-LAN-Quelle ablehnt, den lokalen Server über einen
HTTPS-Tunnel veröffentlichen (z. B. `cloudflared tunnel --url
http://127.0.0.1:8787`) und die HTTPS-URL verwenden.

## Wichtige Grenzen

- Die IPA ist **unsigniert**. Ohne AltStore/AltServer oder einen anderen
  Sideload-Signer lässt sie sich nicht installieren.
- App Store / TestFlight sind damit nicht möglich.
- Globales Push-to-Talk, Hintergrundzustellung (APNs) und
  Hintergrund-Bildschirmfreigabe fehlen; native Benachrichtigungen mit
  Schnellantwort und die ReplayKit-Freigabe im Vordergrund sind enthalten
  (siehe [IOS.md](IOS.md)).
- Die App wurde noch nicht auf echter iOS-Hardware verifiziert.
- `size` in `source.json` ist die Größe der IPA in Bytes und muss nach
  jedem neuen IPA-Build aktualisiert werden.

## Lokal auf macOS

```bash
dotnet workload install ios
./scripts/build-ios.sh
```

Das Skript erzeugt einen Debug-Build für Geräte (`ios-arm64`), ohne
Signaturidentität unsigniert. Für eine IPA den Workflow verwenden oder mit
`dotnet publish` und deaktiviertem Codesigning arbeiten.
