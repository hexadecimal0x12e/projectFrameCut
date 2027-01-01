using ProtoBuf;

namespace projectFrameCut.Render.Contracts;

public enum GuiProjectOperation
{
    GetInfo, Save, GetClip, AddClip, SetClip, RemoveClip, CopyClip,
    GetAsset, AddAsset, RemoveAsset, GetTrack, AddTrack,
    GetTextStyle, GetTextStyleField, AddTextClip, SetTextClipStyle,
    GetEffectProviderType, GetEffectProviderField, GetClipEffectProvider,
    AddClipEffectProvider, SetClipEffectProvider, RemoveClipEffectProvider,
    GetProjectHistory, UndoProjectHistory, RedoProjectHistory, RestoreProjectHistory,
    GetFramePreview, GetClipFramePreview,
    GetClipEffectGraph, GetClipEffectBinding, GetClipEffectBindingSource,
    SetClipEffectBinding, RemoveClipEffectBinding, ClearClipEffectBinding, SetClipEffectOutput,
    GetClipArgument, SetClipArgument,
    GetClipValueEndpoint, AddClipValueEndpoint, SetClipValueEndpoint, RemoveClipValueEndpoint,
    GetClipEffectGroup, AddClipEffectGroup, SetClipEffectGroup, RemoveClipEffectGroup,
    GetClipEffectGroupTemplate, ImportClipEffectGroup, GetEffectGroupTemplate, SaveClipEffectGroup,
    GetVectorComponentType, GetVectorClip, AddVectorCanvasClip, AddVectorComponentClip, SetVectorClip,
    GetVectorComponent, AddVectorComponent, SetVectorComponent, RemoveVectorComponent,
    GetClipProperties, SetClipProperties, GetClipGeometry, SetClipGeometry,
    GetMaskSourceType, AddSolidColorClip, AddMaskClip, AddEmptyVideoClip, AddExternalSourceClip,
    GetSubtitleClip, AddSubtitleClip, SetSubtitleClip,
    GetSubtitleCue, AddSubtitleCue, SetSubtitleCue, RemoveSubtitleCue,
    SplitClip, JoinClip, SplitClipGroup, RemoveTrack,
    GetExternalSource, AddExternalSource, SetExternalSource, RemoveExternalSource,
    GetTransformType, GetClipTransform, SetClipTransform, RemoveClipTransform, GetClipTransformPreview,
    GetSettings, SetSettings,
    GetClipEffectStep, AddClipEffectStep, SetClipEffectStep, RemoveClipEffectStep,
    AddSubTrack,
    StartBatch, CompleteBatch, StopBatch,
    ExportFrameSequence, GetRequestProgress,
    ExportAudioSamples,
    ImportVectorFile,
    GetAnnotation, AddAnnotation, SetAnnotation, RemoveAnnotation,
    CopyClipEffectStage,
    InvokeEffectTryout,
    InvokeEffectStepDebug,
}

[ProtoContract]
public sealed class GuiProjectSession
{
    [ProtoMember(1)] public Guid SessionId { get; set; }
    [ProtoMember(2)] public bool SupportsBatch { get; set; }
}

[ProtoContract]
public sealed class CreateGuiProjectPipeRequest
{
    [ProtoMember(1)] public Guid SessionId { get; set; }
    [ProtoMember(2)] public bool Isolated { get; set; }
    [ProtoMember(3)] public string ClientName { get; set; } = string.Empty;
    [ProtoMember(4)] public bool SuppressConnectionNotification { get; set; }
    [ProtoMember(5)] public string Token { get; set; } = string.Empty;
    [ProtoMember(6)] public Guid EditingSessionId { get; set; }
    [ProtoMember(7)] public int EditingSessionRole { get; set; }
    /// <summary>
    /// Creates a pipe without external RPC authorization: policy checks are skipped, the pipe
    /// accepts any local user and keeps listening after each client disconnects.
    /// </summary>
    [ProtoMember(8)] public bool AllowUnauthorizedStaticIdPipe { get; set; }
}

[ProtoContract]
public sealed class GuiProjectRequest
{
    [ProtoMember(1)] public Guid RequestId { get; set; } = Guid.NewGuid();
    [ProtoMember(2)] public GuiProjectOperation Operation { get; set; }
    [ProtoMember(3)] public string ParametersJson { get; set; } = "{}";
    [ProtoMember(4)] public int TimeoutSeconds { get; set; } = 60;
    [ProtoMember(5)] public string ChangeReason { get; set; } = string.Empty;
    [ProtoMember(6)] public string ClientName { get; set; } = string.Empty;
    [ProtoMember(7)] public Guid BatchId { get; set; }
}

[ProtoContract]
public sealed class GuiProjectWork
{
    [ProtoMember(1)] public Guid SessionId { get; set; }
    [ProtoMember(2)] public GuiProjectRequest? Request { get; set; }
    [ProtoMember(3)] public string ConnectedClientName { get; set; } = string.Empty;
    [ProtoMember(4)] public Guid ConnectionId { get; set; }
    [ProtoMember(5)] public Guid DisconnectedConnectionId { get; set; }
    [ProtoMember(6)] public int ActiveConnectionCount { get; set; }
    [ProtoMember(7)] public string ConnectionPipeToken { get; set; } = string.Empty;
    [ProtoMember(8)] public Guid EditingSessionId { get; set; }
    [ProtoMember(9)] public int EditingSessionRole { get; set; }
}

[ProtoContract]
public sealed class GuiProjectResult
{
    [ProtoMember(1)] public Guid SessionId { get; set; }
    [ProtoMember(2)] public Guid RequestId { get; set; }
    [ProtoMember(3)] public string Json { get; set; } = "null";
    [ProtoMember(4)] public RemoteError? Error { get; set; }
    [ProtoMember(5)] public bool IsProgress { get; set; }
    [ProtoMember(6)] public int PercentComplete { get; set; }
    [ProtoMember(7)] public int SecondsRemaining { get; set; } = -1;
}

[ProtoContract]
public sealed class ProjectHistoryRequest
{
    [ProtoMember(1)] public int TimeoutSeconds { get; set; } = 60;
}

[ProtoContract]
public sealed class RestoreProjectHistoryRequest
{
    [ProtoMember(1)] public Guid SnapshotId { get; set; }
    [ProtoMember(2)] public int TimeoutSeconds { get; set; } = 60;
}

[ProtoContract]
public sealed class ProjectHistoryState
{
    [ProtoMember(1)] public Guid CurrentSnapshotId { get; set; }
    [ProtoMember(2)] public bool CanUndo { get; set; }
    [ProtoMember(3)] public bool CanRedo { get; set; }
}

[ProtoContract]
public sealed class ProjectHistoryNode
{
    [ProtoMember(1)] public Guid SnapshotId { get; set; }
    [ProtoMember(2)] public Guid PreviousSnapshotId { get; set; }
    [ProtoMember(3)] public List<Guid> NextSnapshotIds { get; set; } = [];
    [ProtoMember(4)] public DateTime SavedAtUtc { get; set; }
    [ProtoMember(5)] public string ChangeReason { get; set; } = string.Empty;
    [ProtoMember(6)] public string ChangedBy { get; set; } = string.Empty;
    [ProtoMember(7)] public Guid ChangedByUserId { get; set; }
    [ProtoMember(8)] public bool IsCurrentSnapshot { get; set; }
    [ProtoMember(9)] public string NodeKind { get; set; } = "snapshot";
    [ProtoMember(10)] public string RpcOperation { get; set; } = string.Empty;
    [ProtoMember(11)] public string SnapshotReason { get; set; } = string.Empty;
    [ProtoMember(12)] public int ResourceCount { get; set; }
    [ProtoMember(13)] public string DetailedChangeReason { get; set; } = string.Empty;
    [ProtoMember(14)] public string RpcDomain { get; set; } = string.Empty;
    [ProtoMember(15)] public Guid ResourceHistoryNodeId { get; set; }
    [ProtoMember(16)] public Guid MappedProjectNodeId { get; set; }
}

[ProtoContract]
public sealed class ProjectHistory
{
    [ProtoMember(1)] public ProjectHistoryState State { get; set; } = new();
    [ProtoMember(2)] public List<ProjectHistoryNode> Nodes { get; set; } = [];
}
