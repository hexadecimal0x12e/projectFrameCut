using ProtoBuf;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace projectFrameCut.Render.Contracts;

public static class RenderProtocol
{
    public const string AdditionalPipePrefix = "projectFrameCut-rpc-";
    public const string EditingPipeSuffix = "-editing_rpc";
    public const string RenderingPipeSuffix = "-rendering_rpc";
    public const int CurrentVersion = 2;
    public const int MinimumSupportedVersion = 2;
    public const int PipeProtocolVersion = 1;
    public const int MaxPipeFrameBytes = 256 * 1024 * 1024;
}

[ProtoContract]
public sealed class RenderPipeHandshake
{
    [ProtoMember(1)] public int ProtocolVersion { get; set; } = RenderProtocol.PipeProtocolVersion;
    [ProtoMember(2)] public string ClientId { get; set; } = string.Empty;
    [ProtoMember(3)] public string Token { get; set; } = string.Empty;
    [ProtoMember(4)] public bool Accepted { get; set; }
    [ProtoMember(5)] public string Error { get; set; } = string.Empty;
    [ProtoMember(6)] public RenderCapabilities? Capabilities { get; set; }
    [ProtoMember(7)] public List<ExternalRpcClientAuthorization> PersistentAuthorizations { get; set; } = [];
}

[ProtoContract]
public enum RenderOperation
{
    [ProtoEnum] Unknown = 0,
    [ProtoEnum] GetCapabilities = 1,

    [ProtoEnum] OpenProject = 2,
    [ProtoEnum] CloseProject = 3,
    [ProtoEnum] GetProjectSnapshot = 4,
    [ProtoEnum] GetTimeline = 5,
    [ProtoEnum] GetAssetMetadata = 6,
    [ProtoEnum] GetAvailableEffects = 7,
    [ProtoEnum] RenderTimelineFrame = 8,
    [ProtoEnum] RenderTimelineSegment = 9,
    [ProtoEnum] RenderClipPreview = 10,
    [ProtoEnum] RenderClipPreviewBatch = 11,
    [ProtoEnum] RenderProject = 12,
    [ProtoEnum] GetJobStatus = 13,
    [ProtoEnum] CancelJob = 14,
    [ProtoEnum] ReleaseArtifact = 15,
    [ProtoEnum] RenderAudioSegment = 16,
    [ProtoEnum] ListRenderJobs = 17,
    [ProtoEnum] CreateAdditionalPipe = 18,
    [ProtoEnum] GetExternalRpcRequest = 19,
    [ProtoEnum] ResolveExternalRpcRequest = 20,
    [ProtoEnum] RegisterExternalVideoSources = 21,
    [ProtoEnum] UnregisterExternalVideoSources = 22,
    [ProtoEnum] ListExternalVideoSources = 23,
    [ProtoEnum] CompleteExternalVideoSourceCallback = 24,
    [ProtoEnum] ExternalVideoSourceCreate = 25,
    [ProtoEnum] ExternalVideoSourceInitialize = 26,
    [ProtoEnum] ExternalVideoSourceReadFrame = 27,
    [ProtoEnum] ExternalVideoSourceRelease = 28,
    [ProtoEnum] ListProjectExternalSources = 43,
    [ProtoEnum] SetProjectExternalSources = 44,
    [ProtoEnum] ListExternalVideoSourceClients = 45,
    [ProtoEnum] ManageExternalVideoSourceClient = 46,
    [ProtoEnum] RegisterExternalAudioSources = 47,
    [ProtoEnum] UnregisterExternalAudioSources = 48,
    [ProtoEnum] ListExternalAudioSources = 49,
    [ProtoEnum] ExternalAudioSourceCreate = 50,
    [ProtoEnum] ExternalAudioSourceInitialize = 51,
    [ProtoEnum] ExternalAudioSourceReadSamples = 52,
    [ProtoEnum] ExternalAudioSourceRelease = 53,
    [ProtoEnum] RegisterExternalMaskSources = 54,
    [ProtoEnum] UnregisterExternalMaskSources = 55,
    [ProtoEnum] ListExternalMaskSources = 56,
    [ProtoEnum] ExternalMaskSourceProcess = 57,
    [ProtoEnum] StartDynamicPreview = 58,
    [ProtoEnum] StopDynamicPreview = 59,
    [ProtoEnum] GenerateTimelineThumbnails = 60,
    [ProtoEnum] RenderEffectBindingPreview = 61,
    [ProtoEnum] GetContentCatalog = 62,
    [ProtoEnum] FilePayloadPick = 63,
    [ProtoEnum] FilePayloadImport = 64,
    [ProtoEnum] FilePayloadStat = 65,
    [ProtoEnum] FilePayloadRead = 66,
    [ProtoEnum] FilePayloadRelease = 67,
    [ProtoEnum] CompleteRpcCallback = 68,
    [ProtoEnum] RenderEffectTryout = 69,
    [ProtoEnum] SerializeEffectGroup = 130,
    [ProtoEnum] CreateExternalSourcePath = 131,
    [ProtoEnum] ImportVectorFile = 132,
    [ProtoEnum] RegisterGuiProject = 30,
    [ProtoEnum] UnregisterGuiProject = 31,
    [ProtoEnum] GetGuiProjectWork = 32,
    [ProtoEnum] CompleteGuiProjectWork = 33,
    [ProtoEnum] InvokeGuiProject = 34,
    [ProtoEnum] GetGuiProjectSession = 35,
    [ProtoEnum] CreateGuiProjectPipe = 36,
    [ProtoEnum] GetProjectHistory = 37,
    [ProtoEnum] UndoProjectHistory = 38,
    [ProtoEnum] RedoProjectHistory = 39,
    [ProtoEnum] RestoreProjectHistory = 40,
    [ProtoEnum] ControlPreviewAudio = 41,
    [ProtoEnum] GetPreviewAudioClock = 42,
    [ProtoEnum] OpenHeadlessProject = 100,
    [ProtoEnum] GetHeadlessProjectSnapshot = 101,
    [ProtoEnum] ReloadHeadlessProject = 102,
    [ProtoEnum] ApplyHeadlessProjectSnapshot = 103,
    [ProtoEnum] ListHeadlessClips = 104,
    [ProtoEnum] GetHeadlessClip = 105,
    [ProtoEnum] UpsertHeadlessClip = 106,
    [ProtoEnum] MoveHeadlessClip = 107,
    [ProtoEnum] PatchHeadlessClip = 108,
    [ProtoEnum] DeleteHeadlessClip = 109,
    [ProtoEnum] AddOrReplaceHeadlessEffect = 110,
    [ProtoEnum] RemoveHeadlessEffect = 111,
    [ProtoEnum] AddOrReplaceHeadlessEffectProvider = 112,
    [ProtoEnum] RemoveHeadlessEffectProvider = 113,
    [ProtoEnum] SaveHeadlessProject = 114,
    [ProtoEnum] ApplyHeadlessProjectEdit = 115,

    [ProtoEnum] IsolationNegotiate = 2000,
    [ProtoEnum] IsolationLoadPlugin = 2001,
    [ProtoEnum] IsolationCreateProvider = 2002,
    [ProtoEnum] IsolationBuildProvider = 2003,
    [ProtoEnum] IsolationCloneEffect = 2004,
    [ProtoEnum] IsolationReleaseObject = 2005,
    [ProtoEnum] IsolationProcessNormalEffect = 2006,
    [ProtoEnum] IsolationProcessContinuousEffect = 2007,
    [ProtoEnum] IsolationProcessMixture = 2008,
    [ProtoEnum] IsolationSupportsSourceReplacement = 2009,
    [ProtoEnum] IsolationProcessSourceReplacement = 2010,
    [ProtoEnum] IsolationCreateVideoSource = 2011,
    [ProtoEnum] IsolationInitializeVideoSource = 2012,
    [ProtoEnum] IsolationReadVideoFrame = 2013,
    [ProtoEnum] IsolationShutdown = 2014,
    [ProtoEnum] IsolationAuthorizePlugin = 2015,
    [ProtoEnum] IsolationInvokeProjectTool = 2016,
    [ProtoEnum] IsolationUpdateProjectPluginConfiguration = 2017,
    [ProtoEnum] IsolationCreatePluginChannel = 2018,
    [ProtoEnum] IsolationRegisterPluginChannel = 2019,
    [ProtoEnum] IsolationAuthorizeExternalBackend = 2020,
    [ProtoEnum] IsolationPluginProjectLoad = 2021,
    [ProtoEnum] IsolationPluginProjectSave = 2022,
    [ProtoEnum] IsolationPluginProjectClose = 2023,
    [ProtoEnum] IsolationCreateAudioSource = 2024,
    [ProtoEnum] IsolationInitializeAudioSource = 2025,
    [ProtoEnum] IsolationReadAudioSamples = 2026,
    [ProtoEnum] IsolationCreateVideoWriter = 2027,
    [ProtoEnum] IsolationInitializeVideoWriter = 2028,
    [ProtoEnum] IsolationAppendVideoWriterFrame = 2029,
    [ProtoEnum] IsolationFinishVideoWriter = 2030,
    [ProtoEnum] IsolationVideoWriterSupportsCodec = 2031,
    [ProtoEnum] IsolationCreateClip = 2037,
    [ProtoEnum] IsolationReadClipFrame = 2038,
    [ProtoEnum] IsolationReinitializeClip = 2039,
    [ProtoEnum] IsolationCreateSoundTrack = 2040,
    [ProtoEnum] IsolationReadSoundTrackSamples = 2041,
    [ProtoEnum] IsolationReinitializeSoundTrack = 2042,
    [ProtoEnum] IsolationCreateVectorComponent = 2043,
    [ProtoEnum] IsolationComputeVectorComponent = 2044,
    [ProtoEnum] IsolationProcessAudioEffect = 2045,
    [ProtoEnum] IsolationProcessTextEffect = 2046,
    [ProtoEnum] IsolationMapSpeedFrame = 2047,
    [ProtoEnum] IsolationMapSpeedLength = 2048,
    [ProtoEnum] IsolationGetClipPosition = 2049,
    [ProtoEnum] IsolationGetEffectValue = 2050,
    [ProtoEnum] IsolationCreateEffectImplementation = 2057,
    [ProtoEnum] IsolationProcessVectorComponentEffect = 2058,
    [ProtoEnum] IsolationAuthorizeProjectExternalSource = 2059,
    [ProtoEnum] IsolationListProjectExternalSources = 2060,
    [ProtoEnum] IsolationProcessTransformEffect = 2061,
    [ProtoEnum] IsolationProcessVectorPictureEffect = 2062,
    [ProtoEnum] IsolationComputeEffect = 2063,
    [ProtoEnum] IsolationResolveFieldTypes = 2064,
    [ProtoEnum] IsolationListProjectExternalAudioSources = 2065,
    [ProtoEnum] IsolationListProjectExternalMaskSources = 2066,
    [ProtoEnum] IsolationEditKeyFrames = 2067,
    [ProtoEnum] IsolationFullDynamicEffect = 2068,
    [ProtoEnum] IsolationCreateVirtualVideoSource = 2069,
    [ProtoEnum] IsolationInitVirtualVideoSource = 2070,
    [ProtoEnum] IsolationGenerateVirtualVideoFrame = 2071,
    [ProtoEnum] IsolationReadDynamicCollectionItem = 2072,

    [ProtoEnum] ForceCollect = int.MaxValue - 1,
    [ProtoEnum] TestingBackendCrash = int.MaxValue,

}

[ProtoContract]
public enum RenderJobState
{
    [ProtoEnum] Unknown = 0,
    [ProtoEnum] Queued = 1,
    [ProtoEnum] Running = 2,
    [ProtoEnum] Completed = 3,
    [ProtoEnum] Failed = 4,
    [ProtoEnum] Canceled = 5,
}

[ProtoContract]
public enum RenderErrorCode
{
    [ProtoEnum] None = 0,
    [ProtoEnum] InvalidRequest = 1,
    [ProtoEnum] ProtocolMismatch = 2,
    [ProtoEnum] SessionNotFound = 3,
    [ProtoEnum] ClipNotFound = 4,
    [ProtoEnum] ArtifactNotFound = 5,
    [ProtoEnum] Unsupported = 6,
    [ProtoEnum] Canceled = 7,
    [ProtoEnum] BackendFailure = 8,
    [ProtoEnum] Unauthorized = 9,
    [ProtoEnum] ProjectNotFound = 10,
    [ProtoEnum] VersionConflict = 11,
    [ProtoEnum] HeadlessUnsupported = 12,
    [ProtoEnum] ProjectInUse = 13,
    [ProtoEnum] ClipLocked = 14,
    [ProtoEnum] ClipLockRequired = 15,
}

[ProtoContract]
public sealed class RemoteError
{
    [ProtoMember(1)] public RenderErrorCode Code { get; set; }
    [ProtoMember(2)] public string Message { get; set; } = string.Empty;
    [ProtoMember(3)] public string Details { get; set; } = string.Empty;
    [ProtoMember(4)] public bool Retryable { get; set; }
    [ProtoMember(5)] public bool HasException { get; set; }
    [ProtoMember(6)] public string ExceptionTypeFullName { get; set; } = string.Empty;
    [ProtoMember(7)] public string ExceptionMessage { get; set; } = string.Empty;
    [ProtoMember(8)] public string ExceptionStackTrace { get; set; } = string.Empty;

    public Exception AsException()
    {
        if (!JsonSerializer.IsReflectionEnabledByDefault || !HasException) return new RemoteRenderException(this);

        var type = Type.GetType(ExceptionTypeFullName);
        if (type != null)
        {
            var exception = (Exception?)Activator.CreateInstance(type, ExceptionMessage);
            if (exception != null)
            {
                exception.Data["OriginStackTrace"] = ExceptionStackTrace;
                exception.Data["RenderErrorCode"] = Code;
                exception.Data[nameof(Code)] = Code;
                exception.Data["RenderErrorDetails"] = Details;
                exception.Data[nameof(Details)] = Details;
                exception.Data["RemoteErrorInfo"] = Message;
                return exception;
            }
        }

        return new RemoteRenderException(this);
    }

    [DoesNotReturn]
    public void ThrowAsException()
    {
        throw AsException();
    }

    public RemoteError(Exception ex, RenderErrorCode code = RenderErrorCode.BackendFailure, bool retryable = false, string? customMessage = null, string? customDetails = null)
    {
        Code = code;
        Message = customMessage ?? ex?.Message ?? "An error occurred.";
        Details = customDetails ?? ex?.ToString() ?? Environment.StackTrace;
        Retryable = retryable;
        HasException = true;
        ExceptionTypeFullName = ex?.GetType().FullName ?? string.Empty;
        ExceptionMessage = ex?.Message ?? string.Empty;
        ExceptionStackTrace = ex?.StackTrace ?? string.Empty;
    }
    public RemoteError()
    {
        if (Environment.GetEnvironmentVariables().Contains("PJFC_ANNOUNCE_EXCEPTIONLESS_REMOTEERROR"))
        {
            [DllImport("user32.dll", CharSet = CharSet.Unicode)]
            static extern int MessageBox(IntPtr hWnd, String text, String caption, uint type);

            _ = MessageBox(0, Environment.StackTrace, $"RemoteError on {DateTime.Now}", 0);
        }
    }
}

[ProtoContract]
public sealed class EmptyRequest { }

[ProtoContract]
public sealed class EmptyResponse
{
    [ProtoMember(1)] public bool Success { get; set; } = true;
}


[ProtoContract]
public sealed class RenderRequestEnvelope
{
    [ProtoMember(1)] public int ProtocolVersion { get; set; } = RenderProtocol.CurrentVersion;
    [ProtoMember(2)] public Guid RequestId { get; set; } = Guid.NewGuid();
    [ProtoMember(3)] public string ClientId { get; set; } = string.Empty;
    [ProtoMember(4)] public int OperationCode { get; set; }
    [ProtoIgnore] public RenderOperation Operation { get => (RenderOperation)OperationCode; set => OperationCode = (int)value; }
    [ProtoMember(5)] public byte[] Payload { get; set; } = [];
    [ProtoMember(6)] public Guid CancelRequestId { get; set; }
    // Assigned by the server transport, never accepted from the wire.
    [ProtoIgnore] public Guid ConnectionId { get; set; }
    [ProtoIgnore] public Guid AuthenticatedSessionId { get; set; }
    [ProtoIgnore] public int AuthenticatedRole { get; set; }
}

[ProtoContract]
public sealed class RenderResponseEnvelope
{
    [ProtoMember(1)] public int ProtocolVersion { get; set; } = RenderProtocol.CurrentVersion;
    [ProtoMember(2)] public Guid RequestId { get; set; }
    [ProtoMember(3)] public byte[] Payload { get; set; } = [];
    [ProtoMember(4)] public RemoteError? Error { get; set; }
    [ProtoMember(5)] public List<RemoteLogEntry> Logs { get; set; } = [];
    [ProtoMember(6)] public RenderRequestEnvelope? CallbackRequest { get; set; }
    [ProtoMember(7)] public DynamicPreviewClock? DynamicPreviewClock { get; set; }
}

[ProtoContract]
public sealed class RemoteLogEntry
{
    [ProtoMember(1)] public string Level { get; set; } = "info";
    [ProtoMember(2)] public string Message { get; set; } = string.Empty;
}

[ProtoContract]
public sealed class CreateAdditionalPipeResponse
{
    [ProtoMember(1)] public string Token { get; set; } = string.Empty;
    [ProtoMember(2)] public string Prefix { get; set; } = string.Empty;
}

[ProtoContract]
public sealed class RenderCapabilities
{
    [ProtoMember(1)] public int ProtocolVersion { get; set; }
    [ProtoMember(2)] public int MinimumProtocolVersion { get; set; }
    [ProtoMember(3)] public string BackendVersion { get; set; } = string.Empty;
    [ProtoMember(4)] public List<string> Operations { get; set; } = [];
    [ProtoMember(5)] public List<string> Encoders { get; set; } = [];
    [ProtoMember(6)] public List<string> Features { get; set; } = [];
}

[ProtoContract]
public sealed class AssetPathEntry
{
    [ProtoMember(1)] public string AssetId { get; set; } = string.Empty;
    [ProtoMember(2)] public string Path { get; set; } = string.Empty;
}

[ProtoContract]
public sealed class OpenProjectRequest
{
    [ProtoMember(1)] public Guid SessionId { get; set; }
    [ProtoMember(2)] public string ProjectRoot { get; set; } = string.Empty;
    [ProtoMember(3)] public string ProjectJson { get; set; } = string.Empty;
    [ProtoMember(4)] public string TimelineJson { get; set; } = string.Empty;
    [ProtoMember(5)] public string ProxyRoot { get; set; } = string.Empty;
    [ProtoMember(6)] public List<AssetPathEntry> Assets { get; set; } = [];
    [ProtoMember(7)] public int ProjectWidth { get; set; }
    [ProtoMember(8)] public int ProjectHeight { get; set; }
    [ProtoMember(9)] public int FrameRate { get; set; }
    [ProtoMember(10)] public string CacheNamespace { get; set; } = string.Empty;
    [ProtoMember(11)] public List<ProjectExternalSourceApproval> AllowedExternalSources { get; set; } = [];
    [ProtoMember(12)] public string CacheRoot { get; set; } = string.Empty;
    [ProtoMember(13)] public Guid EditingSessionId { get; set; }
    [ProtoMember(14)] public long EditingRevision { get; set; }
    [ProtoMember(15)] public bool UseSuppliedState { get; set; }
    [ProtoMember(16)] public bool ResolveEditingMedia { get; set; }
    [ProtoMember(17)] public bool DisableProjectPlugins { get; set; }
}

[ProtoContract]
public sealed class RenderSession
{
    [ProtoMember(1)] public Guid SessionId { get; set; }
    [ProtoMember(2)] public string ProjectName { get; set; } = string.Empty;
    [ProtoMember(3)] public int ProjectWidth { get; set; }
    [ProtoMember(4)] public int ProjectHeight { get; set; }
    [ProtoMember(5)] public int FrameRate { get; set; }
    [ProtoMember(6)] public uint Duration { get; set; }
    [ProtoMember(7)] public int ClipCount { get; set; }
    [ProtoMember(8)] public string SnapshotHash { get; set; } = string.Empty;
    [ProtoMember(9)] public FrameHashIndex HashIndex { get; set; } = new();
    [ProtoMember(10)] public List<Guid> CacheableClipIds { get; set; } = [];
    [ProtoMember(11)] public string CacheRoot { get; set; } = string.Empty;
    [ProtoMember(12)] public bool HasAudio { get; set; }
}

[ProtoContract]
public sealed class FrameHashIndex
{
    [ProtoMember(1)] public string Version { get; set; } = string.Empty;
    [ProtoMember(2)] public string SnapshotHash { get; set; } = string.Empty;
    [ProtoMember(3)] public List<FrameHashEntry> FrameHashes { get; set; } = [];
    [ProtoMember(4)] public List<ClipFrameHashIndex> ClipHashes { get; set; } = [];
}

[ProtoContract]
public sealed class ClipFrameHashIndex
{
    [ProtoMember(1)] public Guid ClipId { get; set; }
    [ProtoMember(2)] public List<FrameHashEntry> FrameHashes { get; set; } = [];
}

[ProtoContract]
public sealed class FrameHashEntry
{
    [ProtoMember(1)] public uint FrameIndex { get; set; }
    [ProtoMember(2)] public string Hash { get; set; } = string.Empty;
}

[ProtoContract]
public sealed class SessionRequest
{
    [ProtoMember(1)] public Guid SessionId { get; set; }
}

[ProtoContract]
public sealed class ProjectSnapshot
{
    [ProtoMember(1)] public RenderSession Session { get; set; } = new();
    [ProtoMember(2)] public string ProjectJson { get; set; } = string.Empty;
    [ProtoMember(3)] public string TimelineJson { get; set; } = string.Empty;
}

[ProtoContract]
public sealed class TimelineSnapshot
{
    [ProtoMember(1)] public Guid SessionId { get; set; }
    [ProtoMember(2)] public uint Duration { get; set; }
    [ProtoMember(3)] public int ClipCount { get; set; }
    [ProtoMember(4)] public List<TimelineClip> Clips { get; set; } = [];
}

[ProtoContract]
public sealed class TimelineClip
{
    [ProtoMember(1)] public Guid ClipId { get; set; }
    [ProtoMember(2)] public string Name { get; set; } = string.Empty;
    [ProtoMember(3)] public string TypeName { get; set; } = string.Empty;
    [ProtoMember(4)] public uint LayerIndex { get; set; }
    [ProtoMember(5)] public uint SubLayerIndex { get; set; }
    [ProtoMember(6)] public uint StartFrame { get; set; }
    [ProtoMember(7)] public uint Duration { get; set; }
}

[ProtoContract]
public sealed class RenderArtifact
{
    [ProtoMember(1)] public Guid ArtifactId { get; set; } = Guid.NewGuid();
    [ProtoMember(2)] public Guid SessionId { get; set; }
    [ProtoMember(3)] public string ProjectRelativePath { get; set; } = string.Empty;
    [ProtoMember(4)] public string MediaType { get; set; } = "application/octet-stream";
    [ProtoMember(5)] public long Size { get; set; }
    [ProtoMember(6)] public string ContentHash { get; set; } = string.Empty;
    [ProtoMember(7)] public int Width { get; set; }
    [ProtoMember(8)] public int Height { get; set; }
    [ProtoMember(9)] public double FrameRate { get; set; }
    [ProtoMember(10)] public bool CacheHit { get; set; }
    [ProtoMember(11)] public bool IsPreview { get; set; }
    [ProtoMember(12)] public PreviewPixelFormat PixelFormat { get; set; } = PreviewPixelFormat.EncodedImage;
    [ProtoMember(13)] public int Stride { get; set; }
    [ProtoMember(14)] public string ColorSpace { get; set; } = string.Empty;
    [ProtoMember(15)] public string PreviewContainer { get; set; } = string.Empty;
    [ProtoMember(16)] public string PreviewEffectHash { get; set; } = string.Empty;
    [ProtoMember(17)] public bool OutputInactive { get; set; }
    /// <summary>Absolute path of the produced file, when the backend can provide it.</summary>
    [ProtoMember(18)] public string FullPath { get; set; } = string.Empty;
}

[ProtoContract]
public enum PreviewPixelFormat
{
    [ProtoEnum] EncodedImage = 0,
    [ProtoEnum] Rgba16FloatScRgb = 1,
    [ProtoEnum] VfdPicture = 2,
    [ProtoEnum] PngImage = 3,
    [ProtoEnum] PreviewFrame = 4,
}

[ProtoContract]
public sealed class TimelineFrameRequest
{
    [ProtoMember(1)] public Guid SessionId { get; set; }
    [ProtoMember(2)] public uint FrameIndex { get; set; }
    [ProtoMember(3)] public int Width { get; set; }
    [ProtoMember(4)] public int Height { get; set; }
    [ProtoMember(5)] public PreviewPixelFormat PreferredPixelFormat { get; set; } = PreviewPixelFormat.EncodedImage;
    [ProtoMember(6)] public Guid? OutputId { get; set; }
}

[ProtoContract]
public sealed class TimelineThumbnailsRequest
{
    [ProtoMember(1)] public Guid SessionId { get; set; }
    [ProtoMember(2)] public Guid ClipId { get; set; }
    [ProtoMember(3)] public string SourcePath { get; set; } = string.Empty;
    [ProtoMember(4)] public int TotalFrames { get; set; }
    [ProtoMember(5)] public int IntervalFrames { get; set; } = 30;
    [ProtoMember(6)] public int MaxCount { get; set; } = 60;
    [ProtoMember(7)] public int Width { get; set; } = 320;
    [ProtoMember(8)] public List<int> FrameIndices { get; set; } = [];
}

[ProtoContract]
public sealed class TimelineThumbnailsResponse
{
    [ProtoMember(1)] public List<RenderArtifact> Artifacts { get; set; } = [];
    [ProtoMember(2)] public List<RemoteError> Errors { get; set; } = [];
}

[ProtoContract]
public sealed class ClipPreviewRequest
{
    [ProtoMember(1)] public Guid SessionId { get; set; }
    [ProtoMember(2)] public Guid ClipId { get; set; }
    [ProtoMember(3)] public uint FrameIndex { get; set; }
    [ProtoMember(4)] public int CanvasWidth { get; set; }
    [ProtoMember(5)] public int CanvasHeight { get; set; }
    [ProtoMember(6)] public int ProjectWidth { get; set; }
    [ProtoMember(7)] public int ProjectHeight { get; set; }
    [ProtoMember(8)] public PreviewPixelFormat PreferredPixelFormat { get; set; } = PreviewPixelFormat.EncodedImage;
    [ProtoMember(9)] public string? VectorClipJson { get; set; }
    [ProtoMember(10)] public bool BeforeLayout { get; set; }
    [ProtoMember(12)] public bool UsePreviewMetadata { get; set; }
    [ProtoMember(13)] public bool DisableSourceFrameCache { get; set; }
    [ProtoMember(14)] public string PreviewPipeName { get; set; } = "";
    [ProtoMember(15)] public string PreviewPipeToken { get; set; } = "";
    [ProtoMember(16)] public bool DisableGpuBufferPoolLimit { get; set; }
    [ProtoMember(17)] public long GpuBufferPoolMaxBytes { get; set; }

}

[ProtoContract]
public sealed class ClipPreviewBatchRequest
{
    [ProtoMember(1)] public List<ClipPreviewRequest> Requests { get; set; } = [];
    [ProtoMember(2)] public bool UseRenderer { get; set; }
    [ProtoMember(3)] public FrameSequenceRenderOptions? RenderOptions { get; set; }
}

[ProtoContract]
public sealed class ClipPreviewBatchResponse
{
    [ProtoMember(1)] public List<RenderArtifact> Artifacts { get; set; } = [];
    [ProtoMember(2)] public List<RemoteError> Errors { get; set; } = [];
}

[ProtoContract]
public sealed class StartDynamicPreviewRequest
{
    [ProtoMember(1)] public Guid SessionId { get; set; }
    [ProtoMember(2)] public uint StartFrame { get; set; }
    [ProtoMember(3)] public int CanvasWidth { get; set; }
    [ProtoMember(4)] public int CanvasHeight { get; set; }
    [ProtoMember(5)] public int ProjectWidth { get; set; }
    [ProtoMember(6)] public int ProjectHeight { get; set; }
    [ProtoMember(7)] public double FrameRate { get; set; }
    [ProtoMember(8)] public PreviewPixelFormat PreferredPixelFormat { get; set; }
    [ProtoMember(9)] public bool StartAudio { get; set; } = true;
    [ProtoMember(10)] public Guid PlaybackId { get; set; }
    [ProtoMember(12)] public int MaxParallelWorkers { get; set; } = 8;
    [ProtoMember(13)] public bool AllowWorkerOversubscription { get; set; } = true;
    [ProtoMember(14)] public int RenderAheadFrames { get; set; }
    [ProtoMember(15)] public bool EnableThreadAffinity { get; set; } = true;
    [ProtoMember(16)] public int[] WorkerCPUCoreIndexs { get; set; } = [];
    [ProtoMember(17)] public bool EnableMemoryBudget { get; set; }
    [ProtoMember(18)] public long MaxBufferedBytes { get; set; }
    [ProtoMember(19)] public bool UsePreviewMetadata { get; set; }
    [ProtoMember(20)] public bool DisableSourceFrameCache { get; set; }
    [ProtoMember(21)] public string PreviewPipeName { get; set; } = "";
    [ProtoMember(22)] public string PreviewPipeToken { get; set; } = "";
    [ProtoMember(23)] public long PreviewClipPoolMaxBytes { get; set; }
    [ProtoMember(24)] public int PreviewBufferSeconds { get; set; } = 5;
    [ProtoMember(25)] public bool DisableGpuBufferPoolLimit { get; set; }
    [ProtoMember(26)] public long GpuBufferPoolMaxBytes { get; set; }
    [ProtoMember(27)] public bool RealtimeMode { get; set; }

}

[ProtoContract]
public sealed class DynamicPreviewSession
{
    [ProtoMember(1)] public Guid SessionId { get; set; }
    [ProtoMember(2)] public Guid PlaybackId { get; set; }
    [ProtoMember(3)] public string CacheDirectory { get; set; } = string.Empty;
    [ProtoMember(4)] public uint StartFrame { get; set; }
    [ProtoMember(5)] public double FrameRate { get; set; }
    [ProtoMember(6)] public PreviewPixelFormat PixelFormat { get; set; }
    [ProtoMember(7)] public DynamicPreviewClock Clock { get; set; } = new();
}

[ProtoContract]
public sealed class StopDynamicPreviewRequest
{
    [ProtoMember(1)] public Guid SessionId { get; set; }
    [ProtoMember(2)] public Guid PlaybackId { get; set; }
    [ProtoMember(3)] public bool ClearCache { get; set; }
}

[ProtoContract]
public sealed class DynamicPreviewClock
{
    [ProtoMember(1)] public long Timestamp { get; set; }
    [ProtoMember(2)] public long Frequency { get; set; }
    [ProtoMember(3)] public double Frame { get; set; }
    [ProtoMember(4)] public bool IsRunning { get; set; }
    [ProtoMember(5)] public bool IsCompleted { get; set; }
    [ProtoMember(6)] public string? Error { get; set; }
    [ProtoMember(7)] public Guid SessionId { get; set; }
    [ProtoMember(8)] public Guid PlaybackId { get; set; }
    [ProtoMember(9)] public double? BufferingProgress { get; set; }
    [ProtoMember(10)] public double? BufferingFrameRate { get; set; }
    [ProtoMember(11)] public int BufferFrames { get; set; }
}

public sealed class DynamicPreviewCachedClip
{
    public Guid ClipId { get; set; }
    public uint FrameIndex { get; set; }
    public string ProjectRelativePath { get; set; } = string.Empty;
    public int Width { get; set; }
    public int Height { get; set; }
    public bool IsPositionedClipPreview { get; set; }
    public string PreviewContainer { get; set; } = string.Empty;
    public string PreviewEffectHash { get; set; } = string.Empty;
}

[ProtoContract]
public sealed class TimelineSegmentRequest
{
    [ProtoMember(1)] public Guid SessionId { get; set; }
    [ProtoMember(2)] public uint StartFrame { get; set; }
    [ProtoMember(3)] public uint Length { get; set; }
    [ProtoMember(4)] public int Width { get; set; }
    [ProtoMember(5)] public int Height { get; set; }
    [ProtoMember(6)] public int FrameRate { get; set; }
    [ProtoMember(7)] public bool IncludeAudio { get; set; } = true;
    [ProtoMember(8)] public int AudioSampleRate { get; set; } = 96000;
    [ProtoMember(9)] public int AudioChannels { get; set; } = 2;
}

[ProtoContract]
public sealed class AudioSegmentRequest
{
    [ProtoMember(1)] public Guid SessionId { get; set; }
    [ProtoMember(2)] public uint StartFrame { get; set; }
    [ProtoMember(3)] public uint Length { get; set; }
    [ProtoMember(4)] public int FrameRate { get; set; }
    [ProtoMember(5)] public int SampleRate { get; set; } = 96000;
    [ProtoMember(6)] public int Channels { get; set; } = 2;
    [ProtoMember(7)] public bool Temporary { get; set; }
}

[ProtoContract]
public enum PreviewAudioCommand
{
    [ProtoEnum] Start = 0,
    [ProtoEnum] Pause = 1,
    [ProtoEnum] Resume = 2,
    [ProtoEnum] Seek = 3,
    [ProtoEnum] Stop = 4,
    [ProtoEnum] SetVolume = 5,
}

[ProtoContract]
public sealed class PreviewAudioCommandRequest
{
    [ProtoMember(1)] public Guid SessionId { get; set; }
    [ProtoMember(2)] public PreviewAudioCommand Command { get; set; }
    [ProtoMember(3)] public uint StartFrame { get; set; }
    [ProtoMember(4)] public int FrameRate { get; set; }
    [ProtoMember(5)] public float Volume { get; set; }
}

[ProtoContract]
public sealed class PreviewAudioClockRequest
{
    [ProtoMember(1)] public Guid SessionId { get; set; }
    [ProtoMember(2)] public long Generation { get; set; }
}

[ProtoContract]
public sealed class PreviewAudioClock
{
    [ProtoMember(1)] public long Generation { get; set; }
    [ProtoMember(2)] public uint StartFrame { get; set; }
    [ProtoMember(3)] public int SampleRate { get; set; } = 48000;
    [ProtoMember(4)] public int Channels { get; set; } = 2;
    [ProtoMember(5)] public long PlayedSamples { get; set; }
    [ProtoMember(6)] public long BufferedSamples { get; set; }
    [ProtoMember(7)] public bool IsRunning { get; set; }
    [ProtoMember(8)] public bool IsPaused { get; set; }
    [ProtoMember(9)] public bool HasAudio { get; set; }
}

[ProtoContract]
public sealed class RenderOutputRequest
{
    [ProtoMember(1)] public Guid OutputId { get; set; }
    [ProtoMember(2)] public string Name { get; set; } = string.Empty;
    [ProtoMember(3)] public string OutputPath { get; set; } = string.Empty;
    [ProtoMember(4)] public int Width { get; set; }
    [ProtoMember(5)] public int Height { get; set; }
    [ProtoMember(6)] public bool FollowMainOutput { get; set; }
    [ProtoMember(7)] public bool IncludeAudio { get; set; } = true;
    [ProtoMember(8)] public string Encoder { get; set; } = string.Empty;
    [ProtoMember(9)] public string PixelFormat { get; set; } = string.Empty;
    [ProtoMember(10)] public int FrameRate { get; set; }
    [ProtoMember(11)] public long BitRate { get; set; }
}

[ProtoContract]
public sealed class RenderProjectRequest
{
    [ProtoMember(1)] public Guid SessionId { get; set; }
    [ProtoMember(2)] public int Width { get; set; }
    [ProtoMember(3)] public int Height { get; set; }
    [ProtoMember(4)] public int FrameRate { get; set; }
    [ProtoMember(5)] public string Encoder { get; set; } = "libx264";
    [ProtoMember(6)] public string PixelFormat { get; set; } = "AV_PIX_FMT_YUV420P";
    [ProtoMember(7)] public bool IncludeAudio { get; set; } = true;
    [ProtoMember(8)] public string OutputFileName { get; set; } = "render.mp4";
    [ProtoMember(9)] public string ProjectRoot { get; set; } = string.Empty;
    [ProtoMember(10)] public string ProjectName { get; set; } = string.Empty;
    [ProtoMember(11)] public string OutputPath { get; set; } = string.Empty;
    [ProtoMember(12)] public bool Background { get; set; }
    [ProtoMember(13)] public bool ExportFrameSequence { get; set; }
    [ProtoMember(14)] public uint StartFrame { get; set; }
    [ProtoMember(15)] public uint FrameCount { get; set; }
    [ProtoMember(16)] public FrameSequenceRenderOptions? FrameSequenceOptions { get; set; }
    [ProtoMember(17)] public bool PreserveAlpha { get; set; }
    [ProtoMember(18)] public bool PreserveHdrBrightness { get; set; }
    [ProtoMember(19)] public bool ReuseDynamicPreviewCache { get; set; }
    [ProtoMember(20)] public int MaxParallelWorkers { get; set; }
    [ProtoMember(21)] public List<RenderOutputRequest> Outputs { get; set; } = [];
    [ProtoMember(22)] public bool EnablePreview { get; set; }
    [ProtoMember(23)] public string PreviewPath { get; set; } = string.Empty;
}

[ProtoContract]
public sealed class RenderJob
{
    [ProtoMember(1)] public Guid JobId { get; set; }
    [ProtoMember(2)] public Guid SessionId { get; set; }
    [ProtoMember(3)] public RenderJobState State { get; set; }
    [ProtoMember(4)] public double Progress { get; set; }
    [ProtoMember(5)] public long EstimatedRemainingTicks { get; set; }
    [ProtoMember(6)] public RenderArtifact? Artifact { get; set; }
    [ProtoMember(7)] public RemoteError? Error { get; set; }
    [ProtoMember(8)] public DateTime CreatedAtUtc { get; set; }
    [ProtoMember(9)] public DateTime UpdatedAtUtc { get; set; }
    [ProtoMember(10)] public string ProjectRoot { get; set; } = string.Empty;
    [ProtoMember(11)] public string ProjectName { get; set; } = string.Empty;
    [ProtoMember(12)] public string OutputPath { get; set; } = string.Empty;
    [ProtoMember(13)] public bool Background { get; set; }
    [ProtoMember(14)] public double CurrentFps { get; set; }
    [ProtoMember(15)] public string Stage { get; set; } = string.Empty;
    [ProtoMember(16)] public long HashPreparationCompleted { get; set; }
    [ProtoMember(17)] public long HashPreparationTotal { get; set; }
    [ProtoMember(18)] public List<RenderArtifact> FrameArtifacts { get; set; } = [];
    [ProtoMember(19)] public long CompletedFrames { get; set; }
    [ProtoMember(20)] public long TotalFrames { get; set; }
    [ProtoMember(21)] public bool SuppressNotifications { get; set; }
    [ProtoMember(22), System.Text.Json.Serialization.JsonIgnore] public byte[]? PreviewPng { get; set; }
    [ProtoMember(23), System.Text.Json.Serialization.JsonIgnore] public long PreviewVersion { get; set; }
}

[ProtoContract]
public sealed class ListRenderJobsRequest
{
    [ProtoMember(1)] public string ProjectRoot { get; set; } = string.Empty;
    [ProtoMember(2)] public bool IncludeCompleted { get; set; } = true;
}

[ProtoContract]
public sealed class JobRequest
{
    [ProtoMember(1)] public Guid JobId { get; set; }
}

[ProtoContract]
public sealed class ArtifactRequest
{
    [ProtoMember(1)] public Guid SessionId { get; set; }
    [ProtoMember(2)] public Guid ArtifactId { get; set; }
}

[ProtoContract]
public sealed class AssetMetadataRequest
{
    [ProtoMember(1)] public Guid SessionId { get; set; }
    [ProtoMember(2)] public string AssetId { get; set; } = string.Empty;
    [ProtoMember(3)] public string ProjectRelativePath { get; set; } = string.Empty;
}

[ProtoContract]
public sealed class AssetMetadata
{
    [ProtoMember(1)] public string AssetId { get; set; } = string.Empty;
    [ProtoMember(2)] public string MediaType { get; set; } = string.Empty;
    [ProtoMember(3)] public long Size { get; set; }
    [ProtoMember(4)] public int Width { get; set; }
    [ProtoMember(5)] public int Height { get; set; }
    [ProtoMember(6)] public double FrameRate { get; set; }
    [ProtoMember(7)] public long FrameCount { get; set; }
    [ProtoMember(8)] public string ContentHash { get; set; } = string.Empty;
}

[ProtoContract]
public sealed class EffectCatalogRequest
{
    [ProtoMember(1)] public Guid SessionId { get; set; }
}

[ProtoContract]
public sealed class EffectCatalog
{
    [ProtoMember(1)] public List<EffectDescriptor> Effects { get; set; } = [];
    [ProtoMember(2)] public List<PluginDescriptor> Plugins { get; set; } = [];
}

[ProtoContract]
public sealed class EffectDescriptor
{
    [ProtoMember(1)] public string TypeName { get; set; } = string.Empty;
    [ProtoMember(2)] public string Name { get; set; } = string.Empty;
    [ProtoMember(3)] public string PluginId { get; set; } = string.Empty;
    [ProtoMember(4)] public string EffectType { get; set; } = string.Empty;
    [ProtoMember(5)] public string Description { get; set; } = string.Empty;
}

[ProtoContract]
public sealed class PluginDescriptor
{
    [ProtoMember(1)] public string PluginId { get; set; } = string.Empty;
    [ProtoMember(2)] public string Name { get; set; } = string.Empty;
    [ProtoMember(3)] public string Version { get; set; } = string.Empty;
}

[ProtoContract]
public sealed class ContentCatalogRequest
{
}

[ProtoContract]
public sealed class ContentCatalog
{
    [ProtoMember(1)] public List<EffectCapability> Effects { get; set; } = [];
    [ProtoMember(2)] public List<VectorCapability> VectorComponents { get; set; } = [];
    [ProtoMember(3)] public List<TextStyleCapability> TextStyles { get; set; } = [];
    [ProtoMember(4)] public List<MaskCapability> Masks { get; set; } = [];
    [ProtoMember(5)] public List<PluginDescriptor> Plugins { get; set; } = [];
}

[ProtoContract]
public sealed class FieldCapability
{
    [ProtoMember(1)] public string Id { get; set; } = string.Empty;
    [ProtoMember(2)] public string TypeName { get; set; } = string.Empty;
    [ProtoMember(3)] public int FieldType { get; set; }
    [ProtoMember(4)] public string DefaultValue { get; set; } = string.Empty;
    [ProtoMember(5)] public string MinValue { get; set; } = string.Empty;
    [ProtoMember(6)] public string MaxValue { get; set; } = string.Empty;
    [ProtoMember(7)] public string DisplayName { get; set; } = string.Empty;
    [ProtoMember(8)] public string LocalizedNameKey { get; set; } = string.Empty;
    [ProtoMember(9)] public string Remarks { get; set; } = string.Empty;
    [ProtoMember(10)] public bool IsDynamic { get; set; }
    [ProtoMember(11)] public List<string> PresetOptions { get; set; } = [];
}

[ProtoContract]
public sealed class EffectCapability
{
    [ProtoMember(1)] public string TypeName { get; set; } = string.Empty;
    [ProtoMember(2)] public string Name { get; set; } = string.Empty;
    [ProtoMember(3)] public string PluginId { get; set; } = string.Empty;
    [ProtoMember(4)] public string EffectType { get; set; } = string.Empty;
    [ProtoMember(5)] public string Target { get; set; } = string.Empty;
    [ProtoMember(6)] public string Description { get; set; } = string.Empty;
    [ProtoMember(7)] public string Icon { get; set; } = string.Empty;
    [ProtoMember(8)] public string DisplayNameKey { get; set; } = string.Empty;
    [ProtoMember(9)] public string DescriptionKey { get; set; } = string.Empty;
    [ProtoMember(10)] public List<string> SupportedStages { get; set; } = [];
    [ProtoMember(11)] public List<FieldCapability> Fields { get; set; } = [];
}

[ProtoContract]
public sealed class VectorCapability
{
    [ProtoMember(1)] public string TypeName { get; set; } = string.Empty;
    [ProtoMember(2)] public string PluginId { get; set; } = string.Empty;
    [ProtoMember(3)] public string DisplayName { get; set; } = string.Empty;
    [ProtoMember(4)] public string Icon { get; set; } = string.Empty;
    [ProtoMember(5)] public string Description { get; set; } = string.Empty;
    [ProtoMember(6)] public string DisplayNameKey { get; set; } = string.Empty;
    [ProtoMember(7)] public string DescriptionKey { get; set; } = string.Empty;
}

[ProtoContract]
public sealed class TextStyleCapability
{
    [ProtoMember(1)] public string TypeName { get; set; } = string.Empty;
    [ProtoMember(2)] public string PluginId { get; set; } = string.Empty;
    [ProtoMember(3)] public string DisplayName { get; set; } = string.Empty;
    [ProtoMember(4)] public string Icon { get; set; } = "\ue262";
    [ProtoMember(5)] public string Description { get; set; } = string.Empty;
    [ProtoMember(6)] public string DisplayNameKey { get; set; } = string.Empty;
    [ProtoMember(7)] public string DescriptionKey { get; set; } = string.Empty;
    [ProtoMember(8)] public string SampleText { get; set; } = string.Empty;
    [ProtoMember(9)] public List<FieldCapability> Fields { get; set; } = [];
}

[ProtoContract]
public sealed class MaskCapability
{
    [ProtoMember(1)] public string TypeName { get; set; } = string.Empty;
    [ProtoMember(2)] public string PluginId { get; set; } = string.Empty;
    [ProtoMember(3)] public string DisplayName { get; set; } = string.Empty;
    [ProtoMember(4)] public string Icon { get; set; } = string.Empty;
    [ProtoMember(5)] public string Description { get; set; } = string.Empty;
    [ProtoMember(6)] public string DisplayNameKey { get; set; } = string.Empty;
    [ProtoMember(7)] public string DescriptionKey { get; set; } = string.Empty;
    [ProtoMember(8)] public bool IsDeterministic { get; set; }
    [ProtoMember(9)] public List<FieldCapability> Fields { get; set; } = [];
}

[ProtoContract]
public sealed class OpenHeadlessProjectRequest
{
    [ProtoMember(1)] public string ProjectRoot { get; set; } = string.Empty;
    [ProtoMember(2)] public Guid SessionId { get; set; }
    [ProtoMember(3)] public List<ProjectExternalSourceApproval> AllowedExternalSources { get; set; } = [];
}

[ProtoContract]
public sealed class HeadlessSessionRequest
{
    [ProtoMember(1)] public Guid SessionId { get; set; }
}

[ProtoContract]
public sealed class HeadlessMutationPrecondition
{
    [ProtoMember(1)] public Guid SessionId { get; set; }
    [ProtoMember(2)] public long BaseRevision { get; set; }
    [ProtoMember(3)] public string BaseSnapshotHash { get; set; } = string.Empty;
}

[ProtoContract]
public sealed class HeadlessProjectSnapshot
{
    [ProtoMember(1)] public Guid SessionId { get; set; }
    [ProtoMember(2)] public string ProjectRoot { get; set; } = string.Empty;
    [ProtoMember(3)] public long Revision { get; set; }
    [ProtoMember(4)] public string SnapshotHash { get; set; } = string.Empty;
    [ProtoMember(5)] public string ProjectJson { get; set; } = string.Empty;
    [ProtoMember(6)] public string TimelineJson { get; set; } = string.Empty;
    [ProtoMember(7)] public string AssetsJson { get; set; } = string.Empty;
    [ProtoMember(8)] public RenderSession RenderSession { get; set; } = new();
}

[ProtoContract]
public sealed class ApplyHeadlessProjectSnapshotRequest
{
    [ProtoMember(1)] public HeadlessMutationPrecondition Precondition { get; set; } = new();
    [ProtoMember(2)] public string ProjectJson { get; set; } = string.Empty;
    [ProtoMember(3)] public string TimelineJson { get; set; } = string.Empty;
    [ProtoMember(4)] public string AssetsJson { get; set; } = string.Empty;
}

[ProtoContract]
public sealed class HeadlessClipRequest
{
    [ProtoMember(1)] public Guid SessionId { get; set; }
    [ProtoMember(2)] public string ClipId { get; set; } = string.Empty;
}

[ProtoContract]
public sealed class HeadlessClipMutationRequest
{
    [ProtoMember(1)] public HeadlessMutationPrecondition Precondition { get; set; } = new();
    [ProtoMember(2)] public string ClipId { get; set; } = string.Empty;
    [ProtoMember(3)] public string Json { get; set; } = string.Empty;
}

[ProtoContract]
public sealed class HeadlessProjectEditRequest
{
    [ProtoMember(1)] public HeadlessMutationPrecondition Precondition { get; set; } = new();
    [ProtoMember(2)] public string Json { get; set; } = string.Empty;
}

[ProtoContract]
public sealed class MoveHeadlessClipRequest
{
    [ProtoMember(1)] public HeadlessMutationPrecondition Precondition { get; set; } = new();
    [ProtoMember(2)] public string ClipId { get; set; } = string.Empty;
    [ProtoMember(3)] public uint LayerIndex { get; set; }
    [ProtoMember(4)] public uint StartFrame { get; set; }
    [ProtoMember(5)] public uint SubLayerIndex { get; set; }
    [ProtoMember(6)] public bool HasSubLayerIndex { get; set; }
}

[ProtoContract]
public sealed class RemoveHeadlessEffectRequest
{
    [ProtoMember(1)] public HeadlessMutationPrecondition Precondition { get; set; } = new();
    [ProtoMember(2)] public string ClipId { get; set; } = string.Empty;
    [ProtoMember(3)] public string EffectKey { get; set; } = string.Empty;
}

[ProtoContract]
public sealed class RemoveHeadlessEffectProviderRequest
{
    [ProtoMember(1)] public HeadlessMutationPrecondition Precondition { get; set; } = new();
    [ProtoMember(2)] public string ClipId { get; set; } = string.Empty;
    [ProtoMember(3)] public Guid ProviderId { get; set; }
}

[ProtoContract]
public sealed class HeadlessSaveProjectRequest
{
    [ProtoMember(1)] public HeadlessMutationPrecondition Precondition { get; set; } = new();
    [ProtoMember(2)] public string ChangeReason { get; set; } = string.Empty;
}

[ProtoContract]
public sealed class HeadlessJsonResponse
{
    [ProtoMember(1)] public HeadlessProjectSnapshot Snapshot { get; set; } = new();
    [ProtoMember(2)] public string Json { get; set; } = string.Empty;
    [ProtoMember(3)] public bool Changed { get; set; }
}


public class RemoteRenderException : Exception
{
    public RemoteRenderException(RemoteError error) : base(error.Message)
    {
        ErrorCode = error.Code;
        Details = error.Details;
        Data["RenderErrorCode"] = error.Code;
        Data[nameof(RemoteError.Code)] = error.Code;
        Data["RenderErrorDetails"] = error.Details;
        Data[nameof(RemoteError.Details)] = error.Details;
        Data[nameof(RemoteError.Retryable)] = error.Retryable;
    }

    public RenderErrorCode ErrorCode { get; }
    public string Details { get; }
}

[ProtoContract]
public sealed class EffectGroupSerializeRequest
{
    [ProtoMember(1)] public string TemplateJson { get; set; } = string.Empty;
}

[ProtoContract]
public sealed class EffectGroupSerializeResponse
{
    [ProtoMember(1)] public string MermaidText { get; set; } = string.Empty;
}

[ProtoContract]
public sealed class ExternalSourcePathRequest
{
    [ProtoMember(1)] public string ProjectRoot { get; set; } = string.Empty;
    [ProtoMember(2)] public Guid ImportId { get; set; }
    [ProtoMember(3)] public Guid ClientId { get; set; }
    [ProtoMember(4)] public string SourceId { get; set; } = string.Empty;
    [ProtoMember(5)] public string SourceKind { get; set; } = string.Empty;
}

[ProtoContract]
public sealed class ExternalSourcePathResponse
{
    [ProtoMember(1)] public string Path { get; set; } = string.Empty;
    [ProtoMember(2)] public string Name { get; set; } = string.Empty;
    [ProtoMember(3)] public long Duration { get; set; }
    [ProtoMember(4)] public double Fps { get; set; }
    [ProtoMember(5)] public int Width { get; set; }
    [ProtoMember(6)] public int Height { get; set; }
    [ProtoMember(7)] public int BitsPerPixel { get; set; }
}

[ProtoContract]
public sealed class ImportVectorFileRequest
{
    [ProtoMember(1)] public string FilePath { get; set; } = string.Empty;
    [ProtoMember(2)] public string Name { get; set; } = string.Empty;
}

[ProtoContract]
public sealed class ImportVectorFileResponse
{
    [ProtoMember(1)] public string ComponentsJson { get; set; } = "[]";
    [ProtoMember(2)] public string Name { get; set; } = string.Empty;
}
