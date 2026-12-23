# Startup and ZNOW ownership

## Scope

Describe how `iNOW.exe` starts ZNOW while reserving iNOW-only persistence/customization work for after the ZNOW updater is launched.

## Current design

- `Program.Main` checks the GFN environment and single-instance mutex, selects a local persistent path, and initializes logging without downloading `directory.json`.
- The bundled updater is embedded as `SalsaNOW.ZNOWUpdater.exe` from `iNOW/SalsaNOW/Updater/ZNOWUpdater.exe`, extracted under `<globalDirectory>\Updater`, and launched before iNOW's extra setup.
- iNOW waits for `ZNOWUpdater.exe` to exit, then polls every two seconds for `waterfox.exe` on disk and running `StartMenu.exe` plus `ToggleDesktop.exe`, with a hard 60-second deadline. It logs whether readiness was observed or timed out, waits five more seconds, and proceeds either way. Known persistent session daemons (`ZNOW.exe`, `conhost.exe`, `ToggleDesktop.exe`, `steam.exe`, `CtrlF4.exe`, `upc.exe`, `CtrlTab.exe`, `WindowsMenuToggle.exe`, and `StartMenu.exe`) are not treated as transient setup blockers.
- Only after this startup barrier does iNOW start the rclone restore/backup service and other customization work, including asynchronous Lively provisioning.
- If the updater cannot be extracted or started, iNOW uses its local fallback startup path; if the updater starts but ZNOW never appears or process-tree inspection fails, startup fails closed instead of applying customizations out of order.
- This barrier uses the requested filesystem/process readiness signals and hard timeout rather than waiting for long-lived ZNOW descendants.

## Key files

- `iNOW/SalsaNOW/Program.cs`
- `iNOW/SalsaNOW/Updater/ZNOWUpdater.exe`
- `iNOW/SalsaNOW/SalsaNOW.csproj`

## Constraints and open questions

- ZNOW updater/runtime behavior can only be verified in the target Windows/GeForce NOW session.
- The external update manifest and downloaded ZNOW payload are controlled outside this repository.
- Keep iNOW's console title distinct from the external ZNOW process title.
