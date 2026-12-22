using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using projectFrameCut.Render.Rendering;

namespace projectFrameCut.Render.Diagnostics;

/// <summary>Unified entry point for render diagnostics.</summary>
public static class RenderDiagnostics
{
    /// <summary>
    /// Creates a diagnostic session and attaches it to <paramref name="renderer"/>. Call this before
    /// <see cref="Renderer.PrepareRender"/> so preparation logs and samples are captured.
    /// </summary>
    public static RenderDiagnosticSession Start(Renderer renderer, RenderDiagnosticsOptions options)
    {
        ArgumentNullException.ThrowIfNull(renderer);
        ArgumentNullException.ThrowIfNull(options);
        var session = new RenderDiagnosticSession(renderer, options);
        session.Attach();
        return session;
    }

    public static string GetDefaultRoot(string userDataPath) => RenderDiagnosticStore.GetDefaultRoot(userDataPath);
}

/// <summary>Collects per-frame timings, stage trees, ProcessStacks, runtime samples, lifecycle data and logs for one render.</summary>
public sealed class RenderDiagnosticSession
{
    private const long MaxLogBytes = 8L * 1024 * 1024;
    private const int MaxSamples = 20000;

    private readonly Renderer renderer;
    private readonly RenderDiagnosticsOptions options;
    private readonly Stopwatch clock = Stopwatch.StartNew();
    private readonly DateTime startedAtUtc = DateTime.UtcNow;
    private readonly ConcurrentDictionary<uint, FrameAccumulator> frames = new();
    private readonly List<RenderDiagnosticMilestone> milestones = [];
    private readonly List<RenderDiagnosticSample> samples = [];
    private readonly Lock sampleGate = new();
    private readonly Lock logGate = new();
    private readonly StringBuilder log = new();
    private readonly int initialGen0 = GC.CollectionCount(0), initialGen1 = GC.CollectionCount(1), initialGen2 = GC.CollectionCount(2);
    private long logBytes;
    private bool logTruncated;
    private long lastSampleTicks = long.MinValue;
    private long firstFrameTicks = -1, lastWrittenTicks = -1;
    private bool lifecycleCaptured, previousLifecycleEnabled, previousLifecycleTrackCollection;
    private int attached, detached, lifecycleRestored, completed;
    private Action<double, TimeSpan>? progressHandler;
    private Action<string, string>? logHandler;

    internal RenderDiagnosticSession(Renderer renderer, RenderDiagnosticsOptions options)
    {
        this.renderer = renderer;
        this.options = options;
        SessionId = $"{DateTime.Now:yyyyMMdd-HHmmss}_{Guid.NewGuid().ToString("N")[..8]}";
    }

    public string SessionId { get; }
    /// <summary>Directory written by <see cref="CompleteAsync"/>; null until the session is saved.</summary>
    public string? SessionDirectory { get; private set; }
    public RenderDiagnosticsOptions Options => options;
    public bool CaptureFrameStages => options.CaptureFrameStages;
    public bool CaptureProcessStacks => options.CaptureProcessStacks;
    public TimeSpan Elapsed => clock.Elapsed;

    internal void Attach()
    {
        if (Interlocked.Exchange(ref attached, 1) != 0) return;
        renderer.Diagnostics = this;

        if (options.CapturePictureLifecycle)
        {
            try
            {
                previousLifecycleEnabled = PictureLifecycleTracker.Enabled;
                previousLifecycleTrackCollection = PictureLifecycleTracker.TrackCollection;
                PictureLifecycleTracker.Enabled = true;
                PictureLifecycleTracker.TrackCollection = true;
                PictureLifecycleTracker.Clear();
                lifecycleCaptured = true;
            }
            catch (Exception ex)
            {
                Log(ex, "Enable picture lifecycle diagnostics", this);
            }
        }

        if (options.CaptureLogs)
        {
            logHandler = OnLog;
            MyLoggerExtensions.OnLog += logHandler;
        }

        progressHandler = (_, _) => TrySample(force: false);
        renderer.OnProgressChanged += progressHandler;
        TrySample(force: true);
    }

    public void AddMilestone(string name, TimeSpan elapsed)
    {
        lock (milestones) milestones.Add(new(name, Math.Round(elapsed.TotalMilliseconds, 3)));
    }

    /// <summary>Adds a milestone using the time elapsed since the session started.</summary>
    public void AddMilestone(string name) => AddMilestone(name, clock.Elapsed);

    #region recording

    internal RenderFrameDiagnostics CreateFrameDiagnostic(uint frame, bool logTimings)
        => new(frame, RecordFrameStages, logTimings);

    internal void RecordFrameStages(RenderFrameDiagnosticSnapshot snapshot)
    {
        var accumulator = GetFrame(snapshot.FrameIndex);
        var stages = new List<RenderDiagnosticStage>(snapshot.Stages.Count);
        foreach (var stage in snapshot.Stages)
        {
            stages.Add(new RenderDiagnosticStage
            {
                Path = stage.Path,
                ParentPath = stage.ParentPath,
                Depth = stage.Depth,
                Name = stage.Name,
                Category = stage.Category,
                ElapsedMs = Ms(stage.Elapsed),
                SelfMs = Ms(stage.SelfElapsed),
                ChildCount = stage.ChildCount,
                IsWorkerSum = stage.IsWorkerSum,
            });
        }
        lock (accumulator)
        {
            accumulator.Stages = stages;
            accumulator.StageTotalMs = Ms(snapshot.Elapsed);
            accumulator.StageSucceeded = snapshot.Succeeded;
        }
    }

    internal void RecordFramePrepared(uint frame, IReadOnlyList<RenderDiagnosticClipTiming> clips, TimeSpan time)
    {
        Interlocked.CompareExchange(ref firstFrameTicks, clock.Elapsed.Ticks, -1);
        var accumulator = GetFrame(frame);
        lock (accumulator)
        {
            accumulator.PrepareMs = Ms(time);
            accumulator.Clips = clips.Count == 0 ? [] : [.. clips];
        }
    }

    internal void RecordFrameWritten(RenderComposerFrameProgress progress)
    {
        Interlocked.CompareExchange(ref firstFrameTicks, clock.Elapsed.Ticks, -1);
        Interlocked.Exchange(ref lastWrittenTicks, clock.Elapsed.Ticks);
        List<RenderDiagnosticStep>? steps = null;
        if (options.CaptureProcessStacks && progress.ProcessStack is { Count: > 0 } stack)
        {
            steps = [];
            try { FlattenSteps(stack, null, steps); }
            catch (Exception ex) { Log(ex, "Flatten ProcessStack for diagnostics", this); }
        }

        var accumulator = GetFrame(progress.FrameIndex);
        lock (accumulator)
        {
            accumulator.RenderMs = Ms(progress.Elapsed);
            accumulator.CompositionMs = Ms(progress.CompositionElapsed);
            accumulator.WriteMs = Ms(progress.WriteElapsed);
            accumulator.DirtyMs = Ms(progress.DirtyTime);
            accumulator.Written = true;
            if (steps is not null) accumulator.Steps = steps;
        }
    }

    private FrameAccumulator GetFrame(uint frame) => frames.GetOrAdd(frame, static f => new FrameAccumulator(f));

    private static void FlattenSteps(IEnumerable<PictureProcessStack?>? steps, string? prefix, List<RenderDiagnosticStep> result)
    {
        if (steps is null) return;
        int index = 0;
        foreach (var step in steps)
        {
            var path = prefix is null ? index.ToString(CultureInfo.InvariantCulture) : prefix + "/" + index.ToString(CultureInfo.InvariantCulture);
            index++;
            if (step is null) continue;
            result.Add(new RenderDiagnosticStep
            {
                Path = path,
                StepKey = GetStepKey(step),
                OperatorFullName = step.Operator?.FullName,
                ElapsedMs = step.Elapsed is TimeSpan elapsed ? Ms(elapsed) : null,
                PropertiesJson = SerializeProperties(step),
            });
            if (step is OverlayedPictureProcessStack overlay)
            {
                FlattenSteps(overlay.TopSteps, path + "/Top", result);
                FlattenSteps(overlay.BaseSteps, path + "/Base", result);
            }
        }
    }

    /// <summary>Gets the display key of a ProcessStack step: operation name, then operator name, then "(unknown)".</summary>
    public static string GetStepKey(PictureProcessStack step)
    {
        var name = step.OperationDisplayName;
        if (string.IsNullOrWhiteSpace(name)) name = step.Operator?.Name;
        return string.IsNullOrWhiteSpace(name) ? "(unknown)" : name;
    }

    private static string? SerializeProperties(PictureProcessStack step)
    {
        if (step.Properties is null) return null;
        try { return JsonSerializer.Serialize(step.Properties); }
        catch { return null; }
    }

    private void OnLog(string message, string level)
    {
        lock (logGate)
        {
            if (logTruncated) return;
            var line = $"[{DateTime.Now:HH:mm:ss.fff}] [{level}] {message}{Environment.NewLine}";
            long size = Encoding.UTF8.GetByteCount(line);
            if (logBytes + size > MaxLogBytes)
            {
                logTruncated = true;
                log.Append($"[{DateTime.Now:HH:mm:ss.fff}] [diag] Log truncated: render.log exceeded {MaxLogBytes / 1024 / 1024} MiB.{Environment.NewLine}");
                return;
            }
            logBytes += size;
            log.Append(line);
        }
    }

    private void TrySample(bool force)
    {
        try
        {
            long now = clock.Elapsed.Ticks;
            long interval = TimeSpan.FromMilliseconds(options.SampleIntervalMs > 0 ? options.SampleIntervalMs : 500).Ticks;
            long last = Interlocked.Read(ref lastSampleTicks);
            if (!force && last != long.MinValue && now - last < interval) return;
            if (!force && Interlocked.CompareExchange(ref lastSampleTicks, now, last) != last) return;
            if (force) Interlocked.Exchange(ref lastSampleTicks, now);

            var runtime = renderer.CaptureDiagnosticSample();
            var sample = new RenderDiagnosticSample
            {
                ElapsedMs = Math.Round(TimeSpan.FromTicks(now).TotalMilliseconds, 3),
                FrameIndex = runtime.StartFrame + (long)Math.Max(0, runtime.Finished),
                CompletedFrames = runtime.Finished,
                TotalFrames = runtime.Duration,
                Progress = Finite(runtime.Progress),
                Fps = Finite(runtime.CurrentFps),
                EtaMs = runtime.EstimatedRemaining == TimeSpan.MaxValue ? -1 : Finite(runtime.EstimatedRemaining.TotalMilliseconds),
                WorkingSetBytes = runtime.WorkingSetBytes,
                GcHeapBytes = runtime.GcHeapBytes,
                Gen0 = runtime.Gen0,
                Gen1 = runtime.Gen1,
                Gen2 = runtime.Gen2,
                BufferedBytes = runtime.BufferedBytes,
                CachedClips = runtime.CachedClips,
                ActiveWorkers = runtime.ActiveWorkers,
                AliveWorkers = runtime.AliveWorkers,
            };
            lock (sampleGate)
            {
                lastRuntime = runtime;
                if (samples.Count >= MaxSamples)
                {
                    // Keep the timeline bounded by dropping every other sample.
                    for (int i = samples.Count - 1; i > 0; i -= 2) samples.RemoveAt(i);
                }
                samples.Add(sample);
            }
        }
        catch (Exception ex)
        {
            LogDiagnostic($"Render diagnostic sample failed: {ex.Message}");
        }
    }

    private RenderDiagnosticRuntimeSample? lastRuntime;

    #endregion

    #region completion

    /// <summary>Returns the frames captured so far, ordered by frame index.</summary>
    public IReadOnlyList<RenderDiagnosticFrame> GetFramesSnapshot()
        => frames.Values.OrderBy(f => f.FrameIndex).Select(f => f.ToFrame()).ToList();

    /// <summary>Detaches the session from the renderer and restores global trackers without writing anything.</summary>
    public void Stop()
    {
        Detach();
        RestoreLifecycle();
    }

    private void Detach()
    {
        if (Interlocked.Exchange(ref detached, 1) != 0) return;
        try
        {
            if (progressHandler is not null) renderer.OnProgressChanged -= progressHandler;
            if (logHandler is not null) MyLoggerExtensions.OnLog -= logHandler;
            if (ReferenceEquals(renderer.Diagnostics, this)) renderer.Diagnostics = null;
            TrySample(force: true);
        }
        catch (Exception ex)
        {
            Log(ex, "Detach render diagnostics", this);
        }
    }

    private void RestoreLifecycle()
    {
        if (!lifecycleCaptured || Interlocked.Exchange(ref lifecycleRestored, 1) != 0) return;
        try
        {
            PictureLifecycleTracker.Enabled = previousLifecycleEnabled;
            PictureLifecycleTracker.TrackCollection = previousLifecycleTrackCollection;
        }
        catch (Exception ex)
        {
            Log(ex, "Restore picture lifecycle tracker", this);
        }
    }

    /// <summary>
    /// Detaches the session, aggregates the collected data and writes it under <paramref name="rootDirectory"/>.
    /// Never throws for diagnostic failures; returns null if nothing could be written.
    /// </summary>
    public async Task<string?> CompleteAsync(string rootDirectory, RenderDiagnosticOutcome outcome, CancellationToken ct = default)
    {
        if (Interlocked.Exchange(ref completed, 1) != 0) return SessionDirectory;
        Detach();
        try
        {
            var directory = RenderDiagnosticStore.GetSessionDirectory(rootDirectory, SessionId);
            Directory.CreateDirectory(directory);

            string? lifecyclePath = null;
            if (lifecycleCaptured)
            {
                try
                {
                    lifecyclePath = Path.Combine(directory, RenderDiagnosticStore.LifecycleFileName);
                    await PictureLifecycleTracker.ExportPictureLifecycleTrackerSnapshots(lifecyclePath).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    lifecyclePath = null;
                    Log(ex, "Export picture lifecycle diagnostics", this);
                }
            }

            string? logPath = null;
            if (options.CaptureLogs)
            {
                string text;
                lock (logGate) text = log.ToString();
                if (text.Length > 0)
                {
                    logPath = Path.Combine(directory, RenderDiagnosticStore.LogFileName);
                    await File.WriteAllTextAsync(logPath, text, new UTF8Encoding(false), ct).ConfigureAwait(false);
                }
            }

            var frameList = GetFramesSnapshot();
            var manifest = BuildManifest(outcome, frameList);
            SessionDirectory = await RenderDiagnosticStore.WriteSessionAsync(rootDirectory, manifest, frameList, lifecyclePath, logPath, ct).ConfigureAwait(false);
            Log($"[RenderDiagnostics] Session {SessionId} saved to {SessionDirectory}");
            return SessionDirectory;
        }
        catch (Exception ex)
        {
            Log(ex, "Save render diagnostics", this);
            return null;
        }
        finally
        {
            RestoreLifecycle();
        }
    }

    private RenderDiagnosticManifest BuildManifest(RenderDiagnosticOutcome outcome, IReadOnlyList<RenderDiagnosticFrame> frameList)
    {
        RenderDiagnosticSample[] sampleList;
        RenderDiagnosticRuntimeSample? runtime;
        lock (sampleGate)
        {
            sampleList = samples.ToArray();
            runtime = lastRuntime;
        }
        RenderDiagnosticMilestone[] milestoneList;
        lock (milestones) milestoneList = milestones.ToArray();

        var manifest = new RenderDiagnosticManifest
        {
            SessionId = SessionId,
            StartedAtUtc = startedAtUtc,
            CompletedAtUtc = DateTime.UtcNow,
            Status = outcome.Status,
            Error = outcome.Error,
            ProjectName = options.ProjectName,
            OutputPath = options.OutputPath ?? renderer.builder?.Writer?.OutputPath,
            ChunkIndex = renderer.ChunkIndex,
            ChunkCount = Math.Max(1, renderer.ChunkCount),
            Environment = BuildEnvironment(),
            RenderOptions = BuildRenderOptions(runtime),
            Milestones = [.. milestoneList],
            Samples = [.. sampleList],
            Summary = BuildSummary(frameList, sampleList),
        };
        return manifest;
    }

    private RenderDiagnosticEnvironment BuildEnvironment()
    {
        var entry = Assembly.GetEntryAssembly();
        return new RenderDiagnosticEnvironment
        {
            OsDescription = RuntimeInformation.OSDescription,
            OsArchitecture = RuntimeInformation.OSArchitecture.ToString(),
            ProcessArchitecture = RuntimeInformation.ProcessArchitecture.ToString(),
            RuntimeVersion = Environment.Version.ToString(),
            FrameworkDescription = RuntimeInformation.FrameworkDescription,
            ProcessorCount = Environment.ProcessorCount,
            Is64BitProcess = Environment.Is64BitProcess,
            Is64BitOperatingSystem = Environment.Is64BitOperatingSystem,
            TotalAvailableMemoryBytes = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes,
            ApplicationVersion = options.ApplicationVersion ?? entry?.GetName().Version?.ToString(),
            ApplicationIdentity = entry?.GetName().Name,
            ApplicationInfo = options.ApplicationInfo,
            DeviceInfo = options.DeviceInfo,
            Tags = options.Tags,
            InitialGen0Collections = initialGen0,
            InitialGen1Collections = initialGen1,
            InitialGen2Collections = initialGen2,
        };
    }

    private RenderDiagnosticRenderOptions BuildRenderOptions(RenderDiagnosticRuntimeSample? runtime)
    {
        var writer = renderer.builder?.Writer;
        return new RenderDiagnosticRenderOptions
        {
            FrameRate = renderer.FrameRate,
            StartFrame = renderer.StartFrame,
            Duration = renderer.Duration,
            TotalProjectFrames = renderer.TotalProjectFrames > 0 ? renderer.TotalProjectFrames : renderer.Duration,
            TargetWidth = renderer.TargetWidth,
            TargetHeight = renderer.TargetHeight,
            ProjectRelativeWidth = renderer.ProjectRelativeWidth,
            ProjectRelativeHeight = renderer.ProjectRelativeHeight,
            ClipCount = renderer.Clips?.Length ?? 0,
            UseHDR = renderer.UseHDR,
            Use16Bit = renderer.Use16Bit,
            SdrClipsBrightnessInHdrMode = renderer.SDRClipsBrightnessInHDRMode,
            MaximumHdrBrightness = renderer.MaximumHDRBrightness,
            MaxThreads = renderer.MaxThreads,
            AllowWorkerOversubscription = renderer.AllowWorkerOversubscription,
            RenderAheadFrames = renderer.RenderAheadFrames,
            EnableMemoryBudget = renderer.EnableMemoryBudget,
            MaxBufferedBytes = renderer.MaxBufferedBytes,
            EnableGpuBufferPoolLimit = renderer.EnableGpuBufferPoolLimit,
            GpuBufferPoolMaxBytes = renderer.GpuBufferPoolMaxBytes,
            EnableThreadAffinity = renderer.EnableThreadAffinity,
            WorkerCpuCoreIndexes = renderer.WorkerCPUCoreIndexs,
            GCOption = renderer.GCOption,
            EnableDeferredComposition = renderer.EnableDeferredComposition,
            RealtimeMode = renderer.RealtimeMode,
            TargetFps = renderer.TargetFps,
            ReuseDynamicPreviewCache = renderer.ReuseDynamicPreviewCache,
            EnableImmutableContentCache = renderer.EnableImmutableContentCache,
            DiagnosticRender = renderer.DiagnosticRender,
            SerialRendering = runtime?.SerialRendering ?? false,
            WorkerLimit = runtime?.WorkerLimit ?? 0,
            VideoWriter = writer?.GetType().Name,
            VideoCodec = writer?.CodecName,
            PixelFormat = writer?.PixelFormat,
        };
    }

    private RenderDiagnosticSummary BuildSummary(IReadOnlyList<RenderDiagnosticFrame> frameList, RenderDiagnosticSample[] sampleList)
    {
        var summary = new RenderDiagnosticSummary
        {
            TotalMs = Math.Round(clock.Elapsed.TotalMilliseconds, 3),
            TotalFrames = renderer.Duration,
        };

        var renderTimes = frameList.Where(f => f.RenderMs is not null).Select(f => f.RenderMs!.Value).OrderBy(v => v).ToArray();
        summary.CompletedFrames = renderTimes.Length;
        if (renderTimes.Length > 0)
        {
            summary.AverageFrameMs = Round(renderTimes.Average());
            summary.MinFrameMs = Round(renderTimes[0]);
            summary.MaxFrameMs = Round(renderTimes[^1]);
            summary.MedianFrameMs = Round(Percentile(renderTimes, 0.5));
            summary.P90FrameMs = Round(Percentile(renderTimes, 0.9));
            summary.P99FrameMs = Round(Percentile(renderTimes, 0.99));
            int lowCount = Math.Max(1, (int)(renderTimes.Length * 0.01));
            double low = renderTimes.Skip(renderTimes.Length - lowCount).Average();
            summary.OnePercentLowFrameMs = Round(low);
            summary.OnePercentLowFps = low > 0 ? Round(1000 / low) : 0;
        }

        long first = Interlocked.Read(ref firstFrameTicks), last = Interlocked.Read(ref lastWrittenTicks);
        double renderSeconds = first >= 0 && last > first ? TimeSpan.FromTicks(last - first).TotalSeconds : clock.Elapsed.TotalSeconds;
        summary.AverageFps = renderSeconds > 0 ? Round(summary.CompletedFrames / renderSeconds) : 0;

        var prepareTimes = frameList.Where(f => f.PrepareMs is not null).Select(f => f.PrepareMs!.Value).ToArray();
        if (prepareTimes.Length > 0) summary.AveragePrepareMs = Round(prepareTimes.Average());

        var stageGroups = frameList.SelectMany(f => f.Stages).GroupBy(s => s.Category).ToArray();
        double totalSelf = stageGroups.Sum(g => g.Sum(s => s.SelfMs));
        summary.StageCategories = stageGroups.Select(g =>
        {
            int count = g.Count();
            double self = g.Sum(s => s.SelfMs), inclusive = g.Sum(s => s.ElapsedMs);
            return new RenderDiagnosticStageCategory
            {
                Category = g.Key,
                Count = count,
                TotalSelfMs = Round(self),
                TotalInclusiveMs = Round(inclusive),
                AvgSelfMs = Round(self / count),
                AvgInclusiveMs = Round(inclusive / count),
                Share = totalSelf > 0 ? Math.Round(self / totalSelf, 6) : 0,
            };
        }).OrderByDescending(c => c.TotalSelfMs).ToList();

        summary.TopSteps = frameList.SelectMany(f => f.Steps).Where(s => s.ElapsedMs is not null).GroupBy(s => s.StepKey)
            .Select(g =>
            {
                int count = g.Count();
                double total = g.Sum(s => s.ElapsedMs!.Value);
                return new RenderDiagnosticStepAggregate { StepKey = g.Key, Count = count, TotalMs = Round(total), AvgMs = Round(total / count) };
            })
            .OrderByDescending(s => s.TotalMs).Take(30).ToList();

        if (sampleList.Length > 0)
        {
            summary.PeakWorkingSetBytes = sampleList.Max(s => s.WorkingSetBytes);
            summary.PeakGcHeapBytes = sampleList.Max(s => s.GcHeapBytes);
            summary.PeakBufferedBytes = sampleList.Max(s => s.BufferedBytes);
            summary.PeakCachedClips = sampleList.Max(s => s.CachedClips);
            summary.PeakActiveWorkers = sampleList.Max(s => s.ActiveWorkers);
            summary.PeakAliveWorkers = sampleList.Max(s => s.AliveWorkers);
        }
        summary.Gen0CollectionsDelta = GC.CollectionCount(0) - initialGen0;
        summary.Gen1CollectionsDelta = GC.CollectionCount(1) - initialGen1;
        summary.Gen2CollectionsDelta = GC.CollectionCount(2) - initialGen2;

        try { summary.PipelineInfo = renderer.GetPipelineTimingInfo(); }
        catch (Exception ex) { summary.PipelineInfo = $"(unavailable: {ex.Message})"; }
        try { summary.StatusInfo = renderer.GetRendererStatusInfo(includeQueueAndWriterStats: false); }
        catch (Exception ex) { summary.StatusInfo = $"(unavailable: {ex.Message})"; }
        return summary;
    }

    private static double Percentile(double[] sorted, double p)
    {
        if (sorted.Length == 0) return 0;
        double rank = p * (sorted.Length - 1);
        int lower = (int)Math.Floor(rank), upper = (int)Math.Ceiling(rank);
        return lower == upper ? sorted[lower] : sorted[lower] + (sorted[upper] - sorted[lower]) * (rank - lower);
    }

    #endregion

    private static double Ms(TimeSpan value) => Math.Round(value.TotalMilliseconds, 3);
    private static double Round(double value) => double.IsFinite(value) ? Math.Round(value, 3) : 0;
    private static double Finite(double value) => double.IsFinite(value) ? value : 0;

    private sealed class FrameAccumulator(uint frameIndex)
    {
        public uint FrameIndex { get; } = frameIndex;
        public double? PrepareMs, RenderMs, CompositionMs, WriteMs, DirtyMs, StageTotalMs;
        public bool Written;
        public bool? StageSucceeded;
        public List<RenderDiagnosticClipTiming> Clips = [];
        public List<RenderDiagnosticStage> Stages = [];
        public List<RenderDiagnosticStep> Steps = [];

        public RenderDiagnosticFrame ToFrame()
        {
            lock (this)
            {
                return new RenderDiagnosticFrame
                {
                    FrameIndex = FrameIndex,
                    PrepareMs = PrepareMs,
                    RenderMs = RenderMs,
                    CompositionMs = CompositionMs,
                    WriteMs = WriteMs,
                    DirtyMs = DirtyMs,
                    TotalMs = StageTotalMs ?? RenderMs,
                    Succeeded = Written || StageSucceeded == true,
                    Clips = [.. Clips],
                    Stages = [.. Stages],
                    Steps = [.. Steps],
                };
            }
        }
    }
}
