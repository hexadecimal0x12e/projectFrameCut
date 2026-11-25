# Headless protobuf RPC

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

The same process hosts two RPC endpoints. `POST /render/rpc` serves the render
backend and `POST /editing/rpc` serves project state (open/save/undo/history)
through the editing backend; both accept `application/x-protobuf` and require
`Authorization: Bearer <token>`. Preview artifacts returned by render
operations can be downloaded from
`GET /render/artifact/{sessionId}/{artifactId}` with the same bearer token. The editor
stores them under the returned project-relative `thumbs/` path in its local
remote-project cache and validates the advertised size and SHA-256 hash.
Every mutation carries a `HeadlessMutationPrecondition` copied from the latest snapshot. A stale revision or snapshot hash returns `RenderErrorCode.VersionConflict`; fetch a new snapshot before retrying. Changes remain in memory until `SaveHeadlessProjectAsync` is called.
