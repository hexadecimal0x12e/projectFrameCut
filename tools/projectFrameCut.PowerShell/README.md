# projectFrameCut.PowerShell

PowerShell 7.6.0+（Core）/ .NET 11 模块。既可以离线管理本地项目，也可以直接连接运行中的 Editing 和 Render RPC 服务编辑当前项目。模块不再通过 GUI 的 `InvokeGuiProject` 遥控器转发编辑请求：编辑状态由 Editing 服务持有，预览、缩略图、帧序列和音频由 Render 服务生成。

## 打包和导入

Windows 应用附带的公共资产位于 `<应用程序目录>/Public`：模块及其依赖在 `Public/PowerShell`，Agent skills 在 `Public/Skills`。已定位应用安装目录 `$installDir` 后可以直接导入：

```powershell
Import-Module -Name (Join-Path $installDir 'Public/PowerShell/projectFrameCut.PowerShell.psd1')
```

需要单独发布模块时：

```powershell
dotnet publish projectFrameCut.PowerShell.csproj -f net11.0-windows10.0.19041.0 -c Release -o ./artifacts/projectFrameCut.PowerShell
Import-Module ./artifacts/projectFrameCut.PowerShell/projectFrameCut.PowerShell.psd1
Get-Command -Module projectFrameCut.PowerShell
```

在 Linux 或 macOS 上将目标框架改为 `net11.0`。

分发整个输出目录，保留 Contracts、RpcClient 和 protobuf 依赖。调用方自行安装 PowerShell；不需要安装模块到系统目录，也不会自动修改 Profile。

## 离线项目管理

离线命令不需要启动主 App。默认通过 `pjfc user_data_root` 获取用户数据根目录，并管理其中的 `My Drafts`；可以用 `-ProjectRoot` 指定其他项目集合目录。

```powershell
Get-Project
$project = New-Project -Name Demo -Width 1920 -Height 1080 -FrameRate 60 -PassThru
Rename-Project -Project $project.Path -NewName Demo2 -PassThru
Remove-Project -Project $project.Path -WhatIf
```

从 JSON 模板创建前可以查看变量，并通过 Hashtable 填充。缺少且没有默认值的变量会在交互式终端中询问；非交互宿主应完整提供 `-Variables`。

```powershell
Get-ProjectTemplateVariable ./template.json
New-Project -Name Opening -Template ./template.json -Variables @{ title = 'Opening'; width = 1920 }
```

Windows 会直接枚举兼容的已安装 AppX 包并激活项目记录的 `LastOpenAppIdentifier`，也可以用 `-Instance` 覆盖。不会启动实例选择器。

```powershell
Get-ProjectInstance
Start-Project -Project 'D:\Video Projects\demo.pjfc'
Start-Project -Project 'D:\Video Projects\demo.pjfc' -Instance 'someAuthor.SomeApp'
```

Linux 和 macOS 不枚举 AppX；此时 `-Instance` 必须是目标 `pjfc` 可执行文件路径。

```powershell
Start-Project -Project '/data/demo.pjfc' -Instance '/opt/projectFrameCut/pjfc'
```

## 连接

模块同时建立两个 RPC 通道：

- **Editing**：项目状态、历史、素材库、效果面板和保存。
- **Rendering**：内容目录、帧预览、帧序列、缩略图和音频。

在目标窗口打开项目，然后请求授权：

```powershell
Connect-ProjectFrameCut -Name 'Batch editor' -Author 'Me' -Purpose '批量编辑当前项目'
# 一次性授权只让 GUI 负责批准；实际连接的是 Editing + Rendering 两条独立服务管道，不经过 GUI RPC。
# 一次性授权只让 GUI 负责批准；实际连接的是 Editing + Rendering 两条独立服务管道，不经过 GUI RPC。
```

默认执行 `pjfc rpc_request --wait`。一次批准会使用同一个令牌创建 Editing 和 Rendering 两条管道（`projectFrameCut-rpc-<token>-editing_rpc` 和 `...-rendering_rpc`），模块随即连接两者。可选 `-ExecutablePath`、`-RequestDirectory`、`-TimeoutSeconds`（默认 300）。请求目录必须与目标应用配置一致。批准请求的窗口决定目标项目。

Windows 沙盒需要额外管道权限时，传入实际沙盒 SID 数组：

```powershell
Connect-ProjectFrameCut -Name 'Agent' -Author 'Me' -Purpose '编辑当前项目' -AddSID $sandboxSid1,$sandboxSid2
```

`-AddSID` 为可选 `string[]`，逐项转发为 `rpc_request --addSID=<SID>`，仅用于 Windows 一次性授权请求。SID 由 CLI 校验、去重，并为本次批准创建的 Editing 和 Rendering 两条管道同时追加读写权限；仍需应用审批和令牌校验。

持久授权客户端直接使用独立 cmdlet；它会分别为 Editing 和 Rendering 申请服务管道：

```powershell
Connect-ProjectFrameCutPersistent -ClientId '<ClientId>' -PrivateKey '.\pjfc-client-private.pem'
```

可选 `-ExecutablePath`、`-RequestDirectory` 和 `-TimeoutSeconds`。该命令通过两次 `pjfc rpc_request --wait --service=editing|rendering` 获取由客户端公钥加密的新管道信息，再连接到当前授权项目。两次请求都需要相同的持久客户端授权。

也可以直接使用目标项目窗口生成的管道令牌：

```powershell
Connect-ProjectFrameCut -PipeId $pipeId
# 或指定完整管道名（模块会从名称中提取令牌）：
Connect-ProjectFrameCut -PipeName 'projectFrameCut-rpc-<token>-editing_rpc'
Connect-ProjectFrameCut -PipeId '<token>' -Token '<token>'
```

`PipeId` 是 64 位十六进制令牌，两条管道共享该令牌。不要公开令牌。每个运行空间拥有一个当前连接；新连接验证失败会保留原连接。连接要求 Editing 和 Rendering 两个服务都可用；只创建单一管道的旧授权不再受支持。

## 本地守护程序和无头项目会话

本地后台守护程序独立于 GUI 运行，按需为项目启动 Editing 和 Rendering 服务。模块可以直接查询、启动和关闭它，并通过它管理或打开本地项目，整个过程不会显示 GUI。

```powershell
Get-ProjectDaemon                 # 只查询，不自动启动
Start-ProjectDaemon               # 已在运行则直接返回
Get-Project -Daemon               # 列出守护程序目录中的本地项目
New-Project -Daemon -Name Demo -Width 1920 -Height 1080 -FrameRate 60
Connect-ProjectFrameCut -Daemon -Project Demo
Get-ProjectInfo
Stop-ProjectDaemon
```

`Start-Project -Daemon`（别名 `-Headless`）会打开项目会话并立即连接会话的 Editing 和 Rendering 通道，适合批量处理或无界面的自动化。`-Project` 接受项目名称、项目 ID，或任意本地 `.pjfc` 路径；路径不在守护程序的 `My Drafts` 目录下时直接按本地路径打开。会话由当前连接持有，`Disconnect-ProjectFrameCut` 或关闭 Runspace 时会关闭会话。

```powershell
$session = Start-Project -Daemon -Project 'D:\Video Projects\demo.pjfc'
Get-ProjectInfo
Save-Project
Disconnect-ProjectFrameCut
```

同时只能打开同一个项目的一个会话；第二个会话返回 `ProjectInUse`。`Get-Project -Daemon` 在守护程序未运行时会启动它，但不会创建会话；`Get-ProjectDaemon` 只读取状态。`Stop-ProjectDaemon -PassThru` 返回是否实际停止了守护程序。

## 远程 HTTP RPC 和多项目服务器

模块内置 HTTP Transport，可以直接连接 `projectFrameCut.IntegratedAPIServer` 暴露的 `/editing/rpc` 和 `/render/rpc`。连接后使用与命名管道相同的编辑、预览和导出命令，RPC 客户端逻辑完全复用。

单项目 headless 服务（`pjfc headless --projectRoot=... --listen=http://127.0.0.1:8090 --token=...`）：

```powershell
Connect-ProjectFrameCut -Server 'http://127.0.0.1:8090' -Token $serverToken
Get-ProjectInfo
Disconnect-ProjectFrameCut
```

多项目服务器（`pjfc server ...`）会在 `/server` 返回清单，并提供 `/projects/rpc` 项目管理入口。`Get/New/Rename/Remove-Project` 复用离线项目管理命令，只需额外指定 `-Server` 和 `-Token`；`Get-Project` 返回的 `Server`/`RemoteProjectId` 可用于后续命令或管道输入。

```powershell
Get-Project -Server $server -Token $serverToken
$project = New-Project -Name Demo -Width 1920 -Height 1080 -FrameRate 60 -Server $server -Token $serverToken -PassThru
Rename-Project -Server $server -Token $serverToken -ProjectId $project.RemoteProjectId -NewName Demo2 -PassThru
Remove-Project -Server $server -Token $serverToken -ProjectId $project.RemoteProjectId -WhatIf

# 管道输入
Get-Project -Server $server -Token $serverToken |
    Rename-Project -Server $server -Token $serverToken -NewName 'Renamed'
```

`Start-Project -Server ... -Project <项目 ID 或名称>` 会在项目服务器上创建远程会话，然后自动连接该会话的 Editing 和 Rendering 通道；后台会续租会话，`Disconnect-ProjectFrameCut` 或关闭 Runspace 时发送关闭请求。也可以使用 `Connect-ProjectFrameCut -Server ... -Token ... -ProjectId <ID>` 直接打开并连接会话。

```powershell
$session = Start-Project -Server $server -Token $serverToken -Project Demo
$session.RemoteSessionId
Get-ProjectInfo
# 远程预览/导出返回的 Path 已下载到本机临时目录
Get-ProjectFramePreview -FrameIndex 30
```

远程项目中的 `FilePath` 和项目根目录是服务器端路径。`Add-ProjectAsset` 会把本地文件分块上传到服务器后再导入；`Add-ProjectClip -FilePath` 和矢量文件导入仍按服务器可访问的路径解析，建议先上传素材，再用 `-AssetId` 创建片段。

```powershell
Get-ProjectInfo
$track = Add-ProjectTrack -PassThru
$asset = Add-ProjectAsset -FilePath ./input.mp4 -Name '素材' -PassThru
$clip = Add-ProjectClip -TrackId $track.TrackId -AssetId $asset.AssetId -StartFrame 0 -DurationFrames 120 -PassThru
Set-ProjectClip -ClipId $clip.ClipId -Name '开场' -StartFrame 30 -ChangeReason '调整开场片段'
Get-ProjectClip -TrackId $track.TrackId | Remove-ProjectClip -WhatIf
Get-ProjectEffectProviderType
Get-ProjectTextStyle
Get-ProjectHistory
Undo-ProjectHistory -PassThru
Redo-ProjectHistory
Restore-ProjectHistory -SnapshotId '<SnapshotId>' -PassThru
Save-Project
Disconnect-ProjectFrameCut
```

时间参数均为项目帧，字幕条目的 `StartMilliseconds/EndMilliseconds/OffsetMilliseconds` 使用源内容内的毫秒。尺寸和位置分别用 `WidthPixels/HeightPixels/XPixels/YPixels`。查询名称按不区分大小写的子串匹配。动态字段用 `-Fields @{ FieldId = Value }`，先用 `Get-ProjectEffectProviderField -TypeName ...` 或 `Get-ProjectTextStyleField -StyleId ...` 查询字段。

### 脚本模板

Windows 应用中的脚本模板使用 Sandy/AppContainer 启动本机安装的 PowerShell Core 7.6+，自动导入随应用分发的模块并连接目标项目。模板脚本无需自行连接或断开 RPC。

在模板库中可以制作纯脚本模板；从项目导出模板时也可以附加脚本。模板包使用 `script.ps1`，执行前先应用模板基础数据。在已有项目中，脚本在基础片段放置完成后执行。

通过 `$TemplateParameters['参数名']` 读取配置。数字、整数、布尔和 JSON 保留类型，文件参数解析为文件路径。例如，定义一个名为 `Video` 的文件参数：

```powershell
$track = Add-ProjectTrack -PassThru
Add-ProjectClip -TrackId $track.TrackId -FilePath $TemplateParameters['Video'] -StartFrame 0 -DurationFrames 120
```

脚本可以自行使用 `Start-ProjectBatch`、`Complete-ProjectBatch` 和 `Stop-ProjectBatch`。出错或取消会保留已经完成的修改，未提交的 Batch 随连接断开丢弃。是否调用 `Save-Project` 由脚本决定。

执行对话框实时显示 stdout/stderr，支持复制日志，完成、失败或取消后由用户手动关闭。界面保留最近 131072 个字符，截断时在开头显示省略号；控制台内容不会逐条写入应用日志。

`Add-ProjectClip` 必须指定已有 `TrackId`，并在 `-FilePath` 与 `-AssetId` 中二选一，素材参数不接受空值或纯空白；默认起点 0。文件路径相对 PowerShell 当前文件系统位置解析；素材导入复制到项目 assets 目录，移除素材记录不会删除源文件。复制片段默认放到源片段末尾，使用独立的效果实例。

写命令支持 `-WhatIf/-Confirm`、`-PassThru` 和 `-ChangeReason`，默认以 cmdlet 名称记录更改原因且不输出结果。所有项目命令支持 `-TimeoutSeconds`（默认 60）。项目关闭后连接失效，必须重新连接；模块不会自动重试写请求。超时或取消不能回滚已经开始执行的修改，可查询项目确认最终状态。

`-ChangeReason` 可用于记录更详细的更新原因。此原因会在用户的UI上显示，也可以在历史记录里查询到。如果不指定此参数，将使用默认的预设值。

`Get-ProjectHistory` 返回当前快照状态和完整历史节点列表。历史节点包含前后继快照、保存时间、变更原因和操作者。Undo、Redo 和 Restore 只切换当前编辑会话的历史状态，不会隐式调用 `Save-Project`；Redo 遇到多个分支时选择保存时间最新的后继。

## 片段属性和几何

`Get/Set-ProjectClipProperties -ClipId ...` 管理常规、来源和音频属性：

| 参数 | 用途 |
| --- | --- |
| `Name/ClipColor` | 名称、时间线显示颜色；颜色用 `#RRGGBB` 或 `#AARRGGBB`，空字符串重新生成默认颜色 |
| `AllowFreeScaleResize` | 自由缩放开关 |
| `ExtendToWholeDraft` | 自动延展至整个草稿；启用时要求无限长度片段独占副轨 |
| `TargetDecoder/HDRBrightnessOffset` | 视频解码器 ID、HDR 亮度偏移（-1 到 1） |
| `AudioEnabled/AudioVolume/DetachAudio` | 音频开关、音量（0 到 1）、视频生成音轨解绑 |
| `Red/Green/Blue/Alpha` | 纯色片段的颜色；RGB 为 0–65535，Alpha 为 0–1 |
| `MaskSourceType/SourceArguments` | 遮罩来源和参数；参数使用不带 `Source.` 前缀的 Hashtable |
| `AntiAliasMode` | 文本、字幕和矢量来源的 `Default/None/SSAA2x/SSAA4x/SSAA8x` 抗锯齿设置 |

只修改显式传入的属性。查询返回 `AudioClipId`、音频状态和来源参数；解绑的返回值另包含 `DetachedAudioClipId`。属性只接受适用的片段类型。

```powershell
Get-ProjectClipProperties -ClipId $clip.ClipId
Set-ProjectClipProperties -ClipId $clip.ClipId -ClipColor '#FF6699CC' -AudioVolume 0.5
Set-ProjectClipProperties -ClipId $clip.ClipId -TargetDecoder HDRDecoderContextFP16 -HDRBrightnessOffset 0.2
$properties = Set-ProjectClipProperties -ClipId $clip.ClipId -DetachAudio -PassThru
```

`Get/Set-ProjectClipGeometry -ClipId ...` 统一管理显示几何，适用于视频、图片、文本、字幕、纯色、矢量和遮罩片段：

- `WidthPixels/HeightPixels/XPixels/YPixels/RotationDegrees`：尺寸、位置和旋转角度。
- `CropEnabled/CropXPixels/CropYPixels/CropWidthPixels/CropHeightPixels/CropRotationDegrees`：裁切开关、矩形和旋转角度。

裁切坐标为非负像素，宽高为正像素；传入裁切矩形时，用 `-CropEnabled $true` 启用。裁切默认将输出尺寸设为裁切尺寸，同一次调用可用 `WidthPixels/HeightPixels` 指定最终显示尺寸。静态几何写入会清除对应 Clip 参数节点的覆盖值和绑定。裁切与属性面板共享内部 Crop 状态。

查询按项目尺寸解析尚未显式设置的宽高，并通过 `AutomaticWidth/AutomaticHeight` 标识。只修改位置或旋转时保留这些自动尺寸。

`Set-ProjectClip` 和 `Set-ProjectVectorClip` 的显示尺寸、位置、旋转参数已迁移到 `Set-ProjectClipGeometry`；创建命令仍接受初始几何参数。`Set-ProjectClip` 继续设置名称、轨道、时间和文件来源，矢量画布/视口等内容参数继续使用 `Set-ProjectVectorClip`。

```powershell
Get-ProjectClipGeometry -ClipId $clip.ClipId
Set-ProjectClipGeometry -ClipId $clip.ClipId -WidthPixels 640 -HeightPixels 360 -XPixels 100 -YPixels 80 -RotationDegrees 15
Set-ProjectClipGeometry -ClipId $clip.ClipId -CropEnabled $true -CropXPixels 20 -CropYPixels 10 -CropWidthPixels 600 -CropHeightPixels 320
```

## 文字和字幕参数

`Get/Set-ProjectTextClipArgument` 和 `Get/Set-ProjectSubtitleClipArgument` 使用片段的 `ArgumentFields`，并校验对应片段类型。查询支持 `-FieldId`，返回的 `Fields` 包含字段类型、当前静态值、范围、选项和绑定来源。

```powershell
(Get-ProjectTextClipArgument -ClipId $text.ClipId).Fields
Set-ProjectTextClipArgument -ClipId $text.ClipId -Fields @{
    'TextStyle.Text' = '新的标题'
    'TextStyle.FontSize' = 96
}

(Get-ProjectSubtitleClipArgument -ClipId $subtitle.ClipId).Fields
Set-ProjectSubtitleClipArgument -ClipId $subtitle.ClipId -Fields @{
    'SubtitleStyle.FontSize' = 48
    'SubtitleStyle.FillR' = 65535
    'SubtitleStyle.FillG' = 65535
    'SubtitleStyle.FillB' = 0
    'SubtitleStyle.Alignment' = 'Center'
    'SubtitleStyle.BottomMargin' = 80
}
Set-ProjectSubtitleClipArgument -ClipId $subtitle.ClipId -ResetToDefaults
Save-Project
```

文字字段使用 `TextStyle.` 前缀，具体字段随样式 provider 变化，以查询结果为准。字幕字段使用 `SubtitleStyle.` 前缀，支持 `FontName/FontStyle/FontSize`、`FillR/FillG/FillB/FillA`、`StrokeR/StrokeG/StrokeB/StrokeA/StrokeThickness`、`X/Y/Rotation`、`CharacterSpacing/WordSpacing/LineSpacing`、`Alignment/BottomMargin/WrappingWidth`。RGB 通道为 0–65535，透明度为 0–1，尺寸和偏移使用像素，旋转使用角度；`WrappingWidth = 0` 恢复自动换行宽度。

设置会保存 Clip 参数节点的静态覆盖，并清除所设字段的输入绑定；`-ResetToDefaults` 清除该节点全部覆盖和绑定，恢复片段自身的值。设置命令支持 `-WhatIf/-ChangeReason/-PassThru`。动态绑定继续使用 `Set-ProjectClipEffectBinding -ClipId ... -FieldId ...`，省略 `ProviderId` 即操作同一个 Clip 参数节点。

## 特殊片段

以下创建命令均要求已有 `TrackId`，支持 `Name/StartFrame/DurationFrames/WidthPixels/HeightPixels`，默认第 0 帧开始、持续 300 帧、使用项目尺寸。

```powershell
$solid = Add-ProjectSolidColorClip -TrackId $track.TrackId -Red 65535 -Green 0 -Blue 0 -Alpha 0.8 -PassThru
Add-ProjectEmptyVideoClip -TrackId $track.TrackId
Get-ProjectMaskSourceType
$mask = Add-ProjectMaskClip -TrackId $track.TrackId -SourceType Blur -SourceArguments @{ Sigma = 8 } -PassThru
Set-ProjectClipProperties -ClipId $mask.ClipId -SourceArguments @{ Sigma = 12 }
```

纯色默认为不透明白色。空视频源为透明画面。`Get-ProjectMaskSourceType` 返回可用来源及字段，遮罩的几何通过 `Set-ProjectClipGeometry` 调整。

## 字幕内容和时间

| 命令 | 用途 |
| --- | --- |
| `Get-ProjectSubtitleClip [-ClipId ...] [-TrackId ...]` | 查询字幕片段及条目，不返回样式 |
| `Add-ProjectSubtitleClip -TrackId ... [-FilePath ...] [-Cues ...]` | 创建空字幕、导入字幕文件或从条目数组创建 |
| `Set-ProjectSubtitleClip -ClipId ... [-FilePath ...] [-Cues ...] [-OffsetMilliseconds ...] [-FitLength]` | 替换条目、整体偏移和适配片段长度 |
| `Get-ProjectSubtitleCue -ClipId ... [-CueId ...]` | 查询条目 ID、起止毫秒和 Markdown 内容 |
| `Add-ProjectSubtitleCue -ClipId ... -StartMilliseconds ... -EndMilliseconds ... -Markdown ...` | 添加条目 |
| `Set-ProjectSubtitleCue -ClipId ... -CueId ...` | 修改 `StartMilliseconds/EndMilliseconds/Markdown` |
| `Remove-ProjectSubtitleCue -ClipId ... -CueId ...` | 删除条目 |

`FilePath` 支持 SRT、VTT、ASS、SSA；可用 `EncodingName` 指定文件编码。`Cues` 为 Hashtable 数组，字段为 `StartMilliseconds/EndMilliseconds/Markdown` 和可选 `CueId`，不能与 `FilePath` 同时使用。条目时间位于源内容内，要求起点非负、结束晚于开始且条目互不重叠；条目 ID 必须唯一。导入现有片段时保留其样式；创建时使用默认样式。`OffsetMilliseconds` 可为负值，最终时间仍须非负。

```powershell
$sub = Add-ProjectSubtitleClip -TrackId $track.TrackId -FilePath './captions.srt' -PassThru
$cue = Add-ProjectSubtitleCue -ClipId $sub.ClipId -StartMilliseconds 5000 -EndMilliseconds 7000 -Markdown '**开场**' -PassThru
Set-ProjectSubtitleCue -ClipId $sub.ClipId -CueId $cue.CueId -EndMilliseconds 7500
Set-ProjectSubtitleClip -ClipId $sub.ClipId -OffsetMilliseconds 500 -FitLength
```

## 时间线编辑

```powershell
$track = Add-ProjectTrack -PassThru
$subTrack = Add-ProjectSubTrack -PassThru
$parts = Split-ProjectClip -ClipId $clip.ClipId -FrameIndex 60 -PassThru
$group = Join-ProjectClip -ClipIds $parts.ClipId -Name '片段组' -PassThru
Split-ProjectClipGroup -ClipId $group.ClipId
Remove-ProjectTrack -TrackId $track.TrackId -WhatIf
```

`Add-ProjectTrack` 添加主轨道，`TrackId` 范围为 0–9999；`Add-ProjectSubTrack` 添加辅轨道，`TrackId` 从 10000 起。省略 `TrackId` 时在对应组末尾创建，使用 `-PassThru` 返回轨道 ID。两者均支持 `-WhatIf/-ChangeReason`。

拆分位置使用项目时间线帧号，并按变速后的源位置拆分、迁移边缘转场，返回左右两个片段。组合遵循界面行为：全部为矢量组件片段时合并为矢量组，其余片段生成分组标记；主轨和副轨不能混合组合。拆组支持分组标记及时间线矢量组。删除轨道会同时删除轨道内的片段并重新编号；完成后重新查询轨道 ID。

## 外部来源

```powershell
$source = Add-ProjectExternalSource -FilePath './external-source' -PassThru
Get-ProjectExternalSource
Set-ProjectExternalSource -ImportId $source.ImportId -Loaded $false
Set-ProjectExternalSource -ImportId $source.ImportId -Loaded $true
$external = Add-ProjectExternalSourceClip -ImportId $source.ImportId -SourceId 'main' -SourceKind Video -TrackId $track.TrackId -PassThru
Remove-ProjectExternalSource -ImportId $source.ImportId -WhatIf
```

`FilePath` 接受来源目录或 `external-source.json` 清单路径。`Add` 默认加载来源，可用 `-Loaded $false` 只导入；`-ReplaceImportId` 显式替换同清单 ID 的已有来源。`Get` 返回 `Kind=Project/Rpc`、加载状态、错误，以及 `VideoSources/AudioSources/MaskSources`。RPC 来源使用 `ClientId` 代替 `ImportId` 来加载、卸载、移除或创建片段。

`Add-ProjectExternalSourceClip` 必须指定 `SourceId`、`SourceKind Video/Audio/Mask`，支持初始几何、时间和 `SourceStartFrame`；遮罩还支持 `SourceArguments`。来源必须已成功加载。加载状态属于当前会话，来源导入和移除会更新项目中的来源索引。

## 转场

```powershell
Get-ProjectTransformType
Get-ProjectTransformType -Audio
Get-ProjectClipTransform -ClipId $clip.ClipId
Set-ProjectClipTransform -ClipId $clip.ClipId -Side Right -TypeName Fade -InputMode OneInput -DurationFrames 30
Set-ProjectClipTransform -ClipId $clip.ClipId -Side Right -Enabled $false
Get-ProjectClipTransformPreview -ClipId $clip.ClipId -Side Right
Remove-ProjectClipTransform -ClipId $clip.ClipId -Side Right
```

具体 `TypeName` 以查询结果为准。`Set` 支持 `InputMode OneInput/TwoInput`、`DurationFrames`、`RenderOrder BeforeEffects/AfterEffects`、`Enabled`、`Fields` 和 `ResetToDefaults`。创建时必须指定类型；修改时可省略类型并保留已有字段。省略输入模式时沿用已有模式，创建时优先使用可用的双输入模式。双输入转场自动匹配同层相邻片段，并按可用时长裁定最终长度。

查询返回实际拥有转场的 `OwnerClipId`、邻接片段、provider、配置时长和解析时长。画面转场预览返回视频文件 `Path`；预览使用当前 Editing 状态中的转场配置，请先 `Set-ProjectClipTransform`。

## 项目设置

```powershell
Get-ProjectSettings
Set-ProjectSettings -FrameRate 60 -WidthPixels 1920 -HeightPixels 1080 -EnableHDR $true -HdrMaximumBrightness 1000 -SdrClipBrightness 100
Set-ProjectSettings -CoverFilePath './cover.png' -WriteCoverAsFirstFrame $true
Set-ProjectSettings -UserDefinedProperties @{ Author = 'Me'; ObsoleteKey = $null }
Set-ProjectSettings -ClearCover
Save-Project
```

封面导入项目的 `assets/covers` 目录；清除封面时同时关闭封面写入首帧。自定义属性按键更新，null 删除键。帧率修改沿用界面设置行为，片段时间线位置仍以项目帧表示。所有编辑命令通过项目历史流程记录修改，最后显式调用 `Save-Project`。

## 时间线批注

批注保存在项目 `Properties["Annotations"]` 的 JSON 数组中，归属于指定轨道，位置使用项目帧。界面右键时间线的“批注...”也能添加、编辑和删除同一个数组。

```powershell
Get-ProjectAnnotation -TrackId 0
$annotation = Add-ProjectAnnotation -TrackId 0 -Text '这里需要重新配音' -Frame 120 -PassThru
Set-ProjectAnnotation -Id $annotation.Id -Text '改到 150 帧' -Frame 150
Set-ProjectAnnotation -Id $annotation.Id -TrackId 1
Remove-ProjectAnnotation -Id $annotation.Id
Save-Project
```

`Add-ProjectAnnotation` 省略 `-Color` 时会随机选择一种不与已有片段或批注重复的颜色；也可以传入 `#RRGGBB` 或 `#AARRGGBB`。`Get-ProjectAnnotation` 支持按 `-Id`、`-TrackId` 或 `-Frame` 过滤。`Set-ProjectAnnotation` 可以修改文本、所在轨道、帧位置和颜色。批注属于项目设置，修改同样会记录到项目历史；删除轨道时该轨道的批注一并删除。

## 矢量剪辑与组件

`VectorContentClip.cs` 中的可编辑画布类型是 `VectorCanvasClip`。画布剪辑默认使用项目尺寸，可包含多个组件；`VectorComponentClip` 默认按组件内容计算视口和显示边界。

| 命令 | 用途 |
| --- | --- |
| `Get-ProjectVectorComponentType [-TypeName ...] [-Name ...]` | 查询可用组件类型（含插件组件和 `ComponentGroup`）；默认参数由 Render 后端在反序列化时补齐，因此 `DefaultParameters` 为空 |
| `Get-ProjectVectorClip [-ClipId ...] [-TrackId ...] [-Name ...]` | 查询矢量剪辑、画布、视口和组件快照 |
| `Add-ProjectVectorCanvasClip -TrackId ... [-Components ...]` | 创建空画布或带初始组件的画布 |
| `Add-ProjectVectorComponentClip -TrackId ... -TypeName ... [-Parameters ...]` | 创建独立组件剪辑 |
| `Add-ProjectVectorComponentClip -TrackId ... -FilePath ...` | 从 SVG 或组件 JSON 创建组件剪辑 |
| `Import-ProjectVectorFile -FilePath ...` | 只解析 SVG/组件 JSON，返回组件结构而不创建剪辑 |
| `Set-ProjectVectorClip -ClipId ...` | 设置名称、轨道、时间、抗锯齿，以及组件剪辑的画布和视口 |
| `Get-ProjectVectorComponent -ClipId ... [-ComponentId ...] [-ParentComponentId ...] [-TypeName ...]` | 递归查询组件，返回所属剪辑、父组和组件 ID |
| `Add-ProjectVectorComponent -ClipId ... -TypeName ... [-Parameters ...] [-ParentComponentId ...] [-Index ...]` | 添加组件或分组；省略父组时添加到根列表 |
| `Set-ProjectVectorComponent -ClipId ... -ComponentId ... [-Name ...] [-Parameters ...] [-Index ...] [-ResetToDefaults]` | 修改组件参数、名称和同级顺序，或恢复默认参数 |
| `Remove-ProjectVectorComponent -ClipId ... -ComponentId ...` | 删除组件；删除分组时同时删除组内组件 |

创建剪辑必须指定已有 `TrackId`，默认从第 0 帧开始、持续 300 帧。创建命令支持初始 `WidthPixels/HeightPixels/XPixels/YPixels/RotationDegrees`；后续显示几何使用 `Set-ProjectClipGeometry`。创建和设置剪辑都支持 `Name/StartFrame/DurationFrames/SourceStartFrame/AntiAliasMode`。`AntiAliasMode` 可选 `Default/None/SSAA2x/SSAA4x/SSAA8x`。

组件剪辑另支持 `CanvasWidthPixels/CanvasHeightPixels/SourceLengthFrames/Viewport`。`Viewport` 为 `@(x, y, width, height)`，宽高必须为正；`SourceLengthFrames` 是源内容长度，独立于时间线上的剪辑长度。`Set-ProjectVectorClip -UpdateBounds` 根据组件重新计算视口，不能同时指定 `Viewport`。修改组件时默认更新组件剪辑的边界，可通过 `-UpdateBounds $false` 保留当前视口；画布尺寸由剪辑自身的宽高控制。

```powershell
Get-ProjectVectorComponentType
(Get-ProjectVectorComponentType -TypeName Rectangle).DefaultParameters

$track = Add-ProjectTrack -PassThru
$canvas = Add-ProjectVectorCanvasClip -TrackId $track.TrackId -Name '矢量画布' `
  -DurationFrames 120 -Components @(
    @{ TypeName = 'Rectangle'; Name = '背景'; Parameters = @{ Width = 0.6; Height = 0.4; FillB = 65535 } }
  ) -PassThru

$group = Add-ProjectVectorComponent -ClipId $canvas.ClipId -TypeName ComponentGroup -Name '图形组' -PassThru
$ellipse = Add-ProjectVectorComponent -ClipId $canvas.ClipId -ParentComponentId $group.ComponentId `
  -TypeName Ellipse -Parameters @{ RadiusX = 0.1; RadiusY = 0.1; FillR = 65535 } -PassThru
Set-ProjectVectorComponent -ClipId $canvas.ClipId -ComponentId $ellipse.ComponentId `
  -Parameters @{ RelativeX = 0.3; FillA = 0.8 }
Set-ProjectVectorComponent -ClipId $canvas.ClipId -ComponentId $group.ComponentId `
  -Parameters @{ Rotation = 0.3 }
Get-ProjectVectorComponent -ClipId $canvas.ClipId

$shape = Add-ProjectVectorComponentClip -TrackId $track.TrackId -TypeName RoundedRectangle `
  -Name '圆角矩形' -Parameters @{ Width = 0.25; Height = 0.15; CornerRadius = 0.02 } -PassThru
Set-ProjectVectorClip -ClipId $shape.ClipId -StartFrame 120 -DurationFrames 90 `
  -AntiAliasMode SSAA4x
Set-ProjectClipGeometry -ClipId $shape.ClipId -XPixels 100 -YPixels 80 -WidthPixels 480 -HeightPixels 270 -RotationDegrees 15
Get-ProjectVectorClip -ClipId $shape.ClipId

Add-ProjectVectorComponentClip -TrackId $track.TrackId -FilePath './logo.svg' -StartFrame 210
Save-Project
```

`-Components` 接受 Hashtable 数组，每项包含 `TypeName`、可选 `Name/Parameters`；`ComponentGroup` 还可通过 `Children` 数组嵌套定义子组件。组件参数名不区分大小写，未指定的参数保留原值；`ResetToDefaults` 保留组件 ID、名称和分组内的子组件。分组子项通过组件命令编辑，不能直接写入 `Parameters.Children`。`Index` 从 0 开始，调整同级顺序及图层索引。查询结果的 `ParentComponentId` 在根组件上为 null；用 `-ParentComponentId ([guid]::Empty)` 可只查询根组件。

常用形状的坐标和尺寸是相对画布的比例，颜色通道为 0–65535，透明度为 0–1。组件参数 `Rotation` 使用弧度，剪辑的 `RotationDegrees` 使用角度。具体参数以类型查询结果为准。文件导入接受 SVG、单个组件 JSON 或组件数组；保存的完整时间线剪辑不是组件定义。由时间线剪辑合并得到的矢量组允许调整已有组件参数，不支持通过这些命令增删其组件结构。

## Clip 效果绑定图

绑定图命令与草稿效果编辑器共用 provider、字段类型解析、分组和跨 Clip 端点模型。`Get-ProjectClipEffectGraph` 返回节点、输入绑定、各管线的最终输出、分组及诊断；`-AsMermaid` 返回图文本。provider 快照也包含 `InFields`、`OutFields`、`AnchorsBindingState`、`MetaData` 和 `Pipeline`，多输出节点必须选择具体输出字段。

| 命令 | 用途 |
| --- | --- |
| `Get-ProjectClipEffectGraph -ClipId ... [-AsMermaid]` | 查询完整绑定图及诊断 |
| `Get-ProjectClipEffectBinding -ClipId ... [-ProviderId ...] [-FieldId ...]` | 枚举已连接的输入字段；最终输出见图快照的 `Outputs` |
| `Get-ProjectClipEffectBindingSource -ClipId ... [-ProviderId ...] [-FieldId ...] [-Pipeline ...]` | 枚举来源；指定字段时筛选兼容来源 |
| `Set-ProjectClipEffectBinding -ClipId ... [-ProviderId ...] -FieldId ...` | 设置主输入、普通参数或节点内的输入字段 |
| `Remove-ProjectClipEffectBinding -ClipId ... [-ProviderId ...] -FieldId ...` | 断开输入，恢复字段的静态值 |
| `Clear-ProjectClipEffectBinding -ClipId ... [-ProviderId ...] [-OutputFieldId ...] [-Pipeline ...]` | 断开整图、单节点的全部连线，或指定输出端口的全部出线 |
| `Copy-ProjectClipEffectStage -ClipId ... -TargetClipId ... [-Stage ...]` | 把来源 Clip 指定 Stage 的全部 Effect 覆盖到目标 Clip 的同 Stage（重新生成节点 ID 并重映射内部绑定） |
| `Invoke-ProjectEffectTryout -TypeName ... [-Inputs ...] [-Stage ...] [-ImplementType ...]` | 单独试运行一个 `IEffectProvider`，自由控制输入并返回全部输出（含多输出端口与 PNG 预览路径）；也支持 `-ClipId ... -ProviderId ...` 直接试用现有节点 |
| `Invoke-ProjectEffectStepDebug -ClipId ... [-Stage ...] [-FrameIndex ...]` | 对指定 Clip 的某个 Stage 执行单步调试，按执行顺序返回每个激活节点的只读输入/输出（含 `ValueKind`、`JsonValue`、PNG 预览路径和音频 WAV 路径）以及诊断信息 |
| `Set-ProjectClipEffectOutput -ClipId ... [-ProviderId ...] [-OutputFieldId ...] [-Pipeline ...]` | 选择最终输出；不指定 provider 时清除该管线的输出 |
| `Get-ProjectClipArgument -ClipId ... [-FieldId ...]` | 查询该 Clip 实际支持的参数及绑定 |
| `Set-ProjectClipArgument -ClipId ... [-Fields ...] [-ResetToDefaults]` | 设置 Clip 参数静态覆盖，或恢复使用 Clip 自身的值 |

`Set-ProjectClipEffectBinding` 的来源四选一：`-SourceId`（查询返回的来源标识）、`-SourceProviderId [-SourceOutputFieldId]`、`-ClipInput` 或 `-BuiltIn Frame/Progress`。绑定和解绑命令省略 `ProviderId` 时操作 Clip 参数节点；节点在首次写入时创建。`Get-ProjectClipArgument` 的 `ProviderId` 在节点尚未创建时为 null。

```powershell
$clipId = $clip.ClipId
$effect = Add-ProjectClipEffectProvider -ClipId $clipId -TypeName Crop -NoAutoConnect -PassThru
Get-ProjectClipEffectBindingSource -ClipId $clipId -ProviderId $effect.ProviderId -FieldId __Input__
Set-ProjectClipEffectBinding -ClipId $clipId -ProviderId $effect.ProviderId -FieldId __Input__ -ClipInput
Set-ProjectClipEffectOutput -ClipId $clipId -ProviderId $effect.ProviderId

# 命名输出也可连接到任意输入字段。
Set-ProjectClipEffectBinding -ClipId $clipId -ProviderId $effect.ProviderId -FieldId '<FieldId>' `
  -SourceProviderId '<SourceProviderId>' -SourceOutputFieldId '<OutputFieldId>'
Remove-ProjectClipEffectBinding -ClipId $clipId -ProviderId $effect.ProviderId -FieldId '<FieldId>'

Get-ProjectClipArgument -ClipId $clipId
Set-ProjectClipArgument -ClipId $clipId -Fields @{ TargetX = 100 }
Set-ProjectClipEffectBinding -ClipId $clipId -FieldId TargetX -BuiltIn Frame
Get-ProjectClipEffectGraph -ClipId $clipId

# 把来源 Clip 的 Render 阶段完整复制到目标 Clip（目标 Clip 必须能拥有来源阶段的全部节点类型）。
Copy-ProjectClipEffectStage -ClipId $clipId -TargetClipId $otherClipId -Stage Render -PassThru
```

`Add/Set-ProjectClipEffectProvider` 新增 `-Pipeline Picture/NativeContent` 和 `-Metadata @{ ... }`，metadata 值为 null 时删除对应键，可配置实现类型、连续效果和节点位置等 provider 元数据。`Add` 的 `-NoAutoConnect` 保留未连线的节点；默认仍自动接入输出链。静态 `-Fields` 写入会解除对应字段绑定。`Set-ProjectClipArgument -ResetToDefaults` 同时清除静态覆盖和参数绑定。

关键帧通过独立 step 字段编辑；字段均为静态值，`Progress` 范围为 0～1。修改进度后索引会重新排序，请使用返回的列表更新索引。

```powershell
$effect = Add-ProjectClipEffectProvider -ClipId $clipId -TypeName ProgressPlacer -PassThru
Get-ProjectClipEffectStep -ClipId $clipId -ProviderId $effect.ProviderId
Add-ProjectClipEffectStep -ClipId $clipId -ProviderId $effect.ProviderId -Fields @{ Progress = 0; TargetX = 100 } -PassThru
Set-ProjectClipEffectStep -ClipId $clipId -ProviderId $effect.ProviderId -StepIndex 0 -Fields @{ Progress = 0.5; Rotation = 30 } -PassThru
Remove-ProjectClipEffectStep -ClipId $clipId -ProviderId $effect.ProviderId -StepIndex 0 -PassThru
```


字段和管线不兼容、循环依赖及无效分组会拒绝写入。允许逐步建立尚未接完的图；使用图快照的 `Diagnostics` 检查剩余问题，图完整后重新生成运行时效果。写命令沿用 `-WhatIf/-Confirm`、`-PassThru`、`-ChangeReason` 和项目历史流程。

### 跨 Clip 值端点

```powershell
$output = Add-ProjectClipValueEndpoint -ClipId $sourceClipId -Name '位置' -ValueType Integer -PassThru
Set-ProjectClipEffectBinding -ClipId $sourceClipId -ProviderId $output.EndpointId -FieldId __Input__ -BuiltIn Frame
Get-ProjectClipValueEndpoint -ClipId $clipId -Available -Pipeline Picture
$input = Add-ProjectClipValueEndpoint -ClipId $clipId -SourceClipId $sourceClipId `
  -SourceEndpointId $output.EndpointId -PassThru
Set-ProjectClipEffectBinding -ClipId $clipId -FieldId TargetX -SourceProviderId $input.EndpointId
Set-ProjectClipValueEndpoint -ClipId $sourceClipId -EndpointId $output.EndpointId -Name '横向位置' -Enabled $true
```

`Get-ProjectClipValueEndpoint` 默认查询当前 Clip 的输入和输出端点，支持 `-EndpointId`、`-Pipeline`；`-Available` 列出当前 Clip 可引用的输出，返回 `Enabled` 和 `Status`。`Add` 指定 `SourceClipId/SourceEndpointId` 时创建输入，否则创建输出；`Set` 可修改名称、启用状态、输出类型、来源或管线。输入类型随来源确定。`Remove-ProjectClipValueEndpoint -ClipId ... -EndpointId ...` 删除端点并清理本地图中的引用。

跨 Clip 来源必须在图层顺序上先于目标 Clip，且使用相同管线；同 Clip 仅允许从原生内容管线向图像管线传递非内容值。端点类型支持 `Numeric/Integer/UnsignedInteger/Long/UnsignedLong/Boolean/String/Color/Size/Position/SizeAndPosition/IPicture/VectorPicture`，内容类型必须匹配管线。源输出改名、禁用、改类型或删除后的状态可通过目标 Clip 的图诊断查询。

### 效果分组与模板

```powershell
$group = Add-ProjectClipEffectGroup -ClipId $clipId -Name '调色' -ProviderIds $providerIds -PassThru
Get-ProjectClipEffectGroup -ClipId $clipId
Set-ProjectClipEffectGroup -ClipId $clipId -GroupId $group.GroupId -Collapsed $false -Ports @(
  @{ ProviderId = $effect.ProviderId; FieldId = '__Input__'; Name = '画面'; IsInput = $true }
)
Export-ProjectClipEffectGroup -ClipId $clipId -GroupId $group.GroupId | Set-Content ./effect-group.mmd
Import-ProjectClipEffectGroup -ClipId $otherClipId -TemplateMermaid (Get-Content ./effect-group.mmd -Raw)
$saved = Save-ProjectClipEffectGroup -ClipId $clipId -GroupId $group.GroupId -PassThru
Get-ProjectEffectGroupTemplate
Import-ProjectClipEffectGroup -ClipId $otherClipId -Hash $saved.Hash
Remove-ProjectClipEffectGroup -ClipId $clipId -GroupId $group.GroupId
Save-Project
```

`Add-ProjectClipEffectGroup` 的 `ProviderIds/ChildGroupIds` 可组合相同父组下的节点和子组。`Ports` 按数组顺序配置公开端口，每项包含 `ProviderId/FieldId/Name/IsInput`。`Add/Set` 支持 `Collapsed/X/Y`。Clip 参数、跨 Clip 端点和转场不能打包。

`Remove-ProjectClipEffectGroup` 默认解组，加 `-RemoveProviders` 删除组及所有嵌套成员。`Export-ProjectClipEffectGroup` 返回可保存的 Mermaid；`Get-ProjectClipEffectGroupTemplate` 返回模板 JSON（包含节点、分组和连线）。`Import-ProjectClipEffectGroup -TemplateMermaid`/`-Hash` 由 Editing 服务解析 Mermaid 并重建节点、分组 ID，外部项目连线不导入，可用 `-X/-Y` 放置。

`Save-ProjectClipEffectGroup [-ReplaceHash ...]` 通过 Render 的 Mermaid 序列化器写入应用数据目录的 `EffectGroups/*.pjfcEBG`；`Get-ProjectEffectGroupTemplate [-Hash ...]` 读取同一目录。`Import-ProjectClipEffectGroup -Hash` 可直接从库导入。效果组库与 GUI 的组库共用同一目录，保存后无需重启应用即可在 GUI 中看到。

## 批量操作

批量模式在脚本层暂存完整草稿。每条命令修改当前连接的草稿副本，查询和 `-PassThru` 能读取批量中的最新状态；提交之前不向 Editing 服务写入、不保存也不产生历史。其他 RPC 连接仍可读取已提交状态，但它们看不到未提交的批量修改。批量属于当前连接，不能嵌套。

```powershell
Start-ProjectBatch
try {
    $track = Add-ProjectTrack -PassThru
    foreach ($i in 0..99) {
        Add-ProjectSolidColorClip -TrackId $track.TrackId -StartFrame ($i * 60) -DurationFrames 60
    }
    Complete-ProjectBatch -ChangeReason '批量添加色块' -TimeoutSeconds 300
}
catch {
    Stop-ProjectBatch
    throw
}
```

`Complete-ProjectBatch` 一次性提交整个草稿并保存，整批生成一条历史；空批量不产生历史。返回 `BatchId`、`OperationCount` 和 `CurrentSnapshotId`。普通编辑失败只撤销该条请求（恢复修改前的草稿副本），之前成功的操作仍在批量中；需要保留它们时，可在错误处理分支调用 `Complete-ProjectBatch`。

使用 `Complete-ProjectBatch -AsClipGroup -ChangeReason '创建片段组'` 可在提交时将本批量中新建且仍存在的可见 Clip 组合，原有 Clip 即使被修改也不会加入。组合规则与 `Join-ProjectClip` 相同；不足两个可组合片段时不创建组合。组合随本批量一起保存并计入同一条历史。

`Stop-ProjectBatch` 丢弃未提交数据。断开连接、移除模块或关闭 Runspace 也会取消未提交批量。批量不允许嵌套，命令仍支持 `-WhatIf`；批量状态只属于发起它的连接，重新连接不能接管。

批量期间不能单独执行 `Save-Project`、历史恢复、帧/转场预览、保存效果组到库或修改外部源注册；先提交或取消。`Add-ProjectAsset` 必须显式指定 `-CopyToProject $true/$false`，文件复制推迟到提交。其他连接的查询仍读取已提交项目。

提交超时不会中止已开始的服务端保存；服务端保存失败时草稿仍在脚本层，可在同一连接修正后重试 `Complete-ProjectBatch`。取消只丢弃脚本层草稿，不会撤销已经保存的批量。

批量的 `-AsClipGroup` 在本批次新建且仍存在的可见片段之间创建分组标记（矢量组仍按普通时间线分组处理）。

## PNG 帧预览

连接项目后，获取完整画布或单 Clip 在布局、旋转和合成之前的画面：

```powershell
$canvas = Get-ProjectFramePreview -FrameIndex 30
$canvas.Path
$small = Get-ProjectFramePreview -FrameIndex 30 -WidthPixels 960 -HeightPixels 540
$clipFrame = Get-ProjectClipFramePreview -ClipId $clip.ClipId -FrameIndex 30
$clip | Get-ProjectClipFramePreview -FrameIndex 30
```

`FrameIndex` 从 0 开始，始终是项目时间线帧号；单 Clip 请求必须处于该 Clip 的有效时间区间，音频 Clip 不支持图像预览。画布默认使用项目分辨率。单 Clip 保留源图像和图像效果（含原生矢量效果），不应用布局、Clip 旋转、边缘转场或与其他 Clip 的合成。

服务器复用有效预览缓存或生成新预览，再转换为 PNG，保存在项目 `thumbs` 下。返回对象包含 `Path`、`ProjectRelativePath`、`FrameIndex`、`ClipId`、`WidthPixels`、`HeightPixels` 和 `CacheHit`；`CacheHit` 表示复用了 PNG 或源预览缓存。缓存 PNG 沿用预览缓存的 48 小时清理规则；禁止缓存的 Clip 使用会话临时目录，项目会话结束时清理。预览不改变项目内容，无需 `Save-Project`。

### 导出节选预览帧

连接项目后，使用正式视频渲染器导出 PNG 序列（不输出音频）：

```powershell
Export-ProjectFrameSequence -StartFrame 120 -FrameCount 30 -WidthPixels 960 -HeightPixels 540 -TimeoutSeconds 300
```

范围为 `[StartFrame, StartFrame + FrameCount)`，单位为项目帧；省略尺寸时使用项目尺寸。每张图片返回 `Path`、`FrameIndex`、`WidthPixels`、`HeightPixels` 和 `FrameRate`。图片保存在项目缓存目录 `cache/FrameSequences` 下的独立目录，以项目帧号命名。批处理必须先完成或取消。超时或失败时，已经写出的图片会保留。

`Export-ProjectFrameSequence` 通过 PowerShell 进度条显示渲染百分比和预计剩余时间，可使用 `-ProgressAction SilentlyContinue` 隐藏。

### 导出节选音频

连接项目后，导出指定区间混音后的 PCM WAV 文件：

```powershell
Export-ProjectAudioSamples -StartFrame 120 -FrameCount 300 -SampleRate 48000 -Channels 2 -TimeoutSeconds 300
```

范围为 `[StartFrame, StartFrame + FrameCount)`，单位为项目帧，不能超出项目时长。默认采样率为 96000 Hz、双声道，使用 16 位 PCM；`SampleRate` 至少为 8000，`Channels` 为 1–8。返回 `Path`、`StartFrame`、`FrameCount`、`FrameRate`、`SampleRate`、`Channels` 和 `BitsPerSample`。文件保存在项目音频预览缓存中，相同内容和参数可复用缓存。项目中没有启用的音频源时会报错；批处理必须先完成或取消。

## 协议层限制

模块直接使用 Editing/Render RPC，不再借道 GUI 的 `InvokeGuiProject`。由此带来一些边界：

- 编辑结果写入 Editing 服务的内存状态并可通过 `Save-Project`/`Complete-ProjectBatch` 持久化。GUI 会轮询 Editing 修订并自动把外部修改应用到时间线和预览；如果本地有未保存编辑，GUI 会保留本地状态并在下次干净时应用。并发编辑仍以 Editing 服务的最后写入为准。
- 名称、轨道、时间、拆分、组合、解组、删除轨道和项目设置在非批量模式下由 Editing 服务执行，因此会得到与 GUI 一致的校验、变速位置、音频同步和边界处理；效果图、值端点、效果分组和矢量定义由脚本层按相同的 JSON 模型修改后整体提交。批量模式在脚本层暂存，提交时再统一保存。
- 通过 `Add-ProjectAsset` 导入素材时，由 Editing 服务探测编码、尺寸、时长和缩略图。直接给 `Add-ProjectClip -FilePath` 传入文件不会预先探测源长度；建议先导入素材再使用 `-AssetId`。
- 转场预览返回 Render 服务生成的 30 帧级 MP4 片段路径，而不是交互式预览窗口；预览使用当前已保存到 Editing 状态的转场。
- 项目外置来源片段由 Render 服务编码引用路径后创建，支持 `-ImportId` 和 `-ClientId`。
- SVG 导入由 Render RPC 的 `ImportVectorFile` 操作完成，支持基本形状、路径和组件 JSON；文本、滤镜、渐变/图案等并非全部映射为可编辑组件，复杂元素会以 `EvaluatedVectorComponent` 保留绘制结果。
- 效果组库位于应用进程内；模块通过模板 JSON/Mermaid 交换效果组，不支持直接读写该库。
- `Get-ProjectFramePreview`/`Export-ProjectFrameSequence` 使用 Render 服务。渲染后端不可用时，查询类命令仍可使用，预览类命令会报错。
