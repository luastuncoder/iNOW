# Startup and ZNOW ownership

## Scope

Describe how `iNOW.exe` starts ZNOW while reserving iNOW-only persistence/customization work for after the ZNOW updater is launched.

## Current design

- `Program.Main` checks the GFN environment and single-instance mutex, selects a local persistent path, and initializes logging without downloading `directory.json`.
- The bundled updater is embedded as `SalsaNOW.ZNOWUpdater.exe` from `iNOW/SalsaNOW/Updater/ZNOWUpdater.exe`, extracted under `<globalDirectory>\Updater`, and launched before iNOW's extra setup.
- Once the updater process starts, iNOW suppresses its legacy app/Steam/Open-Shell startup to avoid a second SalsaNOW stack and preserve ZNOW's `Shutdown Session` menu.
- If the updater cannot be extracted or started, iNOW uses its local fallback startup path.
- Lively is launched asynchronously after the updater starts; it must not hold the ZNOW shell behind a large prerequisite install.

## Key files

- `iNOW/SalsaNOW/Program.cs`
- `iNOW/SalsaNOW/Updater/ZNOWUpdater.exe`
- `iNOW/SalsaNOW/SalsaNOW.csproj`

## Constraints and open questions

- ZNOW updater/runtime behavior can only be verified in the target Windows/GeForce NOW session.
- The external update manifest and downloaded ZNOW payload are controlled outside this repository.
- Keep iNOW's console title distinct from the external ZNOW process title.
