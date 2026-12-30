# Device Sync API

Contract between RetroArr and a sync client, version 1. The Android client in `clients/android` is one of them. For setup and use see [DEVICE_SYNC.md](DEVICE_SYNC.md).

All paths are relative to the server address the user enters, which may have a base path (`https://example.org/retroarr` gives `https://example.org/retroarr/api/v3/sync/v1/manifest`). Answers never contain links or paths of the server, only IDs.

## Access

| Route | Access |
|---|---|
| `POST /api/v3/sync/v1/pair` | pairing code, limited attempts |
| everything else below `/api/v3/sync/v1/` | `Authorization: Bearer <device token>` |

A device token opens nothing outside `/api/v3/sync/v1/`, and RetroArr's API key opens nothing inside it. Every request checks again that the device is still paired, that one of its collections still holds the game and that the file still belongs to the game.

The token never goes into a URL. A client must not follow redirects with it.

## Errors

```json
{ "code": "manifest_changed", "error": "The library changed. Start again at the first page." }
```

| Status | `code` | What the client does |
|---|---|---|
| 400 | `invalid_code` | wrong, expired or used pairing code; ask for a new one |
| 400 | `invalid_cursor` | start again at the first page |
| 400 | `invalid_request` | a value of the request can't be read; an error of the client |
| 401 | `device_unauthorized` | token unknown or access revoked; stop and ask for pairing |
| 404 | `file_not_found` | game or file is no longer assigned; read the manifest again |
| 409 | `manifest_changed` | the library changed between two pages; start again at the first page |
| 409 | `file_not_ready` | the file changed or has no checksum yet; read the manifest again |
| 429 | `too_many_attempts` | wait for `Retry-After` seconds |
| 503 | `server_busy` | no pairing while the library moves to another database; show the text, the code stays valid until it expires |
| 503 | `file_unavailable` | the file can't be read right now; try again later |

Fields without a value are left out. A client ignores fields it does not know, and treats an unknown `state` as not downloadable.

## Pairing

```http
POST /api/v3/sync/v1/pair
Content-Type: application/json

{ "code": "K7QF-M2XP" }
```

Case, spaces and the dash don't matter. The code is valid for ten minutes and for one device.

```json
{ "apiVersion": 1, "deviceId": 3, "deviceName": "Retroid Pocket 5", "token": "…" }
```

The token is shown this once; RetroArr keeps only its SHA-256. Pairing the same device again replaces it.

## Manifest

`GET /api/v3/sync/v1/manifest?limit=100&cursor=…`

`limit` is 1 to 200, 100 without it. The games come ordered by ID. `nextCursor` is missing on the last page. A cursor belongs to one state of the library (`revision`); when games, titles, paths or collections change in between, the next page answers 409 `manifest_changed`. The progress of checksums is not part of the revision, so a page can be asked for again while some are missing.

`GET /api/v3/sync/v1/manifest?gameIds=12,15` answers with these games only, at most 200, in one page. Their checksums are calculated before all others, so a client asks this way for the games the user chose, and again while they are `hashing`. A game that is no longer assigned is left out of the answer. An empty `gameIds` counts as not given.

```json
{
  "apiVersion": 1,
  "revision": "5d1c0a5e9b7f4a10",
  "device": { "id": 3, "name": "Retroid Pocket 5" },
  "collections": [{ "id": 7, "name": "RP5 – Offline" }],
  "total": 132,
  "nextCursor": "5d1c0a5e9b7f4a10.12",
  "items": [
    {
      "gameId": 12,
      "setId": "12-main",
      "title": "Final Fantasy VII",
      "year": 1997,
      "region": "USA",
      "platform": { "id": 20, "slug": "ps1", "name": "PlayStation 1", "folder": "psx", "folderNames": ["psx", "ps1"] },
      "collectionIds": [7],
      "type": "playlist",
      "state": "ready",
      "version": "9c1f…",
      "entryPoint": "Final Fantasy VII/Final Fantasy VII.m3u",
      "size": 1433915493,
      "files": [
        { "id": "12-0f3a…", "path": "Final Fantasy VII/Final Fantasy VII (Disc 1).cue", "size": 98, "sha256": "…" },
        { "id": "12-77b2…", "path": "Final Fantasy VII/Final Fantasy VII (Disc 1).bin", "size": 716957648, "sha256": "…" },
        { "id": "12-c41d…", "path": "Final Fantasy VII/Final Fantasy VII.m3u", "size": 76, "sha256": "…" }
      ]
    }
  ]
}
```

- `setId` stays the same as long as the game exists in RetroArr. `version` is there once every checksum is known and changes with any path or content of the set.
- `path` is relative to the platform's folder on the device and safe to use there: `/` between folders, no `..`, no leading `/`, no characters FAT and exFAT refuse. A client still checks it.
- `entryPoint` is the `path` of the file an emulator opens. It is the last one in `files` and is published last.
- `folderNames` are the names RetroArr knows the platform's folder by, for matching a folder that is already on the device. `folder` is the one the server uses.
- `sha256` is lower-case hex. It is missing while the checksum is calculated.
- `files` is empty in the states `unsupported` and `missing`. In the state `incomplete` it has the files that are there.
- `type` is `single`, `cue`, `gdi`, `playlist` (an `.m3u`), `discs` (several discs without a playlist) or `parts` (a disc image or archive in several files).

| `state` | Meaning |
|---|---|
| `ready` | can be downloaded |
| `hashing` | RetroArr is calculating checksums; ask again in some seconds |
| `incomplete` | a file of the set is missing or can't be read, see `problems` |
| `unsupported` | the game can't be synced as files, see `problems` |
| `missing` | the game has no file on the server |

`problems` is a list of `{ "code", "message", "file" }`; `file` is a name or a path within the game. In the state `ready` they are hints only.

| `code` | State | Meaning |
|---|---|---|
| `no_file` | `missing` | no file in the library, or its share is offline |
| `missing_file` | `incomplete` | a playlist, cue or gdi names a file that is not there, a part of a split image or archive is missing, or there are tracks without a cue or gdi |
| `missing_disc` | `incomplete` | a disc in the numbering is not there |
| `empty_playlist` | `incomplete` | the playlist, cue or gdi names no file |
| `unreadable` | `incomplete` | the file can't be read, or its checksum can't be stored; tried again after five minutes |
| `unsafe_reference` | `unsupported` | a reference leads out of the game's folder, to another playlist or to something that is no game file |
| `unsafe_name` | `unsupported` | Android can't store a file with the name, and another file refers to it |
| `name_collision` | `unsupported` | two files of the set differ only in case or in the way accents are written |
| `folder_game` | `unsupported` | the game is a folder of files, not an image or archive |
| `unsupported_format` | `unsupported` | the game's file is no image or archive RetroArr knows for the platform |
| `bios_file` | `unsupported` | the game's file is a BIOS file; those are released on their own |
| `outside_library` | `unsupported` | the game's files are outside the library folders |
| `extras_not_included` | `ready` | updates or DLC are not part of the sync |
| `arcade_set` | `ready` | arcade games can need more files: the parent set, a BIOS archive or a CHD |

A client shows the `message` of a code it does not know.

Discs without a playlist belong together by their names: `Game (Disc 1).chd`, `(Disk 1 of 3)`, `(Disk 1 Side A)`, `(Tape 1)`, `[CD1]`, `Game - Disc 1.chd`, `Game Disc 1 of 2.chd`, `Game CD1.chd`, or folders named `Disc 1` and `CD1` beside each other. Discs of different regions do not belong together. Discs that each have a folder with the game's name, `Game (Disc 1)/` and `Game (Disc 2)/`, count as `incomplete`: put them in one folder or name them in a playlist. A disc 1 without any other counts as `incomplete`, because nothing says whether the game has more. A playlist (`.m3u`) that names only this one settles it.

RetroArr calculates checksums only while a device asks for the manifest and up to ten minutes after, one file at a time, and keeps them until the file changes. That shows in its size and the time of its last change, not the date an archive gave it. It does not hash a library for each request.

Two games can end up with the same `path`, for example when a user maps two platforms to one folder. Only the client knows its folders, so it has to look for that.

## Files

`GET /api/v3/sync/v1/files/{id}`

The answer is the unchanged file with `Content-Length`, `Accept-Ranges: bytes` and the strong `ETag: "<sha256>"`. The server sends only a file that still has the size and time of change its checksum was calculated for, else 409 `file_not_ready`.

To continue a download:

```http
GET /api/v3/sync/v1/files/12-77b2…
Authorization: Bearer …
Range: bytes=104857600-
If-Range: "<sha256>"
Accept-Encoding: identity
```

| Status | Meaning |
|---|---|
| 206 | the rest, `Content-Range` says from where |
| 200 | the whole file: the range did not apply or the file changed; start from zero |
| 416 | nothing left after that position; `Content-Range: bytes */<size>` |

A client compares the `ETag` of every 200 and 206 with the `sha256` of its manifest and drops the answer when they differ. New bytes are never added to a part of another version. After the last byte it checks size and SHA-256 itself.

## BIOS files

`GET /api/v3/sync/v1/bios` lists the BIOS files the administrator released for this device one by one. The list is empty by default.

```json
{ "apiVersion": 1, "files": [{ "id": "bios-5b1e…", "name": "scph5501.bin", "size": 524288, "sha256": "…" }] }
```

`GET /api/v3/sync/v1/bios/{id}` sends one, with the same rules as for the files of a game.

## Administration

These routes belong to the web UI and need RetroArr's API key.

| Route | |
|---|---|
| `GET /api/v3/device` | devices with collections, released BIOS files, state and last contact |
| `POST /api/v3/device` | add one: `{ "name", "collectionIds" }` |
| `PUT /api/v3/device/{id}` | change `name`, `collectionIds`, `biosFiles` |
| `POST /api/v3/device/{id}/pairing-code` | new code: `{ "code", "expiresAt" }`; an older one stops working |
| `POST /api/v3/device/{id}/revoke` | withdraw access and an open code |
| `DELETE /api/v3/device/{id}` | remove the device |

A change answers 409 with a `message` while the library is copied to another database and until RetroArr has restarted; games can't be taken out of a collection and collections can't be deleted in that time either. `PUT` also answers 409 when the device was changed at the same moment.

`lastSeenAt` is the last request with a valid token. It is noted at most once a minute, and not while the database can't be written. RetroArr does not know what is installed on a device and does not claim to.
