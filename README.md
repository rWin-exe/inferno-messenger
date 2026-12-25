<p align="center">
  <strong>English</strong> · <a href="README.de.md">Deutsch</a>
</p>

<p align="center">
  <img src="docs/inferno-logo.png" width="144" alt="Inferno logo" />
</p>

<h1 align="center">Inferno</h1>

<p align="center">
  <strong>Your server. Your crew. Nobody listens in.</strong><br/>
  Self-hosted messenger for voice and chat – for groups of friends, gaming crews and clans.
</p>

<p align="center">
  <img alt=".NET 10" src="https://img.shields.io/badge/.NET-10.0-512BD4?style=flat-square&logo=dotnet&logoColor=white" />
  <img alt="Avalonia 12.2" src="https://img.shields.io/badge/Avalonia-12.2-8B44AC?style=flat-square" />
  <img alt="Voice: Opus 48 kHz" src="https://img.shields.io/badge/Voice-Opus%2048%20kHz-F2A65A?style=flat-square" />
  <img alt="Platforms: Linux, Windows, macOS, Android, iOS" src="https://img.shields.io/badge/Platforms-Linux%20%C2%B7%20Windows%20%C2%B7%20macOS%20%C2%B7%20Android%20%C2%B7%20iOS-3B4252?style=flat-square" />
  <img alt="License: MPL 2.0" src="https://img.shields.io/badge/License-MPL_2.0-6EE7A8?style=flat-square" />
</p>

<p align="center">
  <a href="#quick-start">Quick start</a> ·
  <a href="#platforms-and-download">Download</a> ·
  <a href="#features">Features</a> ·
  <a href="#running-a-server">Running a server</a> ·
  <a href="#security">Security</a> ·
  <a href="docs/README.md">Documentation</a> ·
  <a href="CHANGELOG.md">Changelog</a>
</p>

> [!NOTE]
> **Pre-release:** Inferno is under development. Releases carry `0.x` version
> numbers and are not meant to be stable production versions yet. This README
> describes the state of `main`; what has been added since the last release is
> listed in the [CHANGELOG](CHANGELOG.md) under “Unveröffentlicht”
> (unreleased).
>
> The changelog and the documentation under `docs/` are in German so far. The
> app itself is available in English and German.

Inferno is not another server construction kit: **every room is chat and voice
at once.** You come in, see who is there and start talking – without separate
text and voice channels, a jungle of roles or seven clicks to the microphone.

Your crew runs the server itself – as a console program, systemd service or
Docker container on a machine of your own. There are apps for Linux, Windows,
macOS, Android and iOS. Whispers, private rooms, voice and screen sharing are
end-to-end encrypted: the server can neither read along nor listen in.

![Inferno: a room with chat and voice](docs/screenshots/voice.png)

## Why Inferno?

- **Voice first:** Opus with 20 ms frames over a lean UDP relay on your own
  server, a jitter buffer that bridges short packet loss, and push-to-talk –
  on Windows, Linux (X11) and Android (volume key) also globally, while a game
  is in the foreground.
- **One room for chat and voice:** no back and forth between text and voice
  channels.
- **Private stays private:** whispers and private rooms are always end-to-end
  encrypted, including attachments and reactions; voice and screen sharing are
  in every room. Public rooms are not end-to-end encrypted, every member of
  the server can read them – the app shows that.
- **Moderation that protects:** roles, mute, kick and ban are enforced by the
  server, not just by the app.
- **Your server:** no cloud, no tracking, no ads. All data sits in a SQLite
  database on your machine.

## Features

### Chat

- Rooms and whispers (1:1) with history, live delivery, typing indicator,
  editing and deleting
- Replies with preview, quotes, eight emoji reactions, a full emoji picker
  with skin tones, drafts per conversation
- Attachments: by default up to 8 files per message and 25 MB per file
  (configurable), via file picker, drag & drop or clipboard, with image
  preview
- Private rooms with an invitation code or a direct invitation, a member list
  and code rotation; whoever joins with the code can read along immediately,
  and anyone the server adds without the code gets nothing (only the owner's
  app knows the code, and it signs the member list)
- Contacts with online status; read positions and unread counters are synced
  between the devices of an account
- Search in the history; results open the message in context. Public rooms are
  searched by the server, whispers and private rooms by the app on the device,
  without the search term leaving it
- Messages that did not get through because of a dropped connection can be
  sent again

### Voice and screen

- Opus 48 kHz with 20 ms frames, relayed by the server – no port forwarding
  needed on the clients
- Voice activation or push-to-talk, volume per speaker, level and speaking
  indicators; mute and deafen are visible to everyone taking part
- Automatic reconnect, live diagnostics (RTT, packet loss, jitter), a local
  latency test and optional monitoring of your own microphone
- Switching to a second device: when the same account joins elsewhere, the new
  device takes over the session
- **Calls are always end-to-end encrypted** with rotating group keys and a
  voice safety number; if someone is missing the key, everyone in the room
  sees it
- **Screen sharing** during a call, end-to-end encrypted, at 5, 10 or 15 fps:
  the whole screen or a single window on Windows and Linux/X11 (requires
  FFmpeg), also on Android and – as long as the app is in the foreground – on
  iOS

### Security and privacy

- HTTPS only: TLS with an automatically generated certificate and pinning of
  the server key; the client accepts a self-signed key only from an invitation
  or after asking with the fingerprint. Certificates of a public CA are
  recognised, also after a renewal
- Argon2id passwords, short-lived access tokens and rotating refresh tokens
  with theft detection
- Optional two-factor sign-in (TOTP with recovery codes) and passkeys
  (WebAuthn)
- End-to-end encryption with device keys, safety numbers and device
  revocation; every key handover uses ECDH P-256 and ML-KEM-768 together
  (protection against later decryption by quantum computers), the account
  identity signs with ECDSA P-256 and ML-DSA-65
- Account vault: every confirmed device reads the full history; a recovery key
  brings the account to a new device when no old one is left
- Attachments encrypted on the server (AES-256-GCM), optional ClamAV scan
- Rate limits per address, account and connection

More on this under [Security](#security).

### Administration and moderation

- The first account needs the setup code from the server log and becomes
  administrator; after that, registration is only possible with an invitation
  (can be changed)
- Roles administrator, moderator and member; mute, kick, ban and an audit log
  with reason and expiry
- Create and delete rooms, invitations with expiry and usage limit (one line
  to paste or a QR code with address, server key and code), password reset for
  members
- Database backups while the server is running (daily by default), optional
  retention periods for messages
- Security notices to all devices of an account, for example on a new sign-in
  or a new passkey; they stay until a device has dealt with them
- “Devices and sign-ins”: all devices and sign-ins of an account in one list;
  “Remove” signs a device out immediately and revokes its keys

### Usability

- Dark, light or system, five accent colours, three font sizes
- German and English interface
- Keyboard shortcuts, context menus, favourites, rooms and conversations that
  can be muted, “mark all as read”
- System notifications that open the conversation on click (Linux and Windows;
  macOS with `terminal-notifier`), a notification centre in the app, tray mode
  during a voice call
- Accessibility: visible keyboard focus, screen reader names, reduced motion

## Platforms and download

Ready-made packages are available under
[GitHub Releases](https://github.com/rWin-exe/inferno-messenger/releases). The
desktop and server archives are self-contained and need no .NET installation;
next to each file there is a `.sha256` checksum.

| Platform | Client | Server | Package in the release |
| --- | --- | --- | --- |
| Linux x64 | Desktop | ✓ | `.tar.gz` |
| Windows x64 | Desktop | ✓ | `.zip` |
| macOS (Apple Silicon and Intel) | Desktop (`Inferno.app`), not signed | ✓ | `.tar.gz` |
| FreeBSD x64 | – | experimental | `.tar.gz` |
| Android 7.0 or later | App | – | `.apk` |
| iOS 15 or later | App, unsigned | – | `.ipa` for AltStore |

- **Android:** the APK is part of the release; how to build it yourself is
  described in [docs/ANDROID.md](docs/ANDROID.md).
- **iOS:** the IPA can be installed with AltStore, see
  [docs/IOS.md](docs/IOS.md) and [docs/ALTSTORE.md](docs/ALTSTORE.md). The
  latter also has the address of the AltStore source
  ([`altstore/source.json`](altstore/source.json)).

## Screenshots

The screenshots show the German interface.

| Sign-in | Whisper, verified |
| --- | --- |
| ![Sign-in](docs/screenshots/login.png) | ![Whisper with a verified contact](docs/screenshots/whisper.png) |

| Private room | Sharing a screen, watching on the phone |
| --- | --- |
| ![Private room with encrypted messages](docs/screenshots/private-room.png) | ![Anna shares her screen, Bert watches on the phone](docs/screenshots/screen-share.png) |

**On the phone**

| Welcome | Chats | Conversation | Settings |
| --- | --- | --- | --- |
| ![Welcome page of the phone app](docs/screenshots/mobile-welcome.png) | ![Chat list with rooms and whispers](docs/screenshots/mobile-chats.png) | ![Conversation in a private room with an image](docs/screenshots/mobile-chat.png) | ![Settings as a list](docs/screenshots/mobile-settings.png) |

<details>
<summary><strong>More screenshots</strong></summary>

| Comparing the safety number | Confirming a new device |
| --- | --- |
| ![Safety number with QR code](docs/screenshots/safety-number.png) | ![Confirming a new device with a numeric code](docs/screenshots/device-confirm.png) |

| Creating a private room | Managing a private room |
| --- | --- |
| ![Room code of a new private room](docs/screenshots/room-code.png) | ![Members and access of a private room](docs/screenshots/private-room-manage.png) |

| Invitation with QR code | Recovery key |
| --- | --- |
| ![Invitation with QR code](docs/screenshots/invite.png) | ![Recovery key after registration](docs/screenshots/recovery-key.png) |

| Server management with server health | Settings |
| --- | --- |
| ![Server management](docs/screenshots/admin.png) | ![Settings: appearance](docs/screenshots/settings.png) |

| Light design | Image preview |
| --- | --- |
| ![Light design](docs/screenshots/light.png) | ![Image preview of an encrypted attachment](docs/screenshots/attachment-preview.png) |

| Setting up screen sharing | Keyboard shortcuts (F1) |
| --- | --- |
| ![Setting up screen sharing](docs/screenshots/screen-share-setup.png) | ![Overview of the keyboard shortcuts](docs/screenshots/shortcuts.png) |

| Watching a screen on the phone | |
| --- | --- |
| ![Shared screen on the phone](docs/screenshots/mobile-screen-share.png) | |

</details>

## Quick start

### Running from source

**Requirements:** .NET 10 SDK (10.0.111 or later, see `global.json`) with the
ASP.NET Core Runtime, a microphone and an output device; on Linux ALSA,
PulseAudio or PipeWire.

```bash
dotnet restore Inferno.slnx

# Terminal 1 – server
dotnet run --project src/Inferno.Server

# Terminal 2 – desktop client
dotnet run --project src/Inferno.Client
```

By default the server listens on:

| Purpose | Address |
| --- | --- |
| HTTPS for clients (also in the LAN) | `https://0.0.0.0:5443` |
| HTTP, local only, e.g. for a reverse proxy | `http://127.0.0.1:5080` |
| Voice | `0.0.0.0:5444/udp` |

### First steps

1. On its first start the server creates a self-signed TLS certificate and
   writes the key code of its public key to the log (“Server key code”, eight
   groups of four). It renews the certificate itself before it expires, with
   the same key. As long as there is no account, the log also has a setup code
   (“Setup code for the first account”), a new one on every start; it is in
   `setup-code.txt` in the data directory as well.
2. On the first connection the client shows the server address and the
   fingerprint and asks once: **Trust** or **Cancel**. If the fingerprint
   matches the one in the log, trust it. Inferno then pins the key of this
   server; the fingerprint is shown in the settings under **Connection**. A
   certificate of a public CA (e.g. Let's Encrypt) is accepted without this
   question.
3. The client recognises a fresh server and switches to registration with the
   field **SETUP CODE**. Whoever enters the code from the log creates the
   first account: **it becomes the administrator.** After that, registration
   is only possible with an invitation. Admins create invitations and rooms
   with the crown at the top left.
4. For access from the LAN, open the firewall – TCP `5443` (HTTPS and SignalR)
   and UDP `5444` (voice) – and enter `https://<server-ip>:5443` in the
   client. The client connects over HTTPS only.
5. Invite more members: in the server management under **Invites**, choose
   **Create invitation**, then **Copy invitation** and send the line
   (`INFERNO:J:…`). Pasted into the server field of the sign-in page, it fills
   in address, server key and invitation code; the question about trust is
   skipped. The line is also a link: a click on it (where the program shows it
   as a link) or the QR code, scanned with the phone's camera, opens Inferno
   with everything filled in. You then create the account yourself; if you are
   already signed in, the app tells you whether the invitation belongs to your
   server or whether you have to sign out first. The Android app can also scan
   the QR code itself.

## Running a server

**Self-contained packages** for Linux, Windows and macOS:

```bash
./scripts/publish.sh                          # version from Directory.Build.props
./bin/publish/linux-x64/server/Inferno.Server # start the server, no .NET installation needed
```

On Windows use `.\scripts\publish.ps1` and then
`.\bin\publish\win-x64\server\Inferno.Server.exe`.

**Docker** (Dockerfile and Compose file are included):

```bash
docker compose up -d --build
```

The container runs as the non-root user `app` (UID 1654) with a health check,
listens on TCP `5443` and UDP `5444` and keeps database, certificates and keys
in the volume `inferno-data`. Bind mounts must belong to UID 1654. The image
is not built in CI, and the current state has not been tested in a container
(see [docs/OPEN-ITEMS.md](docs/OPEN-ITEMS.md#hardware-docker-und-freebsd)).

**Set the public address before the first start:** if clients reach the server
by a DNS name or a fixed IP, it belongs in the certificate:

```yaml
environment:
  Inferno__PublicHost: "inferno.example.com"   # or e.g. 192.168.1.50
```

**Important settings** in `src/Inferno.Server/appsettings.json` or as an
environment variable with the prefix `Inferno__`:

| Key | Default | Meaning |
| --- | --- | --- |
| `Inferno:Name` | `Inferno` | Display name of the server |
| `Inferno:Motd` | Welcome text | Message of the day for the clients |
| `Inferno:DataDirectory` | `data` | Database, keys, certificates, logs |
| `Inferno:PublicHost` | – | DNS name or IP for certificate and display |
| `Inferno:Http:Port` / `BindAddress` | `5080` / `127.0.0.1` | HTTP for reverse proxy and debugging |
| `Inferno:Https:Enabled` / `Port` | `true` / `5443` | Automatic TLS |
| `Inferno:Voice:Port` | `5444` | UDP port for voice |
| `Inferno:Voice:MaxUsersPerChannel` | `32` | Participants per voice room |
| `Inferno:Auth:AccessTokenMinutes` | `15` | Lifetime of access tokens |
| `Inferno:Auth:RefreshTokenDays` | `30` | Lifetime of refresh tokens |
| `Inferno:Registration:Open` | `false` | Allow registration without an invitation |

All settings are described in [docs/CONFIGURATION.md](docs/CONFIGURATION.md).
The server can also create a first administrator from environment variables;
there is no setup code then:

```bash
INFERNO_ADMIN_USERNAME=admin \
INFERNO_ADMIN_PASSWORD='a-very-long-password' \
dotnet run --project src/Inferno.Server
```

**Read on (in German):**
[Self-hosting for beginners](docs/SELF-HOSTING.md) (VPS, systemd, firewall,
backup, TLS) ·
[Deployment](docs/DEPLOYMENT.md) (reverse proxy, certificates, backups,
updates) ·
[Installers and Linux packages](docs/PACKAGING.md)

## Security

- **Transport:** HTTPS only, TLS 1.2/1.3 with an automatically generated and
  renewed certificate and key pinning (SHA-256) in the client. The client
  accepts a key without a valid chain only from an invitation or after you
  have confirmed its fingerprint; real CA certificates work best through a
  reverse proxy.
- **Passwords:** Argon2id (64 MiB, 3 iterations, 4 threads) with a random salt
  and constant-time comparison.
- **Sessions:** access tokens for 15 minutes, rotating refresh tokens for 30
  days, stored only as a hash. If a refresh token is reused, the server
  revokes all sessions and access tokens of the account and closes its
  real-time connections.
- **Passkeys:** the confirmation in the browser releases the session only in
  exchange for a six-digit code that is entered in the app that started it. A
  forwarded sign-in link is not enough for an attacker.
- **Rate limits:** sign-in per address (IPv6 per /64) and per account name (10
  failed attempts in 15 minutes; networks the account has signed in from
  before are exempt); chat, typing, read positions and voice keys per
  connection; connection attempts per account.
- **Data on the server:** data directory `0700`, keys and certificates `0600`
  (Unix). Attachments are stored AES-256-GCM encrypted under
  `<DataDirectory>/attachments`; the key under
  `<DataDirectory>/secrets/attachments.key` belongs in the backup.
- **Files:** access only for members of the conversation, SHA-256 integrity
  check, delivery as a download; uploads that were never sent are deleted
  after 24 hours. A malware scan is optional (ClamAV).
- **End-to-end encryption:** always on for whispers and private rooms
  including attachments; the text of public rooms is open and labelled as
  such. Every device creates P-256 keys (ECDH and ECDSA) and an ML-KEM-768 key
  locally. Messages are encrypted with AES-256-GCM under a sender key that
  every receiving device gets once, wrapped with ECDH P-256 and ML-KEM-768
  together. The server only sees signed envelopes and metadata; safety numbers
  can be compared outside the messenger.
- **Voice:** always end-to-end encrypted. Every frame is encrypted with the
  key of the call, which a participant hands to each device in the room
  individually (ECDH P-256 and ML-KEM-768 together) and renews every two
  minutes. The outer layer is AES-256-GCM with a separate key per voice
  session, an authenticated header (including the direction) and replay
  protection. The relay server only sees ciphertext and metadata. Whoever has
  no key hears nothing and cannot be heard, and everyone in the room sees
  that.

What Inferno deliberately does not protect – such as metadata like read
positions, or who writes or reacts when – is documented together with the full
threat model in [docs/SECURITY.md](docs/SECURITY.md) (in German). Please report
security vulnerabilities confidentially, see [SECURITY.md](SECURITY.md).

## Architecture

```text
┌─────────────────────────────┐      HTTPS / SignalR      ┌──────────────────────────┐
│ Inferno.Client (Avalonia)   │ ────────────────────────▶ │ Inferno.Server (headless)│
│  MVVM · Audio · Opus        │                           │  ASP.NET Core · SignalR  │
│  SignalR · UDP voice        │ ◀─────── UDP voice ─────▶ │  EF Core · SQLite        │
└─────────────────────────────┘                           │  Voice relay             │
                                                          └──────────────────────────┘
```

| Path | Contents |
| --- | --- |
| `src/Inferno.Server` | Headless server: minimal APIs, SignalR hub, sign-in, administration, EF Core with SQLite, UDP voice relay |
| `src/Inferno.Client` | Desktop client with Avalonia: MVVM, audio via SoundFlow/miniaudio, Opus (Concentus), SignalR, global hotkeys |
| `src/Inferno.Client.Mobile` | Shared interface of the Android and iOS app |
| `src/Inferno.Client.Android`, `src/Inferno.Client.iOS` | Platform layer of the two mobile apps |
| `src/Inferno.Shared` | Shared contracts, SignalR names, voice packet format and validation |
| `tests/Inferno.Tests` | Unit tests |
| `tests/Inferno.IntegrationTests` | Integration tests against a real server in the same process (HTTP, SignalR, UDP voice) |
| `tests/Inferno.Client.Mobile.BuildCheck` | Compiles the mobile interface without the Android or iOS workload |
| `deploy/` | Sample configuration, systemd unit, Caddy template |
| `scripts/` | Publish, packaging and build scripts, localization check |
| `docs/` | Documentation, see [docs/README.md](docs/README.md) |
| `website/` | Static project website |
| `altstore/` | AltStore source for the iOS app |

Details: [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) and
[docs/VOICE.md](docs/VOICE.md) (in German).

## Development

```bash
dotnet build Inferno.slnx

# Unit tests
dotnet test tests/Inferno.Tests/Inferno.Tests.csproj

# Integration tests against a real server in the same process
dotnet test tests/Inferno.IntegrationTests/Inferno.IntegrationTests.csproj

# Static checks
python3 scripts/check-localization.py
dotnet format whitespace Inferno.slnx --verify-no-changes
dotnet list Inferno.slnx package --vulnerable --include-transitive
```

Both test suites need the ASP.NET Core Runtime, not just
`Microsoft.NETCore.App`.

- In development mode the server data is in `src/Inferno.Server/data-dev/`
  (excluded in `.gitignore`).
- The client respects `INFERNO_CONFIG_DIR`, for example for portable tests,
  and writes diagnostics to `<configuration directory>/logs/client-*.log`.
- Database: until 1.0 there is exactly one EF migration (`Initial`); when the
  schema changes, it is generated anew, see
  [docs/DEVELOPMENT.md](docs/DEVELOPMENT.md#kein-rückwärtsblick-bis-10).
- The screenshots in `docs/screenshots/` come from the real desktop app
  (Linux) with a demo server. The phone images show the interface of the phone
  app at phone size, taken on Linux instead of a device; the phone's status
  bar and system font are therefore missing.
- The windows can be resized freely; the chat window needs at least
  1060 × 680 pixels.

More in [docs/DEVELOPMENT.md](docs/DEVELOPMENT.md) (in German).

## Status and known limitations

- **Pre-release:** the desktop builds for Windows and macOS are not
  code-signed, the iOS app is unsigned. Native tests on Windows and macOS and
  of the iOS app on real hardware are still to be done.
- **One server node:** Inferno runs on a single server. Multiple nodes are
  deferred for now ([ADR-001](docs/ADR-001-multi-node-deferred.md)); a lock on
  the data directory prevents accidental parallel starts.
- **Whispers, private rooms and voice are end-to-end encrypted**, the text of
  public rooms is not. Encrypted messages are only searched by the app on the
  device; only their author can edit them. Only someone whose device is
  confirmed can talk in voice; if someone is missing the key, everyone in the
  room sees it. Reactions in whispers and private rooms are encrypted: the
  server knows who reacted, not with what. Read positions and other metadata
  are not end-to-end encrypted.
- **Screen sharing:** only in the voice of the room, 5–15 fps, requires FFmpeg
  on the desktop, not on Wayland and not on the macOS desktop.
- **Replies** refer to exactly one message; there are no threads.
- **Language:** switching between German and English takes effect after a
  restart; user content is not translated.

What comes next and what is deliberately left open:
[docs/OPEN-ITEMS.md](docs/OPEN-ITEMS.md) (in German).

## Documentation

The documentation is in German so far. An overview of all documents is in
[docs/README.md](docs/README.md).

| Topic | Documents |
| --- | --- |
| Running a server | [Self-hosting for beginners](docs/SELF-HOSTING.md) · [Deployment](docs/DEPLOYMENT.md) · [Configuration](docs/CONFIGURATION.md) · [Installers and packages](docs/PACKAGING.md) |
| Technology | [Architecture](docs/ARCHITECTURE.md) · [Security and threat model](docs/SECURITY.md) · [Voice](docs/VOICE.md) · [Screen sharing](docs/SCREENSHARE.md) |
| Mobile apps | [Android](docs/ANDROID.md) · [iOS](docs/IOS.md) · [iOS IPA and AltStore](docs/ALTSTORE.md) |
| Development | [Development and tests](docs/DEVELOPMENT.md) · [Open items](docs/OPEN-ITEMS.md) · [Decisions (ADR)](docs/ADR-001-multi-node-deferred.md) |
| Project | [Changelog](CHANGELOG.md) · [Reporting vulnerabilities](SECURITY.md) · [Third-party licenses](THIRD-PARTY-NOTICES.md) |

## Website

The static project website is in [`website/`](website/): features, voice path,
architecture, security, screenshots, quick start, FAQ as well as privacy policy
and legal notice (in German). To view it locally:

```bash
cd website
python3 -m http.server 8765
```

Notes on publishing it are in [`website/README.md`](website/README.md).

## License

Inferno is licensed under the **Mozilla Public License 2.0**, see
[LICENSE](LICENSE). In short: you may use, change and share Inferno, also
together with your own code under a different license. Files of Inferno stay
under the MPL 2.0, even when changed; if you pass them on, their source code
has to be available. The license text is what counts.

> This Source Code Form is subject to the terms of the Mozilla Public
> License, v. 2.0. If a copy of the MPL was not distributed with this
> file, You can obtain one at https://mozilla.org/MPL/2.0/.

This notice applies to all source files of the project. Third-party
components, fonts and icons are excluded; their licenses are listed in
[THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).
