# ADR-001: Multi-Node vorerst zurückgestellt

- **Status:** Deferred (Interim)
- **Entscheidung:** Multi-Node wird derzeit nicht implementiert. Das ist **keine
  endgültige Architekturentscheidung gegen Multi-Node**, sondern eine vorläufige
  Zurückstellung. Multi-Node bleibt ein später wieder aufzunehmender
  Architekturpfad.

## Kontext

Inferno ist für selbst gehostete kleine bis mittlere Gaming-Communities gedacht.
Die aktuelle Version nutzt bewusst eine einfache, lokal zustandsbehaftete
Architektur:

- SQLite-Datenbank und Anhänge im Datenverzeichnis
- Präsenz und SignalR-Verbindungszustand im Speicher
- Voice-Sessions und Relay-Schlüssel im Speicher; E2EE-Key-Hüllen werden nur
  über die SignalR-Gruppen dieses Knotens weitergeleitet
- Login-Limit pro Konto, Rate-Limit-Zähler und Verbindungsregister im Speicher
- der jeweils letzte Screen-Share-Frame im Speicher
- Passkey-Ceremonies im Speicher

Diese Teile müssten für einen Clusterbetrieb externalisiert und koordiniert
werden.

## Aktueller Interimszustand

Inferno läuft derzeit mit **einer Serverinstanz pro Datenverzeichnis**. Ein
`inferno.lock`-Dateilock verhindert, dass zwei Prozesse versehentlich denselben
Zustand öffnen. Der Lock ist ein **Sicherheitsnetz für den aktuellen
Single-Node-Betrieb**, keine Aussage darüber, dass Multi-Node dauerhaft
abgelehnt wird.

Wenn Multi-Node später wieder aufgenommen wird, muss der Lock durch eine
koordinierte Cluster-/Leader-Strategie ersetzt oder erweitert werden.

## Warum vorerst zurückgestellt?

- Die Anforderungen an das Projekt verlangen keinen horizontalen Clusterbetrieb.
- Ein sauberer Multi-Node-Betrieb ist ein eigener großer Architektur- und
  Betriebsschritt, kein einzelnes Redis-Feature.
- Eine halb umgesetzte Clusterfähigkeit wäre irreführend und riskanter als ein
  klar begrenzter Single-Node-Betrieb.
- Die aktuelle Zielgruppe kann mit vertikaler Skalierung und getrennten
  Instanzen pro Community gut bedient werden.

## Was bei einer Wiederaufnahme nötig wäre

- SignalR-Backplane und verteilte Präsenz
- Voice-Session-Routing, Relay-Zustand und E2EE-Key-Transport über Knoten
- gemeinsame Ablage für Screen-Share-Frames
- verteilte Passkey-Ceremonies
- gemeinsame Anhangsablage und geeignete Datenbank (statt lokaler SQLite-Datei)
- Leader Election, verteilte Locks, Healthchecks und Rolling Updates
- Lastbalancer mit WebSocket-/UDP-Routing
- Betriebs-, Backup- und Konsistenzkonzept

## Konsequenzen des Interimszustands

- **Aktuell:** kein Failover, keine horizontale Skalierung und keine gemeinsame
  Session über mehrere Serverprozesse.
- **Aber:** Multi-Node bleibt ausdrücklich als späterer Entwicklungspfad offen.
- Getrennte Communities können weiterhin getrennte Inferno-Instanzen betreiben.
- Der Lock verhindert nur versehentliche Parallelstarts auf demselben
  Datenverzeichnis.

## Betrieb

- Derzeit nur eine Instanz pro `Inferno:DataDirectory` starten.
- Vor Updates und vor manuellen Datei-Backups (Datenbank, `secrets/`, `keys/`,
  `certificates/`, `attachments/`) die Instanz stoppen; automatische
  Datenbank-Snapshots (`Inferno:Backup`) laufen im Betrieb.
- Kein gemeinsames Datenverzeichnis über NFS/SMB zwischen Prozessen teilen.
- `inferno.lock` nicht manuell löschen, solange ein Serverprozess läuft.
