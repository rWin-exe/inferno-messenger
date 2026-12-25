#!/usr/bin/env python3
"""Static localization gate for the desktop, Android and iOS clients.

Checks that static XAML labels opt in to loc:AppLocalization.Translate, that
visible German literals have a dictionary entry, and that the dictionaries do
not contain duplicate keys. The C# scan includes German strings without
umlauts so errors such as "Senden" and "Nicht verbunden" are not missed.
User-generated content, protocol identifiers, paths, and proper names are not
checked.
"""
from __future__ import annotations

import glob
import html
import re
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
CLIENT = ROOT / "src" / "Inferno.Client"
ANDROID = ROOT / "src" / "Inferno.Client.Android"
IOS = ROOT / "src" / "Inferno.Client.iOS"
MOBILE = ROOT / "src" / "Inferno.Client.Mobile"
UI_PROJECTS = (CLIENT, MOBILE, ANDROID, IOS)
LOCALIZATION = CLIENT / "Localization"
ATTRS = ("Text", "Content", "Header", "Watermark", "Title",
         "ToolTip.Tip", "AutomationProperties.Name", "PlaceholderText")
GERMAN = re.compile(r"[ÄÖÜäöüß]")
GERMAN_WORD_HINTS = re.compile(
    r"\b(der|die|das|und|oder|nicht|wird|sind|ist|für|mit|von|zu|im|auf|"
    r"ein|eine|einen|dem|den|des|konnte|wurde|werden|hat|haben|neue|neuer|"
    r"neuen|nachricht|nachrichten|benutzer|server|raum|räume|mitglied|konto|"
    r"passwort|datei|ordner|bildschirm|freigabe|einstellung|benachrichtigung|"
    r"sicherheit|schlüssel|tippe|schließe|sende|speichern|abbrechen|löschen|"
    r"entfernen|kopieren|antwort|frage|fehler|erfolgreich|verbunden|getrennt|"
    r"ungültig|verfügbar|bestätigt|geladen|gespeichert|ausgewählt|öffentlich|"
    r"privat)\b",
    re.IGNORECASE)
CSHARP_EXCLUDE_MARKERS = (
    "ClientLog.", "Log.", "Console.", "Debug.", "nameof(", "Path.", "Uri.",
    "http://", "https://", "api/", "application/", "senderDeviceId",
    "not_private_room", "inferno.", "--category=")
ALLOWED_CSHARP = {
    "The server returned an empty response.",
    "The screen image has no pixel buffer.",
}
ALLOWED_STATIC = {
    ".NET 10", "?", "AES-256-GCM Voice", "Argon2id", "Avalonia UI", "E2EE",
    "Jitter", "Name", "Opus · 48 kHz", "THE MESSENGER", "INFERNO", "Inferno",
    "VOICE", "❤️", "🎉", "👀", "👍", "🔥", "😂", "😢", "😮",
}
ALLOWED_STATIC_PATTERNS = (
    re.compile(r"^Version \d+\.\d+\.\d+$"),
    re.compile(r"^[^\w\s]+$"),
    re.compile(r"^v\d+\.\d+\.\d+ · Linux & Windows$"),
)


def csharp_strings(text: str):
    """Yield decoded C# string literals from a source file, best effort."""
    i = 0
    while i < len(text):
        if text[i] != '"':
            i += 1
            continue
        i += 1
        out = []
        while i < len(text):
            ch = text[i]
            if ch == "\\" and i + 1 < len(text):
                nxt = text[i + 1]
                out.append({"n": "\n", "r": "\r", "t": "\t", '"': '"', "\\": "\\"}.get(nxt, nxt))
                i += 2
            elif ch == '"':
                yield "".join(out)
                i += 1
                break
            else:
                out.append(ch)
                i += 1


def dictionary_keys() -> tuple[set[str], list[str]]:
    keys: set[str] = set()
    values: dict[str, str] = {}
    duplicates: list[str] = []
    for path in sorted(LOCALIZATION.glob("*.cs")):
        text = path.read_text()
        file_keys: list[str] = []
        for match in re.finditer(
                r'^\s*\["((?:[^"\\]|\\.)*)"\]\s*=\s*"((?:[^"\\]|\\.)*)"',
                text, re.M):
            key = match.group(1).replace('\\"', '"').replace("\\n", "\n").replace("\\\\", "\\")
            value = match.group(2).replace('\\"', '"').replace("\\n", "\n").replace("\\\\", "\\")
            file_keys.append(key)
            if key in values and values[key] != value and path.name != "Localization.cs":
                duplicates.append(f"conflicting translation for {key!r}")
            values.setdefault(key, value)
            keys.add(key)
        duplicates.extend(key for key in set(file_keys) if file_keys.count(key) > 1)
    return keys, sorted(set(duplicates))


def main() -> int:
    keys, duplicates = dictionary_keys()
    errors: list[str] = []
    for duplicate in duplicates:
        errors.append(f"duplicate dictionary key: {duplicate!r}")

    xaml_files = 0
    for project in UI_PROJECTS:
        for path in sorted(project.rglob("*.axaml")):
            if "/obj/" in str(path) or "/bin/" in str(path):
                continue
            xaml_files += 1
            text = path.read_text()
            for format_match in re.finditer(r"StringFormat='([^']*)'", text):
                value = format_match.group(1)
                if re.search(r"[A-Za-zÄÖÜäöüß]{2,}", value) and not re.match(r"^\{?\{?0:[A-Za-z0-9]+\}?\}?$", value):
                    errors.append(f"{path.name}: localize StringFormat instead of embedding text: {value!r}")
            for tag_match in re.finditer(r"<[^!?/][^>]*>", text, re.S):
                tag = tag_match.group(0)
                marked = "loc:AppLocalization.Translate=" in tag
                for attr in ATTRS:
                    for match in re.finditer(r'(?<![\w:.-])' + re.escape(attr) + r'="([^"]*)"', tag):
                        value = html.unescape(match.group(1))
                        if not value.strip() or value.startswith("{") or value.startswith("#"):
                            continue
                        allowed = value in ALLOWED_STATIC or any(
                            pattern.match(value) for pattern in ALLOWED_STATIC_PATTERNS)
                        if value in keys and not marked:
                            errors.append(f"{path.name}: missing translation marker on {attr}={value!r}")
                        if attr in ("AutomationProperties.Name", "ToolTip.Tip"):
                            if value not in keys:
                                errors.append(f"{path.name}: untranslated {attr}: {value!r}")
                        elif not allowed and value not in keys:
                            errors.append(f"{path.name}: missing dictionary entry for {attr}={value!r}")
                        if GERMAN.search(value) and value not in keys:
                            errors.append(f"{path.name}: German literal missing dictionary entry: {attr}={value!r}")

    for project in UI_PROJECTS:
        for path in sorted(project.rglob("*.cs")):
            if "/obj/" in str(path) or "/bin/" in str(path) or path.parent == LOCALIZATION:
                continue
            for line_no, line in enumerate(path.read_text().splitlines(), 1):
                if any(marker in line for marker in CSHARP_EXCLUDE_MARKERS):
                    continue
                for value in csharp_strings(line):
                    if value in keys or value in ALLOWED_CSHARP:
                        continue
                    if GERMAN.search(value) or GERMAN_WORD_HINTS.search(value):
                        errors.append(
                            f"{path.name}:{line_no}: German literal missing dictionary entry: {value!r}")

    if errors:
        print("Localization check failed:")
        for error in errors:
            print(f"  - {error}")
        return 1
    print(f"Localization check passed: {len(keys)} dictionary keys, "
          f"{xaml_files} XAML files checked.")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
