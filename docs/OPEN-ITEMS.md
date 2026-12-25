# Offene Punkte und bewusste Grenzen

Stand: 14.12.2026

Dieses Dokument listet, was noch offen ist: was gebaut, aber nicht auf
echten Geräten oder Systemen geprüft ist, offene Befunde aus Audits und
Reviews und bewusste Grenzen. Es ist keine Feature-Wunschliste. Erledigtes
steht im [CHANGELOG](../CHANGELOG.md), nicht hier.
Übernimmt ein Paket der [ROADMAP](ROADMAP.md) einen Punkt, steht das dabei
(„ROADMAP, Paket N“).

## Externe Verifikation erforderlich

iOS, macOS, natives Windows, echte Android-Geräte und Wayland werden gebaut,
aber in der Entwicklungsumgebung nicht ausgeführt. Was davon abhängt, steht
hier, nach System geordnet.

### Android

- [ ] **Oberfläche auf einem Gerät:** Bildvorschau, erweiterte
      Einstellungen, Downloadordner-Picker, Antworten aus Benachrichtigungen,
      Benachrichtigungssounds, Zwei-Spalten-Navigation, Edge-Swipes, „Nicht
      stören“ und die Zurück-Hierarchie sind gebaut, aber nicht vollständig
      auf einem physischen Gerät durchgeklickt, ebenso wenig die
      Anmeldemaske mit Vertrauensfrage, „Einladung scannen“ und Setup-Code.
      Für umfangreiche Interaktionen war der Emulator unzuverlässig.
- [ ] **Schnellantwort:** Der RemoteInput-Flow und der Hintergrundversand
      über den HTTP-Endpunkt sind nicht auf einem physischen Gerät und nicht
      gegen aggressives Batteriemanagement getestet.
- [ ] **Voice im Hintergrund:** Der Mikrofon-Vordergrunddienst mit
      Stumm/Verlassen-Benachrichtigung ist gebaut (Release-Build ohne
      Warnungen, Manifest geprüft), lief aber auf keinem Gerät. Zu prüfen:
      Mikrofon bei ausgeschaltetem Bildschirm, Knöpfe der Benachrichtigung,
      Ende des Dienstes mit dem Gespräch.
- [ ] **Gespräch ohne Schlüssel und Keystore:** Die rote Statuszeile, die
      Meldung „… hat keinen Schlüssel“ und das rote Schlüsselsymbol in der
      Mitgliederliste sind auf dem Desktop geprüft, auf Android und iOS nur
      gebaut. Ebenso der Android Keystore und die iOS-Keychain als
      Schlüsselbund des Schlüsselspeichers (ROADMAP, Paket 10).
- [ ] **QR-Scanner:** `AndroidQrScanner` (ein Foto über die Kamera-App,
      für neue Geräte, Einladungen und Sicherheitsnummern) ist gebaut und
      das Lesen der Codes in Tests geprüft, aber auf keinem echten Gerät
      gelaufen.
- [ ] **`inferno:`-Links:** Intent-Filter der `MainActivity` (`VIEW`,
      `DEFAULT`, `BROWSABLE`, Schema `inferno` und `INFERNO`) und
      `singleTask` sind gebaut und im erzeugten Manifest geprüft
      (Release-Build ohne Warnungen). Dass Avalonia.Android 12.2.1 den Link
      beim Start (`OnCreate`) und bei laufender App (`OnNewIntent`) als
      `ProtocolActivatedEventArgs` meldet, ist am Code des Pakets
      nachgesehen, nicht auf einem Gerät. Zu prüfen: Tipp auf einen Link
      (Browser, Messenger), QR-Code mit der Kamera-App (Google Kamera, Lens,
      ein Scanner, der `INFERNO:` groß lässt), Kaltstart und laufende App,
      kein zweites Öffnen nach Neuaufbau der Activity oder aus „Zuletzt
      verwendet“; dazu, dass Benachrichtigungen, „Einladung scannen“ und die
      Bildschirmfreigabe mit `singleTask` weiter wie bisher ankommen.
- [ ] **Weitere Pfade ohne Gerätetest:** Die Bildschirmfreigabe sendet über
      `LatestFrameUploader` (ein Upload zur Zeit, das neueste Bild gewinnt)
      und kodiert Bilder auf einem eigenen HandlerThread; Kopien
      hochgeladener Dateien werden nach dem Upload aus dem Cache der App
      gelöscht; die Push-to-Talk-Bedienungshilfe ist außerhalb eines Anrufs
      nie scharf; eine Benachrichtigung öffnet ihre Unterhaltung, auch wenn
      sie die App erst startet. Die Passkey-Anmeldung und die akustische
      Abnahme von Voice stehen ebenfalls aus (siehe
      [ANDROID.md](ANDROID.md#bewusste-grenzen)).

### iOS

- [ ] **App auf echter Hardware:** Der iOS-Head nutzt dieselbe Mobile-UI wie
      Android (`src/Inferno.Client.Mobile`). Der Workflow baut eine
      unsignierte IPA (AltStore). Native lokale Benachrichtigungen mit
      Schnellantwort und Ton, ReplayKit-Freigabe im Vordergrund (über
      `LatestFrameUploader`), Background-Audio, Mikrofonfreigabe,
      Dateien-App-Zugriff und Safe-Area sind gebaut. Die IPA wurde noch
      nicht auf echter iOS-Hardware installiert oder zur Laufzeit getestet.
      Nicht gebaut sind APNs bzw. die Zustellung ohne aktive Verbindung und
      die Bildschirmfreigabe im Hintergrund; globales Push-to-Talk ist auf
      iOS nicht umsetzbar.
- [ ] **`scripts/build-ios.sh` auf einem Mac:** Das Skript baut wie der
      Workflow für Geräte (`-r ios-arm64`); ein lokaler Lauf auf einem Mac
      steht aus.
- [ ] **`inferno:`-Links:** `CFBundleURLTypes` steht in der `Info.plist`;
      Avalonia.iOS 12.2.1 meldet `openURL` (App-Delegate, Szenen und die
      Links beim Verbinden einer Szene, also auch beim Kaltstart) als
      Aktivierung, am Code des Pakets nachgesehen. Der iOS-Head ist mit
      dieser Änderung nicht gebaut (kein iOS-Workload in der
      Entwicklungsumgebung). Zu prüfen: Link aus Safari und Nachrichten,
      QR-Code mit der Kamera-App, Kaltstart und laufende App.

### macOS

- [ ] **Laufzeit:** Die macOS-x64-/arm64-Bundles werden cross-kompiliert,
      sind aber nicht signiert oder notarisiert und wurden nicht auf echter
      macOS-Hardware gestartet. Gatekeeper-Freigabe, die nativen Audio- und
      Benachrichtigungspfade sowie `terminal-notifier`/`osascript` brauchen
      einen Test auf einem Mac.
- [ ] **`Inferno.app` und `inferno:`-Links:** `scripts/macos-app-bundle.sh`
      ist unter Linux gelaufen, im Test mit einem Platzhalter und von Hand
      mit einem echten `osx-arm64`-Publish (App-Host mit Ad-hoc-Signatur und
      macOS 12.0 als Mindestversion, `Info.plist` mit `plistlib` gelesen;
      `plutil` gibt es dort nicht). Gestartet wurde das Bundle auf keinem
      Mac. Avalonia.Native 12.2.1 meldet
      geöffnete URLs (`UrlsOpened`) als Aktivierung, am Code des Pakets
      nachgesehen. Zu prüfen: Start aus dem Archiv (Gatekeeper, Dock-Name),
      Mikrofonfrage mit dem Text der `Info.plist`, Link aus Safari bei
      laufender und bei geschlossener App (ob der Link beim Kaltstart erst
      nach dem Abonnieren in `OnFrameworkInitializationCompleted` ankommt).

### Windows

- [ ] **Laufzeit:** Benachrichtigungs-Klick, Tray-Menü, Audio-Ein- und
      -Ausgabe, globales Push-to-Talk, Screen Capture sowie ein Fokus- und
      Screenreader-Audit brauchen einen echten Windows-Host oder eine VM.
      Die Windows-CI baut und testet nur.
- [ ] **Windows-Dienst:** Die Integration (`AddWindowsService`) ist eingebaut
      und baut für Windows, wurde aber nicht unter Windows ausgeführt. Die
      systemd-Seite ist nachgewiesen (`READY=1`/`STOPPING=1` an einem
      nachgestellten Benachrichtigungs-Socket).
- [ ] **Fensterfreigabe:** Die Fensterkoordinaten stammen aus
      `GetWindowRect` (primärer Monitor), `gdigrab desktop` beginnt aber am
      Ursprung des virtuellen Bildschirms; mit einem Monitor links oder
      oberhalb des primären wird der falsche Ausschnitt geteilt, maximierte
      Fenster ragen über den Rand. Lösung: `gdigrab -i title=…` oder Offsets
      umrechnen – nur auf echtem Windows prüfbar. Anders als unter Linux
      bleibt es ein fester Ausschnitt, der einem verschobenen Fenster nicht
      folgt.
- [ ] **`inferno:`-Links:** Die Werte unter
      `HKCU\Software\Classes\inferno` sind als Liste in Tests geprüft,
      geschrieben wurden sie nie unter Windows. Zu prüfen: Klick in Edge,
      Chrome und Firefox (mit ihrer Rückfrage), Start mit Link, zweiter
      Start mit Link, ein verschobener Ordner (der Befehl wird neu
      geschrieben), ein Pfad mit Leerzeichen, ein angehängtes `/`.

### Linux-Desktops

- [ ] **`inferno:`-Links außerhalb von GLib:** Geprüft unter X11 (Xvfb)
      mit der veröffentlichten App und GIO in einem eigenen Profil
      (`gio mime`, `gio open`): Desktop-Datei und `mimeapps.list` beim
      Start, zweiter Start mit Link, Kaltstart mit Link (abgemeldet und mit
      gespeicherter Sitzung),
      angemeldet auf demselben und auf einem anderen Server, ein Link ohne
      Einladung. Nicht geprüft: KDE Plasma (KService), die Rückfrage der
      Browser (Firefox, Chromium) und eine Wayland-Sitzung.

### Linux mit Wayland

- [ ] **Desktop-Toast:** Die Positionierung ist unter X11 und Windows
      deterministisch; einzelne Wayland-Compositor-Konfigurationen können
      Topmost- und Positionierungsregeln einschränken.
- [ ] **Bildschirmfreigabe:** Braucht eine echte Wayland-Sitzung mit
      `xdg-desktop-portal` und PipeWire. Unterstützt werden X11 und Windows.

### Hardware, Docker und FreeBSD

- [ ] **Audiogeräte:** USB- und Bluetooth-Headsets unter Windows (WASAPI),
      macOS (Core Audio) und Android (AAudio) im Gespräch abziehen und
      wieder anstecken; prüfen, dass der Watchdog nicht unnötig neu öffnet
      (Ruhezustand, Bildschirmsperre). Unter Linux mit PulseAudio und
      virtuellen Geräten nachgewiesen (siehe [VOICE.md](VOICE.md),
      „Audiogeräte“).
- [ ] **Zwei-Endpunkt-Latenz:** Eine belastbare Ende-zu-Ende-Messung braucht
      einen zweiten PC mit eigener Audio-Hardware und synchronisierten Uhren
      oder eine Loopback-Messung.
- [ ] **Barrierefreiheit:** Ein vollständiges Fokus- und Screenreader-Audit
      mit echten Assistenzsystemen (NVDA, Orca, VoiceOver) steht aus; es
      gehört zur Prüfung unter Windows und macOS. Vorhanden sind zyklische
      Tab-Navigation in allen Fenstern, **F6/Shift+F6** im Hauptfenster
      (Raumliste, Chat, Mitgliederbereich, Composer), sichtbare Fokusringe,
      Screenreader-Namen und Live-Toasts.
- [ ] **Docker-Image:** Die CI baut kein Image; ein Build mit dem aktuellen
      Stand steht aus. Zu prüfen: Image-Build, Start als
      Nicht-root-Benutzer `app`, `/healthz`, `/readyz`, der interne
      `--healthcheck` und die Server-Info.
- [ ] **FreeBSD-Server:** Die Release-Pipeline baut den Server für
      `freebsd-x64` mit den Community-Runtime-Paketen. Die Laufzeit auf
      FreeBSD 14/15 und die Abhängigkeiten (OpenSSL aus dem Basissystem,
      SQLite über `libe_sqlite3.so` → `libsqlite3.so`, ICU, libinotify,
      libunwind) sind nicht auf FreeBSD geprüft. Ein FreeBSD-Desktop-Client
      wird wegen fehlender nativer SkiaSharp- und HarfBuzz-Pakete nicht
      angeboten.

## Verschlüsselung

- [ ] **Linux ohne Secret Service:** Dort schützen nur die Dateirechte den
      Schlüsselspeicher; jeder Prozess des Nutzers kann ihn lesen. Die App
      sagt das, ändern kann es nur ein Schlüsselbund auf dem System.
- [ ] **Andere Programme desselben Nutzers:** Auf Windows (DPAPI) und Linux
      (Secret Service) kann jedes Programm, das als derselbe Nutzer läuft,
      den Schlüssel erfragen. Nur Android, iOS und macOS (Zugriff je App)
      grenzen ihn auf Inferno ein.
- [ ] **Gestohlenes Gerät, nicht durchgeklickt:** Neuer
      Wiederherstellungsschlüssel beim Entfernen, sein Abgleich zwischen den
      Geräten und „Konto-Identität erneuern“ samt Tresor sind gebaut und mit
      echten Clients am Server geprüft, aber nicht in zwei echten Apps
      durchgeklickt. Die Konto-Identität erneuert der Besitzer von Hand; ein
      entferntes Gerät hält die alte, bis er das tut (siehe
      [SECURITY.md](SECURITY.md), „Bekannte Grenzen“).
- [ ] **Forward Secrecy nur für selbstlöschende Nachrichten:** Gewöhnlicher
      Verlauf liegt über den Tresor jedem bestätigten Gerät offen; ein
      gestohlenes Gerät liest ihn (gewollt, siehe
      [SECURITY.md](SECURITY.md)). Abgelaufene selbstlöschende Nachrichten
      öffnet es nicht mehr, sobald ihre Empfangsschlüssel gelöscht sind
      (höchstens 90 Tage nach dem Wechsel).
- [ ] **Selbstlöschende Nachrichten, Grenzen:** Timer, seine Änderungen und
      Ablaufzeiten sind Metadaten, die der Server kennt. Jede Änderung des
      Timers steht als Zeile im Verlauf („Anna hat selbstlöschende
      Nachrichten auf 1 Tag gestellt.“), eine ohne gültige Signatur mit
      Warnzeichen; ein Server kann Änderungen weglassen, aber nicht erfinden
      oder verändern. Eine Änderung vor der ältesten geladenen Nachricht
      erscheint erst, wenn der Anfang des Verlaufs geladen ist; gezeigt
      werden die neuesten 200. Nach dem Ersetzen einer Konto-Identität
      tragen ältere Änderungen dieses Mitglieds das Warnzeichen. Geprüft mit
      Unit-Tests, Integrationstests und einem Test der mobilen View, auf dem
      Desktop mit zwei echten Apps (die Zeile erscheint bei beiden sofort
      und nach erneutem Öffnen an derselben Stelle); die mobile Ansicht
      nicht auf einem Gerät.
- [ ] **„Verifiziert“ auf allen Geräten des Kontos:** Die Verifizierungen
      liegen verschlüsselt im Tresor und gelten auf jedem bestätigten Gerät
      (siehe [SECURITY.md](SECURITY.md), „Verifizierungen im Tresor“).
      Gebaut und mit echten Clients am Server geprüft: zwei Geräte,
      Zurücknehmen, gleichzeitige Änderungen, ein neues und ein mit dem
      Wiederherstellungsschlüssel eingerichtetes Gerät, ein entferntes
      Gerät, eine ältere Revision, eine andere Identität auf einem neuen
      Gerät, eine nur bestätigte Änderung. Nicht durchgeklickt: zwei echte Apps, die das Häkchen
      voneinander übernehmen. Offen bleibt: Akzeptierte Identitäten nicht
      verifizierter Kontakte (Vertrauen beim ersten Kontakt) gelten weiter
      je Gerät.

## Bedienung

- [ ] **Bilder im Verlauf:** Ein Bild erscheint als Anhang mit Vorschau-
      und Download-Knopf; angezeigt wird es erst auf Klick, im Leuchtkasten.
      Vorschaubilder direkt im Verlauf hießen, Bilder anderer ohne Zutun zu
      laden, zu entschlüsseln und zu dekodieren. Das kostet Datenvolumen und
      vergrößert die Angriffsfläche (Bild-Decoder). Offen, ob und mit
      welcher Grenze (Größe, nur Kontakte, Einstellung).
- [ ] **Wiederherstellungsschlüssel drucken:** Der Dialog bietet Kopieren
      und „Als Datei speichern“; gedruckt wird über die gespeicherte Datei.
      Ein eigener Druckknopf fehlt (Avalonia bringt keinen Druckdialog mit).
- [ ] **Folgen von „immer verschlüsselt“:** Wer sich noch auf keinem Gerät
      angemeldet hat, kann Nachrichten aus dieser Zeit nie lesen. Die Suche
      in Flüstern und privaten Räumen lädt und öffnet den Verlauf bei jedem
      Öffnen neu (es gibt keinen Suchindex auf dem Datenträger); bei sehr
      langen Gesprächen dauert das, mit Fortschritt und abbrechbar.
- [ ] **Neues Gerät:** Bis es bestätigt ist, zeigen alte Nachrichten
      „Nachricht kann nicht entschlüsselt werden“; danach liest es den
      Verlauf aus dem Tresor. Der Hinweis auf dem neuen Gerät führt durch
      Bestätigen (Code oder QR), Wiederherstellungsschlüssel und zuletzt eine
      neue Identität. Auf dem Desktop ist der Weg mit dem Zahlencode auf
      beiden Geräten durchgespielt; der Weg mit dem Wiederherstellungsschlüssel
      und die neue Identität sind nur in Tests geprüft.
- [ ] **Geräte und Anmeldungen, Sicherheitshinweise als Karten:** Liste,
      „Entfernen“, die Anleitung „Gerät verloren?“, das Springen an
      Passwort, Passkeys und Zwei-Faktor-Anmeldung und die Karten der
      Sicherheitshinweise sind gebaut und in Tests geprüft (Server,
      View-Model-Logik). Auf dem Desktop (Linux, X11) durchgeklickt: die
      Liste, „Entfernen“ mit Rückfrage, die Karten „Neues Gerät“ und „Neue
      Anmeldung“ (auch „Nicht ich“), „Gerät verloren?“ mit „Konto-Identität
      erneuern“ bis zum neuen Wiederherstellungsschlüssel. Nicht
      durchgeklickt: das Springen an Passwort, Passkeys und
      Zwei-Faktor-Anmeldung sowie alles auf Android und iOS.
- [ ] **QR-Codes scannen:** Neue Geräte, Einladungen und
      Sicherheitsnummern scannt nur die Android-App (siehe „Android“). iOS
      und die Desktop-Clients zeigen die QR-Codes nur; dort bleiben die sechs
      Ziffern, der Vergleich der Sicherheitsnummer von Auge („Nummern stimmen
      überein“) und für Einladungen das Einfügen oder der Link (auf dem
      iPhone auch über die Kamera-App, siehe „iOS“). Für iOS fehlt ein Scanner
      (`UIImagePickerController` oder AVFoundation), für den Desktop ein
      Kamerazugriff (ROADMAP, Paket 20).
- [ ] **Verifizieren:** Das Schloss im Flüstern mit „Nummern stimmen
      überein“, „QR-Code scannen“ und „Bestätigung zurücknehmen“, die
      Kopfzeile („Verifiziert“, „Sicherheitsnummer geändert“) und die
      Zeichen in Flüsterliste, Mitglieder- und Kontaktlisten und im Voice
      sind gebaut und in Tests geprüft (Geräte-Gedächtnis, Abgleich
      gescannter Codes, zwei echte Clients am Server). Auf dem Desktop
      durchgeklickt: Vergleichen und „Nummern stimmen überein“, das Zeichen
      „Verifiziert“ in Kopfzeile, Flüsterliste, Mitglieder-, Kontakt- und
      Voice-Liste. Nicht gesehen: „Bestätigung zurücknehmen“, „Sicherheitsnummer
      geändert“ und alles auf Android und iOS, dort auch die Liste der
      Teilnehmer des Voice-Raums im Mitgliederbereich.
- [ ] **Private Räume ohne Warten:** Anlegen mit dem Code der App, Beitritt
      mit den sechs Vierergruppen, „Aufnehmen“ für Mitglieder ohne Code und
      der neue Code sind gebaut und mit echten Clients am Server geprüft.
      Auf dem Desktop durchgeklickt: Anlegen mit Code, Beitritt mit Code aus
      drei Apps, der Verwaltungsdialog. Nicht durchgeklickt: „Aufnehmen“ und
      der neue Code, auf Android und iOS gar nichts; wie der längere Code
      auf schmalen Telefonen umbricht, ist nicht gesehen. Ebenso das Voice privater Räume nur für
      Mitglieder: Schlüsselverteilung und -annahme sind mit echten Clients am
      Server geprüft (ohne Ton und ohne Bildschirmfreigabe), die Markierung
      „NICHT AUFGENOMMEN“ in der Voice-Teilnehmerliste und die Hinweise in der
      Voice-Karte und im Betrachter der Freigabe sind nicht gesehen.
- [ ] **Screenshots von echten Telefonen:** Die fünf Handy-Bilder
      (`docs/screenshots/mobile-*.png`) zeigen die Oberfläche der Handy-App
      in Telefongröße, aufgenommen unter Linux. Bilder von Android und iOS
      mit Statusleiste, Systemschrift und echter Tastatur brauchen ein Gerät
      oder einen Emulator.
- [ ] **Audiobibliothek ohne Tonhardware:** Die Handy-Tests stürzten etwa
      in jedem dritten Lauf ab, während die Einstellungen Mikrofone und
      Lautsprecher auflisteten; der Absturz kam aus der nativen
      Audiobibliothek (SoundFlow/miniaudio) und ließ sich nicht abfangen.
      Die Tests nutzen seither eine stille Engine und laufen stabil. Ob die
      App auf einem Rechner ohne jede Tonhardware ebenso abstürzen kann, ist
      nicht geklärt.
- [ ] **Bilder im Verlauf auf echten Telefonen:** Dass Android und iOS eine
      getaktete Verbindung melden (Mobilfunk, Hotspot, Datensparmodus) und
      die App dann keine Bilder von selbst lädt, ist nur gebaut, nicht auf
      einem Telefon geprüft; die iOS-Schnittstellen sind am Referenzpaket
      nachgesehen, gebaut wird iOS erst im Release.
- [ ] **Serverzustand mobil:** Der Abschnitt „Serverzustand“ und der
      Hinweis im Raummenü (mit rotem Punkt am Menüsymbol) sind gebaut und
      getestet, aber auf keinem Telefon angesehen; wie lange Sätze auf
      schmalen Bildschirmen umbrechen, ist nicht gesehen. Auf dem Desktop
      (Linux, X11) sind Abschnitt, roter Punkt und Tooltip mit der echten
      App gegen einen Server angesehen.

## Release und Tests

Nachgeprüft am Code und über die GitHub-API.

- [ ] **Android-Release-Schlüssel vor 1.0:** Vorabversionen (0.x) ohne
      Release-Schlüssel signiert die Pipeline mit einem Wegwerfschlüssel;
      ihr Release sagt, dass das APK keine andere Installation aktualisiert.
      Ab 1.0 baut sie ohne Schlüssel kein APK. Vor der ersten stabilen
      Version: Schlüssel erzeugen und als Secrets `ANDROID_KEYSTORE_BASE64`,
      `ANDROID_KEYSTORE_PASSWORD`, `ANDROID_KEY_ALIAS` und
      `ANDROID_KEY_PASSWORD` hinterlegen (siehe ANDROID.md).
- [ ] **Artefakte sind außer dem APK unsigniert,** Prüfsummen liegen nur
      daneben. Clients prüfen nicht auf Updates; passt die Protokollversion
      nicht, sagt die App das vor dem Anmelden.
- [ ] **Grenzen der Tests:** Die Desktop-Benachrichtigungen sind bis zum
      Aufruf getestet (welche Argumente und Umgebungsvariablen ein Text für
      notify-send, PowerShell, AppleScript und terminal-notifier ergibt),
      nicht ob das System sie zeigt. `VoiceService` ist ohne Soundkarte und
      Netz getestet (Audio-Backend und Socket im Speicher, die Relay-Engine
      des Servers, eine austauschbare Uhr für die 15 Sekunden der
      Abbrucherkennung); Treiber, Bluetooth-Geräte und echtes UDP prüft
      weiter nur der manuelle Test. Die mobile Shell ist im View-Model und
      in der View getestet (Wischgesten vom Rand, Zurück bei Bildvorschau und
      Rückfrage, in einem Testfenster in Telefongröße); die Seiten über der
      Shell (Einstellungen, Verwaltung, Suche) und echte Touch-Gesten auf
      einem Gerät nicht.

## Bewusste Grenzen

- **Nachrichten werden mit ECDSA P-256 signiert.** Die Konto-Identität
  signiert hybrid (mit ML-DSA-65), das sendende Gerät jede Nachricht nur
  mit ECDSA: Eine ML-DSA-Signatur kostete 3,3 KB je Nachricht. Ein
  Quantencomputer könnte künftig Nachrichten eines Geräts fälschen, aber
  weder Aufgezeichnetes lesen noch Geräte unterschieben.
- **Self-Service-Passwort-Reset:** Vergessene Passwörter setzt ein Admin
  (Serververwaltung) oder der Betreiber (`--reset-password`) zurück. Einen
  Reset per E-Mail o. Ä. gibt es nicht, weil Inferno keine E-Mail-Adressen
  kennt.
- **Multi-Node:** Vorerst zurückgestellt, siehe
  [ADR-001](ADR-001-multi-node-deferred.md). Benötigt ein eigenes
  Architekturprojekt (verteilte Präsenz, Queueing, gemeinsame Stores).
- **Passkey-Anmeldung verrät, ob ein Name einen Passkey hat** (die
  Passwort-Anmeldung ist für beide Fälle gleich). Die Alternative, eine
  Schein-Anmeldung, schickt jedes Mitglied ohne Passkey in einen
  Browser-Dialog, der nur scheitern kann. Namen sind für Mitglieder ohnehin
  sichtbar; Außenstehende erfahren, welche Namen einen Passkey haben,
  begrenzt durch das Anmelde-Limit.
- **Ein entferntes Gerät merkt es erst beim nächsten Verbindungsversuch,**
  wenige Sekunden nach der Trennung; der Server lässt es ab sofort nichts
  mehr tun. Eine eigene Nachricht „du wurdest entfernt“ gibt es nicht: Die
  App meldet, dass das Gerät nicht mehr angemeldet ist.
- **Private Räume: was der Server weiter sieht und kann.** Er erfährt,
  wer wann beitritt und wer Mitglied ist, kann Beitritte ablehnen,
  Mitglieder aus seiner Liste nehmen oder ihre Nachweise zurückhalten (dann
  bekommen sie nichts mehr), und er kann jemanden, der selbst gegangen ist,
  mit dessen altem Nachweis wieder hinzufügen, bis der Besitzer einen neuen
  Code erzeugt; wen der Besitzer namentlich aufgenommen hat, auch ohne.
  Zum Mitglied machen, das die Apps anerkennen, kann er niemanden. Wer den
  Code kennt, ist ohne Rückfrage Mitglied: Er ist wie ein Schlüssel zu
  behandeln; wer ihn kennt, kommt herein, bis der Besitzer einen neuen Code
  erzeugt, und wer drin ist, bleibt, bis der Besitzer ihn entfernt. Die App
  zeigt den Code nur einmal; ist er verloren, hilft nur ein neuer. Anlegen,
  neuer Code, Aufnehmen und Entfernen gehen nur auf einem Gerät, das die
  Konto-Identität hält. Hält der Server die Liste zurück, bekommt im Voice
  des Raums niemand den Schlüssel; wen der Besitzer während eines Gesprächs
  entfernt, bekommt bis zur nächsten Prüfung (höchstens 30 Sekunden) noch
  neue Schlüssel, falls der Server ihn im Voice lässt.
- **Vertrauen beim ersten Kontakt:** Identität und Geräte eines Kontakts,
  auch die Identität des Besitzers eines privaten Raums, übernimmt der
  Client beim ersten Kontakt so, wie der Server sie nennt; erst der
  Vergleich der Sicherheitsnummer bestätigt sie, und erst dann zeigt die
  App den Kontakt als „Verifiziert“ (siehe
  [SECURITY.md](SECURITY.md#bekannte-grenzen)). Ob wirklich verglichen
  wurde, prüft die App nicht: „Nummern stimmen überein“ ist ein Klick.

### Benachrichtigungen

- Systembenachrichtigungen unterstützen Klick-zum-Öffnen unter Linux,
  Windows und – sofern installiert – macOS via `terminal-notifier`.
- Das In-App-Benachrichtigungszentrum ist absichtlich **flüchtig** (maximal
  50 Einträge, kein Persistieren, kein eigener UI-Ton). Dadurch landen keine
  Nachrichtenvorschauen dauerhaft in den Client-Einstellungen.
- Systembenachrichtigungen spielen auf Desktop, Android und iOS einen Sound
  ab. Android und iOS nutzen den System-Benachrichtigungston; der Desktop
  erzeugt lokal einen kurzen Zweiklang. Im aktiven Fenster gibt es
  zusätzlich einen leisen Nachrichtenton, der separat abschaltbar ist.
  Stummschaltung und Lautstärke des Betriebssystems haben Vorrang.
- Die **Antworten**-Aktion im In-App-Benachrichtigungszentrum öffnet den
  Zielchat und setzt die Antwort auf die ursprüngliche Nachricht. Direkt
  antworten lässt sich im Benachrichtigungsfenster des Desktop-Clients (ein
  eigenes Fenster, kein Banner des Betriebssystems) sowie in den
  Systembenachrichtigungen von Android und iOS.
- Bei verschlüsselten Nachrichten wird nur ein generischer Hinweis angezeigt.
  Absender und Vorschau können vom Betriebssystem zwischengespeichert werden;
  die Funktion ist global abschaltbar.

### Lokalisierung

- Deutsch und Englisch sind für die statische Oberfläche und die dynamischen
  Client-Meldungen vollständig. `scripts/check-localization.py` prüft
  fehlende Marker, doppelte Dictionary-Keys und deutsche C#-Literale.
- **Nicht übersetzt** werden benutzergenerierte Inhalte (Nachrichten,
  Anzeigenamen, Status, Raumthemen) sowie bereits vom Server gespeicherte
  Standard-Raumthemen. Das ist Absicht, keine UI-Lücke.
- Der Sprachwechsel sowie das Kulturformat (Datum/Trennzeichen) werden beim
  Start angewendet; ein Neustart ist erforderlich.
- Die Fehlermeldungen des Servers bleiben auf Englisch, werden aber im Client
  über `ErrorMessages` auf Deutsch/Englisch abgebildet.
