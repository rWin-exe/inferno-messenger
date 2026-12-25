# Sicherheit

Inferno ist für selbst gehostete Communities gedacht. Dieses Dokument beschreibt
den Trust-Ansatz, die implementierten Kontrollen und bewusste Grenzen.

## Trust Model

- Der **Server ist vertrauenswürdig** für Accounts, Metadaten und den
  Voice-Relay. Er ist kein universeller E2EE-Endpunkt:
  Ende-zu-Ende-Verschlüsselung schützt Flüstern, private Räume, Voice und
  die Bildschirmfreigabe immer vor serverseitigem Mitlesen, aber nicht vor
  Metadatenanalyse,
  Denial-of-Service oder bösartigen Clients. Öffentliche Räume (Text) liest
  der Server mit.
- Der **Client vertraut einem Serverzertifikat**, dessen öffentlicher
  Schlüssel gepinnt wurde (SHA-256 über die SubjectPublicKeyInfo), oder
  einem Zertifikat, das das Betriebssystem für den Hostnamen akzeptiert.
  Einen Schlüssel, den das System nicht akzeptiert (Self-Signed), übernimmt
  er nie still: Er pinnt ihn aus einer Einladung des Betreibers oder nachdem
  der Nutzer den angezeigten Fingerprint bestätigt hat. Der Fingerprint ist
  danach in den Einstellungen sichtbar.
- Voice-Pakete sind auf dem Netz gegen Mitlesen und Manipulation geschützt.
  Der Relay-Server hält die Sitzungsschlüssel der äußeren Schicht; darin
  ist jeder Frame mit dem Schlüssel des Gesprächs verschlüsselt, den nur die
  Geräte der Teilnehmer kennen. Der Server sieht nur Chiffrat und
  Metadaten, nie den Ton.
- Flüsternachrichten sind nur für die beiden Teilnehmer über REST/SignalR
  abrufbar; Kontakte sind persönliche Bookmarks und keine gegenseitige
  Freundschaft. Flüstern ist immer Ende-zu-Ende-verschlüsselt: Der Server
  sieht für Nachrichtentext und Anhänge nur Ciphertext; Metadaten (wer,
  wann, Geräte-IDs, Größe) bleiben sichtbar.
- Private Räume sind nur für Mitglieder sichtbar. Den Raumcode zieht die App
  des Besitzers; der Server bekommt ihn nie zu sehen, nur einen daraus
  abgeleiteten Suchwert, von dem er den SHA-256-Hash speichert (siehe
  **Private Räume: Code, Einladung, Nachweis**). Nachrichten, Verlauf, Typing
  und Voice-Join werden serverseitig auf Mitgliedschaft geprüft.
  Präsenz-Ereignisse und -Snapshots nennen den Voice-Kanal eines privaten
  Raums nur dessen Mitgliedern; Admin-Änderungen und -Löschungen privater
  Räume gehen nur an Mitglieder. Der Verlauf eines privaten Raums beginnt
  für jedes Mitglied mit seinem Beitritt: Ältere Nachrichten gibt der
  Server ihm nicht heraus, auch nicht als Umschlag oder als „wer schrieb
  wann“ (siehe *Neue Mitglieder* unter **Nachrichtenprotokoll**). Der Code ist ein Bearer-Geheimnis: Wer ihn
  kennt, kann beitreten und ist ohne Rückfrage Mitglied – außer, der Owner
  hat ihn entfernt: Entfernte Mitglieder kommen weder mit dem alten noch mit
  einem neuen Code zurück, nur wenn der Owner sie wieder hinzufügt
  (`channel_removals` auf dem Server, die Liste der Entfernten in der
  signierten Mitgliederliste für die Apps). Den Schlüssel des Gesprächs im
  Voice eines privaten Raums, und damit Ton und Bildschirmfreigabe,
  bekommen ebenfalls nur die Mitglieder laut dieser Liste; wen der Server
  sonst ins Voice lässt, hört und sieht nichts (siehe **Voice in privaten
  Räumen**).
- Datei-Anhänge erben die Zugriffsrechte ihrer Raum- oder Flüsternachricht.
  Ungebundene Uploads darf nur der Uploader herunterladen. In öffentlichen
  Räumen sieht der Server Dateinamen, Inhalt und Metadaten im Klartext; im
  Flüstern und in privaten Räumen nur Chiffrat, Größe und Zeitpunkt (siehe
  „Bekannte Grenzen“).

## Transport

- Kestrel erzwingt HTTPS standardmäßig auf `5443`; HTTP ist nur an Loopback
  gebunden (für Reverse Proxies).
- Der Client verbindet sich nur über HTTPS. Eine `http://`-Adresse lehnt er
  ab, bevor etwas gesendet wird. Android (`usesCleartextTraffic="false"`) und
  iOS (keine Ausnahme von App Transport Security) lassen keinen Klartext zu.
- Beim ersten Start wird ein selbstsigniertes RSA-3072-Zertifikat mit SANs für
  `localhost`, Hostname, konfigurierten `PublicHost` und lokale IPs erzeugt.
- Der Client validiert die Zertifikatskette bzw. – bei Self-Signed – den Pin
  und pinnt den öffentlichen Schlüssel (SHA-256 über die
  SubjectPublicKeyInfo). Zum Vergleichen zeigen App und Serverlog
  („Server key code“) dessen erste 128 Bit als Schlüsselcode in acht
  Vierergruppen; einen Schlüssel mit gleichem Code zu finden kostet 2^128
  Versuche. Einen noch
  nicht gepinnten Schlüssel ohne gültige Kette nimmt er nur auf zwei Wegen
  an:
  - **Einladung** (`INFERNO:J:…`, siehe „Einladungen“): Sie nennt den
    Schlüssel, und die App pinnt genau ihn für diese Adresse.
  - **Rückfrage:** Die App zeigt Adresse und Fingerprint (Hex-Paare wie im
    Serverlog) und fragt einmal je Server: „Vertrauen“ oder „Abbrechen“.
    Die Antwort gilt für diese Adresse (`TrustedFingerprints`). Bis dahin
    scheitert der TLS-Handshake; keine Anfrage und kein Passwort gehen
    hinaus.
- Anker ist der gepinnte Schlüssel, nicht der Name im Zertifikat: Eine
  Verbindung über eine IP-Adresse, die nicht im Zertifikat steht,
  funktioniert ebenso.
- Sein eigenes selbstsigniertes Zertifikat (Subject und Aussteller
  `CN=Inferno Server`) erneuert der Server 60 Tage vor dem Ablauf mit
  **demselben Schlüssel**: beim Start und alle zwölf Stunden, ohne Neustart
  (Kestrel fragt das Zertifikat bei jedem Handshake ab). Clients nehmen es
  ohne Rückfrage an, weil sie den Schlüssel pinnen. Ein vom Betreiber
  eingesetztes Zertifikat (anderes Subject oder eine CA als Aussteller) und
  ein Schlüssel, der nicht zum Zertifikat passt, bleiben unangetastet.
- Ein Zertifikat mit gültiger Kette für den Hostnamen wird immer akzeptiert;
  weicht es vom Pin ab (Let's-Encrypt-Erneuerung), folgt der Pin ihm und der
  Wechsel wird im Client-Log festgehalten. Ein Zertifikat **ohne** gültige
  Kette (selbstsigniert) muss dem Pin entsprechen; sonst wird es abgelehnt,
  und die App warnt mit gepinntem und vorgelegtem Fingerprint. Erst
  „Neuem Schlüssel vertrauen“ ersetzt den Pin, auf dem Desktop wie mobil;
  „Abbrechen“ behält ihn. Das gilt auch für den Schlüssel aus einer
  Einladung: Legt der Server einen anderen vor, warnt die App, statt zu
  verbinden. Damit schützt der Pin nicht gegen eine vom Betriebssystem
  akzeptierte, aber falsch ausgestellte oder lokal installierte
  (Firmen-)CA – wie ein Browser.
- Die Access-Token-Übergabe an SignalR erfolgt als Query-Parameter; der Server
  loggt Requests/Queries nicht auf Info-Level. TLS ist daher Pflicht.

## Passkeys / WebAuthn

- Passkeys werden über den Systembrowser registriert; die Anmeldung ist
  username-gebunden (kein usernameless Flow). Registrierung erfordert eine
  bereits authentifizierte Sitzung **und** das aktuelle Passwort, bei aktiver
  2FA zusätzlich einen gültigen Code. Ein Passkey ersetzt Passwort und zweiten
  Faktor; ohne diese Abfrage hätte ein gestohlenes Access-Token (15 Minuten)
  genügt, um einen dauerhaften Zugang anzulegen, der auch einen
  Passwortwechsel überlebt. Gespeichert wird der Passkey nur, solange die
  Sitzung, die die Registrierung begann, noch aktiv ist: Eine Anmeldung, die
  der Besitzer inzwischen entfernt hat, beendet nicht mehr, was sie
  angefangen hat.
- Eine Ceremony kann genau einmal abgeschlossen werden (atomarer Übergang),
  ihr Ergebnis wird genau einmal ausgeliefert; höchstens 10.000 Ceremonies
  sind gleichzeitig offen. Die Ceremony-Seite erlaubt per CSP nur ihr eigenes
  Skript und Stylesheet (Nonce pro Aufruf, kein `unsafe-inline`).
- Der Server verwendet FIDO2NetLib, prüft Origin, RP-ID, Challenge und
  Signaturzähler. Die RP-ID/Origin werden aus `Inferno:PublicHost` bzw.
  `Inferno:Passkeys:RpId/Origin` abgeleitet; für LAN-Nutzung eine DNS-Adresse
  statt einer IP verwenden.
- Ceremonies sind zufällige, fünf Minuten gültige Einweg-Kapazitäten
  (`PasskeyCeremonyStore`, in-memory). Der Client pollt mit einem separaten
  Poll-Secret.
- **Bindung an die startende App:** Nach der Bestätigung im Browser liefert
  der Status-Poll keine Sitzung, sondern den Zustand `confirm`; der Browser
  zeigt einen sechsstelligen Einmalcode, den der Nutzer in der App eingibt, die
  die Anmeldung gestartet hat (`POST /api/passkeys/login/{id}/claim`, nach fünf
  falschen Codes ist die Ceremony verbraucht). Ohne diese Bindung könnte jeder,
  der einen Benutzernamen kennt, eine Anmeldung starten, dem Opfer den Link
  zur echten Serverseite schicken und nach dessen Bestätigung die Sitzung
  abholen. Die Seite warnt, nur selbst gestartete Anmeldungen zu bestätigen.
- Ein registrierter Passkey ist ein alternativer starker Faktor: Bei aktiver
  TOTP-2FA ersetzt ein Passkey-Login die TOTP-Abfrage. Passwort und TOTP bleiben
  als Fallback verfügbar. Betreiber sollten diese bewusste Policy dokumentieren.
- WebAuthn benötigt einen modernen Browser mit
  `PublicKeyCredential.parse*OptionsFromJSON`; das Browserfenster muss das
  Serverzertifikat akzeptieren. Die öffentliche Ceremony-Seite und beide
  Completion-Endpunkte verlangen zusätzlich das zum Ceremony gehörende
  Poll-Secret; die Ceremony-ID allein reicht nicht zum Abschluss.

## Konten und Sessions

- Passwörter: Argon2id, 64 MiB, 3 Iterationen, 4 Threads, 16-Byte-Salt,
  32-Byte-Hash, konstantzeitiger Vergleich. In Request-Handlern laufen
  höchstens halb so viele Hashes gleichzeitig, wie der Host Kerne hat
  (mindestens einer, höchstens acht); weitere warten bis zu zehn Sekunden
  und werden dann mit `server_busy` (503) abgewiesen. Ohne diese Grenze
  belegte ein Schwall von Anmeldungen aus vielen Adressen (das Rate-Limit
  gilt pro Adresse) Gigabytes und blockierte den Threadpool.
- Access-Tokens: JWT HS256, 15 Minuten (konfigurierbar), Issuer/Audience
  validiert, Clock Skew 30 s.
- **Sitzungen:** Jede Anmeldung (Passwort, Passkey, Registrierung) ist eine
  Sitzung (`user_sessions`), deren ID jedes Access-Token als `sid` trägt;
  Refresh und die Wiederholung nach verlorener Antwort behalten sie. Jede
  Anfrage und jeder Aufbau einer Echtzeitverbindung prüft mit einem Zugriff
  über den Primärschlüssel, dass die Sitzung aktiv und das Konto nicht
  gesperrt ist: Eine beendete Sitzung wirkt sofort, nicht erst mit dem
  Ablauf ihres Access-Tokens. Eine Sitzung endet beim Abmelden, beim
  Entfernen aus „Geräte und Anmeldungen“, bei Passwortwechsel und „Andere
  Geräte abmelden“ (alle außer der des Aufrufers) sowie bei
  Diebstahlverdacht, Sperre und Admin-Reset (alle); mit ihr enden ihre
  Refresh-Tokens. Läuft ihr letztes Refresh-Token ab, endet sie als
  abgelaufen. Beendete Sitzungen löscht die Retention nach 30 Tagen. Je
  Sitzung speichert der Server nur den Namen des Programms aus dem
  User-Agent (das erste Produkt, etwa „Inferno 0.1.0“ oder „curl 8.5.0“),
  keine IP-Adresse.
- Refresh-Tokens: 32 zufällige Bytes, nur als SHA-256-Hash in SQLite,
  30 Tage, Rotation bei jeder Nutzung. Wird ein bereits rotiertes Token
  einer aktiven Sitzung erneut vorgelegt, enden **alle** Sitzungen des Kontos
  mit ihren Access- und Refresh-Tokens, und alle Echtzeitverbindungen des
  Kontos werden geschlossen – ein Dieb behält weder REST- noch
  WebSocket-Zugang. Die Rotation verwendet einen Concurrency-Token; auch zwei
  parallele Refreshs desselben Tokens können nicht beide eine gültige
  Sitzung erzeugen.
- Eine Echtzeitverbindung ist nur so lange angemeldet wie ein Access-Token
  ihrer Sitzung: das, mit dem sie geöffnet wurde, oder ein neueres derselben
  Sitzung, das der Client über die Verbindung vorlegt
  (`RenewAuthentication`; geprüft werden Signatur, Laufzeit, Konto, Sitzung
  und Sperre). 90 Sekunden nach dem Ablauf ohne Erneuerung trennt der
  Server sie. Der Server merkt sich die Verbindungen je Sitzung und schließt
  sie, sobald die Sitzung endet.
- Der Client speichert nur das Refresh-Token, versiegelt wie der
  Schlüsselspeicher (siehe **Daten auf dem Gerät**) – und nur bei
  „Angemeldet bleiben“. Pro Profil läuft nur eine Client-Instanz, damit nicht zwei Prozesse
  dasselbe Token rotieren (das würde als Wiederverwendung gewertet).
- Passwort ändern und „Andere Geräte abmelden“ (Einstellungen → Sicherheit)
  verlangen das aktuelle Passwort. Beide beenden alle anderen Sitzungen des
  Kontos und trennen deren Verbindungen. Die Sitzung des Aufrufers bleibt
  (dieselbe `sid`) und bekommt neue Tokens; ihr bisheriges Refresh-Token wird
  widerrufen, ihre Verbindungen bleiben. Grenze: Eine Kopie des aktuellen
  Access-Tokens genau dieser Sitzung gilt bis zu ihrem Ablauf weiter
  (höchstens die eingestellte Lebensdauer, Standard 15 Minuten); erneuern
  lässt sie sich nicht. Als Diebstahl („Token-Reuse“) gilt nur die erneute
  Vorlage eines bereits **rotierten** Refresh-Tokens einer aktiven Sitzung;
  ein abgemeldetes oder entferntes Gerät, das sein widerrufenes Token noch
  einmal vorlegt, beendet nicht die übrigen Sitzungen – auch dann nicht,
  wenn sein Refresh gerade lief, als die Abmeldung eintraf.
- `SessionsRevokedAt` hält nur noch fest, wann die Sitzungen eines Kontos
  zuletzt gemeinsam endeten (Passwortwechsel oder -Reset, „Andere Geräte
  abmelden“, Diebstahlverdacht, Sperre). Eine Anmeldung, deren Passwort
  gegen den alten Hash geprüft wurde, wird danach nicht mehr ausgestellt,
  und eine begonnene Passkey-Zeremonie verfällt. Eine Echtzeitverbindung,
  deren Token angenommen wurde und deren Sitzung endet, bevor sie ihren
  Handshake abschließt, wird beim Verbinden abgewiesen.
- **Geräte und Anmeldungen:** Verschlüsselungsgeräte und Sitzungen stehen in
  einer Liste (`GET /api/account/devices`): je aktivem Gerät eine Zeile mit
  seinem Bestätigungsstand und der zuletzt aktiven Sitzung darauf (eine
  Sitzung gehört zu dem Gerät, das sie zuletzt registriert hat), dazu jede
  Sitzung ohne Gerät („Anmeldung ohne Verschlüsselung“, etwa ein Skript mit
  dem Passwort). Entfernen (`POST /api/account/devices/remove`) widerruft die
  Schlüssel des Geräts, beendet jede Sitzung darauf und schließt deren
  Verbindungen; eine Sitzung, die ein sonst von keiner Sitzung benutztes
  Gerät registriert hat, nimmt dieses mit. Das eigene Gerät und die eigene
  Sitzung lehnt der Server ab (`device_is_current`), dafür gibt es
  Abmelden. **Entfernen darf nur ein bestätigtes Gerät** (eines, das die
  Konto-Identität beglaubigt hat; sonst `device_not_confirmed`, 403): Wer
  nur das Passwort hat, meldet die Geräte des Besitzers nicht ab. Mit dem
  Passwort beenden „Andere Geräte abmelden“ und ein Passwortwechsel alle
  übrigen Sitzungen.
- **Eine Sitzung gehört zu einem Gerät nur mit dessen Unterschrift:** Bei der
  Registrierung signiert das Gerät mit seinem Signaturschlüssel Konto, Gerät
  und Sitzung (`SessionProof`, `SessionBindingCrypto`); fehlt die Signatur
  oder passt sie nicht, lehnt der Server ab (`session_proof_invalid`). Die
  Schlüssel eines Geräts sind öffentlich; ohne diesen Nachweis hätte sich
  eine fremde Sitzung in die Zeile eines Geräts des Besitzers stellen und
  dort unauffällig bleiben können.
- **Passwortwechsel und „Andere Geräte abmelden“ entwerten auch ältere
  Zugangstoken der eigenen Sitzung:** Die Sitzung behält ihre ID und
  bekommt neue Token; Token, die vor dem Ende der laufenden Sekunde
  ausgestellt wurden, lehnt der Server ab (`TokensNotBefore`, geprüft bei
  jeder Anfrage, beim Verbinden und beim Erneuern der Echtzeitverbindung).
  Eine abgegriffene Kopie gilt also nicht bis zu ihrem Ablauf weiter.
- Ein entferntes oder abgemeldetes Gerät erkennt das beim nächsten
  Verbindungsversuch: Weist der Server das noch nicht abgelaufene Token ab,
  versucht die App sofort einen Refresh und kehrt, wenn auch der abgelehnt
  wird, zur Anmeldung zurück.
- Das neue Passwort muss sich vom bisherigen unterscheiden
  (`password_unchanged`); sonst ließe sich ein Temporärpasswort „behalten“ und
  nur die Pflicht zum Wechsel löschen.
- Passwort vergessen: Ein Admin setzt in der Serververwaltung ein zufälliges
  temporäres Passwort (≥ 80 Bit, nur einmal angezeigt), auf Wunsch zusammen mit
  der 2FA. Alle Sitzungen des Mitglieds enden sofort; nach der Anmeldung wird
  ein eigenes Passwort verlangt; bis dahin lehnt der Server neue Passkeys und
  die 2FA-Einrichtung ab (`password_change_required`), damit sich niemand mit
  einem abgefangenen Temporärpasswort dauerhaft festsetzt. Admins können sich
  gegenseitig nicht zurücksetzen. Für den Betreiber (z. B. einziger Admin ausgesperrt):
  `Inferno.Server --reset-password <name> [--reset-2fa]` bei gestopptem Server.
  Jeder Reset steht im Moderationsprotokoll. **Ein Reset entfernt auch alle
  Passkeys des Kontos** (sie melden ohne Passwort und zweiten Faktor an; ein
  fremder Passkey hätte den Reset sonst überlebt) und macht begonnene
  Passkey-Registrierungen ungültig; Passkeys werden danach neu hinzugefügt.
- 2FA: Recovery-Codes werden als HMAC-SHA-256 mit einem Server-Schlüssel
  (`secrets/recovery-codes.key`) gespeichert; eine Kopie der Datenbank allein
  reicht nicht, um sie offline durchzuprobieren. TOTP-Schritte und Recovery-Codes werden atomar verbraucht. Nach 10
  falschen Codes für ein Konto werden 15 Minuten lang keine Codes mehr
  angenommen (`totp_locked`); das gilt zusätzlich zum IP-Limit und ist nur nach
  korrektem Passwort erreichbar. Derselbe Zähler gilt beim Login, beim
  Deaktivieren der 2FA und beim Bestätigen der Einrichtung. Eine begonnene
  Einrichtung muss binnen 15 Minuten bestätigt werden; sonst (und nach einem
  Neustart des Servers) wird sie neu gestartet.
- Passwörter werden nie gespeichert oder geloggt.
- Verlorene Refresh-Antworten: Jeder Refresh trägt eine zufällige Versuchs-ID,
  die der Client bei einer Wiederholung desselben Tokens beibehält. Legt der
  Client ein soeben rotiertes Token innerhalb von 30 Sekunden mit **derselben**
  Versuchs-ID erneut vor und wurde der Nachfolger noch nicht benutzt, gibt der
  Server statt eines Diebstahlalarms einen neuen Nachfolger aus und verwirft
  den unbenutzten. Ohne die ID, mit einer anderen ID oder nach Benutzung des
  Nachfolgers bleibt es Wiederverwendung: Alle Sitzungen werden widerrufen.
- Im Client werden Token-Rotationen prozessweit serialisiert. Hat ein anderer
  Teil der App (z. B. eine Schnellantwort aus einer Benachrichtigung) das
  gespeicherte Token bereits rotiert, übernimmt der Client das neuere statt
  das verbrauchte vorzulegen. Ein Refresh, der während einer Abmeldung
  zurückkommt, wird verworfen und das neue Token sofort widerrufen.
- **Sicherheitshinweise:** Neue Anmeldungen (mit dem Programmnamen),
  hinzugefügte oder entfernte Passkeys, neue oder entfernte Geräte, eine
  ersetzte Konto-Identität sowie 2FA an/aus speichert der Server mit der
  Sitzung, die sie auslöste (`security_notices`), und meldet sie allen
  verbundenen Geräten des Kontos (`SecurityNotice`), damit eine Übernahme
  auffällt. Sie bleiben, bis ein Gerät des Kontos sie erledigt
  (`DELETE /api/account/notices/{id}`; die übrigen erfahren es über
  `SecurityNoticeHandled`); ein Gerät, das offline war, holt sie beim
  nächsten Verbinden (`GET /api/account/notices`). Das Gerät der auslösenden
  Sitzung zeigt sie nicht, und ein Gerät bekommt nur, was seit seiner
  Einrichtung geschah (davor ist es Sache der übrigen Geräte). Erledigt sich,
  worum ein Hinweis fragt (Gerät oder Anmeldung entfernt, ein neues Gerät von
  einem anderen bestätigt, Passkey gelöscht, 2FA wieder an), löscht der Server
  ihn selbst; bestätigt sich ein Gerät selbst (mit dem
  Wiederherstellungsschlüssel), bleibt der Hinweis für die übrigen Geräte
  stehen. **Erledigen darf nur ein bestätigtes Gerät** (`device_not_confirmed`):
  Eine Anmeldung mit nichts als dem Passwort schließt den Hinweis über sich
  selbst nicht. Höchstens 50 je Konto, nach 30 Tagen gelöscht. Die Signale
  zwischen Geräten (Abgleich, Übergabe der Identität) werden nur gesendet,
  nicht gespeichert. Die App zeigt ein neues eigenes Gerät als eine
  Frage: Wartet es auf Bestätigung, fragt das Banner („Bestätigen“,
  „Entfernen“), und sein Anmeldehinweis gehört dazu. Auch Änderungen, für
  die das Passwort nötig ist (2FA eingeschaltet, Passkey entfernt,
  Konto-Identität ersetzt), fragen „Warst du das?“; „Nicht ich“ führt zum
  Passwortwechsel.
- Registrierung prüft Einladung und Benutzernamen, bevor das Passwort mit
  Argon2id gehasht wird; Anfragen, die ohnehin scheitern, kosten den Server
  keinen 64-MiB-Hash.

## Autorisierung

- Das erste Konto wird Admin und braucht den **Setup-Code**: Solange der
  Server kein Konto hat, schreibt er beim Start einen Code mit 16 Zeichen
  (rund 80 Bit) als Warnung in sein Log und in `setup-code.txt` im
  Datenverzeichnis (Modus 0600 bzw. eigene ACL; gelöscht mit dem ersten
  Konto), bei jedem Start einen neuen. Ohne
  ihn oder mit einem falschen lehnt der Server ab
  (`403 setup_code_invalid`), auch bei offener Registrierung. Der Vergleich
  läuft in konstanter Zeit; mit dem ersten Konto ist der Code verbraucht.
  Wer den Server nur erreicht, wird so nicht Administrator, wer sein Log
  lesen kann, schon. `INFERNO_ADMIN_*` legt das erste Konto ohne Code an.
- Danach ist Registrierung standardmäßig nur mit gültigem, nicht
  abgelaufenem Einladungscode möglich.
- Admin-Endpunkte erfordern die `admin`-Rolle aus dem signierten JWT.
- Raumnachrichten dürfen nur vom Autor (innerhalb 24 h) oder von der Moderation
  bearbeitet bzw. gelöscht werden. Admins dürfen das bei allen Nachrichten,
  Moderatoren nur bei Nachrichten von Mitgliedern (gleiche Hierarchie wie
  Mute/Kick).
- Verschlüsselte Nachrichten (Flüstern, private Räume) bearbeitet nur ihr
  Autor, innerhalb von 24 Stunden, mit einem neuen Umschlag (siehe
  „Bearbeiten“ unter Ende-zu-Ende-Verschlüsselung); Moderatoren können sie
  nicht bearbeiten. Löschen darf sie ihr Autor und, nach derselben
  Hierarchie wie in Räumen, ein Moderator.
- Flüsternachrichten prüfen die Teilnehmerschaft an der Unterhaltung. Ein
  Fremdzugriff auf eine Conversation-ID liefert keine Historie.
- **Rollenmatrix:**
  - `admin`: Rollen, Ban/Unban, Kick, Mute, Räume, Einladungen.
  - `moderator`: Mute/Kick von Mitgliedern, Löschen moderieren, Benutzerliste.
  - `member`: eigene Inhalte, Chat, Flüstern, Voice, Kontakte.
- Bei JWT-Validierung werden Rolle und Ban-Status **aus der Datenbank** gelesen;
  eine Demotion oder Sperre wirkt damit auch gegen ein noch gültiges Token.
- Mute (`MutedUntil`) blockiert Senden und Bearbeiten in Chat und Flüstern,
  `JoinVoice` und den Start einer Bildschirmfreigabe; aktive Voice-Sessions
  und eine laufende Bildschirmfreigabe des Ziels werden beendet. Ebenso
  gesperrt sind die Tipp-Anzeige, das Anlegen privater Räume, das
  Hinzufügen von Mitgliedern und das Eröffnen neuer Flüsterunterhaltungen:
  Über Raumname, Thema und die Benachrichtigung der Hinzugefügten ließe sich
  sonst trotz Mute weiter „schreiben“.
- Moderationsaktionen wirken vollständig, sobald sie gespeichert sind: Das
  Trennen der Verbindungen, das Beenden von Voice und Freigabe, der
  Protokolleintrag und (beim Reset) die Rückgabe des Temporärpassworts hängen
  nicht davon ab, dass der Client des Admins verbunden bleibt.
- Kick/Ban senden `ForceLogout` und schließen nach einer kurzen Karenzzeit
  (2 s) alle offenen SignalR-Verbindungen des Ziels serverseitig. Ein Client,
  der `ForceLogout` ignoriert, empfängt danach keine Raum-, Flüster- oder
  Präsenzereignisse mehr. Eine laufende Bildschirmfreigabe des Ziels endet
  sofort.
- Nachrichtenlänge, Usernames, Anzeigenamen, Raum- und Statusfelder werden
  serverseitig erneut validiert.
- Ein Entfernen von Räumen ist nicht möglich, wenn es der letzte Raum ist.

## Einladungen

- 12 Zeichen aus einem 32-Zeichen-Alphabet (~60 Bit), gruppiert als
  `XXXX-XXXX-XXXX`.
- In der Datenbank liegt nur der SHA-256-Hash plus ein vierstelliger Hint.
- Ablaufdatum und maximale Nutzung werden serverseitig durchgesetzt.
- Codes werden nach der Erstellung genau einmal im Klartext angezeigt.
- Die App gibt eine Einladung als eine Zeile und als QR-Code aus:
  `INFERNO:J:<Schlüssel, Base32>:<Code>:<Port>:<Host>`, nur Zeichen des
  QR-Alphanumerik-Modus. Sie nennt die Adresse und den SHA-256 des
  TLS-Schlüssels, wie ihn das Gerät des Admins gepinnt hat. Wer sie einfügt
  oder scannt und diese Adresse noch nicht kennt, vertraut genau diesem
  Schlüssel, ohne Rückfrage. Einen Schlüssel, dem das Gerät dort schon
  vertraut, ersetzt eine Einladung nie: Zeigt der Server einen anderen, kommt
  die Warnung mit beiden Fingerprints wie ohne Einladung. Die Zeile ist so
  geheim wie der Code und nur so vertrauenswürdig wie der Weg, auf dem sie
  ankommt.
- Die Zeile ist auch ein `inferno:`-Link, den das System an die App gibt
  (Klick, QR-Code in der Kamera-App). Ein solcher Link wirkt nicht stärker
  als eine eingefügte Zeile: Abgemeldet füllt er die Anmeldung aus wie
  eingefügt (gleicher Weg, gleiche Regeln für den Schlüssel) und schickt
  nichts ab außer der Abfrage der Server-Info; das Konto legt erst der Knopf
  an. Angemeldet ändert er nichts: Für den eigenen Server sagt die App das,
  für einen anderen fragt sie, ob abgemeldet werden soll. Ein Link, der
  keine Einladung ist, ergibt nur eine Meldung. Den Link schreibt die App
  nicht ins Log; ein zweiter Start reicht ihn über eine Datei nur für den
  Benutzer im Profil weiter, die die laufende App gleich wieder löscht.

## Rate Limits und Missbrauchsschutz

Die folgenden Werte sind die **Standardwerte**; Auth-, Upload-, Screen- und
Public-Limits sind über `Inferno:RateLimits` konfigurierbar, Inhalts- und
Protokollgrenzen über `Inferno:Limits`, Host-Grenzen über `Inferno:Resources`
(siehe [CONFIGURATION.md](CONFIGURATION.md)).

- Auth und Passkey-Ceremonies: 12 Requests/Minute/IP (Fixed Window). Dasselbe
  Budget gilt für alle Endpunkte, die das Passwort prüfen (Passwort ändern,
  andere Geräte abmelden, 2FA einrichten/bestätigen/deaktivieren, Passkey
  hinzufügen). Der Status-Poll einer Passkey-Anmeldung läuft über das
  allgemeine Budget (er verbrauchte sonst, was Browser und App für den
  Abschluss brauchen). Pro Konto sind höchstens fünf unfertige Zeremonien
  einer Art gleichzeitig offen; die ältesten weichen.
- Passwort-Login pro Konto: Nach 10 falschen Passwörtern in 15 Minuten
  werden Passwort-Logins für dieses Konto abgelehnt (`login_throttled`),
  egal von welcher Adresse – außer aus Netzen, aus denen sich das Konto in
  den letzten 30 Tagen erfolgreich angemeldet hat (bis zu acht). Diese Netze
  überstehen einen Neustart: Sie liegen in `secrets/login-networks.json`,
  Konto und Netz jeweils als HMAC-SHA-256 mit dem Schlüssel
  `secrets/login-networks.key` – ohne diesen Schlüssel verrät die Datei weder
  Namen noch Adressen (mit ihm lassen sich IPv4-Adressen durchprobieren; beide
  liegen im selben, nur dem Dienst lesbaren Verzeichnis). Fehlt oder ändert
  sich eine der Dateien, melden sich die Besitzer einmal neu aus ihrem Netz
  an. Passkeys und bestehende Sitzungen sind nicht betroffen. Nicht
  existierende Namen werden gleich behandelt, damit die Sperre nichts über
  vorhandene Konten verrät.
  Laufende, noch nicht entschiedene Prüfungen zählen mit: Gleichzeitig
  abgeschickte Versuche können das Limit nicht gemeinsam passieren. Namen und
  Passwörter jenseits der möglichen Länge werden abgelehnt, bevor etwas
  gemerkt oder gehasht wird.
- IPv6-Clients werden pro /64-Netz partitioniert (ein Anschluss hat in der
  Regel ein ganzes /64; pro Einzeladresse wäre jedes Budget beliebig oft neu
  zu haben), IPv4-Clients pro Adresse.
- Client-Adresse hinter Reverse Proxies: `X-Real-IP`/`X-Forwarded-For` zählen
  nur von Loopback oder `Inferno:RateLimits:TrustedProxies`;
  `X-Forwarded-For` wird von rechts gelesen, sodass ein Client keine Adresse
  voranstellen kann. `X-Real-IP` zählt nur, wenn der Proxy kein
  `X-Forwarded-For` mitschickt: Ein Proxy, der nur anhängt, reicht ein vom
  Client gesetztes `X-Real-IP` durch.
- Anhänge laufen als Stream durch den Server: Upload, Download und
  Schlüsselrotation halten von einer Datei nur wenige Blöcke zu 64 KiB im
  Speicher, nie die ganze Datei, gleich wie groß sie ist. Ein Konto hat
  höchstens 4 Downloads gleichzeitig offen, bis zu 16 weitere warten, mehr
  werden abgelehnt (`rate_limited`, 429). Ein Download muss im Schnitt
  mindestens 16 KiB/s lesen (nach 10 s Anlauf), über HTTP/1.1 wie über
  HTTP/2; sonst wird er abgebrochen und die Datei geschlossen.
- Uploads, die noch keine Nachricht nutzt: höchstens max(8, 3 × Anhänge pro
  Nachricht) Dateien und das Vierfache der Anhanggrenze pro Mitglied
  (`attachment_quota`); eigene unbenutzte Uploads lassen sich per
  `DELETE /api/attachments/{id}` sofort löschen. Das Kontingent wird anhand
  der angekündigten Länge geprüft, bevor die Datei gelesen wird, und mit der
  tatsächlichen Größe noch einmal, bevor sie abgelegt wird. Eine Datei über
  der Anhanggrenze wird abgewiesen, sobald mehr angekommen ist, auch ohne
  angekündigte Länge.
- Gespeicherte Anhänge insgesamt: höchstens 10 GB je Mitglied, gesendete
  eingeschlossen (`attachment_storage_quota`), und kein Upload, solange auf
  dem Datenlaufwerk weniger als 1 GB frei ist (`attachment_storage_full`).
  Beides ist einstellbar; die Grenze je Mitglied gilt je Konto, mehrere
  Konten zusammen begrenzt nur die Reserve des Laufwerks.
- Bildschirmfreigaben: höchstens 2 gleichzeitig pro Konto (eine endende und
  eine neue nach einem Raumwechsel) und 64 auf dem Server; private Räume:
  höchstens 25 pro Besitzer.
- Allgemeines Budget pro IP (IPv6: /64) für fast alle REST-Endpunkte –
  Suche, Profil, Räume, Anhang-Downloads, E2EE-Geräteschlüssel, Verwaltung und
  `/healthz`: Token-Bucket mit bis zu 120 Anfragen am Stück, danach 60 pro
  Minute. Clients hinter derselben IP teilen es.
- Passkey-Verwaltung läuft über das allgemeine Budget; das Starten einer
  Passkey-Registrierung zählt zum Auth-Budget (12/Minute).
- Uploads: standardmäßig 10 Requests/Minute/IP; maximal 25 MB pro Datei (beides über `Inferno:RateLimits` bzw. `Inferno:Limits` konfigurierbar). Dasselbe Budget gilt für manuelle Datenbank-Snapshots (`POST /api/admin/backups`).
- Bildschirmfreigabe: Frame-Uploads pro IP (Token-Bucket, 120 am Stück, 30 pro
  Sekunde), Frame-Abrufe pro Konto. Ein Frame-Upload wird erst gelesen, wenn
  der Aufrufer in diesem Raum gerade teilt. Frames werden stückweise
  ausgeliefert; eine Antwort, die der Zuschauer nicht binnen 10 Sekunden
  abnimmt, wird abgebrochen, und pro Konto sind höchstens vier Antworten
  gleichzeitig unterwegs.
- Nachrichten (Senden, Bearbeiten, Löschen, Reaktionen): 8 am Stück, danach
  eine pro Sekunde, **pro Konto** und gemeinsam für die Echtzeitverbindung und
  die HTTP-Endpunkte zum Senden (Schnellantworten). Tipp-Anzeigen: pro
  Verbindung.
- Suche: höchstens zwei Suchen gleichzeitig auf dem Server und eine pro
  Konto; weitere warten bis zu fünf Sekunden und erhalten dann `rate_limited`.
- Lesestände: 30 Pushes pro Verbindung (1/s nachgefüllt); `MarkReadMany`
  kostet ein Token je 10 Einträge (höchstens 200). Ein Push über dem Limit
  wird mit `rate_limited` abgelehnt, nicht still verworfen.
- Voice-E2EE-Schlüsselverkehr (`SendVoiceKeys`, `RequestVoiceKey`) hat ein
  eigenes Budget (60, 4/s) neben dem für Beitritt, Peers und Voice-Zustand
  (Stummschalten, fehlender Schlüssel).
- Echtzeitverbindungen pro Konto: 12 Verbindungsaufbauten, danach einer alle
  5 s; jeder Auf- und Abbau wird an alle Online-Clients gemeldet. Offene
  Anfragen an den Hub sind pro Konto begrenzt (2 × `MaxConnectionsPerUser` + 4,
  also 14), gezählt ab dem Eintreffen und nicht erst nach dem
  SignalR-Handshake; darüber antwortet der Server mit 429.
- Voice: max. 100 UDP-Pakete/s pro Session, max. 1200 Byte pro Datagramm,
  Replay-Schutz.
- Request-Bodys: standardmäßig 1 MiB pro Request; nur der Anhang-Upload
  (Anhanglimit + 1 MiB) und der Upload von Bildschirm-Frames (2 MiB) dürfen
  mehr. Logins mit Passwörtern über 1024 Zeichen werden vor Argon2 abgelehnt.
- Kestrel: Header-Timeout 20 s, Verbindungslimit 512.
- Statusänderungen und Voice-Statuswechsel sind pro SignalR-Verbindung
  gedrosselt; Präsenz-Broadcasts gibt es nur bei echten Änderungen.
- Bildschirm-Frames: Abruf max. 30/s pro Konto (Burst 60), unveränderte Frames
  werden per ETag mit `304 Not Modified` beantwortet.
- Maximal 5 gleichzeitige SignalR-Verbindungen pro Account.

Alle konfigurierten Werte werden beim Start über `InfernoOptions.Normalize()`
in einen sicheren Bereich geklemmt. Eine fehlerhafte Konfiguration kann die
Grenzen daher nicht unter ein sicheres Minimum senken: `PasswordMinLength`
bleibt ≥ 8, `MaxConnectionsPerUser` ≥ 1, Rate-Limit-Permits ≥ 1, und ein
invertiertes Min/Max-Paar wird repariert.

### Fehlermeldungen an Clients

Der Client zeigt lokalisierte Fehlercodes (`message_invalid`, `rate_limited`,
`forbidden`, …). Damit diese Codes den Client erreichen, ist
`EnableDetailedErrors` aktiviert – das allein würde jedoch **jede** Ausnahme
inklusive interner Details (etwa SQLite-Fehlertexte) an Clients liefern.
Deshalb normalisiert `HubErrorFilter` (`src/Inferno.Server/Hubs/HubErrorFilter.cs`)
jede aus einer Hub-Methode **oder dem Verbindungsaufbau** entkommende Ausnahme: `HubException` und
Domänen-Exceptions behalten ihren Code, alles andere wird zu `internal_error`
und nur serverseitig mit Stacktrace geloggt. Über SignalR verlässt damit
ausschließlich ein kurzer, stabiler Code den Prozess.

HTTP-Fehler laufen unverändert über `ApiExceptionMiddleware` als RFC-7807-
Problem mit `code`-Extension; auch dort werden keine Stacktraces ausgeliefert.

## Ende-zu-Ende-Verschlüsselung (Flüstern und private Räume)

- **Immer an, kein Schalter:** Der Client verschlüsselt jede Nachricht und
  jeden Anhang im Flüstern und in privaten Räumen. Geht das nicht (der
  Kontakt hat noch kein Gerät, die Geräte eines Kontos haben sich geändert,
  der eigene Schlüsselspeicher ist nicht lesbar), wird nicht gesendet; einen
  Rückfall auf Klartext gibt es nicht.
- **Der Server setzt die Regel durch, ohne Ausnahme und ohne Einstellung:**
  Eine Nachricht ohne Umschlag in einem Flüstern oder einem privaten Raum
  lehnt er mit `encryption_required` ab; einen Umschlag, der nicht das eine
  Format hat oder einen anderen Autor nennt, mit `encrypted_content_invalid`;
  einen Umschlag in einem öffentlichen Raum mit
  `e2ee_public_room_unsupported`. Flüstern speichert er nur als Umschlag
  (es gibt keine Klartext-Spalte dafür). Den Inhalt prüfen können nur die
  Empfänger. Der Server durchsucht verschlüsselte Nachrichten nicht.
- **Suche auf dem Gerät:** In Flüstern und privaten Räumen lädt die App den
  Verlauf seitenweise wie beim Lesen, öffnet ihn auf dem Gerät mit denselben
  Prüfungen (Gerät, Signatur, Bindung) und durchsucht ihn dort. Der
  Suchbegriff geht in keine Anfrage. Was dafür geöffnet wurde, bleibt nur im
  Arbeitsspeicher, solange die Suche offen ist; einen Suchindex auf dem
  Datenträger gibt es nicht. Nachrichten, die sich nicht öffnen lassen,
  findet sie nicht.
- **Bearbeiten:** Eine Bearbeitung ist ein neuer Umschlag desselben Kontos
  für dieselbe Nachricht. Ihr Inhalt trägt die Nonce und die signierte
  Sendezeit der Nachricht, ihre Anhänge (mit deren Schlüsseln) und eine
  Revisionsnummer (1, 2, …) mit der Zeit der Bearbeitung. Der Server nimmt
  sie nur vom Autor an (`forbidden` sonst, auch für Moderatoren), innerhalb
  von 24 Stunden (`edit_window_expired`) und nur als Umschlag in dessen
  Namen (`encryption_required`, `encrypted_content_invalid`); er ersetzt den
  alten Umschlag und setzt `EditedAt`. Die Empfänger öffnen die Bearbeitung
  wie eine neue Nachricht (Gerät des Autors, Signatur, Absenderschlüssel)
  und prüfen die Bindung an genau diese Nachricht (Nonce, signierte
  Sendezeit): Hängt der Server sie an eine andere Nachricht, erscheint der
  Hinweis auf einen wiederholten Umschlag. Angezeigt wird sie nur mit einer
  höheren Revision als die gezeigte, sodass ein Server keine ältere Fassung
  zurückspielen kann, solange die App die neuere kennt; wer den Verlauf neu
  lädt, sieht die Fassung, die der Server liefert. „Bearbeitet“ zeigt die
  App nur bei einer signierten Revision. Eine Bearbeitung geht wie eine neue
  Nachricht an die Mitglieder von jetzt: Wer einem privaten Raum nach der
  Nachricht beigetreten ist, kann danach auch sie samt ihren Anhängen
  lesen.
- **Text in öffentlichen Räumen ist nicht Ende-zu-Ende-verschlüsselt:** Dort
  ist jedes Servermitglied Empfänger, und wer das ist, sagt der Server; ein
  Schloss hätte mehr versprochen, als es hält. Der Client sendet dort offen
  und zeigt über dem Verlauf „TEXT UNVERSCHLÜSSELT“ (mobil „Öffentlich · Text
  unverschlüsselt“); der Tooltip dazu sagt, dass Voice auch dort
  Ende-zu-Ende-verschlüsselt ist. Einen Umschlag öffnet er dort nicht.
- **Klartext in einem verschlüsselten Gespräch wird nicht angezeigt:** Eine
  Nachricht ohne Umschlag in einem privaten Raum kann nur der Server
  eingefügt haben. Der Client zeigt statt ihres Textes „Nicht angezeigt:
  Diese Nachricht kam unverschlüsselt in einem verschlüsselten Gespräch
  an …“ mit dem Hinweis „Ungültig“ und lässt ihre Anhänge weg.
- **Mitglieder ohne Gerät** halten einen privaten Raum nicht auf: Wer sich
  noch auf keinem Gerät angemeldet hat, bekommt keine Kopie und kann die
  Nachricht auch später nicht lesen; der Absender sieht, wen das betrifft.
- Jedes Gerät erzeugt lokal eine P-256-ECDH-Identität und einen separaten
  P-256-ECDSA-Signaturschlüssel. Die privaten Schlüssel bleiben in
  `device-keys.json`, versiegelt mit dem Schlüssel aus dem Schlüsselbund des
  Systems (siehe **Daten auf dem Gerät**). Der Server speichert nur
  öffentliche Schlüssel in `device_keys`.
- Jede Nachricht wird unter dem Absenderschlüssel des sendenden Geräts
  verschlüsselt (siehe **Nachrichtenprotokoll** unten); der Server erhält
  nur den Umschlag.
- Jeder Envelope enthält signiert die Client-Nonce der Nachricht und die
  Sendezeit des Absenders. Empfänger prüfen beides gegen den Nachrichteneintrag
  des Servers (Abweichung der Zeit max. 48 h) und erkennen zwei Nachrichten
  desselben Absenders mit derselben Nonce als Wiederholung. Dafür merkt sich
  jedes Gerät 30 Tage lang, unter welcher Nachrichten-ID es jeden Envelope
  gesehen hat (nur ein Hash von Konto, Unterhaltung, Absender und Nonce, in
  `e2ee-seen-envelopes.json`), auch über Neustarts und außerhalb der geladenen
  Liste. Ein Server kann einen alten Envelope damit nicht unbemerkt als neue
  Nachricht ausliefern, auch keinen gelöschten, sofern das Gerät das Original
  gesehen hat. Weicht die Zeit des Servers um mehr als zehn Minuten von der
  signierten ab, steht die signierte unter der Nachricht. Ein Envelope ohne
  Nonce oder Sendezeit gehört zu keiner Nachricht und wird nicht angezeigt.
- Eine Nachricht, die Verschlüsselung beansprucht (auch mit leerem Chiffrat),
  wird nur mit dem Text angezeigt, den ihre Entschlüsselung ergibt – nie mit
  dem Klartext des Servers und nie mit Schloss-Symbol ohne Entschlüsselung.
- Geräteschlüssel müssen benannte P-256-Schlüssel sein (Server und Client
  prüfen Kurve und Länge). Ein Empfänger mit unbrauchbarem Schlüssel wird
  übersprungen, statt die Nachricht für alle zu verhindern.
- Der Widerrufszeitpunkt eines Geräts ist unveränderlich; ein erneuter Widerruf
  verschiebt die Grenze, bis zu der seine Nachrichten gelten, nicht.
- Die Sicherheitsnummer im Flüstern-Header besteht aus einem Fingerprint pro
  Konto, in der Reihenfolge der Konto-IDs, sodass beide Seiten dieselbe
  Zeichenkette sehen: sechs Gruppen zu fünf Ziffern (rund 100 Bit) aus der
  Konto-ID und dem Fingerprint der Konto-Identität, gebildet mit 5200 Runden
  SHA-512, damit jeder Versuch, eine Identität zu einer vorgegebenen Nummer
  zu finden, entsprechend teuer ist. Sie hängt nur an der Identität: Sie
  bleibt gleich, wenn Geräte kommen und gehen, ein einmaliger Vergleich gilt
  weiter. Sie muss über einen **anderen** Kanal verglichen werden, um aktive
  Schlüssel-Substitution zu erkennen. Das Schloss im Flüstern öffnet die
  Nummer mit Namen und als QR-Code `INFERNO:S:<Kennung>:<60 Ziffern>` (eine
  40-Bit-Kennung des Gesprächs aus beiden Konto-IDs, dann beide
  Fingerprints; nur Zeichen des QR-Alphanumerik-Modus, Version 4). Der Code
  enthält nichts, was die Nummer nicht ohnehin zeigt. Die Android-App
  scannt den Code des anderen im selben Flüstern und vergleicht ihn mit
  `SafetyNumberCode.Compare` (zeitkonstant); ohne Kamera (Desktop, iOS)
  werden die Ziffern verglichen. Gezeigt wird die Nummer der Identität,
  die das Gerät für den Kontakt akzeptiert hat; nennt der Server eine
  andere, die ein Gerät des Kontakts gültig zertifiziert, merkt sich das
  Gerät das schon beim Öffnen des Flüsterns als Änderung (Hinweis über dem
  Eingabefeld) und zeigt bis zur Bestätigung die neue Nummer: die, die vor
  dem Bestätigen zu vergleichen ist. Eine Identität, die keines der
  gelisteten Geräte zertifiziert, ändert die Nummer nicht.
- **Verifiziert:** Hat der Besitzer die Sicherheitsnummer mit dem Kontakt
  verglichen, tippt er im Schloss „Nummern stimmen überein“ oder scannt
  den Code des Kontakts („QR-Code scannen“, nur Android). Danach zeigt
  die App den Kontakt als verifiziert: „Verifiziert“ statt
  „Verschlüsselt“ in der Kopfzeile des Flüsterns, ein Häkchen in der
  Flüsterliste, in den Mitglieder- und Kontaktlisten und im Voice-Raum.
  Das eigene Konto erscheint weder so noch so. Gespeichert wird je Kontakt
  der Fingerprint der verglichenen Konto-Identität mit der Zeit des
  Vergleichs (`DeviceKeyLedger`, `Verifications` im lokalen
  Schlüsselspeicher neben den akzeptierten Identitäten, auf demselben
  Schreibweg) und, verschlüsselt, im Tresor des Kontos (siehe
  **Verifizierungen im Tresor**). Verifiziert werden
  kann nur die Identität, die das Gerät für den Kontakt akzeptiert hat,
  nur solange keine Änderung auf Bestätigung wartet, und nur mit genau
  der Nummer dieser Identität: Hat sie sich seit dem Anzeigen geändert,
  lehnt das Gerät ab („Die Sicherheitsnummer hat sich gerade geändert“).
  Ein gescannter Code verifiziert nur, wenn er dieselbe Nummer trägt; die
  App sagt, ob die Codes nicht übereinstimmen (jemand dazwischen, oder eine
  Seite hat eine Änderung noch nicht bestätigt), ob er zu einem anderen
  Gespräch gehört oder gar kein Inferno-Code ist. Weil die Identität alle
  Geräte des Kontakts zertifiziert, bleibt er verifiziert, wenn Geräte
  kommen und gehen. **Eine Änderung bleibt sichtbar:** Nennt der Server
  für einen verifizierten Kontakt eine andere Identität, zeigt die App
  „Sicherheitsnummer geändert“ (Kopfzeile, Warnzeichen in den Listen), und
  das Bestätigen der Änderung macht ihn nicht wieder verifiziert. Erst ein
  neuer Vergleich oder „Bestätigung zurücknehmen“ beendet diesen Zustand;
  kehrt die verglichene Identität selbst zurück, gilt er wieder als
  verifiziert. **Verifiziert gilt für das Konto:** Jedes bestätigte Gerät
  des Kontos zeigt, was auf einem von ihnen verglichen oder zurückgenommen
  wurde, auch ein später hinzugefügtes oder mit dem
  Wiederherstellungsschlüssel eingerichtetes (siehe **Verifizierungen im
  Tresor**). Der Kontakt erfährt nicht, ob er verifiziert wurde.
- **Konto-Identität:** Jedes Konto hat ab seinem ersten Gerät eine
  Identität aus zwei Schlüsseln, ECDSA P-256 und ML-DSA-65 (FIPS 204), die
  gemeinsam signieren: Jede Aussage der Identität trägt beide Signaturen,
  und beide müssen stimmen. Wer P-256 bricht (mit einem Quantencomputer)
  oder eine Schwäche in ML-DSA findet, fälscht allein nichts. Das erste
  Gerät eines Kontos erzeugt sie und meldet sich mit ihr und seinem
  Zertifikat an; ohne sie nimmt der Server es nicht an
  (`identity_required`), eine zweite Identität lehnt er ab
  (`identity_exists`). Die Identität zertifiziert jedes Gerät des Kontos:
  eine Signatur über Konto-ID, Geräte-ID und **alle** öffentlichen
  Schlüssel des Geräts (ECDH, ECDSA, ML-KEM); der Server prüft sie, bevor
  er sie speichert. Ein Gerät ohne gültiges Zertifikat bekommt nichts und
  zählt nicht als Absender. Der öffentliche Schlüssel ist 2,7 KB groß, eine
  Signatur 4,5 KB (Base64). Der private Schlüssel bleibt auf den Geräten des
  Kontos: Ein neues Gerät meldet sich, ein bestehendes zeigt „Neues Gerät …
  wartet auf deine Bestätigung“. Nach einem **Abgleich beider Geräte**
  (nächster Punkt) zertifiziert das bestehende das neue und übergibt ihm den
  Schlüsselbund des Kontos (Identität, Tresorschlüssel,
  Wiederherstellungsschlüssel; siehe **Tresor und
  Wiederherstellungsschlüssel**) – hybrid (ECDH P-256 und ML-KEM-768, siehe
  *Übergabe* unter **Nachrichtenprotokoll**) für genau dieses Gerät
  verschlüsselt und vom bestätigenden Gerät signiert; der Server leitet den
  Umschlag nur weiter (im Speicher, höchstens eine Stunde). Ohne altes Gerät
  bestätigt sich ein neues mit dem Wiederherstellungsschlüssel. Wer weder
  ein Gerät noch den Schlüssel hat, kann eine neue Identität erzeugen; die
  Zertifikate der alten fallen weg, das ersetzende Gerät ist sofort von der
  neuen zertifiziert, Kontakte müssen die Änderung bestätigen, und was unter
  den alten Tresorschlüsseln liegt, bleibt unlesbar.
  **Ersetzen verlangt das Passwort und, bei eingerichteter
  Zwei-Faktor-Anmeldung, einen Code** (`PUT /api/e2ee/identity` mit
  `CurrentPassword`, `TwoFactorCode` und dem Zertifikat der neuen Identität
  für das anfragende Gerät, sonst `400 current_password_invalid`,
  `totp_required` oder `totp_invalid`; der Endpunkt zählt zum Anmelde-Limit):
  Eine Sitzung allein, etwa ein abgegriffenes Token oder ein
  unbeaufsichtigtes Gerät, reicht nicht, und ein bekanntes Passwort auch
  nicht. Der Code ist ein aktueller aus der Authenticator-App oder ein
  Wiederherstellungscode, mit derselben Sperre nach Fehlversuchen und
  demselben Schutz vor Wiederverwendung wie beim Anmelden. **Kein Gerät gibt seine
  Identität auf, weil der Server eine andere nennt.** Hält ein Gerät eine
  Identität und der Server nennt eine andere, behält es seine, zeigt „Die
  Konto-Identität wurde von einem anderen Gerät ersetzt“ und lässt den
  Besitzer entscheiden: „Das war ich nicht“ stellt die eigene Identität mit
  dem Passwort wieder her, „Das war ich“ gibt sie auf, und das Gerät wartet
  dann wie ein neues auf Bestätigung. Ein Gerät, das eine Identität hält,
  erzeugt keine weitere, außer der Besitzer **erneuert** sie dort
  (`E2eeService.RenewAccountIdentityAsync`, Einstellungen → „Gerät
  verloren?“): für den Fall, dass ein entferntes Gerät in fremden Händen
  ist, denn es hält die bisherige Identität und könnte mit einem Server,
  der mitspielt, Geräte für das Konto zertifizieren. Das Erneuern verlangt
  wie jedes Ersetzen Passwort und zweiten Faktor; es erzeugt eine neue
  Identität, einen neuen Tresorschlüssel und einen neuen
  Wiederherstellungsschlüssel und behält alle bisherigen
  Tresorschlüssel: Der Verlauf bleibt auf diesem Gerät, auf jedem später
  bestätigten und mit dem neuen Wiederherstellungsschlüssel lesbar. Die
  übrigen Geräte des Kontos fragen den Besitzer („Das war ich“) und
  werden neu bestätigt; jeder Kontakt sieht die Änderung.
- **Geräteabgleich:** Welche Schlüssel ein neues Gerät hat,
  sagt dem bestätigenden Gerät nur der Server. Ohne Abgleich verpackte es die
  Konto-Identität für jeden Schlüssel, den der Server (oder jemand mit einer
  gestohlenen Sitzung) dort nennt. Deshalb gibt es zwei Wege, und keinen
  ohne einen davon (`DevicePairingCrypto`, `E2eeService.DevicePairing.cs`):
  - **Sechs Ziffern.** Beide Geräte leiten sie aus allem ab, was sie selbst
    glauben: allen Schlüsseln beider Geräte (auch den KEM-Schlüsseln), der
    Konto-Identität und je einem
    Zufallswert. Das bestätigende Gerät legt sich auf seinen Wert fest
    (SHA-256-Commitment), bevor es den des neuen sieht, und deckt ihn erst
    danach auf; es nimmt genau eine Antwort an. Wer dazwischen sitzt und
    jeder Seite andere Schlüssel zeigt, muss seine Werte wählen, bevor er
    die kennt, die die Ziffern bestimmen: ein blinder Versuch mit
    1 : 1 000 000 statt Probieren, bis sechs Ziffern passen. Die Identität
    verlässt das bestätigende Gerät erst nach „Stimmt überein“, verpackt für
    die verglichenen Schlüssel (nicht für das, was der Server dann nennt),
    und das neue Gerät nimmt sie erst nach seinem eigenen „Stimmt überein“
    an, und nur von dem Gerät, mit dem es verglichen hat.
  - **QR-Code.** Das neue Gerät zeigt einen 128-Bit-Hash aller seiner
    Schlüssel und ein Geheimnis aus 16 Zufallsbytes, das das Gerät nur über
    seinen Bildschirm verlässt (`INFERNO:D:…` in Base32, nur Zeichen des
    QR-Alphanumerik-Modus, Version 5: große Module, die ein Telefon auch aus
    Abstand liest). Das bestätigende Gerät scannt ihn,
    vergleicht den Hash mit den Schlüsseln, die der Server nennt (bei
    Abweichung bestätigt es nichts), und schickt mit der Identität einen
    HMAC über Konto, beide Geräte und den Identitätsschlüssel. Das neue
    Gerät nimmt die Identität nur mit gültigem HMAC an.
  - Der Server leitet die Schritte des Abgleichs weiter
    (`POST`/`GET /api/e2ee/pairing`, nur zwischen aktiven Geräten desselben
    Kontos, im Speicher, zehn Minuten, höchstens 32 Nachrichten je Konto)
    und kann sie verändern oder verschweigen; das zeigt sich als
    verschiedene Ziffern oder als Abgleich, der nicht zustande kommt.
  - **Grenzen:** Der Vergleich ist die Prüfung. Wer „Stimmt überein“ wählt,
    obwohl die Ziffern verschieden sind oder das andere Gerät nicht vor ihm
    liegt, übergibt die Identität dem Falschen. Sechs Ziffern lassen einem
    Angreifer je Versuch eine Chance von eins zu einer Million; jeder Versuch
    braucht eine Bestätigung von Hand. Scannen können nur die
    Android-Clients (ein Foto über die Kamera-App, ohne Kamera-Berechtigung
    für Inferno; die Datei liegt im Cache der App und wird sofort gelöscht).
    Das Scannen ist gebaut und in Tests mit gezeichneten Codes geprüft, aber
    noch nicht auf einem echten Gerät erprobt.
- **Geräte-Gedächtnis:** Der Client merkt sich pro Konto die akzeptierte
  Identität (`DeviceKeyLedger`, im lokalen Schlüsselspeicher) und, wenn der
  Besitzer verglichen hat, die verifizierte (siehe **Verifiziert**). Beim
  ersten Kontakt übernimmt er die Identität, die der Server nennt, wenn sie
  mindestens eines der gelisteten Geräte zertifiziert (Vertrauen beim
  ersten Kontakt; erst der Vergleich der Sicherheitsnummer bestätigt sie),
  außer der Besitzer hat auf einem seiner Geräte eine andere verglichen
  (siehe **Verifizierungen im Tresor**).
  Ein Gerät zählt nur mit gültigem Zertifikat dieser Identität: Es bekommt
  ohne Rückfrage Kopien (auch ein neues Gerät nach einer Neuinstallation,
  sobald ein anderes Gerät des Kontos es bestätigt hat), und was es
  signiert, gilt als Nachricht des Kontos. Ein Gerät ohne Zertifikat
  bekommt nichts, und seine Nachrichten werden nicht angezeigt („… ist von
  seinem Konto nicht bestätigt“), auch beim ersten Kontakt. Nennt der
  Server später eine andere Identität (auch für das eigene Konto), wird in
  Flüstern und privaten Räumen nichts mehr an dieses Gespräch verschlüsselt
  und nichts angezeigt, was ein Gerät unter der neuen Identität signiert
  hat, bis der Nutzer die Änderung bestätigt („Neue Sicherheitsnummer bei
  …“ über dem Eingabefeld). Im Voice bekommt ein Gerät unter einer nicht
  bestätigten Identität keinen Schlüssel und wird als Schlüsselgeber nicht
  akzeptiert; der Raum läuft ohne es weiter. Bestätigt wird genau die
  Identität, die gesehen wurde, nicht was der Server im Moment des Klicks
  nennt. Das eigene Konto gilt mit der Identität, die dieses Gerät hält.
  Ein Server, der einem Konto ein eigenes Gerät unterschiebt, erhält damit
  keine Kopien, und niemand wird gefragt. Gegen zwei
  Desktop-Apps an einem echten Server geprüft: Ein zweites Gerät wurde auf
  dem ersten bestätigt und erhielt die Identität, der Kontakt schrieb ohne
  Rückfrage an beide, ein direkt in die Datenbank eingetragenes Gerät bekam
  keine Kopie, und die Sicherheitsnummer blieb gleich. Ein angeblich
  widerrufenes Gerät, das der Server nachträglich nennt, zählt damit nicht
  mehr als Absender. Öffentliche Räume betrifft das nicht: Dort wird nicht
  verschlüsselt.
- **Ein privater Raum bleibt privat:** Hat ein Gerät die signierte
  Mitgliederliste eines Raums einmal angenommen, behandelt es ihn als
  privat, auch wenn der Server ihn später als öffentlich führt. Sonst
  bekäme ein solcher Server die nächsten Nachrichten, das Gespräch und den
  geteilten Bildschirm im Klartext. Ohne Liste verschlüsselt das Gerät
  dann nichts für den Raum und sagt warum.
- **Private Räume: Code, Einladung, Nachweis.** Den Code eines privaten
  Raums zieht die App des Besitzers (`RoomInviteCrypto`: 120 Bit, sechs
  Vierergruppen in Base32); der Server sieht ihn nie, auch nicht beim
  Beitritt. Aus dem Code folgen über HKDF-SHA256 zwei Werte, von denen
  keiner etwas über den anderen verrät: ein **Suchwert**, den die App beim
  Anlegen, beim neuen Code und beim Beitritt schickt und von dem der Server
  nur den SHA-256-Hash speichert (`channels.JoinCodeHash`, eindeutig: ein
  Code öffnet genau einen Raum), und ein Ed25519-Schlüsselpaar, die
  **Einladung**. Ihren öffentlichen Teil signiert der Besitzer in die
  Mitgliederliste. Wer beitritt, signiert mit dem privaten Teil sein Konto
  (Einladung und Konto-ID): Dieser **Nachweis** gilt nur für dieses Konto
  und nur für diese Einladung, also nur in diesem Raum und nur bis zum
  nächsten Code. Der Server prüft ihn beim Beitritt (`room_proof_invalid`)
  und hebt ihn mit der Mitgliedschaft auf (`channel_members.JoinTicket`,
  `JoinProof`); jede App prüft ihn selbst noch einmal.
- **Signierte Mitgliederliste privater Räume:** Ein privater Raum hat ab
  seiner Erstellung eine Liste, die sein Besitzer mit der Konto-Identität
  signiert (mit beiden Schlüsseln der Identität: Raum, Besitzer, Version,
  Zeitpunkt, die sortierten Konto-IDs der Mitglieder, die er selbst
  aufgenommen hat, die Einladungen, höchstens zwei, und die Konten, die er
  entfernt hat). Die App des Besitzers wählt die Raum-ID und signiert
  Version 1 (nur der Besitzer und die Einladung des Codes), bevor der Server
  vom Raum erfährt; der Server legt den Raum nur mit genau dieser Liste an
  (`POST /api/channels/private`, sonst `member_list_invalid`, ohne
  Konto-Identität `identity_missing`). Mitglied ist, wen die Liste nennt,
  und wer einen gültigen Nachweis für eine ihrer Einladungen hat, ohne die
  entfernten Konten (`RoomMemberListCrypto.EffectiveMembers`). Ein Client
  verschlüsselt in einem privaten Raum nur an Geräte der Konten, die der
  Server als Mitglieder führt **und** die Liste zu Mitgliedern macht (das
  eigene Konto bekommt immer eine Kopie). Wer mit dem Code beitritt, ist
  damit sofort Mitglied, ohne dass der Besitzer etwas tut oder seine App
  läuft. Wen der Server ohne Code hinzufügt, bekommt nichts: Der Absender
  sieht „Verschlüsselte Nachrichten gehen nicht an …“, das betroffene Konto
  selbst, dass die anderen nicht für es verschlüsseln, und der Besitzer
  über dem Verlauf, wen der Server so führt, mit „Aufnehmen“ (signiert sie
  in die Liste; einzeln unter „Raum verwalten“). Lädt der Besitzer einen
  Kontakt direkt ein, signiert seine App ihn sofort in die Liste. Entfernt
  er ein Mitglied, signiert sie es zuerst in die Liste der Entfernten und
  entfernt es dann auf dem Server (`channel_removals`): Weder ein Nachweis,
  den es noch hat, noch der Server bringt es zurück. Wer selbst geht,
  braucht keine neue Liste; er ist nicht mehr unter den Mitgliedern des
  Servers.
  - Der Server speichert die Liste (`channels.SignedMemberList`) und gibt
    sie mit den Nachweisen der aktuellen Mitglieder heraus
    (`GET /api/e2ee/channels/{id}/member-list`, `RoomMembershipDto`). Eine
    neue nimmt er nur vom Besitzer an, mit gültiger Signatur, höherer
    Version und denselben Einladungen (`PUT`, sonst `member_list_invalid`
    bzw. `409 member_list_outdated`): Die Einladungen ändert nur ein neuer
    Code, zusammen mit dem Suchwert und den Nachweisen.
  - Jedes Gerät merkt sich pro Raum den Besitzer und die zuletzt
    angenommene Version samt Hash der ganzen Liste (Mitglieder, Einladungen,
    Entfernte). Eine fehlende Liste, eine ungültige Signatur, eine geänderte
    Besitzer-Identität, ein anderer Besitzer, eine ältere oder bei gleicher
    Version andere Liste halten die Verschlüsselung im Raum an
    (Fehlermeldung beim Senden, der Text bleibt im Eingabefeld). Die App des
    Besitzers baut nie auf einer älteren eigenen Liste auf (sonst kämen
    Entfernte zurück).
  - **Neuer Code:** Die App des Besitzers zieht einen neuen Code und
    signiert eine neuere Liste, die alle namentlich nennt, die jetzt Mitglied
    sind (auch die, die es nur per Nachweis sind), und die neue Einladung
    statt der alten trägt (`POST /api/channels/{id}/rotate-code`). Der
    Server tauscht den Suchwert, verwirft die Nachweise und nimmt die Liste
    nur an, wenn sie jedes Mitglied mit gültigem Nachweis nennt oder
    ausschließt; wer in der Zwischenzeit beigetreten ist, lässt sie mit
    `409` scheitern, und die App signiert neu. Der alte Code findet danach
    keinen Raum mehr, und ein alter Nachweis zählt nicht mehr.
  - Signieren können nur Geräte, die die Konto-Identität halten; sonst sagt
    die App „Bestätige dieses Gerät zuerst mit einem deiner anderen
    Geräte.“ Den Code zeigt sie nur dem Besitzer, gleich nach dem Anlegen
    oder dem neuen Code; gespeichert wird er nirgends.
  - **Was der Server kann und was nicht:** Niemanden, den er hinzufügt,
    erkennen die Apps als Mitglied an: Für einen Nachweis bräuchte er den
    Code, für die Liste die Konto-Identität des Besitzers. Ein Entfernter
    bleibt draußen, auch mit einem gültigen Nachweis. Der Server erfährt
    aber, wer wann beitritt und wer Mitglied ist; er kann Beitritte
    ablehnen, Mitglieder aus seiner Liste nehmen (dann bekommen sie nichts
    mehr), Nachweise oder die Liste zurückhalten (dann bekommt der Betroffene
    nichts, oder niemand verschlüsselt), und er kann jemanden, der selbst
    gegangen ist, mit dessen altem Nachweis wieder hinzufügen, bis zum
    nächsten Code (wen der Besitzer namentlich aufgenommen hat, auch ohne
    Nachweis). Wer den Code kennt, ist Mitglied: Er ist so geheim zu halten
    wie ein Schlüssel. Die Liste gilt für Text, Anhänge und Reaktionen, für
    Voice und für die Bildschirmfreigabe (siehe **Voice in privaten
    Räumen**).
  - In Integrationstests mit echten Clients am echten Server geprüft: Wer
    mit dem Code beitritt, liest mit, während die App des Besitzers
    geschlossen ist; ein direkt in die Datenbank eingetragenes Mitglied
    bekommt keine Kopie, und der Absender wird gewarnt; ein entferntes
    Mitglied kommt mit dem Code nicht zurück und bekommt auch mit einem
    gültigen Nachweis, den die Datenbank ihm einträgt, keine Kopie; nach
    einem neuen Code sind alle noch Mitglied, der alte öffnet nichts mehr,
    und wer während des Wechsels beitritt, behält seinen Platz. Im Voice
    bekommen die Mitglieder den Schlüssel des Gesprächs; ein direkt in die
    Datenbank eingetragenes Konto bekommt ihn nicht, und den Schlüssel, den
    es verteilt (seine App führt als kleinste Konto-ID das Gespräch in
    eigenen Augen an und beantwortet sogar die Anfragen der anderen), nimmt
    niemand an; wer während des Gesprächs mit dem Code beitritt, bekommt ihn,
    sobald die anderen die Liste neu geprüft haben. Auf einem Bildschirm
    durchgeklickt ist das nicht.
- Eine verschlüsselte Nachricht wird nur mit den Anhängen angezeigt, die ihr
  signierter Inhalt nennt; was der Server zusätzlich an die Nachricht hängt,
  erscheint nicht. Fehlt ein genannter Anhang in der Liste des Servers, steht
  unter der Nachricht, wie viele nicht mitgeliefert wurden.
- **Bilder im Verlauf:** Bilder bis 10 MB lädt, entschlüsselt und zeigt die
  App von selbst (`ImageThumbnailService`), auf dem Handy nur, solange die
  Verbindung nicht getaktet ist (Android: `IsActiveNetworkMetered`, iOS:
  Mobilfunk, Hotspot oder Datensparmodus über `NWPathMonitor`; unbekannt
  zählt als getaktet). Dekodiert wird wie in der Vorschau mit
  `SafeImageDecoder` (Größe aus dem Kopf, höchstens 640 Pixel breit,
  Dekompressionsbomben abgewiesen); die entschlüsselten Bytes werden danach
  überschrieben, das kleine Bild bleibt nur im Arbeitsspeicher (höchstens
  64 über die sichtbaren hinaus), nie auf der Platte. Dass Bilder
  unaufgefordert dekodiert werden, vergrößert die Angriffsfläche: Eine
  Lücke im Bilddecoder (Skia) wäre schon beim Ansehen des Verlaufs
  erreichbar, nicht erst beim Öffnen. Wer schreibt, sieht außerdem am
  Download-Zeitpunkt, dass das Bild geladen wurde; der Server sah das auch
  bisher bei jedem Öffnen.
- Die Schlüssellisten anderer Mitglieder enthalten nur die Schlüssel:
  Gerätenamen und der Zeitpunkt der letzten Nutzung bleiben beim Besitzer.
- **Nachrichtenprotokoll: Absenderschlüssel und hybrider
  Schlüsselaustausch.** Es gibt genau ein Format. Ein Gerät hat je
  Unterhaltung einen **Absenderschlüssel**, übergibt ihn jedem
  Empfängergerät einmal und verschlüsselt danach jede Nachricht nur einmal.
  Eine Nachricht mit 120 Zeichen ist damit 658 Zeichen groß, gleich wie
  viele Geräte mitlesen.
  - *Übergabe:* Der Absenderschlüssel wird für jedes Gerät einzeln verpackt.
    Der Schlüssel dafür entsteht aus zwei Geheimnissen zusammen: ECDH P-256
    und ML-KEM-768 (FIPS 203, nach heutigem Stand sicher gegen
    Quantencomputer), abgeleitet mit HKDF-SHA256 über beide Geheimnisse und
    alles, was dabei ausgetauscht wurde. Wer mitlesen will, muss beide
    Verfahren brechen. Der verpackte Anteil nennt, wofür er gilt
    (Unterhaltung, Konto und Gerät des Absenders, Schlüssel-ID,
    Empfängergerät); für etwas anderes öffnet er sich nicht. Derselbe
    Baustein (`HybridKem`) verpackt auch die Konto-Identität für ein neues
    Gerät und die Voice-Schlüssel; jede Schlüsselübergabe ist damit hybrid.
  - *KEM-Schlüssel der Geräte:* Jedes Gerät erzeugt einen
    ML-KEM-768-Schlüssel. Das Zertifikat der Konto-Identität deckt ihn mit
    ab; er ändert keine Sicherheitsnummer. Der Server nimmt ein Gerät nur
    mit gültigem KEM-Schlüssel an (`device_kem_key_invalid`) und nie einen
    anderen für dasselbe Gerät (`device_key_mismatch`). Nennt der Server für
    ein Gerät einen anderen KEM-Schlüssel, passt das Zertifikat nicht, und
    das Gerät bekommt nichts.
  - *Nachrichten:* Aus dem Absenderschlüssel entsteht über eine HMAC-Kette
    für jede Nachricht ein eigener Schlüssel (AES-256-GCM). Jede Nachricht
    trägt die ECDSA-Signatur des sendenden Geräts: Wer den
    Absenderschlüssel kennt (jeder Empfänger), kann lesen, aber nicht im
    Namen des Absenders schreiben.
  - *Neue Mitglieder:* Wer einem privaten Raum beitritt, bekommt die
    Absenderschlüssel, unter denen davor geschrieben wurde, nicht; was vor
    seinem Beitritt geschrieben wurde, bleibt für ihn verschlüsselt. Der
    Server liefert ihm deshalb Verlauf, neuere Seiten und die neueste
    Nachricht der Raumliste nur ab seinem Beitritt (`JoinedAt` seiner
    Mitgliedschaft) und nennt den Zeitpunkt in der Raumliste
    (`MemberSince`); die App schreibt oben in den Raum „Verlauf ab deinem
    Beitritt am …“. Ein Server, der sich nicht daran hält, kann einem neuen
    Mitglied nur Umschläge zeigen, die es nicht öffnen kann.
  - *Neuer Schlüssel:* sobald sich ändert, wer mitliest (ein Mitglied oder
    Gerät kommt, geht oder wird entfernt), nach 500 Nachrichten und nach 7
    Tagen. Wer entfernt wurde, bekommt den nächsten Schlüssel nicht. Es kann
    bis zu 30 Sekunden dauern, bis ein sendendes Gerät die Änderung bemerkt.
    Ein Neustart der App ändert nichts: Der eigene Absenderschlüssel liegt im
    Schlüsselspeicher, und zwar als Kettenschlüssel an einer Position 32
    Nachrichten voraus, die noch keine Nachricht benutzt hat. Nach einem
    Neustart geht es dort weiter; keine Position wird zweimal benutzt, und
    aus dem Gespeicherten lässt sich keine frühere Nachricht ableiten. Lässt
    sich die nächste Position nicht speichern, wechselt das Gerät auf einen
    neuen Schlüssel, statt eine gespeicherte Position womöglich doppelt zu
    vergeben.
  - *Auf dem Server:* Die verpackten Anteile liegen in `sender_key_shares`,
    damit ein Gerät sie auch später holen kann (nach einem Neustart, beim
    Lesen des Verlaufs). Der Server gibt einen Anteil nur dem Konto, dessen
    Gerät er gilt, und nur solange dieses Konto an der Unterhaltung
    teilnimmt. Er nimmt Anteile nur von Teilnehmern für Geräte von
    Teilnehmern an, je Konto und Unterhaltung höchstens 60 neue Schlüssel
    pro Stunde. Anteile verschwinden mit der Unterhaltung, mit dem Konto
    oder sobald keine gespeicherte Nachricht und keine Reaktion ihren
    Schlüssel mehr nennt und kein Gerät mehr darunter schreibt (siehe
    **Selbstlöschende Nachrichten**). Ein
    vertauschter oder erfundener Anteil kann Nachrichten unlesbar machen,
    aber nichts lesbar: Er öffnet sich nicht, oder die Nachrichten des
    echten Absenders passen nicht zu ihm.
  - *Tresor:* Jeder Absenderschlüssel, den ein Gerät erzeugt oder öffnet,
    geht zusätzlich in den Tresor seines Kontos (siehe **Tresor und
    Wiederherstellungsschlüssel**), außer den flüchtigen Schlüsseln
    selbstlöschender Gespräche. Ein Gerät, das später dazukam und keinen
    Anteil hat, holt ihn dort.
  - *Kosten (gemessen, 4 Kerne x64):* verschlüsseln 0,35 ms, entschlüsseln
    0,5 ms je Nachricht; den Schlüssel verpacken 1,2 ms je Empfängergerät,
    einmal je Schlüssel; ein Anteil ist 1,8 KB groß.
  - *Grenzen:* Der Verlauf soll lesbar bleiben, deshalb liegen die Anteile
    auf dem Server und öffnen sich mit den dauerhaften Geräteschlüsseln:
    Wer ein Gerät (oder den Wiederherstellungsschlüssel samt Passwort)
    erbeutet, liest den Verlauf des Kontos, und jeder Empfänger hält den
    Anfang jeder Kette. Das Protokoll
    bringt also **keine Forward Secrecy**. Die Konto-Identität signiert
    hybrid (ECDSA P-256 und ML-DSA-65), die Signatur jeder Nachricht durch
    das sendende Gerät bleibt ECDSA P-256 (ML-DSA kostete 3,3 KB je
    Nachricht): Ein Quantencomputer könnte damit künftig Nachrichten eines
    Geräts fälschen, aber weder Aufgezeichnetes lesen noch ein Gerät
    unterschieben. ML-KEM und ML-DSA kommen aus BouncyCastle (reines C#),
    weil .NET sie nicht auf allen Plattformen mitbringt.
- Grenzen: keine Forward Secrecy gegen kompromittierte Geräteschlüssel, keine
  serverseitige Suche/Moderation verschlüsselter Inhalte. Geräte können in den
  Einstellungen unter „Geräte und Anmeldungen“ entfernt werden (das meldet
  sie zugleich ab); öffentliche Schlüssel widerrufener Geräte
  bleiben ausschließlich für die Signaturprüfung historischer Nachrichten
  abrufbar. Historische Nachrichten bleiben für jedes bestätigte Gerät des
  Kontos lesbar (Tresor).
- **Die eigene Hälfte der Sicherheitsnummer bildet das Gerät aus dem, was
  es selbst hält:** der Identität im lokalen Schlüsselspeicher, sonst der
  akzeptierten im Geräte-Gedächtnis, nicht aus der Antwort des Servers über
  das eigene Konto. Ein Server, der die Identität eines Kontos austauscht
  und diesem Konto die ausgetauschte auch selbst nennt, erzeugt so auf
  beiden Seiten verschiedene Nummern statt derselben.
- **Tresor und Wiederherstellungsschlüssel:** Jedes bestätigte Gerät eines
  Kontos hält dessen Schlüsselbund: die Identität, alle Versionen des
  Tresorschlüssels (32 Zufallsbytes) und den Wiederherstellungsschlüssel
  (`AccountVaultCrypto`, `E2eeService.Vault.cs`).
  - *Tresor:* Jeder Absenderschlüssel, den ein Gerät erzeugt oder öffnet,
    liegt zusätzlich mit AES-256-GCM unter dem aktuellen Tresorschlüssel auf
    dem Server (`vault_entries`); Konto, Unterhaltung, Absender, Schlüssel,
    Art und Version sind gebunden. Fehlt einem Gerät der Anteil zu einer
    Nachricht (es kam später), holt es den Schlüssel dort. Der Server sieht
    nur, zu welcher Unterhaltung und welchem Absendergerät ein Eintrag
    gehört, und löscht Einträge mit ihrer Unterhaltung und, wie die
    Anteile, sobald nichts Gespeichertes ihren Schlüssel mehr nennt. Die
    flüchtigen Schlüssel selbstlöschender Gespräche kommen nicht hinein
    (siehe **Selbstlöschende Nachrichten**).
  - *Tresorschlüssel:* Das erste Gerät erzeugt Version 1. Der Schlüsselbund
    geht beim Gerätabgleich mit, und das bestätigende Gerät legt dem neuen
    den aktuellen Tresorschlüssel zusätzlich als Box ab (hybrid, von der
    Konto-Identität signiert): So weiß der Server, welche Geräte ihn haben.
    Wird eines davon entfernt, erzeugt ein Gerät mit dem Schlüsselbund die
    nächste Version und legt sie jedem verbliebenen bestätigten Gerät als
    signierte Box ab (`PUT /api/e2ee/vault/keys`; der Server nimmt nur die
    nächste Version an, nur für aktive Geräte und nur mit gültiger
    Signatur der Identität). Ein Gerät nimmt einen Tresorschlüssel nur mit
    dieser Signatur an, sodass der Server keinen eigenen unterschieben kann.
    Mit jeder neuen Version kommt im selben Schritt der Eintrag zum
    Wiederherstellungsschlüssel unter ihr samt neuem Umschlag (nächster
    Punkt); ohne ihn nimmt der Server keine neue Version an. Ein entferntes
    Gerät liest, was es schon hatte, aber nichts, was danach in den Tresor
    kommt.
  - *Wiederherstellungsschlüssel:* 160 Zufallsbits, angezeigt als 32
    Zeichen Base32 in acht Vierergruppen (die Ziffern 0, 1 und 8 werden beim
    Eingeben als O, I und B gelesen). Der Server hält den Schlüsselbund
    unter einem daraus abgeleiteten Schlüssel (HKDF-SHA256, AES-256-GCM,
    an das Konto gebunden; `GET /api/e2ee/vault/recovery`, Abruf mit
    Anmelde-Limit). Weil der Schlüssel zufällig und lang ist, braucht es
    keine langsame Ableitung: Es gibt nichts zu raten. Ein neues Gerät ohne
    altes gibt ihn ein, übernimmt den Schlüsselbund und zertifiziert sich
    selbst; einen Umschlag mit einer anderen als der aktuellen Identität
    nimmt es nicht an. Das erste Gerät zeigt den Schlüssel zum Kopieren und
    Speichern und fragt, ob er aufbewahrt ist; in den Einstellungen lässt
    er sich mit dem Passwort anzeigen und neu erzeugen (der alte öffnet
    danach nichts mehr). Wer den Schlüssel und das Passwort hat, übernimmt
    das Konto samt Verlauf: Er gehört getrennt von den Geräten verwahrt.
  - *Der Wiederherstellungsschlüssel folgt dem Konto:* Welcher Schlüssel
    gilt, seit wann, warum und ob der Besitzer ihn aufbewahrt hat, liegt als
    Tresor-Eintrag `recovery` unter dem aktuellen Tresorschlüssel
    (`E2eeService.RecoverySync.cs`, `RecoveryDocument`). Der Server
    speichert den Umschlag nur zusammen mit diesem Eintrag, in einem
    Schritt (`PUT /api/e2ee/vault/records/recovery` mit `RecoveryEnvelope`,
    oder mit einer neuen Version des Tresorschlüssels): Der Umschlag öffnet
    sich immer mit dem Schlüssel, den die Geräte des Kontos kennen, und
    einen eigenen Umschlag ohne Eintrag gibt es nicht. Jedes Gerät liest den
    Eintrag wie die Verifizierungen (beim Start, nach dem Wiederverbinden,
    auf `VaultRecordChanged`); es gewinnt der neuere Schlüssel, und
    „aufbewahrt“ gehört zum Schlüssel: Hat der Besitzer ihn auf einem Gerät
    bestätigt, fragt keines mehr. Ein neuer Schlüssel, den niemand als
    aufbewahrt bestätigt hat, wird auf jedem Gerät einmal angezeigt, mit
    dem Grund.
  - *Neuer Wiederherstellungsschlüssel beim Entfernen:* Ein entferntes
    Gerät, das den Schlüsselbund hielt, kannte den Wiederherstellungsschlüssel.
    Das Gerät, das deshalb den nächsten Tresorschlüssel erzeugt, erzeugt
    auch einen neuen Wiederherstellungsschlüssel, und beides landet in
    einem Schritt auf dem Server: Der Umschlag mit dem neuen Tresorschlüssel
    ist nie unter dem alten Wiederherstellungsschlüssel versiegelt. Der
    alte öffnet danach nichts mehr; die App zeigt den neuen mit dem Hinweis,
    dass ein Gerät entfernt wurde.
- **Verifizierungen im Tresor:** Welche Kontakte der Besitzer verifiziert
  hat, gilt auf jedem bestätigten Gerät des Kontos
  (`E2eeService.TrustSync.cs`, `VerificationDocument`).
  - *Was gespeichert wird:* ein einziger Eintrag je Konto im Tresor
    (`vault_records`, Art `trust`), ein JSON-Dokument mit Formatnummer: je
    Kontakt (Konto-ID) der Fingerprint der verglichenen Konto-Identität und
    die Zeit des Vergleichs, oder, wenn die Bestätigung zurückgenommen
    wurde, `null` mit der Zeit der Rücknahme. Hat der Besitzer danach eine
    Änderung der Identität nur bestätigt, ohne neu zu vergleichen, steht
    auch die bestätigte Identität darin (`accepted`), mit der Zeit der
    Bestätigung. Die Rücknahme bleibt stehen, damit sie die anderen Geräte
    erreicht. Das Dokument liegt mit
    AES-256-GCM unter dem aktuellen Tresorschlüssel (zufällige 12-Byte-Nonce);
    gebunden sind ein fester Zweck (`inferno-vault-record-v1`), das Konto,
    die Art, die Revision und die Version des Tresorschlüssels
    (`AccountVaultCrypto.SealRecord`). Der Server kann ihn deshalb weder
    einem anderen Konto oder einer anderen Art unterschieben noch eine alte
    Revision als neue ausgeben.
  - *Was der Server sieht:* dass es den Eintrag gibt, wie groß er ist, wann
    er sich ändert, seine Revision und die Version des Tresorschlüssels;
    nicht, wen er nennt und wie viele.
  - *Schreiben:* `GET`/`PUT /api/e2ee/vault/records/trust`. Der Server nimmt
    eine neue Revision nur von einem aktiven, bestätigten Gerät des Kontos
    an (`device_not_certified`), nur unter dem aktuellen Tresorschlüssel
    (`vault_key_outdated`) und nur, wenn die gespeicherte Revision noch die
    ist, die das Gerät gelesen hat (`ExpectedRevision`, sonst
    `vault_record_outdated`); höchstens 256 KiB. Danach meldet er den
    übrigen Geräten des Kontos die neue Revision (`VaultRecordChanged`).
    Ein anderes Konto erreicht nur seinen eigenen Eintrag.
  - *Abgleich:* Jedes Gerät, das die Schlüssel des Kontos hält, liest den
    Eintrag beim Start, nach jedem Wiederverbinden, sobald ein anderes
    Gerät geschrieben hat, und sobald es die Schlüssel bekommen hat
    (Geräteabgleich, Wiederherstellungsschlüssel); es schreibt eine
    Sekunde nach einem eigenen Vergleich oder einer Rücknahme (beim
    Beenden sofort). Je Kontakt gewinnt der neuere Eintrag; bei gleicher
    Zeit die Rücknahme, sonst der ordinal größere Fingerprint, sodass jedes
    Gerät gleich entscheidet. Ein neuer Eintrag eines Geräts liegt immer
    nach dem, den er ersetzt, auch wenn die Uhren der Geräte abweichen.
    Hat das Gerät mehr als der Eintrag, schreibt es die Vereinigung als
    nächste Revision; hat ein anderes Gerät inzwischen geschrieben, liest
    es neu, vereinigt und versucht es noch einmal (bis zu viermal). Zwei
    Geräte, die gleichzeitig verschiedene Kontakte ändern, behalten so
    beide Änderungen. Ein Gerät ohne die Schlüssel behält seine
    Verifizierungen und gibt sie ab, sobald es die Schlüssel hält.
  - *Was ein Gerät nicht übernimmt:* eine Revision, die älter ist als die
    zuletzt gelesene oder geschriebene; einen Eintrag unter einem älteren
    als dem neuesten Tresorschlüssel, den es hält (ein entferntes Gerät
    hält ihn noch); einen, der sich nicht als Eintrag dieses Kontos, dieser
    Art und dieser Revision öffnet. Solche Einträge ersetzt es durch seinen
    eigenen Stand, wenn es einen hat. Einen Eintrag unter einem neueren
    Tresorschlüssel, den es nicht hat, lässt es stehen.
  - *Vergleich auf einem anderen Gerät:* Nennt ein übernommener neuerer
    Eintrag eine Identität, nach der der Besitzer geht (die verglichene,
    oder die nach einer Änderung ohne neuen Vergleich bestätigte), und hat
    dieses Gerät für den Kontakt eine andere akzeptiert, übernimmt es genau
    diese: Eine wartende Änderung auf genau diese Identität ist damit
    bestätigt (nur für diesen Kontakt, nicht für andere wartende), und
    Geräte unter einer anderen Identität sind eine Änderung, die der
    Besitzer bestätigen muss. Eine nur bestätigte Änderung bleibt auf jedem
    Gerät „Geändert“, bis der Besitzer neu vergleicht oder die Bestätigung
    zurücknimmt.
  - *Erster Kontakt auf einem neuen Gerät:* Liegt für einen Kontakt eine
    Verifizierung vor und nennt der Server eine andere Identität als die,
    nach der der Besitzer geht (auch die verglichene, wenn er danach eine
    andere bestätigt hat), übernimmt
    das Gerät sie nicht auf Vertrauen beim ersten Kontakt, sondern
    behandelt sie als Änderung: Nichts wird für sie verschlüsselt, bis der
    Besitzer entscheidet. Ein Server kann einem neuen Gerät des Besitzers
    so keine andere Identität unterschieben.
  - Nach dem Ersetzen der Konto-Identität bleibt der Eintrag wie die
    übrigen Tresoreinträge auf dem Server; mit den Tresorschlüsseln der
    neuen Identität lässt er sich nicht öffnen, und ein Gerät mit der
    neuen Identität ersetzt ihn durch seinen eigenen Stand, sobald es
    einen hat. Wird ein Gerät entfernt, legen die übrigen Geräte den
    Eintrag beim nächsten Abgleich unter dem neuen Tresorschlüssel ab
    (das Gerät, das ihn erzeugt, gleich danach); was dann geschrieben wird,
    liest das entfernte Gerät nicht.
  - *Grenzen:* Der Server kann den Eintrag zurückhalten oder einem Gerät
    einen Wechsel des Tresorschlüssels verschweigen; das Gerät sieht dann
    Verifizierungen der anderen Geräte später oder gar nicht. Was für
    nicht verifizierte Kontakte akzeptiert ist (Vertrauen beim ersten
    Kontakt), bleibt je Gerät. Mehr als 800 Kontakte hält der Eintrag
    nicht; darüber fallen zuerst die ältesten Rücknahmen weg.
- Ein Konto kann höchstens 200 Geräteschlüssel registriert haben, widerrufene
  eingeschlossen. Ist die Grenze erreicht, entfernt die nächste
  Registrierung widerrufene Schlüssel, die keine gespeicherte verschlüsselte
  Nachricht des Kontos als Absendergerät nennt (`senderDeviceId` im
  Envelope); Schlüssel, mit denen noch Nachrichten geprüft werden, bleiben.
  Sind alle noch nötig, wird die Registrierung abgelehnt
  (`device_limit_reached`).
- Ein Widerruf ist endgültig: Der Server lehnt eine erneute Registrierung der
  widerrufenen Geräte-ID ab (`device_revoked`), und die Schlüssel einer
  Geräte-ID sind unveränderlich (`device_key_mismatch`). Ein Client, dessen
  Geräte-ID abgelehnt wird, registriert sich als **neues** Gerät (sichtbar in
  der Geräteliste und in geänderten Sicherheitsnummern) und behält den alten
  privaten Schlüssel nur zum Entschlüsseln seines Verlaufs. Ein Gerät zu
  entfernen beendet zugleich jede Sitzung darauf (siehe **Konten und
  Sessions**).
- Ein unlesbarer lokaler Schlüsselspeicher (z. B. DPAPI-Fehler,
  Plattformwechsel, eine halb synchronisierte oder gesperrte Datei) wird
  weder überschrieben noch verschoben, und es entsteht kein neues Gerät:
  Der Client meldet „Der Schlüsselspeicher dieses Geräts lässt sich nicht
  lesen“, verschlüsselte Nachrichten bleiben gesperrt, und „Erneut
  versuchen“ liest die Datei wieder. Nur auf ausdrücklichen Wunsch
  („Neuen Schlüsselspeicher anlegen“, mit Rückfrage) beginnt das Gerät neu;
  die bisherige Datei bleibt als `device-keys.json.unreadable-<Zeit>`
  daneben liegen, und scheitert diese Kopie, wird nichts ersetzt. Lässt
  sich der Speicher nicht schreiben, wird ein neu erzeugter Schlüssel nicht
  beim Server registriert (er wäre beim Beenden verloren); der Client
  meldet auch das.
- Lassen sich die Einstellungen (`settings.json`) nicht lesen, startet der
  Client mit den Vorgaben, bewahrt die Datei als
  `settings.json.unreadable-<Zeit>` auf und sagt das beim Start. Darin
  liegen auch die gemerkten Serverschlüssel: Der Server muss danach neu
  bestätigt werden.
- Geräte heißen „<Rechner oder Modell> · <System>“ (Windows, Linux, macOS,
  Android, iOS); auf Telefonen steht das Modell statt des nichtssagenden
  Hostnamens. Der Name ist nur für die eigenen Geräte sichtbar.
- Der Server kann Schlüssel austauschen oder die Zustellung verweigern. Ohne
  Vergleich der Sicherheitsnummer schützt E2EE gegen einen passiven Server,
  nicht gegen einen aktiven MITM.

## Selbstlöschende Nachrichten

- **Ein Timer pro Gespräch:** Ein Flüstern oder ein privater Raum hat einen
  Timer: aus, 5 Minuten, 1 Stunde, 1 Tag, 1 Woche oder 4 Wochen
  (`InfernoDisappearing.Choices`). Im Flüstern stellt ihn jeder der beiden
  ein, im privaten Raum nur der Besitzer (ein anderes Mitglied bekommt
  `403 forbidden`). Öffentliche Räume haben keinen (`timer_private_only`):
  Dort liest jedes Mitglied des Servers mit, auch später.
- **Vom Mitglied signiert:** Ein Timer ist eine Aussage des Mitglieds, das
  ihn stellt, signiert mit seiner Konto-Identität (ECDSA P-256 und
  ML-DSA-65, `DisappearingTimerCrypto`) über Art des Gesprächs, Gespräch,
  Mitglied, Wert und Zeitpunkt (in Millisekunden). Eine Signatur gilt für
  kein anderes Gespräch, kein anderes Mitglied und keinen anderen Wert. Der
  Server (`PUT /api/whispers/{id}/timer`, `PUT /api/channels/{id}/timer`)
  nimmt nur einen der angebotenen Werte im eigenen Namen an
  (`timer_invalid`), prüft die Signatur gegen die Identität des Kontos
  (`timer_signature_invalid`, auch für ein Konto ohne Identität) und
  ersetzt den gespeicherten Timer nur durch einen später gestellten
  (`409 timer_outdated`, auch bei zwei gleichzeitigen Änderungen), der
  höchstens 5 Minuten vor seiner Uhr liegt (`409 timer_clock_ahead`: Die
  Uhr des Geräts geht vor). Er speichert ihn samt Signatur
  (`TimerSeconds`, `TimerSetBy`, `TimerSetAt`, `TimerSignature` in
  `channels` und `direct_conversations`), liefert ihn mit der Raum- und der
  Flüsterliste aus und meldet jede Änderung allen Geräten aller Mitglieder
  (`DisappearingTimerChanged`). Erfinden oder verändern kann er keinen.
- **Jede Änderung bleibt im Verlauf:** In derselben Transaktion, in der er
  den Timer speichert, legt der Server die Änderung in
  `disappearing_timer_changes` ab: Gespräch (Flüstern oder privater Raum),
  Wert, wer, wann, Signatur. Mehr nicht; der Inhalt einer Nachricht kommt
  nicht vor. Abgelehnte Änderungen bleiben nicht. Die Teilnehmer eines
  Flüsterns und die Mitglieder eines privaten Raums lesen die neuesten 200
  Änderungen, älteste zuerst, mit dem heutigen Anzeigenamen dessen, der sie
  gestellt hat (`GET /api/whispers/{id}/timer/changes`, `GET
  /api/channels/{id}/timer/changes`); wer die Nachrichten nicht lesen darf,
  bekommt `404 whisper_not_found`, `403 forbidden` oder `404
  channel_not_found`. Die Änderungen gehen mit ihrem Gespräch (die Datenbank
  löscht sie mit dem privaten Raum oder dem Flüstern) und, wenn eine
  Aufbewahrung eingestellt ist, sobald sie so alt sind wie die Nachrichten,
  die sie entfernt: die eines Raums nach `ChatDays`, die eines Flüsterns
  nach `WhisperDays`. Mit dem Timer verschwinden sie nicht. Die App zeigt
  jede Änderung als Zeile zwischen den Nachrichten („Anna hat
  selbstlöschende Nachrichten auf 1 Tag gestellt.“) und prüft ihre Signatur
  wie die des geltenden Timers; eine Zeile ohne gültige Signatur bleibt
  sichtbar, mit Warnzeichen und dem Hinweis, dass sie keine gültige Signatur
  des Genannten trägt.
- **Die Ablaufzeit setzt der Server:** Jede Nachricht, die gesendet wird,
  während ein Timer läuft, bekommt beim Speichern `ExpiresAt` =
  Sendezeit des Servers plus Timer, gleich auf welchem Weg (Hub,
  HTTP-Schnellantwort) und gleich, was der Absender angibt; Verlauf und
  Zustellung tragen sie mit. Was eine App über die Lebensdauer sagt
  (`ExpiresInSeconds`), steht signiert im Umschlag, den der Server nicht
  liest. Ein späterer Timer ändert die Ablaufzeit bereits gesendeter
  Nachrichten nicht, eine Bearbeitung auch nicht.
- **Was der Server löscht:** Alle 30 Sekunden und beim Start löscht er die
  Nachrichten, deren Zeit um ist, mit ihren Anhängen (Zeile und
  verschlüsselte Datei) und Reaktionen; die Flüsterliste zeigt danach die
  neueste verbliebene Nachricht (`DisappearingMessageSweeper`). Schon vor
  dem Löschen liefert er eine abgelaufene Nachricht nicht mehr aus: nicht
  im Verlauf, nicht als Vorschau, nicht als Anhang, nicht in den
  Ungelesen-Zählern; Reaktionen und Bearbeitungen darauf lehnt er ab
  (`message_not_found`). Antworten auf eine gelöschte Nachricht bleiben
  und verweisen ins Leere. Die Apps löschen abgelaufene Nachrichten
  ebenso; eigens gemeldet wird das Löschen nicht.
- **Was mit den Schlüsseln geschieht:** Zu jeder verschlüsselten Nachricht
  und Reaktion merkt sich der Server, welchen Absenderschlüssel ihr
  Umschlag nennt (eine Bearbeitung unter einem neuen Schlüssel zieht mit).
  Die Anteile (`sender_key_shares`) und Tresoreinträge (`vault_entries`)
  eines Schlüssels, den keine gespeicherte Nachricht und keine Reaktion
  mehr nennt, löscht er, sobald kein Gerät mehr darunter schreiben kann:
  8 Tage nach dem Hinterlegen, bei einem flüchtigen Schlüssel einen Tag
  und eine Stunde. Geprüft wird alle 10 Minuten und beim Start. Das gilt
  in jedem Gespräch, auch ohne Timer: Mit Nachrichten, die gelöscht,
  bearbeitet oder von der Aufbewahrungsfrist entfernt werden, gehen auch
  ihre Schlüssel.
- **Flüchtige Absenderschlüssel:** Den Absenderschlüssel eines Gesprächs
  mit Timer meldet der Absender beim Hinterlegen als flüchtig
  (`Ephemeral`; alle Teile eines Schlüssels müssen darin übereinstimmen,
  sonst `sender_key_invalid`), und jeder Anteil wie jede Nachricht darunter
  ist an diese Art gebunden (`E2eeV2Crypto.EphemeralKind`): Als
  gewöhnlicher Schlüssel öffnet er sich nicht, so kann niemand einen
  Empfänger dazu bringen, ihn zu behalten. Ein flüchtiger Schlüssel kommt
  nie in den Tresor; einen Tresoreintrag dafür verwirft auch der Server.
  Ein Gerät schreibt höchstens einen Tag lang unter einem flüchtigen
  Schlüssel, bei kürzerem Timer höchstens so lange wie der Timer
  (`InfernoDisappearing.KeyLifetime`).
- **Grenzen:**
  - Der Server kennt den Timer jedes Gesprächs, jede Änderung, wer sie wann
    gemacht hat, und die Ablaufzeit jeder Nachricht: Metadaten wie Absender
    und Sendezeit.
  - Ein bösartiger Server kann eine Änderung des Timers verschweigen (auch
    als Zeile im Verlauf) oder einen älteren, gültig signierten wieder
    ausliefern: Die Signatur belegt, wer ihn wann gestellt hat, nicht, dass
    er der neueste ist oder dass der Verlauf vollständig ist. Die
    Lebensdauer, die der Absender meint, trägt jede Nachricht ohnehin
    signiert im Umschlag (`ExpiresInSeconds`).
  - Ersetzt ein Mitglied seine Konto-Identität, tragen seine früheren
    Änderungen die Signatur der alten; die App zeigt sie dann mit
    Warnzeichen.
  - Gelöscht wird in der Datenbank (mit `secure_delete`) und auf dem
    Datenträger. In älteren Snapshots und Backups, im Write-Ahead-Log bis
    zum nächsten Checkpoint und in Blöcken, die Dateisystem oder SSD nicht
    sofort freigeben, kann noch etwas stehen (siehe **Bekannte Grenzen**).
  - Ein Server, der Kopien behält (Umschläge und Anteile), kann sie nur
    mit Empfangsschlüsseln öffnen lassen, die ein Gerät noch hat. Die
    wechseln wöchentlich, und alte private Teile löscht das Gerät, sobald
    nichts mehr für sie aussteht (siehe **Rotierende Empfangsschlüssel**):
    Wer ein Gerät stiehlt, nachdem eine Nachricht abgelaufen und ihr
    Schlüssel gelöscht ist, öffnet auch eine Kopie davon nicht mehr.
  - Wer eine Nachricht gelesen hat, kann sie abschreiben, abfotografieren
    oder mit einer veränderten App aufbewahren: Der Timer räumt Server und
    Geräte auf, er schützt nicht vor den Empfängern.

## Rotierende Empfangsschlüssel

Jedes Gerät hat Empfangsschlüssel (ECDH P-256 und ML-KEM-768), für die
andere Geräte Absenderschlüssel versiegeln, dazu Tresor- und Voice-Schlüssel
und die Konto-Identität bei der Gerätebestätigung. Sie wechseln:

- **Wöchentlich neu:** Ein bestätigtes Gerät (es hält Konto-Identität und
  Tresorschlüssel) erzeugt alle sieben Tage ein neues Paar, beglaubigt es
  zusammen mit seinem unveränderten Signaturschlüssel mit der
  Konto-Identität und meldet es dem Server
  (`PUT /api/e2ee/devices/{id}/receive-keys`). Der Server nimmt es nur mit
  gültiger Beglaubigung der Konto-Identität an
  (`device_certificate_invalid`). Das neue Paar wird vor dem Senden im
  Schlüsselspeicher notiert; geht die Antwort verloren, sendet das Gerät es
  beim nächsten Lauf noch einmal.
- **Alte Schlüssel nur so lange wie nötig:** Das Gerät behält ersetzte
  Schlüssel zum Öffnen. Mindestens drei Tage lang, denn Absender merken sich
  Geräteschlüssel bis zu 30 Sekunden, und danach nur, solange ein
  flüchtiger Anteil (selbstlöschendes Gespräch) für sie auf dem Server
  liegt. Höchstens 90 Tage, egal was noch aussteht.
- **Gewöhnliche Anteile in den Tresor:** Das Gerät geht regelmäßig alle
  Anteile durch, die der Server für es hält
  (`GET /api/e2ee/devices/{id}/shares`). Absenderschlüssel gewöhnlicher
  Gespräche legt es in den Konto-Tresor (die meisten liegen dort schon) und
  lässt danach die Anteile löschen (`POST …/shares/release`). Gelöscht wird
  nur, was der Tresor bestätigt hat. Anteile flüchtiger Schlüssel bleiben,
  bis ihre Nachrichten abgelaufen sind; der Server entfernt sie dann selbst.

Was das bringt: Auf dem Server liegt für ein Gerät kaum mehr als die Anteile
lebender selbstlöschender Nachrichten, und die privaten Schlüssel dazu nur,
solange diese leben. Wer später ein Gerät stiehlt oder an Kopien des Servers
kommt, öffnet abgelaufene Nachrichten nicht mehr. Gewöhnlicher Verlauf
bleibt über den Tresor lesbar; das ist gewollt (ein neues Gerät liest ihn).

Grenzen: Ein Gerät, das nie läuft, rotiert nicht. Ein Gerät, das länger als
90 Tage nicht lief, verliert ältere Schlüssel, bevor es ausstehende Anteile
abholen konnte; was davon gewöhnlich war, liest es aus dem Tresor.

## Bildschirmfreigabe

- Die Freigabe gehört zum Gespräch: Teilen und Zusehen kann nur, wer im
  Voice des Raums ist. Der Server prüft das bei Start, Upload und Abruf
  (sonst `screen_share_needs_voice`, 403); wer außerhalb des Gesprächs ist,
  sieht nur, dass jemand teilt, und bekommt nicht einmal das Chiffrat.
- Jedes Bild ist **Ende-zu-Ende-verschlüsselt** (`ScreenFrameCrypto`):
  AES-256-GCM unter einem Schlüssel, der per HKDF-SHA-256 aus dem
  Epochenschlüssel des Gesprächs abgeleitet ist, gebunden an Raum und
  Epoche und mit eigener Kennung vom Ton getrennt. Raum, Epoche, Absender
  und eine Folgenummer sind Associated Data. Der Server prüft nur die Form
  (Version, Länge) und hält das neueste Bild im Arbeitsspeicher, ohne
  Persistenz und ohne Aufzeichnung.
- Die Folgenummer wächst mit der Zeit, auch über einen Neubeitritt hinweg.
  Ein Zuschauer nimmt von jedem Teilenden nur ein Bild, das neuer ist als
  das zuletzt gezeigte: Ein Server kann kein früheres Bild der Freigabe als
  aktuelles ausgeben.
- Wer den Schlüssel des Gesprächs nicht hat, sendet kein Bild; ein Bild,
  das kein Schlüssel des Gesprächs öffnet, zeigt der Zuschauer nicht. Nach
  einem Rosterwechsel geht das nächste Bild schon unter der neuen Epoche
  hinaus; ein ehemaliger Teilnehmer sieht dann nichts mehr.
- In einem privaten Raum hat den Schlüssel des Gesprächs nur, wen seine
  signierte Mitgliederliste zum Mitglied macht (siehe **Voice in privaten
  Räumen**). Wen der Server sonst ins Voice lässt, bekommt vom Server das
  Chiffrat, aber ihm öffnet sich kein Bild, und der Betrachter sagt ihm
  warum („Du bist nicht mit dem Raumcode beigetreten …“). Ein Bild in seinem
  Namen zeigt kein Mitglied.
- Verlässt der Teilende das Voice, endet die Freigabe.
- Der Client startet FFmpeg als Unterprozess. Es werden nur Bilder, keine
  Tastatur-/Maussteuerung übertragen.
- 5–15 fps; ein Bild ist auf 2 MiB begrenzt, auch bei chunked Uploads
  während des Einlesens geprüft. Unter X11 ist Fenster- oder Vollbildaufnahme
  möglich.
- Metadaten bleiben sichtbar: wer wann teilt, wie oft ein neues Bild kommt
  und wie groß es ist.

## Voice-Verschlüsselung

### Relay-Schicht

- Pro Voice-Session wird ein zufälliger 256-Bit-Key über TLS an den Client
  ausgeliefert.
- Die Relay-Schicht verschlüsselt nicht: Den Ton schützt die
  Ende-zu-Ende-Verschlüsselung, ein zweites Mal hätte nichts verborgen. Sie
  beweist die Herkunft jedes Datagramms mit HMAC-SHA-256, auf 8 Byte gekürzt,
  über Kopf und Nutzlast. Eine Fälschung gelingt mit Wahrscheinlichkeit
  2^-64 je Versuch, und jeder Versuch muss das Relay in Echtzeit erreichen.
- Die MAC-Schlüssel sind je Richtung verschieden (HKDF aus dem
  Sitzungsschlüssel): Ein mitgeschnittenes Relay-Paket besteht als
  Client-Paket die Prüfung nicht und umgekehrt.
- Sequenznummern (48 Bit) und ein 64-Paket-Replay-Fenster auf dem Server
  (Uplink); im Client ein Fenster für Pongs, Audio prüft er nach dem
  Entschlüsseln je Epoche und Sprecher.
- Der Server gibt jeden Ende-zu-Ende-Frame unverändert weiter, mit der
  Nummer und Sequenz des Sprechers und einem MAC unter dem Schlüssel des
  Empfängers.
- **Pfadvalidierung:** Jedes Paket ist mit dem Sitzungsschlüssel
  authentifiziert, seine Absenderadresse aber nicht. Das Relay sendet Audio
  deshalb nur an eine Adresse, die bewiesen hat, dass sie seine Pakete
  empfängt: Auf ein Paket von einer unbekannten Adresse antwortet es mit
  einem Pong, der eine zufällige 64-Bit-Challenge trägt, und übernimmt die
  Adresse erst, wenn ein Keep-Alive von dort sie zurückschickt. Die
  Challenge ist nie größer als das auslösende Paket. Ohne das könnte ein
  Mitglied, das Absenderadressen fälschen kann, mit einem einzigen kleinen
  Paket bis zu 90 Sekunden lang das Audio eines ganzen Raums auf eine fremde
  Adresse lenken. Einen anderen Weg, Zieladresse zu werden, gibt es nicht:
  Ein Client, der keine Challenges beantwortet, erhält keine Antwort und
  kein Audio.
- Die Relay-Schicht ist Transportschutz, ihre Schlüssel hält der Server.
  Den Ton schützt darin immer die Ende-zu-Ende-Verschlüsselung (nächster
  Abschnitt); von ihr leitet der Server nur Chiffrat weiter.

### Ende-zu-Ende-Verschlüsselung

- **Immer an, kein Schalter:** Jedes Gespräch ist
  Ende-zu-Ende-verschlüsselt. Ein Frame geht nur mit dem Schlüssel des
  Gesprächs verschlüsselt hinaus, und abgespielt wird nur, was sich mit ihm
  öffnen lässt. Einen Weg für unverschlüsselten Ton gibt es nicht; der
  Server hat den Ton nie.
- **Beitritt nur mit bestätigtem Schlüssel:** Ein Gerät tritt nur bei, wenn
  sein Schlüsselspeicher lesbar ist und die Konto-Identität es zertifiziert
  hat. Sonst sagt die App: „Gespräche sind immer Ende-zu-Ende-verschlüsselt.
  Dafür braucht dieses Gerät einen bestätigten Schlüssel: Bestätige es auf
  einem anderen deiner Geräte oder mit deinem Wiederherstellungsschlüssel.“
  Ein Gerät ohne bestätigten Schlüssel säße nur in der Stille; als
  Key-Leader ließe es sogar alle anderen ohne Schlüssel.
- Der Key-Leader ist deterministisch der Teilnehmer mit der kleinsten
  User-ID unter denen, für die der Server mindestens ein Gerät nennt (in
  einem privaten Raum: unter seinen Mitgliedern, siehe unten). Er
  erzeugt pro Roster-Epoche einen zufälligen 256-Bit-Gruppenkey und
  verteilt ihn einzeln an jedes aktive Gerät, das die Konto-Identität
  seines Mitglieds zertifiziert hat. Ein Mitglied ohne Gerät bekommt keinen
  Schlüssel; die anderen sprechen weiter, und alle sehen, wem er fehlt
  (siehe unten).
- Das Key-Wrapping ist hybrid wie bei Nachrichten (`HybridKem`: ein
  flüchtiges P-256-ECDH-Paar und ML-KEM-768, HKDF-SHA-256 über beide
  Geheimnisse, AES-256-GCM). Die Hülle ist mit dem P-256-ECDSA-Geräteschlüssel
  des Leaders signiert und bindet Kanal, Epoche, Erstellzeit, Roster-Hash,
  Sender- und Empfängergerät an den Schlüssel. Der Server sieht nur die
  opake Hülle.
- Der Roster-Hash umfasst alle aktiven Voice-Teilnehmer und deren Geräte (in
  einem privaten Raum nur die Mitglieder unter ihnen). Ändert
  sich der Roster, rotiert der Leader die Epoche; ein entferntes Mitglied erhält
  keine zukünftigen Gruppenkeys. Ein fehlender Key wird über einen
  SignalR-Key-Request erneut angefordert.
- **Nur sichtbare Teilnehmer:** Den Schlüssel teilt ein Client nur mit
  Mitgliedern, die seine Oberfläche im Voice-Raum zeigt. Nennt der Server
  einen Teilnehmer, den sie nicht zeigt, steht zuerst grau „{Name} ist laut
  Server im Raum, wird hier aber noch nicht angezeigt…“ und nach acht
  Sekunden rot „Angehalten: {Name} ist laut Server im Raum, wird hier aber
  nicht angezeigt. Bis das übereinstimmt, hört niemand etwas.“ Bis die
  Listen übereinstimmen, verteilt und nimmt der Client keinen Schlüssel. Ein
  mithörendes Konto ist damit immer sichtbar.
- **Voice in privaten Räumen:** Den Schlüssel des Gesprächs (und damit Ton
  und Bildschirmfreigabe) bekommt nur, wen die signierte Mitgliederliste des
  Raums zum Mitglied macht, geprüft wie für seinen Text (Besitzer wie zuerst
  gesehen, Signatur, nie eine ältere Liste als zuvor) und unter den
  Mitgliedern, die der Server führt. Der Leader ist das Mitglied mit der
  kleinsten User-ID, der Roster-Hash umfasst nur Mitglieder, und ein
  Schlüssel wird nur von einem Mitglied angenommen: Hüllen anderer öffnet
  der Client gar nicht, auch nicht als Antwort auf seine eigene Anfrage, und
  Ton oder Bilder in ihrem Namen spielt er nicht ab. Öffentliche Räume
  bleiben, wie sie sind: Dort hört jeder mit, den der Server ins Voice lässt
  und die Oberfläche zeigt.
  - Geprüft wird beim Beitritt (vor dem ersten Schlüssel), sobald der Roster
    jemanden in einer Voice-Sitzung bringt, die die letzte Prüfung nicht
    gesehen hat und den sie nicht zum Mitglied machte (er kann gerade mit
    dem Code beigetreten sein), nach dem Bestätigen geänderter Geräte, wenn
    der Leader seinen Schlüssel an andere Mitglieder bindet als dieses Gerät
    kennt, und alle 30 Sekunden (`RoomMembersRefreshInterval`): Wen der
    Besitzer während des Gesprächs entfernt, bekommt danach keinen neuen
    Schlüssel, auch wenn der Server ihn im Voice lässt. Zwischen zwei
    Prüfungen liegen mindestens fünf Sekunden
    (`RoomMembersCheckSpacing`); was in dieser Zeit fällig wird, folgt
    danach. Ein Roster, der ständig neue Teilnehmer oder Sitzungen bringt,
    lässt so nicht jeden Teilnehmer den Server bestürmen; wer nie Mitglied
    ist, löst auch keine neue Epoche aus.
  - Ist die Liste nicht prüfbar oder ungültig, gibt und nimmt der Client
    keinen Schlüssel, und die Voice-Karte sagt in Rot, warum, mit dem Grund,
    den auch das Senden im Raum nennt, etwa „Angehalten: Die
    Mitgliederliste dieses Raums ist nicht vom Besitzer signiert. Bis das
    geklärt ist, hörst du nichts, und niemand hört dich.“ Kommt eine
    spätere Prüfung nicht durch (kein Netz, keine Antwort binnen zehn
    Sekunden), gilt die zuletzt geprüfte Liste weiter, und es wird nach
    fünf Sekunden erneut gefragt.
  - Wen die Liste nicht zum Mitglied macht, markiert die
    Voice-Teilnehmerliste mit „NICHT AUFGENOMMEN“ (mobil „Nicht
    aufgenommen: bekommt den Schlüssel des Gesprächs nicht, …“), und die
    Voice-Karte nennt ihn: „Der Schlüssel des Gesprächs geht nicht an
    {Name}: nicht mit dem Raumcode beigetreten und nicht vom Besitzer
    aufgenommen.“ Ihm selbst sagt seine App: „Du bist nicht mit dem Raumcode
    beigetreten, und der Besitzer hat dich nicht aufgenommen: Niemand gibt
    dir den Schlüssel des Gesprächs, …“; sie fragt dann auch nicht nach
    einem Schlüssel.
  - Der Server kann weiterhin Mitglieder aus seiner Liste nehmen (sie
    bekommen dann nichts), die Liste zurückhalten (dann bekommt niemand den
    Schlüssel) oder Pakete verwerfen; zum Mitglied machen, dem die Apps den
    Schlüssel geben, kann er niemanden.
- Audio-Frames werden mit AES-256-GCM verschlüsselt, unter einem Schlüssel
  je Sender und Epoche (HKDF aus dem Epochenschlüssel); die Nonce ist die
  Sequenz des Senders, die in einer Epoche nie zweimal vorkommt, und
  Kanal, Epoche, Sender-ID und Sequenz sind AAD. Der Frame trägt nur eine
  2-Byte-Kennung der Epoche. Der Relay-Server kann den Opus-Inhalt nicht
  lesen.
- **Status in der Voice-Karte:** grün „Ende-zu-Ende-verschlüsselt“, sobald
  das Gerät den Schlüssel hat; grau, solange es startet oder wartet
  („Verschlüsselung startet…“, „Warte auf den Schlüssel von {Name}…“); rot
  bei einem Problem. Warten wird nach acht Sekunden
  (`VoiceE2eeManager.KeyWaitGrace`) zum Problem: „Kein Schlüssel von
  {Name}: Du hörst nichts, und niemand hört dich. Verlasse Voice und tritt
  neu bei.“ Was Warten nicht behebt (die Verteilung des Schlüssels ist
  gescheitert, die Schlüssel sind nicht nachweisbar frisch, …), steht
  sofort in Rot.
- **Alle sehen, wem der Schlüssel fehlt:** Jeder Client meldet dem Server
  mit `UpdateVoiceState(selfMuted, selfDeafened, keyMissing)`, ob er den
  Schlüssel des Gesprächs hat. Eine Lücke meldet er, sobald sie zwei
  Sekunden dauert (ein Routinewechsel des Schlüssels flackert so nicht),
  einen zurückgekehrten Schlüssel sofort. Beim Beitritt setzt der Server
  `keyMissing` auf `true`, bis der Client den Schlüssel meldet; die Präsenz
  trägt den Wert als `VoiceKeyMissing`. Solange er gesetzt ist, zeigt die
  Mitgliederliste neben dem Mitglied ein rotes Schlüsselsymbol. Nach acht
  Sekunden sehen alle anderen im Gespräch in Rot „{Name} hat keinen
  Schlüssel: hört nichts und ist nicht zu hören. Abhilfe: {Name} verlässt
  Voice und tritt neu bei.“ (bei mehreren „… haben keinen Schlüssel …“).
  Niemand wird unbemerkt stumm. Der Server könnte diese Angabe fälschen;
  das ändert nur den Hinweis, nie, wer entschlüsseln kann.
- Grenzen: kein per-Frame-Ratchet, kein Schlüssel-Backup; wer den Gruppenkey
  einer Epoche besitzt, kann deren Frames lesen (wegen des regelmäßigen
  Neuschlüssels höchstens rund zwei Minuten).
  Metadaten (Teilnehmer, Zeit, Paketgröße, Sprechaktivität) bleiben sichtbar.
  Ein bösartiger Voice-Teilnehmer kann durch Blockieren/Verzögern stören; ein
  bösartiger Server kann Pakete verwerfen oder verzögern. Bei sehr schnellen
  Join/Leave-Wechseln kann die Leader-Wahl kurzzeitig auseinanderlaufen; der
  Client fordert Keys erneut an.
- Der Server kann Key-Hüllen verweigern oder Teilnehmer ausschließen; er kann
  aber ohne Gruppenkey keine neuen Audio-Frames erzeugen. Bereits gesehene
  Frames verwirft der Empfänger über ein Replay-Fenster pro Epoche und Sender
  (64 Frames, geprüft erst nach erfolgreicher Authentifizierung). Sender
  nummerieren Frames zeitbasiert, also auch über Rejoins hinweg monoton, und
  die Fenster bleiben über einen Rejoin erhalten.
- Key-Hüllen tragen eine signierte Erstellzeit. Pro Leader-Gerät lehnt der
  Client Hüllen ab, die älter sind als die neueste bereits angenommene, auch
  nach einem Reconnect und – weil der Stand in `voice-epochs.json` gespeichert
  wird – auch nach einem Neustart der App. Ein Relay kann so keine abgelöste
  Epoche wieder einspielen. Ein Gerät, das einen Leader zum ersten Mal sieht
  (neue Installation, verdrängter Eintrag), nimmt nur eine Hülle an, die
  signiert die Nonce einer eigenen, höchstens zwei Minuten alten
  Schlüsselanfrage trägt: Eine früher aufgezeichnete Hülle samt der
  Teilnehmerliste von damals kann der Server so nicht unterschieben.
  Eine Schlüsselanfrage ohne gültige Nonce beantwortet kein Leader. Kommen
  acht Hüllen in Folge, die keine eigene Anfrage beantworten, hört das neue
  Gerät auf zu fragen, auch in einer Runde von Wiederholungen, die schon
  läuft, und zeigt „Angehalten: Die Schlüssel von {Name} sind nicht
  nachweisbar frisch. Verlasse Voice und tritt neu bei.“ Ein neuer Beitritt
  beginnt von vorn. Geht die Uhr des Leaders zwischen zwei App-Starts
  deutlich zurück, nehmen laufende Clients seine neuen Epochen erst nach
  einem Neustart an.
- Schlüssel abgelöster Epochen nimmt ein Empfänger nur noch 15 Sekunden lang
  an (damit verzögerte Frames hörbar bleiben). Danach nützt ein alter
  Epochen-Schlüssel auch einem ehemaligen Teilnehmer nichts mehr. Danach
  wird er auch aus dem Speicher gelöscht (geprüft alle zehn Sekunden).
- **Regelmäßiger Neuschlüssel:** Der Leader ersetzt den Gruppenschlüssel
  alle zwei Minuten durch einen neuen Zufallsschlüssel, auch wenn niemand
  kommt oder geht, und verteilt ihn wie bei einem Rosterwechsel einzeln an
  die Geräte. Wer einen Schlüssel erbeutet (Speicherabbild, kurz
  entwendetes Gerät), hört damit höchstens diese Epoche: Frühere Schlüssel
  sind gelöscht (Vorwärtssicherheit auf Epochenlänge), spätere kommen nur
  über die Geräteschlüssel (Post-Compromise-Security, solange diese nicht
  ebenfalls kompromittiert sind). Bei diesem Routinewechsel senden alle noch
  zwei Sekunden unter dem alten Schlüssel weiter, damit jeder den neuen hat,
  bevor er benutzt wird; bei einem Rosterwechsel gilt der neue sofort.
  Einen per-Frame-Ratchet innerhalb einer
  Epoche gibt es bewusst nicht: Der Leader muss den Epochenschlüssel für
  Nachzügler behalten, er begrenzte also nichts, was die kurze Epoche nicht
  schon begrenzt. Im Test mit zwei Clients und PulseAudio blieb der Pegel
  über den Wechsel hinweg in jedem 100-ms-Fenster erhalten.
- Die Voice-Sicherheitsnummern sind ein Fingerprint pro Teilnehmer aus
  seiner Konto-Identität, derselbe, den ein Flüstern mit diesem Mitglied
  zeigt. Ein einmal geprüftes Mitglied ist damit auch im Voice geprüft, und
  eine Abweichung zeigt, wessen Identität nicht stimmt. Sie müssen außerhalb von Inferno verglichen
  werden.

## Data at rest

- Der Server legt Daten unter `Inferno:DataDirectory` ab; auf Unix werden
  Verzeichnisse `0700` und Schlüssel/Zertifikate `0600` gesetzt. Unter Windows
  erhält das Datenverzeichnis eine geschützte ACL ohne Vererbung, die nur dem
  Dienstkonto, `SYSTEM` und den Administratoren Zugriff gibt (sonst erbte es
  die ACL des Elternordners, z. B. „Authentifizierte Benutzer: Ändern“ unter
  `C:\`).
- Schlüssel, Zertifikate und Schlüsselring-Dateien werden atomar geschrieben
  (temporäre Datei mit Modus `0600` ab dem ersten Byte, `fsync`, Umbenennen):
  Ein Absturz hinterlässt nie einen abgeschnittenen Schlüssel. Ist eine
  vorhandene Geheimnisdatei beschädigt, startet der Server nicht, statt sie
  stillschweigend zu ersetzen und damit z. B. alle Recovery-Codes zu entwerten.
- JWT-Signaturschlüssel werden zufällig erzeugt und persistiert.
- Data-Protection-Keys (`keys/`, schützen die TOTP-Geheimnisse) werden mit
  einem eigenen Key-Ring-Zertifikat aus `secrets/` geschützt, nicht mit dem
  TLS-Zertifikat. Das TLS-Zertifikat kann deshalb getauscht werden, ohne dass
  2FA-Konten ausgesperrt werden. Ist ein TOTP-Geheimnis dennoch nicht mehr
  lesbar (Key-Ring verloren), bleiben Recovery-Codes für Anmeldung und
  Deaktivieren der 2FA gültig.
- SQLite speichert Passwort-Hashes, Refresh-Token-Hashes, Raum- und
  Flüsternachrichten, Kontakte, Anhang-Metadaten, öffentliche E2EE-Geräteschlüssel
  sowie Moderationsstatus. E2EE-Flüsternachrichten liegen dort als Ciphertext.
  Gruppenkeys und Epochen der Voice-Verschlüsselung werden nicht gespeichert,
  sondern nur im Client-Arbeitsspeicher gehalten.
  Die Datenbank selbst ist nicht verschlüsselt; Festplatten-/Volume-Verschlüsselung
  wird empfohlen.
- Anhänge liegen unter `<DataDirectory>/attachments` als
  AES-256-GCM-verschlüsselte Dateien mit Modus `0600`. Format `INFATT02`:
  8 Byte Kennung, 32 Byte zufälliges Salt, dann die Datei in Blöcken zu
  64 KiB, jeder mit eigenem Tag; die Nonce eines Blocks ist seine Nummer und
  ob er der letzte ist, die Kennung ist Associated Data. Ein veränderter,
  verschobener, fehlender oder angehängter Block und eine abgeschnittene Datei
  fallen beim Lesen auf. Jede Datei hat einen eigenen Schlüssel:
  HKDF-SHA256 aus dem Schlüssel des Rings und ihrem Salt (Info
  `inferno-attachment-at-rest`). Ein Upload geht beim Empfang blockweise durch
  diese Verschlüsselung in eine temporäre Datei; sein Klartext kommt nie auf
  die Platte. Der Schlüssel liegt in
  `<DataDirectory>/secrets/attachments.key` (Modus `0600`) und muss mit dem
  Datenverzeichnis gesichert werden. Ein Schlüsselverlust macht verschlüsselte
  Anhänge unlesbar, außer es gibt ein Schlüssel-Backup: automatisch mit
  `Inferno:Attachments:KeyBackupPassphrase` (verschlüsselte Kopie unter
  `attachments/key-backup/`, PBKDF2-HMAC-SHA256 mit 600.000 Iterationen und
  AES-256-GCM, Kopfdaten als Associated Data gebunden) oder manuell über
  `--export-attachment-keys`/`--import-attachment-keys`. Wer Kopie und
  Passphrase hat, kann alle Anhänge entschlüsseln; die Passphrase gehört
  deshalb nicht ins Datenverzeichnis. Der Schlüssel lässt sich im laufenden
  Betrieb rotieren, manuell oder automatisch über
  `Inferno:Attachments:KeyRotationDays`; der vorherige Schlüssel bleibt als
  `attachments.key.previous` erhalten. Die Rotation verschlüsselt jede Datei
  blockweise in eine temporäre Datei um, die die alte in einem Schritt
  ersetzt. Eine Datei, die kein Schlüssel des Rings öffnet (auch eine als
  Klartext untergeschobene), wird als `attachment_integrity` abgewiesen. Jeder
  Download prüft beim Senden den SHA-256 des Inhalts gegen den beim Upload
  gespeicherten Wert und hält den letzten Block zurück, bis der Hash stimmt:
  Bei einer vertauschten oder ersetzten Datei bricht der Server die
  Verbindung ab, bevor der Client die angekündigte Länge erhalten hat, und
  protokolliert es.
  Uploads werden **standardmäßig nicht auf Malware gescannt**;
  über `Inferno:Attachments:ClamAvHost` lässt sich ein optionaler clamd-Scan
  aktivieren (`RequireScan` erzwingt dabei fail-closed). clamd bekommt die
  temporäre Datei blockweise entschlüsselt, bevor sie abgelegt wird. Clientseitig
  E2EE-verschlüsselte Anhänge kann der Scanner nur als Ciphertext prüfen, nicht
  inhaltlich. Download erfolgt als Attachment mit `X-Content-Type-Options:
  nosniff`. Betreiber sollten Dateien nicht aus dem Datenverzeichnis direkt
  ausführen und bei Bedarf einen externen Virenscanner anbinden.
- Logs liegen unter `<DataDirectory>/logs` (standardmäßig 14 Tagesdateien,
  `Inferno:Logging:RetainedFileCountLimit`) und enthalten keine Passwörter,
  Access-Tokens, Refresh-Tokens oder Nachrichteninhalte. Solange der Server
  kein Konto hat, steht dort der Setup-Code; er gilt nur bis zum ersten
  Konto.
- Moderationsaktionen werden zusätzlich persistent in `moderation_logs`
  gespeichert (Actor, Ziel, Aktion, Grund, Ablauf) und sind nur für Admins
  abrufbar.
- Retention ist explizit konfigurierbar (`ChatDays`/`WhisperDays`, Default 0 =
  unbegrenzt) und gilt auch für die Änderungen des Timers selbstlöschender
  Nachrichten. Selbstlöschende Nachrichten löscht der Server unabhängig
  davon nach ihrem Timer (siehe **Selbstlöschende Nachrichten**).
  Abgelaufene Einladungen/Tokens werden nach Toleranzfenster entfernt,
  beendete Sitzungen und Sicherheitshinweise nach 30 Tagen.
  Gelöscht wird in Batches; ein fehlschlagender Schritt hält die übrigen
  nicht auf.
- Datenbank-Snapshots (`Inferno:Backup`) liegen mit Modus `0600` unter
  `backups/` und werden über die API nie ausgeliefert. Sie enthalten
  Passwort-Hashes und alle unverschlüsselten Nachrichten und gehören so
  geschützt wie die Datenbank selbst.
- Clients dekodieren Bilder anderer (Vorschau, Bildschirmfreigabe) nur nach
  Prüfung der Header-Maße: Bilder über 30.000 Pixel Kantenlänge oder (außer
  JPEG, das verkleinert dekodiert wird) über 40 Megapixel werden nicht
  angezeigt. Ein wenige Hundert Byte großes Bild könnte sonst Gigabytes
  belegen.
- iOS legt Einstellungen, Refresh-Token und E2EE-Schlüssel unter
  `Library/Application Support` ab, nicht im per Dateifreigabe sichtbaren
  `Documents`, und schließt sie wie Android (`dataExtractionRules`) von
  Backups und Geräteübertragungen aus.

### Daten auf dem Gerät

- Was ein Gerät geheim halten muss, liegt in drei Dateien: der
  Schlüsselspeicher (`device-keys.json`: Geräteschlüssel, Konto-Identität,
  Tresorschlüssel, Wiederherstellungsschlüssel, Absenderschlüssel), die
  Sitzung (`session.json`: Refresh-Token) und die Entwürfe (`drafts.json`).
  Jede ist mit AES-256-GCM versiegelt, unter einem zufälligen Schlüssel je
  Konfigurationsverzeichnis; der Zweck der Datei ist als Associated Data
  gebunden, eine Datei lässt sich also nicht als eine andere ausgeben.
- Den Schlüssel verwahrt der Schlüsselbund des Systems:

  | System | Ablage | Wer ihn bekommt |
  | --- | --- | --- |
  | Windows | DPAPI (Datei `store-….dpapi` neben den Daten) | Programme des angemeldeten Windows-Nutzers |
  | macOS | Anmelde-Keychain dieses Macs | Inferno; andere Programme nur nach Rückfrage |
  | Linux | Secret Service über libsecret (GNOME Keyring, KWallet, KeePassXC) | Programme des Nutzers bei entsperrtem Schlüsselbund |
  | Android | Android Keystore (Hardware, wo vorhanden) | nur Inferno |
  | iOS | Keychain, nach dem ersten Entsperren, nur auf diesem Gerät | nur Inferno |

  Eine Kopie der Dateien auf einem anderen Rechner, in einem Backup oder
  unter einem anderen Konto ist ohne diesen Schlüssel wertlos.
- Gibt der Schlüsselbund keinen Schlüssel (gesperrt, nicht gestartet),
  schreibt die App nichts unversiegelt: Der Schlüsselspeicher gilt dann als
  nicht lesbar (mit „Erneut versuchen“ in den Einstellungen), die Sitzung
  verlangt eine neue Anmeldung, die Entwürfe bleiben versiegelt liegen.
- Hat das System keinen Schlüsselbund (Linux ohne Secret Service), liegen
  die drei Dateien unversiegelt mit den Rechten `0600` auf der Platte. Die
  App sagt das einmal im Hauptfenster und dauerhaft unter **Einstellungen →
  Sicherheit**; gibt es später einen Schlüsselbund, versiegelt sie die
  Dateien beim nächsten Speichern.
- Der Schlüssel wird einmal je Programmlauf erfragt und dann im Speicher
  gehalten, neben den Schlüsseln, die er schützt.

## Härtungscheckliste für Betreiber

- [ ] `Inferno:PublicHost` vor dem ersten Start korrekt setzen.
- [ ] Firewall: nur TCP `5443` und UDP `5444` (plus ggf. Reverse Proxy) öffnen.
- [ ] Neuen Mitgliedern eine Einladung schicken (sie bringt den
      Serverschlüssel mit) oder den Fingerprint nennen, den die App beim
      ersten Verbinden zeigt.
- [ ] Für öffentliche Server ein echtes CA-Zertifikat per Reverse Proxy
      verwenden. Ersetzt man stattdessen das generierte Zertifikat, sendet der
      Server nur das erste Zertifikat aus der Datei, keine Zwischenzertifikate
      (siehe [DEPLOYMENT.md](DEPLOYMENT.md#zertifikate)).
- [ ] Datenverzeichnis und Backups mit Festplattenverschlüsselung schützen.
- [ ] `Inferno:Registration:Open=false` lassen und Einladungen gezielt verteilen.
- [ ] Neue Inferno-Versionen zeitnah einspielen. Die Pakete bringen ihre
      .NET-Runtime mit, ein `dotnet`-Update auf dem Host ändert an ihnen
      nichts; Docker-Images mit `docker compose build --pull` neu bauen.
- [ ] Bei Bedarf `INFERNO_ADMIN_*` nur einmalig zum Seeden nutzen, danach
      Umgebungsvariablen entfernen.

## Bekannte Grenzen

- E2EE gilt immer für Text und Anhänge im Flüstern und in privaten Räumen
  sowie für Voice und die Bildschirmfreigabe in allen Räumen. Öffentliche
  Räume (Text und Anhänge) sind nicht Ende-zu-Ende-verschlüsselt.
  Verschlüsselte Nachrichten kann der Server weder durchsuchen noch
  moderieren; durchsucht werden sie auf dem Gerät, bearbeitet nur von ihrem
  Autor. Im
  Voice bekommt nur ein Mitglied mit Gerät den Schlüssel, in einem privaten
  Raum nur eines, das seine signierte Liste zum Mitglied macht; wer keinen
  hat, hört nichts und ist nicht zu hören, und alle im Raum sehen das. Für
  Flüstern und Voice zeigt Inferno eine Sicherheitsnummer; sie muss über einen
  anderen Kanal verglichen werden, um einen aktiven Schlüssel-MITM zu
  erkennen. Ohne diesen Vergleich bleibt der Server ein möglicher aktiver
  MITM. **Für Räume gibt es keine Sicherheitsnummer:** Wer Mitglied eines
  privaten Raums ist, bestimmen die signierte Mitgliederliste des Besitzers
  und die Nachweise des Raumcodes; die Identität des Besitzers lernt ein
  Mitglied aber beim ersten Kontakt vom Server, solange es die
  Sicherheitsnummer mit ihm nicht verglichen hat. Der Server erfährt, wer
  wann beitritt, und kann Beitritte ablehnen oder Mitglieder aus seiner
  Liste nehmen; aufnehmen, sodass die Apps es anerkennen, kann er
  niemanden. Öffentliche Räume haben keine Liste, und ihr Text ist nicht
  verschlüsselt.
- **Das Geräte-Gedächtnis vertraut dem ersten Kontakt.** Eine Identität,
  die der Server schon beim ersten Kontakt unterschiebt, fällt nur beim
  Vergleich der Sicherheitsnummer auf; ob verglichen wurde, zeigt die App
  als „Verifiziert“. Die akzeptierten Identitäten liegen auf dem Gerät:
  Eine Neuinstallation beginnt wieder beim ersten Kontakt. Die
  Verifizierungen gelten für das Konto; ein neues Gerät übernimmt sie aus
  dem Tresor, sobald es bestätigt ist, und nimmt für einen verifizierten
  Kontakt keine andere Identität auf Vertrauen an. Sowohl das Bestätigen
  einer Änderung als auch „Nummern stimmen überein“ sind ein Klick, kein
  erzwungener Vergleich.
- **Ein entferntes Gerät hält die Konto-Identität von vorher.** Jedes
  bestätigte Gerät hält die Konto-Identität, die Tresorschlüssel und den
  Wiederherstellungsschlüssel. Das Entfernen erneuert den Tresorschlüssel
  und den Wiederherstellungsschlüssel; die Konto-Identität bleibt. Mit ihr
  und einem Server, der mitspielt, könnte das entfernte Gerät Geräte für
  das Konto zertifizieren, denen Kontakte dann Kopien schicken. Wer das
  für möglich hält, erneuert die Konto-Identität (Kontakte sehen eine
  Änderung, die übrigen eigenen Geräte werden neu bestätigt). Den
  Verlauf bis zum Entfernen kann das Gerät ohnehin lesen.
- Passkeys erfordern einen Browser und eine korrekt konfigurierte RP-ID/Origin;
  der Ceremony-Store ist in-memory und nicht multi-node-fähig. Es gibt keinen
  usernameless Flow und kein Passwort-Reset-Self-Service; TOTP bleibt Fallback.
  Der Browser-Code bindet die Sitzung an die App, in die ihn ein Mensch
  eintippt: Wer sich den Code vom Opfer diktieren lässt, kommt trotzdem an
  die Sitzung (wie bei jedem übertragenen Einmalcode).
- Das Login-Limit pro Konto zählt Fehlversuche im Speicher (ein Neustart setzt
  sie zurück); die bekannten Netze überstehen ihn. Ein Angreifer kann das
  Konto aus Netzen, aus denen sich der Besitzer in den letzten 30 Tagen nicht
  angemeldet hat (etwa unterwegs), 15 Minuten lang für Passwort-Logins
  sperren; Passkeys und bestehende Sitzungen funktionieren weiter. Das ist
  der Preis dafür, dass Passwortraten auf ein Konto über viele Adressen
  begrenzt ist.
- Single-Node: SQLite und In-Memory-Präsenz skalieren derzeit nicht horizontal;
  Multi-Node ist vorerst zurückgestellt. Ein Datenverzeichnis-Lock verhindert
  versehentliche Parallelstarts. Details: [ADR-001](ADR-001-multi-node-deferred.md).
- Globales PTT ist plattformabhängig (Windows/X11; Wayland je nach Umgebung)
  und nutzt einen globalen Keyboard-Hook. Anti-Cheat- oder OS-Restriktionen
  können ihn blockieren; VAD bleibt als Fallback verfügbar.
- Neue Mitglieder treten privaten Räumen per Raumcode oder direkter
  Kontakt-Einladung durch den Owner bei; der Owner kann Mitglieder entfernen,
  den Code rotieren und den Raum löschen. Mit dem Code ist man ohne
  Rückfrage Mitglied; wer ihn weitergibt, lässt andere herein, bis der
  Owner einen neuen Code erzeugt.
- Geräte-IDs sind global eindeutig; eine bereits einem anderen Konto
  zugeordnete ID wird abgelehnt. Anhänge werden beim Cleanup erst nach einer
  Karenzzeit als verwaist gelöscht, damit laufende Uploads nicht betroffen sind. Der Server prüft die Owner-Rolle und
  maximal 64 Mitglieder pro Raum.
- Bildschirmfreigabe ist eine 5–15-fps-Beta; unter X11 kann ein Fenster oder der
  gesamte Bildschirm geteilt werden. Sie erfordert FFmpeg und ist derzeit
  nicht Wayland-/Multi-Node-fähig.
- Datei-Anhänge liegen auf dem Server at-rest verschlüsselt; Ende-zu-Ende
  verschlüsselt (clientseitig) sind sie im Flüstern und in privaten Räumen,
  nicht in öffentlichen Räumen. Ein optionaler ClamAV-Scan kann Uploads
  prüfen, ist aber nicht gebündelt und kann E2EE-Ciphertext nicht inhaltlich
  scannen; die Zugriffskontrolle ersetzt keinen Virenscanner.
- E2EE-Anhänge werden unter dem neutralen Namen `attachment.bin` (Typ
  `application/octet-stream`) hochgeladen; der echte Dateiname und damit die
  Art der Datei stehen nur im verschlüsselten Payload. Der Server sieht nur
  Größe und Zeitpunkt.
- Reaktionen in Flüstern und privaten Räumen sind Umschläge wie Nachrichten
  (`E2eeReactionPayload`): je Mitglied und Nachricht einer, vom reagierenden
  Gerät signiert, an die Nonce der Nachricht gebunden und mit der Zeit des
  Geräts, damit eine ältere Reaktion keine neuere ersetzt. Der Server
  speichert, wer auf welche Nachricht reagiert hat und wann, aber nicht das
  Emoji; er zählt nichts, die Apps zählen. Einen Klartext-Emoji nimmt er dort
  nicht an (`encryption_required`). Antwortbezüge und Lesestände sind
  Metadaten und nicht Ende-zu-Ende-verschlüsselt.
- Lokale Entwürfe, Favoriten und Lesemarker liegen im geschützten
  Einstellungsfile (Modus `0600`), sind aber nicht zusätzlich verschlüsselt.
  Sie können bei kompromittiertem Benutzerkonto oder entsperrtem Gerät lesbar
  sein; Entwürfe werden beim Senden bzw. Verlassen der Unterhaltung aktualisiert.
- Das Moderations-Audit liegt in SQLite und ist nicht kryptografisch
  unveränderlich; ein Admin mit Datenbankzugriff könnte es theoretisch ändern.
- Löschen, selbstlöschende Nachrichten und Message-Retention überschreiben
  die Inhalte in der Datenbankdatei (`secure_delete`). Außerhalb davon können
  sie noch stehen: in älteren Snapshots und Backups, im Write-Ahead-Log bis
  zu dessen nächstem Checkpoint und in Blöcken, die Dateisystem oder SSD
  nicht sofort freigeben.
- Beim Senden merkt sich der Client 30 Sekunden lang, welche Geräte und
  Mitglieder der Server genannt hat. Ein Gerät, das jemand anderes in dieser
  Zeit entfernt, oder ein Mitglied, das ein anderer in dieser Zeit entfernt,
  bekommt so lange noch eine Kopie; eigene Änderungen gelten sofort. Im
  Voice eines privaten Raums prüft der Client die Mitgliederliste alle 30
  Sekunden neu: Wen der Besitzer während des Gesprächs entfernt, bekommt
  bis dahin noch neue Schlüssel des Gesprächs, falls der Server ihn im
  Voice lässt.
- Kontakte sind einseitige Bookmarks; es gibt keine Freundschaftsanfragen.
- Pending/Retry schützt vor stillem Verlust im Client, ersetzt aber kein
  serverseitiges Message-Queueing für Multi-Node.
- Beim ersten Verbinden ohne Einladung ist die Rückfrage mit Fingerprint
  die Prüfung: Wer „Vertrauen“ wählt, ohne den Fingerprint mit dem Betreiber
  abzugleichen, vertraut auch einem gezielten MITM. Mit einer Einladung
  kommt der Schlüssel vom Betreiber; sie ist so vertrauenswürdig wie der
  Weg, auf dem sie ankommt.
- Systembenachrichtigungen können Absender und Nachrichtenvorschau an den
  Desktop-Benachrichtigungsdienst des Betriebssystems weitergeben; dieser kann
  sie zwischenspeichern. Die Funktion ist abschaltbar und zeigt bei
  verschlüsselten Nachrichten nur einen generischen E2EE-Hinweis.

Sicherheitslücken bitte vertraulich melden, nicht als öffentliches Issue;
wie, steht in [SECURITY.md](../SECURITY.md) im Hauptverzeichnis.
