using projectFrameCut.ApplicationAPIBase.Effect;
using projectFrameCut.ApplicationPluginBase.Effect;
using projectFrameCut.Render.Effect;
using projectFrameCut.Render.RenderAPIBase.EffectAndMixture;
using projectFrameCut.Services;
using projectFrameCut.Shared;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace projectFrameCut.DraftStuff
{
    /// <summary>
    /// A reusable <see cref="IEffectBindingHost"/> implementation that works against a <see cref="ClipElementUI"/>
    /// (not the node editor specifically). It is used to inject the bind button into property panels built outside
    /// the node binding view (e.g. the effect list tab).
    /// </summary>
    public class ClipBindingHost : IEffectBindingHost, ICustomEffectPortEditorHost
    {
        private readonly ClipElementUI _clip;
        private readonly IEffectProvider _provider;
        private readonly DraftPage? _page;
        private readonly Action? _onChanged;
        // Invoked before a binding change is applied, so virtual providers (e.g. the default
        // mixture placeholder) can be materialized before type resolution reads the provider set.
        private readonly Action? _beforeChange;
        private readonly Dictionary<string, int> _bindingVersions = new();

        public ClipBindingHost(ClipElementUI clip, IEffectProvider provider, DraftPage? page = null, Action? onChanged = null,
            Action? beforeChange = null)
        {
            _clip = clip;
            _provider = provider;
            _page = page;
            _onChanged = onChanged;
            _beforeChange = beforeChange;
        }

        public bool CanOpenExternalEditor(string fieldId) => CustomEffectPortEditorService.IsAvailable(_page, _clip, _provider, fieldId);

        public Task OpenExternalEditorAsync(string fieldId) => CustomEffectPortEditorService.OpenAsync(_page, _clip, _provider, fieldId);

        public IReadOnlyList<ValueBindingSource> GetBindingSources()
        {
            List<ValueBindingSource> sources = _provider.Stage == EffectStage.SpeedVariance
                ? [new(IEffectProvider.InputAnchorGUID.ToString(), Localized.Effect_Stage_SpeedVariance + Localized.EffectGroup_Input, "SpeedVariance")]
                : [
                    new(ValueProviderFrameContext.BuiltInFrameProviderId,
                        LocalizedResources.SimpleLocalizerBaseGeneratedHelper_PropertyPanel.PPLocalizedResources.EffectBindView_BoundSource_FrameIndex),
                    new(ValueProviderFrameContext.BuiltInProgressProviderId,
                        LocalizedResources.SimpleLocalizerBaseGeneratedHelper_PropertyPanel.PPLocalizedResources.EffectBindView_BoundSource_Progress),
                    new(ValueProviderFrameContext.BuiltInClipFrameProviderId, Localized.Effect_ClipCurrentFrame),
                    new(ValueProviderFrameContext.BuiltInProjectProgressProviderId, Localized.Effect_ProjectProgress),
                    new(IEffectProvider.InputAnchorGUID.ToString(),
                        LocalizedResources.SimpleLocalizerBaseGeneratedHelper_PropertyPanel.PPLocalizedResources.EffectBind_SourcePicture, "IPicture"),
                ];
            if (_provider.Stage == EffectStage.Parameters) sources.RemoveAll(s => s.Id == IEffectProvider.InputAnchorGUID.ToString());
            if (_provider.Stage is EffectStage.Render or EffectStage.Parameters)
            {
                sources.Add(new(ValueProviderFrameContext.ClipPositionProviderId, Localized.Effect_RenderSourcePosition, "SizeAndPosition"));
                if (_provider.Stage == EffectStage.Render && (_clip.ClipType == ClipMode.AudioClip || !string.IsNullOrWhiteSpace(_clip.BindedSoundTrack)))
                    sources.Add(new(ValueProviderFrameContext.ClipAudioProviderId, Localized.Effect_RenderSourceAudio, "AudioSample"));
            }
            if (ValueProviderFrameContext.SupportsAudioSample(_provider.Stage))
                sources.Add(new(ValueProviderFrameContext.BuiltInAudioSampleProviderId,
                    Localized.Effect_GlobalMix, "AudioSample"));
            if (_clip.EffectProviders is { } bundles)
            {
                foreach (var (id, bundle) in bundles)
                {
                    if (id == _provider.Id) continue;
                    if (DynamicEffectBindings.CanBindOutput(bundle))
                    {
                        foreach (var output in bundle.GetOutputFields().Values.Where(f => bundle.Stage == _provider.Stage
                            || EffectStages.CanReadParameterValue(bundle, _provider.Stage, f.FieldType)))
                            sources.Add(new ValueBindingSource(bundle is IMultipleOutputEffectProvider
                                ? EffectProviderOutputExtensions.CreateOutputSourceId(id, output.Id) : id.ToString(),
                                bundle.Name ?? bundle.TypeName, EffectProviderUIHelper.FieldName(bundle, output.Id, false,
                                    bundle is IMultipleOutputEffectProvider ? output.Id : output.TypeName)));
                    }
                }
            }
            return sources;
        }

        public string? GetSourceDisplayName(string sourceId)
        {
            switch (sourceId)
            {
                case ValueProviderFrameContext.ClipAudioProviderId: return Localized.Effect_RenderSourceAudio;
                case ValueProviderFrameContext.ClipPositionProviderId: return Localized.Effect_RenderSourcePosition;
                case ValueProviderFrameContext.BuiltInClipFrameProviderId: return Localized.Effect_ClipCurrentFrame;
                case ValueProviderFrameContext.BuiltInProjectProgressProviderId: return Localized.Effect_ProjectProgress;
                case ValueProviderFrameContext.BuiltInAudioSampleProviderId: return Localized.Effect_GlobalMix;
                case ValueProviderFrameContext.BuiltInFrameProviderId:
                    return LocalizedResources.SimpleLocalizerBaseGeneratedHelper_PropertyPanel.PPLocalizedResources.EffectBindView_BoundSource_FrameIndex;
                case ValueProviderFrameContext.BuiltInProgressProviderId:
                    return LocalizedResources.SimpleLocalizerBaseGeneratedHelper_PropertyPanel.PPLocalizedResources.EffectBindView_BoundSource_Progress;
                case var id when id == IEffectProvider.InputAnchorGUID.ToString():
                    return _provider.Stage == EffectStage.SpeedVariance ? Localized.Effect_Stage_SpeedVariance + Localized.EffectGroup_Input
                        : $"{LocalizedResources.SimpleLocalizerBaseGeneratedHelper_PropertyPanel.PPLocalizedResources.EffectBind_SourcePicture} (IPicture)";
            }
            if (!EffectProviderOutputExtensions.TryParseOutputSourceId(sourceId, out var providerId, out var outputId)
                || providerId == _provider.Id || _clip.EffectProviders?.GetValueOrDefault(providerId) is not { } provider
                || !DynamicEffectBindings.CanBindOutput(provider)
                || !provider.TryGetOutputField(outputId, out var output)) return null;
            var anchor = EffectProviderUIHelper.FieldName(provider, output.Id, false,
                provider is IMultipleOutputEffectProvider ? output.Id : output.TypeName);
            return string.IsNullOrEmpty(anchor) ? provider.Name ?? provider.TypeName : $"{provider.Name ?? provider.TypeName} ({anchor})";
        }

        public string? AddValueProvider(string providerTypeName)
        {
            var factories = EffectServices.GetAvailableEffectProviders();
            if (!factories.TryGetValue(providerTypeName, out var factory)) return null;

            var instance = factory();
            instance.Id = Guid.NewGuid();
            instance.Enabled = true;
            instance.Name = providerTypeName;
            _clip.EffectProviders ??= new Dictionary<Guid, IEffectProvider>();
            _clip.EffectProviders[instance.Id] = instance;
            ClipInfoBuilder.RebuildAllEffects(_clip);
            _onChanged?.Invoke();
            return instance.Id.ToString();
        }

        public void ApplyBinding(string fieldId, string sourceId)
        {
            if (!_provider.Fields.ContainsKey(fieldId) && !_provider.InFields.ContainsKey(fieldId)) return;
            _beforeChange?.Invoke();
            _bindingVersions[fieldId] = _bindingVersions.GetValueOrDefault(fieldId) + 1;
            ApplyBindingCore(fieldId, sourceId, _clip.EffectProviders is { } providers
                ? new EffectFieldTypeResolution(providers, BindingOverride(fieldId, sourceId)) : null);
        }

        private Dictionary<Guid, IReadOnlyDictionary<string, string>> BindingOverride(string fieldId, string sourceId) => new()
        {
            [_provider.Id] = new Dictionary<string, string>(_provider.AnchorsBindingState) { [fieldId] = sourceId },
        };

        private void ApplyBindingCore(string fieldId, string sourceId, EffectFieldTypeResolution? types)
        {
            if (types is not null && (types.Diagnostics.Count != 0
                || _clip.EffectProviders is { } providers && providers.Values.Any(p => !types.AreInputsCompatible(p))))
                throw new InvalidOperationException($"Source '{sourceId}' is incompatible with '{fieldId}' on provider {_provider.Id}.");
            var state = new Dictionary<string, string>(_provider.AnchorsBindingState);
            try
            {
                _provider.SetFieldBinding(fieldId, sourceId);
                if (_provider.Stage == EffectStage.Parameters && _clip.EffectProviders is { } graph
                    && EffectBindingHelper.ValidateBindings(graph, types, DynamicEffectCalculation.Enabled(_clip.ExtraData))
                        .FirstOrDefault(e => e.ProviderId == _provider.Id && e.FieldId == fieldId) is { } error)
                    throw new InvalidOperationException(error.Message);
                EffectGroupBindingGuard.Synchronize(_clip);
            }
            catch
            {
                _provider.AnchorsBindingState = state;
                throw;
            }
            EffectBindingHelper.MaterializeFields([_provider]);
            _onChanged?.Invoke();
        }

        private async Task ApplyBindingAsync(string fieldId, string sourceId)
        {
            if (!_provider.Fields.ContainsKey(fieldId) && !_provider.InFields.ContainsKey(fieldId)) return;
            int version = _bindingVersions[fieldId] = _bindingVersions.GetValueOrDefault(fieldId) + 1;
            try
            {
                _beforeChange?.Invoke();
                EffectFieldTypeResolution? types = null;
                if (_clip.EffectProviders is { } providers)
                {
                    types = await EffectFieldTypeResolution.ResolveAsync(providers, bindingOverrides: BindingOverride(fieldId, sourceId));
                    if (!ReferenceEquals(_clip.EffectProviders, providers) || version != _bindingVersions[fieldId]) return;
                }
                ApplyBindingCore(fieldId, sourceId, types);
            }
            catch (Exception ex)
            {
                Logger.Log(ex, $"Bind '{fieldId}' on provider {_provider.Id}", this);
                _page?.SetStatusText(ex.Message);
            }
        }

        public void Unbind(string fieldId)
        {
            _bindingVersions[fieldId] = _bindingVersions.GetValueOrDefault(fieldId) + 1;
            _provider.ClearFieldBinding(fieldId);
            EffectBindingHelper.MaterializeFields([_provider]);
            _onChanged?.Invoke();
        }

        public async Task EditBinding(string fieldId)
        {
            if (_page is null) return;

            var options = new List<string>();
            var sourceByOption = new Dictionary<string, string>();
            void AddOption(string sourceId, string display)
            {
                if (sourceByOption.ContainsKey(display)) return;
                sourceByOption[display] = sourceId;
                options.Add(display);
            }

            AddOption(string.Empty, LocalizedResources.SimpleLocalizerBaseGeneratedHelper_PropertyPanel.PPLocalizedResources.EffectBindView_BoundSource_Disconnect);
            var sources = GetBindingSources();
            HashSet<string>? compatible = null;
            if (_clip.EffectProviders is { } providers)
            {
                var types = await EffectFieldTypeResolution.ResolveAsync(providers);
                bool dynamic = DynamicEffectCalculation.Enabled(_clip.ExtraData);
                compatible = await Task.Run(() =>
                {
                    var ids = new HashSet<string>();
                    foreach (var source in sources)
                    {
                        if (!dynamic && types.ResolveBindingCandidate(_provider, fieldId, source.Id, false) is null) continue;
                        // 自动类型节点的输出类型会随候选绑定变化并继续传给下游，必须按整张图的输入兼容性判断候选。
                        var candidate = types.ResolveBindingCandidate(_provider, fieldId, source.Id, true);
                        if (candidate is null || DynamicEffectCalculation.HasTypeErrors(candidate, _clip.ExtraData)
                            || providers.Values.Any(p => !candidate.AreInputsCompatible(p))) continue;
                        ids.Add(source.Id);
                    }
                    return ids;
                });
            }
            foreach (var s in sources)
            {
                if (compatible is not null && !compatible.Contains(s.Id)) continue;
                var suffix = s.OutputAnchorName is { Length: > 0 } ? $" ({s.OutputAnchorName})" : string.Empty;
                AddOption(s.Id, $"{s.DisplayName}{suffix}");
            }

            var pick = await _page.DisplayActionSheetAsync($"Bind {EffectProviderUIHelper.FieldName(_provider, fieldId, true)}", "Cancel", null, options.ToArray());
            if (string.IsNullOrEmpty(pick) || pick == "Cancel") return;

            if (sourceByOption.TryGetValue(pick, out var chosen))
            {
                if (string.IsNullOrEmpty(chosen)) Unbind(fieldId);
                else await ApplyBindingAsync(fieldId, chosen);
            }
        }
    }
}
