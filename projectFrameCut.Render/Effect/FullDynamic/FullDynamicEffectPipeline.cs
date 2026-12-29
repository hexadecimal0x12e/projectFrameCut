using System.Collections.Concurrent;
using projectFrameCut.Drawing.Base;
using projectFrameCut.Render.ClipsAndTracks;
using projectFrameCut.Render.RenderAPIBase.ClipAndTrack;
using projectFrameCut.Render.RenderAPIBase.Context;
using projectFrameCut.Render.RenderAPIBase.EffectAndMixture;
using projectFrameCut.Render.Rendering;
using projectFrameCut.Shared;
using static projectFrameCut.Render.RenderAPIBase.EffectAndMixture.IFullDynamicValueProviderEffect;

namespace projectFrameCut.Render.Effect;

public sealed record EffectPipelineFrameResult(IPicture Picture, ClipPositionTuple Position, bool PreserveAspect);

public interface IRenderEffectPipeline : INormalEffect
{
    EffectStage Stage { get; }
    IEnumerable<IEffect> NodeEffects { get; }
    bool AudioNeedsPicture { get; }
    bool ShouldRender(IClip clip, uint frame);
    object EvaluateRenderValue(IClip clip, uint frame, string field, IAudioSamples<float>? audio = null, CancellationToken token = default);
    EffectPipelineFrameResult Evaluate(IPicture source, IClip? clip, uint frame, int width, int height,
        int relativeWidth, int relativeHeight, ClipPositionTuple initialPosition, bool preserveAspect = true,
        bool processFromCanvas = false, CancellationToken cancellationToken = default,
        Action<IEffect, object?>? afterNode = null, bool keepHwAccelPicture = false);
}

public sealed class FullDynamicEffectPipeline : IRenderEffectPipeline, IClipParameterPipeline, IDisposable
{
    internal IReadOnlyDictionary<Guid, FullDynamicEffectNode> Nodes { get; }
    internal FullDynamicExecutionStep[] Steps { get; }
    internal IReadOnlyDictionary<(int NodeIndex, string OutputKey), int> FanOutCounts { get; }
    internal EffectFieldTypeResolution Types { get; }
    internal HashSet<Guid> ContentSources { get; }
    internal FullDynamicEffectNode[] ExportNodes { get; }
    private readonly ConcurrentDictionary<string, (bool Parsed, Guid ProviderId, string? OutputId)> sourceTargets = new(StringComparer.Ordinal);
    internal bool TryResolveSource(string binding, out Guid providerId, out string? outputId)
    {
        if (!sourceTargets.TryGetValue(binding, out var target))
        {
            target = EffectProviderOutputExtensions.TryParseOutputSourceId(binding, out var parsedId, out var parsedOutput)
                ? (true, parsedId, parsedOutput) : (false, Guid.Empty, null);
            sourceTargets.TryAdd(binding, target);
        }
        providerId = target.ProviderId;
        outputId = target.OutputId;
        return target.Parsed;
    }

    private readonly string? finalSource;
    private readonly RenderOutputProvider? output;
    private readonly AudioOutputProvider? audioOutput;
    private readonly string? audioFinalSource;
    public bool HasAudioComposition { get; }
    public bool HasPictureComposition => finalSource is not null;
    private readonly Lock sync = new();
    private bool initialized;
    private bool disposed;
    private int active;
    public EffectStage Stage { get; }
    public bool AudioNeedsPicture { get; }
    public IEnumerable<IEffect> NodeEffects => Nodes.Values.SelectMany(n => n.Effects);
    public bool IsDeterministic => Nodes.Values.All(n => !n.State.Enabled || n.Provider.IsDeterministic && n.Effects.All(e => e.IsDeterministic));
    public string TypeName => Stage == EffectStage.Parameters ? "__FullDynamicEffectPipeline.Parameters__" : "__FullDynamicEffectPipeline__";
    public string FromPlugin => Plugin.InternalPluginBase.InternalPluginBaseID;
    public string Id { get; set; } = "Pipeline:FullDynamicEffectPipeline";
    public string Name { get; set; } = "Full dynamic effect pipeline";
    public bool Enabled { get; set; } = true;
    public int Index { get; set; }
    public int RelativeWidth { get; set; }
    public int RelativeHeight { get; set; }
    public bool IsReorderable => false;
    public string? BindedEffectProvidingSystemID { get; set; } = "__FullDynamicEffectPipeline__";
    public EffectImplementType ImplementType => EffectImplementType.FullDynamicValueProvider;
    public Dictionary<string, object> Parameters { get; } = [];

    internal FullDynamicEffectPipeline(
        IReadOnlyDictionary<Guid, IEffectProvider> providers,
        IReadOnlyDictionary<Guid, FullDynamicEffectNode> nodes,
        FullDynamicExecutionStep[] steps,
        IReadOnlyDictionary<(int, string), int> fanOutCounts,
        EffectFieldTypeResolution types,
        EffectStage stage,
        HashSet<Guid> contentSources)
    {
        Nodes = nodes;
        Steps = steps;
        FanOutCounts = fanOutCounts;
        Types = types;
        Stage = stage;
        ContentSources = contentSources;
        finalSource = providers.Values.FirstOrDefault(p => p.Stage == stage && (stage != EffectStage.SpeedVariance || p.Enabled)
            && p.IsFinalOutputSource())?.GetFinalOutputSourceId();
        output = providers.Values.OfType<RenderOutputProvider>().SingleOrDefault();
        audioOutput = providers.Values.OfType<AudioOutputProvider>().SingleOrDefault();
        audioFinalSource = providers.Values.LastOrDefault(p => p.Stage == EffectStage.Composition && p.TypeOfEffect == EffectType.AudioMixtureProvider)?.GetFinalOutputSourceId();
        HasAudioComposition = audioFinalSource is not null;
        Index = NodeEffects.Select(e => e.Index).DefaultIfEmpty(0).Min();
        ExportNodes = nodes.Values
            .Where(n => n.State.Enabled && n.Provider is IClipValueEndpointProvider { IsExport: true }
                && n.State.Bindings.GetValueOrDefault(EffectProviderAnchorExtensions.InputKey) is { } exportBinding
                && exportBinding != IEffectProvider.NoConnectionGUID.ToString())
            .ToArray();

        var seen = new HashSet<Guid>();
        bool NeedsPicture(string? source)
        {
            if (source == IEffectProvider.InputAnchorGUID.ToString()) return true;
            return EffectProviderOutputExtensions.TryParseOutputSourceId(source, out var id, out _) && seen.Add(id)
                && nodes.TryGetValue(id, out var node) && node.State.Bindings.Where(p => !EffectProviderAnchorExtensions.IsOutputBindingKey(p.Key)).Any(p => NeedsPicture(p.Value));
        }
        AudioNeedsPicture = output is { Enabled: true } && new[] { RenderOutputProvider.AudioKey, RenderOutputProvider.ShouldRenderKey, RenderOutputProvider.TtsTextKey }
            .Any(k => NeedsPicture(output.AnchorsBindingState.GetValueOrDefault(k)));
    }

    public IEffect WithParameters(Dictionary<string, object> parameters) => throw new NotSupportedException("Rebuild the effect pipeline.");
    public void Initialize()
    {
        lock (sync)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (initialized) return;
            foreach (var effect in NodeEffects) effect.Initialize();
            initialized = true;
        }
    }

    public IPicture Render(IPicture source, int targetWidth, int targetHeight) => throw new InvalidOperationException("Cannot render this pipeline. Call Evaluate() instead.");

    public EffectPipelineFrameResult Evaluate(IPicture source, IClip? clip, uint frame, int width, int height,
        int relativeWidth, int relativeHeight, ClipPositionTuple initialPosition, bool preserveAspect = true,
        bool processFromCanvas = false, CancellationToken cancellationToken = default, Action<IEffect, object?>? afterNode = null,
        bool keepHwAccelPicture = false)
    {
        var result = EvaluateContent(source, clip, frame, width, height, relativeWidth, relativeHeight, initialPosition,
            preserveAspect, processFromCanvas, cancellationToken, afterNode);
        var picture = (IPicture)result.Content;
        if (!keepHwAccelPicture && picture is IHwAccelPicture gpu)
        {
            try { picture = gpu.Download(); }
            finally { gpu.Dispose(); }
        }
        return new(picture, result.Position, result.PreserveAspect);
    }

    public bool ShouldRender(IClip clip, uint frame) => (bool)EvaluateRenderValue(clip, frame, RenderOutputProvider.ShouldRenderKey, token: ValueProviderFrameContext.CancellationToken);
    public object EvaluateRenderValue(IClip clip, uint frame, string field, IAudioSamples<float>? audio = null, CancellationToken token = default)
    {
        int width = RelativeWidth > 0 ? RelativeWidth : Math.Max(1, clip.TargetWidth);
        int height = RelativeHeight > 0 ? RelativeHeight : Math.Max(1, clip.TargetHeight);
        return EvaluateContent(audio is null ? clip.PositionTuple : audio, clip, frame, width, height, width, height, clip.PositionTuple,
            cancellationToken: token, afterNode: ValueProviderFrameContext.NodeObserver, requestedOutput: field).Content;
    }

    internal sealed record ContentResult(object Content, ClipPositionTuple Position, bool PreserveAspect);

    internal object? EvaluateSpeed(SpeedVarianceQuery query, string? binding)
    {
        lock (sync)
        {
            query.Token.ThrowIfCancellationRequested();
            using var scope = ValueProviderFrameContext.PushSpeedFrame(query.Frame, query.Length, query.SourceLength, query.Token);
            return EvaluateContent(new SpeedVarianceStage.InputProvider(), null, query.Frame, 1, 1, 1, 1, default,
                cancellationToken: query.Token, afterNode: ValueProviderFrameContext.NodeObserver, clipProgress: 0,
                requestedBinding: binding).Content;
        }
    }

    IReadOnlyDictionary<string, object?> IClipParameterPipeline.EvaluateParameters(IClip clip, uint frame,
        IReadOnlyDictionary<string, string> bindings, bool initializing, IReadOnlyDictionary<string, object?>? initializedValues)
        => (IReadOnlyDictionary<string, object?>)EvaluateContent(clip.PositionTuple, clip, frame,
            Math.Max(1, clip.TargetWidth), Math.Max(1, clip.TargetHeight), Math.Max(1, clip.TargetWidth), Math.Max(1, clip.TargetHeight),
            clip.PositionTuple, cancellationToken: ValueProviderFrameContext.CancellationToken,
            afterNode: initializing ? null : ValueProviderFrameContext.NodeObserver, clipProgress: initializing ? 0f : null,
            requestedBindings: bindings, initializingParameters: initializing, initializedParameters: initializedValues).Content;

    internal ContentResult EvaluateContent(object source, IClip? clip, uint frame, int width, int height, int relativeWidth,
        int relativeHeight, ClipPositionTuple initialPosition, bool preserveAspect = true, bool processFromCanvas = false,
        CancellationToken cancellationToken = default, Action<IEffect, object?>? afterNode = null,
        float? clipProgress = null, float? vectorProgress = null, IPicture? underPicture = null,
        IPicture.PicturePixelMode? mixturePixelMode = null, string? requestedOutput = null, string? requestedBinding = null,
        IReadOnlyDictionary<string, string>? requestedBindings = null,
        bool initializingParameters = false, IReadOnlyDictionary<string, object?>? initializedParameters = null,
        IAudioSamples<float>? underAudio = null)
    {
        bool speedStage = Stage == EffectStage.SpeedVariance;
        using var gpuScope = !speedStage && HwAccelPictureScope.Current is null ? new HwAccelPictureScope() : null;
        using var gpuEntry = gpuScope?.Enter();
        lock (sync) { Initialize(); active++; }
        var previousBuffer = IRenderContext.CurrentFrameBuffer;
        float progress = clipProgress ?? (clip is not null ? Math.Clamp(((float)frame - clip.StartFrame) / Math.Max(1u, clip.GetEffectiveDuration()), 0, 1)
            : Convert.ToSingle(ValueProviderFrameContext.Get(ValueProviderFrameContext.BuiltInProgressProviderId) ?? 0f));
        using var clipScope = ValueProviderFrameContext.PushClip(speedStage ? null : clip ?? ValueProviderFrameContext.CurrentClip);
        using var frameScope = speedStage ? null : ValueProviderFrameContext.PushFrame(frame, progress, reuseComputed: true);
        var execution = new FullDynamicEffectExecution(this, new EffectExecutionContext
        {
            Clip = clip, FrameIndex = frame, Progress = vectorProgress ?? progress, ClipProgress = progress,
            AudioSampleIndex = source is IAudioSamples ? ValueProviderFrameContext.AudioSampleIndex
                : (int)Math.Max(0, Math.Round(((double)frame - (clip?.StartFrame ?? 0)) * (EffectProcessing.CurrentAudioSource?.SamplePerSecond ?? 48000)
                    / (EffectProcessing.CurrentAudioSource?.FrameRate ?? 30))),
            TargetWidth = width, TargetHeight = height, RelativeWidth = relativeWidth, RelativeHeight = relativeHeight,
            CancellationToken = cancellationToken,
        }, source, initialPosition, preserveAspect, processFromCanvas, underPicture, mixturePixelMode, afterNode, initializedParameters, underAudio);
        object? returned = null;
        try
        {
            FullDynamicSlotResult Terminal(string field, object fallback)
            {
                var binding = output?.AnchorsBindingState.GetValueOrDefault(field);
                if (output is not { Enabled: true })
                    return FullDynamicSlotResult.FromValue(fallback, initialPosition, preserveAspect);
                var slot = string.IsNullOrWhiteSpace(binding) || binding == IEffectProvider.NoConnectionGUID.ToString()
                    ? FullDynamicSlotResult.FromValue(output.Fields.GetValueOrDefault(field)?.GetGetter()(), initialPosition, preserveAspect)
                    : execution.ReadBinding(binding);
                object? val = FullDynamicEffectExecution.Require(slot);
                return ValueProviderFieldPayloadHelper.IsInactive(slot.Payload) || val is null or ""
                    ? FullDynamicSlotResult.FromValue(fallback, slot.Position, slot.PreserveAspect)
                    : slot;
            }
            if (Stage == EffectStage.Render && requestedOutput == RenderOutputProvider.AudioKey && clip is TtsClip tts)
            {
                bool resolvingSpeech = false;
                execution.GenerateAudio = layout =>
                {
                    if (resolvingSpeech) throw new InvalidOperationException($"TTS text on clip {clip.Id} depends on its generated audio.");
                    resolvingSpeech = true;
                    try
                    {
                        return tts.RenderSpeech((string)FullDynamicEffectExecution.Require(Terminal(RenderOutputProvider.TtsTextKey, tts.Text))!,
                            layout, frame, cancellationToken);
                    }
                    finally { resolvingSpeech = false; }
                };
            }

            // Execute all pipeline steps sequentially in topological order!
            execution.ExecutePipeline();

            FullDynamicSlotResult result;
            if (requestedBindings is not null)
            {
                var dict = requestedBindings.ToDictionary(p => p.Key, p => FullDynamicEffectExecution.Require(execution.ReadBinding(p.Value)));
                returned = dict;
                return new(dict, initialPosition, preserveAspect);
            }
            else if (requestedBinding is not null)
                result = execution.ReadBinding(requestedBinding);
            else if (Stage == EffectStage.Render)
            {
                bool visible = FullDynamicEffectExecution.Require(Terminal(RenderOutputProvider.ShouldRenderKey, true)) is not false;
                if (requestedOutput == RenderOutputProvider.ShouldRenderKey)
                    result = FullDynamicSlotResult.FromValue(visible, initialPosition, preserveAspect);
                else if (requestedOutput == RenderOutputProvider.AudioKey)
                {
                    var audio = visible ? execution.ReadAudio() : execution.ReadRawAudio();
                    result = visible ? Terminal(RenderOutputProvider.AudioKey, audio)
                        : FullDynamicSlotResult.FromValue(new FloatAudioSamples
                        {
                            Channels = Enumerable.Range(0, audio.channelCount).Select(_ => new float[audio.SampleCount]).ToArray(),
                            SampleCount = audio.SampleCount, SamplePerSecond = audio.SamplePerSecond,
                        }, initialPosition, preserveAspect);
                }
                else
                {
                    result = requestedOutput == RenderOutputProvider.PositionKey ? Terminal(RenderOutputProvider.PositionKey, initialPosition)
                        : !visible ? FullDynamicSlotResult.FromValue(execution.Track(Timeline.CreateTransparentFrame(width, height, IPicture.PicturePixelMode.Float16Picture)), initialPosition, preserveAspect)
                        : finalSource is null ? FullDynamicSlotResult.FromValue(execution.ReadPicture(), initialPosition, preserveAspect) : execution.ReadBinding(finalSource);
                    var position = Terminal(RenderOutputProvider.PositionKey, result.Position);
                    if (FullDynamicEffectExecution.Require(position) is not ClipPositionTuple pos)
                        throw new InvalidOperationException("Render position must be a ClipPositionTuple.");
                    result = result with { Position = initialPosition.Apply(pos), PreserveAspect = result.PreserveAspect && position.PreserveAspect };
                }
            }
            else if (Stage == EffectStage.Composition && requestedOutput == RenderOutputProvider.ShouldRenderKey)
                result = Terminal(RenderOutputProvider.ShouldRenderKey, true);
            else if (Stage == EffectStage.Composition && requestedOutput == RenderOutputProvider.AudioKey)
            {
                var fallback = audioFinalSource is not null
                    ? execution.ReadBinding(audioFinalSource)
                    : FullDynamicSlotResult.FromValue(source, initialPosition, preserveAspect);
                result = audioOutput is { Enabled: true } terminal
                    && terminal.AnchorsBindingState.GetValueOrDefault(AudioOutputProvider.AudioKey) is { Length: > 0 } audioBinding
                    && audioBinding != IEffectProvider.NoConnectionGUID.ToString()
                    ? execution.ReadBinding(audioBinding) : fallback;
            }
            else result = finalSource is null
                ? FullDynamicSlotResult.FromValue(source, initialPosition, preserveAspect)
                : execution.ReadBinding(finalSource);

            var value = FullDynamicEffectExecution.Require(result);
            bool isInactive = ValueProviderFieldPayloadHelper.IsInactive(result.Payload);
            if (speedStage && requestedBinding is null && (isInactive || value is null))
            {
                result = FullDynamicSlotResult.FromValue(source, initialPosition, preserveAspect);
                value = source;
                isInactive = false;
            }
            if (speedStage && requestedBinding is not null && isInactive)
                return new(null!, result.Position, result.PreserveAspect);
            if (isInactive || requestedBinding is null && value is null)
                throw new InvalidOperationException($"Full dynamic {Stage} output is unavailable, clip {clip?.Id}, frame {frame}.");

            var outputType = requestedOutput switch
            {
                RenderOutputProvider.ShouldRenderKey => EffectArgumentFieldType.Boolean,
                RenderOutputProvider.PositionKey => EffectArgumentFieldType.SizeAndPosition,
                RenderOutputProvider.AudioKey => EffectArgumentFieldType.AudioSample,
                _ => Stage.GetContentType(),
            };
            if (requestedBindings is null && requestedBinding is null && !EffectFieldTypes.Accepts(outputType, value))
                throw new InvalidOperationException($"Invalid {Stage} terminal type.");

            if (Stage != EffectStage.Parameters && !initializingParameters && requestedOutput != RenderOutputProvider.ShouldRenderKey
                && clip is not null && ClipValueFrameContext.Current is { } endpoints)
            {
                foreach (var node in ExportNodes)
                {
                    var exported = execution.ReadBinding(node.State.Id.ToString());
                    if (ValueProviderFieldPayloadHelper.IsInactive(exported.Payload)) continue;
                    var exportValue = FullDynamicEffectExecution.Require(exported)
                        ?? throw new ClipValueBindingException($"Endpoint {node.State.Id} produced no value.");
                    endpoints.Publish(clip, frame, node.State.Id, endpoints.Snapshot(exportValue));
                }
            }
            cancellationToken.ThrowIfCancellationRequested();
            returned = value;
            return new(value!, result.Position, result.PreserveAspect);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Logger.Log(ex, $"Full dynamic {Stage}, clip {clip?.Id}, frame {frame}", this);
            throw;
        }
        finally
        {
            IRenderContext.CurrentFrameBuffer = previousBuffer;
            execution.Dispose();
            var retained = new HashSet<IPicture>(ReferenceEqualityComparer.Instance);
            if (returned is IPicture returnedPic) retained.Add(returnedPic);
            else if (returned is ValueProviderFieldPayload[] or Dictionary<string, ValueProviderFieldPayload>)
                CollectReturnedPictures(returned, retained);
            foreach (var picture in execution.Pictures)
                if (!retained.Contains(picture))
                    try { picture.Dispose(); }
                    catch (Exception ex) { Logger.Log(ex, "Release full dynamic frame picture", this); }
            lock (sync) { if (--active == 0 && disposed) Release(); }
        }
    }

    private static void CollectReturnedPictures(object? value, HashSet<IPicture> retained)
    {
        switch (value)
        {
            case IPicture pic:
                retained.Add(pic);
                break;
            case ValueProviderFieldPayload payload:
                CollectReturnedPictures(payload.Value, retained);
                break;
            case ValueProviderFieldPayload[] arr:
                for (int i = 0; i < arr.Length; i++) CollectReturnedPictures(arr[i].Value, retained);
                break;
            case Dictionary<string, ValueProviderFieldPayload> dict:
                foreach (var v in dict.Values) CollectReturnedPictures(v.Value, retained);
                break;
        }
    }

    public void Dispose()
    {
        lock (sync)
        {
            if (disposed) return;
            disposed = true;
            if (active == 0) Release();
        }
    }

    private void Release()
    {
        foreach (var effect in NodeEffects.OfType<IDisposable>().Distinct())
            try { effect.Dispose(); }
            catch (Exception ex) { Logger.Log(ex, "Release full dynamic effect", this); }
    }
}
