# Wiki activity log

## [2026-12-20] fix | Bound ZNOW wait, mirror diagnostics, and preserve session tabs

Replace descendant waiting with a hard 60-second Waterfox/StartMenu/ToggleDesktop readiness poll and five-second settle. Mirror timestamped logs to Desktop and Temp, configure Waterfox tab restoration/graceful close, and stage recovery.jsonlz4 when sessionstore.jsonlz4 cannot be copied.

## [2026-12-23] update | Add ZNOW startup barrier and automated latest release

Wait for updater completion and transient ZNOW setup descendants before iNOW customization work; move rclone restore/backup and Lively setup after that barrier. Publish each successful push to the active branch as a non-prerelease GitHub Latest release with `iNOW.exe` attached.

## [2026-12-20] update | Archive Waterfox profiles for rclone uploads

Replace many-file sync with a staged Fastest-compression `WaterfoxProfile.zip`, preserve cache/WAL filtering rules, restore from the single remote archive, and copy `*.bat` files from `gdrive:ManualBats` to Desktop on startup.

## [2026-12-20] optimize | Strip site cache data and enlarge Drive chunks

Exclude additional crash/telemetry caches and per-origin `storage/default/*/cache` directories from staged archives while retaining site storage and login data. Upload the archive with a 128M Drive chunk size.

## [2026-12-20] fix | Bound ZNOW readiness wait and improve Waterfox session recovery

Replace process-descendant waiting with a two-second poll for Waterfox installation plus StartMenu/ToggleDesktop, capped at 60 seconds and followed by a 5-second settle. Mirror timestamped diagnostics to Desktop and Temp; preserve previous tabs with user.js preferences and recovery.jsonlz4 staging fallback.

## [2026-12-20] initialize | Start repository wiki

Installed a lightweight persistent wiki schema based on the LLM Wiki pattern: content-oriented index, append-only chronological log, focused topic pages, and explicit source-safety/lint guidance. Source code remains authoritative.

## [2026-12-20] update | Replace interactive Drive backup with rclone Waterfox sync

Removed the Google OAuth/passphrase flow, added the rclone startup restore/periodic/final backup lifecycle, and made ZNOW updater ownership explicit. Updated the Waterfox persistence and startup pages; no rclone credentials were recorded in the wiki.

## [2026-12-23] fix | Prepare .NET Framework references and optional rclone secret injection

Use framework compression assemblies explicitly, remove obsolete compression NuGet packages, confirm HTTP reference and source imports, and optionally embed the Actions secret only when nonempty. Empty-secret builds continue using runtime environment configuration.
