---
name: projectframecut-powershell
description: Use the projectFrameCut.PowerShell binary module to discover, create, open, connect to, inspect, edit, save, and disconnect projectFrameCut projects. Applies when the task asks an Agent to operate projectFrameCut through PowerShell rather than in-process APIs.
---

# projectFrameCut PowerShell

Use this Skill when the requested work should be performed through the `projectFrameCut.PowerShell` binary module. Windows installations bundle it at `<application install directory>/Public/PowerShell/projectFrameCut.PowerShell.psd1`; prefer the copy belonging to the target application. Shared assets are under `Public`: module files and their README in `Public/PowerShell`, and skills in `Public/Skills`. The source project is `tools/projectFrameCut.PowerShell/`. It covers two intentionally separate modes:

- Offline mode manages `.pjfc` project directories without opening the GUI.
- Connected GUI mode operates the project currently open in an authorized projectFrameCut window through RPC.

Do not treat the module as an in-process page API. It returns serialized snapshots, not `$page` or live `InnerClip` objects.

## Route the task

- Before first use, follow [module discovery and import](references/offline-projects.md#find-and-import-the-module). An installed application already supplies the module; a source checkout or separate publish is not required.
- For packaging, importing, offline project CRUD, templates, starting an app, or the local daemon/headless sessions, read [references/offline-projects.md](references/offline-projects.md).
- For authorization, named-pipe connection, timeline/assets/text/effects/history operations, read [references/gui-projects.md](references/gui-projects.md).
- For many related GUI edits saved as one history entry, read [references/batch-operations.md](references/batch-operations.md).
- For single-frame or frame-sequence visual review, read [frame sequence previews](references/gui-projects.md#frame-sequence-previews); for opening the render page, read [video delivery](references/gui-projects.md#video-delivery).
- For failures, reconnection, timeout, runspace, or security-sensitive handling, read [references/troubleshooting.md](references/troubleshooting.md).

## Common operating workflow

1. Decide whether the request is offline or requires the currently open GUI project.
2. For offline work, resolve the intended `ProjectRoot` explicitly when the default user-data location is not certain.
3. For GUI work, make sure the intended project is open, request authorization, and verify the returned `SessionId` with `Get-ProjectInfo` before mutating anything.
4. Read stable identifiers first: `TrackId`, `AssetId`, `ClipId`, `ProviderId`, `StyleId`, and the project frame rate.
5. Use the narrow cmdlet for the mutation. For many related writes to a writable local GUI project, prefer `Start-ProjectBatch` and `Complete-ProjectBatch`; import assets and register external sources first. Queries and `-PassThru` read staged data, so returned IDs remain usable within the batch. Keep single edits and unsaved-preview tasks on the ordinary path.
6. Use `-WhatIf` for destructive or uncertain writes, then execute the approved mutation with an explicit `-ChangeReason`.
7. Read back the affected state. Complete a batch with one `Complete-ProjectBatch -ChangeReason ...` before previewing or rendering; it already saves and creates one history entry, so do not immediately add a redundant `Save-Project`. Ordinary edits still require `Save-Project` unless the user requested an unsaved preview.
8. Use `Get-ProjectFramePreview` for single-frame review and `Export-ProjectFrameSequence` for consecutive frames: cover short timelines or inspect long timelines by scene, then inspect returned PNGs. For video delivery, use `pjfc gui --render {<target>|--continue} [options]` after saving. Render options prefill the page; omit `--output` for a manual start, or supply `--output=<file>` to render automatically and exit after success. `pjfc render` is an internal command; agents must not use it for previews or video delivery. See [frame sequence previews](references/gui-projects.md#frame-sequence-previews) and [video delivery](references/gui-projects.md#video-delivery).
9. Disconnect when the session is no longer needed.

## Non-obvious invariants

- Connected mode uses two RPC channels: Editing owns project state/history/saving; Rendering owns catalogs, previews, frame sequences, and audio. The module no longer relays edit requests through the GUI window.
- `Get-ProjectDaemon`/`Start-ProjectDaemon`/`Stop-ProjectDaemon` manage the local background daemon. `Start-Project -Daemon` (alias `-Headless`) and `Connect-ProjectFrameCut -Daemon` open a GUI-less editing+render session; the same daemon serves `Get/New/Rename/Remove-Project -Daemon`.
- Connected sessions are scoped to the current PowerShell runspace. A new successful connection replaces the old one; a failed replacement leaves the old connection intact.
- The authorization approval selects the target project. One-time approval creates both channels with a shared token; persistent authorization needs both `editing` and `rendering` service requests.
- In a Windows sandbox, pass the actual sandbox SID list to `Connect-ProjectFrameCut -AddSID $sandboxSids` for a one-time authorization request. Each entry is forwarded as `pjfc rpc_request --addSID=<SID>`; follow [the sandbox connection workflow](references/gui-projects.md#windows-sandbox-connection).
- All timeline positions and durations are project frames, not seconds. Convert using the frame rate from `Get-ProjectInfo`.
- Pixel geometry uses `WidthPixels`, `HeightPixels`, `XPixels`, and `YPixels`; do not reuse old pixel/time property names.
- Query `Get-ProjectEffectProviderField` or `Get-ProjectTextStyleField` before constructing `-Fields` hashtables.
- `Undo-ProjectHistory`, `Redo-ProjectHistory`, and `Restore-ProjectHistory` change the editing state but do not save it.
- Ordinary writes update the Editing service's in-memory state. The open GUI window polls the editing revision and applies external changes to the timeline/preview; local unsaved GUI edits keep priority until the editor is clean. Concurrent writers resolve to the last applied draft.
- A batch is a script-side draft owned by the current connection/runspace and cannot nest. `Stop-ProjectBatch` or disconnection discards it; neither undoes a batch already saved.
- A timeout or cancellation does not roll back a mutation that already started. Re-read ordinary edits before retrying. For a batch commit timeout, keep the same connection and retry only `Complete-ProjectBatch`; never replay the editing loop.
- Do not expose `PipeId`, `Token`, private keys, request files, or pipe names in logs or user-facing output.

## Completion report

Report the mode used, the project path or connected session, the changes made, whether `Save-Project` or `Complete-ProjectBatch` succeeded, and any runtime operation that was not verified. Do not claim that a static inspection, import, or command construction proves a GUI edit succeeded.
