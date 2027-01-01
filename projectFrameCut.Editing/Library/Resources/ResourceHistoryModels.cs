using projectFrameCut.Shared;

namespace projectFrameCut.Editing;

internal static class ResourceHistoryNodeKinds
{
    internal const string Snapshot = "snapshot";
    internal const string Patch = "patch";
}

internal sealed class ResourceHistorySnapshotDocument
{
    public const int CurrentFormatVersion = 1;

    public int FormatVersion { get; set; } = CurrentFormatVersion;
    public string Kind { get; set; } = ResourceHistoryNodeKinds.Snapshot;
    public Guid Id { get; set; }
    public Guid ParentId { get; set; }
    public DateTime SavedAtUtc { get; set; }
    public DateTime SavedAtLocal { get; set; }
    public string ChangeReason { get; set; } = string.Empty;
    public string DetailedChangeReason { get; set; } = string.Empty;
    public string RpcOperation { get; set; } = string.Empty;
    public string RpcParametersSummary { get; set; } = string.Empty;
    public long Revision { get; set; }
    public List<ResourceHistoryEntry> Resources { get; set; } = [];
    public int ResourceCount { get; set; }
}

internal sealed class ResourceHistoryIndexNode
{
    public Guid Id { get; set; }
    public Guid ParentId { get; set; }
    public string Kind { get; set; } = ResourceHistoryNodeKinds.Snapshot;
    public string RelativePath { get; set; } = string.Empty;
    public DateTime SavedAtUtc { get; set; }
    public DateTime SavedAtLocal { get; set; }
    public string ChangeReason { get; set; } = string.Empty;
    public string DetailedChangeReason { get; set; } = string.Empty;
    public string RpcOperation { get; set; } = string.Empty;
    public string RpcParametersSummary { get; set; } = string.Empty;
    public long Revision { get; set; }
    public int ResourceCount { get; set; }
    public long FileSizeBytes { get; set; }
    public string Sha256 { get; set; } = string.Empty;
    public long Sequence { get; set; }
}

internal sealed class ResourceHistoryPointerRecord
{
    public long Sequence { get; set; }
    public Guid NodeId { get; set; }
    public DateTime UpdatedAtUtc { get; set; }
}

internal sealed class ResourceHistoryState
{
    public List<ResourceHistoryEntry> Resources { get; set; } = [];
    public long Revision { get; set; }

    public ResourceHistoryState Clone() => new()
    {
        Resources = Resources.Select(r => r.Clone()).ToList(),
        Revision = Revision
    };
}

internal sealed record ResourceHistoryCommitNotification(
    Guid ResourceHistoryNodeId,
    Guid ParentResourceHistoryNodeId,
    long Revision,
    DateTime SavedAtUtc,
    DateTime SavedAtLocal,
    string RpcOperation,
    string ChangeReason,
    string Detail,
    string ParametersSummary,
    List<ResourceHistoryEntry> Resources);

public sealed class ResourceHistoryStatus
{
    public string Scope { get; set; } = string.Empty;
    public bool Enabled { get; set; }
    public string HistoryRoot { get; set; } = string.Empty;
    public Guid CurrentNodeId { get; set; }
    public int NodeCount { get; set; }
    public bool CanUndo { get; set; }
    public bool CanRedo { get; set; }
}

public sealed class ResourceHistoryNodeInfo
{
    public Guid Id { get; set; }
    public Guid ParentId { get; set; }
    public List<Guid> NextIds { get; set; } = [];
    public string Kind { get; set; } = ResourceHistoryNodeKinds.Snapshot;
    public DateTime SavedAtUtc { get; set; }
    public DateTime SavedAtLocal { get; set; }
    public string ChangeReason { get; set; } = string.Empty;
    public string DetailedChangeReason { get; set; } = string.Empty;
    public string RpcOperation { get; set; } = string.Empty;
    public string RpcParametersSummary { get; set; } = string.Empty;
    public long Revision { get; set; }
    public int ResourceCount { get; set; }
    public bool IsCurrent { get; set; }
}

public sealed class ResourceHistoryGraph
{
    public ResourceHistoryStatus Status { get; set; } = new();
    public List<ResourceHistoryNodeInfo> Nodes { get; set; } = [];
}

public sealed class SetResourceHistoryEnabledRequest
{
    public bool Enabled { get; set; }
    public bool DeleteData { get; set; }
}

public sealed class DeleteResourceHistoryNodesRequest
{
    public List<Guid> NodeIds { get; set; } = [];
}

public sealed class ClearResourceHistoryRequest
{
    public bool DisableAfterClear { get; set; }
}

public sealed class ResourceHistoryGcResult
{
    public int RemovedEntries { get; set; }
}
