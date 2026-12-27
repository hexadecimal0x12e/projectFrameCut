using projectFrameCut.Drawing.Base;
using projectFrameCut.Drawing.Processing.Resizing;
using projectFrameCut.Drawing.Vector;
using projectFrameCut.Render.ClipsAndTracks;
using projectFrameCut.Render.Compose;
using projectFrameCut.Render.Contracts;
using projectFrameCut.Render.Effect;
using projectFrameCut.Render.RenderAPIBase.ClipAndTrack;
using projectFrameCut.Render.RenderAPIBase.EffectAndMixture;
using projectFrameCut.Render.RenderAPIBase.Project;
using projectFrameCut.Render.Rendering;
using projectFrameCut.Shared;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;

namespace projectFrameCut.Render.RPCProtocol;

public sealed partial class RenderBackendService
{
    private async ValueTask<EffectBindingPreviewResponse> RenderEffectBindingPreviewAsync(EffectBindingPreviewRequest request, CancellationToken token)
    {
        if (request.Width is < 0 or > 16384 || request.Height is < 0 or > 16384
            || !Enum.IsDefined((EffectStage)request.Stage))
            throw new ArgumentException("Invalid effect binding preview parameters.");
        var session = GetSession(request.SessionId);
        int width = request.Width > 0 ? request.Width : session.Width;
        int height = request.Height > 0 ? request.Height : session.Height;
        int projectWidth = request.ProjectWidth > 0 ? request.ProjectWidth : session.Width;
        int projectHeight = request.ProjectHeight > 0 ? request.ProjectHeight : session.Height;
        if (width is <= 0 or > 16384 || height is <= 0 or > 16384)
            throw new ArgumentException("Invalid effect binding preview dimensions.");
        string timelineJson = string.IsNullOrWhiteSpace(request.TimelineJson) ? session.TimelineJson : request.TimelineJson;
        using var operation = session.BeginOperation(token);
        token = operation.Token;
        return await Task.Run(() =>
        {
            using var sources = ProjectExternalSourceRuntime.Use(session.ExternalSources);
            using var effects = new EffectRuntimeContext();
            using var effectScope = effects.Enter();
            using var gpu = new HwAccelPictureSession();
            using var gpuScope = new HwAccelPictureScope(gpu);
            using var gpuEntry = gpuScope.Enter();
            var draft = JsonSerializer.Deserialize<DraftStructureJSON>(timelineJson, _jsonOptions)
                ?? throw new ArgumentException("Timeline JSON is invalid.");
            if (session.CachedMedia is { } media) ApplyCachedMedia(draft, media, session.ProjectRoot);
            bool speedStage = (EffectStage)request.Stage == EffectStage.SpeedVariance;
            if (speedStage) draft.Clips = draft.Clips.Where(c => c.Id == request.ClipId).ToArray();
            IClip[] clips = [];
            ISoundTrack[] tracks = [];
            try
            {
                clips = CreateClips(draft, session.Assets, "", session.ProjectRoot, token, null, new Dictionary<Guid, string>());
                if (!speedStage)
                    tracks = CreateSoundTracks(draft, clips, session.Assets, session.ProjectRoot, session.FrameRate, token, null, new Dictionary<string, string>());
                var clip = clips.FirstOrDefault(c => c.Id == request.ClipId)
                    ?? throw new ArgumentException($"Clip '{request.ClipId}' was not found in the preview snapshot.");
                if (clip.ClipType == ClipMode.AudioClip) clip.ReInit(IPicture.PicturePixelMode.Float16Picture);
                var audio = new AudioSampleSource(clips, tracks, session.FrameRate)
                {
                    TotalProjectFrames = speedStage ? session.Duration : ResolveDuration(draft, clips, tracks, token),
                };
                using var audioScope = EffectProcessing.OpenAudioFrame(audio);
                return new EffectBindingPreviewCapture(request, clip, clips, audio, width, height, projectWidth, projectHeight, token).Run();
            }
            finally { DisposeResources(clips, tracks, null); }
        }, token).ConfigureAwait(false);
    }

    private sealed class EffectBindingPreviewCapture(EffectBindingPreviewRequest request, IClip owner,
        IClip[] clips, AudioSampleSource audio, int width, int height, int projectWidth, int projectHeight, CancellationToken token)
    {
        private readonly EffectBindingPreviewResponse result = new();
        private readonly Dictionary<Guid, EffectBindingPreviewStep> steps = [];
        private readonly Dictionary<string, EffectBindingPreviewValue> values = [];
        private readonly Dictionary<Guid, IEffectProvider> providers = (owner.EffectProvidersInstances ?? []).ToDictionary(p => p.Id);
        private uint frame;
        private int Width => width;
        private int Height => height;
        private int ProjectWidth => Math.Max(1, projectWidth);
        private int ProjectHeight => Math.Max(1, projectHeight);
        private int MaxPreviewDimension => request.MaxPreviewDimension > 0 ? request.MaxPreviewDimension : 512;

        public EffectBindingPreviewResponse Run()
        {
            var stopwatch = Stopwatch.StartNew();
            result.Stage = ((EffectStage)request.Stage).ToString();
            try
            {
                using var project = ValueProviderFrameContext.PushProject(audio.TotalProjectFrames ?? 0);
                using var observer = ValueProviderFrameContext.ObserveNodes(Capture);
                if ((EffectStage)request.Stage == EffectStage.SpeedVariance)
                {
                    CaptureSpeed();
                    return result;
                }
                frame = (uint)Math.Clamp((double)request.FrameIndex, owner.StartFrame,
                    (double)owner.StartFrame + Math.Max(1u, owner.GetEffectiveDuration()) - 1);
                result.FrameIndex = frame;
                using var endpoints = ClipValuePassThrough.Open(clips, frame, Width, Height,
                    ProjectWidth, ProjectHeight, IPicture.PicturePixelMode.Float16Picture, token);
                var clip = ClipArgumentBinding.InitializeFrame(owner, frame);
                if (owner.ClipType != ClipMode.AudioClip && ClipArgumentBinding.ShouldRender(clip)) RenderPicture(clip);
                CaptureTerminals(clip);
                using var clipScope = ValueProviderFrameContext.PushClip(clip);
                using var frameScope = ValueProviderFrameContext.PushFrame(frame,
                    Math.Clamp(((float)frame - clip.StartFrame) / Math.Max(1u, clip.GetEffectiveDuration()), 0, 1), false, token);
                result.Sources["position"] = Snapshot(clip.PositionTuple, false, fieldType: EffectArgumentFieldType.SizeAndPosition);
                result.Sources["audio"] = Snapshot((EffectStage)request.Stage == EffectStage.Render
                    ? audio.ReadClipFrame(clip, frame, token) : audio.ReadFrame(frame, token),
                    image: request.RecordSteps, fieldType: EffectArgumentFieldType.AudioSample);
                foreach (var source in request.BuiltInSources.Where(ValueProviderFrameContext.IsBuiltInSource))
                    result.Sources[source] = Snapshot(ValueProviderFrameContext.Get(source), false);
                if (request.RecordSteps && (EffectStage)request.Stage == EffectStage.Composition
                    && result.Sources.TryGetValue("under", out var underSnapshot)
                    && result.Sources.TryGetValue("output", out var outputSnapshot)
                    && !result.Steps.Any(s => providers.TryGetValue(s.ProviderId, out var p) && p.TypeOfEffect == EffectType.MixtureProvider))
                {
                    var mixStep = new EffectBindingPreviewStep
                    {
                        ProviderId = Guid.Empty,
                        TypeName = "ClassicOverlayMixture",
                        DisplayName = "Classic Overlay",
                        Stage = nameof(EffectStage.Composition),
                    };
                    if (result.Sources.TryGetValue("input", out var inputSnapshot))
                    {
                        mixStep.Inputs[MixtureProviderBase.UpperInputKey] = CloneValueWithSource(inputSnapshot, EffectArgumentFieldType.IPicture,
                            providers.Values.OfType<MixtureSourceProvider>().FirstOrDefault(p => !p.IsUnder)?.Id.ToString());
                    }
                    mixStep.Inputs[MixtureProviderBase.LowerInputKey] = CloneValueWithSource(underSnapshot, EffectArgumentFieldType.IPicture,
                        providers.Values.OfType<MixtureSourceProvider>().FirstOrDefault(p => p.IsUnder)?.Id.ToString());
                    if (result.Sources.TryGetValue("position", out var posSnapshot))
                        mixStep.Inputs[MixtureProviderBase.ContentPositionKey] = CloneValueWithSource(posSnapshot, EffectArgumentFieldType.SizeAndPosition, null);
                    mixStep.Inputs["AccuracyMode"] = Snapshot("Default", false, fieldId: "AccuracyMode", fieldType: EffectArgumentFieldType.String);
                    mixStep.Outputs[EffectProviderAnchorExtensions.OutputKey] = outputSnapshot;
                    result.Steps.Add(mixStep);
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                Log(ex, $"Preview effect bindings for clip {owner.Id}", this);
                ReportError(ex);
            }
            finally
            {
                foreach (var step in result.Steps)
                    step.Inactive = step.Outputs.Count > 0 && step.Outputs.Values.All(v => v.Inactive);
                stopwatch.Stop();
                result.ElapsedMilliseconds = stopwatch.Elapsed.TotalMilliseconds;
            }
            return result;
        }

        private void CaptureSpeed()
        {
            if (owner.SpeedVarianceProviderInstance is null && ClipInitializationFailure.IsMarked(owner)
                && owner.EffectProviders?.Any(p => p.Stage == EffectStage.SpeedVariance && p.Enabled) == true)
                throw new InvalidOperationException(owner.ExtraData.GetValueOrDefault(ClipInitializationFailure.MessageKey)?.ToString());
            uint length = owner.Duration;
            uint? available = owner.GetAvailableSourceLength();
            result.Sources["input"] = Snapshot(length, false, fieldType: EffectArgumentFieldType.UnsignedInteger);
            using var scope = ValueProviderFrameContext.PushSpeedFrame(0, length, available, token);
            var speed = owner.SpeedVarianceProviderInstance;
            var map = speed is SpeedVarianceStage stage
                ? stage.EvaluateMap(length, available, token) : SpeedVarianceStage.GetMap(speed, length, available);
            uint query = request.FrameIndex > owner.StartFrame ? request.FrameIndex - owner.StartFrame : 0;
            query = Math.Min(query, Math.Max(1u, map.Length) - 1);
            result.FrameIndex = query;
            using var frameScope = ValueProviderFrameContext.PushSpeedFrame(query, length, available, token);
            result.Sources["speed-query-frame"] = Snapshot(query, false, fieldType: EffectArgumentFieldType.UnsignedInteger);
            result.Sources["speed-output-length"] = Snapshot(map.Length, false, fieldType: EffectArgumentFieldType.UnsignedInteger);
            result.Sources["output"] = Snapshot(map.Length > 0 ? map.GetSourceFrame(query) : null, false, fieldType: EffectArgumentFieldType.UnsignedInteger);
            if (speed is not null and not SpeedVarianceStage) Capture(speed, speed);
        }

        private void RenderPicture(IClip clip)
        {
            var ppb = IPicture.PicturePixelMode.Float16Picture;
            IPicture? under = null;
            try
            {
                if ((EffectStage)request.Stage == EffectStage.Composition)
                {
                    using var ignored = ValueProviderFrameContext.ObserveNodes((_, _) => { });
                    using var background = Timeline.FallBackImageGetter(Width, Height);
                    var lower = clips.Where(c => c.ClipType is not (ClipMode.AudioClip or ClipMode.MarkingClip)
                        && ClipLayerOrder.BottomToTop.Compare(c, owner) < 0).ToArray();
                    under = Timeline.MixtureLayers(Timeline.GetFramesInOneFrame(lower, frame, Width, Height, ppb,
                        ProjectWidth, ProjectHeight), frame, Width, Height, ppb.Value,
                        projectRelativeWidth: ProjectWidth, projectRelativeHeight: ProjectHeight,
                        disposeIntermediateFrames: true, cancellationToken: token, allClips: clips, basePicture: background);
                    result.Sources["under"] = Snapshot(under, fieldType: EffectArgumentFieldType.IPicture);
                }
                IPicture ReadSource(bool native = false)
                {
                    using var context = ValueProviderFrameContext.PushFrame(frame,
                        Math.Clamp(((float)frame - clip.StartFrame) / Math.Max(1u, clip.GetEffectiveDuration()), 0, 1), false, token);
                    var source = clip;
                    if (native && clip is IVectorContentClip)
                    {
                        source = clip.CopyForFrame();
                        source.EffectsInstances = clip.EffectsInstances?.Where(e => e is not IVectorPictureEffect).ToArray();
                    }
                    return VideoClipRotation.ReadFrame(source, clip.GetRelativeFrameIndex(frame) ?? 0,
                        clip.TargetWidth > 0 ? Math.Max(1, (int)Math.Round((double)clip.TargetWidth * Width / ProjectWidth)) : Width,
                        clip.TargetHeight > 0 ? Math.Max(1, (int)Math.Round((double)clip.TargetHeight * Height / ProjectHeight)) : Height, ppb);
                }
                IPicture source;
                if (owner is RenderOutputClip)
                {
                    source = under is null
                        ? Timeline.CreateTransparentFrame(Width, Height, ppb)
                        : DynamicEffectGraph.CopyPicture(under);
                }
                else
                {
                    source = ReadSource();
                }
                using var sourceLease = source;
                result.Sources["input"] = Snapshot(source, fieldType: EffectArgumentFieldType.IPicture);
                if ((EffectStage)request.Stage == EffectStage.VectorContent)
                {
                    using var native = ReadSource(true);
                    result.Sources["input"] = Snapshot(native, fieldType: EffectArgumentFieldType.IPicture);
                }
                using var output = Timeline.MixtureLayers([new OneFrame(frame, clip, source, resolveEffects: false)],
                    frame, Width, Height, ppb.Value, AfterEffectCallback: (effect, picture) => Capture(effect, picture),
                    projectRelativeWidth: ProjectWidth, projectRelativeHeight: ProjectHeight,
                    disposeIntermediateFrames: true, cancellationToken: token,
                    afterNodeCallback: (effect, value) => { if (value is not IPicture) Capture(effect, value); },
                    allClips: clips, basePicture: under);
                result.Sources["output"] = Snapshot(output, fieldType: EffectArgumentFieldType.IPicture);
            }
            finally { under?.Dispose(); }
        }

        private void CaptureTerminals(IClip clip)
        {
            foreach (var terminal in request.Terminals)
            {
                token.ThrowIfCancellationRequested();
                if (!providers.TryGetValue(terminal.ProviderId, out var provider) || terminal.Fields.Count == 0) continue;
                EffectBindingPreviewStep? step = null;
                try
                {
                    object? value = null;
                    if (provider is RenderOutputProvider && clip is RenderOutputClip && clip.MixtureInstance is ICompositionOutputPipeline composition)
                        value = composition.EvaluateOutputValue(clip, frame, terminal.Fields[0], token);
                    else if (provider is RenderOutputProvider && clip.EffectsInstances?.OfType<IRenderEffectPipeline>()
                        .FirstOrDefault(g => g.Stage == EffectStage.Render) is { } render)
                        value = render.EvaluateRenderValue(clip, frame, terminal.Fields[0],
                            clip.ClipType == ClipMode.AudioClip ? audio.ReadClipFrame(clip, frame, token) : null, token);
                    step = CreateStep(provider, terminal.NodeId);
                    if (value is not null)
                    {
                        var fieldType = provider.TryGetOutputField(terminal.Fields[0], out var outDesc) ? outDesc.FieldType : EffectArgumentFieldType.Unknown;
                        step.Outputs[terminal.Fields[0]] = Snapshot(value, providerId: provider.Id, fieldId: terminal.Fields[0], fieldType: fieldType);
                    }
                    else
                    {
                        foreach (var field in terminal.Fields)
                        {
                            var fieldType = provider.TryGetOutputField(field, out var outDesc) ? outDesc.FieldType : EffectArgumentFieldType.Unknown;
                            step.Outputs[field] = Snapshot(clip.ArgumentFields.ContainsKey(field) ? clip.ReadArgumentValue(field) : null,
                                providerId: provider.Id, fieldId: field, fieldType: fieldType);
                        }
                    }
                    if (request.RecordSteps) CaptureInputs(step, provider);
                    result.Steps.Add(step);
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    Log(ex, $"Preview effect terminal {terminal.NodeId}", this);
                    if (step is not null) step.Error ??= EffectProviderFailure.Describe(ex);
                    ReportError(ex, provider.Id, terminal.Fields[0]);
                }
            }
        }

        private EffectBindingPreviewStep CreateStep(IEffectProvider provider, Guid nodeId = default) => new()
        {
            NodeId = nodeId,
            ProviderId = provider.Id,
            TypeName = request.RecordSteps ? provider.TypeName : "",
            DisplayName = request.RecordSteps ? provider.Name : "",
            Stage = request.RecordSteps ? provider.Stage.ToString() : "",
        };

        private void Capture(IEffect effect, object? value)
        {
            token.ThrowIfCancellationRequested();
            if (!Guid.TryParse(effect.BindedEffectProvidingSystemID, out var id)
                || !providers.TryGetValue(id, out var provider) || provider is RenderOutputProvider or ClipArgumentProvider
                || (provider.Stage == EffectStage.SpeedVariance) != ((EffectStage)request.Stage == EffectStage.SpeedVariance)) return;
            EffectBindingPreviewStep? step = null;
            try
            {
                if (!steps.TryGetValue(id, out step))
                {
                    step = CreateStep(provider);
                    steps.Add(id, step);
                    result.Steps.Add(step);
                    if (request.RecordSteps && provider.Stage != EffectStage.SpeedVariance) CaptureInputs(step, provider);
                }
                if (request.RecordSteps && provider.Stage == EffectStage.SpeedVariance) CaptureInputs(step, provider);
                if (value is IReadOnlyDictionary<string, object?> outputs)
                    foreach (var (field, output) in outputs) AddOutput(step, provider, field, output);
                else AddOutput(step, provider, provider.GetOutputFields().Keys.FirstOrDefault() ?? "", value);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                Log(ex, $"Capture effect preview for provider {id}", this);
                if (step is not null) step.Error ??= EffectProviderFailure.Describe(ex);
                ReportError(ex, id);
            }
        }

        private void AddOutput(EffectBindingPreviewStep step, IEffectProvider provider, string field, object? value)
        {
            var fieldType = !string.IsNullOrWhiteSpace(field) && provider.TryGetOutputField(field, out var desc)
                ? desc.FieldType : EffectArgumentFieldType.Unknown;
            var snapshot = Snapshot(value, providerId: step.ProviderId, fieldId: field, fieldType: fieldType);
            step.Outputs[field] = snapshot;
            if (!string.IsNullOrWhiteSpace(field))
                values[EffectProviderOutputExtensions.CreateOutputSourceId(step.ProviderId, field)] = snapshot;
            values[step.ProviderId.ToString()] = snapshot;
        }

        private void CaptureInputs(EffectBindingPreviewStep step, IEffectProvider provider)
        {
            foreach (var (key, field) in DynamicEffectBindings.InputFields(provider))
            {
                string? source = key == EffectProviderAnchorExtensions.InputKey ? provider.GetMainInputSource()
                    : provider.TryGetFieldBinding(key, out var binding) ? binding : null;
                if (!string.IsNullOrWhiteSpace(source) && source != IEffectProvider.NoConnectionGUID.ToString())
                {
                    var value = source switch
                    {
                        ValueProviderFrameContext.ClipPositionProviderId => (ValueProviderFrameContext.CurrentClip ?? owner).PositionTuple,
                        ValueProviderFrameContext.ClipAudioProviderId => audio.ReadClipFrame(ValueProviderFrameContext.CurrentClip ?? owner, frame, token),
                        _ => ValueProviderFrameContext.Get(source),
                    };
                    EffectBindingPreviewValue snapshot;
                    if (value is not null)
                    {
                        snapshot = Snapshot(value, image: true, fieldId: key, fieldType: field.FieldType);
                    }
                    else
                    {
                        snapshot = values.GetValueOrDefault(source)
                            ?? (source == IEffectProvider.InputAnchorGUID.ToString() ? result.Sources.GetValueOrDefault("input") : null)
                            ?? (Guid.TryParse(source, out var srcGuid) && providers.GetValueOrDefault(srcGuid) is MixtureSourceProvider ms
                                ? result.Sources.GetValueOrDefault(ms.IsUnder ? "under" : "input") : null)
                            ?? Snapshot(null, false, fieldId: key, fieldType: field.FieldType);
                    }
                    step.Inputs[key] = CloneValueWithSource(snapshot, field.FieldType, source);
                }
                else
                {
                    step.Inputs[key] = Snapshot(field switch
                    {
                        StaticEffectArgumentField s => s.Value,
                        DynamicEffectParamField d => d.StaticFallbackValue,
                        _ => field.GetGetter()?.Invoke(),
                    }, image: false, fieldId: key, fieldType: field.FieldType);
                }
            }
        }

        private static EffectBindingPreviewValue CloneValueWithSource(EffectBindingPreviewValue snapshot, EffectArgumentFieldType fieldType, string? source) => new()
        {
            Text = snapshot.Text,
            Png = snapshot.Png,
            Inactive = snapshot.Inactive,
            IsVector = snapshot.IsVector,
            FieldType = string.IsNullOrWhiteSpace(snapshot.FieldType) ? fieldType.BaseType().ToString() : snapshot.FieldType,
            ValueKind = snapshot.ValueKind,
            JsonValue = snapshot.JsonValue,
            ImageWidth = snapshot.ImageWidth,
            ImageHeight = snapshot.ImageHeight,
            AudioWav = snapshot.AudioWav,
            Error = snapshot.Error,
            SourceId = source,
        };

        private void ReportError(Exception ex, Guid? providerId = null, string? fieldId = null)
        {
            var origin = EffectProviderFailure.Read(ex);
            providerId = origin.ProviderId ?? providerId;
            fieldId = origin.FieldId ?? fieldId;
            var message = EffectProviderFailure.Describe(ex);
            result.Error ??= message;
            if (!result.Diagnostics.Any(d => d.ProviderId == (providerId ?? Guid.Empty) && d.FieldId == fieldId && d.Message == message))
                result.Diagnostics.Add(new() { ProviderId = providerId ?? Guid.Empty, FieldId = fieldId, Message = message });
        }

        private EffectBindingPreviewValue Snapshot(object? value, bool image = true, Guid? providerId = null,
            string? fieldId = null, EffectArgumentFieldType fieldType = EffectArgumentFieldType.Unknown)
        {
            token.ThrowIfCancellationRequested();
            if (request.RecordSteps)
            {
                bool inactive = value is null || ReferenceEquals(value, EffectBranchState.Inactive);
                try
                {
                    var rich = EffectTryoutRunner.SnapshotValue(
                        fieldId ?? "", fieldId ?? "", fieldType, inactive ? null : value, inactive,
                        Width, Height, MaxPreviewDimension, Math.Max(1u, owner.Duration), frame, token, includeMedia: image);
                    if (!string.IsNullOrWhiteSpace(rich.Error))
                        result.Diagnostics.Add(new() { ProviderId = providerId ?? Guid.Empty, FieldId = fieldId, Message = rich.Error });
                    return new EffectBindingPreviewValue
                    {
                        Text = rich.Text,
                        Png = rich.Png,
                        Inactive = rich.Inactive,
                        IsVector = rich.IsVector,
                        FieldType = rich.FieldType,
                        ValueKind = rich.ValueKind,
                        JsonValue = rich.JsonValue,
                        ImageWidth = rich.ImageWidth,
                        ImageHeight = rich.ImageHeight,
                        AudioWav = rich.AudioWav,
                        Error = rich.Error,
                    };
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    Log(ex, "Snapshot effect binding preview", this);
                    ReportError(ex, providerId, fieldId);
                    return new EffectBindingPreviewValue
                    {
                        Text = EffectProviderFailure.Describe(ex),
                        Error = EffectProviderFailure.Describe(ex),
                        ValueKind = "Error",
                        FieldType = fieldType == EffectArgumentFieldType.Unknown ? "" : fieldType.BaseType().ToString(),
                    };
                }
            }

            var snapshot = new EffectBindingPreviewValue
            {
                Inactive = value is null,
                IsVector = value is VectorPicture,
                Text = value switch
                {
                    null => "-",
                    IPicture p => $"{p.Width}×{p.Height}",
                    VectorPicture => "Vector",
                    IAudioSamples a => $"{a.SampleCount} / {a.SamplePerSecond} Hz / {a.channelCount} ch",
                    ISpeedVarianceProvider speed => speed.Name,
                    float f => f.ToString("0.####", CultureInfo.InvariantCulture),
                    double d => d.ToString("0.####", CultureInfo.InvariantCulture),
                    bool b => b ? "true" : "false",
                    _ => value.ToString() ?? "-",
                },
            };
            if (!image) return snapshot;
            try
            {
                using var raster = value is VectorPicture vector
                    ? IVectorContentClip.GlobalDefaultRasterizer.Convert(vector, Width, Height, true, cancellationToken: token) : null;
                if ((raster ?? value as IPicture) is not { } picture) return snapshot;
                double scale = Math.Min(1, 512d / Math.Max(picture.Width, picture.Height));
                using var resized = scale < 1 ? picture.Resize(Math.Max(1, (int)(picture.Width * scale)), Math.Max(1, (int)(picture.Height * scale)), false) : null;
                using var downloaded = (resized ?? picture) is IHwAccelPicture gpu ? gpu.Download() : null;
                snapshot.Png = PreviewFrameData.ToPng(downloaded ?? resized ?? picture);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                Log(ex, "Snapshot effect binding preview", this);
                ReportError(ex, providerId, fieldId);
            }
            return snapshot;
        }
    }
}
