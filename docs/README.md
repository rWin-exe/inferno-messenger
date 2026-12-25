# Dokumentation

Alle Dokumente zu Inferno auf einen Blick. Den Einstieg mit Überblick,
Download und Schnellstart bietet das [README](../README.de.md) im
Hauptverzeichnis.

## Server betreiben

| Dokument | Inhalt |
| --- | --- |
| [Selbst hosten für Einsteiger](SELF-HOSTING.md) | Schritt für Schritt vom leeren Linux-Server zum laufenden Inferno: Benutzer, systemd, Firewall, erster Admin, optional Domain mit HTTPS auf Port 443, Docker und Updates |
| [Deployment](DEPLOYMENT.md) | Ports, Builds und Zielplattformen, systemd, Docker, Reverse Proxy, Zertifikate, Passwort-Reset, Backups und Updates |
| [Konfiguration](CONFIGURATION.md) | Alle Server-Einstellungen mit Standardwerten sowie Speicherorte und Einstellungen des Clients |
| [Installer und Pakete](PACKAGING.md) | Paketformate für Windows, Linux, macOS und FreeBSD, Release über GitHub Actions, Artefakte prüfen |
| [Deployment-Beispiele](../deploy/README.md) | `appsettings.Production.json`, systemd-Unit, Caddy-Vorlage und Checkliste vor dem Produktivbetrieb |

## Technik

| Dokument | Inhalt |
| --- | --- |
| [Architektur](ARCHITECTURE.md) | Aufbau von Client und Server, REST-Endpunkte, SignalR-Methoden, Voice-Protokoll, Tests, Grenzwerte, Fehlercodes |
| [Sicherheit](SECURITY.md) | Threat Model, Transport, Konten, Passkeys, Rate-Limits, Ende-zu-Ende-Verschlüsselung, Daten auf dem Server, Härtungscheckliste, bekannte Grenzen |
| [Voice](VOICE.md) | Signalweg, Verschlüsselung, Push-to-Talk, Wiederverbindung, Jitter-Puffer, Diagnose und Zielwerte |
| [Bildschirmfreigabe](SCREENSHARE.md) | Voraussetzungen, Verschlüsselung und Grenzen |
| [ADR-001: Multi-Node zurückgestellt](ADR-001-multi-node-deferred.md) | Warum Inferno vorerst auf einem Server-Knoten läuft und was eine Wiederaufnahme bräuchte |

## Mobile Apps

| Dokument | Inhalt |
| --- | --- |
| [Android](ANDROID.md) | Voraussetzungen, Build, Installation und Funktionsumfang der Android-App |
| [iOS](IOS.md) | Build auf macOS, GitHub Actions, Stand und Grenzen der iOS-App |
| [iOS-IPA und AltStore](ALTSTORE.md) | Unsignierte IPA, AltStore-Quelle und ihre Grenzen |

## Entwicklung

| Dokument | Inhalt |
| --- | --- |
| [Entwicklung](DEVELOPMENT.md) | Voraussetzungen, Build und Tests, lokal starten, Projektstruktur, kein Rückwärtsblick bis 1.0 (Protokoll, Datenbank, App-Dateien), Designsystem, Code-Konventionen |
| [Offene Punkte](OPEN-ITEMS.md) | Was noch offen ist: was hier nicht geprüft werden kann, offene Befunde und bewusste Grenzen |
| [Plan](ROADMAP.md) | Reihenfolge des Umbaus bis zur ersten stabilen Version und woran ein Paket als fertig gilt |
| [Designsystem](DESIGN.md) | Farben, Schrift, Maße, Bewegung und Steuerelemente der Oberfläche; Regeln für Kontrast und Sprache |
| [Plan: Oberfläche](UI-PLAN.md) | Überarbeitung von Oberfläche und Texten auf Desktop und Handy: Entscheidungen, Leitlinien, Pakete |

## Projekt

| Dokument | Inhalt |
| --- | --- |
| [Changelog](../CHANGELOG.md) | Alle Versionen, neueste zuerst, mit Hinweisen zum Update; die einzige Stelle für die Geschichte des Projekts |
| [Sicherheitslücken melden](../SECURITY.md) | Wie und wo Sicherheitsprobleme vertraulich gemeldet werden |
| [Drittanbieter-Lizenzen](../THIRD-PARTY-NOTICES.md) | Verwendete Bibliotheken, Schriften und Icons |
| [Website](../website/README.md) | Aufbau der Projektwebsite und Hinweise zur Veröffentlichung |
