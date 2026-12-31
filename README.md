<p align="center">
  <img src="frontend/src/assets/RetroArr-Logo.png" alt="RetroArr" width="600" />
</p>

<p align="center">
  <strong>Self-hosted game library manager for PC and retro consoles.</strong>
</p>

<p align="center">
  <a href="https://RetroArr.app"><img src="https://img.shields.io/badge/Website-RetroArr.app-6366f1?style=flat-square" alt="Website" /></a>
  <a href="https://opensource.org/licenses/MIT"><img src="https://img.shields.io/badge/License-MIT-yellow.svg?style=flat-square" alt="License" /></a>
  <a href="https://github.com/RiDDiX/RetroArr/pkgs/container/retroarr"><img src="https://img.shields.io/badge/Docker-amd64%20%2F%20arm64-2496ed?style=flat-square&logo=docker&logoColor=white" alt="Docker" /></a>
  <a href="https://github.com/RiDDiX/RetroArr/releases"><img src="https://img.shields.io/badge/Downloads-Releases-green?style=flat-square&logo=github" alt="Releases" /></a>
</p>

---

Think Radarr/Sonarr, but for video games. RetroArr scans your library, fetches metadata, organizes files, searches indexers, and automates downloads across PC, retro consoles, handhelds, and arcade platforms. One tool, one UI.

## Support

RetroArr is free and open source. If you enjoy it, a donation helps to keep it going. Every bit counts, thank you!

[![GitHub Sponsors](https://img.shields.io/badge/GitHub-Sponsors-db61a2?style=for-the-badge&logo=githubsponsors&logoColor=white)](https://github.com/sponsors/RiDDiX)
[![PayPal](https://img.shields.io/badge/PayPal-Donate-0070ba?style=for-the-badge&logo=paypal&logoColor=white)](https://www.paypal.me/RiDDiX93)
[![Ko-fi](https://img.shields.io/badge/Ko--fi-Buy%20me%20a%20coffee-ff5e5b?style=for-the-badge&logo=ko-fi&logoColor=white)](https://ko-fi.com/riddix)

## Quick Start

```yaml
# docker-compose.yml
services:
  retroarr:
    image: ghcr.io/riddix/retroarr:latest
    container_name: retroarr
    ports:
      - "2727:2727"      # HTTP
      - "2728:2728"      # HTTPS (optional, self-signed cert)
    volumes:
      - ./config:/app/config
      - /your/games/path:/media
      - ./savestates:/app/savestates
    environment:
      - PUID=1000
      - PGID=1000
      - RETROARR_HTTPS_PORT=2728   # remove to disable HTTPS
    restart: unless-stopped
```

```bash
docker compose up -d
```

Open `http://your-ip:2727` (or `https://your-ip:2728`), then **Settings → Metadata** and paste your [IGDB credentials](https://api-docs.igdb.com/#getting-started) (free, Twitch dev account).

## HTTP or HTTPS?

Both are served by the same container. Pick what fits your setup:

- **HTTP on `:2727`**: fine for localhost, or when you already have a reverse proxy (SWAG, Traefik, Caddy, nginx) handling TLS
- **HTTPS on `:2728`**: auto-generated self-signed cert on first start, stored in `config/certs/retroarr.pfx`. Required for threaded emulator cores (PSP, NDS, N64, Saturn, 3DO) when you access the UI from a LAN IP, because browsers only expose `SharedArrayBuffer` on secure origins

If you only plan to proxy through SWAG with a real cert, drop the `2728` line from `ports:` and the `RETROARR_HTTPS_PORT` env var.

## Features

**Library & scanning**
- Identifies files across **170 platforms** from `PlatformDefinitions.cs`: PC, every PlayStation, every Xbox, Nintendo NES through Switch 2, Sega from SG-1000 to Dreamcast, Atari, NEC, Arcade (MAME, FBNeo, CPS, Neo Geo), ScummVM, DOSBox, plus a pile of obscure handhelds and 8-bit computers
- Metadata from **IGDB** (primary), **ScreenScraper** (retro and arcade fallback), **Steam**, and **GOG**
- PlayStation serial extraction (SCES/SCUS/SLUS/SLES/CUSA/PPSA/…) so the title gets cleaned and metadata finds the right entry
- Nintendo Switch Title ID parsing (base vs patch vs DLC via bit flags)
- Region, language and revision tags parsed from filenames
- Multi-file games: `.cue` + `.bin`, `.m3u` for multi-disc, `.gdi` tracks, folder-based PS3/Wii U, `.chd`, `.nsz`/`.xcz`, `.nup`. `.zip` and `.7z` archives count as games on every console, handheld, and arcade platform
- Rescan heals wrong platforms by re-reading the path, deduplicates after folder moves

**Downloads & indexers**
- Indexer backends: **Prowlarr**, **Jackett**, **Hydra Launcher**
- Download clients: **qBittorrent**, **Transmission**, **Deluge**, **SABnzbd**, **NZBGet**
- Search categories per platform by default, or your own Newznab selection for the manual release search (Settings → Indexers)
- GOG games you own show up in the release search and download straight from GOG
- A download your client reports as failed is marked as failed, and the monitor doesn't grab that release again for 7 days
- Post-download handler picks the right platform folder, renames, attaches patches/DLC to the right game
- Monitoring (Sonarr/Radarr-style): flag a game — or a whole platform — as monitored, and a background sweep searches your indexers on a schedule and can auto-grab the best-scoring release. Clickable monitor markers sit on the library cards and the game detail page; the platform toggle bulk-applies to every game and sets the default for newly scanned ones

**Collections**
- Group games into collections, from the library or a game's own page. A collection is also what you send to a handheld, see below

**Android handhelds**
- The **RetroArr Sync** app downloads the games of the collections you assign into your normal emulator folders, to play offline. Pair it with a one-time code under Settings → Devices
- Checks every download by SHA-256 and goes on where it stopped. Keeps multi-disc games together, never overwrites a file of yours without asking, and never deletes a game
- Uses internal storage and SD card side by side: a new game goes where more space is free. Finished downloads are moved into place instead of copied
- Android 8.0 or newer, over HTTPS. The APK is in the [releases](https://github.com/RiDDiX/RetroArr/releases). See [Device Sync](docs/DEVICE_SYNC.md)

**LanCache**
- Point RetroArr at your [LanCache](https://lancache.net/) under Settings → LanCache; it checks reachability via the cache heartbeat and reconciles your Steam library against it
- Warm the cache with the bundled prefill tools for **Steam**, **Battle.net** and **Epic** ([tpill90](https://github.com/tpill90)'s `*-lancache-prefill`), driven from the UI with a live log. See [LanCache & Prefill](docs/LANCACHE_PREFILL.md)

**Launching**
- Steam and GOG launch directly through their clients when the game is installed there
- Native executable discovery for installed PC games
- Linux: Proton/Wine auto-detection, per-game runner override, Lutris config export, Steam shortcut export, `.desktop` file generation
- macOS: opens via `/usr/bin/open`, delegates to Whisky/CrossOver when present

**Emulation**
- Browser-based retro emulation via [EmulatorJS](https://emulatorjs.org/) with 23 cores wired up: NES, SNES, N64, GB, GBC, GBA, NDS, VB, Genesis, Master System, Game Gear, Saturn, 32X, Sega CD, PS1, PSP, Atari 2600/5200/7800/Lynx/Jaguar, Arcade, PCEngine
- BIOS drop folder at `/app/config/bios`, whitelisted filenames served to EmulatorJS on demand
- Save states: 8 slots per game, upload/download/delete from the UI, stored in `/app/savestates`

**UI & integrations**
- Retro-themed interface with CRT boot animation, platform-accent color tinting, keyboard d-pad navigation
- 7 UI languages (English, German, Spanish, French, Russian, Chinese, Japanese)
- Plugin system: process-isolated, language-agnostic, with circuit breaker and JSON stdin/stdout
- Webhook notifications (Discord-compatible) with in-UI test button
- Nintendo Switch USB transfer via DBI protocol (Python helper ships with the container)
- Real-time scan / download / health status over SignalR, with a LIVE badge in the sidebar

**Storage & deployment**
- Database: **SQLite** (default), **PostgreSQL**, or **MariaDB**. Migration between them is a guided flow in Settings → Database
- Optional **Redis** cache
- Structured logging, per-feature log files, rotation, one-click diagnostics export
- Docker image runs as non-root, has a `HEALTHCHECK`, works on `amd64` + `arm64`

**Security**
- Every stored credential (IGDB, ScreenScraper, download clients, Steam, Prowlarr, Jackett, GOG) encrypted with ASP.NET Data Protection. Plaintext values from older installs get migrated on first save
- API key gate: everything needs `X-Api-Key`, except in the desktop app, where requests that really come from the same machine (loopback socket peer, a `localhost`/loopback `Host` and `Origin`, no proxy headers, not a cross-site browser request) are unauthenticated. Headless and Docker installs never treat a request as local, so a reverse proxy on the same host can't open the API; the UI asks for the key, which is in `apikey.json` in the config folder (path printed at startup). Key is shown and rotatable in Settings → API access
- EmulatorJS static assets and the `/emulator/player` page are exempt from auth, since browsers can't attach API keys to `<script src>` or iframe loads. ROMs, local media and file downloads use short-lived signed links instead of the API key, and rotating the key revokes them
- Without a key, `/api/v3/system/status` (the Docker healthcheck) only answers `{"status":"ok"}`
- Paired devices use their own token on `/api/v3/sync/v1/` instead of the API key. Rotating the key does not end their access; revoke it under Settings → Devices

Deeper reads: [Linux Gaming](docs/LINUX_GAMING.md) · [Plugins](docs/PLUGIN_GUIDE.md) · [Scanner Logic](docs/SCANNING_LOGIC.md) · [Updates & DLC](docs/UPDATES_DLC_GUIDE.md) · [Launcher Specs](docs/LAUNCHER_SPECS.md) · [Installer Logic](docs/INSTALLER_LOGIC.md) · [LanCache & Prefill](docs/LANCACHE_PREFILL.md) · [Device Sync](docs/DEVICE_SYNC.md)

## Installation

### Docker (recommended)

See [Quick Start](#quick-start). HTTP on **2727**, optional HTTPS on **2728**.

<details>
<summary><strong>CasaOS</strong></summary>

**App Store → Custom Install → Import**, then paste:

```yaml
services:
  RetroArr:
    image: ghcr.io/riddix/retroarr:latest
    container_name: RetroArr
    network_mode: bridge
    ports:
      - "2727:2727"
      - "2728:2728"
    volumes:
      - /DATA/AppData/RetroArr/config:/app/config
      - /DATA/Media:/media
      - /DATA/AppData/RetroArr/savestates:/app/savestates
    environment:
      - DOTNET_RUNNING_IN_CONTAINER=true
      - RETROARR_HTTPS_PORT=2728
      - PUID=1000
      - PGID=1000
    restart: unless-stopped

x-casaos:
  architectures: [amd64, arm64]
  main: RetroArr
  icon: https://raw.githubusercontent.com/RiDDiX/RetroArr/main/frontend/src/assets/app_logo.png
  title:
    en_us: RetroArr
```

</details>

<details>
<summary><strong>Synology / NAS</strong></summary>

**Container Manager → Project → Create**, import the compose template from [`_synology/docker-compose.yml`](_synology/docker-compose.yml), adjust paths, done.

</details>

<details>
<summary><strong>Unraid</strong></summary>

Community Applications template: [`_unraid/retroarr.xml`](_unraid/retroarr.xml). Or add the container by hand with image `ghcr.io/riddix/retroarr:latest` and both ports mapped (2727 + 2728).

</details>

<details>
<summary><strong>Behind a reverse proxy (SWAG, Traefik, Caddy, nginx)</strong></summary>

Proxy your HTTPS domain to `http://retroarr:2727`. The container doesn't need its own HTTPS in this case, so drop the `2728` port mapping and the `RETROARR_HTTPS_PORT` env var.

Make sure the proxy forwards WebSocket upgrades (`/hubs/progress`), SignalR needs them. `Upgrade` and `Connection` headers must pass through.

A ready-made SWAG subdomain config ships in [`_swag/retroarr.subdomain.conf`](_swag/retroarr.subdomain.conf). Drop it into `/config/nginx/proxy-confs/` in your SWAG container, point a CNAME at your domain, and restart SWAG.

</details>

### Desktop

Grab the build for your OS from [Releases](https://github.com/RiDDiX/RetroArr/releases):

| OS | File |
|----|------|
| Windows | `RetroArr-Setup.exe` (installer) or portable `.exe` |
| macOS | `RetroArr.app`, universal (Apple Silicon + Intel) |
| Linux | Generic x64 binary |

Desktop mode uses ports `5002-5005` and stores config in `{AppData}/RetroArr/config`. Photino wraps the same Kestrel server in a native window.

### Android (RetroArr Sync)

The companion app for handhelds, not a server of its own. Install `RetroArr-Sync-<version>-Android.apk` from [Releases](https://github.com/RiDDiX/RetroArr/releases) and follow [Device Sync](docs/DEVICE_SYNC.md). It needs RetroArr on Docker or headless, reachable over HTTPS.

### Build from source

Needs [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0) and [Node.js 20.19+ or 22.12+](https://nodejs.org/).

```bash
git clone https://github.com/RiDDiX/RetroArr.git
cd RetroArr

# Everything in one shot
docker build -t retroarr:local .

# Or piece by piece
npm install && npm run build
cd src && dotnet build RetroArr.sln -c Release
```

## Configuration

Everything lives under `config/` (Docker: `/app/config`) as JSON files. Nothing needs editing by hand, just use the Settings UI.

| Setting | Where | What |
|---------|-------|------|
| IGDB | Settings → Metadata | Twitch Client ID + Secret (required) |
| ScreenScraper | Settings → Metadata | Optional fallback for retro and arcade |
| Steam | Settings → Steam | API Key + Steam ID for library sync |
| GOG | Settings → GOG | OAuth for GOG Galaxy library |
| Prowlarr / Jackett | Settings → Connections | Indexer URL + API key |
| Download clients | Settings → Download Clients | qBit, Transmission, Deluge, SABnzbd, NZBGet |
| Media library | Settings → Media | Root path to your games |
| Webhooks | Settings → Notifications | Endpoints for library events |
| Database | Settings → Database | Pick SQLite, PostgreSQL or MariaDB, run the migration |
| Cache | Settings → Cache | Redis URL and TTL |
| Logging | Settings → Logging | Levels, rotation, redaction rules |
| Devices | Settings → Devices | Android handhelds that download the games of their collections: pairing, collections, BIOS release, revoke ([guide](docs/DEVICE_SYNC.md)) |
| LanCache | Settings → LanCache | Cache host/port, reachability check, Steam reconcile, and Steam/Battle.net/Epic prefill ([guide](docs/LANCACHE_PREFILL.md)) |
| Monitoring | Settings → Monitor | Poll interval, score thresholds, and auto-download behavior for monitored games |

**Environment variables**

| Variable | Default | Description |
|----------|---------|-------------|
| `PUID` / `PGID` | `1000` | User and group IDs RetroArr runs as. The container starts as root, hands its config, savestate and prefill folders to this user and then drops to it. Your library and downloads are never chowned. Set `PUID=0` to keep running as root; `user: 0` alone no longer does that. With `cap_drop: ALL` the switch isn't possible; use `user: "1000:1000"` there instead (the LanCache prefill tools only work with 1000 in that mode) |
| `RETROARR_HTTP_PORT` | `2727` | HTTP listen port |
| `RETROARR_HTTPS_PORT` | unset | HTTPS listen port. If unset, HTTPS is disabled |
| `RETROARR_CERT_SAN` | unset | Extra SAN entries (comma-separated) for the auto-generated HTTPS cert, e.g. `IP:192.168.1.10,DNS:retroarr.lan` |
| `RETROARR_TRUSTED_PROXIES` | RFC1918 + loopback | Comma-separated CIDR ranges of reverse proxies whose `X-Forwarded-*` headers should be trusted. Affects the client IP, scheme and host only, never the API key check. Invalid entries are skipped; if none is valid, only loopback is trusted |
| `RETROARR_KEYS_DIR` | `<config>/keys` | Where the Data Protection keys that encrypt stored credentials live. Point it at a separate volume so a copy of the config folder alone can't decrypt them. On first start the existing keys are copied there; delete `<config>/keys` afterwards |
| `ASPNETCORE_ENVIRONMENT` | `Production` | Standard .NET environment flag |
| `RETROARR_EMULATORJS_CDN` | `https://cdn.emulatorjs.org/latest/data` | Base URL EmulatorJS assets/cores are pulled from on cache-miss. Override to pin a version or use a mirror |
| `RETROARR_STEAMPREFILL_BIN` / `RETROARR_BATTLENETPREFILL_BIN` / `RETROARR_EPICPREFILL_BIN` | bundled `/opt/*prefill/*` | Override the path to a prefill binary (advanced; the image bundles them by default) |

**Docker volumes**

| Path | Description |
|------|-------------|
| `/app/config` | All config, database, logs, EmulatorJS assets, certs, and prefill-tool sessions/state |
| `/media` | Your game library root |
| `/app/savestates` | EmulatorJS save states. Without this volume they are lost when the container is updated |
| `/downloads` | Where download clients drop files (optional) |

**External database (PostgreSQL / MariaDB)**

SQLite needs no setup. For PostgreSQL or MariaDB, create an empty database owned by (or fully granted to) the RetroArr user; RetroArr creates its tables on first start.

```sql
-- PostgreSQL. On 15+ "GRANT ALL ON DATABASE" is not enough, the user needs CREATE on schema public.
CREATE ROLE retroarr LOGIN PASSWORD 'change-me';
CREATE DATABASE retroarr OWNER retroarr;

-- MariaDB / MySQL
CREATE DATABASE retroarr CHARACTER SET utf8mb4;
CREATE USER 'retroarr'@'%' IDENTIFIED BY 'change-me';
GRANT ALL PRIVILEGES ON retroarr.* TO 'retroarr'@'%';
```

To move an existing library: Settings → Database, pick the type, fill in the connection, **Test Connection**, then **Migrate** and restart. **Save** alone switches to the new database empty. The SQLite file stays as it was (plus a backup next to it), so switching back to SQLite returns you to the state before the migration.

The settings live in `config/database.json`. `Type` is `0` (SQLite), `1` (PostgreSQL) or `2` (MariaDB), the names work too:

```json
{ "Type": 1, "Host": "postgres", "Port": 5432, "Database": "retroarr", "Username": "retroarr", "Password": "change-me", "UseSsl": false }
```

If the database can't be set up at startup, the reason is shown under Settings → Database and in `config/logs/app.log`.

## Development

```bash
npm run lint                                          # Frontend lint
npm run build                                         # Frontend build
cd src && dotnet build RetroArr.sln -c Release        # Backend build
cd src && dotnet test RetroArr.Core.Test -c Release   # NUnit test suite
docker build -t retroarr:local .                      # Full image
```

### Project layout

```
src/
├── RetroArr.Host         # Kestrel server + Photino desktop wrapper
├── RetroArr.Api.V3       # REST controllers
├── RetroArr.Core         # Business logic, services, models
├── RetroArr.Core.Test    # NUnit tests
├── RetroArr.Common       # Shared utilities
├── RetroArr.Http         # HTTP client helpers
├── RetroArr.SignalR      # Real-time hub
└── RetroArr.UsbHelper    # Switch USB transfer helper
frontend/
├── src/pages/            # React pages
├── src/components/       # Reusable components
└── src/i18n/             # Translations (7 languages)
clients/
└── android/              # RetroArr Sync, the app for handhelds (Kotlin)
```

## Contributing

Bug, idea, feature request? [Open an issue](https://github.com/RiDDiX/RetroArr/issues). PRs welcome.

## License

MIT, see [LICENSE](LICENSE).

## Disclaimer

RetroArr is for personal library management and educational use. Not affiliated with any game platform, publisher, or metadata provider. You're responsible for complying with local copyright law. See [DISCLAIMER.md](DISCLAIMER.md).

---

<p align="center"><sub>Made by <a href="https://github.com/RiDDiX">RiDDiX</a></sub></p>
