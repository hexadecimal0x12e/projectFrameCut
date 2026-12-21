using projectFrameCut.Render.RenderAPIBase.ClipAndTrack;
using projectFrameCut.Render.RenderAPIBase.EffectAndMixture;

namespace projectFrameCut.Render.Rendering;

/// <summary>
/// Decides whether a clip's processed output can be reused across frames without inspecting concrete clip types.
/// Only explicit Source / Clip / Effect / Provider markers and their bound value providers are consulted.
/// </summary>
internal static class ImmutableContentAnalysis
{
    public static bool IsFrameInvariant(IClip clip, bool layout = false)
    {
        if (clip.AlternativeSource is not null || clip.SpeedVarianceProviderInstance is not null || clip.MixtureInstance is not null)
            return false;
        if (!clip.IsFrameIndependent)
            return false;
        if (ClipValuePassThrough.HasEndpoints(clip))
            return false;
        if (FrameHashAnalysis.EnumerateEffects(clip).Any(e => e.Enabled && (!e.IsDeterministic || !e.IsFrameIndependent)))
            return false;

        var providers = clip.EffectProvidersInstances ?? [];
        if (providers.Any(p => p.Enabled && (!p.IsDeterministic || !p.IsFrameIndependent)))
            return false;
        var visiting = new HashSet<Guid>();
        foreach (var provider in providers.Where(p => p.Enabled))
            if (!IsProviderStatic(clip, provider, visiting))
                return false;
        return true;
    }

    private static bool IsProviderStatic(IClip clip, IEffectProvider provider, HashSet<Guid> visiting)
    {
        if (!provider.IsDeterministic || !provider.IsFrameIndependent)
            return false;
        if (!visiting.Add(provider.Id))
            return false;
        try
        {
            if (provider.AnchorsBindingState is { } bindings)
                foreach (var (key, binding) in bindings)
                {
                    if (EffectProviderAnchorExtensions.IsOutputBindingKey(key)) continue;
                    if (!IsStaticBinding(clip, binding, visiting))
                        return false;
                }
            foreach (var field in provider.Fields.Values)
                if (field is IEffect effect && (!effect.IsDeterministic || !effect.IsFrameIndependent))
                    return false;
            return true;
        }
        finally
        {
            visiting.Remove(provider.Id);
        }
    }

    private static bool IsStaticBinding(IClip clip, string? binding, HashSet<Guid> visiting)
    {
        if (string.IsNullOrWhiteSpace(binding))
            return true;
        if (binding == IEffectProvider.NoConnectionGUID.ToString()
            || binding == IEffectProvider.InputAnchorGUID.ToString()
            || binding == ValueProviderFrameContext.ClipPositionProviderId)
            return true;
        if (ValueProviderFrameContext.IsBuiltInSource(binding))
            return false;
        if (!EffectProviderOutputExtensions.TryParseOutputSourceId(binding, out var providerId, out var outputId))
            return false;
        var source = clip.EffectProvidersInstances?.FirstOrDefault(p => p.Id == providerId);
        if (source is null || !source.Enabled)
            return false;
        if (!source.TryGetOutputField(outputId, out _))
            return false;
        return IsProviderStatic(clip, source, visiting);
    }
}
