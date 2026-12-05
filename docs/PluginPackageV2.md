# projectFrameCut external plugin package v2

Version 2 packages are ZIP archives. All paths use `/`, are relative to the archive root,
and are compared case-insensitively. The archive must contain:

- `metadata.json`
- `manifest.json`
- `manifest.sig`
- `publisher-chain.pem`
- `<PluginID>.dll.enc`
- `<PluginID>.dll.sig`
- every immutable dependency listed by `manifest.json`

`publisher-chain.pem` is ordered from the end-entity plugin signing certificate to its
issuer. The second certificate is the publisher CA. A packaged root certificate never
becomes trusted; trust anchors are supplied by the application.

`PublisherId` is the uppercase SHA-256 fingerprint of the publisher CA DER certificate.
`SigningCertificateFingerprint` is the uppercase SHA-256 fingerprint of the signing
certificate DER certificate. The signing certificate must use RSA (at least 2048 bits),
Digital Signature key usage, and the Code Signing EKU (`1.3.6.1.5.5.7.3.3`).

`IsAppLevelPlugin` declares whether the assembly implements the application-level plugin
API. `MaximumSupportedIsolationMode` declares the strongest supported mode as
`Containerized`, `Process`, or `None`. Legacy packages may omit the first field;
the maximum isolation mode defaults to `Containerized` when omitted.

The encryption password in `PluginKey` is the lowercase hexadecimal SHA-512 hash of the
signing certificate's RSA SubjectPublicKeyInfo DER. `<PluginID>.dll.enc` uses the existing
`FileCryptoService.EncryptToFileWithPassword` format. `PluginHash` is the lowercase
SHA-256 hash of the decrypted assembly.

`manifest.json` has this canonical logical shape:

```json
{
  "formatVersion": 2,
  "pluginId": "publisher.Plugin",
  "publisherId": "<publisher CA SHA-256>",
  "signingCertificateFingerprint": "<leaf SHA-256>",
  "pluginHash": "<decrypted assembly SHA-256>",
  "files": [
    { "path": "metadata.json", "sha256": "<file SHA-256>" }
  ]
}
```

For signing, serialize without whitespace in the property order shown above, lowercase all
fingerprints/hashes, normalize file paths, and sort `files` by ordinal path. `manifest.sig`
is a Base64 RSA-PKCS#1 SHA-256 signature over those UTF-8 bytes. `<PluginID>.dll.sig` is a
Base64 RSA-PKCS#1 SHA-256 signature over the decrypted assembly bytes.

`manifest.json`, `manifest.sig`, and host-managed `option.json` are not included in the
manifest file list. Runtime mutable files must be placed under `data/`; executable code and
dependencies must always be present in the signed file list.

The reference packer is `tools/PluginPackageUtility`. It keeps the signing private key
outside the application and generates the package files and signatures described above.

## Plugin trust options

Settings > Extensibility > Advanced includes controls to import or remove custom PEM/DER
CA certificates in both Debug and Release builds. Custom roots are stored in the application's
secure storage. With validation enabled, custom-root packages still require valid signatures
and publisher approval. The option to disable plugin trust validation is available only in Debug builds.

Disabling validation skips certificate, signature, file hash, revocation, and publisher
trust checks for user and project plugins. Reports return `Bypassed`, and installing a
bypassed package does not grant publisher trust. Managed packages still need valid
`metadata.json` and `<PluginID>.dll.enc`, decrypted with the metadata's `PluginKey`;
manifest, certificate chain, and signature files can be omitted. Package/API compatibility,
safe extraction, and isolation remain enforced. Reload plugins or restart to apply changes
to already loaded plugins. Release builds always enforce trust validation.

## External backend package v3

Format version 3 represents a pure external backend and does not contain an encrypted
plugin assembly. Its metadata sets `BackendKind` to `External`, sets
`IsAppLevelPlugin` to `false`, leaves `PluginKey` and `PluginHash` empty, and declares
at least one desktop launch target or `ExternalBackend.AndroidAssembly`. The desktop targets
under `ExternalBackend.Windows`, `ExternalBackend.MacOS`, and `ExternalBackend.Linux` contain
`EntryPoint`, `UseShellExecute`, and `CreateNoWindow`. `ExternalBackend.Capabilities` is the signed
capability-group declaration and must exactly match the catalog returned by the backend.

When `UseShellExecute` is false, an entry point must be absolute or a package-relative
file covered by the signed manifest. When it is true, the entry point is passed to the
platform shell unchanged and can identify an executable, URI handler, or supported
packaged-app activation target. The host app appends the standard plugin worker
arguments and authenticates the backend over a per-session named pipe.

A .NET backend can pass its activation arguments directly to
`ExternalPluginBackend.RunAsync(args, context => CreatePlugin(context))`. The runner parses
the same `plugin_worker`, pipe, token, session, parent-process, plugin-root, plugin-id, and
instance arguments used by the built-in worker. Other runtimes can implement the public
protobuf contracts from `projectFrameCut.Render.Contracts` directly.

The v3 canonical manifest inserts `backendKind` after `pluginId` and omits
`pluginHash` for external backends. Version 2 canonical manifests and their required
encrypted assembly files remain unchanged.

### Hosting a managed plugin with Headless

Set the platform `EntryPoint` to the published Headless executable, such as
`headless/projectFrameCut.exe` on Windows. Keep the Headless publish files in that
directory. Place `<PluginID>.dll` at the package root and retain the plugin's
dependency layout, including its `.deps.json` if present. The assembly must expose
the render plugin `PluginLoader` and match the signed metadata and capability
declaration. The host's standard `plugin_worker` activation selects the external
backend mode and supplies the pipe and session arguments.

A custom launcher can use `pjfc external_plugin_backend --pluginAssembly=<path>`
with the standard worker options. The assembly path can be absolute or relative to
`--pluginRoot`. The managed loader receives the host's locale and plugin root, and
the RPC session applies the host's configuration before calling `OnLoaded`.

### Hosting a managed plugin on Android

Set `ExternalBackend.AndroidAssembly` to the package-relative path of the managed
assembly, or pass `--backend External --android-assembly <path>` to the package utility.
Keep the assembly and its dependencies in the signed package, using the exact path
casing. Android starts the bundled worker through the existing Shizuku or ADB launch
flow. The worker loads `PluginLoader` through `plugin_worker` and connects over
authenticated loopback RPC.
