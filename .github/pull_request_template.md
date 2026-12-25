## Was ändert sich?

<!-- Kurz beschreiben, was der Pull Request ändert. -->

## Warum?

<!-- Problem, Issue oder Anlass. -->

## Wie wurde es geprüft?

<!-- Tests, manuelle Prüfung, Plattformen. Was nicht geprüft werden konnte, bitte auch nennen. -->

## Checkliste

- [ ] Build und Tests laufen (`dotnet build Inferno.slnx`, Unit- und Integrationstests)
- [ ] `python3 scripts/check-localization.py` und `dotnet format whitespace Inferno.slnx --verify-no-changes` sind sauber
- [ ] Neue Texte in der Oberfläche haben eine englische Übersetzung
- [ ] CHANGELOG unter „Unveröffentlicht“ ergänzt; Folgen für Betreiber unter „Hinweise zum Update“
- [ ] Dokumentation angepasst, falls sich Verhalten, Konfiguration oder Protokoll ändern
- [ ] Bei Schemaänderungen die eine Migration `Initial` neu erzeugt; bei geänderten Formaten `InfernoInfo.ProtocolVersion` bzw. `ClientProfile.CurrentFormat` erhöht
