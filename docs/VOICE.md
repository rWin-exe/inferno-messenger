# Voice-Architektur

Voice ist ein eigener Pfad neben dem Chat und nutzt weder WebRTC noch einen
Browser-Audiostack.

## Signalweg

```text
Mikrofon
  → SoundFlow/miniaudio (48 kHz, mono, F32)
  → High-Pass (85 Hz) + Gain
  → VAD oder Push-to-Talk-Gate
  → Opus (VOIP, 32 kbit/s, VBR, 20 ms, In-Band-FEC bei 10 % erwartetem Verlust)
  → Ende-zu-Ende: AES-256-GCM mit dem Schlüssel des Gesprächs
  → Relay-Schicht: Herkunftsnachweis (HMAC, 8 Byte)
  → UDP → Inferno-Server → UDP → Empfänger
  → Herkunft prüfen → Ende-zu-Ende entschlüsseln
  → Jitter-Puffer → Opus-Decode → Mischen → SoundFlow/miniaudio
```

- **Codec:** Concentus (Opus) mit 20-ms-Frames (960 Samples).
- **Transport:** direktes UDP; der Server relayt, daher ist kein NAT-Traversal
  oder TURN im Client nötig.
- **Puffer:** clientseitiger Jitter-Puffer mit Startschwelle von drei Paketen
  (ca. 60 ms). Fehlt das nächste Paket, unterscheidet der Puffer anhand des
  Kontrollzählers (siehe Diagnose), ob die Nummer ein Keep-Alive des Sprechers
  war – dann geht es ohne Pause weiter – oder Audio fehlt: Ein einzelner
  fehlender Frame wird aus der FEC-Information des nächsten rekonstruiert,
  bis zu vier per Opus-PLC verdeckt, längere Lücken springen auf die neuesten
  Frames. Ein zu spät kommendes Paket wird verworfen. Bleibt der Puffer eine
  Sekunde lang tiefer als fünf Frames (nach einem Stau, bei schneller
  Senderuhr), wird pro Sekunde ein Frame verworfen; über zwölf Frames wird
  sofort auf drei gekürzt. Nach dem Sprechen wird neu gepuffert.
- **Threads:** Sende-, Empfangs-, Keep-Alive- und Heartbeat-Schleife laufen im
  Threadpool; der Audio-Callback und der Mixer haben eigene Threads. Ein
  Decoder wird nur auf dem Audio-Thread freigegeben, nie während er dekodiert.
  Zeitspannen (VAD-Nachhall, Pong-Alter, Jitter) misst der Client monoton, der
  Server ebenso (Sitzungs-Timeout), damit Uhrsprünge nichts auslösen.
- **Mixing:** mehrere Sprecher werden pro 20-ms-Frame summiert und hart auf
  ±1,0 begrenzt (Clipping, kein Limiter); jeder Sprecher hat eine eigene
  Lautstärke.

## Verschlüsselung

### Relay-Schicht

- Pro Voice-Session erzeugt der Server einen zufälligen 256-Bit-Schlüssel und
  eine zufällige 32-Bit-Session-Nummer; im Raum bekommt jedes Mitglied eine
  kleine Nummer, unter der das Relay seinen Ton weitergibt.
- Die Relay-Schicht verschlüsselt nicht: Der Ton ist schon Ende-zu-Ende
  verschlüsselt, ein zweites Mal hätte nichts verborgen und 60 Byte je Frame
  gekostet. Sie beweist die Herkunft jedes Datagramms mit einem HMAC-SHA-256,
  auf 8 Byte gekürzt, über Kopf und Nutzlast.
- Die MAC-Schlüssel sind je Richtung verschieden (HKDF aus dem
  Sitzungsschlüssel). Ein mitgeschnittenes Relay-Paket lässt sich deshalb
  nicht an das Relay zurückspielen, um den Endpunkt der Sitzung umzubiegen
  oder ihr Replay-Fenster zu verschieben, und ein Paket des Clients kommt
  nicht als eines des Relays zurück.
- Der Server prüft Sequenznummern mit einem 64-Paket-Replay-Fenster und gibt
  den Ende-zu-Ende-Frame unverändert weiter, mit Nummer und Sequenz des
  Sprechers und einem MAC unter dem Schlüssel des Empfängers. Der Client
  prüft Pongs mit einem eigenen Fenster; Audio prüft er nach dem
  Entschlüsseln je Epoche und Sprecher.
- Gemessener Overhead je Frame: 37 Byte vom Client zum Relay, 36 Byte vom
  Relay zum Empfänger (Relay-Kopf und MAC, Epochen-Kennung und Tag des
  Ende-zu-Ende-Frames); das frühere Format brauchte 105 und 129 Byte.
- **Pfadvalidierung:** Das Relay sendet Audio nur an eine Adresse, die seine
  Challenge beantwortet hat.
  1. Der Client schickt `Hello` mit einer Steuer-Nutzlast: ein Kennbyte
     (`0x01`, das Format der Nutzlast) und acht Byte Antwort (null, solange es
     nichts zu beantworten gibt).
  2. Das Relay antwortet einer unbekannten Adresse mit einem `Pong`, dessen
     Nutzlast ein Zustands-Byte (Bit 0: Challenge folgt, Bit 1: Pfad bestätigt)
     und eine zufällige 64-Bit-Challenge trägt.
  3. Der Client schickt sofort ein `KeepAlive` mit der Challenge zurück; das
     Relay übernimmt die Adresse und bestätigt mit einem `Pong` (Bit 1).
  Bis dahin erhält die Adresse kein Audio, und Audio einer Sitzung ohne
  bestätigten Pfad wird nicht weitergeleitet. Wechselt die Adresse später
  (NAT-Rebinding, Netzwechsel), fordert das Relay die neue Adresse sofort
  heraus (bei Audio höchstens alle 250 ms) und sendet so lange an die alte.
  Steuerpakete sind immer so groß wie der Challenge-Pong, damit das Relay ein
  gefälschtes Paket nie vergrößert zurückschickt. Ein `Hello` oder `KeepAlive`
  ohne diese Nutzlast beantwortet das Relay nicht: Der Client sieht die
  Verbindung scheitern, statt ins Leere zu sprechen.
- Die Relay-Schicht schützt den Transport; ihre Schlüssel kennt der Server.
  Den Ton schützt darin immer die Ende-zu-Ende-Verschlüsselung; von ihr
  sieht der Server nur Chiffrat.

### Ende-zu-Ende-Verschlüsselung

Jedes Gespräch ist Ende-zu-Ende-verschlüsselt; einen Schalter gibt es
nicht. Die Ende-zu-Ende-Schicht liegt innerhalb des Relay-Formats: Ein
Frame geht nur mit dem Schlüssel des Gesprächs verschlüsselt hinaus, und
abgespielt wird nur, was sich mit ihm öffnen lässt. Beitreten kann nur ein
Gerät mit bestätigtem Schlüssel (Schlüsselspeicher lesbar, von der
Konto-Identität zertifiziert). Sonst sagt die App: „Gespräche sind immer
Ende-zu-Ende-verschlüsselt. Dafür braucht dieses Gerät einen bestätigten
Schlüssel: Bestätige es auf einem anderen deiner Geräte oder mit deinem
Wiederherstellungsschlüssel.“

Ablauf:

1. Nach dem Beitritt (`JoinVoice(channelId)`) holt der Client mit
   `GetVoicePeers` die aktuellen Voice-Teilnehmer samt ihren aktiven
   Geräte-Public-Keys.
2. Der Teilnehmer mit der kleinsten User-ID unter denen, für die der Server
   mindestens ein Gerät nennt, wird Key-Leader. Er erzeugt für die aktuelle
   Teilnehmer-/Geräteliste einen zufälligen 256-Bit-Gruppenkey und eine
   Guid-Epoche. Ein Mitglied ohne Gerät bekommt keinen Schlüssel; die
   anderen sprechen weiter.
3. Der Gruppenkey wird **hybrid** (flüchtiges P-256-ECDH und ML-KEM-768,
   `HybridKem`) einzeln für jedes Gerät verpackt, das die Konto-Identität
   seines Mitglieds zertifiziert hat. Die Hülle wird mit dem
   ECDSA-Geräteschlüssel des Leaders signiert und enthält Kanal, Epoche,
   Erstellzeit, Roster-Hash und Empfänger-Gerät.
   Der Server leitet nur die opaken Hüllen über SignalR weiter.
4. Ändert sich die Teilnehmerliste, erzeugt der Leader eine neue Epoche und
   verteilt neue Hüllen. Verliert ein Client den Key, fordert er ihn erneut an.
   Zur Teilnehmerliste gehört die Voice-Sitzung jedes Mitglieds: Wer den Raum
   verlässt und wiederkommt (auch nach einem App-Neustart oder einer
   Wiederverbindung), löst immer eine neue Epoche aus. Die zuletzt bekannte
   nimmt ein Client nach einem Neustart nicht noch einmal an, weil er nicht
   mehr weiß, welche ihrer Frames er schon gehört hat.
5. Der Schlüssel wird nur mit Mitgliedern geteilt, die die Oberfläche im
   Voice-Raum anzeigt. Nennt der Server für den Schlüsselaustausch einen
   Teilnehmer, den die Teilnehmerliste nicht zeigt, steht zuerst grau
   „{Name} ist laut Server im Raum, wird hier aber noch nicht angezeigt…“
   und nach acht Sekunden rot „Angehalten: {Name} ist laut Server im Raum,
   wird hier aber nicht angezeigt. Bis das übereinstimmt, hört niemand
   etwas.“ Bis die Listen übereinstimmen, sendet der Client nichts und
   nimmt auch keinen Schlüssel an. Ein mithörendes Konto ist damit immer
   sichtbar. Welche Geräte zu einem sichtbaren Konto gehören, sagt
   weiterhin der Server; dagegen hilft der Vergleich der Sicherheitsnummer.
   Der Server sieht dabei weder Gruppenkeys noch Audioinhalte.
   Im Voice eines privaten Raums zählt zusätzlich seine signierte
   Mitgliederliste, geprüft wie für seinen Text: Nur wen sie zum Mitglied
   macht, bekommt den Schlüssel (und damit Ton und Bildschirmfreigabe), der
   Leader ist das Mitglied mit der kleinsten User-ID, und ein Schlüssel wird
   nur von einem Mitglied angenommen. Wen der Server sonst ins Voice lässt,
   markiert die Teilnehmerliste mit „NICHT AUFGENOMMEN“. Geprüft wird beim
   Beitritt, sobald jemand ins Voice kommt, den die Liste nicht zum
   Mitglied macht, und alle 30 Sekunden, höchstens alle fünf Sekunden; ist
   die Liste nicht prüfbar oder ungültig, gibt und nimmt der Client keinen
   Schlüssel und sagt, warum (siehe [SECURITY.md](SECURITY.md), „Voice in
   privaten Räumen“).
6. Jeder Opus-Frame wird mit AES-256-GCM verschlüsselt, unter einem
   Schlüssel je Sender und Epoche (HKDF aus dem Epochenschlüssel, einmal
   erzeugt und wiederverwendet). Der Frame trägt nur eine 2-Byte-Kennung
   der Epoche, den Ciphertext und den Tag; die Nonce ist die Sequenz des
   Senders, die in einer Epoche nie zweimal vorkommt (jede Sitzung bringt
   eine neue Epoche). Der Server kann den Frame nicht entschlüsseln.
7. Der Status in der Voice-Karte zeigt grün **Ende-zu-Ende-verschlüsselt**,
   sobald das Gerät den Schlüssel hat, grau **Verschlüsselung startet…**
   oder **Warte auf den Schlüssel von {Name}…** und rot ein Problem samt
   Abhilfe. Warten wird nach acht Sekunden
   (`VoiceE2eeManager.KeyWaitGrace`) zum Problem: „Kein Schlüssel von
   {Name}: Du hörst nichts, und niemand hört dich. Verlasse Voice und tritt
   neu bei.“ Was Warten nicht behebt (die Verteilung des Schlüssels ist
   gescheitert, die Schlüssel sind nicht nachweisbar frisch, …), steht
   sofort in Rot.
8. Jeder Client meldet dem Server mit
   `UpdateVoiceState(selfMuted, selfDeafened, keyMissing)`, ob er den
   Schlüssel des Gesprächs hat: eine Lücke, sobald sie zwei Sekunden dauert
   (ein Routinewechsel des Schlüssels flackert so nicht), einen
   zurückgekehrten Schlüssel sofort. Beim Beitritt setzt der Server
   `keyMissing` auf `true`; die Präsenz trägt den Wert als
   `VoiceKeyMissing`. Solange er gesetzt ist, zeigt die Mitgliederliste
   neben dem Mitglied ein rotes Schlüsselsymbol. Nach acht Sekunden sehen
   alle anderen im Gespräch in Rot „{Name} hat keinen Schlüssel: hört
   nichts und ist nicht zu hören. Abhilfe: {Name} verlässt Voice und tritt
   neu bei.“ (bei mehreren „… haben keinen Schlüssel …“). So wird niemand
   unbemerkt stumm. Der Server könnte diese Angabe fälschen; das ändert nur
   den Hinweis, nie, wer entschlüsseln kann.

Grenzen: Kein per-Frame-Ratchet. Wer den Gruppenkey einer Epoche besitzt,
kann Frames dieser Epoche entschlüsseln; Keys werden bei Roster-Änderungen
und alle zwei Minuten rotiert (siehe [SECURITY.md](SECURITY.md),
„Regelmäßiger Neuschlüssel“). Der Server sieht weiterhin Metadaten wie
Teilnehmer, Zeitpunkt, Paketgrößen und Sprechaktivität. Bei sehr schnellen
Join/Leave-Wechseln kann die Leader-Wahl kurzzeitig uneinheitlich sein; der
Client fordert dann Keys erneut an. Ein Mitglied ohne Gerät hört nichts und
ist nicht zu hören.

Die Voice-Karte zeigt in der Diagnose die **Sicherheitsnummern** der
Teilnehmer: eine Zeile pro Mitglied mit Gerät, mit dem Fingerprint, den auch
ein Flüstern mit ihm zeigt. Ein einmal geprüftes Mitglied ist damit auch im
Voice geprüft, und eine Abweichung zeigt, wessen Schlüssel nicht stimmen.
Für einen Abgleich gegen einen aktiven Schlüssel-MITM müssen sie über einen
anderen Kanal (z. B. persönlich oder ein bereits vertrauenswürdiges Medium)
verglichen werden.

Das genaue Paketformat steht in [ARCHITECTURE.md](ARCHITECTURE.md).

**Replay-Schutz der inneren Schicht:** Empfänger führen pro Epoche und Sender
ein 64-Frame-Replay-Fenster über die innere Sequenznummer (erst nach
erfolgreicher Entschlüsselung). Die Sequenz startet pro Voice-Sitzung bei der
aktuellen Unix-Zeit in Millisekunden und bleibt so über Rejoins hinweg
monoton; die Fenster überdauern deshalb auch einen Rejoin. Schlüssel
abgelöster Epochen gelten nach dem Wechsel noch 15 s.

**Schlüsselverteilung:** Eine Schlüsselanfrage (`RequestVoiceKey`, mit einer
Zufalls-Nonce des anfragenden Geräts; ohne gültige Nonce lehnt der Server sie
ab) beantwortet der Leader nur für
das anfragende Mitglied und signiert die Nonce in die Hülle; parallele Anfragen desselben
Mitglieds werden zusammengefasst. Scheitert ein Nachsenden, bleibt die Epoche,
die alle anderen schon haben, in Gebrauch; nur eine neue Epoche, die niemand
erhalten konnte, wird verworfen. Das Verpacken (hybrid und Signatur pro
Gerät) läuft außerhalb der Sperre, die Aufnahme und Empfang pro Frame
brauchen.
Schlüsselverkehr hat serverseitig ein eigenes Rate-Budget.

**Frische der Key-Hüllen:** Pro Leader-Gerät merkt sich der Client die
Erstellzeit der neuesten angenommenen Hülle und lehnt ältere ab, auch nach
einem Reconnect. Der Leader vergibt streng steigende Erstellzeiten. Ein Relay
kann einem frisch verbundenen Client so keine abgelöste Epoche unterschieben;
dieselbe Epoche erneut zu senden bleibt erlaubt (schneller Reconnect). Von
einem Leader-Gerät, das der Client noch nie gesehen hat, nimmt er nur eine
Hülle an, die die Nonce einer seiner eigenen offenen Anfragen trägt (zwei
Minuten gültig, einmal verwendbar); eine unaufgefordert verteilte neue Epoche
beantwortet er mit einer solchen Anfrage und bekommt dieselbe Epoche als
Antwort. Ab dann gilt die Erstellzeit.

## Push-to-Talk und VAD

- **Voice-Aktivierung:** RMS-basierte Erkennung mit einstellbarer Schwelle und
  260-ms-Nachhall, damit Wortenden nicht abgeschnitten werden.
- **Push-to-Talk:** Taste in den Einstellungen wählen (Modifier, Funktion- oder
  Navigationstasten). Im fokussierten Client funktioniert PTT immer; global
  über SharpHook unter Windows/X11 und auf Android über den optionalen
  Bedienungshilfen-Dienst (Lautstärke-leiser-Taste). Unter iOS gibt es kein
  globales PTT. Wayland und Anti-Cheat-Setups können globale Hooks blockieren –
  dann bleibt VAD oder fenstergebundenes PTT.
- **Mute/Deafen:** Deafen setzt den lokalen Player stumm und blockiert das
  Senden; der Zustand wird an alle Teilnehmer übertragen. Bei einer
  Wiederverbindung gilt eine bestehende Stummschaltung ab dem ersten Frame.
- **Zweites Gerät:** Tritt dasselbe Konto auf einem anderen Gerät bei, ersetzt
  der Server die Sitzung und meldet dem ersten Gerät `VoiceSessionReplaced`;
  es verlässt Voice ohne Wiederverbindung (Hinweis „Voice läuft jetzt auf
  deinem anderen Gerät“).

## Wiederverbindung

Voice überlebt einen kurzen SignalR-/Netzwerkausfall automatisch:

1. Der Client erkennt den Abbruch über den Realtime-Status, den Verlust der
   eigenen Voice-Präsenz oder einen Fehler im UDP-Sende-/Empfangspfad.
2. Die lokale Audioausgabe wird gestoppt; der Raum bleibt als
   Wiederverbindungsziel erhalten. Der Button wird zu **„Wiederverbinden…“**,
   die Voice-Karte zeigt den Status und einen **Abbrechen**-Button.
3. Nach der Rückkehr der SignalR-Verbindung fordert der Client ein neues
   Voice-Ticket an, öffnet den UDP-Socket neu und startet den E2EE-Key-Austausch
   für die neue Session.
4. Es gibt bis zu fünf Versuche mit Backoff (1, 2, 4 und 8 Sekunden). Mute- und
   Deafen-Zustand werden über die Wiederverbindung hinweg beibehalten.
5. Schlägt die Wiederherstellung endgültig fehl, wird der Intent verworfen und
   eine verständliche Fehlermeldung angezeigt. Ein manueller Beitritt bleibt
   möglich.

Das Verfahren ist bewusst ein **Rejoin**, keine nahtlose RTP-Fortsetzung: Es
gibt eine kurze hörbare Lücke, und die E2EE-Epoche wird neu aufgebaut. Ein
Server-Neustart mit demselben Datenverzeichnis/Zertifikat wurde real getestet;
der Client stellte die Voice-Session samt Ende-zu-Ende-Verschlüsselung
automatisch wieder her. Bei einem endgültigen Server-/Netzwerkausfall bleibt
nur der manuelle Rejoin.

## Tray-Hintergrundmodus

Wenn während einer aktiven Voice-Session das Fenster geschlossen wird, blendet
Inferno es in den System-Tray statt die Session zu beenden. Das Tray-Menü bietet
**Inferno anzeigen**, **Mikrofon stummschalten**, **Voice verlassen** und
**Beenden**. So kann Voice beim Spielen weiterlaufen, ohne dass das Fenster
ständig im Vordergrund steht. Wird Inferno ohne aktive Voice geschlossen, beendet
sich die Anwendung normal. Auf Systemen ohne Tray-Unterstützung schließt das
Fenster wie gewohnt; es gibt keinen erzwungenen Hintergrundprozess.

## Heartbeat und stille UDP-Ausfälle

Der Client sendet alle vier Sekunden ein leichtgewichtiges UDP-Keepalive
(jede Sekunde, solange das Relay den Pfad noch nicht bestätigt hat, damit ein
verlorenes Hello, eine verlorene Challenge oder Antwort nur eine Sekunde
kostet). Der
Server beantwortet es mit einem authentifizierten Pong. Der Client überwacht
den letzten Pong und löst nach 15 Sekunden ohne Antwort den vorhandenen
Voice-Reconnect aus. Damit werden auch halb-offene UDP-Strecken erkannt, bei
denen die SignalR-Verbindung noch steht, aber keine Voice-Pakete mehr
zurückkommen. Der Server-Timeout von 90 Sekunden bleibt als zweite Sicherung
bestehen.

## Audiogeräte

Mikrofon und Ausgabegerät werden im Threadpool geöffnet und geschlossen,
nicht auf dem UI-Thread (ein Bluetooth-Headset braucht dafür auch mal eine
Sekunde). Ohne Auswahl in den Einstellungen, oder wenn das gewählte Gerät
fehlt, öffnet Inferno das Systemstandardgerät als „kein bestimmtes Gerät“:
WASAPI, Core Audio, PulseAudio und PipeWire führen den Ton dann selbst zum
neuen Standardgerät, wenn sich dieses im Gespräch ändert.

Ein verlorenes Gerät melden die Audio-Backends nicht; seine Callbacks bleiben
einfach aus. Ein Watchdog (`AudioWatchdog`) prüft jede Sekunde, ob beide
Geräte in den letzten drei Sekunden zurückgerufen haben, und öffnet ein
verstummtes Gerät neu – auf dem dann aktuellen Standardgerät bzw. dem
gewählten, falls es wieder da ist. Das Gespräch bleibt dabei verbunden; die
Oberfläche meldet „Mikrofon neu geöffnet: …“ bzw. „Audioausgabe neu
geöffnet: …“. Ist gar kein Gerät da, erscheint einmal „… nicht verfügbar.
Inferno versucht es weiter.“, und die Versuche folgen mit wachsender Pause
(1, 2, 4, 8, höchstens 15 Sekunden nach der Drei-Sekunden-Frist).

Unter Linux mit PulseAudio nachgestellt (virtuelle Geräte, deren Streams der
Server beendet; danach alle Geräte entfernt und ein neues angeschlossen):
Pegel auf beiden Seiten vor dem Ausfall ~13 900, währenddessen 0, nach rund
3,5 Sekunden wieder ~13 900. Echte Hardware (USB- und Bluetooth-Headsets,
Windows, macOS, Android) ist noch nicht geprüft.

## Lokaler Audio-Latenztest

Unter **Einstellungen → Audio** kann die lokale Audio-Latenz gemessen werden.
Der Client spielt einen kurzen 1-kHz-Testton über die gewählte Ausgabe und
erkennt den Empfang über das gewählte Mikrofon. Die Messung umfasst nur die
lokale Audio-I/O- und Akustikstrecke; sie ist ausdrücklich **keine**
Server-/E2EE-/Netzwerklatenzmessung und ersetzt nicht den Zwei-Endpunkt-Test.
Für ein Signal müssen Lautsprecher und Mikrofon akustisch gekoppelt sein;
Kopfhörer liefern in der Regel keinen Messwert. Auf dem Entwicklungsrechner
wurden mit USB-Webcam-Mikrofon und Lautsprechern ca. 17 ms lokale Latenz
gemessen; der Wert ist hardware- und raumabhängig.

## Diagnose und Zielwerte

Die Voice-Karte zeigt:

| Wert | Bedeutung |
| --- | --- |
| Signal-RTT | Roundtrip des SignalR-Pings (5-Sekunden-Intervall) |
| Paketverlust | Aus Sequenzlücken der empfangenen Voice-Pakete, abzüglich der Keep-Alives des Sprechers (siehe unten) |
| Jitter | geglättete Abweichung der Ankunftsintervalle von 20 ms |
| RX / TX | empfangene / gesendete Audio-Frames |

Keep-Alives verbrauchen Sequenznummern aus demselben Zähler wie Audio-Frames.
Der Relay schreibt deshalb in ein eigenes Byte weitergeleiteter Audio-Pakete,
wie viele Hello-/Keep-Alive-Pakete er vom Sprecher angenommen hat (modulo
256). Der Empfänger zieht diese von der Lücke ab.

Der Relay verschlüsselt nichts mehr, er berechnet je Empfänger nur einen MAC
über das Paket, in einem wiederverwendeten Puffer und ohne Allokation pro
Paket und Empfänger.

Zielwerte (keine Garantie, abhängig von Netz und Hardware):

- Relay-Latenz im LAN: **< 80 ms** zusätzlich zur lokalen Audio-I/O.
- Paketverlust im LAN: **< 0,1 %**.
- Jitter: **< 10 ms** im LAN.
- Kanalwechsel: unter **200 ms** bis zum ersten übertragbaren Frame.

Der UDP-Relay-Pfad wurde mit zwei unabhängigen Clients inklusive
AES-GCM-Ent-/Verschlüsselung verifiziert. Für die Ende-zu-Ende-Verschlüsselung
decken Unit-Tests Key-Wrapping, Signaturprüfung, Roster-Rotation,
Manager-Key-Austausch und die Statusanzeige ab, ein Integrationstest die
Meldung fehlender Schlüssel über die Präsenz; zusätzlich wurde eine echte
Zwei-Client-Session gegen den laufenden Server geprüft, in der beide Clients
die Verschlüsselung als aktiv meldeten. Ein synthetischer
440-Hz-Testton wurde nach der E2EE-Entschlüsselung im Audio-Mixer beider Clients
dekodiert (Level > 0), auch nach einem Key-Rotationszyklus durch Verlassen und
erneutes Beitreten eines Teilnehmers. Zusätzlich wurde ein echter akustischer
Einwegtest auf einem Gerät durchgeführt: Der Sender speiste einen 440-Hz-Ton in
die E2EE-Kette, der Empfänger gab ihn über die Lautsprecher aus, und ein
USB-Webcam-Mikrofon nahm den Lautsprecherton auf. Der dominante Peak lag bei
440 Hz; der 440-Hz-Anteil war etwa 3,9-mal stärker als im Umgebungsrauschen.
Eine kalibrierte Latenzmessung mit zwei getrennten Audio-Interfaces und
unabhängigen Clocks steht aus (siehe
[OPEN-ITEMS.md](OPEN-ITEMS.md#hardware-docker-und-freebsd)); die
Diagnosewerte werden im Client live gemessen.

### Relay-Zähler für Betreiber

Die Serververwaltung zeigt Administratoren in der Fußzeile (mobil unter
„Wartung“), wie viele Voice-Pakete das Relay seit dem Start weitergeleitet
hat (mit Datenmenge) und wie viele es verworfen hat. Verworfen wird, was
ungültig, wiederholt oder über dem Paketlimit ist, zu keiner Sitzung gehört
oder von einer Adresse kommt, die das Relay nicht bestätigen konnte. Bleibt
Voice bei einem Mitglied stumm, während diese Zahl mit seinen Versuchen
steigt, erreichen die Antworten des Relays sein Gerät meist nicht (siehe
[Relay-Schicht](#relay-schicht)). Dieselben Zahlen liefert der Meter
`Inferno.Server` (siehe [DEPLOYMENT.md](DEPLOYMENT.md#metriken)). Ein
Anstieg allein sagt wenig: Auch Scans des UDP-Ports und Pakete bereits
beendeter Sitzungen zählen. Die Zähler sind Summen über alle Räume; pro
Mitglied wird nichts aufgezeichnet.

## Plattformhinweise

- **Linux:** SoundFlow/miniaudio nutzt ALSA/PulseAudio/PipeWire. Fehlende
  Geräte oder ein nicht erreichbarer Audio-Server werden im Client gemeldet.
- **Windows:** WASAPI über miniaudio; globale PTT-Hooks via SharpHook.
- **Wayland:** globale Hooks können je nach Compositor scheitern. Der Hook wird
  dann nicht gestartet; es gibt keinen Admin-Rechte-Zwang.
- **Android/iOS:** dieselbe SoundFlow-/miniaudio-Pipeline; iOS nutzt
  AVAudioSession mit `PlayAndRecord`/`VoiceChat` und Background-Audio.
- **Firewall:** UDP `5444` muss erreichbar sein; Voice läuft nicht über den
  HTTPS-Reverse-Proxy.

## Lokales Mikrofon-Monitoring

Optional kann das eigene, bereits verstärkte Mikrofonsignal während einer
aktiven Voice-Sitzung lokal auf das Ausgabegerät gemischt werden. Das Signal
verlässt dabei nicht den Client. Bei Lautsprechern besteht Rückkopplungsgefahr;
Kopfhörer werden empfohlen. Die Option ist unter Audio in den Einstellungen
verfügbar und wird nicht auf andere Teilnehmer übertragen.

## Grenzen

- Keine Echounterdrückung/Noise-Suppression im aktuellen DSP-Pfad (High-Pass,
  Gain, VAD). Ein Headset oder Push-to-Talk wird empfohlen.
- Kein TURN-/SFU, keine Aufzeichnung, keine Echounterdrückung.
- Die Ende-zu-Ende-Verschlüsselung arbeitet mit Gruppenkey-Epochen; der
  Schlüssel wechselt alle zwei Minuten (siehe `docs/SECURITY.md`), einen
  per-Frame-Ratchet gibt es nicht.
- Wiederverbindung ist ein Rejoin mit kurzer Audio-Lücke; es gibt keine
  nahtlose Medienfortsetzung und keine Multi-Node-Session-Übernahme.
- Ein Server ist Single-Node: Voice-Sessions liegen im Speicher, und
  E2EE-Key-Hüllen leitet nur der Hub dieses Servers weiter (gespeichert werden
  sie nicht). Nichts davon wird über mehrere Knoten synchronisiert.
