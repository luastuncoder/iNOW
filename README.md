# iNOW

A source-based iNOW customization built from a public SalsaNOW-derived source snapshot. The attached `ZNOW.exe` was statically identified as a .NET Framework 4.8 executable, but this public source snapshot is not proven to be the exact revision used to build that binary. Do not treat it as a byte-for-byte reproduction.

## Changes in this branch

- Renames the output assembly and visible program title to `iNOW.exe` / `iNOW`.
- Adds local browser-profile redirection for Chrome, Edge, Brave, Vivaldi, Yandex, Opera, Firefox, and Floorp. Waterfox is handled separately by the unattended rclone sync described below. Local profile redirection persists between sessions only if the global data directory is on storage that survives session resets.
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

### Unattended Waterfox sync with rclone

The interactive Google OAuth browser flow and passphrase-encrypted Drive archive have been removed. ZNOW remains the owner of core session startup and the SalsaNOW desktop shell; iNOW launches the bundled updater, waits for it to exit, then polls for the Waterfox executable and running StartMenu/ToggleDesktop processes for at most 60 seconds before a five-second settle delay and iNOW setup. iNOW does not run its legacy Steam/app/shell startup when the updater launches.

Before starting iNOW, configure `RCLONE_CONF_B64` as Base64 of the kiosk's working `rclone.conf`. iNOW writes the decoded file to `%USERPROFILE%\Downloads\rclone\rclone.conf`. If the GitHub Actions secret is empty, the release has no embedded credentials and the kiosk can provide `RCLONE_CONF_B64` at runtime; the build still succeeds. If the secret is configured, Actions injects it into the built executable, so only use this option when distributing that credential inside the binary is acceptable. The service does not prompt for OAuth or a passphrase.

At startup iNOW ensures `rclone.exe` is present (downloading the official Windows AMD64 ZIP if needed), closes Waterfox, finds or initializes the `*.default-release` profile, downloads `gdrive:Browser Data/WaterfoxProfile.zip`, clears that profile, and extracts the archive into it. It also copies `*.bat` files from `gdrive:ManualBats` to the Desktop. Every three minutes, it stages the profile under `%TEMP%\wf_stage` (excluding `cache2`, `startupCache`, `shader-cache`, `crashes`, `datareporting`, and `minidumps`, plus `storage\default\<origin>\cache` and live SQLite WAL/SHM files), creates a Fastest-compression `%TEMP%\WaterfoxProfile.zip`, deletes the old remote contents without using Drive trash, and uploads one archive file using a 128 MiB Drive chunk size. After the first Waterfox launch, it schedules an early archive upload after 60 seconds. On Windows session ending—including the custom Start menu's `Shutdown Session` broadcast—it closes Waterfox gracefully for up to ten seconds and uploads a final archive including SQLite WAL/SHM files. If `sessionstore.jsonlz4` is missing or locked, staging substitutes `sessionstore-backups/recovery.jsonlz4`; `user.js` enables prior-tab restore and suppresses the close-tabs prompt. Timestamped diagnostics are mirrored to `%USERPROFILE%\Desktop\iNOW.log` and `%TEMP%\iNOW.log`. Temporary staging data and the archive are removed after each operation. Waterfox is excluded from the older local-browser-junction workflow so only rclone owns its profile.

**Important:** startup clears the local profile only after the remote ZIP downloads and validates; backups delete the remote folder contents before uploading the new ZIP. Test with the intended `gdrive:Browser Data` remote and a noncritical profile first. The rclone config contains authentication material; supply it through the environment/config on the kiosk and never commit it.
