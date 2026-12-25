# Plan: Inferno ohne Altlasten

Stand: 09.12.2026. Dieser Plan legt fest, in welcher Reihenfolge Inferno
umgebaut wird und woran ein Paket als fertig gilt. Er ersetzt keine Doku:
Was gebaut ist, beschreiben [SECURITY.md](SECURITY.md),
[ARCHITECTURE.md](ARCHITECTURE.md) und die übrigen Dokumente. Offene
Einzelpunkte stehen weiter in [OPEN-ITEMS.md](OPEN-ITEMS.md); was ein Paket
erledigt, wird dort abgehakt.

## Leitlinien

1. **Kein Blick zurück.** Bis zur ersten stabilen Version gibt es keine
   Übergangslogik, keine Aushandlung von Fähigkeiten und keine Übernahme von
   Daten aus Vorabversionen. Server und App sprechen genau eine
   Protokollversion. Passt sie nicht, sagen beide das deutlich und nennen die
   Abhilfe („Bitte aktualisieren“). Ein Release darf einen Neuanfang
   verlangen: Der Server startet nicht mit einer Datenbank aus einer
   Vorabversion, sondern sagt, was zu tun ist; eine App legt alte Dateien
   beiseite und beginnt neu.
2. **Verschlüsselung ohne Ausnahme, wo sie versprochen ist.** Flüstern und
   private Räume (Text, Anhänge, Reaktionen) sowie Sprache und
   Bildschirmfreigabe in allen Räumen sind Ende-zu-Ende-verschlüsselt, ohne
   Schalter. Öffentliche Räume (Text) sind offen und sagen das.
3. **Ein Baukasten statt Varianten.** Ein hybrider Schlüsselaustausch
   (ECDH P-256 und ML-KEM-768) für jeden Schlüsseltransport, eine
   zusammengesetzte Signatur (ECDSA P-256 und ML-DSA-65) für alles, was
   Schlüssel beglaubigt. Keine zweite Variante „für den Übergang“.
4. **Sicherheit, die man nicht bedienen muss.** Der sichere Weg ist der
   einzige Weg. Was ein Laie nicht entscheiden kann, entscheidet die App. Was
   übrig bleibt (ein neues Gerät bestätigen, den Wiederherstellungsschlüssel
   aufbewahren), erledigt ein Knopf an der Stelle, an der das Problem
   auftaucht; keine Meldung ohne nächsten Schritt.
5. **Ein Paket ist fertig, bevor das nächste beginnt:** Build ohne
   Warnungen (Desktop, Mobil-Prüfbuild, Android), alle Tests grün und neue
   Tests für neues Verhalten, Doku und Übersetzungen angepasst, wo nötig in
   der echten App ausprobiert, dann auf `main`. Die Version steigt erst am
   Ende des Plans; bestehende Installationen fangen damit genau einmal neu an.

## Entscheidungen vom 09.12.2026

- **Verlauf:** Konto-Tresor mit Wiederherstellungsschlüssel. Jedes
  bestätigte Gerät liest den ganzen Verlauf des Kontos; die Backup-Datei
  entfällt.
- **Sprache und Bildschirmfreigabe:** überall und immer
  Ende-zu-Ende-verschlüsselt.
- **Selbstlöschende Nachrichten:** ja, mit einem Timer pro Gespräch.
- **Veröffentlichung:** jedes geprüfte Paket auf `main`, ein Release erst am
  Ende des Plans.

## Zielbild der Verschlüsselung

```
Wiederherstellungsschlüssel (256 Bit, einmal aufschreiben)
  └─ verschlüsselt den Konto-Schlüsselbund für den Server
Konto-Schlüsselbund (auf jedem bestätigten Gerät)
  ├─ Konto-Identität: ECDSA P-256 + ML-DSA-65
  │    └─ beglaubigt jedes Gerät und dessen Empfangsschlüssel
  └─ Tresorschlüssel (rotiert, wenn ein Gerät entfernt wird)
       └─ verschlüsselt die Absenderschlüssel im Konto-Tresor (auf dem Server)
Gerät
  ├─ Signaturschlüssel ECDSA P-256 (signiert Nachrichten)
  └─ Empfangsschlüssel ECDH P-256 + ML-KEM-768 (wöchentlich neu,
       alte private Teile werden gelöscht)
Absenderschlüssel pro Gerät, Gespräch und Empfängerkreis
  ├─ Hash-Kette, AES-256-GCM, Signatur des Geräts
  └─ an jedes Empfängergerät hybrid übergeben, danach im Tresor jedes
       Empfängerkontos (nicht bei selbstlöschenden Gesprächen)
Sprache und Bildschirm: Epochenschlüssel des Raums, hybrid verteilt,
  alle zwei Minuten und bei jedem Wechsel der Teilnehmer neu
```

Was das bedeutet:

| Angriff | Ergebnis im Zielbild |
| --- | --- |
| Der Serverbetreiber liest mit | Nur öffentliche Räume (Text) und Metadaten |
| Daten werden aufgezeichnet und später mit einem Quantencomputer geöffnet | Scheitert: jeder Schlüsseltransport ist hybrid mit ML-KEM-768 |
| Der Server schiebt einem Konto ein Gerät unter | Scheitert an der Beglaubigung durch die Konto-Identität; ein Identitätswechsel wird angezeigt |
| Ein Gerät wird gestohlen | Der Verlauf des Kontos ist lesbar (wie bei jedem Messenger mit Verlauf). Abgelaufene selbstlöschende Nachrichten nicht. Nach dem Entfernen des Geräts bekommt es nichts Neues mehr |
| Alle Geräte und der Wiederherstellungsschlüssel sind verloren | Der Verlauf ist verloren; das Konto bleibt (neue Identität mit dem Passwort) |

Bewusste Grenzen, die dokumentiert bleiben:

- **Nachrichten-Signaturen bleiben ECDSA.** ML-DSA kostet 2,4 bis 3,3 KB je
  Nachricht. Signaturen schützen nicht rückwirkend: Ein künftiger
  Quantencomputer öffnet damit keine aufgezeichneten Nachrichten.
- **Metadaten:** Wer mit wem wann schreibt, Lesestände und Raumlisten kennt
  der Server.
- **MLS (RFC 9420)** ist nicht vorgesehen. Es gibt keine ausgereifte
  .NET-Implementierung, und eine eigene wäre ein größeres Risiko als ihr
  Gewinn gegenüber Absenderschlüsseln mit Rotation und rotierenden
  Empfangsschlüsseln.

## Pakete in der Reihenfolge der Arbeit

Status: offen · in Arbeit · erledigt (mit Datum).

### Phase 1: Fundament

**1. Eine Protokollversion statt Fähigkeiten-Aushandlung** — erledigt (09.12.2026)
- Server und App tragen dieselbe Protokollnummer. Die App prüft sie vor dem
  Login, der Hub beim Verbinden. Bei Abweichung erscheint eine klare Meldung
  mit beiden Versionen.
- `ServerFeatures`, `ServerInfoDto.Supports` und jede Verzweigung danach
  entfallen.
- Fertig, wenn kein Code mehr nach Fähigkeiten fragt und ein Test die
  Ablehnung einer fremden Protokollnummer an Login und Hub zeigt.

**2. Neuanfang für Datenbank und App-Dateien** — erledigt (09.12.2026)
- Eine einzige Migration als Ausgangspunkt. Der Server erkennt eine
  Datenbank aus einer Vorabversion und startet nicht. Er nennt
  `--reset-data`; die Option schiebt den Datenordner beiseite und löscht
  nichts.
- Schlüsselspeicher, Einstellungen und Sitzung der App tragen eine
  Formatnummer. Alte Dateien werden beiseitegelegt, und die App beginnt neu.
- Vorgezogen, weil die folgenden Pakete das Schema ändern: Bis 1.0 gibt es
  genau eine Migration, die bei jeder Schemaänderung neu erzeugt wird.

**3. Nur noch ein Nachrichtenprotokoll** — erledigt (09.12.2026)
- Version 1 (ein Umschlag je Nachricht und Gerät) entfällt beim Ver- und
  Entschlüsseln, ebenso KEM-Pins, `KemKeyAddedAt` und die Regel „Version 2
  nur, wenn alle Geräte können“.
- Jedes Gerät hat ab der Registrierung einen KEM-Schlüssel. Der Server nimmt
  nur Umschläge des aktuellen Formats an; in öffentlichen Räumen nimmt er
  gar keine an.
- `RequireInPrivateConversations` ist keine Einstellung mehr, sondern die
  Regel.

**4. Übrige Altlasten** — erledigt (09.12.2026)
- Alles aus der Bestandsaufnahme vom 09.12.2026, unter anderem:
  - Umschläge ohne Nonce;
  - alte Recovery-Code-Hashes;
  - Klartext-Anhänge aus alten Versionen und ihre Migration;
  - `RealtimeFollowsToken`;
  - „alles gelesen“ für Clients ohne Lesemarke;
  - Voice-Schlüsselanfragen ohne Nonce;
  - Zertifikats-Pins;
  - Umzüge alter Einstellungen und Ordner;
  - alte Gerätenamen.
- Mit dem Code fallen die Tests, die nur diese Wege prüfen.

**5. Doku ohne Versionsvermerke** — erledigt (09.12.2026)
- Kein „seit …“, „bis …“ oder „ältere Clients“ mehr in Anleitungen und
  Sicherheitsdoku; sie beschreiben, was ist.
- Die Regel „kein Rückwärtsblick bis 1.0“ steht in DEVELOPMENT.md.

### Phase 2: Kryptografischer Kern

**6. Hybrider Schlüsseltransport überall** — erledigt (09.12.2026)
- Ein Baustein `HybridKem` (ECDH P-256 + ML-KEM-768, HKDF über beide
  Geheimnisse, beide Chiffrate und beide öffentlichen Schlüssel). Er gilt für:
  - Absenderschlüssel;
  - die Übergabe beim Gerätabgleich;
  - Voice-Epochenschlüssel;
  - Tresor und Wiederherstellung.
- Keine Stelle verpackt Schlüssel mehr nur mit ECDH.

**7. Konto-Identität zusammengesetzt und Pflicht** — erledigt (09.12.2026)
- Identität aus ECDSA P-256 und ML-DSA-65. Beide Signaturen müssen stimmen.
- Das Gerätezertifikat deckt alle öffentlichen Schlüssel des Geräts ab. Die
  Eigensignatur des KEM-Schlüssels entfällt.
- Mitgliederlisten werden zusammengesetzt signiert.
- Ein Gerät ohne beglaubigte Identität bekommt nichts und zählt nicht als
  Absender. Das Geräte-Gedächtnis kennt nur noch Identitäten.
- Die Sicherheitsnummer hängt nur an der Identität: Sie bleibt gleich, wenn
  jemand ein neues Gerät anmeldet. Sie wird als Ziffern in Fünfergruppen
  angezeigt.
- Kompakte QR-Codes für Gerätabgleich und Sicherheitsnummer
  (Alphanumerik-Modus, gekürzte Hashes, Version 5 statt 10). Gemessen
  scheitert ZXing an 5 % der heutigen Codes, an 0,7 % der kompakten; ein
  Handy liest größere Module aus größerer Entfernung.

**8. Absenderschlüssel überdauern Neustarts** — erledigt (09.12.2026)
- Der eigene Absenderschlüssel liegt im Schlüsselspeicher. Ein Neustart
  erzeugt keinen neuen mehr; es rotiert nur noch, wenn sich der
  Empfängerkreis ändert, nach 500 Nachrichten oder nach 7 Tagen.

**9. Konto-Tresor und Wiederherstellungsschlüssel** — erledigt (09.12.2026)
- Tresor:
  - Jeder Absenderschlüssel, den ein Gerät erzeugt oder empfängt, landet
    verschlüsselt im Tresor des Kontos.
  - Ein bestätigtes Gerät liest damit den ganzen Verlauf.
  - Der Gerätabgleich übergibt den Konto-Schlüsselbund (Identität,
    Tresorschlüssel, Wiederherstellungsschlüssel).
  - Wird ein Gerät entfernt, rotiert der Tresorschlüssel.
- Wiederherstellungsschlüssel:
  - Er entsteht mit dem ersten Gerät. Die App zeigt ihn mit Kopieren,
    Speichern und Drucken und fragt die Aufbewahrung ab.
  - Ein neues Gerät ohne altes Gerät gibt ihn ein und ist damit bestätigt.
  - Anzeigen (mit Passwort) und Neuerzeugen gehen in den Einstellungen.
- Backup-Datei, Passphrase, PBKDF2 und das Erinnerungsbanner entfallen.
- „Neue Konto-Identität erzeugen“ liegt nur noch am Ende des geführten Wegs
  „Ich habe kein Gerät und keinen Schlüssel mehr“.

**10. Schlüsselspeicher im Schlüsselbund des Systems** — erledigt (09.12.2026)
- Der Schlüssel für Schlüsselspeicher, Sitzung und Entwürfe liegt je nach
  System hier:

  | System | Ablage |
  | --- | --- |
  | Windows | DPAPI |
  | macOS | Keychain |
  | Linux | Secret Service (libsecret) |
  | Android | Android Keystore |
  | iOS | Keychain |

- Wo es keinen Schlüsselbund gibt (Linux ohne Secret Service), sagt die App
  das einmal deutlich.
- Entwürfe liegen nicht mehr in `settings.json`, sondern versiegelt in
  `drafts.json`: Auch was in einem verschlüsselten Gespräch erst halb
  geschrieben ist, steht nicht lesbar auf der Festplatte.

### Phase 3: Sprache und Bild

**11. Voice-Verschlüsselung immer an** — erledigt (09.12.2026)
- Kein Schalter und keine Bereitschaftsmeldung mehr. Die Epochenschlüssel
  laufen über `HybridKem`.
- Fehlt einem Teilnehmer der Schlüssel, sehen alle eine rote Meldung mit
  Namen und Abhilfe. Nichts wird mehr still stumm.
- Jede App meldet über die Präsenz (`VoiceKeyMissing`), ob sie den Schlüssel
  des Gesprächs hat. Beitreten kann nur ein Gerät mit bestätigtem Schlüssel;
  ein Mitglied ohne Gerät bekommt keinen, die anderen sprechen weiter.

**12. Bildschirmfreigabe Ende-zu-Ende** — erledigt (09.12.2026)
- Bilder werden mit einem Schlüssel aus der Voice-Epoche verschlüsselt; der
  Server hält nur Chiffrat.
- Teilen und Zusehen nur im Voice des Raums; ein Zuschauer nimmt nur ein
  neueres Bild als das zuletzt gezeigte.

**13. Weniger Overhead je Voice-Frame** — erledigt (09.12.2026)
- Kompakter Kopf (kurze Epochen-Kennung statt GUID).
- Die Relay-Schicht prüft nur noch die Echtheit, statt ein zweites Mal zu
  verschlüsseln.
- `AesGcm` wird je Epoche wiederverwendet.
- Ziel: deutlich unter 45 Bytes je Frame, gemessen: 37 Byte hin, 36 zurück
  (vorher 105 und 129).

### Phase 4: Server einrichten und verbinden

**14. Einrichten, Einladen, Vertrauen** — erledigt (09.12.2026)
- Setup-Code im Serverlog statt „wer zuerst registriert, ist Admin“.
- Einladung als eine Zeile und QR-Code mit Adresse, Schlüssel-Fingerprint
  des Servers und Einladungscode. Einmal Einfügen oder Scannen ersetzt vier
  Eingaben und den Zertifikatshaken; ein Klick auf einen `inferno:`-Link
  ist noch offen (Paket 20).
- Ohne Einladung zeigt die App Adresse und Fingerprint und fragt pro Server
  statt global: „Vertrauen“ oder „Abbrechen“. Der Haken
  „Self-Signed erlauben“ entfällt.
- Kein `http://`; Android und iOS lassen keinen Klartext mehr zu.
- Ein geänderter Serverschlüssel lässt sich auch mobil neu bestätigen.

### Phase 5: Verschlüsselte Gespräche wie gewohnt

**15. Bearbeiten und Löschen** — erledigt (09.12.2026)
- Bearbeiten heißt: ein neuer Umschlag desselben Kontos für dieselbe
  Nachricht (Nonce, signierte Sendezeit und Anhänge der Nachricht, dazu
  eine Revision). Empfänger prüfen Absender, Bindung und Reihenfolge.
- Nur der Autor bearbeitet, innerhalb von 24 Stunden; Moderatoren löschen.

**16. Suche auf dem Gerät** — erledigt (09.12.2026)
- Die App lädt und entschlüsselt den Verlauf eines Gesprächs auf dem Gerät
  und durchsucht ihn dort, mit Fortschritt und abbrechbar. Nichts davon
  verlässt das Gerät.

**17. Reaktionen verschlüsselt** — erledigt (09.12.2026)
- Reaktionen in Flüstern und privaten Räumen sind Umschläge. Der Server
  zählt nichts, die App fasst zusammen.

**18. Anhänge in Blöcken** — erledigt (09.12.2026)
- Streaming-AEAD in 64-KiB-Blöcken; Reihenfolge und Ende sind gebunden.
- Klartext und Chiffrat liegen nie mehr ganz im Speicher; große Dateien sind
  möglich.

**19. Selbstlöschende Nachrichten und rotierende Empfangsschlüssel** — erledigt (10.12.2026)
- Timer pro Flüstern oder privatem Raum, geändert als signiertes Ereignis.
  Nach Ablauf löschen Server und Geräte Nachricht, Anhänge und Schlüssel.
  Diese Absenderschlüssel kommen nie in den Tresor.
- Die Empfangsschlüssel der Geräte wechseln wöchentlich; alte private Teile
  werden gelöscht, sobald nichts mehr für sie aussteht (spätestens nach
  90 Tagen). Erst damit wirkt die Vorwärtssicherheit auch gegen einen Server,
  der Kopien behält.

### Phase 6: Bedienung

**20. Geräte und Vertrauen** — erledigt (10.12.2026)
- 20a: Eine Geräteliste für Anmeldung und Schlüssel: „Entfernen“ meldet ab
  und widerruft. Geführter Weg „Gerät verloren?“. Sicherheitshinweise
  bleiben stehen, bis ein bestätigtes Gerät sie erledigt.
- 20b: Verifizieren als Funktion: Scannen, wo eine Kamera da ist, sonst
  Ziffernvergleich. Der Status „verifiziert“ erscheint in Flüstern, Voice
  und Mitgliederlisten.
- 20c: Einladungen per Klick: Die Apps melden das Schema `inferno:` beim System
  an; ein Klick auf eine Einladung öffnet die Anmeldung mit allem
  ausgefüllt.

**21. Private Räume ohne Warten** — erledigt (10.12.2026)
- Einladungscodes tragen ein Geheimnis, das der Server nie sieht. Wer damit
  beitritt, weist es gegenüber der App des Besitzers nach. Die App nimmt ihn
  dann ohne Klick in die signierte Mitgliederliste auf. Ein Server, der
  jemanden ohne Code hinzufügt, kann diesen Nachweis nicht liefern.
- Ein privater Raum hat ab seiner Erstellung eine signierte Liste. Die
  Zustände „noch keine Liste“ (dann bestimmt heute der Server die
  Empfänger) und „ungeprüft“ entfallen.

**22. Einstellungen aufräumen** — erledigt (09.12.2026)
- Desktop und mobil gleich aufgebaut, Fachbegriffe raus, Details
  eingeklappt.
- 2FA mit QR-Code und „In Authenticator öffnen“.
- Eine Meldung ohne Knopf gibt es nicht mehr.
- Mobil fehlt nichts, was der Desktop hat.

### Phase 7: Betrieb und Abschluss

**23. Release-Pipeline** — erledigt (09.12.2026)
- Releases nur von `main` und nur nach grüner CI.
- Erst Entwurf, dann veröffentlichen, wenn alle Artefakte hochgeladen sind;
  kein Überschreiben vorhandener Artefakte.
- Ab 1.0 ohne Signaturschlüssel kein APK; Vorabversionen (0.x) ohne ihn mit
  einem Wegwerfschlüssel und einem Hinweis im Release.
- Ein CI-Job auf macOS prüft den Schlüsselbund (`MacKeychainProtector`).

**24. Härtung des Rests** — erledigt (09.12.2026)
- Passkey-Zeremonien entwerten.
- Login-Drossel ohne „fail open“.
- Unbekannte Konfigurationsschlüssel brechen den Start ab.
- Verbindungen je Adresse begrenzen; hängende Migrationssperre erkennen;
  `/negotiate` mit Rate-Limit.
- Instanzsperre, `ffmpeg` mit vollem Pfad, Schnellantwort ohne zweiten
  Client.

**25. Tests, Beobachtbarkeit, Release** — erledigt (14.12.2026)
- Tests für `VoiceService` und `MobileShellViewModel` — erledigt.
- Fehler bei Backups und Wartung sieht der Admin in der App — erledigt
  („Serverzustand“, `GET /api/admin/status`, `ServerStatusChanged`).
- Screenshots in `docs/screenshots/` und auf der Website neu aufnehmen —
  erledigt für den Desktop (16 Bilder aus der echten App mit Demo-Server);
  die mobilen Apps fehlen noch (OPEN-ITEMS).
- Danach Version und Changelog, Release — erledigt mit 0.1.0, der ersten
  öffentlichen Vorabversion.

## Was hier nicht geprüft werden kann

iOS, macOS, natives Windows, echte Android-Geräte und Wayland werden gebaut,
aber hier nicht ausgeführt. Was davon betroffen ist, steht nach jedem Paket
unter „Externe Verifikation erforderlich“ in OPEN-ITEMS.md.
