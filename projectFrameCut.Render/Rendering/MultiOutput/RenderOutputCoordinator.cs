using projectFrameCut.Drawing.Base;
using projectFrameCut.Drawing.Base.ReadWriteConvert;
using projectFrameCut.Render.ClipsAndTracks;
using projectFrameCut.Render.Compose;
using projectFrameCut.Render.Contracts;
using projectFrameCut.Render.Effect;
using projectFrameCut.Render.RenderAPIBase.ClipAndTrack;
using projectFrameCut.Render.RenderAPIBase.Context;
using projectFrameCut.Render.RenderAPIBase.EffectAndMixture;

namespace projectFrameCut.Render.Rendering;

internal sealed record RenderOutputRenderOptions(
    uint StartFrame,
    uint Duration,
    uint TotalProjectFrames,
    int TargetWidth,
    int TargetHeight,
    string BaseDirectory,
    string CaptureDirectory,
    string TempDirectory,
    string? MainOutputPath,
    int FrameRate,
    string Encoder,
    string PixelFormat,
    bool UseHdr,
    AudioSampleSource? AudioSamples,
    IPictureEncoder CaptureEncoder,
    bool UseDiskCapture,
    bool KeepCaptures,
    RenderOutputWriterContext? WriterContext,
    IReadOnlyDictionary<Guid, RenderOutputRequest>? Overrides = null,
    Func<RenderOutputTarget, IRenderOutputSink>? SinkFactory = null,
    Func<IDisposable>? EnterRuntime = null);

internal sealed record RenderOutputWriterContext(IRenderContext? RenderContext);

/// <summary>
/// Captures the composition below render-output markers and turns them into independent videos.
/// Captures are taken during composition; gates, Composition effects, audio and encoding run later
/// in timeline order, so out-of-order and deferred composition are supported.
/// </summary>
internal sealed class RenderOutputCoordinator : IRenderOutputHost, IDisposable
{
    private sealed class OutputRuntime
    {
        public required Guid OutputId { get; init; }
        public required RenderOutputSettings Settings { get; init; }
        public required RenderOutputTarget Target { get; init; }
        public required IRenderOutputSink Sink { get; init; }
        public required IReadOnlyList<RenderOutputClip> Markers { get; init; }
        public required Dictionary<Guid, int> OrderByMarker { get; init; }
    }

    private readonly RenderOutputRenderOptions options;
    private readonly RenderOutputCaptureStore captures;
    private readonly List<OutputRuntime> outputs = [];
    private readonly Dictionary<Guid, OutputRuntime> outputByMarker = [];
    private readonly Dictionary<Guid, RenderOutputClip> markerById = [];
    private readonly HashSet<uint> composedFrames = [];
    private readonly object gate = new();
    private readonly EffectRuntimeContext effectRuntime = new();
    private uint nextFlushFrame;
    private bool completed;
    private bool aborted;

    public RenderOutputCoordinator(IReadOnlyList<IClip> orderedClips, RenderOutputRenderOptions renderOptions)
    {
        options = renderOptions;
        nextFlushFrame = renderOptions.StartFrame;
        captures = new RenderOutputCaptureStore();
        if (renderOptions.UseDiskCapture)
            captures.UseDiskDirectory(renderOptions.CaptureDirectory, renderOptions.CaptureEncoder);
        try { BuildOutputs(orderedClips); }
        catch
        {
            foreach (var output in outputs) output.Sink.Abort();
            captures.Dispose();
            effectRuntime.Dispose();
            throw;
        }
    }

    public bool IsEnabled
    {
        get { lock (gate) return outputs.Count > 0; }
    }

    internal void UseDeferredCapture(string captureDirectory, IPictureEncoder encoder)
    {
        lock (gate)
        {
            if (aborted || completed) throw new InvalidOperationException("Render outputs are already finished.");
            captures.UseDiskDirectory(captureDirectory, encoder);
        }
    }

    public bool Contains(Guid markerId)
    {
        lock (gate)
            return !aborted && outputByMarker.TryGetValue(markerId, out var output) && output.Settings.Enabled
                && markerById.TryGetValue(markerId, out var marker) && marker.Settings.Enabled;
    }

    private void BuildOutputs(IReadOnlyList<IClip> orderedClips)
    {
        var orderedMarkers = orderedClips.OfType<RenderOutputClip>().ToArray();
        var orderByMarker = orderedMarkers.Select((marker, index) => (marker, index)).ToDictionary(p => p.marker.Id, p => p.index);
        var groups = orderedMarkers.GroupBy(marker =>
        {
            var id = marker.Settings.OutputId;
            return id == Guid.Empty ? marker.Id : id;
        });
        var usedPaths = new Dictionary<string, Guid>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

        foreach (var group in groups.OrderBy(g => g.Key))
        {
            var markers = group.OrderBy(m => orderByMarker.GetValueOrDefault(m.Id)).ToArray();
            var first = markers[0];
            var settings = first.Settings;
            var outputId = settings.OutputId == Guid.Empty ? first.Id : settings.OutputId;

            var path = markers.Select(m => m.Settings.OutputPath).FirstOrDefault(p => !string.IsNullOrWhiteSpace(p)) ?? settings.OutputPath;
            var conflictingPath = markers.Select(m => m.Settings.OutputPath)
                .Where(p => !string.IsNullOrWhiteSpace(p))
                .Distinct(StringComparer.OrdinalIgnoreCase).Count() > 1;
            var conflictingShape = markers.Select(m => (m.Settings.FollowMainOutput, m.Settings.Width, m.Settings.Height, m.Settings.IncludeAudio))
                .Distinct().Count() > 1;
            if (conflictingPath || conflictingShape)
                Log($"[RenderOutput] Output {outputId} has inconsistent marker settings; using the first marker in render order. Path conflicts={conflictingPath}, shape conflicts={conflictingShape}.", "warn");

            settings = settings with
            {
                OutputId = outputId,
                OutputPath = path,
                IncludeAudio = first.Settings.IncludeAudio,
                FollowMainOutput = first.Settings.FollowMainOutput,
                Width = first.Settings.Width,
                Height = first.Settings.Height,
                Enabled = group.Any(m => m.Settings.Enabled),
            };

            RenderOutputRequest? request = null;
            options.Overrides?.TryGetValue(outputId, out request);
            if (request is not null)
            {
                settings = settings with
                {
                    Name = string.IsNullOrWhiteSpace(request.Name) ? settings.Name : request.Name,
                    OutputPath = string.IsNullOrWhiteSpace(request.OutputPath) ? settings.OutputPath : request.OutputPath,
                    FollowMainOutput = request.FollowMainOutput,
                    Width = request.Width > 0 ? request.Width : settings.Width,
                    Height = request.Height > 0 ? request.Height : settings.Height,
                    IncludeAudio = request.IncludeAudio,
                };
            }

            if (!settings.Enabled)
            {
                foreach (var marker in markers) markerById[marker.Id] = marker;
                continue;
            }

            var (width, height) = settings.ResolveSize(options.TargetWidth, options.TargetHeight);
            var outputPath = settings.ResolveOutputPath(options.BaseDirectory, first.Name);
            if (!string.IsNullOrWhiteSpace(options.MainOutputPath)
                && string.Equals(Path.GetFullPath(outputPath), Path.GetFullPath(options.MainOutputPath), OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                throw new InvalidOperationException($"Render output '{first.Name}' cannot overwrite the main output '{options.MainOutputPath}'.");
            if (usedPaths.TryGetValue(outputPath, out var duplicate) && duplicate != outputId)
                throw new InvalidOperationException($"Render outputs {duplicate} and {outputId} use the same output path '{outputPath}'.");
            usedPaths[outputPath] = outputId;
            var target = new RenderOutputTarget(outputId, string.IsNullOrWhiteSpace(settings.Name) ? first.Name : settings.Name,
                outputPath, width, height, settings.IncludeAudio,
                request?.Encoder, request?.PixelFormat, request?.FrameRate ?? 0,
                request?.BitRate > 0 ? request.BitRate : null);
            var sink = options.SinkFactory?.Invoke(target) ?? new RenderOutputSink(target, Path.Combine(options.TempDirectory, outputId.ToString("N")),
                options.FrameRate, options.Encoder, options.PixelFormat, options.UseHdr,
                options.AudioSamples?.SamplePerSecond ?? 48000, options.AudioSamples?.ChannelCount ?? 2,
                options.EnterRuntime, options.WriterContext?.RenderContext);
            var runtime = new OutputRuntime
            {
                OutputId = outputId,
                Settings = settings,
                Target = target,
                Sink = sink,
                Markers = markers,
                OrderByMarker = orderByMarker,
            };
            outputs.Add(runtime);
            foreach (var marker in markers)
            {
                markerById[marker.Id] = marker;
                if (marker.Settings.Enabled) outputByMarker[marker.Id] = runtime;
            }
            Log($"[RenderOutput] Output '{target.Name}' ({outputId}) -> '{outputPath}' ({width}x{height}), markers={markers.Length}.");
        }
    }

    public void Capture(IClip marker, uint frame, IPicture lower, CancellationToken token)
    {
        if (marker is not RenderOutputClip renderMarker) return;
        OutputRuntime? output;
        lock (gate)
        {
            if (aborted) return;
            if (!outputByMarker.TryGetValue(marker.Id, out output)) return;
        }
        if (!renderMarker.IsActiveAtFrame(frame)) return;

        token.ThrowIfCancellationRequested();
        var copied = EffectPictureProcessing.Copy(lower);
        var materialized = EffectPictureProcessing.Materialize(copied);
        if (!ReferenceEquals(materialized, copied)) copied.Dispose();
        IPicture captured = materialized;
        try
        {
            if (captured is not IPicture<Half>)
            {
                var converted = captured.ToBitPerPixel(IPicture.PicturePixelMode.Float16Picture);
                if (!ReferenceEquals(converted, captured)) captured.Dispose();
                captured = converted;
            }
            captures.PrepareFrame(output.OutputId, frame);
            bool stored = captures.Write(output.OutputId, frame, marker.Id, captured, token);
            if (!stored) captured.Dispose();
        }
        catch
        {
            captured.Dispose();
            throw;
        }
    }

    public void FrameComposed(uint frame)
    {
        lock (gate)
        {
            if (aborted || completed) return;
            composedFrames.Add(frame);
            DrainLocked(CancellationToken.None);
        }
    }

    public void FlushFrame(uint frame, CancellationToken token)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(aborted, this);
            if (completed) return;
            composedFrames.Add(frame);
            DrainLocked(token);
        }
    }

    private void DrainLocked(CancellationToken token)
    {
        ulong end = (ulong)options.StartFrame + options.Duration;
        while (nextFlushFrame < end && composedFrames.Remove(nextFlushFrame))
        {
            FlushFrameCore(nextFlushFrame, token);
            nextFlushFrame++;
        }
    }

    private uint composerEnd => options.StartFrame + options.Duration;

    private void FlushFrameCore(uint frame, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (outputs.Count == 0) return;

        using var runtime = effectRuntime.Enter();
        var previousContext = IRenderContext.Current;
        if (options.WriterContext?.RenderContext is { } renderContext)
            IRenderContext.Current = renderContext;
        IDisposable? audioFrame = options.AudioSamples is null
            ? null
            : EffectProcessing.OpenAudioFrame(options.AudioSamples, options.TotalProjectFrames);
        IDisposable? project = options.TotalProjectFrames > 0
            ? ValueProviderFrameContext.PushProject(options.TotalProjectFrames)
            : null;
        try
        {
            foreach (var output in outputs)
            {
                var candidates = output.Markers
                    .Where(m => m.IsActiveAtFrame(frame) && m.Settings.Enabled)
                    .OrderBy(m => output.OrderByMarker.GetValueOrDefault(m.Id, int.MaxValue))
                    .ToArray();
                foreach (var marker in candidates)
                {
                    token.ThrowIfCancellationRequested();
                    bool hasCapture = options.KeepCaptures
                        ? captures.TryRead(output.OutputId, frame, marker.Id, token, out var lower)
                        : captures.TryTake(output.OutputId, frame, marker.Id, token, out lower);
                    if (!hasCapture || lower is null)
                        throw new InvalidDataException($"Render output '{output.Target.Name}' is missing the capture for marker {marker.Id}, frame {frame}.");

                    try
                    {
                        var frameMarker = ClipArgumentBinding.InitializeFrame(marker, frame);
                        using var clipScope = ValueProviderFrameContext.PushClip(frameMarker);
                        using var frameScope = ValueProviderFrameContext.PushFrame(frame,
                            frameMarker.GetEffectiveDuration() > 0
                                ? Math.Clamp((float)((long)frame - frameMarker.StartFrame) / frameMarker.GetEffectiveDuration(), 0f, 1f)
                                : 0f,
                            false, token);
                        var pipeline = frameMarker.MixtureInstance as ICompositionOutputPipeline;
                        if (pipeline is not null && !pipeline.ShouldRender(frameMarker, frame))
                            continue;

                        IPicture outputPicture = pipeline is null
                            ? EffectPictureProcessing.Copy(lower)
                            : pipeline.ProcessCompositionInput(lower, IPicture.PicturePixelMode.Float16Picture, options.TargetWidth, options.TargetHeight);
                        if (ReferenceEquals(outputPicture, lower))
                            outputPicture = EffectPictureProcessing.Copy(lower);
                        if (outputPicture.Width != output.Target.Width || outputPicture.Height != output.Target.Height)
                        {
                            var resized = EffectPictureProcessing.Resize(outputPicture, output.Target.Width, output.Target.Height, false);
                            if (!ReferenceEquals(resized, outputPicture)) outputPicture.Dispose();
                            outputPicture = resized;
                        }
                        var materialized = EffectPictureProcessing.Materialize(outputPicture);
                        if (!ReferenceEquals(materialized, outputPicture)) outputPicture.Dispose();
                        outputPicture = materialized;
                        var audio = output.Target.IncludeAudio ? options.AudioSamples?.ReadFrame(frame, token) : null;
                        output.Sink.Append(outputPicture, audio, token);
                        break;
                    }
                    finally
                    {
                        lower.Dispose();
                    }
                }
            }
        }
        finally
        {
            project?.Dispose();
            audioFrame?.Dispose();
            IRenderContext.Current = previousContext;
            if (!options.KeepCaptures)
                foreach (var output in outputs)
                    captures.DeleteFrame(output.OutputId, frame);
        }
    }

    public bool HasAllCapturesForFrame(uint frame)
    {
        lock (gate)
        {
            if (aborted) return false;
            foreach (var output in outputs)
                foreach (var marker in output.Markers.Where(m => m.Settings.Enabled && m.IsActiveAtFrame(frame)))
                    if (!captures.Exists(output.OutputId, frame, marker.Id))
                        return false;
            return true;
        }
    }

    public async Task CompleteAsync(CancellationToken token)
    {
        List<OutputRuntime> pending;
        lock (gate)
        {
            if (aborted) throw new OperationCanceledException(token);
            if (completed) return;
            if (nextFlushFrame < composerEnd)
                throw new InvalidOperationException($"Render outputs are incomplete: flushed through {nextFlushFrame}, expected {composerEnd}.");
            completed = true;
            pending = outputs.ToList();
        }

        try
        {
            foreach (var output in pending)
                await output.Sink.CompleteAsync(token).ConfigureAwait(false);
            if (!options.KeepCaptures) captures.DeleteAll();
            effectRuntime.Dispose();
        }
        catch
        {
            Abort();
            throw;
        }
    }

    public void Abort()
    {
        List<OutputRuntime> pending;
        lock (gate)
        {
            if (aborted) return;
            aborted = true;
            pending = outputs.ToList();
        }
        foreach (var output in pending)
            output.Sink.Abort();
        captures.Dispose();
        effectRuntime.Dispose();
    }

    private static void Log(string message, string level = "info") =>
        projectFrameCut.Shared.Logger.Log(message, level);

    public void Dispose()
    {
        if (!completed) Abort();
        else
        {
            captures.Dispose();
            effectRuntime.Dispose();
        }
    }
}

