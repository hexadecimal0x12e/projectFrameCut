using projectFrameCut.Drawing.Base;
using projectFrameCut.Drawing.Processing.Resizing;
using projectFrameCut.Render.Plugin;
using projectFrameCut.Render.Rendering;
using projectFrameCut.Render.RenderAPIBase.ClipAndTrack;
using projectFrameCut.Render.RenderAPIBase.Context;
using projectFrameCut.Render.RenderAPIBase.EffectAndMixture;
using projectFrameCut.Render.RenderAPIBase.Sources;
using projectFrameCut.Shared;

namespace projectFrameCut.Render.Effect;

/// <summary>
/// Base provider that exposes a registered <see cref="IVirtualVideoSource"/> or <see cref="IVirtualAudioSource"/>
/// as a pipeline source. The source argument fields are declared as input ports so they can be bound like effect inputs.
/// </summary>
public abstract class VirtualSourceProviderBase : EffectProviderBase
{
    public const string SourceTypeKey = "VirtualSourceType";
    public const string SourcePluginKey = "VirtualSourcePlugin";
    public const string VideoTypeName = "VirtualVideoSource";
    public const string AudioTypeName = "VirtualAudioSource";

    private static readonly IReadOnlyDictionary<string, ClipArgumentFieldDescriptor> NoArguments =
        new Dictionary<string, ClipArgumentFieldDescriptor>();
    private (string Type, string Plugin)? argumentFieldsKey;
    private IReadOnlyDictionary<string, ClipArgumentFieldDescriptor> argumentFields = NoArguments;
    private IReadOnlyDictionary<string, EffectArgumentFieldDescriptor> convertedFields =
        new Dictionary<string, EffectArgumentFieldDescriptor>();

    public override string FromPlugin => InternalPluginBase.InternalPluginBaseID;
    public override IReadOnlyList<EffectStage> SupportedStages => [EffectStage.Render, EffectStage.Composition];
    public override bool IsDeterministic => false;
    protected abstract bool IsAudio { get; }
    public override string TypeName => $"{LegacyTypeName}:{Uri.EscapeDataString(SourcePlugin)}:{Uri.EscapeDataString(SourceType)}";
    private string LegacyTypeName => IsAudio ? AudioTypeName : VideoTypeName;

    public static void AddFactories(Dictionary<string, Func<IEffectProvider>> factories)
    {
        foreach (var plugin in PluginManager.LoadedPlugins.Values)
        {
            try
            {
                foreach (var type in plugin.VirtualVideoSourceProvider.Keys)
                {
                    var provider = new VirtualVideoSourceProvider();
                    provider.Configure(type, plugin.PluginID);
                    var sourceType = type;
                    var pluginId = plugin.PluginID;
                    factories.TryAdd(provider.TypeName, () => CreateVideo(sourceType, pluginId));
                }
                foreach (var type in plugin.VirtualAudioSourceProvider.Keys)
                {
                    var provider = new VirtualAudioSourceProvider();
                    provider.Configure(type, plugin.PluginID);
                    var sourceType = type;
                    var pluginId = plugin.PluginID;
                    factories.TryAdd(provider.TypeName, () => CreateAudio(sourceType, pluginId));
                }
            }
            catch (Exception ex) { Logger.Log(ex, $"Register virtual source providers of plugin {plugin.PluginID}", typeof(VirtualSourceProviderBase)); }
        }
    }

    private static IEffectProvider CreateVideo(string type, string pluginId)
    {
        var provider = new VirtualVideoSourceProvider();
        provider.Configure(type, pluginId);
        return provider;
    }

    private static IEffectProvider CreateAudio(string type, string pluginId)
    {
        var provider = new VirtualAudioSourceProvider();
        provider.Configure(type, pluginId);
        return provider;
    }

    public string SourceType => MetaData.GetValueOrDefault(SourceTypeKey)?.ToString() ?? "";
    public string SourcePlugin => MetaData.GetValueOrDefault(SourcePluginKey)?.ToString() ?? "";

    protected IReadOnlyDictionary<string, ClipArgumentFieldDescriptor> SourceArguments
    {
        get
        {
            var key = (SourceType, SourcePlugin);
            if (argumentFieldsKey == key) return argumentFields;
            argumentFieldsKey = key;
            convertedFields = new Dictionary<string, EffectArgumentFieldDescriptor>();
            if (string.IsNullOrWhiteSpace(SourceType)) return argumentFields = NoArguments;
            try
            {
                return argumentFields = new Dictionary<string, ClipArgumentFieldDescriptor>(CreateArgumentFields());
            }
            catch (Exception ex)
            {
                Logger.Log(ex, $"Read arguments of virtual source '{SourceType}' from plugin '{SourcePlugin}'", this);
                return argumentFields = NoArguments;
            }
        }
    }

    protected abstract IReadOnlyDictionary<string, ClipArgumentFieldDescriptor> CreateArgumentFields();

    public void Configure(string sourceType, string sourcePlugin = "")
    {
        MetaData[SourceTypeKey] = sourceType;
        MetaData[SourcePluginKey] = sourcePlugin ?? "";
        Name = sourceType;
        argumentFieldsKey = null;
        convertedFields = new Dictionary<string, EffectArgumentFieldDescriptor>();
    }

    protected override IReadOnlyList<EffectArgumentFieldDescriptor> DefineFields() => [];
    protected override IReadOnlyDictionary<string, EffectArgumentFieldDescriptor> DefineInFields()
    {
        var args = SourceArguments;
        if (convertedFields.Count == args.Count && args.Keys.All(convertedFields.ContainsKey)) return convertedFields;
        return convertedFields = args.ToDictionary(p => p.Key, p => (EffectArgumentFieldDescriptor)Convert(p.Value));
    }

    private static EffectArgumentFieldDescriptor Convert(ClipArgumentFieldDescriptor descriptor) => new()
    {
        Id = descriptor.Id,
        DisplayName = descriptor.DisplayName,
        LocalizedNameKey = descriptor.LocalizedNameKey,
        TypeName = descriptor.TypeName,
        FromPlugin = descriptor.FromPlugin,
        FieldType = descriptor.FieldType,
        TypeContract = descriptor.TypeContract,
        DataFormat = descriptor.DataFormat,
        DefaultValue = descriptor.DefaultValue,
        MinValue = descriptor.MinValue,
        MaxValue = descriptor.MaxValue,
        PresetOptions = descriptor.PresetOptions,
        Remarks = descriptor.Remarks,
        IsDynamic = descriptor.IsDynamic,
    };

    protected IReadOnlySet<string> InitializationArguments => SourceArguments
        .Where(p => p.Value.Evaluation == ClipArgumentEvaluation.Initialization)
        .Select(p => p.Key).ToHashSet(StringComparer.Ordinal);

    public override IEffect[] Build() => [CreateEffect(BuildDynamicParameters())];
    public override IEffect[] Build(EffectImplementType implementation, Dictionary<string, object> parameters, object? dataFormat = null) =>
        [CreateEffect(parameters)];

    protected abstract IEffect CreateEffect(Dictionary<string, object> parameters);
}

public sealed class VirtualVideoSourceProvider : VirtualSourceProviderBase
{
    public VirtualVideoSourceProvider() => Name = VideoTypeName;
    protected override bool IsAudio => false;
    public override EffectType TypeOfEffect => EffectType.NormalEffect;
    public override EffectTarget Target => EffectTarget.Pipeline | EffectTarget.Video;
    protected override IReadOnlyDictionary<string, EffectArgumentFieldDescriptor> DefineOutFields() => SingleOutput(Field(OutputAnchorKey, EffectArgumentFieldType.IPicture, ""));
    protected override IReadOnlyDictionary<string, ClipArgumentFieldDescriptor> CreateArgumentFields()
    {
        using var source = PluginManager.CreateVirtualVideoSource(SourceType, SourcePlugin);
        return source.ArgumentFields;
    }
    protected override IEffect CreateEffect(Dictionary<string, object> parameters) =>
        new VirtualVideoSourceEffect(SourceType, SourcePlugin, parameters, InitializationArguments);
}

public sealed class VirtualAudioSourceProvider : VirtualSourceProviderBase
{
    public VirtualAudioSourceProvider() => Name = AudioTypeName;
    protected override bool IsAudio => true;
    public override EffectType TypeOfEffect => EffectType.AudioNormalEffect;
    public override EffectTarget Target => EffectTarget.Pipeline | EffectTarget.Audio;
    protected override IReadOnlyDictionary<string, EffectArgumentFieldDescriptor> DefineOutFields() => SingleOutput(Field(OutputAnchorKey, EffectArgumentFieldType.AudioSample, ""));
    protected override IReadOnlyDictionary<string, ClipArgumentFieldDescriptor> CreateArgumentFields()
    {
        using var source = PluginManager.CreateVirtualAudioSource(SourceType, SourcePlugin);
        return source.ArgumentFields;
    }
    protected override IEffect CreateEffect(Dictionary<string, object> parameters) =>
        new VirtualAudioSourceEffect(SourceType, SourcePlugin, parameters, InitializationArguments);
}

internal static class VirtualSourceArgumentReader
{
    public static Dictionary<string, object> Read(IReadOnlyDictionary<string, object> parameters, IReadOnlySet<string>? initialization = null,
        bool initializationOnly = false)
    {
        var result = new Dictionary<string, object>(StringComparer.Ordinal);
        foreach (var (key, raw) in parameters)
        {
            if (initialization is not null && initialization.Contains(key) != initializationOnly) continue;
            object? value = DynamicParam.Resolve<object?>(raw, null);
            if (value is not null) result[key] = value;
        }
        return result;
    }

    public static bool SameArguments(IReadOnlyDictionary<string, object> a, IReadOnlyDictionary<string, object> b)
    {
        if (a.Count != b.Count) return false;
        foreach (var (key, value) in a)
            if (!b.TryGetValue(key, out var other) || !Equals(value, other)) return false;
        return true;
    }
}

public sealed class VirtualVideoSourceEffect : IEffect, IDisposable
{
    private readonly string sourceType, sourcePlugin;
    private readonly IReadOnlySet<string> initializationArguments;
    private readonly Lock gate = new();
    private IVirtualVideoSource? source;
    private Dictionary<string, object>? lastInitialization;
    private int width, height;
    private bool disposed;

    public VirtualVideoSourceEffect(string sourceType, string sourcePlugin, Dictionary<string, object> parameters,
        IReadOnlySet<string> initializationArguments)
    {
        this.sourceType = sourceType;
        this.sourcePlugin = sourcePlugin;
        this.initializationArguments = initializationArguments;
        Parameters = parameters;
    }

    public bool IsDeterministic => false;
    public bool AcceptsHwAccelPictures => false;
    public string TypeName => VirtualSourceProviderBase.VideoTypeName;
    public string FromPlugin => InternalPluginBase.InternalPluginBaseID;
    public EffectType TypeOfEffect => EffectType.NormalEffect;
    public EffectImplementType ImplementType => EffectImplementType.NotSpecified;
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string Name { get; set; } = VirtualSourceProviderBase.VideoTypeName;
    public bool Enabled { get; set; } = true;
    public int Index { get; set; }
    public int RelativeWidth { get; set; }
    public int RelativeHeight { get; set; }
    public bool IsReorderable => false;
    public string? BindedEffectProvidingSystemID { get; set; }
    public Dictionary<string, object> Parameters { get; set; }

    public IEffect WithParameters(Dictionary<string, object> parameters) =>
        new VirtualVideoSourceEffect(sourceType, sourcePlugin, parameters, initializationArguments);

    public object? Compute(EffectExecutionContext context)
    {
        context.CancellationToken.ThrowIfCancellationRequested();
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            var initialization = VirtualSourceArgumentReader.Read(Parameters, initializationArguments, true);
            var runtime = VirtualSourceArgumentReader.Read(Parameters, initializationArguments, false);
            var clip = context.Clip ?? ValueProviderFrameContext.CurrentClip;
            if (source is null || lastInitialization is null || !VirtualSourceArgumentReader.SameArguments(lastInitialization, initialization))
            {
                if (source is null)
                {
                    source = PluginManager.CreateVirtualVideoSource(sourceType, sourcePlugin);
                    width = context.TargetWidth > 0 ? context.TargetWidth : context.RelativeWidth > 0 ? context.RelativeWidth : 1920;
                    height = context.TargetHeight > 0 ? context.TargetHeight : context.RelativeHeight > 0 ? context.RelativeHeight : 1080;
                }
                try
                {
                    var secondsPerFrame = clip is { FrameTime: > 0 } && float.IsFinite(clip.FrameTime)
                        ? clip.FrameTime : IRenderContext.Current?.TargetSecondPerFrame ?? 1d / 30;
                    source.Init(width, height, Math.Max(1, (int)Math.Ceiling(1d / secondsPerFrame)), GetDuration(clip),
                        IPicture.PicturePixelMode.Float16Picture, initialization);
                }
                catch
                {
                    source.Dispose();
                    source = null;
                    lastInitialization = null;
                    throw;
                }
                lastInitialization = initialization;
            }
            uint duration = GetDuration(clip);
            uint index = clip is not null && context.FrameIndex >= clip.StartFrame ? context.FrameIndex - clip.StartFrame : context.FrameIndex;
            if (duration > 0 && index >= duration) index = duration - 1;
            IPicture picture = source!.Generate(index, true, runtime);
            try
            {
                if (picture.Width != width || picture.Height != height)
                {
                    var resized = picture.Resize(width, height, true);
                    if (!ReferenceEquals(resized, picture)) picture.Dispose();
                    picture = resized;
                }
                if (picture.BitPerPixel != IPicture.PicturePixelMode.Float16Picture)
                {
                    var converted = picture.ToBitPerPixel(IPicture.PicturePixelMode.Float16Picture);
                    if (!ReferenceEquals(converted, picture)) picture.Dispose();
                    picture = converted;
                }
                return picture;
            }
            catch
            {
                picture.Dispose();
                throw;
            }
        }
    }

    private static uint GetDuration(IClip? clip)
    {
        if (clip is null) return 1;
        uint duration = clip.Duration;
        if (duration == 0)
        {
            try { duration = clip.GetEffectiveDuration(); }
            catch { duration = 1; }
        }
        return Math.Max(1u, duration);
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            source?.Dispose();
            source = null;
        }
    }
}

public sealed class VirtualAudioSourceEffect : IEffect, IDisposable
{
    private readonly string sourceType, sourcePlugin;
    private readonly IReadOnlySet<string> initializationArguments;
    private readonly Lock gate = new();
    private IVirtualAudioSource? source;
    private Dictionary<string, object>? lastInitialization;
    private int samplePerSecond, channelCount;
    private bool disposed;

    public VirtualAudioSourceEffect(string sourceType, string sourcePlugin, Dictionary<string, object> parameters,
        IReadOnlySet<string> initializationArguments)
    {
        this.sourceType = sourceType;
        this.sourcePlugin = sourcePlugin;
        this.initializationArguments = initializationArguments;
        Parameters = parameters;
    }

    public bool IsDeterministic => false;
    public string TypeName => VirtualSourceProviderBase.AudioTypeName;
    public string FromPlugin => InternalPluginBase.InternalPluginBaseID;
    public EffectType TypeOfEffect => EffectType.AudioNormalEffect;
    public EffectImplementType ImplementType => EffectImplementType.NotSpecified;
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string Name { get; set; } = VirtualSourceProviderBase.AudioTypeName;
    public bool Enabled { get; set; } = true;
    public int Index { get; set; }
    public int RelativeWidth { get; set; }
    public int RelativeHeight { get; set; }
    public bool IsReorderable => false;
    public string? BindedEffectProvidingSystemID { get; set; }
    public Dictionary<string, object> Parameters { get; set; }

    public IEffect WithParameters(Dictionary<string, object> parameters) =>
        new VirtualAudioSourceEffect(sourceType, sourcePlugin, parameters, initializationArguments);

    public object? Compute(EffectExecutionContext context)
    {
        context.CancellationToken.ThrowIfCancellationRequested();
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            var initialization = VirtualSourceArgumentReader.Read(Parameters, initializationArguments, true);
            var runtime = VirtualSourceArgumentReader.Read(Parameters, initializationArguments, false);
            var clip = context.Clip ?? ValueProviderFrameContext.CurrentClip;
            if (source is null || lastInitialization is null || !VirtualSourceArgumentReader.SameArguments(lastInitialization, initialization))
            {
                source ??= PluginManager.CreateVirtualAudioSource(sourceType, sourcePlugin);
                samplePerSecond = ValueProviderFrameContext.AudioSamplePerSecond.Value > 0 ? ValueProviderFrameContext.AudioSamplePerSecond.Value : 48000;
                channelCount = ValueProviderFrameContext.AudioChannelCount.Value > 0 ? ValueProviderFrameContext.AudioChannelCount.Value : 2;
                try
                {
                    source.Init(samplePerSecond, channelCount, GetDurationSamples(clip, samplePerSecond), initialization);
                }
                catch
                {
                    source.Dispose();
                    source = null;
                    lastInitialization = null;
                    throw;
                }
                lastInitialization = initialization;
            }
            int sampleCount = ValueProviderFrameContext.AudioSampleCount.Value;
            if (sampleCount <= 0)
            {
                int fps = EffectProcessing.CurrentAudioSource?.FrameRate ?? (clip is { FrameTime: > 0 } && float.IsFinite(clip.FrameTime)
                    ? (int)Math.Ceiling(1f / clip.FrameTime) : 30);
                sampleCount = Math.Max(1, (int)Math.Round(samplePerSecond / (double)Math.Max(1, fps)));
            }
            uint start = (uint)Math.Max(0, context.AudioSampleIndex);
            return source!.Generate(start, sampleCount, runtime);
        }
    }

    private static uint GetDurationSamples(IClip? clip, int samplePerSecond)
    {
        if (clip is null) return (uint)samplePerSecond;
        uint frames = clip.Duration;
        if (frames == 0)
        {
            try { frames = clip.GetEffectiveDuration(); }
            catch { frames = 1; }
        }
        int fps = EffectProcessing.CurrentAudioSource?.FrameRate ?? (clip is { FrameTime: > 0 } && float.IsFinite(clip.FrameTime)
            ? (int)Math.Ceiling(1f / clip.FrameTime) : 30);
        ulong samples = (ulong)Math.Max(1u, frames) * (ulong)Math.Max(1, samplePerSecond) / (ulong)Math.Max(1, fps);
        return (uint)Math.Clamp(samples, 1UL, uint.MaxValue);
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            source?.Dispose();
            source = null;
        }
    }
}
