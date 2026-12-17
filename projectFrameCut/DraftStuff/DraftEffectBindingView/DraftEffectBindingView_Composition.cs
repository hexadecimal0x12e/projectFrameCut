using projectFrameCut.Render.Compose;
using projectFrameCut.Render.Effect;
using projectFrameCut.Render.RenderAPIBase.ClipAndTrack;
using projectFrameCut.Render.RenderAPIBase.EffectAndMixture;
using projectFrameCut.Render.Rendering;
using projectFrameCut.Shared;

namespace projectFrameCut.DraftStuff;

public partial class DraftEffectBindingView
{
    private void OnCompositionPictureEffectsChanged(object? sender, CheckedChangedEventArgs e)
    {
        _addEffectsContext = null;
        UpdateAddEffectsPanel();
    }

    private void OnCompositionAudioEffectsChanged(object? sender, CheckedChangedEventArgs e)
    {
        _addEffectsContext = null;
        UpdateAddEffectsPanel();
    }

    private enum CompositionPipeline { Mixture, LeftTransform, RightTransform }

    private const string CompositionPipelineKey = "__DraftEffectBindingView_CompositionPipeline__";
    private const string CompositionPipelineTabKey = "__EffectCompositionPipelineTab__";
    private CompositionPipeline _compositionPipeline;
    private (string Name, CompositionPipeline Pipeline)[] _compositionPipelines = [];
    private HashSet<Guid> _compositionProviderIds = [];

    private bool IsTransformPipeline => _stage == EffectStage.Composition && _compositionPipeline != CompositionPipeline.Mixture;

    private void OnCompositionPipelineChanged(object? sender, EventArgs e)
    {
        if (_loadingStage || _clip is null || _stage != EffectStage.Composition
            || CompositionPipelinePicker.SelectedIndex < 0) return;
        if (CompositionPipelinePicker.SelectedIndex >= _compositionPipelines.Length) return;
        SaveStageLayout();
        _clip.ExtraData[CompositionPipelineTabKey] = _compositionPipelines[CompositionPipelinePicker.SelectedIndex].Pipeline.ToString();
        LoadStage(_clip, _page, _showIsNotVisibleInEffectEditorEffect, _stage);
    }

    private void LoadCompositionPipeline(ClipElementUI clip)
    {
        // 没有转场的片段不提供左/右转场管线：只为实际存在转场的边提供对应选项。
        var transforms = clip.EffectProviders?.Values.Where(p => p.TypeOfEffect == EffectType.Transform).ToArray() ?? [];
        bool HasTransform(TransformSide side) => transforms.Any(p => TransformProcessing.ReadEnum<TransformSide>(p.MetaData, TransformProcessing.SideKey) == side);
        var pipelines = new List<(string, CompositionPipeline)> { (Localized.EffectType_Mixture, CompositionPipeline.Mixture) };
        if (HasTransform(TransformSide.Left))
            pipelines.Add(($"{Localized.Transform_Left} {Localized.Transform_Tab}", CompositionPipeline.LeftTransform));
        if (HasTransform(TransformSide.Right))
            pipelines.Add(($"{Localized.Transform_Right} {Localized.Transform_Tab}", CompositionPipeline.RightTransform));
        _compositionPipelines = pipelines.ToArray();
        var saved = TransformProcessing.ReadEnum<CompositionPipeline>(clip.ExtraData, CompositionPipelineTabKey);
        _compositionPipeline = _compositionPipelines.Any(p => p.Pipeline == saved) ? saved : CompositionPipeline.Mixture;
        CompositionPipelinePicker.ItemsSource = _compositionPipelines.Select(p => p.Name).ToArray();
        CompositionPipelinePicker.IsVisible = !IsRenderOutputMarker && _compositionPipelines.Length > 1 && _stage == EffectStage.Composition;
        CompositionPipelinePicker.SelectedIndex = Array.FindIndex(_compositionPipelines, p => p.Pipeline == _compositionPipeline);
    }

    /// <summary>
    /// 默认混合器占位符的固定 Id，与属性面板快照中的占位符保持一致。
    /// </summary>
    private static readonly Guid MixturePlaceholderId = new("0f0f0f0f-1111-2222-3333-444444444444");

    /// <summary>
    /// 未配置混合器时的虚拟占位符。它只存在于编辑器视图中，不会写入 <see cref="ClipElementUI.EffectProviders"/>；
    /// 只有用户实际修改它（改参数或接线）时才实体化，避免额外的查询与渲染开销。
    /// </summary>
    private IEffectProvider? _mixturePlaceholder;

    private bool IsMixturePlaceholder(IEffectProvider? provider) =>
        provider is not null && ReferenceEquals(provider, _mixturePlaceholder);

    /// <summary>
    /// 按当前阶段/管线同步默认混合器占位符节点：没有混合器时显示占位符，有了混合器则移除。
    /// </summary>
    private void SyncMixturePlaceholder()
    {
        if (_clip?.EffectProviders is not { } providers) return;
        bool audio = _clip.ClipType == ClipMode.AudioClip;
        var mixtureType = audio ? EffectType.AudioMixtureProvider : EffectType.MixtureProvider;
        bool needed = _stage == EffectStage.Composition
            && !IsRenderOutputMarker
            && _compositionPipeline == CompositionPipeline.Mixture
            && !providers.Values.Any(p => p.TypeOfEffect == mixtureType);
        if (needed)
        {
            if (_mixturePlaceholder is null)
            {
                _mixturePlaceholder = CreateMixturePlaceholder(providers, audio);
                AddProviderNode(_mixturePlaceholder);
                return;
            }
            RefreshMixturePlaceholderBindings(_mixturePlaceholder, providers);
            if (!_nodes.ContainsKey(_mixturePlaceholder.Id)) AddProviderNode(_mixturePlaceholder);
            return;
        }
        if (_mixturePlaceholder is not { } stale) return;
        _mixturePlaceholder = null;
        if (!_nodes.Remove(stale.Id, out var node)) return;
        Graph.RemoveNode(node.Id);
        if (_selectedNode == node)
        {
            _selectedNode = null;
            PropertiesPanel.Children.Clear();
            UpdateSourcesAndOutputsPanel();
        }
    }

    /// <summary>视图中可见的 provider：真实 providers 加上尚未实体化的默认混合器占位符。</summary>
    private IEnumerable<IEffectProvider> EnumerateDisplayProviders()
    {
        if (_clip?.EffectProviders is { } providers)
            foreach (var provider in providers.Values) yield return provider;
        if (_mixturePlaceholder is { } placeholder) yield return placeholder;
    }

    private IEffectProvider? FindDisplayProvider(Guid id) =>
        _clip?.EffectProviders?.GetValueOrDefault(id) ?? (_mixturePlaceholder?.Id == id ? _mixturePlaceholder : null);

    private static IEffectProvider CreateMixturePlaceholder(
        IReadOnlyDictionary<Guid, IEffectProvider> providers, bool audio)
    {
        IEffectProvider placeholder = audio ? new AudioMixtureProvider() : new ClassicOverlayMixtureProvider();
        placeholder.Id = MixturePlaceholderId;
        placeholder.Stage = EffectStage.Composition;
        RefreshMixturePlaceholderBindings(placeholder, providers);
        placeholder.SetFinalOutputSource(true);
        EffectBindingHelper.MaterializeFields([placeholder]);
        return placeholder;
    }

    /// <summary>
    /// 让占位符的上/下输入跟随当前合成阶段的实际来源（默认与隐式混合行为一致）。
    /// </summary>
    private static void RefreshMixturePlaceholderBindings(
        IEffectProvider placeholder, IReadOnlyDictionary<Guid, IEffectProvider> providers)
    {
        if (placeholder is AudioMixtureProvider)
        {
            var audioUpper = providers.Values.FirstOrDefault(p => p.Id != placeholder.Id && p.Stage == EffectStage.Composition && p.IsFinalOutputSource())
                ?? providers.Values.OfType<AudioMixtureSourceProvider>().FirstOrDefault(p => !p.IsUnder);
            var audioLower = providers.Values.OfType<AudioMixtureSourceProvider>().FirstOrDefault(p => p.IsUnder);
            void ApplyAudio(string key, string? source)
            {
                if (string.IsNullOrWhiteSpace(source)) return;
                if (placeholder.TryGetFieldBinding(key, out var current) && current == source) return;
                placeholder.SetFieldBinding(key, source);
            }
            ApplyAudio(AudioMixtureProviderBase.UpperInputKey,
                audioUpper is null ? null : audioUpper is AudioMixtureSourceProvider ? audioUpper.Id.ToString() : audioUpper.GetFinalOutputSourceId());
            ApplyAudio(AudioMixtureProviderBase.LowerInputKey, audioLower?.Id.ToString());
            return;
        }
        var upper = providers.Values.FirstOrDefault(p => p.Stage == EffectStage.Composition && p.IsFinalOutputSource())
            ?? providers.Values.OfType<MixtureSourceProvider>().FirstOrDefault(p => !p.IsUnder);
        var lower = providers.Values.OfType<MixtureSourceProvider>().FirstOrDefault(p => p.IsUnder);
        void Apply(string key, string? source)
        {
            if (string.IsNullOrWhiteSpace(source)) return;
            if (placeholder.TryGetFieldBinding(key, out var current) && current == source) return;
            placeholder.SetFieldBinding(key, source);
        }
        Apply(MixtureProviderBase.UpperInputKey,
            upper is null ? null : upper is MixtureSourceProvider ? upper.Id.ToString() : upper.GetFinalOutputSourceId());
        Apply(MixtureProviderBase.LowerInputKey, lower?.Id.ToString());
    }

    /// <summary>
    /// 把占位符实体化到 providers 中。调用方负责后续的配置变更通知。
    /// </summary>
    private bool MaterializeMixturePlaceholder()
    {
        if (_mixturePlaceholder is not { } placeholder) return false;
        if (_clip?.EffectProviders is not { } providers) return false;
        _mixturePlaceholder = null;
        providers[placeholder.Id] = placeholder;
        EffectBindingHelper.SetFinalOutput(providers, placeholder.Id, EffectStage.Composition);
        if (placeholder is AudioMixtureProvider)
            AudioOutputProvider.Ensure(providers).SetFieldBinding(AudioOutputProvider.AudioKey, placeholder.GetFinalOutputSourceId());
        return true;
    }

    private static CompositionPipeline ProviderPipeline(IEffectProvider provider) => provider.TypeOfEffect == EffectType.Transform
        ? TransformProcessing.ReadEnum<TransformSide>(provider.MetaData, TransformProcessing.SideKey) == TransformSide.Left
            ? CompositionPipeline.LeftTransform : CompositionPipeline.RightTransform
        : TransformProcessing.ReadEnum<CompositionPipeline>(provider.MetaData, CompositionPipelineKey);

    private void RefreshCompositionProviders()
    {
        _compositionProviderIds = [];
        if (_stage != EffectStage.Composition || _clip?.EffectProviders is not { } providers) return;
        var composition = providers.Values.Where(p => p.Stage == EffectStage.Composition).ToDictionary(p => p.Id);

        HashSet<Guid> Collect(IEnumerable<IEffectProvider> roots)
        {
            var ids = new HashSet<Guid>();
            void Visit(IEffectProvider p)
            {
                if (!ids.Add(p.Id)) return;
                foreach (var binding in p.AnchorsBindingState.Where(b => !EffectProviderAnchorExtensions.IsOutputBindingKey(b.Key)))
                    if (EffectProviderOutputExtensions.TryParseOutputSourceId(binding.Value, out var id, out _)
                        && composition.TryGetValue(id, out var source)) Visit(source);
            }
            foreach (var p in roots) Visit(p);
            return ids;
        }

        var left = Collect(composition.Values.Where(p => ProviderPipeline(p) == CompositionPipeline.LeftTransform));
        var right = Collect(composition.Values.Where(p => ProviderPipeline(p) == CompositionPipeline.RightTransform));
        var mixture = Collect(composition.Values.Where(p => p.TypeOfEffect != EffectType.Transform
            && (p is MixtureSourceProvider or AudioMixtureSourceProvider or AudioOutputProvider || p.IsFinalOutputSource()
                || p.TypeOfEffect is EffectType.MixtureProvider or EffectType.AudioMixtureProvider or EffectType.SpeedVarianceProvider
                || ProviderPipeline(p) == CompositionPipeline.Mixture && !left.Contains(p.Id) && !right.Contains(p.Id))));
        foreach (var p in composition.Values.Where(p => p.TypeOfEffect != EffectType.Transform
            && !p.MetaData.ContainsKey(CompositionPipelineKey) && !mixture.Contains(p.Id)))
        {
            if (left.Contains(p.Id) && !right.Contains(p.Id)) p.MetaData[CompositionPipelineKey] = CompositionPipeline.LeftTransform.ToString();
            else if (right.Contains(p.Id) && !left.Contains(p.Id)) p.MetaData[CompositionPipelineKey] = CompositionPipeline.RightTransform.ToString();
        }
        _compositionProviderIds = _compositionPipeline switch
        {
            CompositionPipeline.LeftTransform => left,
            CompositionPipeline.RightTransform => right,
            _ => mixture,
        };
    }

    private bool IsCurrentPipelineProvider(IEffectProvider provider) => provider.Stage == _stage
        && (_stage != EffectStage.Composition || _compositionProviderIds.Contains(provider.Id));

    private static bool CanAddToPipeline(IEffectProvider provider, EffectStage stage, CompositionPipeline pipeline) =>
        stage != EffectStage.Composition || pipeline == CompositionPipeline.Mixture
            || (provider.Target.HasFlag(EffectTarget.ValueProvider) || provider.Target.HasFlag(EffectTarget.Pipeline))
            && provider.TypeOfEffect is not (EffectType.Transform or EffectType.MixtureProvider or EffectType.AudioMixtureProvider or EffectType.SpeedVarianceProvider);

    private void AssignCurrentPipeline(IEffectProvider provider)
    {
        if (_stage == EffectStage.Composition) provider.MetaData[CompositionPipelineKey] = _compositionPipeline.ToString();
    }

    private string PipelineLayoutPrefix => IsTransformPipeline ? _compositionPipeline + "_" : "";

    private string ProviderPositionKey(string axis) => ProviderPositionKey(axis, IsTransformPipeline ? _compositionPipeline : CompositionPipeline.Mixture);

    private static string ProviderPositionKey(string axis, CompositionPipeline pipeline) =>
        $"__DraftEffectBindingView_{(pipeline == CompositionPipeline.Mixture ? "" : pipeline + "_")}InteractiveEditor{axis}__";
}
