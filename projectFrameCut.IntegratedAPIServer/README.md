# Headless protobuf RPC

## Project management mode

```text
pjfc server --listen=http://0.0.0.0:32123 --token=<server-token> --dataRoot=<path> --sessionTimeoutSeconds=120
```

`--dataRoot` sets the user data directory. Create `pjfcServer.json` directly under that directory before starting the server.

```json
{
  "serverId": "e4737d4c-62ee-48a9-a03a-ea799a30402c",
  "displayName": "Editing server",
  "addresses": [
    "http://192.168.10.20:32123/",
    "http://10.10.0.20:32123/"
  ]
}
```

Generate a unique UUID per server and keep it when changing the name or addresses. List reachable HTTP(S) base URLs for the same running server in priority order. `--listen` controls binding, with `0.0.0.0` binding all IPv4 interfaces. Restart the server after changing the manifest.

Put each unpacked project in its own directory directly under `<path>/My Drafts`. Each project directory contains `project.pjfc` or the older `project.json`. Add the server under **Settings → Remote sources** using a reachable address and the server token.

The manager and its workers use `My Assets` and `My Templates` for shared assets and templates, `AppData` for settings and plugins, `AppData/logging` for logs, and `RenderCache` for the shared cache.

Clients can retrieve the manifest with `GET /server` and the server bearer token. The editor checks the server UUID before switching to another address and keeps the current session ID and token when it switches. After an interrupted write with an unknown result, check the server state before retrying.

RPC clients use `ProjectManagementClient` with `HttpRenderClientTransport` rooted at `/projects/`. Call `ListProjects`, then `OpenProjectSession` with the selected project ID. Use the returned session address and token for its `editing/rpc`, `render/rpc` and `render/artifact` endpoints. Send `RenewProjectSession` periodically and `CloseProjectSession` on exit through the session's `rpc` endpoint.

`CreateProject` accepts `Name`, `Width`, `Height`, and `FrameRate`. It creates an empty project under `My Drafts` and returns a catalog entry whose ID can be used to open a session.

`OpenProjectSession` starts an Editing worker and a Rendering worker. `OpenEditingSession` starts only the Editing worker and uses the same lease operations. The editor uses this session for **Split rendering**, reads the media manifest with `GetRenderProjectState` and `IncludeMedia`, and downloads listed files from `/sessions/{id}/media/{mediaId}` using the session token. The local renderer stores its cache under `RenderCache/Remoteing/<serverId>/<projectId>/`.

Local editors and remote sessions contend for the same project lock. An idle session closes after the configured timeout.

Windows x64 builds use the shared FFmpeg libraries under `FFmpeg/8.x_internal` beside the executable. Set `--ffmpegRoot=<directory>` on the manager to select a different FFmpeg shared-library directory for both workers.

## Asset libraries

| Library | Protobuf RPC | File download | Bearer token |
| --- | --- | --- | --- |
| Global | `POST /assets/rpc` | `GET /assets/{assetId}` | Server token |
| Project | `POST /sessions/{id}/assets/rpc` | `GET /sessions/{id}/assets/{assetId}` | Session token |

Root `HttpRenderClientTransport` at `/assets/` or `/sessions/{id}/assets/` and call `EditingClient.ManageAssetsAsync` for list, get, rename, remove, and proxy operations. Use `UploadAssetAsync` to stream a local file as Protobuf chunks and commit the import. In single-project mode, use the editing session ID from `GetProjectState` and the server token.

Downloads stream the original media and support `Range` and `If-None-Match`. Add `?thumbnail=1` to download the asset thumbnail.

The client stores downloaded files under `Remote Assets/<serverId>/`. The server's `index.json` maps each resource and file type to its current cached file and validator. Files are grouped under `globalAsset/<assetId>/`, `projectAsset/<projectId>/<assetId>/`, or `templates/<templateId>/`.

## Template library

`POST /editing/rpc` accepts `ListTemplates` and `GetTemplate` with the server token. `GetTemplate` accepts an optional ETag and returns `NotModified` if the package is unchanged. Store imported template packages and their listing metadata under `My Templates` in the server's user data directory.

## Single-project mode

On Windows it can be started from the CLI:

```text
pjfc-cli headless --listen=http://127.0.0.1:32123 --token=<32-or-more-characters> --projectRoot=<path>
```

```csharp
const string token = "replace-with-at-least-32-non-whitespace-characters";
await using var client = new RenderClient(
    new HttpRenderClientTransport(
        new Uri("http://127.0.0.1:32123/render"),
        token,
        "automation-client"),
    "automation-client");

HeadlessProjectSnapshot snapshot = await client.OpenHeadlessProjectAsync(
    new OpenHeadlessProjectRequest { ProjectRoot = @"D:\Projects\example" });
```

The same process hosts the project and render services. `POST /render/rpc` serves the render
backend and `POST /editing/rpc` serves project state (open/save/undo/history)
through the editing backend; both accept `application/x-protobuf` and require
`Authorization: Bearer <token>`. Preview artifacts returned by render
operations can be downloaded from
`GET /render/artifact/{sessionId}/{artifactId}` with the same bearer token. The editor
stores them under the returned project-relative `thumbs/` path in its local
remote-project cache and validates the advertised size and SHA-256 hash.
Every mutation carries a `HeadlessMutationPrecondition` copied from the latest snapshot. A stale revision or snapshot hash returns `RenderErrorCode.VersionConflict`; fetch a new snapshot before retrying. Changes remain in memory until `SaveHeadlessProjectAsync` is called.
