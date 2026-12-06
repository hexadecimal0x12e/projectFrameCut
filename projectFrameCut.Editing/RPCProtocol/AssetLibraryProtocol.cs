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
    /// <summary>Persistent identifier from the client's FilePayloadProvider. When set, the file is not read from SourcePath.</summary>
    [ProtoMember(24)] public string FilePayloadId { get; set; } = "";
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

    /// <summary>
    /// Probes an asset whose bytes come from the FilePayloadProvider instead of a real file path.
    /// <paramref name="openStream"/> must return a fresh readable stream each time it is called.
    /// </summary>
    void ProbePayload(AssetItem asset, Func<Stream> openStream, long length)
        => throw new NotSupportedException("This media runtime cannot probe file payloads.");

    void WritePayloadThumbnail(AssetItem asset, string destination, Func<Stream> openStream, long length)
        => throw new NotSupportedException("This media runtime cannot render file payload thumbnails.");

    void WritePayloadTimelineThumbnails(AssetItem asset, string directory, Func<Stream> openStream, long length, CancellationToken ct)
        => throw new NotSupportedException("This media runtime cannot render file payload timeline thumbnails.");
}
