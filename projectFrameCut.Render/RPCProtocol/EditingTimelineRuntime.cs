using projectFrameCut.Render.Effect;
using projectFrameCut.Render.Plugin;
using projectFrameCut.Render.RenderAPIBase.EffectAndMixture;
using projectFrameCut.Render.RenderAPIBase.Project;
using projectFrameCut.Shared;

namespace projectFrameCut.Render.RPCProtocol;

public sealed partial class EditingEffectRuntime
{
    public ISpeedVarianceProvider? ResolveSpeed(ClipDraftDTO clip)
    {
        if (clip.ClipType == ClipMode.ProjectReferenceClip || ProjectReferencePart.Read(clip.MetaData) is not null)
            return null;
        var stored = clip.EffectProviders?.Where(p => p.Stage == EffectStage.SpeedVariance).ToArray();
        if (stored is not { Length: > 0 } || !Ensured()) return null;
        var providers = EffectBindingHelper.MigrateToEffectProviders(stored, null, out var diagnostics);
        if (diagnostics.Count > 0) return null;
        var effects = EffectBindingHelper.RebuildAllEffects(providers, null, extraData: clip.MetaData);
        return effects?.GetValueOrDefault(SpeedVarianceStage.EffectKey) as ISpeedVarianceProvider;
    }

    public bool HasAudioStream(string path)
    {
        if (!Ensured()) return false;
        try
        {
            using var source = PluginManager.CreateAudioSource(path);
            return source.SamplePerSecond > 0;
        }
        catch (Exception ex)
        {
            Logger.Log(ex, $"Probe the source audio stream for {path}");
            return false;
        }
    }
}
