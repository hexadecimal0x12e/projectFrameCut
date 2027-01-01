using ProtoBuf;

namespace projectFrameCut.Editing;

public enum ProjectResourceOperation
{
    ListLibraries = 1, Query, Get, Mutate,
    BeginUpload, AppendUpload, CommitUpload, CancelUpload,
    ReadPackage, GetPreview, SetPreview, Scan, RegisterDirectory,
    GetHistoryStatus, SetHistoryEnabled, ReadHistory,
    RestoreHistory, UndoHistory, RedoHistory,
    DeleteHistoryNodes, ClearHistory, CollectHistoryGarbage
}

[ProtoContract]
public sealed class ProjectResourceRequest
{
    [ProtoMember(1)] public ProjectResourceOperation Operation { get; set; }
    [ProtoMember(2)] public string Scope { get; set; } = "global";
    [ProtoMember(3)] public string Json { get; set; } = "";
    [ProtoMember(4)] public string Id { get; set; } = "";
    [ProtoMember(5)] public string ContentHash { get; set; } = "";
    [ProtoMember(6)] public Guid UploadId { get; set; }
    [ProtoMember(7)] public long Offset { get; set; }
    [ProtoMember(8)] public byte[] Content { get; set; } = [];
}

[ProtoContract]
public sealed class ProjectResourceResponse
{
    [ProtoMember(1)] public string Json { get; set; } = "";
    [ProtoMember(2)] public Guid UploadId { get; set; }
    [ProtoMember(3)] public string ContentHash { get; set; } = "";
    [ProtoMember(4)] public long Offset { get; set; }
    [ProtoMember(5)] public long Length { get; set; }
    [ProtoMember(6)] public bool Done { get; set; }
    [ProtoMember(7)] public byte[] Content { get; set; } = [];
    [ProtoMember(8)] public string PackageHash { get; set; } = "";
}
