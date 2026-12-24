using projectFrameCut.Render.Effect;
using projectFrameCut.Render.RenderAPIBase.ClipAndTrack;
using projectFrameCut.Render.RenderAPIBase.EffectAndMixture;
using projectFrameCut.Render.RenderAPIBase.Resources;
using projectFrameCut.Render.RenderAPIBase.Sources;
using projectFrameCut.Shared;
using System.Text.Json.Serialization;

namespace projectFrameCut.Render.ClipsAndTracks;

/// <summary>
/// An audio clip backed by a registered <see cref="IVirtualAudioSource"/>.
/// The virtual source settings are kept in <see cref="IClip.ExtraData"/> so they survive soundtrack normalization.
/// </summary>
public sealed class VirtualSourceAudioClip : SoundTrackToClipWrapper
{
    public const string SourcePrefix = "Source.";
    public const string TypeKey = nameof(VirtualSourceType);
    public const string PluginKey = nameof(VirtualSourcePlugin);
    public const string SamplePerSecondKey = nameof(VirtualSamplePerSecond);
    public const string ChannelCountKey = nameof(VirtualChannelCount);
    public const string BoundResourceKey = nameof(BoundResource);

    public override string TypeName => nameof(VirtualSourceAudioClip);
    public override bool NeedFilePath => false;

    public string VirtualSourceType { get; set; } = "";
    public string VirtualSourcePlugin { get; set; } = "";
    public int VirtualSamplePerSecond { get; set; } = 48000;
    public int VirtualChannelCount { get; set; } = 2;
    public ProjectResourceBinding? BoundResource { get; set; }

    private IVirtualAudioSource? virtualSource;

    [JsonIgnore]
    public IVirtualAudioSource? VirtualSource
    {
        get => virtualSource;
        set
        {
            virtualSource = value;
            if (value is null) return;
            if (string.IsNullOrWhiteSpace(VirtualSourceType)) VirtualSourceType = value.TypeName;
            if (string.IsNullOrWhiteSpace(VirtualSourcePlugin)) VirtualSourcePlugin = value.FromPlugin;
            if (value is IResourceBoundVirtualSource resourceSource && BoundResource is null && resourceSource.BoundResource is not null)
                BoundResource = resourceSource.BoundResource;
        }
    }

    private IReadOnlyDictionary<string, object> sourceArguments = new Dictionary<string, object>();

    [JsonIgnore]
    public override IReadOnlyDictionary<string, ClipArgumentFieldDescriptor> ArgumentFields
    {
        get
        {
            var fields = new Dictionary<string, ClipArgumentFieldDescriptor>(base.ArgumentFields)
            {
                [SamplePerSecondKey] = ClipArgumentHandler.Field(SamplePerSecondKey,
                    c => ((VirtualSourceAudioClip)c).VirtualSamplePerSecond,
                    (c, v) => ((VirtualSourceAudioClip)c).VirtualSamplePerSecond = (int)v,
                    EffectArgumentFieldType.Integer, "48000") with { Evaluation = ClipArgumentEvaluation.Initialization },
                [ChannelCountKey] = ClipArgumentHandler.Field(ChannelCountKey,
                    c => ((VirtualSourceAudioClip)c).VirtualChannelCount,
                    (c, v) => ((VirtualSourceAudioClip)c).VirtualChannelCount = (int)v,
                    EffectArgumentFieldType.Integer, "2") with { Evaluation = ClipArgumentEvaluation.Initialization },
            };
            if (VirtualSource is not null)
            {
                foreach (var (id, descriptor) in VirtualSource.ArgumentFields)
                    fields[SourcePrefix + id] = descriptor with { Id = SourcePrefix + id };
            }
            return fields;
        }
    }

    public IClip HandleArguments(IReadOnlyDictionary<string, object> arguments)
    {
        var copy = (VirtualSourceAudioClip)ClipArgumentHandler.Handle(this,
            arguments.Where(p => !p.Key.StartsWith(SourcePrefix, StringComparison.Ordinal)).ToDictionary());
        var values = new Dictionary<string, object>(sourceArguments);
        foreach (var (key, value) in arguments.Where(p => p.Key.StartsWith(SourcePrefix, StringComparison.Ordinal)))
            values[key[SourcePrefix.Length..]] = value;
        copy.sourceArguments = values;
        return copy;
    }

    public override void ReInit()
    {
        ClipInitializationFailure.Clear(this);
        ExtraData ??= new();
        WriteMetadata(ExtraData, this);

        var source = virtualSource;
        if (SoundTrack is NormalSoundTrack oldTrack)
        {
            source ??= oldTrack.VirtualSource;
            oldTrack.VirtualSource = null;
        }
        SoundTrack?.Dispose();

        var track = SoundTrackMetadata.CreateLegacyTrack(this);
        track.VirtualSource = source;
        if (source is not null)
        {
            track.VirtualInitializationArguments = ReadSourceArguments(this, initialization: true);
            track.SourceArguments = ReadSourceArguments(this, initialization: false);
        }
        SoundTrack = track;
        track.ReInit();
        virtualSource = track.VirtualSource;
        EffectHelper.ResolveClipEffects(this);
    }

    public override void Dispose()
    {
        if (virtualSource is not null && !(SoundTrack is NormalSoundTrack { VirtualSource: { } owned } && ReferenceEquals(owned, virtualSource)))
            virtualSource.Dispose();
        base.Dispose();
    }

    internal static void WriteMetadata(Dictionary<string, object> data, VirtualSourceAudioClip clip)
    {
        data[TypeKey] = clip.VirtualSourceType;
        data[PluginKey] = clip.VirtualSourcePlugin;
        data[SamplePerSecondKey] = clip.VirtualSamplePerSecond;
        data[ChannelCountKey] = clip.VirtualChannelCount;
        var binding = clip.BoundResource is { IsValid: true } direct
            ? direct
            : clip.ExtraData is not null && clip.ExtraData.TryGetValue(BoundResourceKey, out var raw)
                && ProjectResourceBinding.TryParse(raw, out var parsed)
                ? parsed
                : null;
        if (binding is not null) data[BoundResourceKey] = binding;
    }

    internal static IReadOnlyDictionary<string, object> ReadSourceArguments(IClip clip, bool initialization)
    {
        var result = new Dictionary<string, object>(StringComparer.Ordinal);
        foreach (var (id, field) in clip.ArgumentFields)
        {
            if (!id.StartsWith(SourcePrefix, StringComparison.Ordinal)) continue;
            if ((field.Evaluation == ClipArgumentEvaluation.Initialization) != initialization) continue;
            if (field.ReadValue is null) continue;
            result[id[SourcePrefix.Length..]] = field.ReadValue(clip);
        }
        return result;
    }
}
