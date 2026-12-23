# Waterfox rclone synchronization

## Scope

Unattended persistence of the Waterfox `*.default-release` profile through the user's existing rclone remote. This replaces the C# Google Drive OAuth/passphrase archive.

## Current design

- Configuration is supplied via the `RCLONE_CONF_B64` environment variable or a local build-time constant. The value is decoded to `%USERPROFILE%\Downloads\rclone\rclone.conf`; secrets are never committed.
- `rclone.exe` is downloaded from the official current Windows AMD64 ZIP only when absent, extracted into the same directory, and the temporary archive tree is removed.
- Startup closes Waterfox, initializes a profile if needed, and restores with `rclone sync gdrive:Browser Data <profile> --config <rclone.conf>`.
- A 10-minute loop performs remote delete followed by filtered copy, omitting caches and live SQLite WAL/SHM files.
- `SystemEvents.SessionEnding` and a hidden top-level window watching `WM_QUERYENDSESSION` invoke a final handler. It closes Waterfox, waits three seconds, force-kills if needed, deletes remote contents, and copies the complete profile including WAL/SHM files.
- `BrowserPersistence` intentionally excludes Waterfox to prevent two persistence systems from moving the same profile.

## Key files

- `iNOW/SalsaNOW/PersistTasks/DriveBackupService.cs` (now the rclone implementation)
- `iNOW/SalsaNOW/PersistTasks/BrowserPersistence.cs`
- `iNOW/SalsaNOW/Program.cs`

## Safety and open questions

- Startup `sync` and the delete-then-copy backup model can delete remote/local files; validate with a disposable remote/profile first.
- Without a configured `RCLONE_CONF_B64`, the service logs and skips sync. The kiosk environment must provide it before launch.
- Verify path/profile discovery, update authentication, Waterfox shutdown behavior, and session-ending time allowance on Windows.
- A remote delete/copy is not an atomic snapshot; interruptions may leave the remote incomplete. Consider versioned staging/swap only if the user's verified workflow later requires it.
