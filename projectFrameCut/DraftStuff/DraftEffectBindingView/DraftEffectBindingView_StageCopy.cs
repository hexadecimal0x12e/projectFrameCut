using projectFrameCut.Render.Effect;
using projectFrameCut.Render.RenderAPIBase.EffectAndMixture;
using projectFrameCut.Shared;

namespace projectFrameCut.DraftStuff;

public partial class DraftEffectBindingView
{
    private bool _copyingStage;

    private async void OnCopyStageToClipClicked(object? sender, EventArgs e)
    {
        if (_clip is null || _page is null || _closing || _copyingStage) return;
        var source = _clip;
        var stage = _stage;
        var sourceProviders = source.EffectProviders?.Values.ToArray() ?? [];
        try
        {
            var targets = _page.Clips.Values
                .Where(c => c.Id != source.Id && CanReceiveStage(c, stage, sourceProviders))
                .OrderBy(c => c.DisplayName, StringComparer.CurrentCultureIgnoreCase)
                .ToList();
            if (targets.Count == 0)
            {
                await _page.DisplayAlertAsync(Localized._Info, Localized.Effect_CopyStage_NoTarget, Localized._OK);
                return;
            }
            var labels = targets.Select((c, i) => $"{i + 1}. {c.DisplayName}").ToArray();
            var picked = await _page.DisplayActionSheetAsync(Localized.Effect_CopyStageToClip, Localized._Cancel, null, labels);
            int index = Array.IndexOf(labels, picked);
            if (index < 0) return;
            var target = targets[index];
            if (!await _page.DisplayAlertAsync(Localized.Effect_CopyStageToClip, Localized.Effect_CopyStage_Confirm,
                    Localized._Confirm, Localized._Cancel)) return;
            if (_closing) return;
            _copyingStage = true;
            CopyStageToClipButton.IsEnabled = false;
            try
            {
                await _page.CopyEffectStageToClipAsync(source, target, stage, GetStageCapabilities(target));
                SetStatusText(Localized.Effect_CopyStage_Done);
            }
            finally
            {
                _copyingStage = false;
                CopyStageToClipButton.IsEnabled = true;
            }
        }
        catch (Exception ex)
        {
            Logger.Log(ex, $"Copy effect stage {stage} from clip {source.Id}", this);
            SetStatusText(ex.Message);
            if (_page is not null) await _page.DisplayAlertAsync(Localized._Error, ex.Message, Localized._OK);
        }
    }

    private IReadOnlyList<EffectStage> GetStageCapabilities(ClipElementUI clip)
    {
        try { EffectStageUI.Resolve(clip, _page); } catch { return []; }
        var stages = clip.SupportedStages.ToList();
        if (stages.Count > 0 && !stages.Contains(EffectStage.Parameters)) stages.Add(EffectStage.Parameters);
        return stages;
    }

    private bool CanReceiveStage(ClipElementUI target, EffectStage stage, IReadOnlyList<IEffectProvider> sourceProviders)
    {
        if (target.IsGhost || target.IsShadow || target.IsRenderOutputMarker) return false;
        if (!GetStageCapabilities(target).Contains(stage)) return false;
        var selection = target.GetEffectSelectionTarget(stage);
        var effect = target.GetEffectTarget();
        foreach (var p in sourceProviders)
        {
            if (p.Stage != stage || p is ClipArgumentProvider) continue;
            if (!p.SupportsStage(stage)) return false;
            if (p.TypeOfEffect == EffectType.Transform)
            {
                if (!selection.HasFlag(EffectTarget.Transform)) return false;
                continue;
            }
            if (p is RenderOutputProvider or AudioOutputProvider or IClipValueEndpointProvider) continue;
            if (p.TypeName is "EffectVariableRead" or "EffectVariableWrite") continue;
            if (p.Target.HasFlag(EffectTarget.Pipeline) || p.Target.HasFlag(EffectTarget.ValueProvider)
                || p.Target.HasFlag(EffectTarget.InternalUse)) continue;
            if (EffectBindingHelper.AreTargetsCompatible(p.Target, selection)) continue;
            if (effect != EffectTarget.NotSpecified && EffectBindingHelper.AreTargetsCompatible(p.Target, effect)) continue;
            return false;
        }
        return true;
    }
}
