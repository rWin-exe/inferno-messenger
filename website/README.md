# Inferno – The Messenger · Website

Statische Webpräsenz für Inferno. Kein Build-Schritt, keine externen Requests,
keine Cookies. Alle Schriften, Bilder und Skripte liegen lokal im Ordner.

## Vorschau

```bash
cd website
python3 -m http.server 8765
```

Danach <http://127.0.0.1:8765/> öffnen.

## Struktur

| Datei / Ordner | Zweck |
| --- | --- |
| `index.html` | Startseite mit Hero, Feature-Matrix, Voice, Technik/Architektur, Sicherheit inkl. Threat Model, Galerie, Setup, FAQ und CTA |
| `styles.css` | Designsystem, Layout und responsive Regeln |
| `script.js` | Navigation, Scrollspy, Reveal, Zähler, Galerie-Lightbox, Tabs, Kopieren, Glut-Partikel |
| `datenschutz.html` | Datenschutzerklärung |
| `impressum.html` | Impressum (Platzhalter ausfüllen) |
| `404.html` | Fehlerseite |
| `assets/img/` | Logo-Mark, Screenshots, Icons, Social-Preview |
| `assets/fonts/` | Selbst gehostete Schriften (Barlow Condensed, Inter) inkl. OFL-Lizenzen |

## Hosting

Der Ordner `website/` ist die komplette statische Website und kann unverändert
als DocumentRoot ausgeliefert werden. GitHub Pages bietet als Quelle aus einem
Branch nur `/` oder `/docs` an; für `website/` braucht es einen Workflow, der
den Ordner als Pages-Artefakt hochlädt (`actions/upload-pages-artifact` mit
`path: website`, danach `actions/deploy-pages`). `404.html`, `.nojekyll` und
relative Pfade sind vorbereitet; liefert der Server die `404.html` unter
verschachtelten Pfaden aus, brauchen deren CSS- und Bildpfade absolute Angaben.
Für eigenen Betrieb empfiehlt sich gzip/brotli plus Cache-Header für
`assets/fonts/*` und `assets/img/*`.

## Vor dem Veröffentlichen

1. **Impressum ausfüllen:** In `impressum.html` alle mit `[…]` markierten
   Angaben ersetzen. Die Seite enthält einen entsprechenden Hinweis.
2. **Datenschutz prüfen:** In `datenschutz.html` die Angaben zum Verantwortlichen
   und zur Logfile-Speicherdauer ergänzen. Die übrigen Aussagen (keine Cookies,
   kein Tracking, lokale Schriften) treffen auf diese Website zu.
3. **Domain eintragen:** Sobald die Domain feststeht, `og:image` und ggf.
   `canonical` in allen HTML-Dateien auf absolute URLs umstellen.
4. **Links ergänzen:** Die Haupt-CTAs („Jetzt starten“) zeigen auf den
   Schnellstart-Abschnitt (`#setup`). Sie können auch auf das Repository oder
   seine Releases verlinken; `impressum.html` und `datenschutz.html` sagen
   bisher, dass es keine externen Links gibt, und müssen dann mit angepasst
   werden.
5. **Version aktualisieren:** `v0.1.0` steht im Hero (mit dem Zusatz
   „Vorabversion“), in der Feature-Matrix, im Setup-Bereich, in den
   strukturierten Daten und im Footer von `index.html`, `datenschutz.html` und
   `impressum.html`.
6. **Screenshots erneuern:** Neue Client-Screenshots als WebP mit 1600 px
   Breite unter `assets/img/` ablegen, im Galerie-Grid in `index.html`
   ergänzen und `width`/`height` der `<img>`-Tags an die echten Maße anpassen.
   Vorher prüfen, dass kein Bild einen echten Namen, eine Adresse oder einen
   lokalen Pfad zeigt.

## Design

- **Farbwelt:** Tiefschwarz, Glutrot und Gold – abgestimmt auf das Inferno-Logo.
- **Schriften:** Barlow Condensed für Display, Inter für Fließtext.
- **Bewegung:** Hero-Partikel, Scroll-Reveals, animierte Voice-Wellen und
  Zähler. Alles respektiert `prefers-reduced-motion`.
- **Echte Theme-Vorschau:** Im Hero lässt sich zwischen den echten
  Dark- und Light-Theme-Screenshots des Clients umschalten.
- **Barrierefreiheit:** Skip-Link, sichtbare Fokusringe, Tastaturbedienung für
  Navigation, Feature- und Terminal-Tabs, Filter und Lightbox, `aria`-Attribute,
  ausreichende Kontraste.
- **Technische Tiefe:** vollständige Feature-Matrix, Voice-Pipeline und
  Client/Server-Architektur sowie ein ehrlicher Threat-Model-Block.
- **Ohne externe Abhängigkeiten:** keine Google Fonts, kein CDN, kein Tracking.

## Credits

- **Barlow Condensed** – Copyright 2017 The Barlow Project Authors, SIL Open Font License 1.1.
- **Inter** – Copyright 2020 The Inter Project Authors, SIL Open Font License 1.1.
- **Logos und Screenshots** – Inferno-Projekt.

Inferno selbst steht unter der Mozilla Public License 2.0 (MPL 2.0).
