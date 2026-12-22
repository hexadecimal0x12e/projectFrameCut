using System.Text.Json;
using System.Text.Json.Serialization;

namespace projectFrameCut.Render.Diagnostics;

/// <summary>Options that control what a <see cref="RenderDiagnosticSession"/> captures.</summary>
public sealed class RenderDiagnosticsOptions
{
    public string? ProjectName { get; set; }
    public string? OutputPath { get; set; }
    /// <summary>Captures the per-frame stage tree produced by <see cref="RenderFrameDiagnostics"/>.</summary>
    public bool CaptureFrameStages { get; set; } = true;
    /// <summary>Captures the flattened picture ProcessStack of each written frame.</summary>
    public bool CaptureProcessStacks { get; set; } = true;
    /// <summary>Temporarily enables PictureLifecycleTracker and exports its snapshot on completion.</summary>
    public bool CapturePictureLifecycle { get; set; }
    /// <summary>Captures log messages emitted during the session into render.log.</summary>
    public bool CaptureLogs { get; set; }
    /// <summary>Minimum interval between runtime samples. Nonpositive values use 500 ms.</summary>
    public int SampleIntervalMs { get; set; } = 500;
    public string? ApplicationVersion { get; set; }
    public string? ApplicationInfo { get; set; }
    public string? DeviceInfo { get; set; }
    public Dictionary<string, string>? Tags { get; set; }
}

public enum RenderDiagnosticStatus
{
    Running,
    Completed,
    Cancelled,
    Failed
}

/// <summary>Final state reported by the host when a session is completed.</summary>
public sealed record RenderDiagnosticOutcome(RenderDiagnosticStatus Status, string? Error = null)
{
    public static RenderDiagnosticOutcome Completed { get; } = new(RenderDiagnosticStatus.Completed);
    public static RenderDiagnosticOutcome Cancelled(string? error = null) => new(RenderDiagnosticStatus.Cancelled, error);
    public static RenderDiagnosticOutcome Failed(Exception? ex) => new(RenderDiagnosticStatus.Failed, ex is null ? null : $"{ex.GetType().Name}: {ex.Message}");
    public static RenderDiagnosticOutcome Failed(string? error) => new(RenderDiagnosticStatus.Failed, error);
}

public sealed class RenderDiagnosticManifest
{
    public const int CurrentSchemaVersion = 1;

    public int SchemaVersion { get; set; } = CurrentSchemaVersion;
    public string SessionId { get; set; } = string.Empty;
    public DateTime StartedAtUtc { get; set; }
    public DateTime? CompletedAtUtc { get; set; }
    public RenderDiagnosticStatus Status { get; set; } = RenderDiagnosticStatus.Running;
    public string? Error { get; set; }
    public string? ProjectName { get; set; }
    public string? OutputPath { get; set; }
    public int ChunkIndex { get; set; }
    public int ChunkCount { get; set; } = 1;
    public RenderDiagnosticEnvironment Environment { get; set; } = new();
    public RenderDiagnosticRenderOptions RenderOptions { get; set; } = new();
    public List<RenderDiagnosticMilestone> Milestones { get; set; } = [];
    public RenderDiagnosticSummary Summary { get; set; } = new();
    public List<RenderDiagnosticSample> Samples { get; set; } = [];
    public List<RenderDiagnosticArtifact> Artifacts { get; set; } = [];
    public int FrameCount { get; set; }
    public int SucceededFrameCount { get; set; }
}

public sealed class RenderDiagnosticEnvironment
{
    public string? OsDescription { get; set; }
    public string? OsArchitecture { get; set; }
    public string? ProcessArchitecture { get; set; }
    public string? RuntimeVersion { get; set; }
    public string? FrameworkDescription { get; set; }
    public int ProcessorCount { get; set; }
    public bool Is64BitProcess { get; set; }
    public bool Is64BitOperatingSystem { get; set; }
    public long TotalAvailableMemoryBytes { get; set; }
    public string? ApplicationVersion { get; set; }
    public string? ApplicationIdentity { get; set; }
    public string? ApplicationInfo { get; set; }
    public string? DeviceInfo { get; set; }
    public Dictionary<string, string>? Tags { get; set; }
    public int InitialGen0Collections { get; set; }
    public int InitialGen1Collections { get; set; }
    public int InitialGen2Collections { get; set; }
}

public sealed class RenderDiagnosticRenderOptions
{
    public double FrameRate { get; set; }
    public uint StartFrame { get; set; }
    public uint Duration { get; set; }
    public uint TotalProjectFrames { get; set; }
    public int TargetWidth { get; set; }
    public int TargetHeight { get; set; }
    public int ProjectRelativeWidth { get; set; }
    public int ProjectRelativeHeight { get; set; }
    public int ClipCount { get; set; }
    public bool UseHDR { get; set; }
    public bool Use16Bit { get; set; }
    public int SdrClipsBrightnessInHdrMode { get; set; }
    public int MaximumHdrBrightness { get; set; }
    public int MaxThreads { get; set; }
    public bool AllowWorkerOversubscription { get; set; }
    public int RenderAheadFrames { get; set; }
    public bool EnableMemoryBudget { get; set; }
    public long MaxBufferedBytes { get; set; }
    public bool EnableGpuBufferPoolLimit { get; set; }
    public long GpuBufferPoolMaxBytes { get; set; }
    public bool EnableThreadAffinity { get; set; }
    public int[]? WorkerCpuCoreIndexes { get; set; }
    public int GCOption { get; set; }
    public bool EnableDeferredComposition { get; set; }
    public bool RealtimeMode { get; set; }
    public double TargetFps { get; set; }
    public bool ReuseDynamicPreviewCache { get; set; }
    public bool EnableImmutableContentCache { get; set; }
    public bool DiagnosticRender { get; set; }
    public bool SerialRendering { get; set; }
    public int WorkerLimit { get; set; }
    public string? VideoWriter { get; set; }
    public string? VideoCodec { get; set; }
    public string? PixelFormat { get; set; }
}

public sealed record RenderDiagnosticMilestone(string Name, double ElapsedMs);

public sealed record RenderDiagnosticArtifact(string FileName, string Kind, long SizeBytes);

public sealed class RenderDiagnosticSummary
{
    public double TotalMs { get; set; }
    public uint TotalFrames { get; set; }
    public int CompletedFrames { get; set; }
    public double AverageFps { get; set; }
    public double AverageFrameMs { get; set; }
    public double MinFrameMs { get; set; }
    public double MaxFrameMs { get; set; }
    public double MedianFrameMs { get; set; }
    public double P90FrameMs { get; set; }
    public double P99FrameMs { get; set; }
    public double OnePercentLowFrameMs { get; set; }
    public double OnePercentLowFps { get; set; }
    public double AveragePrepareMs { get; set; }
    public List<RenderDiagnosticStageCategory> StageCategories { get; set; } = [];
    public List<RenderDiagnosticStepAggregate> TopSteps { get; set; } = [];
    public long PeakWorkingSetBytes { get; set; }
    public long PeakGcHeapBytes { get; set; }
    public long PeakBufferedBytes { get; set; }
    public int PeakCachedClips { get; set; }
    public int PeakActiveWorkers { get; set; }
    public int PeakAliveWorkers { get; set; }
    public int Gen0CollectionsDelta { get; set; }
    public int Gen1CollectionsDelta { get; set; }
    public int Gen2CollectionsDelta { get; set; }
    public string? PipelineInfo { get; set; }
    public string? StatusInfo { get; set; }
}

public sealed class RenderDiagnosticStageCategory
{
    public string Category { get; set; } = string.Empty;
    public int Count { get; set; }
    public double TotalSelfMs { get; set; }
    public double TotalInclusiveMs { get; set; }
    public double AvgSelfMs { get; set; }
    public double AvgInclusiveMs { get; set; }
    public double Share { get; set; }
}

public sealed class RenderDiagnosticStepAggregate
{
    public string StepKey { get; set; } = string.Empty;
    public int Count { get; set; }
    public double TotalMs { get; set; }
    public double AvgMs { get; set; }
}

public sealed class RenderDiagnosticSample
{
    public double ElapsedMs { get; set; }
    public long FrameIndex { get; set; }
    public int CompletedFrames { get; set; }
    public uint TotalFrames { get; set; }
    public double Progress { get; set; }
    public double Fps { get; set; }
    public double EtaMs { get; set; }
    public long WorkingSetBytes { get; set; }
    public long GcHeapBytes { get; set; }
    public int Gen0 { get; set; }
    public int Gen1 { get; set; }
    public int Gen2 { get; set; }
    public long BufferedBytes { get; set; }
    public int CachedClips { get; set; }
    public int ActiveWorkers { get; set; }
    public int AliveWorkers { get; set; }
}

public sealed class RenderDiagnosticFrame
{
    public uint FrameIndex { get; set; }
    public double? PrepareMs { get; set; }
    public double? RenderMs { get; set; }
    public double? CompositionMs { get; set; }
    public double? WriteMs { get; set; }
    public double? DirtyMs { get; set; }
    public double? TotalMs { get; set; }
    public bool Succeeded { get; set; }
    public List<RenderDiagnosticClipTiming> Clips { get; set; } = [];
    public List<RenderDiagnosticStage> Stages { get; set; } = [];
    public List<RenderDiagnosticStep> Steps { get; set; } = [];
}

public sealed record RenderDiagnosticClipTiming(Guid ClipId, string? Name, double ElapsedMs);

public sealed class RenderDiagnosticStage
{
    public string Path { get; set; } = string.Empty;
    public string? ParentPath { get; set; }
    public int Depth { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Category { get; set; } = string.Empty;
    public double ElapsedMs { get; set; }
    public double SelfMs { get; set; }
    public int ChildCount { get; set; }
    public bool IsWorkerSum { get; set; }
}

public sealed class RenderDiagnosticStep
{
    public string Path { get; set; } = string.Empty;
    public string StepKey { get; set; } = string.Empty;
    public string? OperatorFullName { get; set; }
    public double? ElapsedMs { get; set; }
    public string? PropertiesJson { get; set; }
}

/// <summary>Lightweight session summary used by session lists.</summary>
public sealed class RenderDiagnosticSessionInfo
{
    public string SessionId { get; set; } = string.Empty;
    public string Directory { get; set; } = string.Empty;
    public DateTime StartedAtUtc { get; set; }
    public RenderDiagnosticStatus Status { get; set; }
    public string? Error { get; set; }
    public double TotalMs { get; set; }
    public string? ProjectName { get; set; }
    public int FrameCount { get; set; }
    public uint TotalFrames { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public double AverageFps { get; set; }
    public double AverageFrameMs { get; set; }
    public int ChunkIndex { get; set; }
    public int ChunkCount { get; set; } = 1;
    public long SizeBytes { get; set; }
}

/// <summary>Runtime scheduling/resource values captured from a renderer.</summary>
internal readonly record struct RenderDiagnosticRuntimeSample(
    int Finished,
    uint Duration,
    uint StartFrame,
    double Progress,
    double CurrentFps,
    TimeSpan EstimatedRemaining,
    long BufferedBytes,
    int CachedClips,
    int ActiveWorkers,
    int AliveWorkers,
    int WorkerLimit,
    bool SerialRendering,
    bool DeferredComposition,
    long WorkingSetBytes,
    long GcHeapBytes,
    int Gen0,
    int Gen1,
    int Gen2);

internal static class RenderDiagnosticJson
{
    public static JsonSerializerOptions Manifest { get; } = Create(indented: true);
    public static JsonSerializerOptions Compact { get; } = Create(indented: false);

    private static JsonSerializerOptions Create(bool indented)
    {
        var options = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            WriteIndented = indented,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
            PropertyNameCaseInsensitive = true,
        };
        options.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
        return options;
    }
}
