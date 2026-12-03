using projectFrameCut.Render.RenderAPIBase.Project;
using projectFrameCut.Shared;
using ProtoBuf;

namespace projectFrameCut.Editing;

public enum AssetLibraryOperation
{
    List = 1, Get, Import, Rename, Remove, RegenerateThumbnail, SetProxy,
    BeginUpload, AppendUpload, CancelUpload, FileInfo, ReadFile, ImportShared, RefreshRemote, BuildTimelineThumbnails
}

[ProtoContract]
public sealed class AssetLibraryRequest
{
    public const int ChunkBytes = 1024 * 1024;

    [ProtoMember(1)] public AssetLibraryOperation Operation { get; set; }
    [ProtoMember(2)] public bool Project { get; set; }
    [ProtoMember(3)] public string AssetId { get; set; } = "";
    [ProtoMember(4)] public string Name { get; set; } = "";
    [ProtoMember(5), System.ComponentModel.DefaultValue(AssetType.Other)] public AssetType AssetType { get; set; } = AssetType.Other;
    [ProtoMember(6)] public string SourcePath { get; set; } = "";
    [ProtoMember(7)] public bool Copy { get; set; }
    [ProtoMember(8)] public string ReplaceId { get; set; } = "";
    [ProtoMember(9)] public bool Proxy { get; set; }
    [ProtoMember(10)] public Guid UploadId { get; set; }
    [ProtoMember(11)] public long Length { get; set; }
    [ProtoMember(12)] public long Offset { get; set; }
    [ProtoMember(13)] public byte[] Content { get; set; } = [];
    [ProtoMember(14)] public string ETag { get; set; } = "";
    [ProtoMember(15)] public bool Thumbnail { get; set; }
    [ProtoMember(16)] public Guid RemoteSourceId { get; set; }
    [ProtoMember(17)] public string RemoteAssetId { get; set; } = "";
    [ProtoMember(18)] public string ProjectAssetId { get; set; } = "";
    [ProtoMember(19)] public bool DeleteFile { get; set; }
    [ProtoMember(20)] public bool Persist { get; set; }
    [ProtoMember(21)] public Guid EditingSessionId { get; set; }
    [ProtoMember(22)] public EditingChange? Change { get; set; }
    [ProtoMember(23)] public bool RenderMedia { get; set; }
}

[ProtoContract]
public sealed class AssetLibraryResponse
{
    [ProtoMember(1)] public string Json { get; set; } = "";
    [ProtoMember(2)] public Guid UploadId { get; set; }
    [ProtoMember(3)] public long Length { get; set; }
    [ProtoMember(4)] public string FileName { get; set; } = "";
    [ProtoMember(5)] public string ETag { get; set; } = "";
    [ProtoMember(6)] public byte[] Content { get; set; } = [];
    [ProtoMember(7)] public EditingRevision? Version { get; set; }
}

public interface IAssetMediaRuntime
{
    void ProbeAsset(AssetItem asset);
    void WriteAssetThumbnail(AssetItem asset, string destination);
    void WriteAssetTimelineThumbnails(AssetItem asset, string directory, CancellationToken ct);
    void EncodeAssetProxy(string source, string destination);
}
