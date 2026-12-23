using projectFrameCut.Drawing.Base;
using projectFrameCut.Drawing.Text.Entry;
using projectFrameCut.Drawing.Vector;
using projectFrameCut.Render.Contracts;
using projectFrameCut.Render.RenderAPIBase.ClipAndTrack;
using projectFrameCut.Render.RenderAPIBase.EffectAndMixture;
using projectFrameCut.Shared;
using System.Runtime.CompilerServices;
using System.Text.Json;

namespace projectFrameCut.Render.PluginIsolation;

internal static class RemoteEffectFactory
{
    public static IEffect Create(IPluginIsolationSession session, IsolationEffectDescriptor descriptor, Dictionary<string, Func<object>>? dynamicGetters = null)
    {
        IEffect effect = descriptor.IsFullDynamic ? new RemoteFullDynamicEffect(session, descriptor) : descriptor.HasMultipleOutputs
            ? descriptor.EffectType == (int)EffectType.ContinuousEffect
                ? new RemoteContinuousMultipleOutputEffect(session, descriptor) : new RemoteMultipleOutputEffect(session, descriptor)
            : descriptor.EffectType switch
        {
            (int)EffectType.NormalEffect when descriptor.IsColorAdjust => new RemoteColorAdjustEffect(session, descriptor),
            (int)EffectType.NormalEffect => new RemoteNormalEffect(session, descriptor),
            (int)EffectType.ContinuousEffect => new RemoteContinuousEffect(session, descriptor),
            (int)EffectType.Transform => new RemoteTransformEffect(session, descriptor),
            (int)EffectType.MixtureProvider => new RemoteMixture(session, descriptor),
            (int)EffectType.SourceReplacement => new RemoteSourceReplacementEffect(session, descriptor),
            (int)EffectType.AudioNormalEffect => new RemoteAudioNormalEffect(session, descriptor),
            (int)EffectType.AudioContinuousEffect => new RemoteAudioContinuousEffect(session, descriptor),
            (int)EffectType.TextEffect => new RemoteTextEffect(session, descriptor),
            (int)EffectType.VectorComponentEffect => new RemoteVectorComponentEffect(session, descriptor),
            (int)EffectType.VectorPictureEffect => new RemoteVectorPictureEffect(session, descriptor),
            (int)EffectType.ContinuousTextEffect => new RemoteContinuousTextEffect(session, descriptor),
            (int)EffectType.SpeedVarianceProvider => new RemoteSpeedVarianceProvider(session, descriptor),
            (int)EffectType.ClipPositionProvider => new RemoteClipPositionProvider(session, descriptor),
            (int)EffectType.ContinuousClipPositionProvider => new RemoteContinuousClipPositionProvider(session, descriptor),
            (int)EffectType.NonIPictureOutputValueProvider => new RemoteValueProviderEffect(session, descriptor),
            _ => throw new NotSupportedException($"Remote effect kind '{descriptor.EffectType}' is not supported."),
        };
        if (effect is RemoteEffectBase remote && dynamicGetters is not null)
            remote.SetDynamicGetters(dynamicGetters);
        return effect;
    }
}

internal class RemoteMultipleOutputEffect(IPluginIsolationSession session, IsolationEffectDescriptor descriptor)
    : RemoteEffectBase(session, descriptor), IMultipleOutputEffect
{
    public IReadOnlyDictionary<string, object?> ComputeOutputs(EffectExecutionContext context) =>
        Compute(context) as IReadOnlyDictionary<string, object?> ?? throw new InvalidDataException("The remote effect returned no output map.");
}

internal sealed class RemoteContinuousMultipleOutputEffect(IPluginIsolationSession session, IsolationEffectDescriptor descriptor)
    : RemoteMultipleOutputEffect(session, descriptor), IContinuousEffect
{
    public int StartPoint { get; set; } = descriptor.StartPoint;
    public int EndPoint { get; set; } = descriptor.EndPoint;
    public bool IsScoped { get; set; } = descriptor.IsScoped;
    public IPicture Render(IPicture source, float progress, int width, int height) => throw new NotSupportedException("Select a named output port.");
}

internal sealed class RemoteTransformEffect(IPluginIsolationSession session, IsolationEffectDescriptor descriptor) : RemoteEffectBase(session, descriptor), ITransform
{
    public TransformDefinition Definition => (TransformDefinition)descriptor.TransformDefinition;

    public IPicture Render(IPicture left, IPicture? right, float progress, TransformSide side, int targetWidth, int targetHeight)
    {
        var request = IsolationEffectFrameRequestFactory.Create(left, targetWidth, targetHeight, right);
        request.Progress = progress;
        request.TransformSide = (int)side;
        return Process(RenderOperation.IsolationProcessTransformEffect, request, left);
    }

    public IAudioSamples Render(IAudioSamples left, IAudioSamples? right, long sampleOffset, long durationSamples, TransformSide side)
    {
        var values = new Dictionary<string, IsolationValue>();
        foreach (var id in DynamicProviderIds)
        {
            var value = GetDynamicValue(id);
            if (value is not null) values[id] = IsolationValueConverter.FromObject(value);
        }
        return RemoteEffectInvoke.ProcessAudio(Session, ObjectId, left, 0, right, sampleOffset, durationSamples, side, CreateState(), values);
    }
}

internal sealed class RemoteAudioNormalEffect(IPluginIsolationSession session, IsolationEffectDescriptor descriptor) : RemoteEffectBase(session, descriptor), IAudioNormalEffect
{
    public IAudioSamples Process(IAudioSamples input) => ProcessAudio(input, 0);
    private IAudioSamples ProcessAudio(IAudioSamples input, float progress) => RemoteEffectInvoke.ProcessAudio(Session, ObjectId, input, progress);
}

internal sealed class RemoteAudioContinuousEffect : RemoteEffectBase, IAudioContinuousEffect
{
    public RemoteAudioContinuousEffect(IPluginIsolationSession session, IsolationEffectDescriptor descriptor) : base(session, descriptor)
    {
        StartPoint = descriptor.StartPoint;
        EndPoint = descriptor.EndPoint;
    }

    public int StartPoint { get; set; }
    public int EndPoint { get; set; }
    public IAudioSamples Process(IAudioSamples input, float index) => RemoteEffectInvoke.ProcessAudio(Session, ObjectId, input, index);
}

internal sealed class RemoteVectorComponentEffect(IPluginIsolationSession session, IsolationEffectDescriptor descriptor) : RemoteEffectBase(session, descriptor), IVectorComponentEffect
{
    public projectFrameCut.Render.RenderAPIBase.VectorContent.IVectorComponent Process(projectFrameCut.Render.RenderAPIBase.VectorContent.IVectorComponent source, float progress)
    {
        var request = new IsolationEffectInvokeRequest
        {
            ObjectId = ObjectId, Json = JsonSerializer.Serialize(source), Progress = progress, State = CreateState(),
            VectorElements = source.FromPlugin == FromPlugin || source.FromPlugin == "projectFrameCut.Render.Plugins.InternalPluginBase" ? [] : source.ComputeAll().Select(e => new IsolationVectorElement
            {
                RelativeX = e.RelativeX, RelativeY = e.RelativeY, BaseX = e.BaseX, BaseY = e.BaseY,
                Rotation = e.Rotation, LayerIndex = e.LayerIndex, UseUniformScale = e.UseUniformScale,
                SourceClipId = e is projectFrameCut.Render.RenderAPIBase.VectorContent.IVectorClipElementTag tag ? tag.SourceClipId.ToString() : "",
                Segments = e.Draw().Select(s => new IsolationVectorSegment { TypeName = s.GetType().Name, Json = JsonSerializer.Serialize(s, s.GetType()) }).ToList()
            }).ToList(),
            Value = (uint)Convert.ToSingle(ValueProviderFrameContext.Get(ValueProviderFrameContext.BuiltInFrameProviderId) ?? 0f)
        };
        var response = Invoke<IsolationEffectInvokeRequest, IsolationVectorComponentDescriptor>(RenderOperation.IsolationProcessVectorComponentEffect, request);
        using var remote = new RemoteVectorComponent(Session, response);
        var serializer = Type.GetType("projectFrameCut.Render.VectorContent.VectorComponentSerializer, projectFrameCut.Render", throwOnError: true)!;
        return (projectFrameCut.Render.RenderAPIBase.VectorContent.IVectorComponent)serializer.GetMethod("Restore")!
            .Invoke(null, [JsonSerializer.SerializeToElement<projectFrameCut.Render.RenderAPIBase.VectorContent.IVectorComponent>(remote)])!;
    }
}

internal sealed class RemoteVectorPictureEffect(IPluginIsolationSession session, IsolationEffectDescriptor descriptor) : RemoteEffectBase(session, descriptor), IVectorPictureEffect
{
    public VectorPicture Process(VectorPicture source, float progress)
    {
        var request = new IsolationEffectInvokeRequest
        {
            ObjectId = ObjectId, State = CreateState(), Progress = progress, ClipProgress = progress,
            VectorElements = VectorPictureCodec.Encode(source),
            Value = (uint)Convert.ToSingle(ValueProviderFrameContext.Get(ValueProviderFrameContext.BuiltInFrameProviderId) ?? 0f)
        };
        return VectorPictureCodec.Decode(Invoke<IsolationEffectInvokeRequest, IsolationVectorElementList>(
            RenderOperation.IsolationProcessVectorPictureEffect, request).Elements);
    }
}

internal sealed class RemoteTextEffect(IPluginIsolationSession session, IsolationEffectDescriptor descriptor) : RemoteEffectBase(session, descriptor), ITextEffect
{
    public TextEntry[] Process(TextEntry[] source) => ProcessText(source, 0);
}

internal sealed class RemoteContinuousTextEffect : RemoteEffectBase, IContinuousTextEffect
{
    public RemoteContinuousTextEffect(IPluginIsolationSession session, IsolationEffectDescriptor descriptor) : base(session, descriptor)
    {
        StartPoint = descriptor.StartPoint;
        EndPoint = descriptor.EndPoint;
        IsScoped = descriptor.IsScoped;
    }

    public int StartPoint { get; set; }
    public int EndPoint { get; set; }
    public bool IsScoped { get; set; }
    public TextEntry[] Process(TextEntry[] source, float progress) => ProcessText(source, progress);
}

internal sealed class RemoteSpeedVarianceProvider(IPluginIsolationSession session, IsolationEffectDescriptor descriptor) : RemoteEffectBase(session, descriptor), ISpeedVarianceProvider
{
    public uint GetTargetFrame(uint sourceFrame) => Invoke<IsolationEffectInvokeRequest, IsolationEffectInvokeResponse>(RenderOperation.IsolationMapSpeedFrame, new() { ObjectId = ObjectId, Value = sourceFrame }).Value;
    public uint GetEffectiveLength(uint length) => Invoke<IsolationEffectInvokeRequest, IsolationEffectInvokeResponse>(RenderOperation.IsolationMapSpeedLength, new() { ObjectId = ObjectId, Value = length }).Value;
    public uint GetTargetFrame(uint sourceFrame, uint length, uint? sourceLength)
        => Invoke<IsolationEffectInvokeRequest, IsolationEffectInvokeResponse>(RenderOperation.IsolationMapSpeedFrame,
            new() { ObjectId = ObjectId, Value = sourceFrame, SpeedClipLength = length, SpeedSourceLength = sourceLength }).Value;
    public uint GetEffectiveLength(uint length, uint? sourceLength)
        => Invoke<IsolationEffectInvokeRequest, IsolationEffectInvokeResponse>(RenderOperation.IsolationMapSpeedLength,
            new() { ObjectId = ObjectId, Value = length, SpeedClipLength = length, SpeedSourceLength = sourceLength }).Value;
}

internal sealed class RemoteClipPositionProvider(IPluginIsolationSession session, IsolationEffectDescriptor descriptor) : RemoteEffectBase(session, descriptor), IClipPositionProvider
{
    public bool PreserveAspectRatio => descriptor.PreserveAspectRatio;
    public ClipPositionTuple GetPosition(IClip source, int targetWidth, int targetHeight) => RemoteEffectInvoke.GetPosition(Session, ObjectId, source, 0, targetWidth, targetHeight);
}

internal sealed class RemoteContinuousClipPositionProvider(IPluginIsolationSession session, IsolationEffectDescriptor descriptor) : RemoteEffectBase(session, descriptor), IContinuousClipPositionProvider
{
    public bool PreserveAspectRatio => descriptor.PreserveAspectRatio;
    public ClipPositionTuple GetPosition(IClip source, uint index, int targetWidth, int targetHeight) => RemoteEffectInvoke.GetPosition(Session, ObjectId, source, index, targetWidth, targetHeight);
}

internal sealed class RemoteValueProviderEffect : RemoteEffectBase, IValueProviderEffect
{
    private readonly IsolationFieldDescriptor _field;

    public RemoteValueProviderEffect(IPluginIsolationSession session, IsolationEffectDescriptor descriptor) : base(session, descriptor)
        => _field = descriptor.ValueField ?? throw new InvalidDataException("The remote value provider has no field descriptor.");

    string IEffectArgumentField.Id => _field.Id;
    string IEffectArgumentField.TypeName => _field.TypeName;
    string IEffectArgumentField.FromPlugin => _field.FromPlugin;
    public bool IsDynamic => true;
    public EffectArgumentFieldType FieldType => (EffectArgumentFieldType)_field.FieldType;
    public EffectPortTypeContract? TypeContract => IsolationFieldTypeCodec.ReadContract(_field.TypeContract);
    public object? DataFormat => IsolationFieldTypeCodec.ReadDataFormat(_field);
    public string DefaultValue { get => _field.DefaultValue; set => _field.DefaultValue = value; }
    public string MinValue { get => _field.MinimumValue; set => _field.MinimumValue = value; }
    public string MaxValue { get => _field.MaximumValue; set => _field.MaximumValue = value; }
    public string[]? PresetOptions { get => _field.PresetOptions.ToArray(); set => _field.PresetOptions = value?.ToList() ?? []; }
    public string? Remarks { get => string.IsNullOrEmpty(_field.Remarks) ? null : _field.Remarks; set => _field.Remarks = value ?? string.Empty; }
    public bool IsDynamicAtRenderTime => true;
    public Func<object> GetGetter() => () =>
    {
        var progress = Convert.ToSingle(ValueProviderFrameContext.Get(ValueProviderFrameContext.BuiltInProgressProviderId) ?? 0f);
        return Compute(new()
        {
            FrameIndex = (uint)Convert.ToSingle(ValueProviderFrameContext.Get(ValueProviderFrameContext.BuiltInFrameProviderId) ?? 0f),
            Progress = progress, ClipProgress = progress,
        })!;
    };
}

internal static class RemoteEffectInvoke
{
    public static IAudioSamples ProcessAudio(IPluginIsolationSession session, long objectId, IAudioSamples input, float progress,
        IAudioSamples? right = null, long sampleOffset = 0, long durationSamples = 0, TransformSide side = TransformSide.Left,
        IsolationEffectMutableState? state = null, Dictionary<string, IsolationValue>? dynamicValues = null)
    {
        var data = AudioPayloadCodec.Encode(input);
        var lease = session.Payloads.PublishAsync(data, session.PreferredPayloadKind).AsTask().GetAwaiter().GetResult();
        IsolationPayloadLease? rightLease = null;
        try
        {
            if (right is not null)
                rightLease = session.Payloads.PublishAsync(AudioPayloadCodec.Encode(right), session.PreferredPayloadKind).AsTask().GetAwaiter().GetResult();
            var response = session.InvokeAsync<IsolationEffectInvokeRequest, IsolationAudioSamplesResponse>(RenderOperation.IsolationProcessAudioEffect, new()
            {
                ObjectId = objectId,
                Audio = lease.Reference,
                RightAudio = rightLease?.Reference,
                SampleOffset = sampleOffset,
                DurationSamples = durationSamples,
                TransformSide = (int)side,
                State = state ?? new(),
                DynamicValues = dynamicValues ?? [],
                Value = (uint)Convert.ToSingle(ValueProviderFrameContext.Get(ValueProviderFrameContext.BuiltInFrameProviderId) ?? 0f),
                ClipProgress = Convert.ToSingle(ValueProviderFrameContext.Get(ValueProviderFrameContext.BuiltInProgressProviderId) ?? 0f),
                Progress = progress,
                ChannelCount = input.channelCount,
                SamplePerSecond = input.SamplePerSecond,
                SampleCount = input.SampleCount,
            }).AsTask().GetAwaiter().GetResult();
            try { return AudioPayloadCodec.ReadAsync(response, session.Payloads, default).AsTask().GetAwaiter().GetResult(); }
            finally { session.Payloads.ReleaseAsync(response.Samples).AsTask().GetAwaiter().GetResult(); }
        }
        finally
        {
            if (rightLease is not null) rightLease.DisposeAsync().AsTask().GetAwaiter().GetResult();
            lease.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    public static TextEntry[] ProcessText(IPluginIsolationSession session, long objectId, TextEntry[] input, float progress)
    {
        var response = session.InvokeAsync<IsolationEffectInvokeRequest, IsolationEffectInvokeResponse>(RenderOperation.IsolationProcessTextEffect,
            new() { ObjectId = objectId, Json = JsonSerializer.Serialize(input), Progress = progress }).AsTask().GetAwaiter().GetResult();
        return JsonSerializer.Deserialize<TextEntry[]>(response.Json) ?? [];
    }

    public static ClipPositionTuple GetPosition(IPluginIsolationSession session, long objectId, IClip clip, uint index, int width, int height)
    {
        var response = session.InvokeAsync<IsolationEffectInvokeRequest, IsolationEffectInvokeResponse>(RenderOperation.IsolationGetClipPosition, new()
        {
            ObjectId = objectId,
            Clip = IsolationClipSnapshotFactory.Create(clip),
            Value = index,
            TargetWidth = width,
            TargetHeight = height,
        }).AsTask().GetAwaiter().GetResult();
        return new(response.TargetX, response.TargetY, response.TargetWidth, response.TargetHeight, response.IsDelta, response.Rotation, response.Opacity);
    }
}

internal abstract class RemoteEffectBase : IEffect, IDisposable
{
    public bool IsDeterministic { get; }
    public bool IsPictureTransportBoundary => true;

    private int disposed;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        try
        {
            Session.InvokeAsync<IsolationReleaseObjectRequest, EmptyResponse>(RenderOperation.IsolationReleaseObject,
                new() { ObjectId = ObjectId }).AsTask().GetAwaiter().GetResult();
        }
        catch (Exception ex) { Logger.Log(ex, $"Release isolated effect '{TypeName}'", this); }
    }
    protected readonly IPluginIsolationSession Session;
    protected readonly long ObjectId;
    protected readonly List<string> DynamicProviderIds;
    private Dictionary<string, Func<object>> _dynamicGetters = [];

    protected RemoteEffectBase(IPluginIsolationSession session, IsolationEffectDescriptor descriptor)
    {
        Session = session;
        ObjectId = descriptor.ObjectId;
        DynamicProviderIds = descriptor.DynamicProviderIds;
        FromPlugin = descriptor.FromPlugin;
        TypeName = descriptor.TypeName;
        IsDeterministic = descriptor.IsDeterministic;
        TypeOfEffect = (EffectType)descriptor.EffectType;
        ImplementType = (EffectImplementType)descriptor.ImplementType;
        Name = descriptor.Name;
        Id = descriptor.InstanceId;
        Enabled = descriptor.Enabled;
        Index = descriptor.Index;
        IsReorderable = descriptor.IsReorderable;
        CanProcessFromCanvas = descriptor.CanProcessFromCanvas;
        RelativeWidth = descriptor.RelativeWidth;
        RelativeHeight = descriptor.RelativeHeight;
        Parameters = descriptor.Parameters.ToDictionary(x => x.Key, x => IsolationValueConverter.ToObject(x.Value)!);
    }

    public string FromPlugin { get; }
    public string TypeName { get; }
    public EffectType TypeOfEffect { get; }
    public EffectImplementType ImplementType { get; }
    public string Name { get; set; }
    public string Id { get; set; }
    public Dictionary<string, object> Parameters { get; }
    public bool Enabled { get; set; }
    public int Index { get; set; }
    public bool IsReorderable { get; }
    public bool CanProcessFromCanvas { get; }
    public int RelativeWidth { get; set; }
    public int RelativeHeight { get; set; }
    public string? BindedEffectProvidingSystemID { get; set; }

    public IEffect WithPictureType<TPicture>() where TPicture : IPicture
    {
        var format = PictureDataFormats.FromType<TPicture>();
        if (format == PictureDataFormat.Unknown) return this;
        var descriptor = Session.InvokeAsync<IsolationEffectImplementationCatalogItem, IsolationEffectDescriptor>(
            RenderOperation.IsolationCreateEffectImplementation, new()
            {
                TypeName = TypeName, ImplementType = (int)ImplementType, PictureDataFormat = (int)format,
            }).AsTask().GetAwaiter().GetResult();
        return TypedPictureEffect.CreateTransport<TPicture>(RemoteEffectFactory.Create(Session, descriptor));
    }

    public IEffect WithParameters(Dictionary<string, object> parameters)
    {
        var dynamicParameters = new Dictionary<string, string>();
        var dynamicGetters = new Dictionary<string, Func<object>>();
        var staticParameters = new Dictionary<string, IsolationValue>();
        foreach (var item in parameters)
        {
            if (item.Value is Func<object> getter)
            {
                var id = Guid.NewGuid().ToString();
                dynamicParameters[item.Key] = id;
                dynamicGetters[id] = getter;
            }
            else
            {
                staticParameters[item.Key] = IsolationValueConverter.FromObject(item.Value);
            }
        }
        var descriptor = Invoke<IsolationCloneEffectRequest, IsolationEffectDescriptor>(RenderOperation.IsolationCloneEffect, new()
        {
            ObjectId = ObjectId,
            Parameters = staticParameters,
            DynamicParameters = dynamicParameters,
        });
        return RemoteEffectFactory.Create(Session, descriptor, dynamicGetters);
    }

    internal void SetDynamicGetters(Dictionary<string, Func<object>> getters) => _dynamicGetters = getters;

    public object? Compute(EffectExecutionContext context) => ComputeCore(context);

    protected object? ComputeCore(EffectExecutionContext context, FullDynamicEffectContext? dynamicContext = null, string port = "", bool inspect = false)
    {
        List<IsolationPayloadLease> leases = [];
        var request = new IsolationEffectComputeRequest
        {
            Frame = new()
            {
                ObjectId = ObjectId, State = CreateState(), TargetFrame = context.FrameIndex,
                Progress = context.Progress, ClipProgress = context.ClipProgress,
                TargetWidth = context.TargetWidth, TargetHeight = context.TargetHeight,
                Clip = context.Clip is null ? null : IsolationClipSnapshotFactory.Create(context.Clip),
            },
            ParameterNames = context.Parameters.Keys.ToList(),
            AudioSampleIndex = context.AudioSampleIndex,
            RelativeWidth = context.RelativeWidth, RelativeHeight = context.RelativeHeight,
            InputTypes = context.InputTypes.ToDictionary(p => p.Key, p => (int)p.Value),
        };
        if (dynamicContext is not null)
        {
            request.FullDynamic = new()
            {
                Inspect = inspect, Port = port, InvocationId = dynamicContext.InvocationId.ToString(),
                InputStates = dynamicContext.InputTypes.Keys.ToDictionary(k => k, k => (int)dynamicContext.PeekInput(k).State),
                InputErrors = dynamicContext.InputTypes.Keys.Where(k => dynamicContext.PeekInput(k).Error is not null)
                    .ToDictionary(k => k, k => dynamicContext.PeekInput(k).Error!.Message),
                OutputTypes = dynamicContext.OutputTypes.ToDictionary(p => p.Key, p => (int)p.Value),
                OutputContracts = dynamicContext.OutputContracts.Where(p => p.Value is not null).ToDictionary(p => p.Key, p => IsolationFieldTypeCodec.WriteContract(p.Value)!),
                Metadata = dynamicContext.Metadata.ToDictionary(p => p.Key, p => IsolationValueConverter.FromObject(p.Value)),
                Variables = dynamicContext.Services.Variables.ToDictionary(p => p.Key.ToString(), p => IsolationValueConverter.FromObject(p.Value)),
            };
        }
        IsolationPayloadReference Publish(IPicture picture)
        {
            var lease = PicturePayloadCodec.WriteAsync(picture, Session.Payloads, Session.PreferredPayloadKind, context.CancellationToken).AsTask().GetAwaiter().GetResult();
            leases.Add(lease);
            return lease.Reference;
        }
        void AddValue(string key, object? value)
        {
            if (value is IPicture picture) request.Frame.DynamicPictures[key] = Publish(picture);
            else if (value is IAudioSamples audio)
                request.Frame.DynamicAudio[key] = AudioPayloadCodec.WriteAsync(audio, Session.Payloads, Session.PreferredPayloadKind, leases, context.CancellationToken).AsTask().GetAwaiter().GetResult();
            else request.Frame.DynamicValues[key] = IsolationValueConverter.FromObject(value);
        }
        try
        {
            if (context.Input is IPicture input) request.InputPicture = Publish(input);
            else if (context.Input is IAudioSamples audio)
                request.InputAudio = AudioPayloadCodec.WriteAsync(audio, Session.Payloads, Session.PreferredPayloadKind, leases, context.CancellationToken).AsTask().GetAwaiter().GetResult();
            else request.Input = IsolationValueConverter.FromObject(context.Input);
            foreach (var id in DynamicProviderIds) AddValue(id, GetDynamicValue(id));
            foreach (var parameter in context.Parameters) AddValue(parameter.Key, parameter.Value);
            var response = Session.InvokeAsync<IsolationEffectComputeRequest, IsolationEffectComputeResponse>(
                dynamicContext is null ? RenderOperation.IsolationComputeEffect : RenderOperation.IsolationFullDynamicEffect, request, context.CancellationToken).AsTask().GetAwaiter().GetResult();
            if (dynamicContext is not null && response.FullDynamic is { } dynamicResponse)
            {
                foreach (var i in dynamicResponse.RequestedInputs) dynamicContext.InspectInput(i);
                if (inspect) return dynamicResponse;
                foreach (var pair in dynamicResponse.VariableWrites)
                    dynamicContext.Services.WriteVariable(Guid.Parse(pair.Key), IsolationValueConverter.ToObject(pair.Value));
            }
            if (response.HasMultipleOutputs)
            {
                var outputs = new Dictionary<string, object?>();
                var pictures = new List<IPicture>();
                try
                {
                    foreach (var (key, value) in response.Values) outputs.Add(key, IsolationValueConverter.ToObject(value));
                    foreach (var (key, value) in response.Audios)
                        outputs.Add(key, AudioPayloadCodec.ReadAsync(value, Session.Payloads, context.CancellationToken).AsTask().GetAwaiter().GetResult());
                    foreach (var (key, reference) in response.Pictures)
                    {
                        var picture = PicturePayloadCodec.ReadAsync(reference, Session.Payloads, context.CancellationToken).AsTask().GetAwaiter().GetResult();
                        pictures.Add(picture);
                        outputs.Add(key, picture);
                    }
                    return outputs;
                }
                catch
                {
                    foreach (var picture in pictures) picture.Dispose();
                    throw;
                }
                finally
                {
                    foreach (var reference in response.Audios.Values)
                    {
                        try { Session.Payloads.ReleaseAsync(reference.Samples).AsTask().GetAwaiter().GetResult(); }
                        catch (Exception ex) { Logger.Log(ex, $"Release isolated audio output of '{TypeName}'", this); }
                    }
                    foreach (var reference in response.Pictures.Values)
                    {
                        try { Session.Payloads.ReleaseAsync(reference).AsTask().GetAwaiter().GetResult(); }
                        catch (Exception ex) { Logger.Log(ex, $"Release isolated output payload of '{TypeName}'", this); }
                    }
                }
            }
            if (response.Audio is { } resultAudio)
            {
                try { return AudioPayloadCodec.ReadAsync(resultAudio, Session.Payloads, context.CancellationToken).AsTask().GetAwaiter().GetResult(); }
                finally { Session.Payloads.ReleaseAsync(resultAudio.Samples).AsTask().GetAwaiter().GetResult(); }
            }
            if (response.Picture is null) return IsolationValueConverter.ToObject(response.Value);
            try { return PicturePayloadCodec.ReadAsync(response.Picture, Session.Payloads, context.CancellationToken).AsTask().GetAwaiter().GetResult(); }
            finally { Session.Payloads.ReleaseAsync(response.Picture).AsTask().GetAwaiter().GetResult(); }
        }
        catch (Exception ex)
        {
            Logger.Log(ex, $"Compute isolated effect '{TypeName}', frame {context.FrameIndex}", this);
            throw;
        }
        finally
        {
            foreach (var lease in leases) lease.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    protected IPicture Process(RenderOperation operation, IsolationEffectFrameRequest request, IPicture fallback)
    {
        IsolationPayloadLease? sourceLease = null;
        IsolationPayloadLease? secondLease = null;
        List<IsolationPayloadLease> dynamicLeases = [];
        try
        {
            sourceLease = PicturePayloadCodec.WriteAsync(request.SourcePicture(), Session.Payloads, Session.PreferredPayloadKind).AsTask().GetAwaiter().GetResult();
            request.Source = sourceLease.Reference;
            if (request.SecondPicture() is { } second)
            {
                secondLease = PicturePayloadCodec.WriteAsync(second, Session.Payloads, Session.PreferredPayloadKind).AsTask().GetAwaiter().GetResult();
                request.SecondSource = secondLease.Reference;
            }
            request.ObjectId = ObjectId;
            GetDynamicValues(request, dynamicLeases);
            request.State = CreateState();
            var response = Invoke<IsolationEffectFrameRequest, IsolationPictureResponse>(operation, request);
            try { return PicturePayloadCodec.ReadAsync(response.Picture, Session.Payloads).AsTask().GetAwaiter().GetResult(); }
            finally { Session.Payloads.ReleaseAsync(response.Picture).AsTask().GetAwaiter().GetResult(); }
        }
        catch (Exception ex)
        {
            projectFrameCut.Shared.Logger.Log(ex, $"Run isolated effect '{TypeName}'", this);
            throw;
        }
        finally
        {
            foreach (var lease in dynamicLeases) lease.DisposeAsync().AsTask().GetAwaiter().GetResult();
            if (secondLease is not null) secondLease.DisposeAsync().AsTask().GetAwaiter().GetResult();
            if (sourceLease is not null) sourceLease.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    protected void GetDynamicValues(IsolationEffectFrameRequest request, List<IsolationPayloadLease> leases)
    {
        foreach (var id in DynamicProviderIds)
        {
            var value = _dynamicGetters.TryGetValue(id, out var getter) ? getter() : ValueProviderFrameContext.Get(id);
            if (value is null) continue;
            if (value is IPicture picture)
            {
                var lease = PicturePayloadCodec.WriteAsync(picture, Session.Payloads, Session.PreferredPayloadKind).AsTask().GetAwaiter().GetResult();
                leases.Add(lease);
                request.DynamicPictures[id] = lease.Reference;
                continue;
            }
            if (value is IAudioSamples audio)
            {
                request.DynamicAudio[id] = AudioPayloadCodec.WriteAsync(audio, Session.Payloads, Session.PreferredPayloadKind, leases).AsTask().GetAwaiter().GetResult();
                continue;
            }
            try { request.DynamicValues[id] = IsolationValueConverter.FromObject(value); } catch (NotSupportedException) { }
        }
    }

    protected object? GetDynamicValue(string id)
        => _dynamicGetters.TryGetValue(id, out var getter) ? getter() : ValueProviderFrameContext.Get(id);

    protected IsolationEffectMutableState CreateState() => new()
    {
        Name = Name,
        InstanceId = Id,
        Enabled = Enabled,
        Index = Index,
        RelativeWidth = RelativeWidth,
        RelativeHeight = RelativeHeight,
        BoundProviderId = BindedEffectProvidingSystemID ?? string.Empty,
        StartPoint = this switch { IContinuousEffect c => c.StartPoint, IAudioContinuousEffect ac => ac.StartPoint, IContinuousTextEffect tc => tc.StartPoint, _ => 0 },
        EndPoint = this switch { IContinuousEffect c => c.EndPoint, IAudioContinuousEffect ac => ac.EndPoint, IContinuousTextEffect tc => tc.EndPoint, _ => 0 },
        IsScoped = this switch { IContinuousEffect c => c.IsScoped, IContinuousTextEffect tc => tc.IsScoped, _ => false },
        ProjectFrameRate = this is ISourceReplacementEffect s ? s.ProjectFrameRate : 0,
    };

    protected TextEntry[] ProcessText(TextEntry[] source, float progress)
        => JsonSerializer.Deserialize<TextEntry[]>(Invoke<IsolationEffectInvokeRequest, IsolationEffectInvokeResponse>(
            RenderOperation.IsolationProcessTextEffect, new()
            {
                ObjectId = ObjectId, State = CreateState(), Json = JsonSerializer.Serialize(source), Progress = progress,
                Value = (uint)Convert.ToSingle(ValueProviderFrameContext.Get(ValueProviderFrameContext.BuiltInFrameProviderId) ?? 0f),
                ClipProgress = Convert.ToSingle(ValueProviderFrameContext.Get(ValueProviderFrameContext.BuiltInProgressProviderId) ?? 0f),
            }).Json) ?? [];

    protected TResponse Invoke<TRequest, TResponse>(RenderOperation operation, TRequest request)
    {
        var leases = new List<IsolationPayloadLease>();
        try
        {
            if (request is IsolationEffectInvokeRequest invoke)
                foreach (var id in DynamicProviderIds)
                {
                    var value = GetDynamicValue(id);
                    if (value is IAudioSamples samples)
                        invoke.DynamicAudio[id] = AudioPayloadCodec.WriteAsync(samples, Session.Payloads, Session.PreferredPayloadKind, leases, ValueProviderFrameContext.CancellationToken).AsTask().GetAwaiter().GetResult();
                    else if (value is not null) invoke.DynamicValues[id] = IsolationValueConverter.FromObject(value);
                }
            return Session.InvokeAsync<TRequest, TResponse>(operation, request, ValueProviderFrameContext.CancellationToken).AsTask().GetAwaiter().GetResult();
        }
        finally
        {
            foreach (var lease in leases) lease.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }
}

internal sealed class RemoteNormalEffect(IPluginIsolationSession session, IsolationEffectDescriptor descriptor) : RemoteEffectBase(session, descriptor), INormalEffect
{
    public IPicture Render(IPicture source, int targetWidth, int targetHeight)
        => Process(RenderOperation.IsolationProcessNormalEffect, IsolationEffectFrameRequestFactory.Create(source, targetWidth, targetHeight), source);
}

internal sealed class RemoteColorAdjustEffect(IPluginIsolationSession session, IsolationEffectDescriptor descriptor) : RemoteEffectBase(session, descriptor), IColorAdjustEffect
{
    public IPicture Process(IPicture source)
        => Process(RenderOperation.IsolationProcessNormalEffect, IsolationEffectFrameRequestFactory.Create(source, source.Width, source.Height), source);
}

internal sealed class RemoteContinuousEffect : RemoteEffectBase, IContinuousEffect
{
    public RemoteContinuousEffect(IPluginIsolationSession session, IsolationEffectDescriptor descriptor) : base(session, descriptor)
    {
        StartPoint = descriptor.StartPoint;
        EndPoint = descriptor.EndPoint;
        IsScoped = descriptor.IsScoped;
    }

    public int StartPoint { get; set; }
    public int EndPoint { get; set; }
    public bool IsScoped { get; set; }

    public IPicture Render(IPicture source, float progress, int targetWidth, int targetHeight)
    {
        var request = IsolationEffectFrameRequestFactory.Create(source, targetWidth, targetHeight);
        request.Progress = progress;
        return Process(RenderOperation.IsolationProcessContinuousEffect, request, source);
    }
}

internal sealed class RemoteMixture(IPluginIsolationSession session, IsolationEffectDescriptor descriptor) : RemoteEffectBase(session, descriptor), IMixture
{
    public IPicture Mix(IPicture? basePicture, IReadOnlyList<MixtureLayer> layers, IPicture.PicturePixelMode targetPPB, int targetWidth, int targetHeight)
    {
        IPicture current = basePicture is null
            ? projectFrameCut.Drawing.Base.Picture.PictureFP16.GenerateSolidColor(targetWidth, targetHeight, Half.Zero, Half.Zero, Half.Zero, Half.Zero)
            : EffectPictureProcessing.Copy(basePicture);
        try
        {
            for (int i = 0; i < layers.Count; i++)
            {
                var layer = layers[i];
                var pos = layer.Position;
                var top = layer.Picture;
                IPicture? resized = null;
                IPicture? opApplied = null;
                try
                {
                    if (pos.TargetWidth > 0 && pos.TargetHeight > 0 && (top.Width != pos.TargetWidth || top.Height != pos.TargetHeight))
                    {
                        resized = EffectPictureProcessing.Resize(top, pos.TargetWidth, pos.TargetHeight, layer.PreserveAspect);
                        top = resized;
                    }
                    float opacity = float.IsNaN(pos.Opacity) ? 1f : Math.Clamp(pos.Opacity, 0f, 1f);
                    if (opacity < 1f)
                    {
                        opApplied = ApplyOpacity(top, (Half)opacity);
                        top = opApplied;
                    }
                    var next = Mix(current, top, targetPPB, pos.TargetX, pos.TargetY, targetWidth, targetHeight);
                    current.Dispose();
                    current = next;
                }
                finally
                {
                    opApplied?.Dispose();
                    resized?.Dispose();
                }
            }
            var result = current;
            current = null!;
            return result;
        }
        finally
        {
            current?.Dispose();
        }
    }

    private static IPicture ApplyOpacity(IPicture source, Half opacity)
    {
        var copy = EffectPictureProcessing.Copy(source);
        if (copy is IHwAccelPicture gpu)
        {
            using (gpu) copy = gpu.Download();
        }
        if (copy is IPicture<Half> fp)
        {
            var src = new PictureReadChannels<Half>(fp);
            var alpha = new Half[fp.Pixels];
            if (fp.HasAlphaChannel && !src.Alpha.IsEmpty)
                for (int i = 0; i < alpha.Length; i++) alpha[i] = src.Alpha[i] * opacity;
            else
                Array.Fill(alpha, opacity);
            fp.a = alpha;
            fp.HasAlphaChannel = true;
            return fp;
        }
        if (copy is IPicture<ushort> p16)
        {
            var src = new PictureReadChannels<ushort>(p16);
            var alpha = new Half[p16.Pixels];
            if (p16.HasAlphaChannel && !src.Alpha.IsEmpty)
                for (int i = 0; i < alpha.Length; i++) alpha[i] = src.Alpha[i] * opacity;
            else
                Array.Fill(alpha, opacity);
            p16.a = alpha;
            p16.HasAlphaChannel = true;
            return p16;
        }
        if (copy is IPicture<byte> p8)
        {
            var src = new PictureReadChannels<byte>(p8);
            var alpha = new Half[p8.Pixels];
            if (p8.HasAlphaChannel && !src.Alpha.IsEmpty)
                for (int i = 0; i < alpha.Length; i++) alpha[i] = src.Alpha[i] * opacity;
            else
                Array.Fill(alpha, opacity);
            p8.a = alpha;
            p8.HasAlphaChannel = true;
            return p8;
        }
        return copy;
    }

    public IPicture Mix(IPicture basePicture, IPicture topPicture, IPicture.PicturePixelMode targetPPB)
    {
        var request = IsolationEffectFrameRequestFactory.Create(basePicture, basePicture.Width, basePicture.Height, topPicture);
        request.TargetPixelMode = targetPPB.Value;
        return Process(RenderOperation.IsolationProcessMixture, request, basePicture);
    }

    public IPicture Mix(IPicture basePicture, IPicture topPicture, IPicture.PicturePixelMode targetPPB, int topStartX, int topStartY, int targetWidth, int targetHeight)
    {
        var request = IsolationEffectFrameRequestFactory.Create(basePicture, targetWidth, targetHeight, topPicture);
        request.TargetPixelMode = targetPPB.Value;
        request.TopStartX = topStartX;
        request.TopStartY = topStartY;
        request.UsePositionedMixture = true;
        return Process(RenderOperation.IsolationProcessMixture, request, basePicture);
    }
}

internal sealed class RemoteSourceReplacementEffect : RemoteEffectBase, ISourceReplacementEffect
{
    public RemoteSourceReplacementEffect(IPluginIsolationSession session, IsolationEffectDescriptor descriptor) : base(session, descriptor)
        => ProjectFrameRate = descriptor.ProjectFrameRate;

    public int ProjectFrameRate { get; set; }

    public bool SupportsSourceReplacement(IClip input, int targetWidth, int targetHeight)
    {
        try
        {
            return Invoke<IsolationSupportsSourceReplacementRequest, IsolationBooleanResponse>(RenderOperation.IsolationSupportsSourceReplacement, new()
            {
                ObjectId = ObjectId,
                Clip = IsolationClipSnapshotFactory.Create(input),
                TargetWidth = targetWidth,
                TargetHeight = targetHeight,
                State = CreateState(),
            }).Value;
        }
        catch { return false; }
    }

    public IPicture Compute(IClip input, IPicture source, int targetWidth, int targetHeight, uint targetFrame, IPicture.PicturePixelMode targetPPB)
    {
        var request = IsolationEffectFrameRequestFactory.Create(source, targetWidth, targetHeight);
        request.TargetFrame = targetFrame;
        request.TargetPixelMode = targetPPB.Value;
        request.Clip = IsolationClipSnapshotFactory.Create(input);
        return Process(RenderOperation.IsolationProcessSourceReplacement, request, source);
    }
}

internal static class IsolationEffectFrameRequestFactory
{
    private static readonly ConditionalWeakTable<IsolationEffectFrameRequest, Holder> Pictures = new();

    public static IsolationEffectFrameRequest Create(IPicture source, int targetWidth, int targetHeight, IPicture? second = null)
    {
        var request = new IsolationEffectFrameRequest
        {
            TargetWidth = targetWidth, TargetHeight = targetHeight,
            TargetFrame = (uint)Convert.ToSingle(ValueProviderFrameContext.Get(ValueProviderFrameContext.BuiltInFrameProviderId) ?? 0f),
            ClipProgress = Convert.ToSingle(ValueProviderFrameContext.Get(ValueProviderFrameContext.BuiltInProgressProviderId) ?? 0f)
        };
        Pictures.Add(request, new(source, second));
        return request;
    }

    public static IPicture SourcePicture(this IsolationEffectFrameRequest request) => Pictures.GetValue(request, _ => throw new InvalidOperationException()).Source;
    public static IPicture? SecondPicture(this IsolationEffectFrameRequest request) => Pictures.GetValue(request, _ => throw new InvalidOperationException()).Second;
    private sealed record Holder(IPicture Source, IPicture? Second);
}

internal static class IsolationClipSnapshotFactory
{
    public static IsolationClipSnapshot Create(IClip clip)
    {
        var metadata = new Dictionary<string, IsolationValue>();
        foreach (var item in clip.ExtraData)
            try { metadata[item.Key] = IsolationValueConverter.FromObject(item.Value); } catch (NotSupportedException) { }
        return new()
        {
            FromPlugin = clip.FromPlugin,
            ClipType = (int)clip.ClipType,
            SupportedStages = clip.SupportedStages.Select(s => (int)s).ToList(),
            TypeName = clip.TypeName,
            Id = clip.Id.ToString(),
            Name = clip.Name,
            BoundSoundTrack = clip.BindedSoundTrack,
            LayerIndex = clip.LayerIndex,
            SubLayerIndex = clip.SubLayerIndex,
            StartFrame = clip.StartFrame,
            RelativeStartFrame = clip.RelativeStartFrame,
            Duration = clip.Duration,
            TargetWidth = clip.TargetWidth,
            TargetHeight = clip.TargetHeight,
            TargetX = clip.TargetX,
            TargetY = clip.TargetY,
            Rotation = clip.Rotation,
            Opacity = clip.Opacity,
            StartingX = clip.StartingX,
            StartingY = clip.StartingY,
            FrameTime = clip.FrameTime,
            ExtendToWholeDraft = clip.ExtendToWholeDraft,
            FileName = string.IsNullOrWhiteSpace(clip.FilePath) ? string.Empty : Path.GetFileName(clip.FilePath),
            FilePath = clip.FilePath ?? string.Empty,
            NeedFilePath = clip.NeedFilePath,
            Metadata = metadata,
        };
    }
}
