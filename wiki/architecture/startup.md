# Startup and ZNOW ownership

## Scope

Describe how `iNOW.exe` starts ZNOW while reserving iNOW-only persistence/customization work for after the ZNOW updater is launched.

## Current design

- `Program.Main` checks the GFN environment and single-instance mutex, selects a local persistent path, and initializes logging without downloading `directory.json`.
- The bundled updater is embedded as `SalsaNOW.ZNOWUpdater.exe` from `iNOW/SalsaNOW/Updater/ZNOWUpdater.exe`, extracted under `<globalDirectory>\Updater`, and launched before iNOW's extra setup.
- iNOW waits for `ZNOWUpdater.exe` to exit, detects the newly launched `ZNOW.exe`, then waits until its transient process descendants have been absent for an eight-second quiet window. Persistent ZNOW/custom desktop shell processes are excluded because they own the session and are expected to remain running.
- Only after this startup barrier does iNOW start the rclone restore/backup service and other customization work, including asynchronous Lively provisioning.
- If the updater cannot be extracted or started, iNOW uses its local fallback startup path; if the updater starts but ZNOW never appears or process-tree inspection fails, startup fails closed instead of applying customizations out of order.
- Upstream ZNOW exposes no explicit setup-complete IPC/readiness marker in the bundled updater contract, so the process-tree quiet window is the available practical barrier; target-session validation remains important.

## Key files

- `iNOW/SalsaNOW/Program.cs`
- `iNOW/SalsaNOW/Updater/ZNOWUpdater.exe`
- `iNOW/SalsaNOW/SalsaNOW.csproj`

## Constraints and open questions

- ZNOW updater/runtime behavior can only be verified in the target Windows/GeForce NOW session.
- The external update manifest and downloaded ZNOW payload are controlled outside this repository.
- Keep iNOW's console title distinct from the external ZNOW process title.
