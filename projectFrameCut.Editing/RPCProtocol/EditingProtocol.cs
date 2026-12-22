using projectFrameCut.Render.Contracts;
using ProtoBuf;

namespace projectFrameCut.Editing;

public enum EditingOperation
{
    GetCapabilities = 1001, OpenProject, CloseProject, GetProjectState, ApplyDraftState, SaveProject,
    GetProjectHistory, GetHistoryGraph, Undo, Redo, RestoreSnapshot, DeleteSnapshot, GetRenderProjectState,
    BeginBatch, PrepareBatch, CommitBatch, RollbackBatch, FinalizeBatch, GetRevision, CancelPendingSave,
    GetAssetLibraries, ImportGlobalAsset, DeleteGlobalAsset, ListTemplates, GetTemplate,
    ListTextStyles, SaveTextStyle, DeleteTextStyle, ImportTextStyle,
    GetClipEffectPanel, ApplyClipEffectEdit,
    StartProjectEditBatch, ReadProjectEditBatch, StageProjectEditBatch, CompleteProjectEditBatch, CancelProjectEditBatch,
    ExecuteProjectEdit, ValidateEffectGraph, ProjectMaintenance, ManageAssets,
    GetFilePayloadCapability, RegisterFilePayloadProvider, PickFilePayloads, ImportFilePayloads,
    StatFilePayload, ReadFilePayload, ReleaseFilePayload, CreateAdditionalPipe, ProjectResources,
    CopyClipEffectStage
}

[ProtoContract]
public sealed class CreateEditingPipeRequest
{
    [ProtoMember(1)] public string Token { get; set; } = string.Empty;
    [ProtoMember(2)] public bool Revoke { get; set; }
    /// <summary>Optional Windows SIDs granted access to the additional editing pipe.</summary>
    [ProtoMember(3)] public List<string> AdditionalSids { get; set; } = [];
}

public enum ProjectEditKind { SplitClip, PatchClip, RemoveClip, RemoveTrack, JoinClips, UngroupClips, SetTrackMuted, SetSettings, RelinkAsset, SetVectorDefinition, SetEffectGraph, ImportProjectAsset, RemoveProjectAsset }

[ProtoContract]
public sealed class ProjectEditRequest
{
    [ProtoMember(1)] public ProjectEditKind Kind { get; set; }
    [ProtoMember(2)] public string ParametersJson { get; set; } = "{}";
    [ProtoMember(3)] public ApplyDraftStateRequest? Basis { get; set; }
    [ProtoMember(4)] public List<int> Tracks { get; set; } = [];
    [ProtoMember(5)] public Guid BatchId { get; set; }
    [ProtoMember(6)] public Guid Owner { get; set; }
    [ProtoMember(7)] public long ExpectedRevision { get; set; }
    [ProtoMember(8)] public Guid SessionId { get; set; }
    [ProtoMember(9)] public EditingChange? Change { get; set; }
    [ProtoMember(10)] public Guid UploadId { get; set; }
}

[ProtoContract]
public sealed class ProjectEditBatchRequest
{
    [ProtoMember(1)] public Guid Id { get; set; }
    [ProtoMember(2)] public Guid Owner { get; set; }
    [ProtoMember(3)] public ApplyDraftStateRequest? Draft { get; set; }
    [ProtoMember(4)] public List<int> Tracks { get; set; } = [];
    [ProtoMember(5)] public Dictionary<string, string> PendingFiles { get; set; } = [];
    [ProtoMember(6)] public long StageRevision { get; set; }
    [ProtoMember(7)] public EditingChange? Change { get; set; }
    [ProtoMember(8)] public bool AsClipGroup { get; set; }
}

[ProtoContract]
public sealed class ProjectEditResponse
{
    [ProtoMember(1)] public EditingProjectState State { get; set; } = new();
    [ProtoMember(2)] public List<int> Tracks { get; set; } = [];
    [ProtoMember(3)] public string ResultJson { get; set; } = "null";
    [ProtoMember(4)] public Dictionary<string, string> PendingFiles { get; set; } = [];
    [ProtoMember(5)] public long StageRevision { get; set; }
    [ProtoMember(6)] public int OperationCount { get; set; }
    [ProtoMember(7)] public bool Saved { get; set; }
    [ProtoMember(8)] public bool Cancelled { get; set; }
}

/// <summary>
/// Describes one clip effect panel request. <see cref="ProvidersJson"/> carries the current
/// <c>EffectProviderJSONStructure[]</c>; <see cref="ActionJson"/> optionally carries an
/// <see cref="EffectEditAction"/> that the backend applies before returning the panel.
/// </summary>
[ProtoContract]
public sealed class EffectPanelRequest
{
    [ProtoMember(1)] public string ProvidersJson { get; set; } = "";
    [ProtoMember(2)] public int Stage { get; set; }
    [ProtoMember(3)] public int ClipType { get; set; }
    [ProtoMember(4)] public bool ShowAllEffects { get; set; }
    [ProtoMember(5)] public bool DynamicEffects { get; set; }
    [ProtoMember(6)] public bool HasBoundSoundTrack { get; set; }
    [ProtoMember(7)] public bool SupportsNativeEffects { get; set; }
    [ProtoMember(8)] public int ClipStartFrame { get; set; }
    [ProtoMember(9)] public int ClipDuration { get; set; }
    [ProtoMember(10)] public string ActionJson { get; set; } = "";
    [ProtoMember(11)] public Guid ClipId { get; set; }
    [ProtoMember(12)] public ApplyDraftStateRequest? Basis { get; set; }
}

[ProtoContract]
public sealed class EffectPanelResponse
{
    [ProtoMember(1)] public bool Available { get; set; }
    [ProtoMember(2)] public string UnavailableReason { get; set; } = "";
    [ProtoMember(3)] public string PanelJson { get; set; } = "";
    [ProtoMember(4)] public bool Changed { get; set; }
    [ProtoMember(5)] public string ErrorMessage { get; set; } = "";
    [ProtoMember(6)] public EditingRevision? Version { get; set; }
}

[ProtoContract]
public sealed class EffectStageCopyRequest
{
    [ProtoMember(1)] public Guid SourceClipId { get; set; }
    [ProtoMember(2)] public Guid TargetClipId { get; set; }
    [ProtoMember(3)] public int Stage { get; set; }
    [ProtoMember(4)] public ApplyDraftStateRequest? Basis { get; set; }
    [ProtoMember(5)] public List<int> TargetSupportedStages { get; set; } = [];
}

[ProtoContract]
public sealed class EffectStageCopyResponse
{
    [ProtoMember(1)] public string TargetProvidersJson { get; set; } = "";
    [ProtoMember(2)] public string MetadataChangesJson { get; set; } = "{}";
    [ProtoMember(3)] public EditingRevision? Version { get; set; }
}

[ProtoContract]
public sealed class EffectGraphRequest
{
    [ProtoMember(1)] public string MermaidText { get; set; } = "";
    [ProtoMember(2)] public string TemplateJson { get; set; } = "";
    [ProtoMember(3)] public string ProvidersJson { get; set; } = "";
    [ProtoMember(4)] public bool DynamicEffects { get; set; }
}

[ProtoContract]
public sealed class EffectGraphResponse
{
    [ProtoMember(1)] public string TemplateJson { get; set; } = "";
    [ProtoMember(2)] public string DiagnosticsJson { get; set; } = "[]";
}

[ProtoContract]
public sealed class OpenEditingProjectRequest
{
    [ProtoMember(1)] public string ProjectRoot { get; set; } = "";
    [ProtoMember(2)] public bool ReadOnly { get; set; }
    [ProtoMember(3)] public Guid RecoverySnapshotId { get; set; }
    [ProtoMember(4)] public bool UseSavedTimeline { get; set; }
    [ProtoMember(5)] public bool ConfirmRecovery { get; set; }
    [ProtoMember(6)] public Guid ResumeSessionId { get; set; }
    [ProtoMember(7)] public long ResumeRevision { get; set; }
}

[ProtoContract]
public sealed class OpenEditingProjectResponse
{
    [ProtoMember(1)] public EditingProjectState State { get; set; } = new();
    [ProtoMember(2)] public EditingProjectState? SavedTimeline { get; set; }
    [ProtoMember(3)] public EditingProjectState? LatestSnapshot { get; set; }
    [ProtoMember(4)] public bool NeedsRecoveryChoice { get; set; }
    [ProtoMember(5)] public bool Recovered { get; set; }
}

[ProtoContract]
public sealed class EditingProjectState
{
    [ProtoMember(1)] public string ProjectJson { get; set; } = "";
    [ProtoMember(2)] public string TimelineJson { get; set; } = "";
    [ProtoMember(3)] public string AssetsJson { get; set; } = "";
    [ProtoMember(4)] public EditingRevision Version { get; set; } = new();
    [ProtoMember(5)] public string ProjectRoot { get; set; } = "";
}

[ProtoContract]
public sealed class EditingRevision
{
    [ProtoMember(1)] public Guid SessionId { get; set; }
    [ProtoMember(2)] public long Revision { get; set; }
    [ProtoMember(3)] public Guid SnapshotId { get; set; }
    [ProtoMember(4)] public bool IsDirty { get; set; }
    [ProtoMember(5)] public bool Changed { get; set; }
    [ProtoMember(6)] public long ContentRevision { get; set; }
    [ProtoMember(7)] public bool Resumed { get; set; }

    public static bool HasExternalContentChange(EditingRevision? current, EditingRevision latest)
    {
        ArgumentNullException.ThrowIfNull(latest);
        if (current is null) return true;
        if (current.SessionId != latest.SessionId) return true;
        if (current.Revision >= latest.Revision) return false;
        if (latest.Resumed && current.SnapshotId != Guid.Empty && current.SnapshotId == latest.SnapshotId)
            return false;
        if (current.ContentRevision > 0 && latest.ContentRevision > 0)
            return latest.ContentRevision > current.ContentRevision;
        return current.SnapshotId != latest.SnapshotId;
    }
}

[ProtoContract]
public sealed class ApplyDraftStateRequest
{
    [ProtoMember(1)] public string ProjectJson { get; set; } = "";
    [ProtoMember(2)] public string TimelineJson { get; set; } = "";
    [ProtoMember(3)] public string AssetsJson { get; set; } = "";
    [ProtoMember(4)] public EditingChange? Change { get; set; }
    [ProtoMember(5)] public bool NoSave { get; set; }
    [ProtoMember(6)] public int MaximumSaveSlot { get; set; } = 8;
    [ProtoMember(7)] public bool AutoSave { get; set; }
    [ProtoMember(8)] public Guid BatchId { get; set; }
    [ProtoMember(9)] public bool PreviewOnly { get; set; }
    [ProtoMember(10)] public List<AssetPathEntry> GlobalAssets { get; set; } = [];
    [ProtoMember(11)] public List<EditingClipLength> ClipLengths { get; set; } = [];
    [ProtoMember(12)] public uint? RenderDuration { get; set; }
    [ProtoMember(13)] public bool UseServerAssets { get; set; }
}

[ProtoContract]
public sealed class EditingClipLength
{
    [ProtoMember(1)] public Guid Id { get; set; }
    [ProtoMember(2)] public long Length { get; set; }
    [ProtoMember(3)] public long Maximum { get; set; }
}

[ProtoContract]
public sealed class EditingChange
{
    [ProtoMember(1)] public string ChangeReason { get; set; } = "";
    [ProtoMember(2)] public string Detail { get; set; } = "";
    [ProtoMember(3)] public int Operator { get; set; }
    [ProtoMember(4)] public string OperatorName { get; set; } = "";
    [ProtoMember(5)] public Guid UserId { get; set; }
    [ProtoMember(6)] public string UserName { get; set; } = "";
}

[ProtoContract]
public sealed class SaveEditingProjectRequest
{
    [ProtoMember(1)] public ApplyDraftStateRequest? State { get; set; }
    [ProtoMember(2)] public bool NoSlot { get; set; }
    [ProtoMember(3)] public bool PendingOnly { get; set; }
}

[ProtoContract]
public sealed class RenderProjectStateResponse
{
    [ProtoMember(1)] public string ProjectJson { get; set; } = "";
    [ProtoMember(2)] public string TimelineJson { get; set; } = "";
    [ProtoMember(3)] public List<AssetPathEntry> Assets { get; set; } = [];
    [ProtoMember(4)] public long Revision { get; set; }
    [ProtoMember(5)] public Guid SessionId { get; set; }
    [ProtoMember(6)] public List<RenderMediaFile> Media { get; set; } = [];
    [ProtoMember(7)] public CachedRenderMedia? CachedMedia { get; set; }
}

[ProtoContract]
public sealed class RenderMediaFile
{
    [ProtoMember(1)] public string Id { get; set; } = "";
    [ProtoMember(2)] public string ETag { get; set; } = "";
    [ProtoMember(3)] public string Source { get; set; } = "";
    [ProtoMember(4)] public string ProjectRelativePath { get; set; } = "";
}

[ProtoContract]
public sealed class CachedRenderMedia
{
    [ProtoMember(1)] public Dictionary<string, string> Paths { get; set; } = new(StringComparer.Ordinal);
    [ProtoMember(2)] public string SnapshotVersion { get; set; } = "";
    [ProtoMember(3)] public string SnapshotRoot { get; set; } = "";
}

[ProtoContract]
public sealed class RenderProjectStateRequest
{
    [ProtoMember(1)] public Guid SessionId { get; set; }
    [ProtoMember(2)] public long MinimumRevision { get; set; }
    [ProtoMember(3)] public long KnownRevision { get; set; }
    [ProtoMember(4)] public string ProjectRoot { get; set; } = "";
    [ProtoMember(5)] public bool IncludeMedia { get; set; }
    [ProtoMember(6)] public bool PreferLocalMedia { get; set; }
}

[ProtoContract]
public sealed class EditingSnapshotRequest
{
    [ProtoMember(1)] public Guid SnapshotId { get; set; }
    [ProtoMember(2)] public string ProjectSettingsJson { get; set; } = "";
    [ProtoMember(3)] public List<Guid> SnapshotIds { get; set; } = [];
}

[ProtoContract]
public sealed class HistoryGraphResponse
{
    [ProtoMember(1)] public ProjectHistory History { get; set; } = new();
    [ProtoMember(2)] public List<HistoryGraphLink> Edges { get; set; } = [];
}

[ProtoContract]
public sealed class HistoryGraphLink
{
    [ProtoMember(1)] public Guid From { get; set; }
    [ProtoMember(2)] public Guid To { get; set; }
    [ProtoMember(3)] public bool IsCurrentPath { get; set; }
}

[ProtoContract]
public sealed class AssetLibrariesResponse
{
    [ProtoMember(1)] public string ProjectAssetsJson { get; set; } = "";
    [ProtoMember(2)] public string GlobalAssetsJson { get; set; } = "";
    [ProtoMember(3)] public string GlobalDatabasePath { get; set; } = "";
}

[ProtoContract]
public sealed class ImportGlobalAssetRequest
{
    [ProtoMember(1)] public string Name { get; set; } = "";
    [ProtoMember(2)] public string SourcePath { get; set; } = "";
    [ProtoMember(3)] public byte[] Content { get; set; } = [];
    [ProtoMember(4)] public string AssetType { get; set; } = "";
}

[ProtoContract]
public sealed class AssetEntryResponse
{
    [ProtoMember(1)] public string AssetJson { get; set; } = "";
}

[ProtoContract]
public sealed class DeleteGlobalAssetRequest
{
    [ProtoMember(1)] public string AssetId { get; set; } = "";
    [ProtoMember(2)] public bool DeleteFile { get; set; }
}

[ProtoContract]
public sealed class TemplateCatalogResponse
{
    [ProtoMember(1)] public List<string> ListingJson { get; set; } = [];
}

[ProtoContract]
public sealed class GetTemplateRequest
{
    [ProtoMember(1)] public Guid TemplateId { get; set; }
    [ProtoMember(2)] public string ETag { get; set; } = "";
}

[ProtoContract]
public sealed class TemplatePackageResponse
{
    [ProtoMember(1)] public byte[] PackageContent { get; set; } = [];
    [ProtoMember(2)] public string FileName { get; set; } = "";
    [ProtoMember(3)] public string Error { get; set; } = "";
    [ProtoMember(4)] public string ETag { get; set; } = "";
    [ProtoMember(5)] public bool NotModified { get; set; }
}

[ProtoContract]
public sealed class TextStyleCatalogResponse
{
    [ProtoMember(1)] public List<string> PresetJson { get; set; } = [];
}

[ProtoContract]
public sealed class SaveTextStyleRequest
{
    [ProtoMember(1)] public string PresetJson { get; set; } = "";
}

[ProtoContract]
public sealed class DeleteTextStyleRequest
{
    [ProtoMember(1)] public Guid Id { get; set; }
}

[ProtoContract]
public sealed class ImportTextStyleRequest
{
    [ProtoMember(1)] public string PresetJson { get; set; } = "";
}

public sealed record EditingPipeEndpoint(string PipeName, string Token, bool UnixSocket = false)
{
    public int? LoopbackPort { get; init; }
}
