# FilePayloadProvider RPC 能力

`FilePayloadProvider` 是主客户端向编辑服务提供的一个双工 RPC 能力：编辑服务不直接访问用户文件，而是保存一个由客户端发放的持久标识符，并在需要时通过同一连接向客户端请求字节范围。

它解决的是移动端（尤其是 Android）的核心问题：通过系统文件选择器得到的文件通常只有 `content://` URI，而 URI 的读取权限默认只在当前进程、当前会话有效。把文件复制到素材库或私有目录虽然能工作，但会为“引用原素材”这一本来不需要复制的方式产生成倍的空间浪费。

## 协议

协议类型位于 `projectFrameCut.Render.Contracts/FilePayloadProtocol.cs`：

- `FilePayloadCapabilityInfo`：能力描述（是否可用、是否持久、是否支持多选/拖拽、Provider 名称）。
- `FilePayloadDescriptor`：持久标识符 `Id` 及展示元数据（名称、大小、扩展名、MIME、修改时间）。`Id` 对使用者完全不透明。
- `IFilePayloadProvider`：客户端实现，包含 `PickAsync`、`ImportAsync`、`StatAsync`、`ReadAsync`、`ReleaseAsync`。
- `FilePayloadCallbackService`：把上述接口映射为 `RenderOperation.FilePayload*` 回调。
- 素材路径使用 `#FilePayload:<id>` 形式（`FilePayloadReference`），与真实文件路径、RPC 媒体源路径一样是保留前缀。

## 双工 RPC

编辑连接支持三种传输：命名管道、Unix socket / loopback、进程内直接传输。三者都实现了 `IRenderDuplexTransport`，服务端通过 `IRpcCallbackConnectionHost` 把客户端回调登记到 `FilePayloadProviderRegistry`。

客户端 `EditingClient` 在构造时：

1. 如果进程设置了 `EditingClient.DefaultFilePayloadProvider` 且传输支持双工，则安装 `FilePayloadCallbackService`。
2. 第一次编辑请求前自动发送 `RegisterFilePayloadProvider`，服务端记录该 ClientId 的能力。
3. 服务端处理 `PickFilePayloads`、`StatFilePayload`、`ReadFilePayload` 时，优先回调请求方，否则选择任一已注册且可用的 Provider。

新增的编辑操作：

| 操作 | 用途 |
| --- | --- |
| `GetFilePayloadCapability` | 查询当前连接是否提供该能力 |
| `RegisterFilePayloadProvider` | 登记能力描述 |
| `PickFilePayloads` | 让客户端弹出文件选择器 |
| `ImportFilePayloads` | 把服务端收到的路径/URI 转成持久标识符 |
| `StatFilePayload` | 读取标识符对应元数据 |
| `ReadFilePayload` | 按偏移读取字节范围 |
| `ReleaseFilePayload` | 释放标识符及持久权限 |

## 素材库接入

- `AssetItem.FilePayloadId` 会随素材库 JSON 持久化；`Path` 保存为 `#FilePayload:<id>`，不会被误当成真实文件。
- `AssetLibraryOperation.Import` 的新字段 `FilePayloadId` 存在时，服务端通过 Provider 读取元数据、探测、生成缩略图并计算内容哈希。视频探测和缩略图直接使用 Provider 流；音频/图片/字体等只接受路径的旧插件会写一个临时文件，该文件不属于素材库且不会长期保留。
- `FileInfo` / `ReadFile` 会按标识符向 Provider 请求字节范围，因此任何客户端都能拿到素材流。
- 显式选择“复制到素材库”时仍会复制一份，这是用户明确选择的行为；仅“引用原素材”才保留引用。
- 代理（proxy）对引用型素材不可用，因为代理本身就是一次完整转码。

## 渲染接入

- `FilePayloadSourceRuntime` 由 `RenderBackendService` 在挂接 `EditingStateClient` 时安装。
- 视频素材保留 `#FilePayload:<id>`，`PluginManager.CreateVideoSource` 通过编辑 RPC 的 `ReadFilePayload` 构造可随机访问的 `RemotePayloadStream`，再交给现有解码器（`FromStream`）。流按 256 KiB 分页缓存，不复制整个文件。
- 音频/图片/字体/矢量/字幕等只接受路径的组件会在渲染缓存目录临时展开（同样不属于素材库），以保持现有插件兼容。

## Android 实现

`AndroidFilePayloadProvider` 位于 `projectFrameCut/Platforms/Android`：

1. 使用 `Intent.ActionOpenDocument` + `Intent.CategoryOpenable` 打开系统文件选择器，支持多选和任意 MIME 类型。
2. 选择结果通过 `ContentResolver.TakePersistableUriPermission(uri, GrantReadUriPermission)` 持久化读取权限。
3. 把 `payload ID -> content URI` 映射写入应用私有目录的 `file-payloads.json`（Provider 自己的数据库）。
4. 读取时使用 `ContentResolver.OpenFileDescriptor` + `FileInputStream` 按范围读取，不复制文件。
5. `ReleaseAsync` 会删除数据库记录并释放持久 URI 权限。
6. 拖拽/其他来源的本地路径（`content://` 或普通路径）通过 `ImportAsync` 注册为持久标识符。

主程序启动时 `FilePayloadProviderService.Initialize()` 把 Provider 安装到 `EditingClient.DefaultFilePayloadProvider`。旧版系统或不支持的传输（例如 HTTP 远程会话）不会启用该能力，仍回退到原有的路径/上传方式。

## 已知限制

- 远程项目如果通过 HTTP 单工传输，无法接收 Provider 回调，因此不启用引用模式（仍按原逻辑复制/上传）。
- 引用型素材在其他设备或没有同一个 Provider 数据库的环境中不可读取；这是持久标识符的固有语义。
- 只接受文件路径的第三方插件仍需要临时展开文件；若长期需要零复制，需要这些插件支持流式输入。
