# Bildschirmfreigabe

Die Bildschirmfreigabe gehört zum Gespräch eines Raums: Wer im Voice ist,
teilt oder sieht zu, und jedes Bild ist Ende-zu-Ende-verschlüsselt. Das
Verfahren ist ein bewusst einfacher Latest-Frame-Relay, kein WebRTC/SFU:

- Der Freigebende wählt im Setup **5, 10 oder 15 fps**, eine maximale Breite
  (960/1280/1600 px) und unter X11 oder Windows ein Fenster oder den gesamten
  Bildschirm. Auf dem Desktop erzeugt FFmpeg daraus JPEG-Frames.
- Der Client versiegelt jeden Frame mit einem Schlüssel aus der Epoche des
  Gesprächs und lädt den jeweils neuesten per HTTPS in den Raum.
- Zuschauer fragen den neuesten Frame etwa alle 80 ms ab (bis ca. 12 Abrufe
  pro Sekunde) und zeigen ihn im Freigabefenster an. Einen unveränderten Frame
  beantwortet der Server per ETag mit `304`.
- Der Server hält nur einen Frame pro Raum im Arbeitsspeicher. Es gibt keine
  Aufzeichnung und keine Persistenz.
- Nach 12 Sekunden ohne neuen Frame gilt die Freigabe als beendet; der Server
  meldet das dem Raum spätestens zwei Sekunden später wie ein normales
  Beenden (`ScreenShareStopped`), etwa wenn die App des Teilenden abgestürzt
  ist.

## Voraussetzungen

- **Desktop:** FFmpeg muss im `PATH` des Clients liegen.
- Linux: X11 (`x11grab`) mit optionaler Fensterauswahl über `xdotool`. Eine
  Wayland-Sitzung wird derzeit mit einer klaren Fehlermeldung abgelehnt;
  XWayland kann je nach System funktionieren. Ab FFmpeg 5.1 wird ein
  gewähltes Fenster über seine Id aufgenommen (`-window_id`) und folgt ihm,
  wenn es verschoben wird; ein älteres FFmpeg teilt den Bildschirmausschnitt,
  den das Fenster beim Start bedeckte.
- Windows: `gdigrab` über FFmpeg, gesamter Bildschirm oder ein einzelnes
  Fenster (Ausschnitt nach `GetWindowRect`). Liegt ein Monitor links oder
  oberhalb des Hauptbildschirms, stimmt der Ausschnitt derzeit nicht (siehe
  [OPEN-ITEMS.md](OPEN-ITEMS.md#windows)). Der Windows-Pfad ist
  cross-kompiliert, aber nicht auf jedem Windows-Setup getestet.
- Der macOS-Desktop wird derzeit nicht unterstützt.
- Android: über `MediaProjection` mit Systemdialog und Vordergrunddienst, ohne
  FFmpeg.
- iOS: über ReplayKit, nur solange die App im Vordergrund ist.

## Sicherheit und Grenzen

- Teilen und Zusehen geht nur im Voice des Raums; der Server prüft das bei
  Start, Frame-Upload und Frame-Abruf. Wer außerhalb des Gesprächs ist, sieht
  nur, dass jemand teilt. Verlässt der Teilende das Voice, endet die Freigabe.
- Jedes Bild ist Ende-zu-Ende-verschlüsselt (AES-256-GCM, Schlüssel aus der
  Epoche des Gesprächs, siehe [SECURITY.md](SECURITY.md#bildschirmfreigabe)).
  Der Server hält nur Chiffrat im Arbeitsspeicher und speichert nichts.
- Ein Zuschauer nimmt nur ein Bild, das neuer ist als das zuletzt gezeigte;
  bis der Schlüssel eines neuen Gesprächsstands da ist, zeigt der Viewer
  „Warte auf ein Bild, das der Schlüssel des Gesprächs öffnet…“.
- Unter X11 und Windows kann ein Fenster oder der gesamte Bildschirm gewählt
  werden.
- Ein geteiltes X11-Fenster lässt sich nur aufnehmen, solange es sichtbar ist
  und ganz auf dem Bildschirm liegt. Ist es minimiert, auf einem anderen
  Desktop oder ragt über den Rand, sendet der Client alle 4 Sekunden das
  letzte Bild erneut (damit die Freigabe nicht nach 12 Sekunden endet), zeigt
  „Freigabe pausiert: …“ und nimmt das Fenster wieder auf, sobald es geht,
  auch nach einer Größenänderung. Nach etwa fünf Minuten erfolgloser Versuche
  bei sichtbarem Fenster endet die Freigabe; ein geschlossenes Fenster beendet
  sie sofort.
- Ohne Compositor zeigt die Aufnahme dort, wo ein anderes Fenster das geteilte
  verdeckt, dessen Inhalt (eine Eigenschaft von X11, nicht von Inferno).
- Kein Audio, keine Maus-/Tastatursteuerung, keine Mehrfach-Freigaben pro Raum.
- Die Freigabe ist nicht multi-node-fähig, da der letzte Frame im
  Arbeitsspeicher der jeweiligen Serverinstanz liegt.
- Bei gleicher Bildschirmausgabe kann ein Viewer den eigenen Bildschirm
  rekursiv spiegeln; das ist bei einer lokalen Eigenansicht normal.
