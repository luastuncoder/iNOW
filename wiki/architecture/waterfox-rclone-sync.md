# Waterfox rclone synchronization

## Scope

Unattended persistence of the Waterfox `*.default-release` profile through the user's existing rclone remote. This replaces the C# Google Drive OAuth/passphrase archive.

## Current design

- Configuration is supplied at runtime via `RCLONE_CONF_B64`, or optionally embedded at Windows build time from the GitHub Actions secret of the same name. With an empty secret the build proceeds and runtime environment configuration remains available. A nonempty secret is embedded in the executable and must only be used when distributing that credential in the binary is acceptable. The value is decoded to `%USERPROFILE%\Downloads\rclone\rclone.conf`; secrets are not committed.
- `rclone.exe` is downloaded from the official current Windows AMD64 ZIP only when absent, extracted into the same directory, and the temporary archive tree is removed.
- Startup closes Waterfox, initializes a profile if needed, downloads `gdrive:Browser Data/WaterfoxProfile.zip`, and extracts it into the `*.default-release` folder only after the archive download succeeds. It writes `user.js` preferences to restore prior tabs and suppress the close-tabs confirmation. It also copies `*.bat` scripts from `gdrive:ManualBats` to the Desktop.
- Staging falls back from missing/locked `sessionstore.jsonlz4` to `sessionstore-backups/recovery.jsonlz4` as the staged `sessionstore.jsonlz4`. Final Waterfox close allows up to ten seconds for graceful exit before force-kill.
- Timestamped stage and rclone output logs are mirrored to `%USERPROFILE%\Desktop\iNOW.log` and `%TEMP%\iNOW.log`.
- Each 3-minute backup stages profile contents under `%TEMP%\wf_stage`, excluding `cache2`, `startupCache`, `shader-cache`, `crashes`, `datareporting`, and `minidumps`; live backups also omit SQLite WAL/SHM files. It removes only `storage/default/<origin>/cache` from the staged profile, preserving `ls`, `idb`, cookies, and login data. It creates a Fastest-compression `%TEMP%\WaterfoxProfile.zip`, deletes the remote folder contents without trash, then uploads one archive using `rclone copyto` with `--drive-chunk-size 128M`. Staging and ZIP files are cleaned up. The first Waterfox process launch additionally schedules an early upload after 60 seconds.
- `SystemEvents.SessionEnding` and a hidden top-level window watching `WM_QUERYENDSESSION` invoke a final handler. It closes Waterfox, waits, stages the complete profile including WAL/SHM files, and uploads the single ZIP.
- `BrowserPersistence` intentionally excludes Waterfox to prevent two persistence systems from moving the same profile.

## Key files

- `iNOW/SalsaNOW/PersistTasks/DriveBackupService.cs` (now the rclone implementation)
- `iNOW/SalsaNOW/PersistTasks/BrowserPersistence.cs`
- `iNOW/SalsaNOW/Program.cs`

## Safety and open questions

- Startup replaces the local profile only after a remote ZIP download succeeds; backup cycles delete remote contents before uploading the replacement ZIP. Test with a disposable remote/profile first.
- Without a configured `RCLONE_CONF_B64`, the service logs and skips sync. The kiosk environment must provide it before launch.
- Verify path/profile discovery, update authentication, Waterfox shutdown behavior, and session-ending time allowance on Windows.
- A remote delete/copy is not an atomic snapshot; interruptions may leave the remote incomplete. Consider versioned staging/swap only if the user's verified workflow later requires it.
