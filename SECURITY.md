# Sicherheitsrichtlinie

## Sicherheitslücken melden

Bitte melde Sicherheitslücken **nicht** als öffentliches Issue, sondern
vertraulich:

- über eine private Sicherheitsmeldung auf GitHub (Reiter **Security** →
  **Report a vulnerability**), sofern sie für das Repository aktiviert ist,
- oder direkt beim Inhaber des Repositorys.

Hilfreich sind:

- betroffene Komponente (Server, Desktop-Client, Android, iOS) und Version
  bzw. Commit,
- Schritte zum Nachstellen oder ein Proof of Concept,
- die Auswirkung, die du erwartest (z. B. Kontoübernahme, Mitlesen,
  Absturz), und
- ob und wann du die Lücke veröffentlichen möchtest.

Bitte gib dem Maintainer Zeit für eine Korrektur, bevor du Details
veröffentlichst. Reports in English are welcome.

## Unterstützte Versionen

Inferno ist eine Vorabversion (`0.x`). Ältere Versionen werden nicht
gepflegt; Korrekturen erscheinen in der nächsten Version. Prüfe vor einer
Meldung bitte, ob das Problem mit dem aktuellen Stand von `main` noch
auftritt.

## Mehr zur Sicherheit von Inferno

Threat Model, umgesetzte Schutzmaßnahmen, eine Härtungscheckliste für
Betreiber und die bewussten Grenzen stehen in
[docs/SECURITY.md](docs/SECURITY.md).
