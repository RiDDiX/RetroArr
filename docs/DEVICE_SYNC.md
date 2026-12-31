# Device Sync

An Android handheld downloads the games of its collections from RetroArr and plays them offline, from normal emulator folders. The app for it is **RetroArr Sync** (`app.retroarr.sync`) in [`clients/android`](../clients/android).

A sync only downloads, and only when you start it on the device. It deletes nothing on the device, uploads nothing and leaves saves alone. A game you take out of the collection stays on the device.

The API is described in [DEVICE_SYNC_API.md](DEVICE_SYNC_API.md).

## Set up

Device sync needs the Docker or headless installation; the desktop app only listens on its own machine.

1. Make a collection, for example "RP5 – Offline", and add games to it.
2. **Settings → Devices**: enter a name and choose **Add device**. Tick the collections the device may download.
3. Choose **Pair**. RetroArr shows a code that works once within ten minutes.
4. Install `RetroArr-Sync-<version>-Android.apk` from the [releases](https://github.com/RiDDiX/RetroArr/releases) on the device (Android 8.0 or newer). In the app, enter the server address and the code.

Games on two storages, for example the internal one and the SD card? Pick a **Second folder** under **Folders** in the app. A game that is in one of the two folders stays there and is not loaded twice; a new one goes where more space is free. While one of the storages is missing, games the app can't find on the other are skipped, because they could be on the missing one. A platform with a folder of its own does not use the second folder.

A device gets only the games of its collections, and BIOS files you release one by one. It never sees RetroArr's API key. **Revoke access** refuses every further request; only a file that is being sent at that moment still finishes. The games on the device stay.

"Last contact" is the last request of the device, to about a minute. RetroArr does not know which games are installed, only the app does.

## HTTPS

The app connects over HTTPS only and accepts no certificate that Android doesn't trust. There are three ways:

**A reverse proxy with a public certificate** (SWAG, Caddy, Traefik, Nginx Proxy Manager) needs nothing on the device. Use this one if you have a domain. The name may point to a local address.

**A CA of your own**, for example with mkcert, step-ca or Caddy's `tls internal`. Copy the CA's certificate, never its key, to the device and install it as a **CA certificate** in Android's security settings.

**RetroArr's own certificate**, without a proxy. Set `RETROARR_HTTPS_PORT=2728` and name the address the device uses, else Android refuses it:

```
RETROARR_CERT_SAN=IP:192.168.1.10
```

RetroArr makes the certificate only when `config/certs/retroarr.pfx` is missing. If the file is already there, or the address changes, set the variable, delete the file and recreate the container (`docker compose up -d --force-recreate`; on unRAID add the variable to the container and choose **Apply**). A plain restart does not pick up a changed variable.

Export the certificate without its key:

```bash
docker exec retroarr sh -c 'openssl pkcs12 -in /app/config/certs/retroarr.pfx -nokeys -passin pass:retroarr | openssl x509' > retroarr.crt
```

Copy `retroarr.crt` to the device and install it as a **CA certificate**. Android then trusts whoever has the key in `config/certs`, for every website. The password of that file is the same in every installation, so keep the config folder private. With a CA of your own or a public certificate you don't have this problem.

## Reverse proxy

A subdomain is the simplest: proxy everything to `http://retroarr:2727` as described in the [README](../README.md#installation).

The app also works with a base path. The proxy has to strip it, and RetroArr's web UI does not work below one, so pass on only the sync routes:

```nginx
location /retroarr/api/v3/sync/ {
    proxy_pass http://retroarr:2727/api/v3/sync/;
    proxy_set_header Host $host;
    proxy_set_header X-Forwarded-For $proxy_add_x_forwarded_for;
    proxy_set_header X-Forwarded-Proto $scheme;
    proxy_buffering off;
}
```

The server address in the app is then `https://example.org/retroarr`.

- The proxy must not answer with a redirect or a login page (Authelia, Authentik). Leave `/api/v3/sync/` out of it; the device token protects it.
- The proxy has to pass on the `Authorization`, `Range` and `If-Range` headers and must not cache the answers.

## unRAID

The sync only reads the library, so the share can be mounted read-only:

Edit the container, open the path mapped to `/media` and set its **Access Mode** to **Read Only**. Leave the `/app/config` path as it is: with another folder RetroArr starts empty.

RetroArr can then not import downloads, rename or delete games there. If you need that, mount it Read/Write; the sync does not write to it either way.

Without a device that asks, RetroArr reads nothing for the sync and lets the disks sleep. When a device opens its list of games, RetroArr reads the files of these games once to calculate their checksums. It stops about ten minutes after the last request of the device. A checksum is kept until the file changes, so later syncs only look at the folders. Moving files between cache and array counts as a change.

## What is synced

- Single files, `.cue` and `.gdi` with their tracks, `.m3u` playlists, several discs of a game, and images or archives in several parts (`.ccd` with `.img`, `.rar` with `.r00`, `.part1.rar`, `.zip` with `.z01`, `.wbfs` with `.wbf1`). Folders and names stay as they are, because these files refer to each other.
- Archives are sent as they are and not unpacked.
- A game with a missing disc, track or part is shown as incomplete and not downloaded. If only the last part is missing, RetroArr can't see it.
- Discs that each lie in a folder of their own, `Game (Disc 1)/` and `Game (Disc 2)/`, are shown as incomplete too. Put them in one folder, or map the game to a playlist (`.m3u`) that lies beside these folders and names them.
- Games that are a folder of files (PC games, PS3 folders) are not supported. The app says so.
- Updates and DLC are not part of it.
- Saves, save states, covers and other games in the same folder are never sent.

BIOS files are off. Release them one by one under **Settings → Devices → Edit**. Then turn on **Settings → BIOS files** in the app, choose a folder for them, and tick them in the list like games.

## Temporary files

Until all files of a game are loaded and checked, they lie in the hidden folder `.retroarr-sync` in the folder you picked. Then the app moves them to the game's place, so a new game needs its space only once. An update also needs the space of the old files until the new ones are in place.

This works on the device's own storage and on memory cards. If the picked folder belongs to another app, for example one for network shares, the games are loaded into RetroArr Sync's own folder and copied from there. That takes longer, and the game being copied needs its space twice.

An unfinished download stays there and the next sync goes on with it. To delete it, open **Settings → Temporary files** in the app while no sync is running. If a sync broke off while it put a game in place, that game's files stay until the next sync has finished it.

The app calculates the checksum while it downloads. A moved file is not read again from the card afterwards, so the sync does not notice a card that damages files without an error. A copied file is read again.

Uninstalling the app leaves `.retroarr-sync` behind. You can then delete the folder with a file manager that shows hidden files; finished games are not in it.

## Slow downloads

**Settings → Diagnosis** in the app shows where the time of the last sync went: waiting for the network, writing, the final sync to the storage and the checksum. It also shows how many files were moved into place and how many had to be copied.

**Test storage** on the same screen measures the picked folders and the app's own folder with several write sizes. It writes 512 MB to each, which takes about a minute at 10 MB/s, and deletes it again. It doesn't run during a sync. If the card is about as fast in this test as in a sync, the card is the limit.

## Update and rollback

An update adds four tables to the database: `SyncDevices`, `SyncDeviceCollections`, `SyncDeviceBiosFiles` and `SyncFileHashes`. No existing table changes. An older RetroArr ignores them, so going back needs only the older image. To remove them as well, delete the tables in the reverse order.

A new API key for RetroArr does not end the access of paired devices, use **Revoke access** for that. Open pairing codes stop working.

## Building the app

It needs JDK 17 or newer and the Android SDK. The Docker image doesn't use either.

```bash
cd clients/android
./gradlew testDebugUnitTest lintDebug assembleDebug
```

The APK is `app/build/outputs/apk/debug/app-debug.apk`. It is signed with the debug key of the machine that built it, so it can't update the app from the releases or from another machine; uninstall that one first.
