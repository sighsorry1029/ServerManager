# Private Valheim dedicated-server grave recall test

Use a Windows game installation of the target dedicated-server version with BepInEx installed. Run from the ServerManager source directory in PowerShell after building the mod. Supply a new output directory with about 3 GiB free.

```powershell
.\Tests\GraveRecallDedicated\Run.ps1 -FixtureSource $isolatedDedicatedServer -ModDll "$PWD\bin\Debug\ServerManager.dll" -Output $newOutputDirectory
```

The launcher copies the server runtime and BepInEx core. It creates a separate Unity identity, save directory, private world, port, password, config and plugin list. Only ServerManager and the probe load. The Discord integration stays disabled. No live game, player profile or Discord credentials are required. To verify a particular loader independently, pass `-BepInExPackPath` with the extracted package directory containing `winhttp.dll` and `BepInEx/core`. The probe builds against that package, and the launcher uses its core and bootstrap files. Check the actual loader and pack versions in each BepInEx log. Use `-BootstrapChunked` to begin the command phase after a clean save and restart. Use `-PreflightOnly` to verify native fixture construction without exercising a newly built command.

The test submits `sm:graverecall` with a missing character name and a missing Steam account via the game's registered terminal. The positive test calls the same world movement function with two fixture character IDs and a fixed facing direction. It uses a real Unity grave and native container bytes, plus six matching distant ZDOs, a busy grave and a foreign grave with the same display name. It checks overlapping requests, revocation, positions, distinct placement, identity and inventory preservation, then restarts the dedicated server and independently checks the saved world. A fresh and restarted world may assign different runtime ZDOIDs, so the restart assertions use unique per-grave metadata.

The offline fixture does not establish a Steam-authenticated player connection or send external Discord messages. It cannot confirm an active remote owner's acknowledgement, remote F5 permissions or Discord delivery. The busy container is set to the native open state without simulating a client click. Each output directory retains engine logs, a probe log for each phase, the exact tested DLL hashes and the restart expectations.
