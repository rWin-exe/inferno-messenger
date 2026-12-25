# Inferno für Android

Der Android-Client ist ein eigener Avalonia-Android-Build. Er verwendet dieselben
Server-Endpunkte, SignalR-Ereignisse, Emoji-Daten und den gemeinsamen Voice-
Transport wie der Desktop-Client. Die Oberfläche teilt er sich mit dem
iOS-Client (`src/Inferno.Client.Mobile`, siehe
[Architektur](ARCHITECTURE.md#mobile-clients)); im Head liegen nur die
Android-Plattformschicht und `Platform/MobilePlatform.cs`.

## Voraussetzungen

- .NET 10 SDK mit dem **Android-Workload**
- Android SDK Platform 36 (API 36) und Build-Tools 36
- JDK 17
- Ein Android-Gerät oder Emulator mit Android 7.0 (API 24) oder neuer

Der Workload wird einmalig installiert:

```bash
dotnet workload install android
export ANDROID_HOME="$HOME/Android/Sdk"
```

`scripts/build-android.sh` nutzt das Android SDK unter `$ANDROID_HOME`
(Standard `~/Android/Sdk`) und das .NET SDK aus `$DOTNET_BIN` (Standard
`dotnet`). Fehlt diesem der Android-Workload, weicht das Skript auf
`~/.dotnet10/dotnet` aus, sofern vorhanden, und bricht sonst mit einem Hinweis
ab.

## Bauen

```bash
./scripts/build-android.sh
```

Das fertige, installierbare APK liegt danach unter:

```text
bin/publish/android/Inferno-Android-<Version>.apk
```

Alternativ direkt:

```bash
dotnet build src/Inferno.Client.Android/Inferno.Client.Android.csproj -c Release
```

### GitHub Actions

`.github/workflows/android.yml` baut bei jedem Push das Release-APK und
startet es anschließend auf einem API-34-Emulator
(`scripts/ci/android-emulator-smoke.sh`). Der Lauf schlägt fehl, wenn die App
nach dem Start nicht mehr läuft oder eine `FATAL EXCEPTION` geloggt wurde; die
Startzeilen aus logcat stehen im Job-Log. Das APK wird höchstens 14 Tage als
Artifact aufbewahrt; die wöchentliche Bereinigung
(`.github/workflows/cleanup-artifacts.yml`) behält nur das neueste.

## Installieren

```bash
adb install -r bin/publish/android/Inferno-Android-*.apk
```

Beim ersten Start fragt Android nach dem Mikrofonzugriff. Der Zugriff wird nur
für Voice benötigt; Textchat funktioniert auch ohne.

## Mit einem Server verbinden

1. Serveradresse eintragen, zum Beispiel `https://192.168.1.20:5443`. Die
   App verbindet sich nur über HTTPS.
2. Bei einem selbstsignierten Server zeigt die App beim ersten Verbinden den
   Schlüsselcode des Servers (acht Vierergruppen) und fragt: **Vertrauen**
   oder **Abbrechen**. Erst vertrauen, wenn er mit dem übereinstimmt, den
   der Betreiber nennt („Server key code“ im Serverlog).
3. Anmelden oder ein Konto erstellen: mit Einladungscode, ohne ihn nur auf
   einem offenen Server. Das erste Konto eines neuen Servers braucht den
   Setup-Code aus dessen Log.

Mit einer Einladung geht es kürzer: **Einladung scannen** nimmt den QR-Code
über die Kamera-App auf (nur auf Geräten mit Kamera), oder die kopierte
Zeile (`INFERNO:J:…`) wird in das Serverfeld eingefügt. Die App übernimmt
Adresse, Serverschlüssel und Einladungscode und wechselt zur Registrierung;
die Frage nach dem Vertrauen entfällt.

Es geht auch ohne die App vorher zu öffnen: Die Zeile ist ein
`inferno:`-Link, und die App meldet das Schema bei Android an
(`MainActivity`, `ACTION_VIEW` mit `DEFAULT` und `BROWSABLE`, das Schema
klein und groß geschrieben, weil der QR-Code es in Großbuchstaben trägt).
Ein Tipp auf den Link oder der QR-Code, mit der Kamera-App gescannt, öffnet
Inferno mit allem ausgefüllt. Läuft die App schon, kommt der Link in ihr an
(`singleTask`) statt in einer zweiten Activity. Das Konto legt man danach
selbst an; ist die App angemeldet, sagt sie, ob die Einladung zu ihrem
Server gehört, oder bietet an, sich abzumelden.

Für den Android-Emulator ist der Host-Rechner über `https://10.0.2.2:5443`
erreichbar. Ein `adb reverse tcp:5443 tcp:5443` funktioniert ebenfalls, wenn der
Server auf dem Host an Port 5443 lauscht.

## Funktionsumfang

- Anmeldung, Registrierung (auch per Einladung, gescannt oder eingefügt),
  2FA-Code und automatische Sitzungswiederherstellung
- Räume, Flüstern, Kontakte, Online-Mitglieder und Live-Präsenz
- Nachrichten senden, Antworten anzeigen, Reaktionen und Picker mit den
  vollständigen Unicode-Emojis
- Nachrichtenaktionen: Antworten, Zitieren, Kopieren, Bearbeiten und Löschen
  mit einer mobilen Bestätigung; Antwort- und Bearbeitungsleiste über dem
  Composer
- Emoji-Hauttonvarianten per langem Drücken
- Datei-Anhänge über den Android-Dateiauswahldialog (sofern der Server sie
  erlaubt)
- Systembenachrichtigungen für neue Raum- und Flüsternachrichten mit
  Benachrichtigungskanal und Klick-zum-Öffnen; die Berechtigung wird beim ersten
  Start angefragt
- Passkey-Login über den Systembrowser; den dort angezeigten sechsstelligen
  Code gibt man anschließend in der App ein
- Bildschirmfreigabe über Androids `MediaProjection` inklusive
  Foreground-Service, Berechtigungsdialog, JPEG-Frame-Upload und mobiler
  Empfängeransicht
- Globales Push-to-Talk über einen optionalen Bedienungshilfen-Dienst
  (Lautstärke-leiser-Taste); die Freigabe erfolgt in den Android-Einstellungen
- Gespräche immer Ende-zu-Ende-verschlüsselt, mit Statusanzeige, sichtbarer
  Sicherheitsnummer und einem roten Hinweis samt Schlüsselsymbol in der
  Mitgliederliste, wenn einem Teilnehmer der Schlüssel fehlt
- Voice beitreten/verlassen, Stummschalten, Ton deaktivieren; der Voice-Transport
  nutzt die SoundFlow-Miniaudio-Backends für Android
- Voice im Hintergrund: Während eines Gesprächs läuft ein Vordergrunddienst
  vom Typ „Mikrofon“ (`FOREGROUND_SERVICE_MICROPHONE`) mit einer
  Benachrichtigung samt „Stumm“ und „Verlassen“. Ohne ihn liefert Android ab
  Version 11 einer App im Hintergrund nur Stille vom Mikrofon. Er startet beim
  Beitreten (die App ist dann im Vordergrund) und endet mit dem Gespräch.
- Profil (Anzeigename und Status) direkt in der App bearbeiten

## Bewusste Grenzen

- Globales PTT benötigt die ausdrückliche Freigabe des Inferno-
  Bedienungshilfen-Dienstes. Er belegt die Lautstärke-leiser-Taste nur während
  eines Gesprächs mit Push-to-Talk und konsumiert dann deren
  Lautstärkeänderung.
- Der Vordergrunddienst für Voice und das Öffnen der Unterhaltung aus einer
  Benachrichtigung sind gebaut, aber nicht auf einem Gerät geprüft. Bei erzwungener Beendigung des
  App-Prozesses liefert Android keine globalen Tastendrücke mehr.
- Passkey-, Benachrichtigungs-, Downloadordner- und Antworten-Flow sind
  implementiert, aber auf echter Hardware noch nicht abschließend verifiziert.
- Gespräche sind auch auf Android immer Ende-zu-Ende-verschlüsselt. Der
  Schlüsselaustausch gegen den echten Server, die übereinstimmende
  Sicherheitsnummer und die Entschlüsselung in beide Richtungen wurden geprüft:
  Ein temporärer ADB-Diagnoseframe von Android wurde vom Desktop empfangen und
  entschlüsselt. Die akustische Abnahme auf echter Hardware steht noch aus.
- Jedes GitHub-Release enthält `Inferno-Android-<Version>.apk` samt `.sha256`.
  Mit den Secrets `ANDROID_KEYSTORE_BASE64`, `ANDROID_KEYSTORE_PASSWORD`,
  `ANDROID_KEY_ALIAS` und `ANDROID_KEY_PASSWORD` signiert die Release-Pipeline
  es mit einem festen Schlüssel. Ohne sie signiert sie das APK einer
  Vorabversion (0.x) mit einem Wegwerfschlüssel und schreibt in den Release,
  dass es keine andere Installation aktualisiert; ab 1.0 baut sie ohne
  Schlüssel kein APK und veröffentlicht kein Release. Den Schlüssel einmal
  erzeugen, etwa mit
  `keytool -genkeypair -v -keystore inferno-release.keystore -alias inferno -keyalg RSA -keysize 4096 -validity 10000`,
  sicher aufbewahren (ohne ihn lässt sich keine installierte App mehr
  aktualisieren) und Base64-kodiert als `ANDROID_KEYSTORE_BASE64` hinterlegen.
  Lokale Builds verwenden den lokalen Debug-Schlüssel. Für den Play Store ist
  ein eigener Release-Keystore erforderlich.

## Verifiziert

Der Build wurde gegen .NET 10 / Android API 36 gebaut und auf einem
Android-14-x86_64-Emulator gestartet. Geprüft wurden Login/Sitzung, Raumwechsel,
Nachrichtenversand, Reaktionen, Präsenz, Emoji-Picker inklusive Varianten,
Profil-Rahmen, Nachrichtenaktionen, Benachrichtigungskanal und
Hintergrundbenachrichtigungen, Bildschirmfreigabe inklusive Frame-Upload und
Empfängeransicht sowie Voice-Beitritt/-Verlassen. Globales PTT wurde mit einer
injizierten Hardware-Lautstärketaste geprüft. Die Voice-Verschlüsselung wurde
mit einem echten Android-Client und der Desktop-App gegen den laufenden Server
geprüft: Schlüsselaustausch und Sicherheitsnummer stimmten überein, und
eingehende Desktop-E2EE-Frames wurden auf Android entschlüsselt. Umgekehrt
wurde ein Android-E2EE-Diagnoseframe über den echten Server an den Desktop
gesendet, dort empfangen und erfolgreich entschlüsselt. Der temporäre
Testempfänger wurde anschließend aus dem Release-Code entfernt. Die
akustische Audioabnahme auf echter Hardware steht weiterhin aus. Der
Passkey-Flow wurde gebaut, aber nicht gegen einen echten Browser
abgeschlossen; Audioaufnahme und -wiedergabe wurden auf dem Emulator ohne
Audioausgabe nicht akustisch bewertet. Echte Geräte sollten vor einem
Voice-Rollout separat getestet werden.
