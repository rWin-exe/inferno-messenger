# Deployment-Beispiele

Startfertige Vorlagen für den Eigenbetrieb. Alle Werte sind Beispiele – vor dem
ersten Start mindestens `PublicHost`, `Passkeys:RpId` und `Passkeys:Origin`
sowie die Pfade anpassen. Die Passkey-Zeilen dürfen auch ganz entfallen; dann
leitet der Server beide Werte aus `PublicHost` ab. Bleiben sie auf
`inferno.example.com` stehen, scheitern Passkeys.

| Datei | Zweck |
| --- | --- |
| [`appsettings.Production.json`](appsettings.Production.json) | Serverkonfiguration mit den üblichen Abschnitten, Standardwerten und Hinweisen (ohne Geheimnisse wie `JwtKey` oder `KeyBackupPassphrase`; alle Schlüssel in [CONFIGURATION.md](../docs/CONFIGURATION.md)) |
| [`inferno.service`](inferno.service) | systemd-Unit mit Härtungsoptionen für den nativen Linux-Betrieb |
| [`Caddyfile`](Caddyfile) | Reverse-Proxy-Beispiel mit Let's-Encrypt-TLS vor dem Loopback-HTTP-Listener |

## Warum `Dockerfile` und `docker-compose.yml` nicht hier liegen

Beide liegen bewusst im Repository-Root: Docker erwartet den Build-Kontext dort
standardmäßig, und `docker compose up` soll ohne `-f`-Pfad funktionieren. Diese
Ordnerstruktur weicht damit von der im Projektauftrag vorgeschlagenen Aufteilung
ab, bei der `deploy/` **alle** Deployment-Dateien enthält. Die Abweichung ist
absichtlich und auf Beispielkonfigurationen beschränkt; Container-Assets bleiben
am gewohnten Ort. Siehe [`docs/ARCHITECTURE.md`](../docs/ARCHITECTURE.md).

## Schnelleinstieg (systemd)

```bash
sudo useradd --system --home /var/lib/inferno --shell /usr/sbin/nologin inferno
sudo mkdir -p /var/lib/inferno /opt/inferno
sudo chown -R inferno:inferno /var/lib/inferno

./scripts/publish.sh
sudo cp -r bin/publish/linux-x64/server/. /opt/inferno/
sudo cp deploy/appsettings.Production.json /opt/inferno/

# PublicHost (und die Passkey-Werte) anpassen, bevor das TLS-Zertifikat beim
# ersten Start erzeugt wird!
sudo nano /opt/inferno/appsettings.Production.json

sudo cp deploy/inferno.service /etc/systemd/system/inferno.service
sudo systemctl daemon-reload
sudo systemctl enable --now inferno
journalctl -u inferno -f
```

Der Log zeigt beim Start den Schlüsselcode des Servers („Server key code“,
acht Vierergruppen). Die App zeigt ihn beim ersten Verbinden und fragt, ob
sie dem Server vertrauen soll; Inferno pinnt den Schlüssel danach. Solange es kein Konto gibt, steht
im Log auch der Setup-Code für das erste Konto, das Administrator wird.

## Checkliste vor dem Produktivbetrieb

- [ ] `Inferno:PublicHost` auf den echten DNS-Namen/die IP gesetzt (**vor** dem ersten Start).
- [ ] Optional: `AllowedHosts` einschränken. Die Beispielkonfiguration erlaubt
      `*`. Wer einschränkt, trägt **alle** Namen und IPs ein, über die Clients
      den Server erreichen (durch `;` getrennt) – jede andere Adresse wird mit
      HTTP 400 beantwortet. Der eingebaute `--healthcheck` kommt mit einer
      eingeschränkten Liste zurecht.
- [ ] Firewall: nur TCP `5443` und UDP `5444` offen; TCP `5080` bleibt Loopback.
      Mit Caddy statt dessen TCP `443` (und für Let's Encrypt meist `80`) und
      UDP `5444`; `5443` wird dann nicht gebraucht.
- [ ] `Inferno:Registration:Open` bleibt `false`; Einladungen gezielt verteilen.
- [ ] Datenverzeichnis und Backups auf einem verschlüsselten Volume.
- [ ] `INFERNO_ADMIN_*` nur einmalig zum Seeden setzen und danach wieder entfernen.
- [ ] Bei Reverse Proxy: WebSockets aktiviert, `Inferno:Https:Enabled=false`,
      `Inferno:Passkeys:Origin=https://<öffentlicher-Host>` (Port 443, nicht 5080)
      und UDP `5444` separat erreichbar. Inferno vertraut `X-Real-IP` nur von
      Loopback oder aus `Inferno:RateLimits:TrustedProxies`.
      Läuft Caddy auf demselben Host, bleibt der HTTP-Listener auf `127.0.0.1`.

Vollständige Anleitung inklusive Backup, Updates und Zertifikatswechsel:
[`docs/DEPLOYMENT.md`](../docs/DEPLOYMENT.md). Alle Konfigurationsschlüssel:
[`docs/CONFIGURATION.md`](../docs/CONFIGURATION.md).
