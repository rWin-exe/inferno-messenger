# Changelog

Alle nennenswerten Änderungen an Inferno, die neueste Version zuerst. Was
nach dem letzten Release dazukommt, steht unter „Unveröffentlicht“; was eine
Version beim Update verlangt, steht jeweils unter „Hinweise zum Update“.

Inferno ist eine Vorabversion: Releases tragen Versionsnummern `0.x`.

## 0.1.0 – Erste öffentliche Vorabversion

Inferno ist ein selbst gehosteter Messenger für Voice und Chat, für
Freundeskreise, Gaming-Crews und Clans.

### Hinweise zum Update

- Dies ist die erste veröffentlichte Version, ein Update gibt es noch nicht.
- Bis 1.0 kann eine neue Version einen Neuanfang für Datenbank und
  App-Dateien verlangen. Ob das so ist, steht dann hier.

### Enthalten

**Chat**

- Räume und Flüstern (1:1) mit Verlauf, Live-Zustellung, Tippanzeige,
  Antworten, Reaktionen, Bearbeiten und Löschen
- Private Räume mit Raumcode, direkter Einladung und einer Mitgliederliste,
  die der Besitzer signiert
- Anhänge bis 25 MB (konfigurierbar), Bilder direkt im Verlauf, Suche und
  Entwürfe pro Unterhaltung; Lesestände gleichen die Geräte eines Kontos ab
- Selbstlöschende Nachrichten mit einem Timer pro Flüstern oder privatem Raum

**Voice und Bildschirm**

- Opus mit 48 kHz über ein UDP-Relay auf dem eigenen Server, Lautstärke pro
  Sprecher, automatische Wiederverbindung und Live-Diagnose
- Voice-Aktivierung oder Push-to-Talk, global unter Windows, Linux (X11) und
  Android
- Bildschirm teilen mit 5, 10 oder 15 Bildern pro Sekunde

**Verschlüsselung und Konten**

- Ende-zu-Ende-verschlüsselt, ohne Schalter: Flüstern und private Räume samt
  Anhängen und Reaktionen, Voice und Bildschirm teilen in jedem Raum
- Hybrider Schlüsselaustausch mit ECDH P-256 und ML-KEM-768, Konto-Identität
  mit ECDSA P-256 und ML-DSA-65
- Konto-Tresor mit Wiederherstellungsschlüssel, Bestätigen neuer Geräte und
  Sicherheitsnummern zum Vergleichen
- Passwörter mit Argon2id, Zwei-Faktor-Anmeldung (TOTP) und Passkeys

**Server**

- Ein Prozess mit SQLite, als Konsolenprogramm, systemd-Dienst oder
  Docker-Container; Zertifikat und Schlüssel entstehen beim ersten Start
- Einladungen als Link oder QR-Code, Rollen und Moderation mit Protokoll
- Backups der Datenbank im laufenden Betrieb und ein Serverzustand, der
  Administratoren fehlgeschlagene Aufgaben zeigt

**Apps**

- Desktop für Linux, Windows und macOS, dazu Apps für Android und iOS
- Oberfläche auf Deutsch und Englisch, helles und dunkles Design

### Bekannte Grenzen

- Der Text öffentlicher Räume ist nicht Ende-zu-Ende-verschlüsselt; der
  Server und jedes Mitglied lesen dort mit.
- Die Desktop-Builds für Windows und macOS sind nicht code-signiert, die
  iOS-App ist unsigniert.
- Tests auf echter Hardware stehen für iOS, macOS und Windows noch aus.
- Bildschirm teilen braucht auf dem Desktop FFmpeg und geht nicht unter
  Wayland und macOS.
