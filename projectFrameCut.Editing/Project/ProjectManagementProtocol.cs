using System.ComponentModel;
using System.Text.Json;
using projectFrameCut.Render.Contracts;
using ProtoBuf;

namespace projectFrameCut.Editing;

[ProtoContract]
public enum ProjectOpenMode
{
    [ProtoEnum] Default = 0,
    [ProtoEnum] JoinAsMaster = 1,
    [ProtoEnum] JoinAsSlave = 2,
    [ProtoEnum] TakeoverOwner = 3,
}

public sealed record ProjectOwnerOccupiedDetails(
    bool OwnerOccupied,
    bool CanJoin,
    bool CanTakeover,
    string OwnerDisplayName = "",
    int ActiveSessionCount = 0)
{
    public string Serialize() => JsonSerializer.Serialize(this);

    public static bool TryParse(string? details, out ProjectOwnerOccupiedDetails? result)
    {
        result = null;
        if (string.IsNullOrWhiteSpace(details)) return false;
        try
        {
            result = JsonSerializer.Deserialize<ProjectOwnerOccupiedDetails>(details);
            return result is not null;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}

public enum ProjectManagementOperation
{
    ListProjects = 3000,
    OpenProjectSession,
    RenewProjectSession,
    CloseProjectSession,
    ReadProject,
    CreateProject,
    ImportProject,
    CloneProject,
    RenameProject,
    DeleteProject,
    ReadRenderSnapshot,
    ReadArtifactChunk,
    ExportProject,
    OpenEditingSession,
    ReadProjectThumbnail,
    BeginRenderUpload,
    AppendRenderUpload,
    CancelRenderUpload,
    OpenRenderSession,
    ConfirmProjectRecovery,
}

[ProtoContract]
public sealed class ProjectCatalogEntry
{
    [ProtoMember(1)] public string Id { get; set; } = "";
    [ProtoMember(2)] public string Name { get; set; } = "";
    [ProtoMember(3)] public DateTime? LastChanged { get; set; }
    [ProtoMember(4)] public string LocalPath { get; set; } = "";
    [ProtoMember(5)] public string Thumbnail { get; set; } = "";
    [ProtoMember(6)] public bool IsBroken { get; set; }
}

[ProtoContract]
public sealed class ProjectCatalog
{
    [ProtoMember(1)] public List<ProjectCatalogEntry> Projects { get; set; } = [];
}

[ProtoContract]
public sealed class ProjectThumbnail
{
    [ProtoMember(1)] public byte[] Content { get; set; } = [];
}

[ProtoContract]
public sealed class ProjectManagementRequest
{
    [ProtoMember(1)] public string ProjectId { get; set; } = "";
    [ProtoMember(2)] public string LocalPath { get; set; } = "";
    [ProtoMember(3)] public string Name { get; set; } = "";
    [ProtoMember(4)] public string ProjectJson { get; set; } = "";
    [ProtoMember(5)] public string TimelineJson { get; set; } = "";
    [ProtoMember(6)] public string AssetsJson { get; set; } = "";
    [ProtoMember(7)] public bool ReadOnly { get; set; }
    [ProtoMember(8)] public Dictionary<string, string> PackagedFiles { get; set; } = [];
    [ProtoMember(9)] public int Width { get; set; }
    [ProtoMember(10)] public int Height { get; set; }
    [ProtoMember(11)] public uint FrameRate { get; set; }
    [ProtoMember(12)] public Guid UploadId { get; set; }
    [ProtoMember(13)] public long Offset { get; set; }
    [ProtoMember(14)] public byte[] Content { get; set; } = [];
    [ProtoMember(15)] public long Length { get; set; }
    [ProtoMember(16)] public ProjectOpenMode OpenMode { get; set; } = ProjectOpenMode.Default;
    [ProtoMember(17)] public string ClientDisplayName { get; set; } = "";
    [ProtoMember(18)] public bool UseSavedTimeline { get; set; }
    [ProtoMember(19)] public Guid RecoverySnapshotId { get; set; }
}

[ProtoContract]
public sealed class RenderUploadInfo
{
    [ProtoMember(1)] public Guid UploadId { get; set; }
    [ProtoMember(2)] public int ChunkBytes { get; set; }
}

[ProtoContract]
public sealed class ManagedProjectSessionInfo
{
    [ProtoMember(1)] public Guid SessionId { get; set; }
    [ProtoMember(2)] public string RelativeAddress { get; set; } = "";
    [ProtoMember(3)] public string Token { get; set; } = "";
    [ProtoMember(4)] public int TimeoutSeconds { get; set; }
    [ProtoMember(5), DefaultValue(EditingSessionRole.Owner)] public EditingSessionRole Role { get; set; } = EditingSessionRole.Owner;
    [ProtoMember(6)] public Guid EditingSessionId { get; set; }
    [ProtoMember(7)] public bool NeedsRecoveryChoice { get; set; }
    [ProtoMember(8)] public EditingProjectState? SavedTimeline { get; set; }
    [ProtoMember(9)] public EditingProjectState? LatestSnapshot { get; set; }
}

[ProtoContract]
public sealed class ProjectArtifactChunkRequest
{
    public const int MaxBytes = 1024 * 1024;
    [ProtoMember(1)] public ArtifactRequest Artifact { get; set; } = new();
    [ProtoMember(2)] public long Offset { get; set; }
    [ProtoMember(3)] public int Count { get; set; }
}

[ProtoContract]
public sealed class ProjectArtifactChunk
{
    [ProtoMember(1)] public long Length { get; set; }
    [ProtoMember(2)] public string ContentType { get; set; } = "";
    [ProtoMember(3)] public byte[] Content { get; set; } = [];
}

public sealed class ProjectManagementClient(IRenderTransport transport) : IAsyncDisposable
{
    public async ValueTask<T> SendAsync<T>(ProjectManagementOperation operation, ProjectManagementRequest? request = null,
        CancellationToken cancellationToken = default)
    {
        var envelope = CreateRequest(operation, request ?? new ProjectManagementRequest());
        var response = await transport.SendAsync(envelope, cancellationToken).ConfigureAwait(false);
        ThrowIfError(response);
        if (response.RequestId != envelope.RequestId) throw new IOException("Project management response request ID mismatch.");
        return RenderRpcSerializer.Deserialize<T>(response.Payload);
    }

    public static RenderRequestEnvelope CreateRequest<T>(ProjectManagementOperation operation, T request) => new()
    {
        RequestId = Guid.NewGuid(),
        ClientId = "project-management",
        OperationCode = (int)operation,
        Payload = RenderRpcSerializer.Serialize(request)
    };

    public static void ThrowIfError(RenderResponseEnvelope response)
    {
        if (response.Error is { } error) throw new RenderRpcException(error);
    }

    public ValueTask DisposeAsync() => transport.DisposeAsync();
}
