# RetroArr Sync for Android

Downloads the games a device is assigned in RetroArr into normal emulator folders. For setup and use see [DEVICE_SYNC.md](../../docs/DEVICE_SYNC.md), for the protocol [DEVICE_SYNC_API.md](../../docs/DEVICE_SYNC_API.md).

Android 8.0 (API 26) or newer. The app has no runtime dependencies besides Kotlin's standard library.

## Build and test

JDK 17 or newer and an Android SDK with platform 36 and build-tools 36.0.0. `ANDROID_HOME` has to point to the SDK.

```bash
./gradlew testDebugUnitTest lintDebug assembleDebug
```

The APK is `app/build/outputs/apk/debug/app-debug.apk`, signed with the debug key of the machine that built it. The APK of a release is built and signed by `release.yml`. The tests run on the JVM with self-made data, a local HTTPS server and a document provider that can refuse, fill up or disappear.

## Parts

| Package | |
|---|---|
| `net` | the API over HTTPS, without following redirects |
| `store` | SQLite, settings, and the token sealed with a key from the Android Keystore |
| `files` | the picked folders (Storage Access Framework), staging, volumes |
| `sync` | comparing, downloading, publishing |
| `run` | the service that keeps a sync alive, and its notification |
| `ui` | the screens |

## Rules that must hold

- A file the app has not made is never overwritten or deleted. Its own files are replaced only with consent for exactly that change.
- Nothing appears in a game folder before all files of the game are complete and checked. The entry point comes last.
- `Publisher` writes each step to the journal before it takes it. After a kill the next start finishes the game or removes what the app left.
- The token goes to the paired server and nowhere else: not into logs, the database, the diagnosis text or a redirect.
- `targetSdk` stays at 36 until the app asks for the local network permission that Android 17 demands from 37 on.
