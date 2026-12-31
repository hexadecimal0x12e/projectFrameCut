using System.Globalization;
using System.Text.Json;
using projectFrameCut.Render.RenderAPIBase.EffectAndMixture;
using projectFrameCut.Render.RenderAPIBase.Project;
using projectFrameCut.Shared;

namespace projectFrameCut.Editing;

/// <summary>
/// Owns every decision that used to live in the GUI effect panel: which providers are visible,
/// how the graph is ordered, which input sources are valid, how field values are converted and
/// validated, and how provider add/remove/rename/enable and anchor changes are applied.
/// The frontend only renders the returned <see cref="EffectPanelSnapshot"/> and submits actions.
/// </summary>
internal sealed partial class EffectEditingService(IEffectEditingRuntime runtime)
{
    private readonly IEffectEditingRuntime _runtime = runtime;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowNamedFloatingPointLiterals,
    };

    private static readonly Guid PlaceholderProviderId = new("0f0f0f0f-1111-2222-3333-444444444444");

    public EffectPanelResponse Handle(EffectPanelRequest request)
    {
        var snapshot = BuildSnapshot(request, out var error, out var changed);
        return new EffectPanelResponse
        {
            Available = snapshot.Available,
            UnavailableReason = snapshot.UnavailableReason ?? "",
            PanelJson = JsonSerializer.Serialize(snapshot, JsonOptions),
            Changed = changed,
            ErrorMessage = error ?? "",
        };
    }

    internal bool ApplyClipAction(ClipDraftDTO clip, EffectEditAction action, EffectStage? stage = null,
        bool dynamicEffects = false, bool supportsNativeEffects = false)
    {
        if (!_runtime.IsAvailable)
            throw new InvalidOperationException(_runtime.UnavailableReason ?? "The effect provider runtime is not available.");
        if (stage is null && action.Kind == EffectEditKind.AddProvider)
            throw new ArgumentException("An effect stage is required when adding an effect provider.");
        var resolvedStage = stage ?? ResolveProviderStage(clip, action.ProviderId);
        var request = new EffectPanelRequest
        {
            ProvidersJson = JsonSerializer.Serialize(clip.EffectProviders ?? [], JsonOptions),
            Stage = (int)resolvedStage,
            ClipType = (int)clip.ClipType,
            DynamicEffects = dynamicEffects,
            HasBoundSoundTrack = !string.IsNullOrWhiteSpace(clip.BindedSoundTrack),
            SupportsNativeEffects = supportsNativeEffects,
            ClipStartFrame = 0,
            ClipDuration = (int)Math.Min(clip.Duration, int.MaxValue),
            ActionJson = JsonSerializer.Serialize(action, JsonOptions),
            ClipId = clip.Id,
        };
        var response = Handle(request);
        if (!string.IsNullOrEmpty(response.ErrorMessage)) throw new ArgumentException(response.ErrorMessage);
        if (!response.Changed) throw new InvalidOperationException("The effect edit did not change the clip effect graph.");
        var panel = JsonSerializer.Deserialize<EffectPanelSnapshot>(response.PanelJson, JsonOptions)
            ?? throw new InvalidDataException("The effect panel snapshot is invalid.");
        clip.EffectProviders = string.IsNullOrWhiteSpace(panel.ProvidersJson)
            ? []
            : JsonSerializer.Deserialize<EffectProviderJSONStructure[]>(panel.ProvidersJson, JsonOptions) ?? [];
        return true;
    }

    private EffectStage ResolveProviderStage(ClipDraftDTO clip, Guid providerId)
    {
        var structures = ParseProviders(JsonSerializer.Serialize(clip.EffectProviders ?? [], JsonOptions));
        var providers = _runtime.RestoreProviders(structures, out _);
        if (providers.TryGetValue(providerId, out var provider)) return provider.Stage;
        throw new ArgumentException($"Effect provider '{providerId}' was not found.");
    }

    private EffectPanelSnapshot BuildSnapshot(EffectPanelRequest request, out string? error, out bool changed)
    {
        error = null;
        changed = false;
        var stage = (EffectStage)request.Stage;
        var clipType = (ClipMode)request.ClipType;
        var dynamicEffects = request.DynamicEffects;
        var snapshot = new EffectPanelSnapshot
        {
            Stage = stage.ToString(),
            ClipType = clipType.ToString(),
            Available = _runtime.IsAvailable,
            UnavailableReason = _runtime.UnavailableReason,
        };
        if (!_runtime.IsAvailable)
        {
            snapshot.ProvidersJson = request.ProvidersJson ?? "";
            snapshot.Diagnostics.Add(new EffectPanelDiagnostic
            {
                Code = "EffectRuntimeUnavailable",
                Message = _runtime.UnavailableReason ?? "The effect provider runtime is not available in this editing process.",
            });
            return snapshot;
        }

        var structures = ParseProviders(request.ProvidersJson);
        var providers = _runtime.RestoreProviders(structures, out var restoreDiagnostics);
        var unavailable = structures?.Where(p => !providers.ContainsKey(p.Id)).ToArray();
        snapshot.Diagnostics.AddRange(restoreDiagnostics);

        var selectionTarget = GetSelectionTarget(stage, clipType, request.HasBoundSoundTrack);
        var effectTarget = GetEffectTarget(clipType, request.SupportsNativeEffects);
        IEffectProvider? placeholder = null;
        var mixtureType = clipType == ClipMode.AudioClip ? EffectType.AudioMixtureProvider : EffectType.MixtureProvider;
        if (stage == EffectStage.Composition
            && !providers.Values.Any(p => p.TypeOfEffect == mixtureType)
            && (clipType == ClipMode.AudioClip ? _runtime.CreateAudioMixturePlaceholder() : _runtime.CreateMixturePlaceholder()) is { } created)
        {
            placeholder = created;
            placeholder.Id = PlaceholderProviderId;
            placeholder.Stage = stage;
            placeholder.DisconnectMainInput();
            placeholder.SetFinalOutputSource(false);
        }

        if (!string.IsNullOrWhiteSpace(request.ActionJson))
        {
            try
            {
                var action = JsonSerializer.Deserialize<EffectEditAction>(request.ActionJson, JsonOptions)
                    ?? throw new ArgumentException("The effect edit action is empty.");
                changed = Apply(action, providers, ref placeholder, stage, selectionTarget, effectTarget, dynamicEffects);
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or KeyNotFoundException or FormatException)
            {
                error = ex.Message;
            }
        }

        snapshot.ProvidersJson = SerializeProviders(providers, unavailable);
        if (providers.Values.Any(p => p.TypeOfEffect == mixtureType)) placeholder = null;
        var allProviders = new Dictionary<Guid, IEffectProvider>(providers);
        if (placeholder is not null) allProviders[placeholder.Id] = placeholder;
        BuildPanel(snapshot, allProviders, placeholder, stage, clipType, selectionTarget, effectTarget,
            request.ShowAllEffects, dynamicEffects, request.ClipStartFrame, request.ClipDuration);
        return snapshot;
    }

    private bool Apply(EffectEditAction action, Dictionary<Guid, IEffectProvider> providers, ref IEffectProvider? placeholder,
        EffectStage stage, EffectTarget selectionTarget, EffectTarget effectTarget, bool dynamicEffects)
    {
        if (placeholder is not null && action.ProviderId == placeholder.Id)
        {
            providers[placeholder.Id] = placeholder;
            _runtime.AutoConnectProviderToOutput(providers, placeholder, effectTarget);
            placeholder = null;
        }

        switch (action.Kind)
        {
            case EffectEditKind.AddProvider:
                {
                    var typeName = action.TypeName ?? throw new ArgumentException("A provider type name is required.");
                    if (!_runtime.Factories.TryGetValue(typeName, out var factory))
                        throw new ArgumentException($"Effect provider type '{typeName}' is unavailable.");
                    var instance = factory();
                    instance.Stage = stage;
                    if (!instance.SupportsStage(stage)
                        || stage == EffectStage.SourceReplacement && instance.TypeOfEffect != EffectType.SourceReplacement
                        || !CanSelectProvider(instance, selectionTarget, hideKeyFramedProviders: true))
                        throw new ArgumentException($"Effect provider '{typeName}' cannot be added to stage '{stage}'.");
                    instance.Id = Guid.NewGuid();
                    instance.DisconnectMainInput();
                    instance.SetFinalOutputSource(false);
                    providers[instance.Id] = instance;
                    _runtime.AutoConnectProviderToOutput(providers, instance, effectTarget);
                    return true;
                }
            case EffectEditKind.RemoveProvider:
                return _runtime.RemoveProvider(providers, action.ProviderId);
            case EffectEditKind.SetEnabled:
                GetProvider(providers, action.ProviderId).Enabled = action.Enabled ?? true;
                return true;
            case EffectEditKind.SetName:
                GetProvider(providers, action.ProviderId).Name = action.Name?.Trim() ?? "";
                return true;
            case EffectEditKind.SetInputAnchor:
                SetInputAnchor(providers, GetProvider(providers, action.ProviderId), action.SourceId, dynamicEffects);
                return true;
            case EffectEditKind.SetOutputAnchor:
                SetOutputAnchor(providers, action);
                return true;
            case EffectEditKind.SetFieldValue:
                SetFieldValue(GetProvider(providers, action.ProviderId), action.FieldId, action.ValueJson);
                return true;
            case EffectEditKind.SetContinuousRange:
                SetContinuousRange(GetProvider(providers, action.ProviderId), action, placeholder is not null);
                return true;
            default:
                throw new ArgumentException($"Unknown effect edit kind '{action.Kind}'.");
        }
    }

    private static IEffectProvider GetProvider(IDictionary<Guid, IEffectProvider> providers, Guid id)
        => providers.TryGetValue(id, out var provider)
            ? provider
            : throw new KeyNotFoundException($"Effect provider '{id}' was not found.");

    private void SetInputAnchor(IReadOnlyDictionary<Guid, IEffectProvider> providers, IEffectProvider target,
        string? source, bool dynamicEffects)
    {
        var sourceId = string.IsNullOrWhiteSpace(source) ? IEffectProvider.NoConnectionGUID.ToString() : source;
        if (sourceId != IEffectProvider.NoConnectionGUID.ToString())
        {
            var types = EffectFieldTypeResolution.ResolveAsync(providers).GetAwaiter().GetResult();
            var candidate = types.ResolveBindingCandidate(target, EffectProviderAnchorExtensions.InputKey, sourceId);
            if (candidate is null || !candidate.AreInputsCompatible(target) || _runtime.HasTypeErrors(candidate, dynamicEffects))
                throw new ArgumentException($"Source '{sourceId}' cannot feed the primary input of '{target.Name}'.");
        }
        target.SetMainInputSource(sourceId);
    }

    private void SetOutputAnchor(IDictionary<Guid, IEffectProvider> providers, EffectEditAction action)
    {
        var target = GetProvider(providers, action.ProviderId);
        var outputId = action.OutputId;
        if (action.OutputProviderId is null)
        {
            if (target.HasNamedOutputs() && outputId is not null)
            {
                if (!target.OutFields.ContainsKey(outputId))
                    throw new ArgumentException($"Output port '{outputId}' was not found on provider '{target.Name}'.");
                _runtime.RemoveReferencesTo(providers.Values, EffectProviderOutputExtensions.CreateOutputSourceId(target.Id, outputId));
                if (target.IsFinalOutputSource() && target.GetFinalOutputFieldId() == outputId) target.SetFinalOutputSource(false);
                return;
            }
            _runtime.SetFinalOutput(providers, null, target.Stage);
            return;
        }
        _runtime.SetFinalOutput(providers, action.OutputProviderId, target.Stage, outputId);
    }

    private static void SetFieldValue(IEffectProvider provider, string? fieldId, string? valueJson)
    {
        if (string.IsNullOrWhiteSpace(fieldId)) throw new ArgumentException("A field id is required.");
        if (!provider.Fields.TryGetValue(fieldId, out var field) || field is null)
        {
            var separator = fieldId.LastIndexOf('_');
            if (separator <= 0 || !provider.Fields.ContainsKey(fieldId[..separator]))
                throw new KeyNotFoundException($"Field '{fieldId}' was not found on provider '{provider.Name}'.");
            provider.Fields[fieldId] = new StaticEffectArgumentField
            {
                Id = fieldId, FieldType = EffectArgumentFieldType.Integer,
                Value = JsonSerializer.Deserialize<JsonElement>(valueJson ?? "null", JsonOptions),
            };
            return;
        }
        if (field.FieldType.HasFlag(EffectArgumentFieldType.CanNotBeStatic))
            throw new ArgumentException($"Field '{fieldId}' requires a dynamic binding.");

        using var document = JsonDocument.Parse(string.IsNullOrWhiteSpace(valueJson) ? "null" : valueJson);
        var converted = ConvertFieldValue(field, document.RootElement);
        ValidateFieldRange(field, converted);
        provider.Fields[fieldId] = new StaticEffectArgumentField
        {
            Id = fieldId, FieldType = field.FieldType, TypeContract = field.TypeContract,
            Value = converted, DefaultValue = field.DefaultValue, MinValue = field.MinValue,
            MaxValue = field.MaxValue, PresetOptions = field.PresetOptions, Remarks = field.Remarks,
        };
    }

    private static void SetContinuousRange(IEffectProvider provider, EffectEditAction action, bool isPlaceholder)
    {
        if (isPlaceholder) throw new ArgumentException("Materialize the mixture provider before editing its range.");
        if (!provider.Fields.ContainsKey(nameof(IContinuousEffect.IsScoped))
            || !provider.Fields.ContainsKey(nameof(IContinuousEffect.StartPoint))
            || !provider.Fields.ContainsKey(nameof(IContinuousEffect.EndPoint)))
            throw new ArgumentException($"Provider '{provider.Name}' does not support a continuous effect range.");
        bool scoped = action.Scoped ?? true;
        int start = action.Start ?? 0;
        int end = action.End ?? 0;
        if (scoped && (start < 0 || start >= end))
            throw new ArgumentOutOfRangeException(nameof(action.Start), "The effect range requires 0 <= start < end.");
        SetValue(nameof(IContinuousEffect.IsScoped), scoped);
        SetValue(nameof(IContinuousEffect.StartPoint), start);
        SetValue(nameof(IContinuousEffect.EndPoint), end);
        provider.Fields = provider.Fields;

        void SetValue(string id, object value)
        {
            if (provider.Fields[id] is StaticEffectArgumentField field) field.Value = value;
            else provider.Fields[id] = new StaticEffectArgumentField { Id = id, FieldType = provider.Fields[id].FieldType, Value = value };
        }
    }

    private void BuildPanel(EffectPanelSnapshot snapshot, Dictionary<Guid, IEffectProvider> providers, IEffectProvider? placeholder,
        EffectStage stage, ClipMode clipType, EffectTarget selectionTarget, EffectTarget effectTarget,
        bool showAllEffects, bool dynamicEffects, int clipStartFrame, int clipDuration)
    {
        var types = providers.Count > 0 ? new EffectFieldTypeResolution(providers) : null;
        foreach (var diagnostic in _runtime.ValidateBindings(providers, types ?? new EffectFieldTypeResolution(providers), dynamicEffects))
            snapshot.Diagnostics.Add(diagnostic);

        var haveManySpeedVariance = providers.Values.Count(p => p.TypeOfEffect.HasFlag(EffectType.SpeedVarianceProvider)) >= 2;
        var filtered = providers
            .Where(p => p.Value.Stage == stage
                && (stage != EffectStage.SourceReplacement || p.Value.TypeOfEffect == EffectType.SourceReplacement)
                && p.Value.TypeOfEffect != EffectType.Transform
                && (showAllEffects
                    || (!p.Value.Target.HasFlag(EffectTarget.IsNotVisibleInEffectEditor)
                        && (p.Value.Target.HasFlag(EffectTarget.ValueProvider)
                            || AreTargetsCompatible(p.Value.Target,
                                stage == EffectStage.SourceReplacement ? selectionTarget : effectTarget)))
                    || (p.Value.Target == EffectTarget.SpeedVariance && haveManySpeedVariance)
                    || (p.Value.Target == EffectTarget.Mixture && stage == EffectStage.Composition)
                    || (p.Value.Target.HasFlag(EffectTarget.AudioMixture) && stage == EffectStage.Composition)
                    || (p.Value.Stage == EffectStage.Composition && p.Value.IsRenderingAudioEffect()
                        && AreTargetsCompatible(p.Value.Target, selectionTarget))))
            .ToList();
        var sorted = SortProviders(filtered);

        var inputOptions = types is null
            ? new Dictionary<Guid, List<string>>()
            : BuildInputCandidateSources(sorted.Select(p => p.Value).ToArray(), providers, types, showAllEffects);
        var outputTargets = new Dictionary<string, List<EffectPanelOutputTarget>>();
        foreach (var provider in providers.Values)
        {
            AddOutputTarget(provider.GetMainInputSource(), provider, EffectProviderAnchorExtensions.InputKey);
            foreach (var binding in provider.EnumerateFieldBindings())
                AddOutputTarget(binding.Value, provider, binding.Key);
        }
        void AddOutputTarget(string source, IEffectProvider consumer, string fieldId)
        {
            if (!EffectProviderOutputExtensions.TryParseOutputSourceId(source, out var id, out _) || !providers.ContainsKey(id)) return;
            if (!outputTargets.TryGetValue(source, out var targets)) outputTargets[source] = targets = [];
            targets.Add(new EffectPanelOutputTarget
            {
                ConsumerProviderId = consumer.Id, ConsumerName = consumer.Name,
                FieldId = fieldId, IsInputAnchor = fieldId == EffectProviderAnchorExtensions.InputKey,
            });
        }

        var diagnosticsByProvider = snapshot.Diagnostics.Where(d => d.ProviderId.HasValue).ToLookup(d => d.ProviderId!.Value);
        foreach (var entry in sorted)
        {
            var provider = entry.Value;
            var item = new EffectPanelProvider
            {
                Id = provider.Id,
                TypeName = provider.TypeName,
                FromPlugin = provider.FromPlugin,
                Name = provider.Name,
                Enabled = provider.Enabled,
                TypeOfEffect = provider.TypeOfEffect.ToString(),
                Target = provider.Target.ToString(),
                IsKeyFramed = provider.Target.HasFlag(EffectTarget.IsKeyFramed) || provider is IKeyFramedEffectProvider,
                IsPlaceholder = ReferenceEquals(provider, placeholder),
                IsTransform = provider.TypeOfEffect == EffectType.Transform,
                IsSpeedVariance = provider.TypeOfEffect == EffectType.SpeedVarianceProvider,
                IsMixture = provider.TypeOfEffect is EffectType.MixtureProvider or EffectType.AudioMixtureProvider,
                IsSourceReplacement = provider.TypeOfEffect == EffectType.SourceReplacement,
                CanRemove = stage != EffectStage.Composition || provider.TypeOfEffect is not (EffectType.Transform or EffectType.MixtureProvider or EffectType.AudioMixtureProvider),
                HasMainInputAnchor = provider.InFields.ContainsKey(EffectProviderAnchorExtensions.InputKey),
                HasMainPictureInput = provider.HasMainPictureInput(),
                SerializedProviderJson = JsonSerializer.Serialize(_runtime.SerializeProvider(provider), JsonOptions),
                CurrentInputSource = provider.GetMainInputSource(),
                Diagnostics = diagnosticsByProvider[provider.Id].ToList(),
            };
            foreach (var field in provider.Fields.Values)
            {
                if (field.FieldType.HasFlag(EffectArgumentFieldType.NotVisibleInEffectPanel)
                    || field.FieldType.HasFlag(EffectArgumentFieldType.InternalUseOnly)) continue;
                item.Fields.Add(new EffectPanelField
                {
                    Id = field.Id,
                    FieldType = field.FieldType.ToString(),
                    BaseType = field.FieldType.BaseType().ToString(),
                    IsDynamic = field.IsDynamic,
                    IsContent = field.FieldType.IsContent(),
                    CannotBeDynamic = field.FieldType.HasFlag(EffectArgumentFieldType.CannotBeDynamic),
                    Value = GetFieldValue(field)?.ToString(),
                    DefaultValue = field.DefaultValue,
                    MinValue = field.MinValue,
                    MaxValue = field.MaxValue,
                    PresetOptions = field.PresetOptions,
                    Remarks = field.Remarks,
                    TypeContractId = field.TypeContract?.Id,
                });
            }
            item.InputOptions = BuildInputOptions(provider, inputOptions.GetValueOrDefault(provider.Id, []), providers);
            item.Outputs = BuildOutputs(provider, outputTargets, types);
            item.ContinuousRange = ReadContinuousRange(provider, clipStartFrame, clipDuration);
            snapshot.Providers.Add(item);
        }

        foreach (var (typeName, factory) in _runtime.Factories.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            try
            {
                var instance = factory();
                if (!instance.SupportsStage(stage)
                    || (stage == EffectStage.SourceReplacement && instance.TypeOfEffect != EffectType.SourceReplacement)
                    || !CanSelectProvider(instance, selectionTarget, hideKeyFramedProviders: true)) continue;
                snapshot.AddableProviderTypes.Add(new EffectPanelProviderType
                {
                    TypeName = typeName, FromPlugin = instance.FromPlugin,
                    EffectType = instance.TypeOfEffect.ToString(), Target = instance.Target.ToString(),
                    IsPipeline = instance.Target.HasFlag(EffectTarget.Pipeline),
                });
            }
            catch (Exception ex)
            {
                snapshot.Diagnostics.Add(new EffectPanelDiagnostic { Code = "ProviderUnavailable", Message = $"{typeName}: {ex.Message}" });
            }
        }
    }

    private static List<KeyValuePair<Guid, IEffectProvider>> SortProviders(List<KeyValuePair<Guid, IEffectProvider>> providers)
    {
        var sorted = new List<KeyValuePair<Guid, IEffectProvider>>();
        var byId = providers.ToDictionary(p => p.Key);
        var consumers = providers.ToLookup(p => EffectProviderOutputExtensions.TryParseOutputSourceId(p.Value.GetMainInputSource(), out var id, out _)
            ? id : IEffectProvider.NoConnectionGUID);
        var visited = new HashSet<Guid>();
        var queue = new Queue<Guid>();
        foreach (var provider in providers)
            if (provider.Value.GetMainInputSource() == IEffectProvider.InputAnchorGUID.ToString()) queue.Enqueue(provider.Key);
        while (queue.Count > 0)
        {
            var id = queue.Dequeue();
            if (!visited.Add(id)) continue;
            sorted.Add(byId[id]);
            foreach (var consumer in consumers[id])
                if (!visited.Contains(consumer.Key)) queue.Enqueue(consumer.Key);
        }
        foreach (var provider in providers)
            if (!visited.Contains(provider.Key)) sorted.Add(provider);
        return sorted;
    }

    private static Dictionary<Guid, List<string>> BuildInputCandidateSources(IReadOnlyList<IEffectProvider> targets,
        IReadOnlyDictionary<Guid, IEffectProvider> providers, EffectFieldTypeResolution types, bool showInternal)
    {
        var outputs = providers.Values
            .Where(p => showInternal || !p.Target.HasFlag(EffectTarget.IsNotVisibleInEffectEditor))
            .SelectMany(p => types.GetContext(p.Id).State.Outputs.Keys.Select(key =>
            {
                string? outputId = p.HasNamedOutputs() ? key : null;
                return (Provider: p, OutputId: outputId,
                    Source: outputId is null ? p.Id.ToString() : EffectProviderOutputExtensions.CreateOutputSourceId(p.Id, outputId));
            })).ToArray();
        var options = new Dictionary<Guid, List<string>>();
        foreach (var target in targets)
        {
            if (target.TypeOfEffect is EffectType.Transform or EffectType.SpeedVarianceProvider
                or EffectType.MixtureProvider or EffectType.AudioMixtureProvider or EffectType.SourceReplacement
                || !target.InFields.ContainsKey(EffectProviderAnchorExtensions.InputKey)) continue;
            var sources = options[target.Id] = [];
            foreach (var output in outputs)
            {
                if (output.Provider.Id == target.Id || output.Provider.Stage != target.Stage
                    || output.Provider is ClipArgumentProvider || output.Provider.TypeOfEffect == EffectType.Transform) continue;
                var candidate = types.ResolveBindingCandidate(target, EffectProviderAnchorExtensions.InputKey, output.Source);
                if (candidate is not null && output.Provider.CanConnectContent(target, output.OutputId, candidate)
                    && candidate.AreInputsCompatible(target)) sources.Add(output.Source);
            }
            foreach (var source in BuiltInInputSources)
            {
                if (target.Stage == EffectStage.SpeedVariance && source != IEffectProvider.InputAnchorGUID.ToString()) continue;
                var candidate = types.ResolveBindingCandidate(target, EffectProviderAnchorExtensions.InputKey, source);
                var sourceType = source == IEffectProvider.InputAnchorGUID.ToString()
                    ? target.Stage.GetContentType() : ValueProviderFrameContext.SourceType(source);
                if (candidate is not null
                    && EffectFieldTypes.AreCompatible(sourceType, candidate.GetInputType(target, EffectProviderAnchorExtensions.InputKey))
                    && candidate.AreInputsCompatible(target)) sources.Add(source);
            }
        }
        return options;
    }

    private static List<EffectPanelPortOption> BuildInputOptions(IEffectProvider provider, List<string> candidates,
        IReadOnlyDictionary<Guid, IEffectProvider> providers)
    {
        var result = new List<EffectPanelPortOption>();
        var current = provider.GetMainInputSource();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        void Add(EffectPanelPortOption option)
        {
            if (!seen.Add(option.SourceId)) return;
            option.IsCurrent = option.SourceId == current;
            result.Add(option);
        }
        foreach (var source in candidates) Add(DescribeSource(source, providers));
        foreach (var source in BuiltInInputSources) Add(DescribeSource(source, providers));
        Add(DescribeSource(current, providers));
        return result;
    }

    private static EffectPanelPortOption DescribeSource(string source, IReadOnlyDictionary<Guid, IEffectProvider> providers)
    {
        var option = new EffectPanelPortOption { SourceId = source };
        if (source == IEffectProvider.NoConnectionGUID.ToString()) { option.Kind = "NoConnection"; return option; }
        if (source == IEffectProvider.InputAnchorGUID.ToString()) { option.Kind = "SourcePicture"; return option; }
        option.Kind = source switch
        {
            ValueProviderFrameContext.BuiltInFrameProviderId => "FrameIndex",
            ValueProviderFrameContext.BuiltInProgressProviderId => "Progress",
            ValueProviderFrameContext.ClipAudioProviderId => "ClipAudio",
            ValueProviderFrameContext.ClipPositionProviderId => "ClipPosition",
            ValueProviderFrameContext.BuiltInClipFrameProviderId => "ClipFrame",
            ValueProviderFrameContext.BuiltInProjectProgressProviderId => "ProjectProgress",
            ValueProviderFrameContext.BuiltInAudioSampleProviderId => "GlobalMix",
            _ => "ProviderOutput",
        };
        if (option.Kind == "ProviderOutput"
            && EffectProviderOutputExtensions.TryParseOutputSourceId(source, out var providerId, out var outputId)
            && providers.TryGetValue(providerId, out var provider))
        {
            option.ProviderId = providerId;
            option.OutputId = outputId;
            option.ProviderName = provider.Name;
        }
        return option;
    }

    private static List<EffectPanelOutput> BuildOutputs(IEffectProvider provider,
        IReadOnlyDictionary<string, List<EffectPanelOutputTarget>> outputTargets, EffectFieldTypeResolution? types)
    {
        var result = new List<EffectPanelOutput>();
        foreach (var (outputId, field) in provider.GetOutputFields())
        {
            var source = provider.HasNamedOutputs()
                ? EffectProviderOutputExtensions.CreateOutputSourceId(provider.Id, outputId)
                : provider.Id.ToString();
            var isFinal = provider.IsFinalOutputSource()
                && (!provider.HasNamedOutputs() || provider.GetFinalOutputFieldId() == outputId);
            var targets = outputTargets.TryGetValue(source, out var bound) ? new List<EffectPanelOutputTarget>(bound) : [];
            result.Add(new EffectPanelOutput
            {
                OutputId = provider.HasNamedOutputs() ? outputId : "",
                FieldType = (types?.GetOutputType(provider, outputId) ?? field.FieldType).ToString(),
                IsContent = (types?.GetOutputType(provider, outputId) ?? field.FieldType).IsContent(),
                IsFinal = isFinal,
                Targets = targets,
            });
        }
        return result;
    }

    private static EffectPanelContinuousRange? ReadContinuousRange(IEffectProvider provider, int clipStartFrame, int clipDuration)
    {
        if (!provider.Fields.ContainsKey(nameof(IContinuousEffect.IsScoped))
            || !provider.Fields.ContainsKey(nameof(IContinuousEffect.StartPoint))
            || !provider.Fields.ContainsKey(nameof(IContinuousEffect.EndPoint))) return null;
        EffectParamConvert.TryConvertToBool(provider.Fields[nameof(IContinuousEffect.IsScoped)].GetGetter()(), out var scoped);
        EffectParamConvert.TryConvertToInt(provider.Fields[nameof(IContinuousEffect.StartPoint)].GetGetter()(), out var start);
        EffectParamConvert.TryConvertToInt(provider.Fields[nameof(IContinuousEffect.EndPoint)].GetGetter()(), out var end);
        return new EffectPanelContinuousRange
        {
            Supported = true, Scoped = scoped, Start = start, End = end,
            Min = clipStartFrame, Max = clipStartFrame + Math.Max(0, clipDuration),
        };
    }

    private string SerializeProviders(IReadOnlyDictionary<Guid, IEffectProvider> providers, EffectProviderJSONStructure[]? original)
    {
        var result = new List<EffectProviderJSONStructure>();
        foreach (var provider in providers.Values) result.Add(_runtime.SerializeProvider(provider));
        if (original is not null)
        {
            foreach (var structure in original)
                if (!providers.ContainsKey(structure.Id)) result.Add(structure);
        }
        return JsonSerializer.Serialize(result, JsonOptions);
    }

    private static EffectProviderJSONStructure[]? ParseProviders(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        return JsonSerializer.Deserialize<EffectProviderJSONStructure[]>(json, JsonOptions);
    }

    internal static bool CanSelectProvider(IEffectProvider provider, EffectTarget target,
        bool ignoreIsNotVisibleInNewEffectSelector = false, bool hideKeyFramedProviders = false,
        bool includePipelineProviders = false)
    {
        const EffectTarget targetKinds = EffectTarget.Video | EffectTarget.Audio | EffectTarget.Text
            | EffectTarget.VectorComponent | EffectTarget.VectorPicture | EffectTarget.SpeedVariance | EffectTarget.Mixture
            | EffectTarget.ColorAdjustment | EffectTarget.SourceReplacement | EffectTarget.ValueProvider | EffectTarget.ClipPosition
            | EffectTarget.AudioMixture;
        bool pipeline = provider.Target.HasFlag(EffectTarget.Pipeline);
        if (provider.TypeOfEffect == EffectType.Transform || pipeline && !includePipelineProviders) return false;
        if (!pipeline && target != EffectTarget.NotSpecified && (provider.Target & target & targetKinds) == 0) return false;
        if (!pipeline && target != EffectTarget.NotSpecified && target.HasFlag(EffectTarget.Text)
            && provider.Target.HasFlag(EffectTarget.SourceReplacement)) return false;
        bool keyFramed = provider.Target.HasFlag(EffectTarget.IsKeyFramed) || provider is IKeyFramedEffectProvider;
        if (target != EffectTarget.NotSpecified && target.HasFlag(EffectTarget.IsKeyFramed) && !keyFramed) return false;
        return (!hideKeyFramedProviders || !keyFramed)
            && (ignoreIsNotVisibleInNewEffectSelector || !provider.Target.HasFlag(EffectTarget.IsNotVisibleInNewEffectSelector));
    }

    internal static EffectTarget GetSelectionTarget(EffectStage stage, ClipMode clipType, bool hasBoundSoundTrack) => stage switch
    {
        EffectStage.Text => EffectTarget.Text | EffectTarget.ValueProvider,
        EffectStage.VectorContent => EffectTarget.VectorComponent | EffectTarget.VectorPicture | EffectTarget.ValueProvider,
        EffectStage.SpeedVariance => EffectTarget.SpeedVariance | EffectTarget.ValueProvider,
        EffectStage.Composition => EffectTarget.Transform | EffectTarget.ValueProvider
            | (clipType == ClipMode.AudioClip ? EffectTarget.Audio | EffectTarget.AudioMixture
                : EffectTarget.Mixture | EffectTarget.Video | EffectTarget.ColorAdjustment
                    | (hasBoundSoundTrack || clipType == ClipMode.VideoClip ? EffectTarget.Audio | EffectTarget.AudioMixture : 0)),
        EffectStage.SourceReplacement => EffectTarget.SourceReplacement | EffectTarget.ValueProvider,
        EffectStage.Render => EffectTarget.ValueProvider | (clipType == ClipMode.AudioClip ? EffectTarget.Audio
            : EffectTarget.Video | EffectTarget.ColorAdjustment | EffectTarget.ClipPosition | (hasBoundSoundTrack ? EffectTarget.Audio : 0)),
        _ => EffectTarget.Video | EffectTarget.ColorAdjustment | EffectTarget.ClipPosition | EffectTarget.ValueProvider,
    };

    internal static EffectTarget GetEffectTarget(ClipMode clipType, bool supportsNativeEffects) => clipType switch
    {
        ClipMode.Special or ClipMode.MarkingClip => EffectTarget.NotSpecified,
        ClipMode.AudioClip => EffectTarget.Audio,
        ClipMode.TextClip or ClipMode.SubtitleClip => EffectTarget.Text | EffectTarget.Video | EffectTarget.VectorPicture | EffectTarget.ClipPosition,
        ClipMode.VectorCanvasClip or ClipMode.VectorComponentClip => EffectTarget.Video | EffectTarget.VectorComponent | EffectTarget.VectorPicture | EffectTarget.ClipPosition,
        _ => EffectTarget.Video | EffectTarget.ClipPosition | (supportsNativeEffects ? EffectTarget.VectorPicture : 0),
    };

    private static bool AreTargetsCompatible(EffectTarget left, EffectTarget right)
        => (left & right & (EffectTarget.Video | EffectTarget.Audio | EffectTarget.Text
            | EffectTarget.VectorComponent | EffectTarget.VectorPicture | EffectTarget.SpeedVariance
            | EffectTarget.Mixture | EffectTarget.ColorAdjustment | EffectTarget.SourceReplacement
            | EffectTarget.ValueProvider | EffectTarget.ClipPosition | EffectTarget.AudioMixture)) != 0;

    private static object? GetFieldValue(IEffectArgumentField field) => field switch
    {
        StaticEffectArgumentField staticField => staticField.Value,
        DynamicEffectParamField dynamicField => dynamicField.StaticFallbackValue,
        _ => field.DefaultValue,
    };

    private static object ConvertFieldValue(IEffectArgumentField field, JsonElement raw)
    {
        if (field.TypeContract is { } contract)
        {
            var customValue = EffectFieldTypes.ConvertInput(field.FieldType, raw);
            if (customValue is not CustomEffectPortValue custom || !string.Equals(custom.ContractId, contract.Id, StringComparison.Ordinal))
                throw new ArgumentException($"Field '{field.Id}' requires a value with port contract '{contract.Id}'.");
            return custom;
        }
        if (field.FieldType.HasFlag(EffectArgumentFieldType.Any))
        {
            if (raw.ValueKind == JsonValueKind.Null) throw new ArgumentException($"Field '{field.Id}' cannot be null.");
            return raw.Clone();
        }
        var value = JsonValue(raw);
        var type = field.FieldType & (EffectArgumentFieldType)0x3FF;
        return type switch
        {
            EffectArgumentFieldType.Integer when EffectParamConvert.TryConvertToInt(value, out var result) => result,
            EffectArgumentFieldType.UnsignedInteger when EffectParamConvert.TryConvertToUShort(value, out var result) => result,
            EffectArgumentFieldType.Numeric when EffectParamConvert.TryConvertToFloat(value, out var result) => result,
            EffectArgumentFieldType.Boolean when EffectParamConvert.TryConvertToBool(value, out var result) => result,
            EffectArgumentFieldType.Long => Convert.ToInt64(value, CultureInfo.InvariantCulture),
            EffectArgumentFieldType.UnsignedLong => Convert.ToUInt64(value, CultureInfo.InvariantCulture),
            EffectArgumentFieldType.String => value?.ToString() ?? string.Empty,
            _ when value is not null => value,
            _ => throw new ArgumentException($"Field '{field.Id}' cannot be null."),
        };
    }

    private static void ValidateFieldRange(IEffectArgumentField field, object value)
    {
        if (field.PresetOptions is { Length: > 0 } && value is string text
            && !field.PresetOptions.Contains(text, StringComparer.OrdinalIgnoreCase))
            throw new ArgumentException($"Field '{field.Id}' must be one of: {string.Join(", ", field.PresetOptions)}.");
        if (!double.TryParse(Convert.ToString(value, CultureInfo.InvariantCulture), NumberStyles.Float,
            CultureInfo.InvariantCulture, out var number)) return;
        if (double.TryParse(field.MinValue, NumberStyles.Float, CultureInfo.InvariantCulture, out var min) && number < min)
            throw new ArgumentOutOfRangeException(field.Id, $"Value must be at least {min}.");
        if (double.TryParse(field.MaxValue, NumberStyles.Float, CultureInfo.InvariantCulture, out var max) && number > max)
            throw new ArgumentOutOfRangeException(field.Id, $"Value must be at most {max}.");
    }

    private static object? JsonValue(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString(),
        JsonValueKind.Number => value.TryGetInt64(out var integer) ? integer : value.GetDouble(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.Null or JsonValueKind.Undefined => null,
        _ => value.Clone(),
    };

    private static readonly string[] BuiltInInputSources =
    [
        IEffectProvider.InputAnchorGUID.ToString(),
        ValueProviderFrameContext.BuiltInFrameProviderId,
        ValueProviderFrameContext.BuiltInProgressProviderId,
        ValueProviderFrameContext.BuiltInClipFrameProviderId,
        ValueProviderFrameContext.BuiltInProjectProgressProviderId,
        ValueProviderFrameContext.BuiltInAudioSampleProviderId,
        ValueProviderFrameContext.ClipAudioProviderId,
        ValueProviderFrameContext.ClipPositionProviderId,
    ];
}
