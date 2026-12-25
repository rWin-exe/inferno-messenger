# Designsystem

So sieht Inferno aus und so klingt es, auf Desktop und Handy. Views und
Stile benutzen nur die Ressourcen und Klassen, die hier beschrieben sind;
eigene Farben, Schriftgrößen oder Dauern in einer View sind ein Fehler.
Wie die Oberfläche gerade überarbeitet wird, steht in
[UI-PLAN.md](UI-PLAN.md).

## Aufbau

| Datei (`src/Inferno.Client/Styles/`) | Inhalt |
| --- | --- |
| `Tokens.axaml` | Farben je Thema (dunkel, hell), Radien, Dauern, Schriftskala, Schriften |
| `Typography.axaml` | Textklassen (`title`, `footnote` …) |
| `Controls.axaml` | Grundstile der Steuerelemente und ihre Varianten |
| `Components.axaml` | Bausteine: Karten, Hinweisleisten, Abzeichen, Logo-Kachel, Toast |
| `Icons.axaml` | Symbole als Pfade (Lucide) |

Grundlage ist das Fluent-2-Thema von Avalonia. `Tokens.axaml` belegt auch
dessen Farbnamen (`TextFillColorPrimaryBrush`, `ControlFillColorDefaultBrush`,
`ComboBoxDropDownBackground` …), damit Schalter, Auswahllisten, Menüs und
Häkchen ohne eigene Vorlage in unseren Farben erscheinen. Die Handy-App
bindet dieselben Dateien ein und ergänzt `src/Inferno.Client.Mobile/Styles.axaml`.

Zur Laufzeit setzt `ThemeService` (`src/Inferno.Client/Services/ThemeService.cs`)
die Akzentfarbe, die Schriftskala und die Dauern. Ein Unit-Test
(`DesignTokenTests`) prüft die Kontraste aller Farbpaare, ein Test der
Handy-App (`DesignSystemTests`), dass die Einstellungen „Schriftgröße“ und
„Bewegung reduzieren“ bei den Steuerelementen ankommen.

## Farben

Flächen liegen in Ebenen übereinander, jede ein wenig heller (im hellen
Thema: weißer) als die darunter:

| Token | Wofür |
| --- | --- |
| `Canvas` | Hinter allem: Chatbereich, Fensterhintergrund |
| `Surface` | Seitenleisten, Mitgliederliste, Kopfzeilen |
| `Raised` | Karten, Eingabefelder, Knöpfe mit eigener Fläche |
| `RaisedHover` | Eine solche Fläche unter dem Mauszeiger |
| `Inset` | Vertieftes in einer Karte: Codes, Zitate, Vorschauen |
| `Overlay` | Was über dem Fenster liegt: Menüs, Tooltips, Toasts, Dialoge |
| `FillHover`, `FillPressed` | Durchscheinend, für Elemente ohne eigene Fläche (Zeilen, Symbolknöpfe) |
| `Scrim` | Dunkelt ab, was hinter einem Dialog liegt |

Linien: `BorderSubtle` (Trenner in einer Fläche), `Border` (Karten,
Felder), `BorderStrong` (Hover, Betonung), `DialogBorder` (der Rahmen von
allem, was über dem Fenster liegt), `Track` (Spuren von Reglern und Pegeln).

Text: `Text`, `TextSecondary` (Beschreibungen), `TextTertiary` (Meta,
Zeitstempel, Beschriftungen), `TextDisabled` (nur abgeschaltete
Steuerelemente), `OnAccent` (auf der Akzentfarbe).

Bedeutungen haben je vier Töne, `X`, `XSoft` (Fläche), `XBorder` und
`XText` (Text auf `XSoft`):

| Bedeutung | Wofür |
| --- | --- |
| `Success` | Erledigt, verbunden, bestätigt |
| `Warning` | Braucht Aufmerksamkeit, aber nichts ist kaputt |
| `Danger` | Fehler, Löschen, Abmelden |
| `Voice` | Alles rund um Sprache: spricht, verbunden, Voice-Knöpfe |
| `Private` | Private Räume |

Akzent (vom Nutzer wählbar, setzt `ThemeService`): `Accent` (Flächen,
Markierungen, Fokus), `AccentHover`, `AccentPressed`, `AccentSoft`
(gewählte Zeilen), `AccentBorder`, `AccentText` (Akzent als Text oder
Symbol; im hellen Thema dunkler), `AccentGradient` (Hauptknopf).

Regeln:

- Text und Symbole in Akzentfarbe nehmen `AccentTextBrush`, nie
  `AccentBrush`: Die helle Akzentfarbe ist auf Weiß nicht lesbar.
- Jede Textfarbe hat auf jeder Fläche mindestens 4,5:1 Kontrast; der
  Rahmen eines Dialogs hebt sich mit mindestens 3:1 vom abgedunkelten
  Fenster ab. `DesignTokenTests` prüft das für beide Themen und alle
  Akzente.
- Beide Themen nennen dieselben Token. Eine neue Farbe bekommt immer einen
  dunklen und einen hellen Wert.
- Die Farbe eines Mitglieds (Avatar, Name) kommt über die Konverter
  `UserColorBrush` und `UserColorSoftBrush`, nicht über den Akzent.

## Schrift

Inter für alles, `CodeFont` (die erste vorhandene von Cascadia Mono,
Consolas, Menlo, DejaVu Sans Mono, Roboto Mono) für Schlüssel, Codes und
Fingerabdrücke. Das generische „monospace“ gibt es unter Windows nicht.

| Klasse | Desktop | Handy | Wofür |
| --- | --- | --- | --- |
| `caption` | 11 | 12 | Zeitstempel, Meta, Zähler |
| `footnote` | 12,5 | 13,5 | Beschreibungen, Hinweise unter Feldern |
| (ohne) / `body` | 14 | 16 | Fließtext, Nachrichten, Listen |
| `subtitle` | 16 halbfett | 17 halbfett | Namen in Kopfzeilen, Kartentitel |
| `title` | 20 halbfett | 22 halbfett | Titel von Dialogen und Seiten |
| `titleLarge` | 28 fett | 30 fett | Große Überschriften |
| `display` | 44 fett | 36 fett | Die eine Schlagzeile eines Bildschirms |
| `overline` | 11 halbfett, gesperrt | 12 | Kleine Großbuchstaben über einer Gruppe |
| `code` / `codeLarge` | 13 / 22 | 14 / 22 | Fingerabdrücke / Codes zum Abtippen |

Farbe kommt mit einer zweiten Klasse dazu: `secondary`, `tertiary`,
`accent`, `success`, `warning`, `danger`, `voice`, `private`; dazu
`strong` (halbfett), `wrap` und `trim`.

Die Einstellung „Schriftgröße“ skaliert die ganze Skala (Kompakt 0,9,
Groß 1,12); Beschriftungen bleiben auch kompakt mindestens 10,5 Punkte
groß. Wo eine View eine Größe direkt setzt, dann nur über
`{DynamicResource FontSize…}`. Feste Größen haben nur Emoji und Symbole:
Sie sind Bilder, kein Text.

## Maße und Bewegung

- **Abstände** im 4er-Raster: 4, 8, 12, 16, 20, 24, 32.
- **Radien:** `RadiusSmall` 6 (Abzeichen, Chips, Menüeinträge),
  `RadiusControl` 10 (Knöpfe, Felder, Zeilen), `RadiusCard` 14 (Karten),
  `RadiusDialog` 18 (Dialoge, Blätter).
- **Trefferflächen:** Desktop mindestens 28 Punkte, Handy mindestens 40.
- **Dauern:** `MotionFast` 120 ms (Hover, Farben), `MotionMedium` 180 ms
  (Auf- und Zuklappen), `MotionSlow` 250 ms (Dialoge, Seitenwechsel). Mit
  „Bewegung reduzieren“ setzt `ThemeService` alle drei auf null; jede
  Animation nimmt deshalb eine dieser Dauern, keine eigene.

## Steuerelemente

| Klasse | Wofür |
| --- | --- |
| `Button.primary` | Die eine Hauptaktion eines Bildschirms |
| `Button.secondary` | Weitere Aktionen daneben |
| `Button.ghost` | Leise Aktionen: Abbrechen, Später, Mehr |
| `Button.danger` / `Button.dangerSolid` | Entfernen, Abmelden / die Hauptaktion einer Frage, die etwas löscht |
| `Button.link` | Text, der handelt („Details“) |
| `Button.icon` / `Button.tinyIcon` | Symbolknöpfe (36 / 28 Punkte), mit `.active` und `.danger` |
| `Button.voice` | Voice beitreten |
| `Button.segment` (`.active`) | Eine Wahl von mehreren nebeneinander |
| `Button.chip` (`.active`) | Kleine runde Aktionen in einer Reihe |
| `TextBox.composer` | Die Eingabezeile ohne Rahmen |
| `ProgressBar.level` | Pegel von 0 bis 1 |
| `Border.card` / `Border.inset` | Gruppen / Vertieftes in einer Gruppe |
| `Border.banner` (`.warning`, `.danger`, `.success`) | Hinweis, der bleibt, bis er erledigt ist |
| `Border.tag` (`.accent`, `.warning`, `.success`, `.private`) | Kleines Etikett neben einem Namen |
| `Border.badge` | Zahl ungelesener Nachrichten |
| `Border.logoTile` | Die Flamme auf ihrer dunklen Kachel |
| `Border.toast` | Kurze Bestätigung am Fensterrand |

Schalter (`ToggleSwitch`) stehen ohne „An/Aus“ daneben: Die Zeile sagt,
was sie schaltet.

## Verlauf

- Nachrichten desselben Absenders innerhalb von fünf Minuten am selben Tag
  bilden einen Block (`MessageGrouping`): Avatar und Name stehen nur über
  der ersten, die Uhrzeit der übrigen erscheint beim Überfahren links. Eine
  Antwort und die erste Nachricht nach der Linie „Neu“ beginnen einen
  eigenen Block.
- Aktionen (Reagieren, Antworten, Bearbeiten, Löschen) liegen in einer
  kleinen Leiste, die beim Überfahren oben rechts an der Nachricht
  erscheint; alle Aktionen gibt es auch per Rechtsklick.
- Wer weiter oben liest, bekommt unten „Neueste Nachrichten“ angeboten.
- Bilder bis 10 MB stehen als Bild im Verlauf (Desktop höchstens 360 × 280,
  Handy 260 × 260 Punkte), mit abgerundeten Ecken und dünnem Rand; ein
  Klick öffnet sie groß. Name, Größe und Herunterladen bleiben darunter.
  Auf dem Handy lädt die App sie nur ohne getaktete Verbindung, sonst
  bleibt es beim Knopf.
- Kopfzeile: Etiketten statt Großbuchstaben, „Öffentlich“ ruhig mit offenem
  Schloss, „Verschlüsselt“ grün mit Schloss; der Tooltip erklärt.

## Anmeldung

Anmelden geht in Schritten (`LoginStep`): auf dem Handy zuerst eine
Willkommensseite, dann überall der Server und danach das Konto. Ein
bekannter Server beginnt beim Konto, eine Einladung (eingefügt, gescannt
oder angeklickt) springt nach der Prüfung des Servers dorthin. Die Frage
nach einem unbekannten Serverschlüssel gehört zum Server-Schritt; solange
sie offen ist, gibt es keinen anderen Weg weiter. Neue Schritte blenden ein
(Klasse `enter`, nur die Deckkraft).

## Tastatur

Strg+K springt zu einem Raum oder einer Person (auch über das Feld
„Springen zu …“ in der Seitenleiste), Strg+F sucht im Gespräch, Strg+,
öffnet die Einstellungen, F1 zeigt alle Kürzel (`ShortcutsView`). Auf dem
Mac gilt ⌘ statt Strg (`HotkeyConfiguration.CommandModifiers` der
Plattform), und die Texte schreiben die Tasten so, wie der Mac sie zeigt:
⌘, ⌥, ⇧ (`AppLocalization.ForPlatform`).

Jedes Bedienelement hat einen Namen für Screenreader: Knöpfe ohne
sichtbaren Text tragen `AutomationProperties.Name` (bei Symbolen mit
Tooltip derselbe Text). Der Fokus ist sichtbar, in Dialogen bleibt er im
Dialog, F6 wechselt zwischen Seitenleiste, Verlauf, Mitgliedern und
Eingabe. „Bewegungen reduzieren“ setzt die Dauern der Übergänge auf null;
das Einblenden neuer Schritte (`enter`) ändert nur die Deckkraft und
bleibt.

## Dialoge

Auf dem Desktop öffnet jeder Dialog im Fenster, nicht als eigenes Fenster
(`Controls/DialogLayer.cs`, im Haupt- und im Anmeldefenster als letztes
Element). Was dahinter liegt, dunkelt ab (`Scrim`) und wird, wo die Grafik
es kann, weichgezeichnet; der Dialog selbst ist eine Karte auf `Overlay`
mit `DialogBorder`, `RadiusDialog` und dem Schatten `DialogShadow`. Er
blendet in `MotionSlow` ein und hebt sich dabei leicht an.

- Den Dialog öffnet `DialogService` mit `DialogLayer.ShowAsync(view,
  DialogOptions)`; die View schließt ihn mit `DialogLayer.Close(this,
  ergebnis)`.
- Esc schließt ihn mit `DismissResult`, außer `CloseOnEscape` ist aus. Ein
  Klick daneben schließt nur Suche und Bildvorschau
  (`CloseOnScrimClick`); bei Formularen wäre Eingegebenes sonst weg.
- Die Tastatur bleibt im Dialog: Tab läuft im Kreis, das Fenster dahinter
  nimmt keine Kürzel an (`HasOpenDialog`). Beim Öffnen bekommt das mit
  `DialogLayer.FocusOnOpen` markierte Element den Fokus, sonst das erste
  Feld oder der erste Knopf; beim Schließen geht er zurück.
- Dialoge können übereinander liegen (eine Rückfrage über der
  Raumverwaltung); nur der oberste nimmt Eingaben an.
- Platzierung: mittig (Fragen, Formulare), oben (Suche, wie eine
  Schnellsuche) oder als Leuchtkasten über dem ganzen Fenster (Bilder).
- Große Dialoge (Einstellungen, Serververwaltung) haben links ihre Bereiche
  als Liste (`ListBox.sideNav`), rechts den gewählten Bereich mit Titel und
  Schließen-Knopf (`TabControl.pages`).
- Eigene Fenster bleiben nur die Bildschirmfreigabe (für einen zweiten
  Monitor) und die Schnellantwort am Bildschirmrand.

## Handy

Die App ist eine `NavigationPage` von Avalonia, deren Wurzel eine
`TabbedPage` mit den Tabs „Chats“, „Mitteilungen“ und „Ich“ ist. Ein
Gespräch wird als Seite darübergelegt (eigene Kopfzeile mit Zurück-Pfeil;
die Navigationsleiste der Seiten ist aus) und geht mit dem Pfeil, der
Zurück-Taste von Android oder der Wischgeste vom linken Rand zurück. Die
Inhalte der Seiten stehen in `ShellView.axaml` unter `PageParts` und kommen
beim Aufbau in die Seiten. Alles, was über allem liegt (Einstellungen,
Serververwaltung, Suche, Bildvorschau, Rückfragen, das Aktionsblatt einer
Nachricht, die Mitgliederliste), liegt über der Navigation.

- Chatliste: Zeilen mit 46 Punkte großem Symbol oder Avatar, Name, letzter
  Nachricht, Uhrzeit und Zähler (`Button.chatRow`); stumme Gespräche zählen
  grau. Reihenfolge nach `ChatListOrder`.
- Langes Drücken (Touch: `Holding`, Maus: Rechtsklick) öffnet bei
  Nachrichten ein Blatt von unten (`Border.sheet`), bei Chats deren Menü.
- Seiten bleiben über der Bildschirmtastatur (`InputPaneAwareDecorator` um
  die ganze App).
- Touch-Ziele sind mindestens 44 Punkte groß.

- Einstellungen: eine Liste in Gruppen (`Button.listRow` in Karten), jeder
  Bereich eine Seite (`MobileSettingsSectionPage`) auf der Navigation. Wer
  die Liste verlässt, speichert. Suche, Serververwaltung und die Seiten
  eines Raums sind ebenfalls Seiten auf der Navigation; über allem liegen
  nur noch Rückfragen, der Wiederherstellungsschlüssel, die Bildvorschau
  und die Bildschirmfreigabe.

## Sprache

Der Ton ist der einer Gaming-Crew: locker, direkt, per du. Wörter aus der
Szene bleiben („Voice“, „Lobby“, „AFK“), aber ein Wort steht überall für
dieselbe Sache (die Gruppe heißt „Crew“, nicht auch noch „Squad“), und Technik kommt nur dort vor, wo jemand sie
sucht (Sicherheit, Verbindung, Über). Der Slogan heißt „Dein Server. Deine
Crew. Keiner hört mit.“

| Wort | Bedeutung | Nicht |
| --- | --- | --- |
| Raum | Ort für Chat und Voice; öffentlich (lesbar für den Server) oder privat (verschlüsselt) | Channel, Kanal, Chatraum |
| Flüstern | Gespräch zwischen zwei Leuten | DM, Direktnachricht |
| Voice | der Sprachchat eines Raums („im Voice“, „Voice beitreten“) | Sprachchat, Call |
| Bildschirm teilen | was jemand im Voice zeigt | Screen-Sharing, Stream |
| Crew | die Leute auf einem Server | Squad, Community, Clan |
| Lobby | der Raum, in dem alle ankommen | |
| anmelden, abmelden | mit Konto und Gerät | einloggen, Login |
| Konto, Gerät | wer du bist, womit du da bist | Account, Device |
| Einladung | Link oder QR-Code mit Server, Schlüssel und Code | Invite |
| Wiederherstellungsschlüssel | holt das Konto ohne altes Gerät zurück | Backup, Recovery-Code |
| Sicherheitsnummer | zum Vergleichen mit einem Kontakt | Fingerprint, Hash |
| Benachrichtigungen | die des Systems | |
| Mitteilungen | die Liste in der App (Tab „Mitteilungen“) | |
| Design | Hell, Dunkel, System | Theme |
| Admin | wer den Server verwaltet | Administrator |

- Knöpfe sagen, was passiert: „Raum erstellen“, „Passwort ändern“, nicht
  „OK“ oder „Weiter“, wo mehr gemeint ist.
- Eine Fehlermeldung sagt, was passiert ist und was jetzt zu tun ist.
- Anführungszeichen „so“, Auslassungspunkte nach einem ganzen Wort mit
  Leerzeichen („Wird gesendet …“), Spannen mit Halbgeviertstrich („5–10“).
- Überschriften und Knöpfe ohne Punkt, Sätze mit Punkt.
