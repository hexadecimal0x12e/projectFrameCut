using System.Text.Json;
using System.Text.Json.Serialization;
using projectFrameCut.Render.RenderAPIBase.EffectAndMixture;
using projectFrameCut.Render.RenderAPIBase.Project;
using projectFrameCut.Shared;

namespace projectFrameCut.Editing;

internal static class HistoryNodeKinds
{
    internal const string Snapshot = "snapshot";
    internal const string Patch = "patch";
    internal const string Mapping = "mapping";
}

internal static class HistorySnapshotReasons
{
    internal const string Origin = "origin";
    internal const string Initial = "initial";
    internal const string PeriodicCount = "periodic_count";
    internal const string PeriodicTime = "periodic_time";
    internal const string BranchDivergence = "branch_divergence";
    internal const string Explicit = "explicit";
    internal const string Batch = "batch";
    internal const string Migration = "migration";
    internal const string Rebase = "rebase";
    internal const string NonPatchable = "non_patchable";
}

internal static class HistoryDomains
{
    internal const string Project = "project";
    internal const string Timeline = "timeline";
    internal const string Asset = "asset";
    internal const string Resource = "resource";
    internal const string Batch = "batch";
    internal const string LockCommit = "lock_commit";
    internal const string Migration = "migration";
}

internal sealed class HistoryProjectMetadata
{
    public string? ProjectName { get; set; }
    public List<string> PluginUsed { get; set; } = [];
    public ProjectSettingsSnapshot Settings { get; set; } = new();

    public static HistoryProjectMetadata Capture(ProjectJSONStructure project, DraftStructureJSON? draft = null) => new()
    {
        ProjectName = project.ProjectName,
        PluginUsed = project.PluginUsed is null ? [] : [.. project.PluginUsed],
        Settings = draft?.ProjectSettings is { } snapshot
            ? CloneSettings(snapshot)
            : ProjectSettingsSnapshot.Capture(project)
    };

    public void ApplyTo(ProjectJSONStructure project)
    {
        if (ProjectName is not null) project.ProjectName = ProjectName;
        project.PluginUsed = PluginUsed is null ? [] : [.. PluginUsed];
        Settings?.ApplyTo(project);
    }

    public static ProjectSettingsSnapshot CloneSettings(ProjectSettingsSnapshot source) => new()
    {
        FrameRate = source.FrameRate,
        Width = source.Width,
        Height = source.Height,
        CoverPath = source.CoverPath,
    };
}

internal sealed class ResourceHistoryEntry
{
    public Guid Id { get; set; }
    public string Kind { get; set; } = string.Empty;
    public int PayloadSchema { get; set; } = 1;
    public string Name { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string Origin { get; set; } = string.Empty;
    public string ContentHash { get; set; } = string.Empty;
    public long Size { get; set; }
    public DateTimeOffset CreatedAtUtc { get; set; }
    public DateTimeOffset ModifiedAtUtc { get; set; }
    public bool HasPreview { get; set; }
    public string Directory { get; set; } = string.Empty;
    public bool External { get; set; }
    public long ManifestStamp { get; set; }
    public Guid VersionId { get; set; }
    public Guid PreviewVersionId { get; set; }

    public ResourceHistoryEntry Clone() => new()
    {
        Id = Id, Kind = Kind, PayloadSchema = PayloadSchema, Name = Name, Description = Description,
        Origin = Origin, ContentHash = ContentHash, Size = Size, CreatedAtUtc = CreatedAtUtc,
        ModifiedAtUtc = ModifiedAtUtc, HasPreview = HasPreview, Directory = Directory,
        External = External, ManifestStamp = ManifestStamp, VersionId = VersionId, PreviewVersionId = PreviewVersionId
    };
}

internal sealed class HistorySnapshotDocument
{
    public const int CurrentFormatVersion = 2;

    public int FormatVersion { get; set; } = CurrentFormatVersion;
    public string Kind { get; set; } = HistoryNodeKinds.Snapshot;
    public Guid Id { get; set; }
    public Guid ParentId { get; set; }
    public DateTime SavedAtUtc { get; set; }
    public DateTime SavedAtLocal { get; set; }
    public string ChangeReason { get; set; } = string.Empty;
    public string DetailedChangeReason { get; set; } = string.Empty;
    public ClipChangeOperatorKind Operator { get; set; } = ClipChangeOperatorKind.User;
    public string OperatorDetailName { get; set; } = string.Empty;
    public Guid ChangedByUser { get; set; }
    public string ChangedByUserDisplayName { get; set; } = string.Empty;
    public string RpcDomain { get; set; } = string.Empty;
    public string RpcOperation { get; set; } = string.Empty;
    public string SnapshotReason { get; set; } = HistorySnapshotReasons.Explicit;
    public HistoryProjectMetadata Project { get; set; } = new();
    public DraftStructureJSON Timeline { get; set; } = new();
    public List<AssetItem> Assets { get; set; } = [];
    public List<ResourceHistoryEntry> Resources { get; set; } = [];
    public long ResourceRevision { get; set; }
    public int ClipCount { get; set; }
    public int SoundtrackCount { get; set; }
    public int AssetCount { get; set; }
    public int ResourceCount { get; set; }
    public uint Duration { get; set; }
    public uint AudioDuration { get; set; }
}

internal sealed class HistoryPatchDocument
{
    public const int CurrentFormatVersion = 3;

    public int FormatVersion { get; set; } = CurrentFormatVersion;
    public string Kind { get; set; } = HistoryNodeKinds.Patch;
    public Guid Id { get; set; }
    public Guid ParentId { get; set; }
    public Guid BaseSnapshotId { get; set; }
    public DateTime SavedAtUtc { get; set; }
    public DateTime SavedAtLocal { get; set; }
    public string ChangeReason { get; set; } = string.Empty;
    public string DetailedChangeReason { get; set; } = string.Empty;
    public ClipChangeOperatorKind Operator { get; set; } = ClipChangeOperatorKind.User;
    public string OperatorDetailName { get; set; } = string.Empty;
    public Guid ChangedByUser { get; set; }
    public string ChangedByUserDisplayName { get; set; } = string.Empty;
    public string RpcDomain { get; set; } = string.Empty;
    public string RpcOperation { get; set; } = string.Empty;
    public string RpcParametersSummary { get; set; } = string.Empty;
    public List<HistoryPatchOp> Forward { get; set; } = [];
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<HistoryPatchOp>? BeforeValues { get; set; }
    public int ClipCount { get; set; }
    public int SoundtrackCount { get; set; }
    public int AssetCount { get; set; }
    public int ResourceCount { get; set; }
    public uint Duration { get; set; }
    public uint AudioDuration { get; set; }
}

internal static class HistoryPatchOpKinds
{
    internal const string SetProjectSettings = "set_project_settings";
    internal const string ClipTiming = "clip_timing";
    internal const string MoveClip = "move_clip";
    internal const string ResizeClip = "resize_clip";
    internal const string ClipGeometry = "clip_geometry";
    internal const string SetClipPosition = "set_clip_position";
    internal const string SetClipSize = "set_clip_size";
    internal const string SetClipRotation = "set_clip_rotation";
    internal const string SetClipOpacity = "set_clip_opacity";
    internal const string RenameClip = "rename_clip";
    internal const string SetClipFilePath = "set_clip_file_path";
    internal const string SetClipBindedSoundTrack = "set_clip_binded_soundtrack";
    internal const string SetClipMetadata = "set_clip_metadata";
    internal const string AddClipEffectProvider = "add_clip_effect_provider";
    internal const string RemoveClipEffectProvider = "remove_clip_effect_provider";
    internal const string UpsertClipEffectProvider = "upsert_clip_effect_provider";
    internal const string ReorderClipEffectProviders = "reorder_clip_effect_providers";
    internal const string SetClipEffectProviderEnabled = "set_clip_effect_provider_enabled";
    internal const string SetClipEffectProviderName = "set_clip_effect_provider_name";
    internal const string SetClipEffectFieldValue = "set_clip_effect_field_value";
    internal const string SetClipEffectInputAnchor = "set_clip_effect_input_anchor";
    internal const string SetClipEffectAnchor = "set_clip_effect_anchor";
    internal const string AddClip = "add_clip";
    internal const string RemoveClip = "remove_clip";
    internal const string UpsertSoundtrack = "upsert_soundtrack";
    internal const string RemoveSoundtrack = "remove_soundtrack";
    internal const string SetMutedTracks = "set_muted_tracks";
    internal const string SetDurations = "set_durations";
    internal const string UpsertAsset = "upsert_asset";
    internal const string RemoveAsset = "remove_asset";
    internal const string UpsertResource = "upsert_resource";
    internal const string RemoveResource = "remove_resource";
    internal const string SetResourcePreview = "set_resource_preview";
    internal const string SetResourceRevision = "set_resource_revision";
}

internal sealed class HistoryPatchOp
{
    public string Op { get; set; } = string.Empty;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public HistoryProjectMetadata? Project { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public Guid? ClipId { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public ClipDraftDTO? Clip { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public uint? StartFrame { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public uint? DurationFrames { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public uint? SourceStartFrame { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public uint? TrackId { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public uint? SubLayerIndex { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? StartingX { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? StartingY { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? XPixels { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? YPixels { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? WidthPixels { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? HeightPixels { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public float? Rotation { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public float? Opacity { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Name { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? FilePath { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? BindedSoundTrack { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public Guid? ProviderId { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public EffectProviderJSONStructure? Provider { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? ProviderIndex { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public Guid[]? ProviderOrder { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? Enabled { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? FieldId { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? SourceId { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public JsonElement? Value { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? Removed { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public SoundtrackDTO? Soundtrack { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? SoundtrackId { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public uint[]? MutedTracks { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public uint? Duration { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public uint? AudioDuration { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public AssetItem? Asset { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? AssetId { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public ResourceHistoryEntry? Resource { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public Guid? ResourceId { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? HasPreview { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public Guid? PreviewVersionId { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public long? ResourceRevision { get; set; }
}

internal sealed record HistoryPatchBuildResult(
    bool HasChanges,
    bool CanPatch,
    List<HistoryPatchOp> Forward,
    List<HistoryPatchOp>? BeforeValues);

internal sealed class HistoryMappingSnapshotDocument
{
    public const int CurrentFormatVersion = 1;

    public int FormatVersion { get; set; } = CurrentFormatVersion;
    public string Kind { get; set; } = HistoryNodeKinds.Mapping;
    public Guid Id { get; set; }
    public Guid ParentId { get; set; }
    public Guid BaseSnapshotId { get; set; }
    public Guid ProjectNodeId { get; set; }
    public Guid ResourceHistoryNodeId { get; set; }
    public long ResourceRevision { get; set; }
    public DateTime SavedAtUtc { get; set; }
    public DateTime SavedAtLocal { get; set; }
    public string ChangeReason { get; set; } = string.Empty;
    public string DetailedChangeReason { get; set; } = string.Empty;
    public ClipChangeOperatorKind Operator { get; set; } = ClipChangeOperatorKind.User;
    public string OperatorDetailName { get; set; } = string.Empty;
    public Guid ChangedByUser { get; set; }
    public string ChangedByUserDisplayName { get; set; } = string.Empty;
    public string RpcDomain { get; set; } = HistoryDomains.Resource;
    public string RpcOperation { get; set; } = string.Empty;
    public string RpcParametersSummary { get; set; } = string.Empty;
    public int ClipCount { get; set; }
    public int SoundtrackCount { get; set; }
    public int AssetCount { get; set; }
    public int ResourceCount { get; set; }
    public uint Duration { get; set; }
    public uint AudioDuration { get; set; }
}

internal sealed class HistoryIndexNode
{
    public Guid Id { get; set; }
    public Guid ParentId { get; set; }
    public string Kind { get; set; } = HistoryNodeKinds.Snapshot;
    public Guid BaseSnapshotId { get; set; }
    public Guid ProjectNodeId { get; set; }
    public Guid ResourceHistoryNodeId { get; set; }
    public string RelativePath { get; set; } = string.Empty;
    public DateTime SavedAtUtc { get; set; }
    public DateTime SavedAtLocal { get; set; }
    public string ChangeReason { get; set; } = string.Empty;
    public string DetailedChangeReason { get; set; } = string.Empty;
    public ClipChangeOperatorKind Operator { get; set; } = ClipChangeOperatorKind.User;
    public string OperatorDetailName { get; set; } = string.Empty;
    public Guid ChangedByUser { get; set; }
    public string ChangedByUserName { get; set; } = string.Empty;
    public string RpcDomain { get; set; } = string.Empty;
    public string RpcOperation { get; set; } = string.Empty;
    public string SnapshotReason { get; set; } = string.Empty;
    public int ClipCount { get; set; }
    public int SoundtrackCount { get; set; }
    public int AssetCount { get; set; }
    public int ResourceCount { get; set; }
    public uint Duration { get; set; }
    public uint AudioDuration { get; set; }
    public long FileSizeBytes { get; set; }
    public string Sha256 { get; set; } = string.Empty;
    public long Sequence { get; set; }
}

internal sealed class HistoryPointerRecord
{
    public long Sequence { get; set; }
    public Guid NodeId { get; set; }
    public bool IsDirty { get; set; }
    public DateTime UpdatedAtUtc { get; set; }
}

internal sealed class ResourceVersionRecord
{
    public const string EntryResourceDir = "resource_dir";
    public const string EntryPreviewFile = "preview_file";
    public const string StateLive = "live";
    public const string StateArchived = "archived";

    public Guid VersionId { get; set; }
    public Guid ResourceId { get; set; }
    public string Kind { get; set; } = string.Empty;
    public string ContentHash { get; set; } = string.Empty;
    public string EntryKind { get; set; } = EntryResourceDir;
    public string LiveRelPath { get; set; } = string.Empty;
    public string ArchiveRelPath { get; set; } = string.Empty;
    public string LocationState { get; set; } = StateLive;
    public int RefCount { get; set; }
    public DateTime CreatedAtUtc { get; set; }
}

internal sealed class HistoryMaterializedState
{
    public required HistoryProjectMetadata Project { get; set; }
    public required DraftStructureJSON Timeline { get; set; }
    public required List<AssetItem> Assets { get; set; }
    public required List<ResourceHistoryEntry> Resources { get; set; }
    public long ResourceRevision { get; set; }

    public HistoryMaterializedState DeepClone()
    {
        var opts = ProjectPersistenceService.Options;
        return new HistoryMaterializedState
        {
            Project = ProjectPersistenceService.Decode<HistoryProjectMetadata>(ProjectPersistenceService.Encode(Project)),
            Timeline = ProjectPersistenceService.Decode<DraftStructureJSON>(ProjectPersistenceService.Encode(Timeline)),
            Assets = ProjectPersistenceService.Decode<List<AssetItem>>(ProjectPersistenceService.Encode(Assets)),
            Resources = Resources.Select(r => r.Clone()).ToList(),
            ResourceRevision = ResourceRevision
        };
    }

    public static HistoryMaterializedState CreateOrigin(HistoryProjectMetadata? projectMetadata = null)
    {
        var project = projectMetadata is null
            ? new HistoryProjectMetadata()
            : new HistoryProjectMetadata
            {
                ProjectName = projectMetadata.ProjectName,
                PluginUsed = [],
                Settings = HistoryProjectMetadata.CloneSettings(projectMetadata.Settings ?? new())
            };
        var timeline = new DraftStructureJSON
        {
            SnapshotID = Guid.Empty,
            PreviousSnapshot = Guid.Empty,
            Clips = [],
            SoundTracks = [],
            MutedTracks = [],
            Duration = 0,
            AudioDuration = 0,
            ChangeReason = "Origin",
            DetailedChangeReason = string.Empty,
            ProjectSettings = HistoryProjectMetadata.CloneSettings(project.Settings)
        };
        return new HistoryMaterializedState
        {
            Project = project,
            Timeline = timeline,
            Assets = [],
            Resources = [],
            ResourceRevision = 0
        };
    }

    public static HistoryMaterializedState FromSnapshot(HistorySnapshotDocument doc)
    {
        var timeline = ProjectPersistenceService.Decode<DraftStructureJSON>(ProjectPersistenceService.Encode(doc.Timeline));
        timeline.SnapshotID = doc.Id;
        timeline.PreviousSnapshot = doc.ParentId;
        timeline.SavedAt = doc.SavedAtLocal;
        timeline.ChangeReason = doc.ChangeReason;
        timeline.DetailedChangeReason = doc.DetailedChangeReason;
        timeline.Operator = doc.Operator;
        timeline.OperatorDetailName = doc.OperatorDetailName;
        timeline.ChangedByUser = doc.ChangedByUser;
        timeline.ChangedByUserDisplayName = doc.ChangedByUserDisplayName;
        var project = doc.Project is null
            ? new HistoryProjectMetadata()
            : ProjectPersistenceService.Decode<HistoryProjectMetadata>(ProjectPersistenceService.Encode(doc.Project));
        project.Settings = HistoryProjectMetadata.CloneSettings(project.Settings ?? new());
        if (doc.Project?.Settings is not null)
            timeline.ProjectSettings = HistoryProjectMetadata.CloneSettings(project.Settings);
        return new HistoryMaterializedState
        {
            Project = project,
            Timeline = timeline,
            Assets = ProjectPersistenceService.Decode<List<AssetItem>>(ProjectPersistenceService.Encode(doc.Assets ?? [])),
            Resources = (doc.Resources ?? []).Select(r => r.Clone()).ToList(),
            ResourceRevision = doc.ResourceRevision
        };
    }
}

internal sealed record HistoryCommitMetadata(
    string ChangeReason = "",
    string DetailedChangeReason = "",
    ClipChangeOperatorKind Operator = ClipChangeOperatorKind.User,
    string OperatorDetailName = "",
    Guid ChangedByUser = default,
    string ChangedByUserDisplayName = "",
    string RpcDomain = "",
    string RpcOperation = "",
    string RpcParametersSummary = "",
    bool ForceFullSnapshot = false,
    string SnapshotReasonOverride = "");

internal sealed record ProjectResourceHistoryCommit(
    string RpcOperation,
    string ChangeReason,
    string Detail,
    string ParametersSummary,
    List<ResourceHistoryEntry> Resources,
    long Revision,
    IReadOnlyCollection<Guid> ReferencedVersionIds);
