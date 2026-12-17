using projectFrameCut.Render.RenderAPIBase.ClipAndTrack;
using projectFrameCut.Shared;

namespace projectFrameCut.Render.RenderAPIBase.EffectAndMixture;

public sealed record StageTerminal(string Id, string Name, IReadOnlyList<IEffectArgumentField> Inputs,
    Guid? ProviderId = null);

public interface IEffectStagePlan : IDisposable
{
    IClip Owner { get; }
    void Complete(IClip clip, EffectStage stage, uint frame);
}

public static class EffectStages
{
    // The first entry is the default stage of providers that support every stage, so keep Render first.
    // Clip-level stage ordering is defined by Picture/Text/Vector/Audio below.
    public static IReadOnlyList<EffectStage> Values { get; } = [EffectStage.Render, EffectStage.Composition, EffectStage.Text, EffectStage.VectorContent, EffectStage.SourceReplacement, EffectStage.SpeedVariance, EffectStage.Parameters];
    public static IReadOnlyList<EffectStage> Picture { get; } = [EffectStage.SpeedVariance, EffectStage.Parameters, EffectStage.SourceReplacement, EffectStage.Render, EffectStage.Composition];
    public static IReadOnlyList<EffectStage> Text { get; } = [EffectStage.SpeedVariance, EffectStage.Parameters, EffectStage.Text, EffectStage.VectorContent, EffectStage.SourceReplacement, EffectStage.Render, EffectStage.Composition];
    public static IReadOnlyList<EffectStage> Vector { get; } = [EffectStage.SpeedVariance, EffectStage.Parameters, EffectStage.VectorContent, EffectStage.SourceReplacement, EffectStage.Render, EffectStage.Composition];
    public static IReadOnlyList<EffectStage> VectorImage => Vector;
    public static IReadOnlyList<EffectStage> Audio { get; } = [EffectStage.SpeedVariance, EffectStage.Parameters, EffectStage.Render, EffectStage.Composition];

    public static bool HasContent(this EffectStage stage) => stage is EffectStage.Render or EffectStage.Text or EffectStage.VectorContent;

    public static EffectArgumentFieldType GetContentType(this EffectStage stage) => stage switch
    {
        EffectStage.Text or EffectStage.VectorContent => EffectArgumentFieldType.VectorPicture,
        EffectStage.SpeedVariance => EffectArgumentFieldType.SpeedVariance,
        EffectStage.Parameters => EffectArgumentFieldType.Unknown,
        _ => EffectArgumentFieldType.IPicture,
    };

    public static EffectStage GetStage(this EffectType type) => type switch
    {
        EffectType.TextEffect or EffectType.ContinuousTextEffect => EffectStage.Text,
        EffectType.VectorComponentEffect or EffectType.VectorPictureEffect => EffectStage.VectorContent,
        EffectType.SpeedVarianceProvider => EffectStage.SpeedVariance,
        EffectType.Transform or EffectType.MixtureProvider or EffectType.AudioMixtureProvider => EffectStage.Composition,
        EffectType.SourceReplacement => EffectStage.SourceReplacement,
        _ => EffectStage.Render,
    };

    public static bool Precedes(EffectStage source, EffectStage target, bool transformBeforeEffects = false)
        => source != target && ((source, target) switch
        {
            (EffectStage.SpeedVariance, _) => true,
            (EffectStage.Parameters, _) => target != EffectStage.SpeedVariance,
            (EffectStage.Text, _) => target is not (EffectStage.SpeedVariance or EffectStage.Parameters),
            (EffectStage.VectorContent, EffectStage.SourceReplacement or EffectStage.Render or EffectStage.Composition) => true,
            (EffectStage.SourceReplacement, EffectStage.Render or EffectStage.Composition) => true,
            (EffectStage.Render, EffectStage.Composition) => !transformBeforeEffects,
            _ => false,
        });

    public static bool CanReadParameterValue(IEffectProvider source, EffectStage target, EffectArgumentFieldType type)
        => source.Stage == EffectStage.Parameters && Precedes(source.Stage, target)
            && !type.IsContent() && type.BaseType() is not (EffectArgumentFieldType.AudioSample or EffectArgumentFieldType.FrameAsParameterFlow);

    public static IReadOnlyList<StageTerminal> GetTerminals(EffectStage stage, IEnumerable<IEffectProvider> providers)
        => providers.Where(p => p.Stage == stage && p is ClipArgumentProvider or RenderOutputProvider or AudioOutputProvider)
            .SelectMany(p => p.InFields.Values.Select(f => new StageTerminal(f.Id, f.Id, [f], p.Id))).ToArray();

    public static bool IsRenderingPictureEffect(this IEffectProvider provider) =>
        provider.SupportedStages.Contains(EffectStage.Render)
        && provider.TypeOfEffect is EffectType.NormalEffect or EffectType.ContinuousEffect
        && (provider.Target & (EffectTarget.Video | EffectTarget.ColorAdjustment)) != 0;

    public static bool IsRenderingAudioEffect(this IEffectProvider provider) =>
        provider.SupportedStages.Contains(EffectStage.Render)
        && provider.TypeOfEffect is EffectType.AudioNormalEffect or EffectType.AudioContinuousEffect
        && (provider.Target & EffectTarget.Audio) != 0
        && provider.InFields.ContainsKey(EffectProviderAnchorExtensions.InputKey);

    public static bool SupportsStage(this IEffectProvider provider, EffectStage stage) =>
        provider.SupportedStages.Contains(stage)
        || stage == EffectStage.Composition && (provider.IsRenderingPictureEffect() || provider.IsRenderingAudioEffect());

    public static void Validate(IEffectProvider provider)
    {
        if (provider.SupportedStages.Count == 0 || provider.SupportedStages.Distinct().Count() != provider.SupportedStages.Count
            || provider.SupportedStages.Any(s => !Enum.IsDefined(s)) || !provider.SupportsStage(provider.Stage))
            throw new InvalidOperationException($"Provider {provider.TypeName} ({provider.Id}) does not support stage {provider.Stage}.");
    }
}
