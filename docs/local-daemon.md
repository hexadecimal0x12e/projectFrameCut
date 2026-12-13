# Local daemon

`pjfc daemon` is a desktop background process that opens project sessions over a named pipe
(Windows) or Unix domain socket (Linux). It is independent of the GUI process and is used by
both the GUI and `projectFrameCut.PowerShell`.

`pjfc daemon --start` launches it in the background and returns; `pjfc daemon --stop` (or
`--shutdown`) stops the running instance. Without those switches, `pjfc daemon` runs in the
foreground until Ctrl+C.

## Windows startup integration

The Windows package declares a hidden application entry (`Daemon`, PRAID
`<package-family>!Daemon`) backed by `workers\pjfc-daemon-worker.exe`. It has no Start-menu
entry and a `windows.startupTask` named `projectFrameCutDaemon`, enabled by default. The GUI
activates the daemon through its AUMID instead of launching a child process, so closing the
GUI does not terminate the daemon.

## Discovery

The daemon writes `<BasicDataPath>\daemon\daemon.json` containing the transport name, token,
process ID, and a stable server ID. GUI and PowerShell connect through
`DaemonRouteTransport`, which maps the existing HTTP-style routes:

- `projects` -> project management
- `sessions/<id>/editing` and `/assets` -> editing worker
- `sessions/<id>/render` -> render worker
- `sessions/<id>` -> lease control

## Settings

`daemon_UseLocalDaemon` (Misc settings, default on) controls whether the GUI opens local
projects through the daemon. If the daemon cannot start, the GUI falls back to the direct
local worker.

## Limits

One session per project. A second client gets `ProjectInUse`. The daemon starts the project's
editing worker; split rendering remains a client-side local renderer. Agent clients can use
`Start-Project -Daemon` (alias `-Headless`) or `Connect-ProjectFrameCut -Daemon` to get both
editing and render channels, and `Get/New/Rename/Remove-Project -Daemon` to manage the daemon
catalog. `Get-ProjectDaemon`, `Start-ProjectDaemon`, and `Stop-ProjectDaemon` control the
daemon process itself.
