# iNOW

A source-based iNOW customization built from a public SalsaNOW-derived source snapshot. The attached `ZNOW.exe` was statically identified as a .NET Framework 4.8 executable, but this public source snapshot is not proven to be the exact revision used to build that binary. Do not treat it as a byte-for-byte reproduction.

## Changes in this branch

- Renames the output assembly and visible program title to `iNOW.exe` / `iNOW`.
- Adds browser-profile redirection for Chrome, Edge, Brave, Vivaldi, Yandex, Opera, Firefox, Waterfox, and Floorp. It persists between sessions only if the global data directory is on storage that actually survives session resets. Profile folders are stored below `<global data directory>\Browser Data` and exposed at their normal Windows paths using junctions. Cookies, bookmarks, history, extensions, settings, and profile databases are therefore retained together.
- Adds Lively Wallpaper 2.2.1.0 installation and a Cosmic Black Hole MP4 wallpaper. The installer and video are kept under `<global data directory>\Wallpapers\Lively`; Lively is asked to apply the video on each run.
- Verifies the downloaded Lively setup executable against the SHA-256 digest published in GitHub release metadata before executing it.

## Important environment constraint

Lively's official installer distribution documents an admin requirement for dependencies. This implementation requests a quiet current-user installation into the persistent folder, but GeForce NOW may reject it or require an interactive/admin step. Failures are logged in `DevTools\devtools.log`; the rest of iNOW setup continues. Runtime installation, video decoding, and wallpaper application still need validation on a Windows GeForce NOW session.

The video link supplied for the wallpaper is downloaded as provided and minimally checked for an MP4 `ftyp` signature. Lively's documented `setwp --file <path>` CLI is used to import and set it on the primary display.

## Persistence notes

Browser profiles contain sensitive data such as login cookies and may be large. They are stored unencrypted in the configured data directory. Without a persistent GFN storage tier, both browser data and game-save junction targets are reset with the session; local junctions alone cannot carry data over to the next session. Browser profile files should be closed before exporting/restoring them. Built-in browser sync is a useful secondary backup for bookmarks and settings, but may not include all cookies, local storage, extensions, or game saves.

Game-save junctions still follow the upstream-configured list of paths; the first-run contents of each configured save folder are copied to the configured data directory before the original directory is replaced with a junction. The browser profile list is explicit; uncommon browsers and custom profile locations are not automatically detected.

## Build

The project targets .NET Framework 4.8 and uses a Visual Studio/MSBuild + NuGet toolchain on Windows. Open `iNOW/SalsaNOW.sln` in Visual Studio or restore its `packages.config` dependencies and build Release. This Linux environment does not have MSBuild/.NET Framework tooling, so a Windows build and in-session test have not been run here.

### Google Drive session backup (new)

The Windows client now has an optional session-scoped Drive backup service. On startup, after local game-save/browser junction setup but before app launch, it asks the user for an OAuth `credentials.json` file if one is not available in the app folder, the persistent `DriveAuth` folder, or Downloads. It opens Google's consent flow, requests the narrower `drive.file` scope, asks for a backup passphrase, and restores the newest snapshot from the app-created `iNOW Backups` Drive folder. It fingerprints the persistent `Game Saves` and `Browser Data` trees immediately, every five minutes, and on Windows' session-ending notification; changed data triggers a new snapshot. On session ending, it waits up to 12 seconds for the final upload, then allows shutdown to continue. It keeps the latest 20 encrypted snapshots.

Archives are encrypted locally with AES-256-CBC, PBKDF2-derived keys, and HMAC-SHA256 integrity verification before upload. The passphrase is not saved; it must be re-entered each session and must not be forgotten (there is no recovery path). OAuth cache is written under the session's temporary directory, not bundled in the app or stored under persistent data. Provide a Google OAuth desktop client `credentials.json` yourself; do not commit credentials or token files. If Google Drive is cancelled or unavailable, existing local persistence continues. The service currently archives the named iNOW roots (`Game Saves` and `Browser Data`), not every file in the global persistence directory; extend the root list if additional data classes need cloud backups.

**Important limitation:** the Google OAuth client secret previously found in the connected Drive `credentials.json` was exposed in a tool response; rotate/revoke it in Google Cloud Console and use a newly issued client file. No secret or token is included in this change. Build and Windows runtime verification remain outstanding; restore/upload behavior must be exercised on a test Drive account before relying on it for sole backups.
