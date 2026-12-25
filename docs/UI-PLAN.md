# Plan: Oberfläche und Texte

Stand: 14.12.2026. Dieser Plan legt fest, in welcher Reihenfolge die
Oberfläche von Inferno auf Desktop, Android und iOS überarbeitet wird und
woran ein Paket als fertig gilt. Der Plan für Protokoll und Verschlüsselung
steht in [ROADMAP.md](ROADMAP.md), offene Einzelpunkte in
[OPEN-ITEMS.md](OPEN-ITEMS.md). Das Designsystem und der Sprachleitfaden,
die hier entstehen, stehen in [DESIGN.md](DESIGN.md).

## Ausgangslage

Eine Bestandsaufnahme am 14.12.2026 (Desktop unter Linux, mobile Ansicht in
Handygröße) ergab:

- **Dialoge verschwimmen mit dem Chat.** Einstellungen, Bestätigungen,
  Wiederherstellungsschlüssel und Raumverwaltung öffnen als eigene Fenster
  mit derselben Hintergrundfarbe wie das Hauptfenster. Ob und wie man den
  Rand sieht, hängt vom Betriebssystem ab, oft gar nicht.
- **Die Handy-App beginnt mit einem Formular.** Der erste Bildschirm zeigt
  Serveradresse, Benutzername, Passwort, einen Hinweis für den Emulator und
  drei Knöpfe zugleich. Nach dem Vertrauen in den Server springt das
  Formular; die Eingabetaste meldet nicht an.
- **Die Handy-App wirkt wie ein verkleinerter Desktop.** Start mitten im
  letzten Raum, Räume in einer schwebenden Karte, Aktionen als kleine
  Textliste, Plus- und Menüknöpfe an jeder Nachricht.
- **Kein einheitliches Maß.** 26 verschiedene Schriftgrößen (von 8 bis 54,
  viele unter 11), 13 Eckenradien, 61 Innenabstände. Die Einstellung
  „Schriftgröße“ wirkt deshalb nur auf einen Teil der Texte.
- **Kleine Brüche überall.** Englisches „Off“ an Schaltern, Rohwerte wie
  „0,018“ als Schwelle, Nachrichten desselben Absenders werden nicht
  gruppiert, Abzeichen in Großbuchstaben, wo ein Symbol reichen würde.
- **Texte ohne gemeinsamen Ton.** Mal Szene („Dein Lagerfeuer fürs Squad“,
  „Bereit fürs Squad?“), mal Technik („Refresh-Token“, „Server key code“),
  mal beides im selben Satz.

## Entscheidungen vom 14.12.2026

- **Avalonia 12.2.1** auf allen Plattformen.
- **Dialoge im Hauptfenster.** Auf dem Desktop öffnen Einstellungen,
  Bestätigungen, Raumverwaltung, Suche, Bildvorschau, Administration und
  Wiederherstellungsschlüssel als Karte mit deutlichem Rahmen und Schatten im
  Hauptfenster; der Inhalt dahinter wird abgedunkelt und, wo die Grafik es
  kann, weichgezeichnet. Esc schließt. Eigene Fenster bleiben nur die
  Bildschirmfreigabe (für einen zweiten Monitor) und die Schnellantwort.
- **Ton: Gaming-Crew, locker.** Wörter aus der Szene bleiben („Voice“,
  „Squad“, „Lobby“, „AFK“), aber einheitlich und ohne Technikjargon. Ein Wort
  für eine Sache, überall gleich.
- **Handy: Chatliste und Tableiste.** Die App startet mit allen Räumen und
  Flüstern, unten „Chats · Mitteilungen · Ich“. Ein Gespräch öffnet als
  eigene Seite mit Zurück-Geste; Antworten, Reagieren, Bearbeiten und Löschen
  per langem Druck.

## Leitlinien

1. **Ein Designsystem.** Farben in Ebenen (Hintergrund, Fläche, Karte,
   Überlagerung), eine Schriftskala, ein Raster für Abstände, wenige Radien,
   feste Zeiten für Bewegung. Views benutzen Klassen und Ressourcen, keine
   eigenen Zahlen. Die Einstellung „Schriftgröße“ skaliert jeden Text.
2. **Eine Hauptaktion je Bildschirm.** Sie ist der auffälligste Knopf;
   alles andere tritt zurück. Was über etwas anderem liegt (Dialog, Menü,
   Blatt), hebt sich klar ab.
3. **Ruhige Bewegung.** Übergänge zwischen 120 und 250 ms erklären, was
   passiert (Dialog öffnet, Seite wechselt, Zeile wird gewählt), und
   blockieren nie die Eingabe.
4. **Mobil heißt mobil.** Trefferflächen mindestens 44 Punkte, Text
   mindestens 12 Punkte, nichts hinter der Tastatur, sichere Ränder,
   Gesten statt Knopfreihen.
5. **Sprache.** Du, kurz, locker, eindeutig. Jede Fehlermeldung sagt, was
   jetzt zu tun ist. Technische Details nur, wo jemand sie aktiv sucht.
6. **Barrierefrei.** Text mit mindestens 4,5:1 Kontrast, große Schrift und
   Bedienelemente mit 3:1, alles mit der Tastatur erreichbar, jedes
   Bedienelement mit Namen für Screenreader.
7. **Ein Paket ist fertig, bevor das nächste beginnt:** Build ohne Warnungen
   (Desktop, Mobil-Prüfbuild, Android), alle Tests grün und neue Tests für
   neues Verhalten, Übersetzungen vollständig, auf dem Desktop (dunkel und
   hell) und in der mobilen Vorschau angesehen, dann auf `main`.

## Pakete in der Reihenfolge der Arbeit

**U1. Avalonia 12.2.1** — erledigt. Alle Pakete auf 12.2.1; Build ohne
Warnungen, alle Tests und der Android-Build grün.

**U2. Designsystem** — erledigt. Farb-Token je Thema (dunkel, hell) in Ebenen mit
Rahmen und Schatten, semantische Farben (Erfolg, Warnung, Gefahr, Info),
Schriftskala mit mindestens 11 Punkten auf dem Desktop und 12 auf dem
Handy, Abstände im 4er-Raster, vier Radien, Übergangszeiten. Grundstile für
Knöpfe, Eingaben, Auswahllisten, Schalter (ohne englisches „On/Off“),
Schieberegler, Bildlaufleisten, Menüs, Tooltips, Abzeichen, Hinweisleisten
und Karten, mit Übergängen. Prüfung, ob das neue Fluent-2-Thema von
Avalonia als Grundlage besser trägt als Fluent. Ein Test prüft die
Kontraste aller Text- und Flächenpaare beider Themen. Abnahme:
`DESIGN.md` beschreibt das System; die Einstellung „Schriftgröße“ wirkt auf
alle Texte.

**U3. Dialoge im Fenster (Desktop)** — erledigt. Eine Dialogebene im Hauptfenster
und im Anmeldefenster: abgedunkelter, weichgezeichneter Hintergrund, Karte
mit Rahmen und Schatten, Öffnen und Schließen mit kurzer Animation, Fokus
bleibt im Dialog, Esc und Schließen-Knopf, Dialoge können übereinander
liegen. Umgestellt werden Bestätigung, Wiederherstellungsschlüssel,
privater Raum, Raumverwaltung, Bildschirmfreigabe einrichten, Suche (als
Schnellsuche oben), Bildvorschau (als Leuchtkasten), Einstellungen und
Administration (als große Ebene mit Navigation links statt Reitern oben).
Abnahme: Kein Dialog öffnet mehr als eigenes Fenster außer
Bildschirmfreigabe und Schnellantwort; alle Abläufe in der echten App
durchgeklickt.

**U4. Desktop: Hauptfenster** — erledigt. Seitenleiste (Räume, Flüstern, ungelesen,
wer im Voice ist), Nachrichten desselben Absenders gruppiert, Aktionen
erst beim Überfahren, Trenner „Neu“, Knopf „Nach unten“, leere Räume mit
Begrüßung, Eingabezeile, Mitgliederliste mit Status, Voice-Bereich,
Hinweisleisten in einem Stil, Verschlüsselungsstatus als ruhiges Symbol
statt Abzeichen. Tastenkürzel für Schnellsuche, Einstellungen und
Raumwechsel.

**U5. Desktop: Anmeldung und Einrichtung** — erledigt. Einladung zuerst, das
Formular springt nicht, Eingabetaste schickt ab, der Server wird beim
Einfügen einer Adresse oder Einladung selbst geprüft, Technisches hinter
„Details“. Umgesetzt als zwei Schritte (`LoginStep`): erst der Server, dann
das Konto mit einer Karte des Servers; die Version steht im Tooltip der
Karte.

**U6. Handy: Willkommen und Anmeldung** — erledigt. Ein Willkommensbildschirm mit
Logo, Slogan und zwei Wegen („Einladung scannen oder einfügen“, „Ich habe
schon ein Konto“), danach Schritte mit Übergängen: Server, Konto, zweiter
Faktor. Keine Entwicklerhinweise, die Tastatur verdeckt nichts, „Weiter“ auf
der Tastatur führt zum nächsten Feld. Der zweite Faktor erscheint als Feld
im Konto-Schritt, sobald der Server ihn verlangt; die Zurück-Taste von
Android geht einen Schritt zurück.

**U7. Handy: Chatliste, Tabs, Gespräch** — erledigt. Startseite mit allen
Gesprächen (Ungelesenes vorn, Suche oben, neues Flüstern oder privater Raum
per Knopf), Tableiste „Chats · Mitteilungen · Ich“, Gespräch als eigene
Seite mit Zurück-Geste, Aktionen per langem Druck in einem Blatt von unten,
Eingabezeile über der Tastatur, Voice als Leiste über den Tabs, solange man
verbunden ist. Umgesetzt mit den
Seiten von Avalonia 12: `NavigationPage` (Zurück-Pfeil, Wischgeste vom
linken Rand) mit einer `TabbedPage` als Wurzel; die Gesprächsseite wird über
die Tabs gelegt. Die Liste sortiert Favoriten, dann Ungelesenes, dann nach
der neuesten Nachricht (`ChatListOrder`). Ein Gespräch gilt erst als
gelesen, wenn seine Seite zu sehen ist.

**U8. Handy: Ich, Einstellungen, Detailseiten** — erledigt. Einstellungen als
gruppierte Listen mit Unterseiten, Profil, Sicherheit, Geräte, Mitteilungen,
Administration, Raumverwaltung und Bildschirmfreigabe im selben Stil.
Umgesetzt: Einstellungen als Liste in drei Gruppen (App, Sicherheit, Info),
jeder Bereich eine eigene Seite auf der Navigation; gespeichert wird beim
Verlassen. Suche, Serververwaltung, privater Raum und Raumverwaltung sind
ebenfalls Seiten mit Zurück-Pfeil statt Ebenen über der App. Das Profil
steht im Tab „Ich“ und nicht mehr doppelt in den Einstellungen.

**U9. Texte und Ton** — erledigt. — Sprachleitfaden und Glossar in `DESIGN.md`; alle
Texte der App (Deutsch und Englisch), Status- und Fehlermeldungen,
Benachrichtigungen, die Standardräume des Servers, Slogans, Website,
README, AltStore-Quelle und Store-Beschreibungen. Bildschirme, die U3 bis U8
schon neu schreiben, bekommen ihre Texte dort; U9 erledigt den Rest.

**U10. Barrierefreiheit und Tastatur** — erledigt. Namen für alle Bedienelemente,
sichtbarer Fokus, sinnvolle Tab-Reihenfolge, Übersicht der Tastenkürzel,
Einstellung „Bewegung reduzieren“.

**U11. Render-Tests, Screenshots, Doku** — erledigt. Jede Seite der
Handy-App und die Fenster und Dialoge des Desktops werden in Tests in beiden
Designs gezeichnet; eine Bindung ins Leere lässt den Test scheitern. Alle
Screenshots sind neu, dazu erstmals fünf vom Handy (README, Website,
AltStore). Beim Aufnehmen gefundene Fehler sind behoben:
Verlauf privater Räume ab dem Beitritt, Chatliste mit letzter Nachricht vom
Start an, Wiederholversuch beim Start ohne Verbindung, abgeschnittene
Sicherheitsnummer, Namensfarben im hellen Design und mehr.

**U12. Handy: Detailseiten** — erledigt. Privater Raum, Raumverwaltung,
Serververwaltung und Wiederherstellungsschlüssel im Stil der übrigen Seiten,
mit den Texten des Desktops; „Mit Raumcode beitreten“ im Plus-Menü.

## Was hier nicht geprüft werden kann

Gerendert und durchgeklickt wird unter Linux (X11, Software-Rendering) und
in einer Desktop-Vorschau der Handy-Oberfläche. Nicht geprüft werden können:
Darstellung unter Windows und macOS (Schriften, Weichzeichnen mit
Grafikkarte), echte Telefone (Tastatur, sichere Ränder, Gesten, Kamera) und
Screenreader. Diese Punkte landen in [OPEN-ITEMS.md](OPEN-ITEMS.md).
