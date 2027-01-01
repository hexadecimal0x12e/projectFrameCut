using projectFrameCut.Render.Contracts;
using projectFrameCut.Drawing.Processing.Resizing;
using projectFrameCut.Drawing.Base.ReadWriteConvert;
using projectFrameCut.Render.ClipsAndTracks;
using projectFrameCut.Render.Compose;
using projectFrameCut.Render.Diagnostics;
using projectFrameCut.Render.Effect;
using projectFrameCut.Render.Plugin;
using projectFrameCut.Render.RenderAPIBase.ClipAndTrack;
using projectFrameCut.Render.RenderAPIBase.Context;
using projectFrameCut.Render.RenderAPIBase.EffectAndMixture;
using projectFrameCut.Render.RenderAPIBase.Sources;
using projectFrameCut.Render.RenderAPIBase.Plugins;
using projectFrameCut.Shared;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using projectFrameCut.Render.RPCProtocol;
using System.Runtime.CompilerServices;
using static projectFrameCut.Render.Rendering.FrameComposition;

namespace projectFrameCut.Render.Rendering
{
    public partial class Renderer : IRenderContext
    {
        #region opts
        public const int SubTrackOffset = ClipLayerOrder.SubTrackOffset;

        public required IClip[] Clips { get; set; }
        public RenderClipSession? ClipSession { get; set; }
        public AudioSampleSource? AudioSamples { get; set; }
        public double FrameRate { get; set; } = 30;
        /// <summary>
        /// Source timeline frame rate (project TargetFrameRate). When positive and different from the output frame rate,
        /// the renderer resamples frames by skipping or duplicating source frames to preserve total playback duration.
        /// </summary>
        public double SourceFrameRate { get; set; }
        /// <summary>
        /// Explicit output frame rate. Nonpositive values fall back to <c>builder?.Writer?.FramePerSecond</c> and then <see cref="FrameRate"/>.
        /// </summary>
        public double OutputFrameRate { get; set; }
        /// <summary>
        /// When output FPS is lower than <see cref="SourceFrameRate"/>, keeps scheduling and rendering skipped source frames
        /// without submitting or writing them to the output.
        /// </summary>
        public bool RenderSkippedFrames { get; set; }
        public uint Duration;
        public uint StartFrame = 0;

        private double EffectiveOutputFrameRate =>
            OutputFrameRate > 0 && double.IsFinite(OutputFrameRate) ? OutputFrameRate
            : builder?.Writer?.FramePerSecond > 0 ? builder.Writer.FramePerSecond
            : FrameRate > 0 && double.IsFinite(FrameRate) ? FrameRate : 30;

        private double EffectiveSourceFrameRate =>
            SourceFrameRate > 0 && double.IsFinite(SourceFrameRate) ? SourceFrameRate
            : EffectiveOutputFrameRate;

        private bool IsFrameRateResampling =>
            Duration > 0 && Math.Abs(EffectiveOutputFrameRate - EffectiveSourceFrameRate) > 1e-6;

        /// <summary>
        /// Total output frame count produced for <see cref="Duration"/> source frames at the effective output frame rate.
        /// </summary>
        public uint OutputDuration => CalculateOutputDuration(Duration, StartFrame, EffectiveSourceFrameRate, EffectiveOutputFrameRate);

        private static uint CalculateOutputDuration(uint sourceDuration, uint startFrame, double sourceFps, double outputFps)
        {
            if (sourceDuration == 0) return 0;
            if (Math.Abs(outputFps - sourceFps) <= 1e-6) return sourceDuration;
            double maxCount = (double)uint.MaxValue - startFrame;
            double scaled = Math.Round(sourceDuration * (outputFps / sourceFps), MidpointRounding.AwayFromZero);
            return (uint)Math.Clamp(scaled, 1d, Math.Max(1d, maxCount));
        }

        private uint MapOutputToSourceFrame(uint outputFrame)
        {
            if (!IsFrameRateResampling) return outputFrame;
            ulong offset = outputFrame - StartFrame;
            long sourceOffset = (long)Math.Floor(offset * EffectiveSourceFrameRate / EffectiveOutputFrameRate);
            long minFrame = StartFrame;
            long maxFrame = (long)StartFrame + Duration - 1;
            return (uint)Math.Clamp(minFrame + sourceOffset, minFrame, maxFrame);
        }
        /// <summary>
        /// Zero-based chunk ordinal when this renderer is used by a chunked render job.
        /// </summary>
        public int ChunkIndex { get; set; }
        /// <summary>
        /// Number of chunks in the owning render job. A value of one represents a normal render.
        /// </summary>
        public int ChunkCount { get; set; } = 1;
        /// <summary>
        /// Frames completed by earlier chunks. Used only for reporting global chunk progress.
        /// </summary>
        public uint CompletedFramesBeforeChunk { get; set; }
        /// <summary>
        /// Total frame count of the owning project. Defaults to this renderer's duration.
        /// </summary>
        public uint TotalProjectFrames { get; set; }
        public VideoBuilder? builder;
        public IRenderComposer? Composer { get; set; }
        public bool ComposeInTimelineOrder { get; set; } = true;
        /// <summary>
        /// Schedules frames one at a time in timeline order: a frame's clip workers complete and its results
        /// are submitted to the composer in order before the next frame is scheduled.
        /// </summary>
        public bool RealtimeMode { get; set; }
        /// <summary>
        /// Target frame submission rate for <see cref="RealtimeMode"/>; nonpositive values fall back to <see cref="FrameRate"/>.
        /// </summary>
        public double TargetFps { get => field > 0 ? field : FrameRate; set; }

        /// <summary>Base directory for relative render-output marker paths.</summary>
        public string? RenderOutputBaseDirectory { get; set; }
        /// <summary>Disables independent render-output marker videos (for preview/void renders).</summary>
        public bool EnableRenderOutputs { get; set; } = true;
        /// <summary>Optional host override, used by tests or specialized hosts.</summary>
        public IRenderOutputHost? RenderOutputsOverride { get; set; }
        /// <summary>Per-render output path/size/format overrides keyed by render output id.</summary>
        public IReadOnlyDictionary<Guid, RenderOutputRequest>? RenderOutputOverrides { get; set; }
        private IRenderOutputHost? renderOutputs;
        private string? renderOutputTempDirectory;

        public bool LogRenderState = false;
        public bool LogStaticsData = false;
        public bool LogProcessStack = false;
        public bool LogRenderSummary { get; set; } = true;
        public bool UseClipInitializationFallback { get; set; }
        public bool DiagnosticRender { get; set; }
        public bool LogFrameTimings { get; set; }
        public bool AutoCenterImplicitClip { get; set; } = false;

        public bool EnableThreadAffinity { get; set; } = false;
        public int[]? WorkerCPUCoreIndexs { get; set; }
        public int MaxThreads { get => field > 0 ? field : Environment.ProcessorCount; set; }
        /// <summary>Maximum hash preparation workers; nonpositive values use all available CPU cores.</summary>
        public int MaxHashThreads { get => field > 0 ? field : Environment.ProcessorCount; set; }
        public bool AllowWorkerOversubscription { get; set; } = true;
        public int GCOption = 0;

        public bool EnableEffectAutoRetry { get; set; } = true;
        public bool ProcessEffectFromCanvas { get; set; } = true;

        /// <summary>
        /// 是否启用不可变内容缓存：源内容帧无关且所有启用的 Effect / Provider 均为帧无关且确定性的 clip，
        /// 会缓存其处理完成的画面并在后续帧直接复用。
        /// </summary>
        public bool EnableImmutableContentCache { get; set; } = true;

        public bool ReuseDynamicPreviewCache { get; set; } = false;
        public bool EnableDeferredComposition { get; set; }
        /// <summary>Encodes deferred canvas frames in a format supported by the VFD decoder.</summary>
        public IPictureEncoder VfdEncoder { get; set; } = new VfdV2PictureEncoder(VfdCompression.Zstandard, zstandardLevel: 1);
        public bool ResumeInterruptedRender { get; set; } = true;
        public string? RenderResumeSignature { get; set; }
        public string? DynamicPreviewCacheProjectRoot { get; set; }
        public int DynamicPreviewCacheProjectWidth { get; set; }
        public int DynamicPreviewCacheProjectHeight { get; set; }

        public bool EnableMemoryBudget { get; set; } = false;
        public bool EnableGpuBufferPoolLimit { get; set; } = HwAccelPictureSession.DefaultEnableBufferPoolLimit;
        public long GpuBufferPoolMaxBytes { get; set; } = HwAccelPictureSession.DefaultBufferPoolMaxBytes;
        public int RenderAheadFrames { get => field > 0 ? field : Math.Clamp(MaxThreads, 2, 8); set; }
        public long MaxBufferedBytes { get => field > 0 ? field : RenderMemoryBudget.DefaultBytes; set; }

        public int ProjectRelativeWidth { get; set; }
        public int ProjectRelativeHeight { get; set; }
        public int TargetWidth { get; set; }
        public int TargetHeight { get; set; }
        public bool Use16Bit { get; set; } = true;
        public bool UseHDR { get; set; } = false;
        public int SDRClipsBrightnessInHDRMode { get; set; } = 203;
        public int MaximumHDRBrightness { get; set; } = 1000;

        Dictionary<Guid, int> PerClipHDRBrightness = new();

        public event Action<double, TimeSpan>? OnProgressChanged;
        public event Action<long, long>? OnHashPreparationProgressChanged;
        public event Action<ChunkRenderProgress>? OnChunkProgressChanged;
        private readonly Stopwatch _renderTotalStopwatch = new();
        private readonly Lock progressGate = new();
        private readonly Stopwatch progressStopwatch = new();
        private readonly Queue<(TimeSpan Elapsed, int Finished)> progressSamples = new();
        private (TimeSpan Elapsed, int Finished) progressSample;
        private TimeSpan lastProgressReport;
        private bool writingDeferredVideo;

        public double CurrentFps
        {
            get { lock (progressGate) return CalculateCurrentFps(); }
        }
        public TimeSpan EstimatedRemaining
        {
            get { lock (progressGate) return CalculateEstimatedRemaining(CalculateCurrentFps()); }
        }

        public RenderThreadProgress[] GetThreadProgress() => threadProgress.Values
            .OrderBy(p => p.ThreadId).Select(p => p.Snapshot()).ToArray();

        public TimeSpan OnePercentLowFrameTime => ComputeLowPercentileFrameTime(0.01);
        public double OnePercentLowFps
        {
            get
            {
                var ts = ComputeLowPercentileFrameTime(0.01);
                if (ts.TotalSeconds <= 0) return -1;
                return 1 / ts.TotalSeconds;
            }
        }

        public double CurrentSecondPerFrame => 1 / CurrentFps;
        public double CurrentFinishedPercentage => OutputDuration > 0 ? (double)Volatile.Read(ref Finished) / OutputDuration : 0;
        public int CurrentFinished => Volatile.Read(ref Finished);

        public bool AutoSetupRenderContext { get; set; } = true;
        public double Progress => EnableDeferredComposition && OutputDuration > 0
            ? (Volatile.Read(ref preparedFrames) + (double)Volatile.Read(ref Finished)) / (2d * OutputDuration)
            : CurrentFinishedPercentage;
        public string? AudioFilePath = null;
        public IAudioSource ComposedAudio
        {
            get
            {
                if (field is not null) return field;
                if (AudioFilePath is not null)
                {
                    field = PluginManager.CreateAudioSource(AudioFilePath);
                    return field;
                }
                if (AudioSamples is not null)
                {
                    field = new AudioSampleSourceAdapter(AudioSamples);
                    return field;
                }
                throw new FileNotFoundException("Audio is not set.");
            }
            private set { field = value; }
        }
        double IRenderContext.TargetSecondPerFrame => 1d / (builder?.Writer?.FramePerSecond ?? FrameRate);

        public ConcurrentBag<TimeSpan> EachElapsed = new(), EachElapsedForPreparing = new();

        // Unified render diagnostic session (replaces per-frame dictionaries).
        public RenderDiagnosticSession? Diagnostics { get; set; }

        private readonly object cacheGate = new();
        private readonly object workerGate = new();
        private readonly object serialGate = new();
        private readonly ConcurrentDictionary<int, RenderThreadTracker> threadProgress = new();
        private readonly Dictionary<ClipCacheKey, CachedClipFrame> frameCache = new();
        private readonly Dictionary<Guid, ClipWorker> clipWorkers = new();
        private ClipWorker[] endpointWorkers = [];
        private IClip[] orderedClips = [];
        private RenderOutputClip[] renderOutputClips = [];
        private HashSet<Guid> sharedClipFrames = [];
        private readonly ConcurrentDictionary<Guid, IEffect[]> EffectCache = new();
        private readonly ConcurrentDictionary<Guid, IRenderEffectPipeline> PipelineCache = new();
        private readonly ClipArgumentFrameCache clipArgumentFrames = new();
        private readonly EffectRuntimeContext effectRuntime = new();
        private readonly FrameHashCache nodeCache = new();
        private readonly HwAccelPictureSession gpuSession = new();
        private FrameHashOptions? preparedHashOptions;
        private IClip[] _dynamicPreviewHashClips = [];
        private readonly ConcurrentDictionary<Guid, Dictionary<string, List<(string Path, int ProjectWidth, int ProjectHeight, int CanvasWidth, int CanvasHeight)>>> _dynamicPreviewFiles = new();
        private readonly ConcurrentDictionary<uint, FrameHashContext> pendingHashContexts = new();
        private CancellationTokenSource? renderCancellation;
        private IPicture BlankFrame = null!;
        private bool prepared, running, released;
        private bool renderSettingsSnapshot;
        private bool serialRendering, workersStopping;
        private uint currentRenderFrame;
        private int[]? workerAffinity;
        private Action<Exception>? workerFailure;
        private int readers, ThreadWorking, Finished, _ppb;
        private long _renderElapsedTicksTotal, _prepareElapsedTicksTotal;
        private int _renderElapsedCount, _prepareElapsedCount;
        private int workerLimit, liveWorkers, sourceReadCount, effectProcessCount;
        private long sourceTicks, effectTicks, waitTicks, compositeTicks, writeTicks;

        private readonly record struct ClipCacheKey(Guid Clip, uint Frame, int Width, int Height, int Bpp, bool Hdr, int SdrBrightness, int PeakBrightness);
        private sealed record ClipRequest(IClip Clip, uint Frame, ClipCacheKey Key);
        private sealed class RenderThreadTracker(string name, uint firstFrame, ulong endFrame, bool isCompositor)
        {
            private readonly Lock gate = new();
            private readonly Stopwatch elapsed = new();
            private RenderThreadState state = RenderThreadState.Paused;
            private uint? currentFrame;
            private ulong completedThrough = firstFrame;
            private long completedFrames;
            public int ThreadId;

            public void Start()
            {
                lock (gate) elapsed.Start();
            }

            public bool SetWorking(uint? frame, bool working)
            {
                lock (gate)
                {
                    bool wasWorking = state == RenderThreadState.Working;
                    currentFrame = frame;
                    state = working ? RenderThreadState.Working : RenderThreadState.Paused;
                    return wasWorking;
                }
            }

            public void CompleteFrame(uint frame)
            {
                lock (gate)
                {
                    completedFrames++;
                    // Cached frames may skip jobs, so progress follows the clip's timeline range.
                    completedThrough = Math.Max(completedThrough, (ulong)frame + 1);
                }
            }

            public void Stop(bool completed)
            {
                lock (gate)
                {
                    elapsed.Stop();
                    currentFrame = null;
                    state = completed ? RenderThreadState.Completed : RenderThreadState.Stopped;
                    if (completed) completedThrough = Math.Max(firstFrame, endFrame);
                }
            }

            public RenderThreadProgress Snapshot()
            {
                lock (gate)
                    return new(ThreadId, name, isCompositor, state, currentFrame,
                        endFrame > firstFrame ? Math.Clamp((completedThrough - (double)firstFrame) / (endFrame - firstFrame), 0, 1)
                            : state == RenderThreadState.Completed ? 1 : 0,
                        completedFrames, elapsed.Elapsed.TotalSeconds > 0 ? completedFrames / elapsed.Elapsed.TotalSeconds : 0);
            }
        }

        private sealed class ClipWorker
        {
            public IClip Clip { get; }
            public uint FirstFrame { get; }
            public ulong EndFrame { get; }
            public IClip[] Dependencies = [];
            public readonly BlockingCollection<CachedClipFrame> Jobs = new();
            public readonly ManualResetEventSlim Initialized = new();
            public Lazy<bool> Initialization { get; }
            public Thread? Thread;
            public uint InitializationFrame = uint.MaxValue;
            public bool InitializationUrgent;

            public ClipWorker(IClip clip, uint firstFrame, ulong endFrame, Action initialize)
            {
                Clip = clip;
                FirstFrame = firstFrame;
                EndFrame = endFrame;
                Initialization = new(() =>
                {
                    try { initialize(); return true; }
                    finally { Initialized.Set(); }
                });
            }
        }

        private sealed class CachedClipFrame
        {
            public ClipRequest Request { get; }
            public Lazy<RenderClipContent?> Content { get; }
            // Queue tasks, timeline frames and temporary readers each hold a reference.
            public int References, Queued, Ready;
            public TimeSpan Elapsed;
            public readonly List<Action<RenderClipContent?>> Subscribers = new();

            public CachedClipFrame(ClipRequest request, Func<RenderClipContent?> render)
            {
                Request = request;
                Content = new(() =>
                {
                    var sw = Stopwatch.StartNew();
                    var result = render();
                    Elapsed = sw.Elapsed;
                    return result;
                });
            }
        }

        public static bool IsProfilerAttached =>
            string.Equals(Environment.GetEnvironmentVariable("COR_ENABLE_PROFILING"), "1", StringComparison.Ordinal);

        #endregion

        #region init

        public void PrepareRender(CancellationToken token)
        {
            ArgumentNullException.ThrowIfNull(Clips);
            if (ClipSession is not null && !ReferenceEquals(Clips, ClipSession.Clips))
                throw new InvalidOperationException("The renderer must use the clips owned by its clip session.");
            ObjectDisposedException.ThrowIf(released, this);
            if (prepared || running) throw new InvalidOperationException("The renderer has already been prepared.");
            using var effects = effectRuntime.Enter();
            DynamicEffectCalculation.BeginRenderSettings();
            renderSettingsSnapshot = true;
            try
            {
                if (AutoSetupRenderContext) IRenderContext.Current = this;
                gpuSession.EnableBufferPoolLimit = EnableGpuBufferPoolLimit;
                gpuSession.BufferPoolMaxBytes = GpuBufferPoolMaxBytes;
                if (RealtimeMode)
                {
                    if (!double.IsFinite(TargetFps) || TargetFps <= 0)
                        throw new ArgumentOutOfRangeException(nameof(TargetFps));
                    ComposeInTimelineOrder = true;
                }
                Composer ??= EnableDeferredComposition ? new DeferredRenderComposer()
                    : new RenderComposer(builder) { ComposeInTimelineOrder = ComposeInTimelineOrder };
                EnableDeferredComposition = Composer is DeferredRenderComposer;
                if (EnableDeferredComposition && ChunkCount > 1)
                    throw new InvalidOperationException("Deferred composition and chunk rendering cannot be enabled together.");
                if (Duration == 0 || (ulong)StartFrame + Duration > (ulong)uint.MaxValue)
                    throw new ArgumentOutOfRangeException(nameof(Duration));
                if ((ulong)StartFrame + OutputDuration > (ulong)uint.MaxValue)
                    throw new ArgumentOutOfRangeException(nameof(OutputDuration));
                _ppb = IPicture.PicturePixelMode.Float16Picture;
                if (LogRenderSummary) Log($"[Render] Working picture format: {(UseHDR ? "HDR FP16" : "FP16")}, RGB/alpha stored as Half.");
                if (builder is not null)
                {
                    TargetWidth = builder.Width;
                    TargetHeight = builder.Height;
                }
                if (TargetWidth <= 0 || TargetHeight <= 0) throw new InvalidOperationException("A valid target resolution is required.");
                ProjectRelativeWidth = ProjectRelativeWidth > 0 ? ProjectRelativeWidth : TargetWidth;
                ProjectRelativeHeight = ProjectRelativeHeight > 0 ? ProjectRelativeHeight : TargetHeight;
                SDRClipsBrightnessInHDRMode = Math.Min(SDRClipsBrightnessInHDRMode, MaximumHDRBrightness);
                _dynamicPreviewHashClips = Clips.ToArray();
                if (LogRenderSummary)
                {
                    if (IsFrameRateResampling)
                        Log($"[Render] Frame rate resampling: {EffectiveSourceFrameRate:0.###} -> {EffectiveOutputFrameRate:0.###} fps ({Duration} source frames -> {OutputDuration} output frames, renderSkippedFrames={RenderSkippedFrames}).");
                    Log($"[Render] Preparing {OutputDuration} frames, project={ProjectRelativeWidth}x{ProjectRelativeHeight}, output={TargetWidth}x{TargetHeight}.");
                }
                foreach (var clip in Clips)
                {
                    token.ThrowIfCancellationRequested();
                    try
                    {
                        if (ClipSession is null) EffectHelper.ResolveClipEffects(clip);
                        else ClipSession.PrepareEffects(clip);
                    }
                    catch (Exception ex) when (UseClipInitializationFallback && ex is not OperationCanceledException)
                    {
                        ClipInitializationFailure.Mark(clip, "ResolveEffect", ex);
                        Log(ex, $"Initialize preview effects for clip {clip.Id}; using checkerboard fallback", this);
                    }
                    if (clip is RenderOutputClip) continue;
                    clipWorkers.Add(clip.Id, new(clip,
                        clip.ExtendToWholeDraft ? StartFrame : Math.Max(StartFrame, clip.StartFrame),
                        clip.ExtendToWholeDraft ? (ulong)StartFrame + Duration
                            : Math.Min((ulong)StartFrame + Duration, (ulong)clip.StartFrame + clip.GetEffectiveDuration()),
                        () => InitializeClip(clip)));
                    PerClipHDRBrightness[clip.Id] = clip.ExtraData.TryGetValue("HDRBrightness", out var brightness)
                        ? Convert.ToInt32(brightness) : SDRClipsBrightnessInHDRMode;
                }
                foreach (var worker in clipWorkers.Values)
                    worker.Dependencies = Timeline.CollectHashDependencies(Clips, worker.Clip, new HashSet<Guid> { worker.Clip.Id }).ToArray();
                // Only clips that can be requested again within the same frame (backdrops, endpoints, transforms)
                // need a per-frame shared snapshot; ordinary clips render straight into their owner.
                sharedClipFrames = clipWorkers.Values.SelectMany(w => w.Dependencies).Select(c => c.Id).ToHashSet();
                endpointWorkers = clipWorkers.Values.Where(w => ClipValuePassThrough.HasEndpoints(w.Clip)).ToArray();
                BlankFrame = UseHDR ? HDRPictureFP16.GenerateSolidColor(TargetWidth, TargetHeight, Half.Zero, Half.Zero, Half.Zero, Half.Zero, Half.Zero)
                    : PictureFP16.GenerateSolidColor(TargetWidth, TargetHeight, Half.Zero, Half.Zero, Half.Zero, Half.Zero);
                BlankFrame.CanBeDisposed = false;
                preparedHashOptions = HashOptions;
                orderedClips = Clips.OrderBy(c => c, ClipLayerOrder.BottomToTop).ToArray();
                renderOutputClips = orderedClips.OfType<RenderOutputClip>().ToArray();
                InitializeRenderOutputs(token);
                prepared = true;
            }
            catch
            {
                released = true;
                Composer?.Dispose();
                ReleaseResources();
                throw;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
        public async Task GoRender(CancellationToken token, IPicture? cover = null)
        {
            using var audio = EffectProcessing.OpenAudioFrame(AudioSamples, TotalProjectFrames > 0 ? TotalProjectFrames : AudioSamples?.TotalProjectFrames ?? Duration);
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
            using var registration = cancellation.Token.Register(() =>
            {
                lock (workerGate) Monitor.PulseAll(workerGate);
            });
            var failures = new ConcurrentQueue<Exception>();
            var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            long memoryBudget = MaxBufferedBytes;
            bool renderSucceeded = false;

            void Fail(Exception ex)
            {
                Log(ex, $"Render pipeline ({Thread.CurrentThread.Name})", this);
                lock (failures)
                    if (!failures.Any(e => ReferenceEquals(e, ex))) failures.Enqueue(ex);
                cancellation.Cancel();
            }
            lock (cacheGate)
            {
                ObjectDisposedException.ThrowIf(released, this);
                if (!prepared || running) throw new InvalidOperationException("Call PrepareRender before starting the renderer.");
                serialRendering = DiagnosticRender || MaxThreads == 1;
                workerAffinity = ResolveWorkerThreadAffinityTargetCores().Mask;
                workerLimit = serialRendering ? 1 : MaxThreads;
                currentRenderFrame = StartFrame;
                renderCancellation = cancellation;
                workerFailure = Fail;
                running = true;
            }
            _renderTotalStopwatch.Restart();

            try
            {
                if (EnableDeferredComposition)
                {
                    try
                    {
                        InitializeDeferredCache(cancellation.Token);
                    }
                    finally
                    {
                        OnHashPreparationProgressChanged?.Invoke(0, 0);
                    }
                    Log($"[Render] Deferred composition: cache composed frames for caller-owned encoding. Resume={ResumeInterruptedRender}.");
                    if (renderOutputs is RenderOutputCoordinator coordinator
                        && Composer is DeferredRenderComposer deferredComposer
                        && deferredComposer.CacheDirectory is { } cacheDirectory
                        && deferredComposer.CacheEncoder is { } cacheEncoder)
                    {
                        coordinator.UseDeferredCapture(Path.Combine(cacheDirectory, "multiOutput", "captures"), cacheEncoder);
                    }
                }
                else if (LogRenderSummary && serialRendering)
                {
                    Log(DiagnosticRender || LogFrameTimings
                        ? "[Render] Diagnostic mode: one serial render thread, no frame lookahead. Timings include GPU completion; nested timings are inclusive and self excludes child stages. Frame indices are zero-based."
                        : "[Render] Serial mode: one render thread, clips rendered bottom to top, no frame lookahead.");
                }
                else if (LogRenderSummary)
                {
                    Log($"[Render] Clip-owned workers, running {(AllowWorkerOversubscription ? "soft limit" : "limit")}={workerLimit}, separate scheduler and compositor" +
                        $", lookahead<={RenderAheadFrames} frames, " +
                        (EnableMemoryBudget ? $"estimated buffer budget={memoryBudget / 1024 / 1024} MiB." : "no memory budget."));
                    if (LogFrameTimings)
                        Log("[Render] Detailed frame timings enabled. Frame total runs from scheduling through output; worker sums include overlapping work. Timings include GPU completion.");
                }

                if (LogRenderSummary && RealtimeMode)
                    Log($"[Render] Real-time mode: ordered frame submission, target {TargetFps:0.##} FPS.");
                if (LogRenderSummary) Log($"[Render] Effect implementations: {EffectHelper.GetImplementationSummary(Clips)}.");
                ResetProgress();
                Composer!.FramePrepared += OnFramePrepared;
                Composer.FrameWritten += OnFrameWritten;
                Composer.Initialize(CompositionOptions with { RenderAheadFrames = serialRendering ? 1 : RenderAheadFrames, RunInline = serialRendering },
                    cancellation.Token, cover);
                var compositor = StartRenderThread(serialRendering ? "Render worker/compositor" : "Render scheduler", () =>
                {
                    if (serialRendering) Interlocked.Increment(ref ThreadWorking);
                    try { RenderFrames(cancellation.Token); }
                    finally
                    {
                        if (serialRendering) Interlocked.Decrement(ref ThreadWorking);
                        completed.TrySetResult();
                    }
                }, cancellation.Token, Fail, serialRendering ? workerAffinity : null, isCompositor: serialRendering);
                await completed.Task.ConfigureAwait(false);
                compositor.Join();
                if (!EnableDeferredComposition)
                    await Composer!.CompleteRenderOutputsAsync(cancellation.Token).ConfigureAwait(false);
                renderSucceeded = failures.IsEmpty && !token.IsCancellationRequested;
            }
            finally
            {
                if (!renderSucceeded)
                {
                    Composer?.Cancel();
                    try { renderOutputs?.Abort(); }
                    catch (Exception ex) { Log(ex, "Abort render outputs", this); }
                }
                cancellation.Cancel();
                lock (cacheGate) released = true;
                Thread[] workers;
                lock (workerGate)
                {
                    workersStopping = true;
                    foreach (var worker in clipWorkers.Values) worker.Jobs.CompleteAdding();
                    workers = clipWorkers.Values.Select(w => w.Thread).OfType<Thread>().ToArray();
                    Monitor.PulseAll(workerGate);
                }
                foreach (var worker in workers) worker.Join();
                foreach (var worker in clipWorkers.Values)
                    while (worker.Jobs.TryTake(out var entry)) ReleaseFrame(entry);
                lock (cacheGate)
                {
                    running = false;
                    released = true;
                    while (readers > 0) Monitor.Wait(cacheGate);
                    renderCancellation = null;
                }
                workerFailure = null;
                _renderTotalStopwatch.Stop();
                lock (progressGate) progressStopwatch.Stop();
                if (!EnableDeferredComposition || !renderSucceeded) Composer?.Dispose();
                ReleaseResources();
            }
            if (!failures.IsEmpty)
            {
                if (failures.Count == 1 && failures.TryDequeue(out var failure))
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
                throw new AggregateException("Rendering failed.", failures);
            }
            if (token.IsCancellationRequested) throw new TaskCanceledException("Rendering was cancelled.", null, token);
            if (LogRenderSummary) Log($"[Render] Finished {(EnableDeferredComposition ? preparedFrames : Finished)} frames in {_renderTotalStopwatch.Elapsed}. {GetPipelineTimingInfo()}");
        }

        #endregion

        #region worker

        private Thread StartRenderThread(string name, Action action, CancellationToken token, Action<Exception> fail,
            int[]? affinityMask = null, bool isCompositor = false, uint? firstFrame = null, ulong? endFrame = null)
        {
            var progress = new RenderThreadTracker(name, firstFrame ?? StartFrame, endFrame ?? (ulong)StartFrame + Duration, isCompositor);
            var thread = new Thread(() =>
            {
                progress.Start();
                bool completed = false;
                using var effects = effectRuntime.Enter();
                IRenderContext.ClearWorkerState();
                IRenderContext.CurrentFrameBuffer = null;
                if (AutoSetupRenderContext) IRenderContext.Current = this;
                try
                {
                    if (affinityMask is { Length: > 0 })
                    {
                        try { ThreadAffinityHelper.SetCurrentThreadAffinity(affinityMask); }
                        catch (Exception ex) { Log(ex, "Set render worker affinity", this); }
                    }
                    action();
                    completed = true;
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { }
                catch (Exception ex) { fail(ex); }
                finally
                {
                    progress.Stop(completed || Volatile.Read(ref Finished) >= Duration);
                    IRenderContext.CurrentFrameBuffer = null;
                    IRenderContext.ClearWorkerState();
                    if (AutoSetupRenderContext) IRenderContext.Current = null;
                }
            })
            { Name = name, IsBackground = true };
            progress.ThreadId = thread.ManagedThreadId;
            threadProgress[thread.ManagedThreadId] = progress;
            thread.Start();
            return thread;
        }

        private bool SetThreadWorking(uint? frame, bool working)
            => threadProgress.TryGetValue(Environment.CurrentManagedThreadId, out var progress) && progress.SetWorking(frame, working);

        private void CompleteThreadFrame(uint frame)
        {
            if (threadProgress.TryGetValue(Environment.CurrentManagedThreadId, out var progress)) progress.CompleteFrame(frame);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
        private void RenderClipJobs(ClipWorker worker, CancellationToken token)
        {
            try
            {
                using (pendingHashContexts.TryGetValue(worker.InitializationFrame, out var context) ? context.Diagnostics?.Enter(worker: true) : null)
                {
                    EnterWorker(worker, null, token);
                    try { _ = worker.Initialization.Value; }
                    finally { ExitWorker(); }
                }
                foreach (var entry in worker.Jobs.GetConsumingEnumerable(token))
                {
                    try
                    {
                        SetThreadWorking(entry.Request.Frame, false);
                        EnsureClipDependencies(worker.Clip, entry.Request.Frame, token);
                        EnterWorker(worker, entry.Request.Frame, token);
                        try
                        {
                            ReadContent(entry);
                            CompleteThreadFrame(entry.Request.Frame);
                        }
                        finally { ExitWorker(); }
                    }
                    finally
                    {
                        IRenderContext.CurrentFrameBuffer = null;
                        IRenderContext.ClearWorkerState();
                        ReleaseFrame(entry);
                    }
                }
            }
            finally { Interlocked.Decrement(ref liveWorkers); }
        }

        private void InitializeClip(IClip clip)
        {
            if (UseClipInitializationFallback && ClipInitializationFailure.IsMarked(clip))
            {
                EffectCache[clip.Id] = [];
                PipelineCache.TryRemove(clip.Id, out _);
                return;
            }
            try { InitializeClipCore(clip); }
            catch (Exception ex) when (UseClipInitializationFallback && ex is not OperationCanceledException)
            {
                ClipInitializationFailure.Mark(clip, "Source or ResolveEffect", ex);
                EffectCache[clip.Id] = [];
                PipelineCache.TryRemove(clip.Id, out _);
                Log(ex, $"Initialize preview clip {clip.Id}; using checkerboard fallback", this);
            }
        }

        private void InitializeClipCore(IClip clip)
        {
            using var diagnostic = RenderFrameDiagnostics.Current?.Measure($"Initialize clip {clip.Name} ({clip.Id})", "Initialize clip");
            IEffect[] clipEffects;
            if (ClipSession?.IsInitialized(clip) == true)
                clipEffects = (clip.EffectsInstances ?? []).Where(e => e.Enabled).OrderBy(e => e.Index).ToArray();
            else
            {
                clip.ReInit(_ppb);
                clipEffects = EffectHelper.GetClipEffectsInstances(clip);
                ClipSession?.MarkInitialized(clip);
            }
            var effects = clipEffects
                .Where(e => e.Enabled && e.TypeOfEffect.GetStage() is not (EffectStage.Text or EffectStage.VectorContent));
            if (HasExplicitTargetRect(clip)) effects = effects.Where(e => !IsLegacyInternalLayoutEffect(e));
            if (effects.Count() == 1 && effects.First() is IRenderEffectPipeline pipeline)
            {
                PipelineCache[clip.Id] = pipeline;
            }
            else
            {
                EffectCache[clip.Id] = effects.ToArray();
                if (EffectCache[clip.Id].OfType<IRenderEffectPipeline>().Any())
                {
                    Log($"[Render] Clip {clip.Name} ({clip.Id}) has both a pipeline provider and other effects, this may cause performance slow as we can't inline pipeline processing.", "warn");
                }
            }

            if (clip.AlternativeSource is ISourceReplacementEffect replacement)
                replacement.ProjectFrameRate = (int)Math.Round(builder?.Writer.FramePerSecond ?? FrameRate);
        }

        private void StartClipWorker(ClipWorker worker, uint frame, CancellationToken token, bool urgent = false)
        {
            lock (workerGate)
            {
                token.ThrowIfCancellationRequested();
                var cancellation = renderCancellation!;
                cancellation.Token.ThrowIfCancellationRequested();
                if (workersStopping) throw new OperationCanceledException(cancellation.Token);
                worker.InitializationFrame = Math.Min(worker.InitializationFrame, frame);
                worker.InitializationUrgent |= urgent;
                if (worker.Thread is null)
                {
                    Interlocked.Increment(ref liveWorkers);
                    try
                    {
                        worker.Thread = StartRenderThread($"Clip render worker {worker.Clip.Name} ({worker.Clip.Id})",
                            () => RenderClipJobs(worker, cancellation.Token), cancellation.Token, workerFailure!, workerAffinity,
                            firstFrame: worker.FirstFrame, endFrame: worker.EndFrame);
                    }
                    catch
                    {
                        Interlocked.Decrement(ref liveWorkers);
                        throw;
                    }
                }
                Monitor.PulseAll(workerGate);
            }
        }

        private void EnterWorker(ClipWorker worker, uint? frame, CancellationToken token)
        {
            lock (workerGate)
            {
                // Current-frame work and explicitly requested initialization may bypass the soft limit when enabled.
                while (ThreadWorking >= workerLimit && (!AllowWorkerOversubscription
                    || (frame ?? worker.InitializationFrame) > currentRenderFrame && (frame.HasValue || !worker.InitializationUrgent)))
                {
                    token.ThrowIfCancellationRequested();
                    Monitor.Wait(workerGate);
                }
                token.ThrowIfCancellationRequested();
                Interlocked.Increment(ref ThreadWorking);
                SetThreadWorking(frame, true);
            }
        }

        private void ExitWorker()
        {
            SetThreadWorking(null, false);
            lock (workerGate)
            {
                Interlocked.Decrement(ref ThreadWorking);
                Monitor.PulseAll(workerGate);
            }
        }

        private void EnsureClipDependencies(IClip clip, uint frame, CancellationToken token, bool urgent = false)
        {
            var worker = clipWorkers[clip.Id];
            EnsureClipInitialized(worker, frame, token, urgent);
            foreach (var dependency in worker.Dependencies)
                EnsureClipInitialized(clipWorkers[dependency.Id], frame, token, urgent);
            foreach (var endpoint in endpointWorkers)
                if (frame >= endpoint.FirstFrame && frame < endpoint.EndFrame)
                    EnsureClipInitialized(endpoint, frame, token, urgent);
        }

        private void EnsureClipInitialized(ClipWorker worker, uint frame, CancellationToken token, bool urgent)
        {
            token.ThrowIfCancellationRequested();
            if (running && !serialRendering && !worker.Initialized.IsSet && worker.Thread != Thread.CurrentThread)
            {
                StartClipWorker(worker, frame, token, urgent);
                bool wasWorking = SetThreadWorking(frame, false);
                try { worker.Initialized.Wait(token); }
                finally { SetThreadWorking(frame, wasWorking); }
            }
            _ = worker.Initialization.Value;
        }

        private void CompleteClipJobs(ulong scheduled)
        {
            foreach (var worker in clipWorkers.Values)
                if (worker.EndFrame <= scheduled && !worker.Jobs.IsAddingCompleted) worker.Jobs.CompleteAdding();
        }

        #endregion

        #region render

        #region core render

        [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
        private RenderClipContent ProcessClip(IClip clip, IPicture frame, uint targetFrame, bool reusedPreview, CancellationToken token)
        {
            using var diagnostic = RenderFrameDiagnostics.Current?.Measure("Effects, transition and HDR");
            int layoutRelativeWidth = ProjectRelativeWidth, layoutRelativeHeight = ProjectRelativeHeight;
            long effectsStarted = Stopwatch.GetTimestamp();
            bool preserveAspect = true;

            try
            {
                IRenderContext.SetWorkerState(targetFrame, RenderWorkerStage.ProcessingEffects, Thread.CurrentThread.Name, clip);
                using (RenderFrameDiagnostics.Current?.Measure("Transition"))
                {
                    if (!reusedPreview && TransformProcessing.TryRender(clip, Clips, targetFrame, TargetWidth, TargetHeight,
                        layoutRelativeWidth, layoutRelativeHeight, _ppb, out var transition, UseHDR ? SDRClipsBrightnessInHDRMode : 0,
                        AutoCenterImplicitClip, initializeClips: false, preparedSource: frame, argumentFrames: clipArgumentFrames, keepHwAccelPicture: true))
                    {
                        if (!ReferenceEquals(frame, transition)) frame.Dispose();
                        if (UseHDR && transition is not IHDRPicture<Half> and not IHwAccelPicture { IsHdr: true })
                            transition = ReplaceFrame(transition!, EffectPictureProcessing.ToHdr(transition!, PerClipHDRBrightness[clip.Id]));
                        return new(clip, transition!, new(0, 0, TargetWidth, TargetHeight, false), true, IsCanvas: true);
                    }
                }
                ClipPositionTuple targetPos = new(
                    clip.TargetX,
                    clip.TargetY,
                    clip.TargetWidth > 0 ? ScaleDimensionToTarget(clip.TargetWidth, layoutRelativeWidth, TargetWidth) : TargetWidth,
                    clip.TargetHeight > 0 ? ScaleDimensionToTarget(clip.TargetHeight, layoutRelativeHeight, TargetHeight) : TargetHeight,
                    false,
                    clip.Rotation,
                    clip.Opacity);

                [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
                void ProcessPipeline(IRenderEffectPipeline graph)
                {
                    EffectPipelineFrameResult result = graph.Evaluate(frame, clip, targetFrame, TargetWidth, TargetHeight, layoutRelativeWidth, layoutRelativeHeight, targetPos, preserveAspect, ProcessEffectFromCanvas, token, keepHwAccelPicture: true);
                    if (!ReferenceEquals(frame, result.Picture)) frame.Dispose();
                    frame = result.Picture;
                    targetPos = result.Position;
                    preserveAspect = result.PreserveAspect;
                }

                if (ClipInitializationFailure.IsMarked(clip))
                {
                    if (EffectCache.TryGetValue(clip.Id, out var stale) && stale is { Length: > 0 }) EffectCache[clip.Id] = [];
                    PipelineCache.TryRemove(clip.Id, out _);
                }
                else if (PipelineCache.TryGetValue(clip.Id, out var pipeline))
                {
                    using (RenderFrameDiagnostics.Current?.Measure($"{clip.Id}: Effect Pipeline", pipeline.TypeName))
                    {
                        ProcessPipeline(pipeline);
                    }
                }
                else if (EffectCache.TryGetValue(clip.Id, out var effects) && effects is not null)
                {
                    var clipDuration = clip.GetEffectiveDuration();
                    var clipProgress = clipDuration > 0
                        ? Math.Clamp((float)((long)targetFrame - (long)clip.StartFrame) / clipDuration, 0f, 1f)
                        : 0f;
                    using var effectContext = ValueProviderFrameContext.PushFrame(targetFrame, clipProgress);
                    for (int _effectIdx = 0; _effectIdx < effects.Length; _effectIdx++)
                    {
                        token.ThrowIfCancellationRequested();
                        var item = effects[_effectIdx];
                        if (item is null) throw new InvalidOperationException($"Effect(index: #{_effectIdx}) is null in clip {clip.Id}. This indicates a logic error.");
                        using var effectTiming = RenderFrameDiagnostics.Current?.Measure($"Effect {item.Name} ({item.Id}, {item.GetType().Name})", $"Effect ({item.GetType().Name})");
                        if (item is IRenderEffectPipeline graph)
                        {
                            ProcessPipeline(graph);
                            continue;
                        }

                        if (reusedPreview && item is not IClipPositionProvider and not IContinuousClipPositionProvider)
                            continue;
                        IRenderContext.CurrentFrameBuffer = frame;

                        try
                        {
                            switch (item.TypeOfEffect)
                            {
                                case EffectType.NormalEffect:
                                    if (item is not INormalEffect e) goto notdefined;
                                    frame = ResizeForEffectIfNeeded(frame, item, targetPos.TargetWidth, targetPos.TargetHeight, preserveAspect);
                                    frame = ReplaceFrame(frame, FrameHashContext.Compute(item, clip, targetFrame, frame, TargetWidth, TargetHeight, layoutRelativeWidth, layoutRelativeHeight, () => EffectPictureProcessing.Render(item, frame, TargetWidth, TargetHeight)));
                                    continue;
                                case EffectType.ContinuousEffect:
                                    if (item is not IContinuousEffect c) goto notdefined;
                                    int scopedStart = c.IsScoped ? c.StartPoint : (int)clip.StartFrame;
                                    int scopedEnd = c.IsScoped ? c.EndPoint : (int)(clip.StartFrame + clip.GetEffectiveDuration());
                                    if (scopedEnd <= scopedStart || targetFrame < scopedStart || targetFrame >= scopedEnd) continue;
                                    float continuousProgress = Math.Clamp((float)(targetFrame - scopedStart) / (scopedEnd - scopedStart), 0f, 1f);
                                    frame = ResizeForEffectIfNeeded(frame, item, targetPos.TargetWidth, targetPos.TargetHeight, preserveAspect);
                                    frame = ReplaceFrame(frame, FrameHashContext.Compute(item, clip, targetFrame, frame, TargetWidth, TargetHeight, layoutRelativeWidth, layoutRelativeHeight, () => EffectPictureProcessing.Render(item, frame, TargetWidth, TargetHeight, continuousProgress), continuousProgress));
                                    continue;

                                case EffectType.ContinuousClipPositionProvider:
                                    if (item is not IContinuousClipPositionProvider cp) goto notdefined;
                                    var pos = FrameHashContext.Compute(item, clip, targetFrame, null, TargetWidth, TargetHeight, layoutRelativeWidth, layoutRelativeHeight, () => cp.GetPosition(clip, targetFrame, TargetWidth, TargetHeight, layoutRelativeWidth, layoutRelativeHeight));
                                    preserveAspect &= cp.PreserveAspectRatio;
                                    targetPos = targetPos.Apply(pos);
                                    continue;
                                case EffectType.ClipPositionProvider:
                                    if (item is not IClipPositionProvider p) goto notdefined;
                                    var pos1 = FrameHashContext.Compute(item, clip, targetFrame, null, TargetWidth, TargetHeight, layoutRelativeWidth, layoutRelativeHeight, () => p.GetPosition(clip, TargetWidth, TargetHeight, layoutRelativeWidth, layoutRelativeHeight));
                                    preserveAspect &= p.PreserveAspectRatio;
                                    targetPos = targetPos.Apply(pos1);
                                    continue;

                                case EffectType.NonIPictureOutputValueProvider:
                                case EffectType.FullDynamicValueProviderEffect:
                                    throw new InvalidOperationException($"Effect {item.Name} ({item.Id}) of clip {clip.Id} is a NonIPictureOutputValueProvider/FullDynamicValueProviderEffect and should have been handled in the EffectBindingHelper.RebuildAllEffects or FullDynamicEffectPipeline. This indicates a logic error.");

                                case EffectType.MixtureProvider:
                                case EffectType.AudioMixtureProvider:
                                case EffectType.Transform:
                                case EffectType.SpeedVarianceProvider:
                                case EffectType.VectorPictureEffect:
                                case EffectType.VectorComponentEffect:
                                case EffectType.TextEffect:
                                case EffectType.ContinuousTextEffect:
                                case EffectType.SourceReplacement:
                                    continue; //they've processed somewhere else

                                case EffectType.NotSpecified:
                                    throw new InvalidOperationException($"EffectType cannot be NotSpecified. Processing: {item.Name} of clip {clip.Id}");

                                default:
                                    Log($"[Render] Effect {item.Name} of clip {clip.Id} has an not defined type {item.TypeOfEffect}.", "warn");
                                    goto notdefined;
                            }
                        }
                        catch (OperationCanceledException) { throw; }
                        catch (Exception ex)
                        {
                            Log(ex, $"Processing effect {item?.Name} ({item?.Id}) of clip {clip.Id}", this);
                            if (EnableEffectAutoRetry)
                            {
                                goto notdefined;
                            }
                            else
                            {
                                throw;
                            }
                        }

                    notdefined:
                        if (item is null) throw new InvalidOperationException($"Effect(index: #{_effectIdx}) is null in clip {clip.Id}. This indicates a logic error.");
                        if (item is INormalEffect n)
                        {
                            frame = ResizeForEffectIfNeeded(frame, item, targetPos.TargetWidth, targetPos.TargetHeight, preserveAspect);
                            frame = ReplaceFrame(frame, FrameHashContext.Compute(item, clip, targetFrame, frame, TargetWidth, TargetHeight, layoutRelativeWidth, layoutRelativeHeight, () => EffectPictureProcessing.Render(item, frame, TargetWidth, TargetHeight)));
                        }
                        else if (item is IContinuousEffect c)
                        {
                            int scopedStart = c.IsScoped ? c.StartPoint : (int)clip.StartFrame;
                            int scopedEnd = c.IsScoped ? c.EndPoint : (int)(clip.StartFrame + clip.GetEffectiveDuration());
                            if (scopedEnd <= scopedStart || targetFrame < scopedStart || targetFrame >= scopedEnd) continue;
                            float continuousProgress = Math.Clamp((float)(targetFrame - scopedStart) / (scopedEnd - scopedStart), 0f, 1f);
                            frame = ResizeForEffectIfNeeded(frame, item, targetPos.TargetWidth, targetPos.TargetHeight, preserveAspect);
                            frame = ReplaceFrame(frame, FrameHashContext.Compute(item, clip, targetFrame, frame, TargetWidth, TargetHeight, layoutRelativeWidth, layoutRelativeHeight, () => EffectPictureProcessing.Render(item, frame, TargetWidth, TargetHeight, continuousProgress), continuousProgress));
                        }
                        else if (item is IClipPositionProvider p)
                        {
                            targetPos = targetPos.Apply(FrameHashContext.Compute(item, clip, targetFrame, null, TargetWidth, TargetHeight, layoutRelativeWidth, layoutRelativeHeight, () => p.GetPosition(clip, TargetWidth, TargetHeight, layoutRelativeWidth, layoutRelativeHeight)));
                            preserveAspect &= p.PreserveAspectRatio;
                        }
                        else if (item is IContinuousClipPositionProvider cp)
                        {
                            targetPos = targetPos.Apply(FrameHashContext.Compute(item, clip, targetFrame, null, TargetWidth, TargetHeight, layoutRelativeWidth, layoutRelativeHeight, () => cp.GetPosition(clip, targetFrame, TargetWidth, TargetHeight, layoutRelativeWidth, layoutRelativeHeight)));
                            preserveAspect &= cp.PreserveAspectRatio;
                        }
                        else if (item is IValueProviderEffect)
                        {
                            throw new InvalidOperationException($"Effect {item.Name} ({item.Id}) of clip {clip.Id} is a IValueProviderEffect and should have been handled in the EffectBindingHelper.RebuildAllEffects. This indicates a logic error.");
                        }
                        else if (item is IMixture or IAudioMixture or ISpeedVarianceProvider or ITextEffect or IContinuousTextEffect or IVectorComponentEffect or IVectorPictureEffect or ISourceReplacementEffect)
                        {
                            //skip here, they've processed somewhere else
                            continue;
                        }
                        else
                        {
                            throw new NotSupportedException($"The effect's ClipType {item.TypeOfEffect} {item.TypeName} of clip {clip.Id} is not supported by Render. Effect ID: {item.Id}");
                        }

                    }
                }

                clip.EffectStagePlan?.Complete(clip, EffectStage.Render, targetFrame);
                if (UseHDR)
                {
                    using var hdrTiming = RenderFrameDiagnostics.Current?.Measure("HDR conversion");
                    if (frame is IHDRPicture<Half> hdr)
                    {
                        if (!Half.IsFinite(hdr.MaximumBrightness) || hdr.MaximumBrightness <= Half.Zero) hdr.MaximumBrightness = (Half)MaximumHDRBrightness;
                    }
                    else if (frame is not IHwAccelPicture { IsHdr: true }) frame = ReplaceFrame(frame, EffectPictureProcessing.ToHdr(frame, PerClipHDRBrightness[clip.Id]));
                }
                return new(clip, frame, targetPos, preserveAspect);
            }
            catch
            {
                frame.Dispose();
                throw;
            }
            finally
            {
                Interlocked.Add(ref effectTicks, Stopwatch.GetElapsedTime(effectsStarted).Ticks);
                Interlocked.Increment(ref effectProcessCount);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
        private static IPicture ReplaceFrame(IPicture source, IPicture result)
        {
            if (!ReferenceEquals(source, result)) source.Dispose();
            return result;
        }

        #endregion

        #region compose
        private void InitializeRenderOutputs(CancellationToken token)
        {
            renderOutputs = null;
            renderOutputTempDirectory = null;
            if (!EnableRenderOutputs) return;
            var markers = orderedClips.OfType<RenderOutputClip>().ToArray();
            if (markers.Length == 0) return;
            if (RenderOutputsOverride is { } overridden)
            {
                renderOutputs = overridden;
                return;
            }

            token.ThrowIfCancellationRequested();
            string baseDirectory = Path.GetFullPath(RenderOutputBaseDirectory ?? Directory.GetCurrentDirectory());
            string root = Path.Combine(ProjectCachePaths.GetRoot(baseDirectory), "cache", "render", "multiOutput",
                "temp", Guid.NewGuid().ToString("N"));
            string captureDirectory = Path.Combine(root, "captures");
            string videoDirectory = Path.Combine(root, "video");
            Directory.CreateDirectory(captureDirectory);
            Directory.CreateDirectory(videoDirectory);
            renderOutputTempDirectory = root;

            int frameRate = builder?.Writer?.FramePerSecond ?? 0;
            if (frameRate <= 0) frameRate = Math.Max(1, (int)Math.Round(FrameRate));
            string encoder = builder?.Writer?.CodecName is { Length: > 0 } codec ? codec : "libx264";
            string pixelFormat = builder?.Writer?.PixelFormat is { Length: > 0 } format ? format : "AV_PIX_FMT_YUV420P";
            bool useDiskCapture = !EnableDeferredComposition && !ComposeInTimelineOrder;
            var options = new RenderOutputRenderOptions(
                StartFrame,
                OutputDuration,
                TotalProjectFrames > 0 ? TotalProjectFrames : OutputDuration,
                TargetWidth,
                TargetHeight,
                baseDirectory,
                captureDirectory,
                videoDirectory,
                builder?.Writer?.OutputPath,
                frameRate,
                encoder,
                pixelFormat,
                UseHDR,
                AudioSamples,
                VfdEncoder,
                useDiskCapture,
                EnableDeferredComposition,
                new RenderOutputWriterContext(AutoSetupRenderContext ? this : IRenderContext.Current),
                RenderOutputOverrides);
            renderOutputs = new RenderOutputCoordinator(orderedClips, options);
            if (!renderOutputs.IsEnabled) renderOutputs = null;
        }

        private RenderComposerOptions CompositionOptions => new()
        {
            StartFrame = StartFrame,
            Duration = OutputDuration,
            TargetWidth = TargetWidth,
            TargetHeight = TargetHeight,
            ProjectRelativeWidth = ProjectRelativeWidth,
            ProjectRelativeHeight = ProjectRelativeHeight,
            UseHDR = UseHDR,
            AutoCenterImplicitClip = AutoCenterImplicitClip,
            RenderAheadFrames = RenderAheadFrames,
            EnableMemoryBudget = EnableMemoryBudget,
            MaxBufferedBytes = MaxBufferedBytes,
            Clips = Clips,
            AudioSamples = AudioSamples,
            RenderOutputs = renderOutputs,
            RenderContext = AutoSetupRenderContext ? this : IRenderContext.Current,
            EnterRuntime = EnterComposerRuntime,
            LogProcessStack = LogProcessStack || Diagnostics?.CaptureProcessStacks == true,
            LogRenderState = LogRenderState,
            GCOption = GCOption,
            SetWorking = (frame, working) => SetThreadWorking(frame, working),
            CompleteComposition = frame =>
            {
                if (!serialRendering && !EnableDeferredComposition) CompleteThreadFrame(frame);
            },
            EnterOutput = EnterComposerOutput,
        };

        // Source-dependent composition (masks and single-frame requests) stays in Renderer.
        private IPicture Composite(IEnumerable<RenderClipContent?> clips, uint frameIndex, CancellationToken token)
        {
            using var audio = EffectProcessing.OpenAudioFrame(AudioSamples, TotalProjectFrames > 0 ? TotalProjectFrames : AudioSamples?.TotalProjectFrames ?? Duration);
            using var endpoints = ClipValuePassThrough.Open(Clips, frameIndex, TargetWidth, TargetHeight,
                ProjectRelativeWidth, ProjectRelativeHeight, _ppb, token, source =>
                {
                    var dependency = RenderClip(source, frameIndex, token);
                    dependency?.Picture.Dispose();
                });
            return FrameComposition.Compose(clips, frameIndex, CompositionOptions, BlankFrame, token);
        }

        #endregion

        #region helper

        private void RenderFrames(CancellationToken token)
        {
            uint outputDuration = OutputDuration;
            bool resampling = IsFrameRateResampling;
            bool renderSkipped = resampling && RenderSkippedFrames && EffectiveOutputFrameRate < EffectiveSourceFrameRate;
            var sourceFrameRefs = resampling ? new Dictionary<uint, int>() : null;
            object sourceFrameRefGate = new();
            CompleteClipJobs(StartFrame);
            var lastLog = Stopwatch.StartNew();
            bool realtime = RealtimeMode;
            long realtimeDeadline = Stopwatch.GetTimestamp();
            long realtimePeriodTicks = realtime ? Math.Max(1, (long)Math.Round(Stopwatch.Frequency / TargetFps)) : 0;

            void ScheduleSingleFrame(uint frame, uint sourceFrame, bool emitToComposer, ulong nextScheduledSource)
            {
                token.ThrowIfCancellationRequested();
                if (emitToComposer && realtime) WaitForRealtimeDeadline(realtimeDeadline, token);
                if (serialRendering) Monitor.Enter(serialGate);
                using var serial = serialRendering ? new RenderInputLease(() => Monitor.Exit(serialGate)) : null;
                SetThreadWorking(emitToComposer ? frame : sourceFrame, true);
                ClipRequest[] requests = emitToComposer && Composer is DeferredRenderComposer deferred && deferred.TryRestoreFrame(frame, token)
                    ? [] : GetFrameRequests(sourceFrame);
                RenderOutputClip[] activeMarkers = [];
                if (emitToComposer && renderOutputClips.Length > 0)
                {
                    var active = new List<RenderOutputClip>();
                    foreach (var markerClip in renderOutputClips)
                        if (markerClip.IsActiveAtFrame(sourceFrame)) active.Add(markerClip);
                    if (active.Count > 0) activeMarkers = [.. active];
                }
                Guid[] frameClipIds;
                if (!emitToComposer || (requests.Length == 0 && activeMarkers.Length == 0)) frameClipIds = [];
                else
                {
                    HashSet<Guid>? markerIds = activeMarkers.Length > 0 ? activeMarkers.Select(c => c.Id).ToHashSet() : null;
                    var ids = new List<Guid>(orderedClips.Length);
                    foreach (var orderedClip in orderedClips)
                    {
                        bool requested = false;
                        foreach (var request in requests)
                            if (request.Clip.Id == orderedClip.Id) { requested = true; break; }
                        if (requested || markerIds is not null && markerIds.Contains(orderedClip.Id)) ids.Add(orderedClip.Id);
                    }
                    frameClipIds = [.. ids];
                }
                bool logTimings = emitToComposer && (DiagnosticRender || LogFrameTimings);
                var diagnostic = emitToComposer && Diagnostics?.CaptureFrameStages == true
                    ? Diagnostics.CreateFrameDiagnostic(frame, logTimings)
                    : logTimings ? new RenderFrameDiagnostics(frame, logTimings: true) : null;
                var context = new FrameHashContext(HashOptions, token, nodeCache, gpuSession) { Diagnostics = diagnostic, Clips = Clips };
                var entries = new List<CachedClipFrame>();
                var elapsed = Stopwatch.StartNew();
                var inputs = new RenderInputLease(() =>
                {
                    foreach (var entry in entries) ReleaseFrame(entry);
                    bool releaseSourceFrame = true;
                    if (sourceFrameRefs is not null)
                    {
                        lock (sourceFrameRefGate)
                        {
                            if (sourceFrameRefs.TryGetValue(sourceFrame, out int refs))
                            {
                                if (refs <= 1) sourceFrameRefs.Remove(sourceFrame);
                                else
                                {
                                    sourceFrameRefs[sourceFrame] = refs - 1;
                                    releaseSourceFrame = false;
                                }
                            }
                        }
                    }
                    if (releaseSourceFrame)
                    {
                        pendingHashContexts.TryRemove(sourceFrame, out _);
                        lock (workerGate)
                        {
                            if (sourceFrame == currentRenderFrame) currentRenderFrame = pendingHashContexts.Keys.DefaultIfEmpty(sourceFrame + 1).Min();
                            Monitor.PulseAll(workerGate);
                        }
                        clipArgumentFrames.RemoveFrame(sourceFrame);
                    }
                });
                var output = emitToComposer
                    ? new RenderCompositionFrame(frame, frameClipIds, Math.Max(1, requests.Sum(r => EstimateClipBytes(r.Clip))), inputs, context)
                    {
                        SourceFrameIndex = sourceFrame,
                        Elapsed = elapsed,
                        Diagnostics = diagnostic
                    }
                    : null;
                bool registered = false;
                try
                {
                    if (sourceFrameRefs is not null)
                    {
                        lock (sourceFrameRefGate)
                            sourceFrameRefs[sourceFrame] = sourceFrameRefs.GetValueOrDefault(sourceFrame) + 1;
                    }
                    pendingHashContexts[sourceFrame] = context;
                    lock (workerGate)
                    {
                        if (sourceFrame < currentRenderFrame || pendingHashContexts.Count == 1) currentRenderFrame = sourceFrame;
                        Monitor.PulseAll(workerGate);
                    }
                    foreach (var request in requests) entries.Add(AcquireFrame(request, token, context));
                    if (!emitToComposer)
                    {
                        if (entries.Count == 0)
                        {
                            inputs.Dispose();
                            context.Dispose();
                        }
                        else if (serialRendering)
                        {
                            foreach (var entry in entries) ReadContent(entry);
                            inputs.Dispose();
                            context.Dispose();
                        }
                        else
                        {
                            QueueClipJobs(entries.ToArray(), token);
                            int remaining = entries.Count;
                            foreach (var entry in entries)
                            {
                                Subscribe(entry, _ =>
                                {
                                    if (Interlocked.Decrement(ref remaining) == 0)
                                    {
                                        inputs.Dispose();
                                        context.Dispose();
                                    }
                                });
                            }
                        }
                        registered = true;
                        CompleteClipJobs(nextScheduledSource);
                        return;
                    }
                    diagnostic?.BeginWorkers();
                    if (entries.Count == 0) RecordPreparation();
                    long started = Stopwatch.GetTimestamp();
                    Composer!.RegisterFrame(output!, token);
                    registered = true;
                    foreach (var marker in activeMarkers)
                        Composer.Submit(frame, marker.Id, null);
                    Interlocked.Add(ref waitTicks, Stopwatch.GetElapsedTime(started).Ticks);
                    if (!serialRendering) QueueClipJobs(entries.ToArray(), token);
                    if (realtime)
                    {
                        // Wait for the frame's clip workers and submit strictly in timeline/clip order.
                        foreach (var entry in entries)
                        {
                            var content = serialRendering ? ReadContent(entry) : WaitContent(entry, token);
                            Composer.Submit(frame, entry.Request.Clip.Id, content);
                        }
                        if (entries.Count > 0) RecordPreparation();
                    }
                    else
                    {
                        int remaining = entries.Count;
                        foreach (var entry in entries)
                        {
                            Subscribe(entry, content =>
                            {
                                if (Interlocked.Decrement(ref remaining) == 0) RecordPreparation();
                                Composer.Submit(frame, entry.Request.Clip.Id, content);
                            });
                            if (serialRendering) ReadContent(entry);
                        }
                    }
                    CompleteClipJobs(nextScheduledSource);
                    CompleteThreadFrame(frame);
                }
                finally
                {
                    if (!registered)
                    {
                        if (output is not null) output.Dispose();
                        else
                        {
                            inputs.Dispose();
                            context.Dispose();
                        }
                    }
                }
                if (emitToComposer && realtime) realtimeDeadline = Math.Max(realtimeDeadline + realtimePeriodTicks, Stopwatch.GetTimestamp());
                if (LogStaticsData && lastLog.Elapsed.TotalSeconds >= 10)
                {
                    Log(GetRendererStatusInfo(), "STAT");
                    lastLog.Restart();
                }

                void RecordPreparation()
                {
                    diagnostic?.CompleteWorkers();
                    var time = TimeSpan.FromTicks(entries.Sum(e => e.Elapsed.Ticks));
                    if (Diagnostics is { } diag)
                    {
                        var clipTimings = new List<RenderDiagnosticClipTiming>(entries.Count);
                        foreach (var entry in entries)
                        {
                            var clip = entry.Request.Clip;
                            if (clip is not null)
                                clipTimings.Add(new RenderDiagnosticClipTiming(clip.Id, clip.Name, Math.Round(entry.Elapsed.TotalMilliseconds, 3)));
                        }
                        diag.RecordFramePrepared(frame, clipTimings, time);
                    }
                    TrackPrepareElapsed(time);
                }
            }

            if (renderSkipped)
            {
                ulong outputOffset = 0;
                for (ulong s = StartFrame, sEnd = (ulong)StartFrame + Duration; s < sEnd; s++)
                {
                    uint sourceFrame = (uint)s;
                    bool emitted = false;
                    while (outputOffset < outputDuration && MapOutputToSourceFrame((uint)(StartFrame + outputOffset)) == sourceFrame)
                    {
                        uint outputFrame = (uint)(StartFrame + outputOffset);
                        outputOffset++;
                        emitted = true;
                        ScheduleSingleFrame(outputFrame, sourceFrame, emitToComposer: true, nextScheduledSource: s + 1);
                    }
                    if (!emitted)
                    {
                        ScheduleSingleFrame(sourceFrame, sourceFrame, emitToComposer: false, nextScheduledSource: s + 1);
                    }
                }
            }
            else
            {
                for (ulong i = StartFrame, end = (ulong)StartFrame + outputDuration; i < end; i++)
                {
                    uint frame = (uint)i;
                    uint sourceFrame = resampling ? MapOutputToSourceFrame(frame) : frame;
                    ulong nextScheduledSource = i + 1 < end
                        ? (resampling ? MapOutputToSourceFrame((uint)(i + 1)) : i + 1)
                        : (ulong)StartFrame + Duration;
                    ScheduleSingleFrame(frame, sourceFrame, emitToComposer: true, nextScheduledSource: nextScheduledSource);
                }
            }
            Composer!.CompleteAsync(token).GetAwaiter().GetResult();
        }

        private IDisposable EnterComposerRuntime()
        {
            var runtime = effectRuntime.Enter();
            var project = ValueProviderFrameContext.PushProject(TotalProjectFrames > 0 ? TotalProjectFrames : AudioSamples?.TotalProjectFrames ?? Duration);
            var progress = EnterComposerProgress("Render composer");
            return new RenderInputLease(() => { progress.Dispose(); project.Dispose(); runtime.Dispose(); });
        }

        private IDisposable EnterComposerOutput()
        {
            if (EnableDeferredComposition) return EnterComposerProgress("Deferred video writer", true);
            var runtime = effectRuntime.Enter();
            var progress = EnterComposerProgress("Render output");
            return new RenderInputLease(() => { progress.Dispose(); runtime.Dispose(); });
        }

        private IDisposable EnterComposerProgress(string name, bool writing = false)
        {
            if (writing)
            {
                _renderTotalStopwatch.Start();
                ResetProgress(writing: true);
            }
            var tracker = new RenderThreadTracker(name, StartFrame, (ulong)StartFrame + OutputDuration, true)
            { ThreadId = Environment.CurrentManagedThreadId };
            threadProgress[tracker.ThreadId] = tracker;
            tracker.Start();
            return new RenderInputLease(() =>
            {
                tracker.Stop(writing || !EnableDeferredComposition
                    ? Composer?.WrittenFrames >= OutputDuration : Composer?.PreparedFrames >= OutputDuration);
                if (writing)
                {
                    _renderTotalStopwatch.Stop();
                    lock (progressGate) progressStopwatch.Stop();
                }
            });
        }

        private void OnFramePrepared(RenderComposerFrameProgress progress)
        {
            Interlocked.Increment(ref preparedFrames);
            if (!serialRendering || !running) CompleteThreadFrame(progress.FrameIndex);
            Interlocked.Add(ref compositeTicks, progress.CompositionElapsed.Ticks);
            if (EnableDeferredComposition) InvokeProgress();
        }

        private void OnFrameWritten(RenderComposerFrameProgress progress)
        {
            Interlocked.Increment(ref Finished);
            if (!serialRendering || !running) CompleteThreadFrame(progress.FrameIndex);
            if (!EnableDeferredComposition) Interlocked.Add(ref compositeTicks, progress.CompositionElapsed.Ticks);
            Interlocked.Add(ref writeTicks, progress.WriteElapsed.Ticks);
            TrackRenderElapsed(progress.Elapsed);
            Diagnostics?.RecordFrameWritten(progress);
            InvokeProgress();
            if (Finished >= OutputDuration) _renderTotalStopwatch.Stop();
        }

        private static void Subscribe(CachedClipFrame entry, Action<RenderClipContent?> submit)
        {
            lock (entry)
            {
                if (entry.Ready == 0)
                {
                    entry.Subscribers.Add(submit);
                    return;
                }
            }
            submit(entry.Content.Value);
        }

        private void QueueClipJobs(CachedClipFrame[] entries, CancellationToken token)
        {
            foreach (var entry in entries)
            {
                if (Volatile.Read(ref entry.Ready) != 0 || Interlocked.CompareExchange(ref entry.Queued, 1, 0) != 0) continue;
                var worker = clipWorkers[entry.Request.Clip.Id];
                StartClipWorker(worker, entry.Request.Frame, token);
                lock (cacheGate) entry.References++;
                try { worker.Jobs.Add(entry, token); }
                catch
                {
                    ReleaseFrame(entry);
                    throw;
                }
            }
        }

        private CachedClipFrame AcquireFrame(ClipRequest request, CancellationToken token, FrameHashContext context)
        {
            lock (cacheGate)
            {
                if (!frameCache.TryGetValue(request.Key, out var entry))
                {
                    entry = new(request, () =>
                    {
                        using var diagnosticScope = context.Diagnostics?.Enter(worker: true);
                        using var scope = context.Enter();
                        var content = RenderClip(request.Clip, request.Frame, token);
                        try
                        {
                            foreach (var id in ClipValuePassThrough.GetSourceClipIds(request.Clip))
                                if (id != request.Clip.Id && clipWorkers.TryGetValue(id, out var sourceWorker))
                                    RenderClip(sourceWorker.Clip, request.Frame, token)?.Picture.Dispose();
                            return content;
                        }
                        catch { content?.Picture.Dispose(); throw; }
                    });
                    frameCache.Add(request.Key, entry);
                }
                entry.References++;
                return entry;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
        private RenderClipContent? ReadContent(CachedClipFrame entry)
        {
            var content = entry.Content.Value;
            Action<RenderClipContent?>[] subscribers;
            lock (entry)
            {
                if (entry.Ready != 0) return content;
                entry.Ready = 1;
                Monitor.PulseAll(entry);
                subscribers = entry.Subscribers.ToArray();
                entry.Subscribers.Clear();
            }
            foreach (var submit in subscribers) submit(content);
            return content;
        }

        private static RenderClipContent? WaitContent(CachedClipFrame entry, CancellationToken token)
        {
            lock (entry)
            {
                while (entry.Ready == 0)
                {
                    token.ThrowIfCancellationRequested();
                    Monitor.Wait(entry, 50);
                }
                return entry.Content.Value;
            }
        }

        private static void WaitForRealtimeDeadline(long deadline, CancellationToken token)
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                long remaining = deadline - Stopwatch.GetTimestamp();
                if (remaining <= 0) return;
                double remainingMs = remaining * 1000d / Stopwatch.Frequency;
                if (remainingMs > 1d)
                {
                    token.WaitHandle.WaitOne((int)Math.Min(Math.Ceiling(remainingMs - 0.5d), 50d));
                    continue;
                }
                Thread.SpinWait(64);
            }
        }

        private void ReleaseFrame(CachedClipFrame entry)
        {
            IPicture? picture;
            lock (cacheGate)
            {
                if (--entry.References != 0) return;
                frameCache.Remove(entry.Request.Key);
                picture = entry.Content.IsValueCreated ? entry.Content.Value?.Picture : null;
            }
            try { picture?.Dispose(); }
            catch (Exception ex) { Log(ex, "Release cached clip frame", this); }
        }

        public IPicture RenderSpecificFrame(uint frameIndex) => RenderSpecificFrame(frameIndex, CancellationToken.None)
            ?? throw new InvalidOperationException("The frame is outside the render range.");

        public IPicture? RenderSpecificFrame(uint frameIndex, CancellationToken token)
        {
            if (DiagnosticRender || MaxThreads == 1)
            {
                lock (serialGate) return RenderSpecificFrameCore(frameIndex, token);
            }
            return RenderSpecificFrameCore(frameIndex, token);
        }

        private IPicture? RenderSpecificFrameCore(uint frameIndex, CancellationToken token)
        {
            if (frameIndex < StartFrame || (ulong)frameIndex >= (ulong)StartFrame + Duration) return null;
            lock (cacheGate)
            {
                ObjectDisposedException.ThrowIf(released, this);
                if (!prepared) return null;
                readers++;
            }
            var entries = new List<CachedClipFrame>();
            using var frameContext = new FrameHashContext(HashOptions, token, nodeCache, gpuSession) { Clips = Clips };
            using var hashScope = frameContext.Enter();
            using var effects = effectRuntime.Enter();
            var previousWorker = IRenderContext.WorkerState;
            var previousBuffer = IRenderContext.CurrentFrameBuffer;
            var previousContext = IRenderContext.Current;
            IRenderContext.ClearWorkerState();
            if (AutoSetupRenderContext) IRenderContext.Current = this;
            try
            {
                foreach (var request in GetFrameRequests(frameIndex))
                {
                    token.ThrowIfCancellationRequested();
                    EnsureClipDependencies(request.Clip, frameIndex, renderCancellation?.Token ?? token, urgent: true);
                    var entry = AcquireFrame(request, renderCancellation?.Token ?? token, frameContext);
                    entries.Add(entry);
                    ReadContent(entry);
                }
                return Composite(entries.Select(e => e.Content.Value), frameIndex, token);
            }
            finally
            {
                foreach (var entry in entries) ReleaseFrame(entry);
                IRenderContext.WorkerState = previousWorker;
                IRenderContext.CurrentFrameBuffer = previousBuffer;
                if (AutoSetupRenderContext) IRenderContext.Current = previousContext;
                lock (cacheGate)
                {
                    readers--;
                    Monitor.PulseAll(cacheGate);
                }
            }
        }

        private RenderClipContent? RenderClip(IClip clip, uint frameIndex, CancellationToken token)
        {
            if (clip is RenderOutputClip) return null;
            using var audio = EffectProcessing.OpenAudioFrame(AudioSamples, TotalProjectFrames > 0 ? TotalProjectFrames : AudioSamples?.TotalProjectFrames ?? Duration);
            using var diagnostic = RenderFrameDiagnostics.Current?.Measure($"Clip {clip.Name} ({clip.Id}), frame {frameIndex}", "Clip");
            EnsureClipDependencies(clip, frameIndex, token);
            if (FrameHashContext.Current is { } context && sharedClipFrames.Contains(clip.Id))
                return context.Evaluate((typeof(Renderer), clip.Id, frameIndex), () => RenderDeferredClip(clip, frameIndex, token),
                    c => c is null ? null : c with { Picture = DynamicEffectGraph.CopyPicture(c.Picture) }, c => c?.Picture.Dispose());
            return RenderDeferredClip(clip, frameIndex, token);
        }

        private IPicture ReadMaskBackdrop(IClip mask, uint frame, CancellationToken token)
        {
            var lower = new List<RenderClipContent?>();
            try
            {
                foreach (var clip in Clips.Where(c => (c.ContainsFrame(frame) || c.ExtendToWholeDraft && c.LayerIndex > SubTrackOffset)
                    && ClipLayerOrder.BottomToTop.Compare(c, mask) < 0).OrderBy(c => c, ClipLayerOrder.BottomToTop))
                    lower.Add(RenderClip(clip, frame, token));
                return Composite(lower, frame, token);
            }
            finally { foreach (var item in lower) item?.Picture.Dispose(); }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
        private RenderClipContent? RenderClipUncached(IClip clip, uint frameIndex, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            using var masks = MaskFrameContext.Open(Clips, frameIndex, TargetWidth, TargetHeight,
                ProjectRelativeWidth, ProjectRelativeHeight, _ppb, token, readBelow: mask => ReadMaskBackdrop(mask, frameIndex, token), forceNew: true);
            using var endpoints = ClipValuePassThrough.Open(Clips, frameIndex, TargetWidth, TargetHeight,
                ProjectRelativeWidth, ProjectRelativeHeight, _ppb, token, source =>
                {
                    var dependency = RenderClip(source, frameIndex, token);
                    dependency?.Picture.Dispose();
                });
            using var endpoint = ClipValueFrameContext.Current?.EnterClip(clip.Id, independent: true);
            using (RenderFrameDiagnostics.Current?.Measure("Clip argument bindings"))
            {
                clip = clipArgumentFrames.Get(clip, frameIndex);
                if (!ClipArgumentBinding.ShouldRender(clip)) return null;
            }
            using var context = ValueProviderFrameContext.PushFrame(frameIndex,
                Math.Clamp(((float)frameIndex - clip.StartFrame) / Math.Max(1u, clip.GetEffectiveDuration()), 0, 1), false, token);
            using var clipScope = ValueProviderFrameContext.PushClip(clip);
            string? contentKey = null;
            // Graphs and endpoints keep their own node snapshots; layout is always evaluated for the current clip.
            // Only frame-invariant clips may share one cache entry across frames; everything else stays uncached
            // so the node cache never accumulates per-frame pictures.
            if (EnableImmutableContentCache && clip is not MaskClip && !ClipValuePassThrough.HasEndpoints(clip)
                && !(clip.EffectsInstances ?? []).Any(e => e.Enabled && DynamicEffectBindings.IsGraphEffect(e))
                && !TransformProcessing.HasActiveTransform(clip, Clips, frameIndex)
                && FrameHashHelper.IsFrameInvariant(clip))
            {
                var identity = FrameHashHelper.GetClipHash(Clips, clip, frameIndex, HashOptions, token, true);
                if (identity.CanReuse)
                {
                    contentKey = "clip/" + FrameHashHelper.HashValue(new
                    {
                        identity.Hash,
                        Width = ResolveClipOutputWidth(clip, TargetWidth, ProjectRelativeWidth),
                        Height = ResolveClipOutputHeight(clip, TargetHeight, ProjectRelativeHeight),
                    });
                    if (nodeCache.TryRead(contentKey, out var saved) && saved is IPicture picture)
                        return ProcessClip(clip, picture, frameIndex, reusedPreview: true, token);
                }
            }
            IRenderContext.SetWorkerState(frameIndex, RenderWorkerStage.PreparingSource, Thread.CurrentThread.Name, clip);
            long sourceStarted = Stopwatch.GetTimestamp();
            IPicture frame = null!;
            bool reusedPreview;
            int width = ResolveClipOutputWidth(clip, TargetWidth, ProjectRelativeWidth);
            int height = ResolveClipOutputHeight(clip, TargetHeight, ProjectRelativeHeight);
            try
            {
                using var diagnostic = RenderFrameDiagnostics.Current?.Measure("Source read/decode, preview cache and resize");
                reusedPreview = TryLoadDynamicPreviewFrame(clip, frameIndex, _ppb, out frame);
                if (!reusedPreview)
                {
                    frame = ClipInitializationFailure.IsMarked(clip)
                        ? ClipInitializationFailure.CreateFallbackFrame(width, height, _ppb, clip.ExtraData)
                        : ReadPreviewCachedSource(clip, frameIndex, width, height, token);
                    if (!frame.CanBeDisposed) frame = DynamicEffectGraph.CopyPicture(frame);
                    if (frame.Width != width || frame.Height != height)
                        frame = ReplaceFrame(frame, Resize(frame, width, height, true));
                }
            }
            catch (Exception ex) when (UseClipInitializationFallback && ex is not OperationCanceledException)
            {
                frame?.Dispose();
                ClipInitializationFailure.Mark(clip, "SourceReading", ex);
                Log(ex, $"Read preview source for clip {clip.Id}; using checkerboard fallback", this);
                frame = ClipInitializationFailure.CreateFallbackFrame(width, height, _ppb, clip.ExtraData);
                reusedPreview = false;
            }
            catch
            {
                frame?.Dispose();
                throw;
            }
            finally
            {
                Interlocked.Add(ref sourceTicks, Stopwatch.GetElapsedTime(sourceStarted).Ticks);
                Interlocked.Increment(ref sourceReadCount);
            }
            var result = ProcessClip(clip, frame, frameIndex, reusedPreview, token);
            try
            {
                if (contentKey is not null && !ClipInitializationFailure.IsMarked(clip)) nodeCache.Write(contentKey, result.Picture);
                return result;
            }
            catch { result.Picture.Dispose(); throw; }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
        private ClipRequest CreateRequest(IClip clip, uint frame)
            => new(clip, frame, new(clip.Id, frame, TargetWidth, TargetHeight, _ppb, UseHDR,
                SDRClipsBrightnessInHDRMode, MaximumHDRBrightness));

        [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
        private ClipRequest[] GetFrameRequests(uint frame) => orderedClips
            .Where(c => c is not RenderOutputClip && frame >= clipWorkers[c.Id].FirstFrame && frame < clipWorkers[c.Id].EndFrame)
            .Select(c => CreateRequest(c, frame)).ToArray();

        [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
        private long EstimateClipBytes(IClip clip) => RenderMemoryBudget.EstimateClipBytes(
            Math.Max(TargetWidth, ResolveClipOutputWidth(clip, TargetWidth, ProjectRelativeWidth)),
            Math.Max(TargetHeight, ResolveClipOutputHeight(clip, TargetHeight, ProjectRelativeHeight)));

        [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
        private IPicture ResizeForEffectIfNeeded(IPicture frame, IEffect effect, int width, int height, bool preserveAspect)
        {
            if (!ProcessEffectFromCanvas || !effect.CanProcessFromCanvas || width <= 0 || height <= 0 || frame.Width == width && frame.Height == height)
                return frame;
            var result = Resize(frame, width, height, preserveAspect);
            IRenderContext.CurrentFrameBuffer = result;
            return ReplaceFrame(frame, result);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
        private static IPicture Resize(IPicture frame, int width, int height, bool preserveAspect)
            => EffectPictureProcessing.Resize(frame, width, height, preserveAspect);

        [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
        private IPicture ReadPreviewCachedSource(IClip clip, uint frame, int width, int height, CancellationToken token)
        {
            using var cache = ReuseDynamicPreviewCache && !string.IsNullOrWhiteSpace(DynamicPreviewCacheProjectRoot)
                ? new PreviewFrameCache(id => Path.Combine(ProjectCachePaths.GetRoot(DynamicPreviewCacheProjectRoot), "thumbs", "perClip", id.ToString(), "dynamic"),
                    frame, TargetWidth, TargetHeight, ProjectRelativeWidth, ProjectRelativeHeight,
                    _ppb == IPicture.PicturePixelMode.Float16Picture, false, token, readOnly: true) : null;
            return VideoClipRotation.ReadFrame(clip, clip.GetRelativeFrameIndex(frame) ?? clip.Duration, width, height, _ppb);
        }

        private bool TryLoadDynamicPreviewFrame(IClip clip, uint frameIndex, IPicture.PicturePixelMode ppb, out IPicture frame)
        {
            frame = null!;
            if (!ReuseDynamicPreviewCache || string.IsNullOrWhiteSpace(DynamicPreviewCacheProjectRoot))
                return false;
            if (UseHDR || clip is MaskClip || PreviewRenderComposer.RequiresBackdrop(clip) || VideoClipRotation.GetAngle(clip) != 0
                || clip.EffectsInstances?.Any(e => e.Enabled && e is (IClipPositionProvider or IContinuousClipPositionProvider or IRenderEffectPipeline or NativeDynamicEffectGraph or FullDynamicVectorPipeline)) == true)
                return false;
            if (EncodeAndDecode.RemoteRpcVideoSource.IsExternalPath(clip.FilePath)) return false;
            if (TransformProcessing.HasActiveTransform(clip, Clips, frameIndex)) return false;

            var directory = Path.Combine(ProjectCachePaths.GetRoot(DynamicPreviewCacheProjectRoot), "thumbs", "perClip", clip.Id.ToString(), "dynamic");
            if (!Directory.Exists(directory)) return false;

            var hashClip = _dynamicPreviewHashClips.FirstOrDefault(c => c.Id == clip.Id) ?? clip;
            var identity = FrameHashHelper.GetClipOutputHash(_dynamicPreviewHashClips, hashClip, frameIndex,
                HashOptions with { AutoCenter = false });
            if (!identity.CanReuse) return false;
            var hash = identity.Hash;
            var format = "vfdfp16";
            var expectedWidth = ResolveClipOutputWidth(clip, TargetWidth, ProjectRelativeWidth);
            var expectedHeight = ResolveClipOutputHeight(clip, TargetHeight, ProjectRelativeHeight);
            try
            {
                var files = _dynamicPreviewFiles.GetOrAdd(clip.Id, _ => IndexDynamicPreviewFiles(directory));
                if (!files.TryGetValue($"{hash}_{format}", out var matches)) return false;
                foreach (var candidate in matches)
                {
                    if (candidate.ProjectWidth != (DynamicPreviewCacheProjectWidth > 0 ? DynamicPreviewCacheProjectWidth : ProjectRelativeWidth)
                        || candidate.ProjectHeight != (DynamicPreviewCacheProjectHeight > 0 ? DynamicPreviewCacheProjectHeight : ProjectRelativeHeight)
                        || candidate.CanvasWidth != TargetWidth || candidate.CanvasHeight != TargetHeight)
                        continue;
                    try
                    {
                        using var stream = new FileStream(candidate.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                        if (!Drawing.Base.PictureExtensions.SharedVfdPictureDecoder.TryLoad(stream, out IPicture? loaded)
                            || loaded is null)
                            continue;
                        if (loaded.BitPerPixel != ppb || loaded.Width != expectedWidth || loaded.Height != expectedHeight)
                        {
                            loaded.Dispose();
                            continue;
                        }
                        frame = loaded;
                        LogDiagnostic($"[Render] Reused dynamic preview for clip {clip.Id}, frame {frameIndex}: {candidate.Path}");
                        return true;
                    }
                    catch (Exception ex)
                    {
                        Log(ex, $"Reading dynamic preview for clip {clip.Id}, frame {frameIndex}", this);
                    }
                }
            }
            catch (Exception ex)
            {
                Log(ex, $"Finding dynamic preview for clip {clip.Id}, frame {frameIndex}", this);
            }
            return false;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
        private Dictionary<string, List<(string Path, int ProjectWidth, int ProjectHeight, int CanvasWidth, int CanvasHeight)>> IndexDynamicPreviewFiles(string directory)
        {
            var files = new Dictionary<string, List<(string Path, int ProjectWidth, int ProjectHeight, int CanvasWidth, int CanvasHeight)>>(StringComparer.Ordinal);
            const string prefix = $"dynamic_{RenderBackendService.ClipPreviewCacheVersion}_";
            foreach (var path in Directory.EnumerateFiles(directory, $"{prefix}*.vfd"))
            {
                var name = Path.GetFileNameWithoutExtension(path);
                if (!name.StartsWith(prefix, StringComparison.Ordinal)) continue;
                var suffix = name[prefix.Length..];
                if (suffix.StartsWith("before-layout_", StringComparison.Ordinal)) suffix = suffix["before-layout_".Length..];
                var parts = suffix.Split('_');
                if (parts.Length != 4 || (parts[3] != "vfd8" && parts[3] != "vfd16")
                    || !TryParsePreviewSize(parts[1], out var projectWidth, out var projectHeight)
                    || !TryParsePreviewSize(parts[2], out var canvasWidth, out var canvasHeight))
                    continue;
                var key = $"{parts[0]}_{parts[3]}";
                if (!files.TryGetValue(key, out var group)) files[key] = group = new();
                group.Add((path, projectWidth, projectHeight, canvasWidth, canvasHeight));
            }
            return files;
        }

        private FrameHashOptions HashOptions => preparedHashOptions ?? new()
        {
            Width = TargetWidth,
            Height = TargetHeight,
            ProjectWidth = ProjectRelativeWidth,
            ProjectHeight = ProjectRelativeHeight,
            FrameRate = builder?.Writer.FramePerSecond ?? FrameRate,
            PixelMode = _ppb,
            Hdr = UseHDR,
            SdrBrightness = SDRClipsBrightnessInHDRMode,
            PeakBrightness = MaximumHDRBrightness,
            ProcessFromCanvas = ProcessEffectFromCanvas,
            AutoCenter = AutoCenterImplicitClip,
        };


        private static bool TryParsePreviewSize(string value, out int width, out int height)
        {
            width = height = 0;
            var separator = value.IndexOf('x');
            return separator > 0 && int.TryParse(value.AsSpan(0, separator), out width)
                && int.TryParse(value.AsSpan(separator + 1), out height)
                && width > 0 && height > 0;
        }

        private static int ResolveClipOutputWidth(IClip clip, int fallbackWidth, int projectRelativeWidth)
        {
            if (clip.TargetWidth > 0)
            {
                return ScaleDimensionToTarget(clip.TargetWidth, projectRelativeWidth, fallbackWidth);
            }

            return Math.Max(1, fallbackWidth);
        }

        private static int ResolveClipOutputHeight(IClip clip, int fallbackHeight, int projectRelativeHeight)
        {
            if (clip.TargetHeight > 0)
            {
                return ScaleDimensionToTarget(clip.TargetHeight, projectRelativeHeight, fallbackHeight);
            }

            return Math.Max(1, fallbackHeight);
        }

        private static int ScaleDimensionToTarget(int value, int relativeValue, int targetValue)
        {
            if (value <= 0)
            {
                return 0;
            }

            if (relativeValue > 0 && targetValue > 0 && relativeValue != targetValue)
            {
                return Math.Max(1, (int)Math.Round((double)value * targetValue / relativeValue, MidpointRounding.AwayFromZero));
            }

            return Math.Max(1, value);
        }

        private static bool IsLegacyInternalLayoutEffect(IEffect effect)
        {
            if (string.Equals(effect.Name, "__Internal_Place__", StringComparison.Ordinal)
                || string.Equals(effect.Name, "__Internal_Resize__", StringComparison.Ordinal))
            {
                return true;
            }

            if (string.IsNullOrWhiteSpace(effect.Name)
                && (string.Equals(effect.TypeName, "Place", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(effect.TypeName, "Resize", StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }

            return false;
        }

        #endregion

        #endregion

        #region deferred/incremental rendering
        private int preparedFrames;
        private readonly ConcurrentDictionary<(Guid Clip, uint Frame), FrameHashResult> deferredClipHashes = new();
        private readonly ConcurrentDictionary<uint, FrameHashResult> deferredFrameHashes = new();

        public void CleanupCreatedDeferredCache() => (Composer as DeferredRenderComposer)?.CleanupCreatedCache();

        private void InitializeDeferredCache(CancellationToken token)
        {
            using var effects = effectRuntime.Enter();
            token.ThrowIfCancellationRequested();
            foreach (var worker in clipWorkers.Values)
            {
                token.ThrowIfCancellationRequested();
                _ = worker.Initialization.Value;
            }
            uint outputDuration = OutputDuration;
            bool resampling = IsFrameRateResampling;
            long totalHashes = outputDuration + clipWorkers.Values.Sum(w => Math.Max(0L, (long)w.EndFrame - w.FirstFrame));
            long completedHashes = 0;
            int hashThreads = MaxHashThreads;
            var progressTimer = Stopwatch.StartNew();
            OnHashPreparationProgressChanged?.Invoke(0, totalHashes);
            Log($"[Render] Preparing {totalHashes} deferred hashes for {outputDuration} frames with {hashThreads} workers.");
            void ReportHashProgress()
            {
                lock (progressTimer)
                {
                    completedHashes++;
                    if (completedHashes != totalHashes && progressTimer.ElapsedMilliseconds < 100) return;
                    OnHashPreparationProgressChanged?.Invoke(completedHashes, totalHashes);
                    progressTimer.Restart();
                }
            }
            FrameHashResult PrepareHash(FrameHashResult identity) => identity.CanReuse
                ? identity with { Hash = FrameHashHelper.HashValue(new { identity.Hash, EnableEffectAutoRetry, ReuseDynamicPreviewCache }) }
                : identity;
            Parallel.For((long)StartFrame, (long)StartFrame + outputDuration, new ParallelOptions
            {
                MaxDegreeOfParallelism = hashThreads,
                CancellationToken = token,
                TaskScheduler = TaskScheduler.Default,
            }, i =>
            {
                uint frame = (uint)i;
                uint sourceFrame = resampling ? MapOutputToSourceFrame(frame) : frame;
                token.ThrowIfCancellationRequested();
                deferredFrameHashes[frame] = PrepareHash(FrameHashHelper.GetFrameHash(Clips, sourceFrame, HashOptions, token));
                ReportHashProgress();
                foreach (var clip in orderedClips.Where(c => sourceFrame >= clipWorkers[c.Id].FirstFrame && sourceFrame < clipWorkers[c.Id].EndFrame))
                {
                    deferredClipHashes[(clip.Id, sourceFrame)] = PrepareHash(FrameHashHelper.GetClipOutputHash(Clips, clip, sourceFrame, HashOptions, token));
                    ReportHashProgress();
                }
            });
            string? signature = null;
            if (!string.IsNullOrWhiteSpace(RenderResumeSignature) && !string.IsNullOrWhiteSpace(DynamicPreviewCacheProjectRoot)
                && !Clips.Any(c => c is VideoClip { Decoder: EncodeAndDecode.HttpDecoderContext } || (Uri.TryCreate(c.FilePath, UriKind.Absolute, out var uri) && !uri.IsFile)))
            {
                signature = FrameHashHelper.HashValue(new
                {
                    DeferredRenderCache.Version,
                    State = RenderResumeSignature,
                    StartFrame,
                    Duration,
                    Options = HashOptions,
                    EnableEffectAutoRetry,
                    Clips = Clips.Select(c => new
                    {
                        c.Id,
                        Source = FrameHashHelper.SourceFingerprint(c.FilePath),
                        Font = c is TextClip text ? FrameHashHelper.SourceFingerprint(text.FontPath) : null,
                    }).ToArray(),
                    Modules = Clips.Select(c => c.GetType().Module.ModuleVersionId)
                        .Concat(Clips.SelectMany(c => c.EffectsInstances ?? []).Select(e => e.GetType().Module.ModuleVersionId))
                        .Concat(Clips.SelectMany(c => c.EffectProvidersInstances ?? []).Select(p => p.GetType().Module.ModuleVersionId))
                        .Concat(PluginManager.LoadedPlugins.Values.Select(p => p.GetType().Module.ModuleVersionId))
                        .Append(typeof(Renderer).Module.ModuleVersionId).Append(typeof(Picture8bpp).Module.ModuleVersionId)
                        .Distinct().OrderBy(x => x).ToArray(),
                    ForcedImplementation = EffectHelper.ForcePreferToType,
                    DefaultImplementations = EffectHelper.DefaultImplementsType,
                    PreferredPlugins = IPluginBase.EffectImplementations.PreferredPlugins
                        .OrderBy(p => p.Key.TypeName, StringComparer.Ordinal).ThenBy(p => p.Key.ImplementType)
                        .Select(p => new { p.Key, p.Value }).ToArray(),
                    ApproximateMixture = ClassicOverlayMixture.EnableApproximatePath,
                    AntiAlias = IVectorContentClip.GlobalDefaultAntiAliasMode,
                    ExternalSources = ProjectExternalSourceRuntime.Current.CacheToken,
                });
            }
            if (ResumeInterruptedRender && signature is null)
                Log("[Render] Using an isolated deferred job because a stable project/source signature is unavailable.");
            ((DeferredRenderComposer)Composer!).InitializeCache(DynamicPreviewCacheProjectRoot, signature,
                ResumeInterruptedRender, VfdEncoder, deferredClipHashes, deferredFrameHashes, token);
        }

        private RenderClipContent? RenderDeferredClip(IClip clip, uint frame, CancellationToken token)
        {
            if (Composer is not DeferredRenderComposer deferred || !deferredClipHashes.TryGetValue((clip.Id, frame), out var identity))
                return RenderClipUncached(clip, frame, token);
            bool reusable = identity.CanReuse && !ClipValuePassThrough.HasEndpoints(clip);
            if (reusable && deferred.TryReadClip(clip, identity, token, out var info, out var picture))
            {
                try
                {
                    var frameClip = clipArgumentFrames.Get(clip, frame);
                    return picture is null ? null : new(frameClip, picture, info.Position, info.PreserveAspect,
                        info.IsCanvas, info.CenterImplicit);
                }
                catch { picture?.Dispose(); throw; }
            }
            var content = RenderClipUncached(clip, frame, token);
            try
            {
                deferred.WriteClip(clip, frame, identity, content, reusable && !ClipInitializationFailure.IsMarked(clip)
                    && !clipWorkers[clip.Id].Dependencies.Any(ClipInitializationFailure.IsMarked), token);
                return content;
            }
            catch { content?.Picture.Dispose(); throw; }
        }
        #endregion

        #region misc

        private void ResetProgress(bool writing = false)
        {
            lock (progressGate)
            {
                writingDeferredVideo = writing;
                progressSamples.Clear();
                progressSample = default;
                lastProgressReport = TimeSpan.Zero;
                progressStopwatch.Restart();
            }
        }

        private int ProgressFinished => EnableDeferredComposition && !writingDeferredVideo
            ? Volatile.Read(ref preparedFrames) : Volatile.Read(ref Finished);

        private double CalculateCurrentFps()
        {
            var elapsed = progressStopwatch.Elapsed;
            while (progressSamples.TryPeek(out var sample) && elapsed - sample.Elapsed >= TimeSpan.FromSeconds(5))
                progressSample = progressSamples.Dequeue();
            double seconds = (elapsed - progressSample.Elapsed).TotalSeconds;
            return seconds > 0 ? Math.Max(0, ProgressFinished - progressSample.Finished) / seconds : 0;
        }

        private TimeSpan CalculateEstimatedRemaining(double fps)
        {
            double remaining = OutputDuration - (double)ProgressFinished;
            // Until encoding starts, its throughput is unknown; use preparation speed as an initial estimate.
            if (EnableDeferredComposition && !writingDeferredVideo)
                remaining += OutputDuration - (double)Volatile.Read(ref Finished);
            return GetEstimatedRemaining(remaining, fps);
        }

        private void InvokeProgress()
        {
            uint outputDuration = OutputDuration;
            int finished;
            double prog;
            TimeSpan eta;
            lock (progressGate)
            {
                int completed = ProgressFinished;
                if (completed >= outputDuration) progressStopwatch.Stop();
                var elapsed = progressStopwatch.Elapsed;
                progressSamples.Enqueue((elapsed, completed));
                double fps = CalculateCurrentFps();
                if (completed < outputDuration && elapsed - lastProgressReport < TimeSpan.FromMilliseconds(250)) return;
                lastProgressReport = elapsed;
                finished = Volatile.Read(ref Finished);
                prog = Progress;
                eta = CalculateEstimatedRemaining(fps);
            }
            OnProgressChanged?.Invoke(prog, eta);
            uint projectFrames = TotalProjectFrames > 0 ? TotalProjectFrames : AudioSamples?.TotalProjectFrames ?? outputDuration;
            double globalProgress = projectFrames > 0
                ? Math.Clamp((CompletedFramesBeforeChunk + prog * outputDuration) / projectFrames, 0, 1)
                : prog;
            OnChunkProgressChanged?.Invoke(new ChunkRenderProgress(
                ChunkIndex,
                Math.Max(1, ChunkCount),
                finished,
                outputDuration,
                prog,
                globalProgress,
                eta));
        }

        internal static TimeSpan GetEstimatedRemaining(double remainingFrames, double fps)
        {
            if (remainingFrames <= 0 || fps <= 0 || !double.IsFinite(fps)) return TimeSpan.Zero;
            double ticks = remainingFrames / fps * TimeSpan.TicksPerSecond;
            return ticks >= long.MaxValue ? TimeSpan.MaxValue : TimeSpan.FromTicks((long)ticks);
        }

        internal RenderDiagnosticRuntimeSample CaptureDiagnosticSample()
        {
            int cached;
            lock (cacheGate) cached = frameCache.Count;
            return new RenderDiagnosticRuntimeSample(
                Finished: Volatile.Read(ref Finished),
                Duration: Duration,
                StartFrame: StartFrame,
                Progress: Progress,
                CurrentFps: CurrentFps,
                EstimatedRemaining: EstimatedRemaining,
                BufferedBytes: Composer?.BufferedBytes ?? 0,
                CachedClips: cached,
                ActiveWorkers: Volatile.Read(ref ThreadWorking),
                AliveWorkers: Volatile.Read(ref liveWorkers),
                WorkerLimit: workerLimit,
                SerialRendering: serialRendering,
                DeferredComposition: EnableDeferredComposition,
                WorkingSetBytes: Environment.WorkingSet,
                GcHeapBytes: GC.GetTotalMemory(false),
                Gen0: GC.CollectionCount(0),
                Gen1: GC.CollectionCount(1),
                Gen2: GC.CollectionCount(2));
        }

        public string GetRendererStatusInfo(bool includeQueueAndWriterStats = true)
        {
            int cached;
            lock (cacheGate) cached = frameCache.Count;
            return $"Finished {CurrentFinished}/{OutputDuration} ({Progress:p2}), ETA: {EstimatedRemaining}, {CurrentFps:n2} FPS, " +
                (serialRendering ? $"serial render threads: {Volatile.Read(ref ThreadWorking)}/1, "
                    : $"workers: {Volatile.Read(ref ThreadWorking)} running, {Volatile.Read(ref liveWorkers)} alive, {(AllowWorkerOversubscription ? "soft limit" : "limit")}: {workerLimit}, ") +
                $"cached clips: {cached}, estimated buffers: {(Composer?.BufferedBytes ?? 0) / 1024 / 1024} MiB, " +
                $"written: {builder?.WrittenFramesCount ?? 0}, memory: {Environment.WorkingSet / 1024 / 1024:n0} MB, " +
                $"prepare: {GetAverageElapsed(_prepareElapsedTicksTotal, _prepareElapsedCount)}, " +
                $"render: {GetAverageElapsed(_renderElapsedTicksTotal, _renderElapsedCount)}, 1% low: {OnePercentLowFps:n1} FPS. {GetPipelineTimingInfo()}";
        }

        public string GetPipelineTimingInfo()
        {
            double Average(long ticks, int count) => TimeSpan.FromTicks(ticks).TotalMilliseconds / Math.Max(1, count);
            int frames = Volatile.Read(ref Finished);
            return $"Source: {Average(Interlocked.Read(ref sourceTicks), Volatile.Read(ref sourceReadCount)):n1} ms/clip, " +
                $"effects: {Average(Interlocked.Read(ref effectTicks), Volatile.Read(ref effectProcessCount)):n1} ms/clip, " +
                $"wait: {Average(Interlocked.Read(ref waitTicks), frames):n1} ms/frame, " +
                $"compose: {Average(Interlocked.Read(ref compositeTicks), frames):n1} ms/frame, " +
                $"write: {Average(Interlocked.Read(ref writeTicks), frames):n1} ms/frame; {nodeCache.GetStatusInfo()}; {gpuSession.GetStatistics()}.";
        }

        private void TrackRenderElapsed(TimeSpan elapsed)
        {
            EachElapsed.Add(elapsed);
            Interlocked.Add(ref _renderElapsedTicksTotal, elapsed.Ticks);
            Interlocked.Increment(ref _renderElapsedCount);
        }

        /// <summary>
        /// Records a per-frame prepare elapsed time. See <see cref="TrackRenderElapsed"/>.
        /// </summary>
        private void TrackPrepareElapsed(TimeSpan elapsed)
        {
            EachElapsedForPreparing.Add(elapsed);
            Interlocked.Add(ref _prepareElapsedTicksTotal, elapsed.Ticks);
            Interlocked.Increment(ref _prepareElapsedCount);
        }

        private static TimeSpan GetAverageElapsed(long totalTicks, int count)
            => count > 0 ? new TimeSpan(totalTicks / count) : TimeSpan.Zero;

        /// <summary>
        /// 计算低百分位帧耗时：对 <see cref="EachElapsed"/> 中所有帧渲染耗时排序，
        /// 取最慢的 <paramref name="fraction"/> 比例帧的平均值。
        /// 例如 fraction=0.01 得到 1% low 帧耗时，fraction=0.001 得到 0.1% low。
        /// 返回 <see cref="TimeSpan.Zero"/> 表示尚无数据。
        /// </summary>
        /// <param name="fraction">要平均的最慢帧比例，如 0.01 表示最慢 1%。</param>
        public TimeSpan ComputeLowPercentileFrameTime(double fraction)
        {
            if (EachElapsed.IsEmpty) return TimeSpan.Zero;

            var sorted = EachElapsed.OrderBy(ts => ts.Ticks).ToArray();
            int count = Math.Max(1, (int)(sorted.Length * fraction));
            long totalTicks = 0;
            for (int i = sorted.Length - count; i < sorted.Length; i++)
                totalTicks += sorted[i].Ticks;
            return new TimeSpan(totalTicks / count);
        }

        public void ClearCaches()
        {
            lock (cacheGate)
            {
                foreach (var entry in frameCache.Values.Where(e => e.References == 0).ToArray())
                {
                    frameCache.Remove(entry.Request.Key);
                    if (entry.Content.IsValueCreated) entry.Content.Value?.Picture.Dispose();
                }
            }
        }

        private void ReleaseResources()
        {
            if (renderSettingsSnapshot)
            {
                renderSettingsSnapshot = false;
                DynamicEffectCalculation.EndRenderSettings();
            }
            deferredClipHashes.Clear();
            deferredFrameHashes.Clear();
            IPicture[] pictures;
            lock (cacheGate)
            {
                pictures = frameCache.Values.Where(e => e.Content.IsValueCreated).Select(e => e.Content.Value?.Picture).OfType<IPicture>().ToArray();
                frameCache.Clear();
            }
            foreach (var picture in pictures)
            {
                try { picture.Dispose(); }
                catch (Exception ex) { Log(ex, "Release cached clip frame", this); }
            }
            clipArgumentFrames.Clear();
            orderedClips = [];
            renderOutputClips = [];
            sharedClipFrames = [];
            _dynamicPreviewFiles.Clear();
            if (ClipSession is null)
                foreach (var clip in Clips ?? [])
                {
                    if (clip is RenderOutputClip) continue;
                    try { EffectHelper.ReleaseClipEffects(clip); }
                    catch (Exception ex) { Log(ex, $"Release render effects for clip {clip.Id}", this); }
                }
            EffectCache.Clear();
            PipelineCache.Clear();
            try { BlankFrame?.Dispose(true); }
            catch (Exception ex) { Log(ex, "Release render canvas", this); }
            nodeCache.Dispose();
            foreach (var context in pendingHashContexts.Values) context.Dispose();
            pendingHashContexts.Clear();
            foreach (var worker in clipWorkers.Values)
            {
                worker.Jobs.Dispose();
                worker.Initialized.Dispose();
            }
            clipWorkers.Clear();
            endpointWorkers = [];
            gpuSession.Dispose();
            try { effectRuntime.Dispose(); }
            catch (Exception ex) { Log(ex, "Release render runtime", this); }
        }

        private (int[]? Mask, string? Description) ResolveWorkerThreadAffinityTargetCores()
        {
            if (WorkerCPUCoreIndexs is { Length: > 0 })
            {
                try
                {
                    var cpuIndexes = WorkerCPUCoreIndexs.Distinct().OrderBy(x => x).ToArray();
                    return (cpuIndexes, $"manual CPU cores: {string.Join(", ", cpuIndexes)}");
                }
                catch (Exception ex)
                {
                    Log($"[Renderer] Failed to resolve manual worker affinity: {ex.Message}", "warn");
                    return (null, null);
                }
            }

            if (!EnableThreadAffinity)
            {
                return (null, null);
            }

            try
            {
                var core = ThreadAffinityHelper.GetCpuCoreGroups()
                    .OrderBy(c => (c.Capacity ?? 0) + (c.EfficiencyClass ?? 0))
                    .LastOrDefault();

                if (core?.CpuIndexes is not { Count: > 0 })
                {
                    return (null, null);
                }

                var cores = core.CpuIndexes.ToArray();
                return (cores, $"auto-selected CPU cores: {string.Join(", ", cores)}");
            }
            catch (Exception ex)
            {
                Log($"[Renderer] Failed to resolve automatic worker affinity: {ex.Message}", "warn");
                return (null, null);
            }
        }
        #endregion

    }

    #region enums
    public enum RenderThreadState { Paused, Working, Completed, Stopped }

    public readonly record struct RenderThreadProgress(
        int ThreadId,
        string Name,
        bool IsCompositor,
        RenderThreadState State,
        uint? CurrentFrame,
        double Progress,
        long CompletedFrames,
        double FramesPerSecond);

    public readonly record struct ChunkRenderProgress(
        int ChunkIndex,
        int ChunkCount,
        int FinishedFrames,
        uint ChunkFrames,
        double ChunkProgress,
        double GlobalProgress,
        TimeSpan EstimatedRemaining);

    internal static class RenderMemoryBudget
    {
        public static long DefaultBytes => Math.Clamp(GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / 3,
            128L * 1024 * 1024, 1024L * 1024 * 1024);

        // Allow for the picture, dependency snapshots and temporary float channels.
        public static long EstimateClipBytes(int width, int height) => checked((long)width * height * 64);

        public static int LimitWorkers(int requested, long clipBytes, long budget)
            => (int)Math.Clamp(budget / Math.Max(1, clipBytes), 1, Math.Max(1, requested));
    }
    #endregion

    #region RenderClipSession
    public sealed class RenderClipSession : IDisposable
    {
        private readonly HashSet<Guid> preparedEffects = new();
        private readonly ConcurrentDictionary<Guid, byte> initializedClips = new();
        private readonly bool ownsClips;
        private bool disposed;

        public RenderClipSession(IClip[] clips, bool ownsClips = true)
        {
            Clips = clips ?? throw new ArgumentNullException(nameof(clips));
            this.ownsClips = ownsClips;
            if (ownsClips) Log($"[Render] Reusing {Clips.Length} clips across chunks.");
        }

        public IClip[] Clips { get; }

        internal void PrepareEffects(IClip clip)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (preparedEffects.Contains(clip.Id)) return;
            EffectHelper.ResolveClipEffects(clip);
            preparedEffects.Add(clip.Id);
        }

        internal bool IsInitialized(IClip clip) => initializedClips.ContainsKey(clip.Id) && !ClipInitializationFailure.IsMarked(clip);
        internal void MarkInitialized(IClip clip) => initializedClips.TryAdd(clip.Id, 0);
        internal void UsePreparedClip(IClip clip)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            preparedEffects.Add(clip.Id);
            if (!ClipInitializationFailure.IsMarked(clip)) MarkInitialized(clip);
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            if (!ownsClips) return;
            foreach (var clip in Clips)
            {
                try { EffectHelper.ReleaseClipEffects(clip); }
                catch (Exception ex) { Log(ex, $"Release render effects for clip {clip.Id}", nameof(RenderClipSession)); }
                try { clip.Dispose(); }
                catch (Exception ex) { Log(ex, $"Release clip {clip.Id}", nameof(RenderClipSession)); }
            }
        }
    }

    #endregion
}
