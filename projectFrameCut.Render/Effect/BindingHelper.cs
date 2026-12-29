using projectFrameCut.Render.RenderAPIBase.EffectAndMixture;
using projectFrameCut.Render.RenderAPIBase.Project;
using projectFrameCut.Shared;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace projectFrameCut.Render.Effect
{
    public static class EffectBindingHelper
    {
        /// <summary>
        /// Normalizes a loaded draft to provider-native effect data. Legacy data is
        /// read only here and is never emitted after the draft is saved.
        /// </summary>
        public static void NormalizeDraftProviders(DraftStructureJSON draft)
        {
            ArgumentNullException.ThrowIfNull(draft);

            foreach (ClipDraftDTO clip in draft.Clips)
                NormalizeClipProviders(clip);
        }

        public static void NormalizeClipProviders(ClipDraftDTO clip)
        {
            ArgumentNullException.ThrowIfNull(clip);

            if (clip.EffectProviders is { Length: > 0 })
            {
                if (clip.EffectProviders.Any(p => p.Stage is null))
                {
                    var restored = MigrateToEffectProviders(clip.EffectProviders, null, out var diagnostics);
                    if (diagnostics.Count == 0 && clip.EffectProviders.All(p => restored.ContainsKey(p.Id)))
                        clip.EffectProviders = restored.Values.Select(SerializeProvider).ToArray();
                }
                clip.EffectBundles = null;
                return;
            }

            if (clip.EffectBundles is not { Length: > 0 }) return;

            Dictionary<Guid, IEffectProvider> providers = MigrateToEffectProviders(null, clip.EffectBundles);
            if (providers.Count == 0) return;

            clip.EffectProviders = providers.Values.Select(SerializeProvider).ToArray();
            clip.EffectBundles = null;
        }

        public static EffectProviderJSONStructure SerializeProvider(IEffectProvider provider)
            => new()
            {
                Id = provider.Id,
                FromPlugin = provider.FromPlugin,
                TypeName = provider.TypeName,
                Name = provider.Name,
                Enabled = provider.Enabled,
                Stage = provider.Stage,
                AnchorsBindingState = new(provider.AnchorsBindingState ?? []),
                StaticFields = provider is ClipArgumentProvider clipArguments ? new(clipArguments.StaticValues) : provider.Fields
                    .Where(item => item.Value is StaticEffectArgumentField or DynamicEffectParamField)
                    .Where(item => !item.Value.FieldType.IsContent()
                        && item.Value.FieldType.BaseType() is not (EffectArgumentFieldType.AudioSample or EffectArgumentFieldType.SpeedVariance))
                    .Where(item => GetFieldValue(item.Value) is not projectFrameCut.Drawing.Base.IPicture
                        and not projectFrameCut.Drawing.Vector.VectorPicture and not IAudioSamples)
                    .ToDictionary(item => item.Key, item => (item.Value.FieldType.HasFlag(EffectArgumentFieldType.Any)
                        ? GetFieldValue(item.Value) : EffectParamConvert.Normalize(GetFieldValue(item.Value)))
                        ?? (item.Value.TypeContract is null ? new object() : null!)),
                MetaData = provider.MetaData is { Count: > 0 } ? new(provider.MetaData) : null,
            };

        private static object? GetFieldValue(IEffectArgumentField field) => field switch
        {
            StaticEffectArgumentField staticField => staticField.Value,
            DynamicEffectParamField dynamicField => dynamicField.StaticFallbackValue,
            _ => field.GetGetter()(),
        };

        /// <summary>
        /// 将旧的 EffectBundle 数据迁移为新的 <see cref="IEffectProvider"/> 实例集合。
        /// 若已存在新的 EffectProvider 数据则优先使用；否则从 EffectBundles 转换。
        /// 找不到对应工厂的类型会被跳过，保证加载过程稳定。
        /// </summary>
        public static Dictionary<Guid, IEffectProvider> MigrateToEffectProviders(
            EffectProviderJSONStructure[]? effectProviders,
            EffectBundleJSONStructure[]? effectBundles)
            => MigrateToEffectProviders(effectProviders, effectBundles, out _);

        /// <summary>
        /// Restores provider instances and reports recoverable problems which used to be silently
        /// ignored (for example an unavailable provider type or a duplicated provider id).
        /// Binding normalization diagnostics are returned as well so callers can decide whether a
        /// repaired graph is acceptable during initialization.
        /// </summary>
        public static Dictionary<Guid, IEffectProvider> MigrateToEffectProviders(
            EffectProviderJSONStructure[]? effectProviders,
            EffectBundleJSONStructure[]? effectBundles,
            out IReadOnlyList<BindingDiagnostic> diagnostics)
            => MigrateToEffectProviders(effectProviders, effectBundles, out diagnostics, normalizeBindings: true);

        public static Dictionary<Guid, IEffectProvider> MigrateToEffectProviders(
            EffectProviderJSONStructure[]? effectProviders,
            EffectBundleJSONStructure[]? effectBundles,
            out IReadOnlyList<BindingDiagnostic> diagnostics,
            bool normalizeBindings)
        {
            var result = new Dictionary<Guid, IEffectProvider>();
            var foundProblems = new List<BindingDiagnostic>();
            var factories = EffectHelper.EffectsProviderEnum;

            if (effectProviders is { Length: > 0 })
            {
                foreach (var p in effectProviders)
                {
                    if (p.Stage is not { } declaredStage || !Enum.IsDefined(declaredStage))
                    {
                        foundProblems.Add(new(p.Id, "UnsupportedStage", $"Effect provider {p.Id} uses an unsupported effect stage. Recreate its effect configuration."));
                        continue;
                    }
                    if (p.TypeName == RenderOutputProvider.ProviderTypeName)
                    {
                        var output = new RenderOutputProvider { Id = p.Id, Stage = declaredStage, Enabled = p.Enabled, Name = p.Name,
                            AnchorsBindingState = p.AnchorsBindingState ?? new(), MetaData = p.MetaData ?? new() };
                        RestoreStaticFields(output, p.StaticFields);
                        result.Add(output.Id, output);
                        continue;
                    }
                    if (p.TypeName == AudioOutputProvider.ProviderTypeName)
                    {
                        var output = new AudioOutputProvider { Id = p.Id, Enabled = p.Enabled,
                            AnchorsBindingState = p.AnchorsBindingState ?? new(), MetaData = p.MetaData ?? new() };
                        RestoreStaticFields(output, p.StaticFields);
                        result.Add(output.Id, output);
                        continue;
                    }
                    if (p.TypeName is ClipArgumentProvider.ProviderTypeName or ClipArgumentProvider.LegacyProviderTypeName)
                    {
                        var arguments = new ClipArgumentProvider
                        {
                            Id = p.Id,
                            Enabled = p.Enabled,
                            Name = p.Name,
                            AnchorsBindingState = p.AnchorsBindingState ?? new(),
                            MetaData = p.MetaData ?? new(),
                        };
                        arguments.RestoreStaticValues(p.StaticFields);
                        arguments.Stage = EffectStage.Parameters;
                        if (!result.TryAdd(p.Id, arguments))
                            foundProblems.Add(new(p.Id, "DuplicateProviderId", $"Multiple effect providers use id {p.Id}."));
                        continue;
                    }
                    if (!factories.TryGetValue(p.TypeName, out var factory)
                        && (p.TypeName != "OverlayBlend" || !factories.TryGetValue("BlendModeMixture", out factory)))
                    {
                        foundProblems.Add(new(p.Id, "UnknownProviderType",
                            $"Effect provider type '{p.TypeName}' from plugin '{p.FromPlugin}' is unavailable."));
                        continue;
                    }

                    try
                    {
                        var instance = factory();
                        if (p.TypeName == "OverlayBlend" && instance.TypeName == "BlendModeMixture")
                            Logger.LogDiagnostic($"Restored legacy OverlayBlend provider {p.Id} as BlendModeMixture.");
                        instance.Id = p.Id;
                        instance.Enabled = p.Enabled;
                        instance.Name = p.Name;
                        instance.AnchorsBindingState = p.AnchorsBindingState ?? new Dictionary<string, string>();
                        if (instance is SpeedVarianceToCustomProvider)
                        {
                            instance.ClearFieldBinding(SpeedVarianceToCustomProvider.FrameKey);
                            instance.ClearFieldBinding(SpeedVarianceToCustomProvider.LengthKey);
                        }
                        instance.MetaData = p.MetaData ?? new Dictionary<string, object>();
                        instance.Stage = declaredStage == EffectStage.Composition && instance.SupportedStages.Contains(EffectStage.SpeedVariance)
                            && (instance.TypeOfEffect == EffectType.SpeedVarianceProvider || instance is CustomToSpeedVarianceProvider or SpeedVarianceToCustomProvider)
                            ? EffectStage.SpeedVariance : declaredStage;
                        EffectStages.Validate(instance);
                        RestoreStaticFields(instance, p.StaticFields);
                        if (!result.TryAdd(instance.Id, instance))
                        {
                            foundProblems.Add(new(instance.Id, "DuplicateProviderId",
                                $"Multiple effect providers use id {instance.Id}."));
                        }
                    }
                    catch (Exception ex)
                    {
                        Logger.Log(ex, $"Restore effect provider {p.Id}", nameof(EffectBindingHelper));
                        foundProblems.Add(new(p.Id, "ProviderRestoreFailed",
                            $"Effect provider '{p.TypeName}' ({p.Id}) could not be restored: {ex.Message}"));
                    }
                }


                if (effectProviders.Any(p => p.TypeName == ClipArgumentProvider.LegacyProviderTypeName))
                    MigrateParameterStage(result);
                if (normalizeBindings) foundProblems.AddRange(NormalizeStoredBindings(result));
                MaterializeFields(result.Values);
                diagnostics = foundProblems;
                return result;
            }

            if (effectBundles is null)
            {
                diagnostics = foundProblems;
                return result;
            }

            foreach (var b in effectBundles)
            {
                if (!factories.TryGetValue(b.BundleTypeName, out var factory)
                    && (b.BundleTypeName != "OverlayBlend" || !factories.TryGetValue("BlendModeMixture", out factory)))
                {
                    foundProblems.Add(new(b.Id, "UnknownProviderType",
                        $"Legacy effect provider type '{b.BundleTypeName}' from plugin '{b.FromPlugin}' is unavailable."));
                    continue;
                }

                try
                {
                    var instance = factory();
                    instance.Id = b.Id;
                    instance.Enabled = b.Enabled;
                    instance.Name = b.Name;
                    instance.MetaData = new Dictionary<string, object>();
                    if (instance.HasMainPictureInput())
                        instance.SetMainInputSource(b.BindedInputId);
                    else
                        instance.DisconnectMainInput();
                    instance.SetFinalOutputSource(
                        instance.TryGetOutputField(null, out var legacyOutput) && legacyOutput.FieldType.HasFlag(EffectArgumentFieldType.IPicture)
                        && b.BindedOutputId == IEffectProvider.OutputAnchorGUID);
                    var legacyFields = new Dictionary<string, IEffectArgumentField>();
                    foreach (var kvp in b.Parameters ?? new Dictionary<string, object>())
                    {
                        legacyFields[kvp.Key] = new StaticEffectArgumentField(kvp.Value, EffectArgumentFieldType.Unknown);
                    }
                    instance.Fields = legacyFields;
                    if (!result.TryAdd(instance.Id, instance))
                    {
                        foundProblems.Add(new(instance.Id, "DuplicateProviderId",
                            $"Multiple effect providers use id {instance.Id}."));
                    }
                }
                catch (Exception ex)
                {
                    foundProblems.Add(new(b.Id, "ProviderRestoreFailed",
                        $"Legacy effect provider '{b.BundleTypeName}' ({b.Id}) could not be restored: {ex.Message}"));
                }
            }

            result.Values.FirstOrDefault(p => p.Enabled && p.TypeOfEffect == EffectType.SpeedVarianceProvider)
                ?.SetFinalOutputSource(true);

            if (normalizeBindings) foundProblems.AddRange(NormalizeStoredBindings(result));
            MaterializeFields(result.Values);
            diagnostics = foundProblems;
            return result;
        }

        /// <summary>
        /// Restores provider-owned static values from the provider JSON structure.
        /// Field metadata comes from the provider factory; only the persisted value is replaced.
        /// </summary>
        private static void RestoreStaticFields(IEffectProvider provider, Dictionary<string, object>? staticFields)
        {
            if (staticFields is null || staticFields.Count == 0) return;

            Dictionary<string, IEffectArgumentField> fields;
            try
            {
                fields = provider.Fields;
            }
            catch
            {
                return;
            }

            foreach (var (fieldId, rawValue) in staticFields)
            {
                if (!fields.TryGetValue(fieldId, out var descriptor) || descriptor.FieldType.BaseType() == EffectArgumentFieldType.SpeedVariance) continue;
                fields[fieldId] = new StaticEffectArgumentField
                {
                    Id = fieldId,
                    FieldType = descriptor.FieldType,
                    TypeContract = descriptor.TypeContract,
                    DataFormat = descriptor.DataFormat,
                    Value = (provider is EffectVariableProvider ? EffectVariableProvider.ConvertValue(descriptor.FieldType.BaseType(), rawValue)
                        : provider is AdvancedMathEffectProvider && (fieldId is "A" or "B" or "C")
                        ? AdvancedMathEffectProvider.ParseNumber(rawValue)
                        : provider is LinearRangeFunctionNodeEffectProvider && fieldId == LinearRangeFunctionNodeEffectProvider.InputKey
                        ? LinearRangeFunctionNodeEffectProvider.ParseNumber(rawValue)
                        : descriptor.TypeContract is not null ? EffectFieldTypes.ConvertInput(descriptor.FieldType, rawValue)
                        : descriptor.FieldType.HasFlag(EffectArgumentFieldType.Any)
                        ? rawValue : EffectParamConvert.Normalize(rawValue)) ?? (descriptor.TypeContract is null ? new object() : null!),
                    DefaultValue = descriptor.DefaultValue,
                    MinValue = descriptor.MinValue,
                    MaxValue = descriptor.MaxValue,
                    PresetOptions = descriptor.PresetOptions,
                    Remarks = descriptor.Remarks,
                };
            }

            provider.Fields = fields;
        }

        /// <summary>
        /// 将绑定到另一个 <see cref="IEffectProvider"/> 字段的值提供器构建为 <see cref="IValueProviderEffect"/>
        /// 并直接注入为该字段；返回所有被内联消费、应当从渲染管线中剔除的 provider 的 id。
        /// </summary>
        /// <remarks>
        /// 每次调用都会重建值提供器并刷新注入字段，保证对源 provider 参数的修改能传播到消费者。
        /// 被内联的值提供器不再被 <see cref="RebuildAllEffects"/> 构建，从而不会进入渲染管线。
        /// </remarks>
        private static HashSet<Guid> InlineValueProvidersIntoConsumers(IReadOnlyDictionary<Guid, IEffectProvider> providers,
            bool dynamicGraph = false, InlineValueGraph? inlineValues = null, bool forward = false)
        {
            var inlinedIds = new HashSet<Guid>();
            if (providers.Count == 0) return inlinedIds;

            foreach (var consumer in (forward ? providers.Values.ToList() : SortEffectProviders(providers)))
            {
                if (consumer is ClipArgumentProvider || dynamicGraph && DynamicEffectBindings.IsGraphProvider(consumer)) continue;
                if (consumer.Fields is null) continue;
                Dictionary<string, IEffectArgumentField>? fields;
                try
                {
                    fields = consumer.Fields;
                }
                catch
                {
                    continue; // 字段物化失败（例如缺少必填元数据），跳过该消费者，保证加载稳定。
                }

                foreach (var fieldKey in fields.Keys.ToList())
                {
                    var field = fields[fieldKey];
                    if (inlineValues is not null)
                    {
                        if (!consumer.TryGetFieldBinding(fieldKey, out var binding)
                            || !EffectProviderOutputExtensions.TryParseOutputSourceId(binding, out var id, out var outputId)
                            || !providers.TryGetValue(id, out var p) || !p.TryGetOutputField(outputId, out var output)
                            || !DynamicEffectBindings.CanInlineValue(p, providers, types: inlineValues.Types)) continue;
                        inlineValues.GetEffects(id);
                        fields[fieldKey] = inlineValues.CreateField(binding, fieldKey, output,
                            field is DynamicEffectParamField dynamicField ? dynamicField.StaticFallbackValue : EffectFieldTypes.DefaultValue(field));
                        inlinedIds.Add(id);
                        continue;
                    }
                    Guid sourceId;
                    if (field is DynamicEffectParamField df)
                    {
                        if (!Guid.TryParse(df.BoundProviderId, out sourceId)) continue;
                    }
                    else if (field is IValueProviderEffect vpe && Guid.TryParse(vpe.BindedEffectProvidingSystemID, out sourceId))
                    {
                        // 已内联过：仍走刷新路径，以同步源 provider 的最新参数。
                    }
                    else
                    {
                        continue;
                    }

                    if (!providers.TryGetValue(sourceId, out var source) || !source.Enabled || !source.Target.HasFlag(EffectTarget.ValueProvider)
                        || !DynamicEffectBindings.CanInlineValue(source, providers)) continue;

                    IValueProviderEffect? injected = null;
                    try
                    {
                        var built = source.Build();
                        injected = built.OfType<IValueProviderEffect>().FirstOrDefault();
                        if (injected is null && built.OfType<IFullDynamicValueProviderEffect>().FirstOrDefault() is { } fullDynamic
                            && source.GetSingleOutputField() is { } singleOut)
                        {
                            injected = new FullDynamicToStaticValueProviderWrapper(
                                fullDynamic,
                                singleOut.FieldType,
                                singleOut.Id,
                                source.InFields.ToDictionary(p => p.Key, p => p.Value.FieldType),
                                singleOut.TypeContract,
                                source.MetaData);
                        }
                    }
                    catch
                    {
                        injected = null; // 值提供器构建失败：保留原绑定，避免内联一个不可用的实例。
                    }
                    if (injected is null) continue; // 该 provider 无法构建出可内联的值提供器，保留原有绑定。

                    injected.BindedEffectProvidingSystemID = sourceId.ToString();
                    fields[fieldKey] = injected;
                    inlinedIds.Add(sourceId);
                }

                // EffectProviderBase.Fields 的 getter 每次返回新物化字典，必须整体 set 才能持久化。
                consumer.Fields = fields;
            }

            return inlinedIds;
        }

        /// <summary>
        /// 移除指定 provider 生成的所有 effect 条目（key 为 <c>{id}_{subIdx}</c> 或直接等于 id 字符串）。
        /// 用于将被内联的值提供器从渲染管线中剔除时，清理其残留的旧 effect。
        /// </summary>
        private static void RemoveProviderEffects(Dictionary<string, IEffect> effects, Guid providerId)
        {
            var idString = providerId.ToString();
            string prefix = idString + "_";
            foreach (var key in effects.Keys.ToList())
            {
                if (key == idString || key.StartsWith(prefix, StringComparison.Ordinal))
                {
                    effects.Remove(key);
                }
            }
        }

        public static Dictionary<string, IEffect>? RebuildAllEffects(
            IReadOnlyDictionary<Guid, IEffectProvider>? effectProviders,
            Dictionary<string, IEffect>? existingEffects,
            RenderAPIBase.ClipAndTrack.IClip? clip = null, object? inputDataFormat = null, IReadOnlyDictionary<string, object>? extraData = null)
        {
            if (DynamicEffectCalculation.Enabled(extraData ?? clip?.ExtraData) && effectProviders is not null)
                return FullDynamicEffectPipelineBuilder.Build(effectProviders, existingEffects, clip, inputDataFormat);
            var newEffects = new Dictionary<string, IEffect>();
            bool dynamicGraph = DynamicEffectBindings.RequiresGraph(effectProviders);
            bool hasSpeedStage = effectProviders?.Values.Any(p => p.Stage == EffectStage.SpeedVariance) == true;
            InlineValueGraph? inlineValues = null;
            EffectFieldTypeResolution? types = null;
            var graphEffects = new Dictionary<Guid, IEffect[]>();
            var graphs = new List<DynamicEffectGraph>();
            SpeedVarianceStage? speedStage = null;
            int globalIndex = 0;

            // Preserve manually-added effects (those without a BindedEffectProvidingSystemID) from the current Effects.
            if (existingEffects != null)
            {
                foreach (var kvp in existingEffects)
                {
                    if (!DynamicEffectBindings.IsGraphEffect(kvp.Value) && string.IsNullOrWhiteSpace(kvp.Value.BindedEffectProvidingSystemID)
                        && !(hasSpeedStage && kvp.Value is ISpeedVarianceProvider))
                    {
                        newEffects[kvp.Key] = kvp.Value;
                        if (kvp.Value.Index >= globalIndex)
                            globalIndex = kvp.Value.Index + 1;
                    }
                }
            }

            try
            {
                if (effectProviders != null)
                {
                    Rendering.TransformProcessing.ValidateProviders(effectProviders);
                    MaterializeFields(effectProviders.Values);
                    types = new(effectProviders, inputDataFormat: inputDataFormat);
                    inlineValues = dynamicGraph ? new InlineValueGraph(effectProviders, types) : null;
                    if (dynamicGraph && ValidateBindings(effectProviders, types, false) is { Count: > 0 } errors)
                        throw new InvalidOperationException("Invalid effect graph: " + string.Join(" ", errors.Select(e => e.Message)));
                    var activePictureProviders = GetActivePictureProviderIds(effectProviders, types);
                    var inlinedProviderIds = InlineValueProvidersIntoConsumers(effectProviders, dynamicGraph, inlineValues);
                    var sortedProviders = SortEffectProviders(effectProviders);
                    foreach (var bundleData in sortedProviders.Where(b => b.Enabled))
                    {
                        if (bundleData is ClipArgumentProvider or RenderOutputProvider or AudioOutputProvider) continue;
                        if (bundleData.Target.HasFlag(EffectTarget.ValueProvider) && !DynamicEffectBindings.IsGraphProvider(bundleData))
                        {
                            RemoveProviderEffects(newEffects, bundleData.Id);
                            continue;
                        }
                        if (bundleData is not IEffectProvider provider)
                        {
                            throw new InvalidOperationException($"{bundleData.TypeName} is not IEffectProvider");
                        }

                        // 已被内联进某个消费者字段的值提供器：跳过构建，使其不再进入渲染管线。
                        // 同时清除其可能残留的旧 effect 条目，避免渲染时仍执行它的值提取分支。
                        if (inlinedProviderIds.Contains(bundleData.Id) && !(dynamicGraph && DynamicEffectBindings.IsGraphProvider(bundleData)))
                        {
                            RemoveProviderEffects(newEffects, bundleData.Id);
                            continue;
                        }

                        var effects = inlineValues?.FindEffects(provider.Id) ?? BuildProviderEffects(provider, types);

                        if (!provider.Target.HasFlag(EffectTarget.ValueProvider)
                            && effects.Any(e => e.TypeOfEffect.GetStage() != provider.Stage
                                && !(provider.Stage == EffectStage.Composition
                                    && (provider.IsRenderingPictureEffect() && e is INormalEffect or IContinuousEffect
                                        || provider.IsRenderingAudioEffect() && e is IAudioNormalEffect or IAudioContinuousEffect))))
                        {
                            foreach (var effect in effects.OfType<IDisposable>()) effect.Dispose();
                            throw new InvalidOperationException($"Provider {provider.Id} built effects for another content stage.");
                        }
                        try { DynamicEffectBindings.ValidateMultipleOutputEffects(provider, effects); }
                        catch
                        {
                            foreach (var effect in effects.OfType<IDisposable>()) effect.Dispose();
                            throw;
                        }
                        if (provider.TypeOfEffect == EffectType.Transform)
                        {
                            var mode = Rendering.TransformProcessing.ReadEnum<RenderAPIBase.ClipAndTrack.TransformInputMode>(provider.MetaData,
                                Rendering.TransformProcessing.ModeKey);
                            var required = (provider.Target.HasFlag(EffectTarget.Audio) ? TransformDefinition.Audio : TransformDefinition.Clip) | (mode == RenderAPIBase.ClipAndTrack.TransformInputMode.OneInput
                                ? TransformDefinition.SupportOneInput : TransformDefinition.SupportTwoInput);
                            if (effects.Length != 1 || effects[0] is not RenderAPIBase.ClipAndTrack.ITransform transform || !transform.Definition.HasFlag(required))
                            {
                                foreach (var effect in effects) (effect as IDisposable)?.Dispose();
                                throw new InvalidOperationException($"Provider {provider.Id} must build one transform supporting {mode}.");
                            }
                        }

                        for (int i = 0; i < effects.Length; i++)
                        {
                            var effect = effects[i];
                            int subIdx = i;
                            effect.Name = $"EffectProvider {bundleData.TypeName}({bundleData.Id}){Environment.NewLine} - Subeffect #{subIdx}";
                            var detached = bundleData.Stage is EffectStage.Composition or EffectStage.SourceReplacement or EffectStage.Render
                                || dynamicGraph && DynamicEffectBindings.IsGraphProvider(bundleData)
                                || bundleData.Target.HasFlag(EffectTarget.ValueProvider)
                                || bundleData.TypeOfEffect == EffectType.Transform
                                || bundleData.TypeOfEffect is EffectType.AudioNormalEffect or EffectType.AudioContinuousEffect
                                || bundleData.Target.HasFlag(EffectTarget.Mixture)
                                || bundleData.Target.HasFlag(EffectTarget.SpeedVariance);
                            effect.Enabled = detached
                                ? bundleData.Enabled
                                : bundleData.Enabled && activePictureProviders.Contains(bundleData.Id);
                            effect.Index = globalIndex++;
                            effect.BindedEffectProvidingSystemID = bundleData.Id.ToString();
                            string key = $"{bundleData.Id}_{subIdx}";
                            if (newEffects.TryGetValue(key, out var previousEffect))
                            {
                                if (effect.RelativeWidth <= 0 && previousEffect.RelativeWidth > 0)
                                {
                                    effect.RelativeWidth = previousEffect.RelativeWidth;
                                }

                                if (effect.RelativeHeight <= 0 && previousEffect.RelativeHeight > 0)
                                {
                                    effect.RelativeHeight = previousEffect.RelativeHeight;
                                }
                            }
                            if (!Guid.TryParse(effect.Id, out _))
                            {
                                effect.Id = Guid.NewGuid().ToString();
                            }
                            newEffects[key] = effect;
                        }
                        if (dynamicGraph && DynamicEffectBindings.IsGraphProvider(provider)) graphEffects[provider.Id] = effects;
                    }

                }
                var result = newEffects
                    .Where(e => string.IsNullOrWhiteSpace(e.Value.BindedEffectProvidingSystemID)
                               || (effectProviders?.ContainsKey(Guid.TryParse(e.Value.BindedEffectProvidingSystemID, out var g) ? g : Guid.Empty) ?? false))
                    .ToDictionary();
                var retained = result.Values.ToHashSet(ReferenceEqualityComparer.Instance);
                foreach (var effect in newEffects.Values.Distinct(ReferenceEqualityComparer.Instance))
                {
                    if (!retained.Contains(effect) && effect is IDisposable disposable) disposable.Dispose();
                }
                DynamicEffectGraph? parameterGraph = null;
                if (dynamicGraph && effectProviders is not null)
                {
                    foreach (var id in graphEffects.Keys) RemoveProviderEffects(result, id);
                    foreach (var stage in graphEffects.Keys.Select(id => effectProviders[id].Stage)
                        .Concat(effectProviders.Values.Where(p => p is RenderOutputProvider or AudioOutputProvider or ClipArgumentProvider).Select(p => p.Stage)).Distinct())
                    {
                        var graph = new DynamicEffectGraph(effectProviders, graphEffects,
                            stage == EffectStage.SpeedVariance ? null : inlineValues, types, stage)
                        {
                            Index = graphEffects.Where(p => effectProviders[p.Key].Stage == stage)
                                .SelectMany(p => p.Value).Select(e => e.Index).DefaultIfEmpty(globalIndex).Min(),
                        };
                        graphs.Add(graph);
                        if (stage == EffectStage.SpeedVariance)
                        {
                            var speed = SpeedVarianceStage.Create(effectProviders.Values, graph.NodeEffects, types!, graph, graph.EvaluateSpeed);
                            speedStage = speed as SpeedVarianceStage;
                            if (speed is not null) result[SpeedVarianceStage.EffectKey] = speed;
                            continue;
                        }
                        if (stage == EffectStage.Parameters && clip is not null)
                        {
                            parameterGraph = graph;
                            continue;
                        }
                        IEffect effect = stage switch
                        {
                            EffectStage.VectorContent => new NativeDynamicEffectGraph(graph),
                            EffectStage.Composition => new DynamicMixtureGraph(graph),
                            _ => graph,
                        };
                        result[effect.TypeName] = effect;
                    }
                }
                if (clip is not null && inlineValues is not null && effectProviders is not null)
                {
                    var plan = new ClipEffectStagePlan(clip, effectProviders, inlineValues, parameterGraph);
                    clip.EffectStagePlan?.Dispose();
                    clip.EffectStagePlan = plan;
                }
                foreach (var old in existingEffects?.Values.OfType<IDisposable>().Distinct() ?? [])
                    if (old is not IEffect effect || !retained.Contains(effect)) old.Dispose();
                return result;
            }
            catch
            {
                var previous = existingEffects?.Values.ToHashSet(ReferenceEqualityComparer.Instance) ?? [];
                var ownedNodes = graphs.SelectMany(g => g.NodeEffects).ToHashSet(ReferenceEqualityComparer.Instance);
                speedStage?.Dispose();
                foreach (var graph in graphs) graph.Dispose();
                foreach (var effect in newEffects.Values.Concat(inlineValues?.Effects ?? []).Distinct(ReferenceEqualityComparer.Instance))
                {
                    if (!previous.Contains(effect) && !ownedNodes.Contains(effect) && effect is IDisposable disposable) disposable.Dispose();
                }
                throw;
            }
        }

        internal static void MigrateParameterStage(IReadOnlyDictionary<Guid, IEffectProvider> providers)
        {
            var pending = new Queue<IEffectProvider>(providers.Values.OfType<ClipArgumentProvider>());
            while (pending.TryDequeue(out var consumer))
            {
                foreach (var binding in consumer.AnchorsBindingState.Where(p => !EffectProviderAnchorExtensions.IsOutputBindingKey(p.Key)))
                {
                    if (!EffectProviderOutputExtensions.TryParseOutputSourceId(binding.Value, out var id, out _)
                        || !providers.TryGetValue(id, out var source) || source.Stage != EffectStage.Text
                        || !source.SupportedStages.Contains(EffectStage.Parameters)
                        || !source.Target.HasFlag(EffectTarget.ValueProvider)) continue;
                    source.Stage = EffectStage.Parameters;
                    pending.Enqueue(source);
                }
            }
        }

        internal static IEffect[] BuildProviderEffects(IEffectProvider provider, EffectFieldTypeResolution? types = null)
        {
            provider.ValidateOutputFields();
            bool hadPersistedImplementType = provider.MetaData.TryGetValue(
                EffectProviderBase.ImplementTypeParameterKey, out object? persistedImplementTypeValue);
            EffectImplementType? persistedImplementType = persistedImplementTypeValue switch
            {
                EffectImplementType value => value,
                int value when Enum.IsDefined(typeof(EffectImplementType), value) => (EffectImplementType)value,
                long value when value is >= int.MinValue and <= int.MaxValue && Enum.IsDefined(typeof(EffectImplementType), (int)value) => (EffectImplementType)(int)value,
                string value when Enum.TryParse(value, ignoreCase: true, out EffectImplementType parsed) => parsed,
                JsonElement { ValueKind: JsonValueKind.Number } value when value.TryGetInt32(out int parsed) && Enum.IsDefined(typeof(EffectImplementType), parsed) => (EffectImplementType)parsed,
                JsonElement { ValueKind: JsonValueKind.String } value when Enum.TryParse(value.GetString(), ignoreCase: true, out EffectImplementType parsed) => parsed,
                _ => null,
            };
            provider.MetaData[EffectProviderBase.ImplementTypeParameterKey] =
                (provider.TypeOfEffect == EffectType.Transform ? persistedImplementType : null)
                ?? EffectHelper.GetPicturePreference(provider.TypeName)
                ?? persistedImplementType
                ?? EffectHelper.DefaultImplementsType.GetValueOrDefault($"{provider.FromPlugin}.{provider.TypeName}", EffectImplementType.NotSpecified);
            try { return provider.BuildForDataFormat(types?.GetBuildDataFormat(provider)); }
            finally
            {
                if (hadPersistedImplementType)
                    provider.MetaData[EffectProviderBase.ImplementTypeParameterKey] = persistedImplementTypeValue!;
                else
                    provider.MetaData.Remove(EffectProviderBase.ImplementTypeParameterKey);
            }
        }

        /// <summary>
        /// 对 <see cref="IEffectProvider"/> 集合按输入/输出连接关系进行拓扑排序。
        /// </summary>
        public static List<IEffectProvider> SortEffectProviders(IReadOnlyDictionary<Guid, IEffectProvider> bundles)
        {
            var ordered = bundles.ToList();
            var adjacency = new Dictionary<Guid, List<Guid>>();
            var incoming = new Dictionary<Guid, int>();

            foreach (var kvp in ordered)
            {
                adjacency[kvp.Key] = new List<Guid>();
                incoming[kvp.Key] = 0;
            }

            foreach (var kvp in ordered)
            {
                var bundle = kvp.Value;
                var bundleId = kvp.Key;

                foreach (var inputId in GetInputDependencyIds(bundle))
                {
                    if (!bundles.ContainsKey(inputId) || inputId == bundleId) continue;
                    adjacency[inputId].Add(bundleId);
                    incoming[bundleId]++;
                }

                // Dynamic parameter bindings: the consumer depends on the value-provider bundle it
                // binds to, so the provider is built earlier and gets a lower Index in the render chain.
                foreach (var boundProviderId in GetBoundProviderDependencyIds(bundle))
                {
                    if (!bundles.ContainsKey(boundProviderId) || boundProviderId == bundleId) continue;
                    adjacency[boundProviderId].Add(bundleId);
                    incoming[bundleId]++;
                }

            }

            var queue = new Queue<Guid>(ordered.Where(kvp => incoming[kvp.Key] == 0).Select(kvp => kvp.Key));
            var result = new List<IEffectProvider>(ordered.Count);
            var visited = new HashSet<Guid>();

            while (queue.Count > 0)
            {
                var id = queue.Dequeue();
                if (!visited.Add(id)) continue;
                result.Add(bundles[id]);

                foreach (var next in adjacency[id])
                {
                    incoming[next]--;
                    if (incoming[next] == 0) queue.Enqueue(next);
                }
            }

            if (result.Count < ordered.Count)
            {
                var cycleIds = ordered.Where(kvp => !visited.Contains(kvp.Key)).Select(kvp => kvp.Key);
                throw new InvalidOperationException($"Effect bundle graph has a cycle. Unresolved ids: {string.Join(", ", cycleIds)}");
            }

            return result;
        }

        public sealed record BindingDiagnostic(Guid? ProviderId, string Code, string Message)
        {
            public string? FieldId { get; init; }
        }

        /// <summary>Returns provider dependencies declared by stored value-field bindings.</summary>
        public static IEnumerable<Guid> GetBoundProviderDependencyIds(IEffectProvider provider)
        {
            foreach (var binding in provider.EnumerateFieldBindings())
                if (EffectProviderOutputExtensions.TryParseOutputSourceId(binding.Value, out var id, out _)) yield return id;
        }

        public static IEnumerable<Guid> GetInputDependencyIds(IEffectProvider provider)
        {
            var source = provider.GetMainInputSource();
            if (EffectProviderOutputExtensions.TryParseOutputSourceId(source, out var id, out _) && IsProviderReference(id)) yield return id;
        }

        private static bool IsProviderReference(Guid id) =>
            id != IEffectProvider.NoConnectionGUID
            && id != IEffectProvider.InputAnchorGUID
            && id != IEffectProvider.OutputAnchorGUID;

        private static string CanonicalizeSourceIdentifier(string sourceId)
        {
            if (EffectProviderOutputExtensions.TryParseOutputSourceId(sourceId, out var guid, out var outputId))
                return outputId is null ? guid.ToString() : EffectProviderOutputExtensions.CreateOutputSourceId(guid, outputId);
            return sourceId switch
            {
                "__Builtin_frame" => ValueProviderFrameContext.BuiltInFrameProviderId,
                "__Builtin_progress" => ValueProviderFrameContext.BuiltInProgressProviderId,
                _ => sourceId,
            };
        }

        /// <summary>
        /// Normalizes legacy two-way picture bindings and legacy field bindings into each target
        /// provider's own AnchorsBindingState. Ambiguous graphs are preserved for validation.
        /// </summary>
        public static IReadOnlyList<BindingDiagnostic> NormalizeStoredBindings(IDictionary<Guid, IEffectProvider>? providers)
        {
            var diagnostics = new List<BindingDiagnostic>();
            if (providers is null) return diagnostics;
            if (DynamicEffectBindings.RequiresGraph(providers.ToDictionary())) return DynamicEffectBindings.Normalize(providers);
            var legacyOutputs = new List<(Guid Source, Guid Target)>();
            var legacyFieldSources = new Dictionary<(Guid ProviderId, string FieldId), string>();

            foreach (var provider in providers.Values)
            {
                var fields = provider.Fields ?? [];
                var state = new Dictionary<string, string>(provider.AnchorsBindingState ?? []);
                foreach (var key in state.Keys.ToList())
                    state[key] = CanonicalizeSourceIdentifier(state[key]);

                foreach (var (fieldId, field) in fields)
                {
                    var legacySource = field switch
                    {
                        DynamicEffectParamField dynamicField => dynamicField.BoundProviderId,
                        IValueProviderEffect valueEffect => valueEffect.BindedEffectProvidingSystemID,
                        _ => null,
                    };
                    if (!string.IsNullOrWhiteSpace(legacySource))
                        legacyFieldSources[(provider.Id, fieldId)] = CanonicalizeSourceIdentifier(legacySource);
                    if (!state.ContainsKey(fieldId) && !string.IsNullOrWhiteSpace(legacySource))
                        state[fieldId] = CanonicalizeSourceIdentifier(legacySource);
                }

                foreach (var key in state.Keys.ToList())
                {
                    if (key == EffectProviderAnchorExtensions.InputKey || key == EffectProviderAnchorExtensions.OutputKey || fields.ContainsKey(key))
                        continue;
                    state.Remove(key);
                    diagnostics.Add(new(provider.Id, "UnknownBindingKey", $"Removed unknown binding key '{key}' from provider {provider.Id}."));
                }

                var hasPictureInput = provider.HasMainPictureInput();
                if (!hasPictureInput)
                {
                    var declaredPictureInputs = provider.InFields
                        .Where(field => field.Value.FieldType.HasFlag(EffectArgumentFieldType.IPicture))
                        .Select(field => field.Key)
                        .ToList();
                    if (declaredPictureInputs.Count != 0)
                    {
                        diagnostics.Add(new(provider.Id, "UnsupportedPictureInputs",
                            $"Provider {provider.Id} declares unsupported picture inputs: {string.Join(", ", declaredPictureInputs)}."));
                    }
                    state[EffectProviderAnchorExtensions.InputKey] = IEffectProvider.NoConnectionGUID.ToString();
                    state[EffectProviderAnchorExtensions.OutputKey] = IEffectProvider.NoConnectionGUID.ToString();
                    provider.AnchorsBindingState = state;
                    continue;
                }

                if (!state.TryGetValue(EffectProviderAnchorExtensions.InputKey, out var input) || string.IsNullOrWhiteSpace(input))
                    state[EffectProviderAnchorExtensions.InputKey] = IEffectProvider.NoConnectionGUID.ToString();

                if (state.TryGetValue(EffectProviderAnchorExtensions.OutputKey, out var oldOutput)
                    && Guid.TryParse(oldOutput, out var oldOutputId)
                    && IsProviderReference(oldOutputId))
                {
                    legacyOutputs.Add((provider.Id, oldOutputId));
                    state[EffectProviderAnchorExtensions.OutputKey] = IEffectProvider.NoConnectionGUID.ToString();
                }
                else if (oldOutput != IEffectProvider.OutputAnchorGUID.ToString())
                {
                    state[EffectProviderAnchorExtensions.OutputKey] = IEffectProvider.NoConnectionGUID.ToString();
                }

                provider.AnchorsBindingState = state;
            }

            var duplicatedFieldBindings = providers.Values
                .Where(provider => provider is not ClipArgumentProvider)
                .SelectMany(provider => provider.EnumerateFieldBindings()
                    .Select(binding => (Provider: provider, binding.Key, binding.Value)))
                .GroupBy(item => (item.Key, item.Value))
                .Where(group => group.Count() > 1);
            foreach (var group in duplicatedFieldBindings)
            {
                var evidencedTargets = group
                    .Where(item => legacyFieldSources.TryGetValue((item.Provider.Id, item.Key), out var legacySource)
                        && legacySource == item.Value)
                    .Select(item => item.Provider.Id)
                    .Distinct()
                    .ToList();
                if (evidencedTargets.Count == 1)
                {
                    foreach (var item in group.Where(item => item.Provider.Id != evidencedTargets[0]))
                    {
                        item.Provider.ClearFieldBinding(item.Key);
                        diagnostics.Add(new(item.Provider.Id, "MisplacedDuplicatedBinding",
                            $"Removed duplicated binding for field '{item.Key}' from provider {item.Provider.Id}."));
                    }
                }
                else
                {
                    diagnostics.Add(new(null, "AmbiguousDuplicatedBinding",
                        $"Binding '{group.Key.Key}' -> '{group.Key.Value}' is duplicated across providers and has no unique legacy target."));
                }
            }

            foreach (var group in legacyOutputs.GroupBy(edge => edge.Target))
            {
                if (!providers.TryGetValue(group.Key, out var target))
                {
                    foreach (var edge in group)
                        diagnostics.Add(new(edge.Source, "DanglingLegacyOutput", $"Removed legacy output reference from {edge.Source} to missing provider {edge.Target}."));
                    continue;
                }
                if (target.GetMainInputSource() != IEffectProvider.NoConnectionGUID.ToString()) continue;
                var candidates = group.Select(edge => edge.Source).Distinct().ToList();
                if (candidates.Count == 1)
                    target.SetMainInputSource(candidates[0]);
                else
                    diagnostics.Add(new(group.Key, "AmbiguousLegacyInput", $"Provider {group.Key} has multiple legacy input candidates: {string.Join(", ", candidates)}."));
            }

            foreach (var provider in providers.Values)
            {
                var input = provider.GetMainInputSource();
                if (input != IEffectProvider.NoConnectionGUID.ToString()
                    && input != IEffectProvider.InputAnchorGUID.ToString()
                    && (!Guid.TryParse(input, out var inputId) || !providers.ContainsKey(inputId)))
                {
                    provider.DisconnectMainInput();
                    diagnostics.Add(new(provider.Id, "DanglingPictureInput", $"Disconnected missing picture source '{input}' from provider {provider.Id}."));
                }

                foreach (var binding in provider.EnumerateFieldBindings().ToList())
                {
                    if (binding.Value.StartsWith("builtin://", StringComparison.Ordinal)) continue;
                    if (Guid.TryParse(binding.Value, out var sourceId)
                        && providers.ContainsKey(sourceId))
                        continue;
                    provider.ClearFieldBinding(binding.Key);
                    diagnostics.Add(new(provider.Id, "DanglingFieldBinding", $"Removed missing source '{binding.Value}' from field '{binding.Key}' on provider {provider.Id}."));
                }
            }

            return diagnostics;
        }

        /// <summary>Validates stored bindings without mutating them.</summary>
        public static IReadOnlyList<BindingDiagnostic> ValidateBindings(IReadOnlyDictionary<Guid, IEffectProvider>? providers, EffectFieldTypeResolution? types = null, bool forward = false)
        {
            var diagnostics = new List<BindingDiagnostic>();
            if (providers is null) return diagnostics;
            if (forward || DynamicEffectBindings.RequiresGraph(providers)) return DynamicEffectBindings.Validate(providers, types, forward);

            if (providers.Values.OfType<ClipArgumentProvider>().Count() > 1)
                diagnostics.AddRange(providers.Values.OfType<ClipArgumentProvider>().Select(p => new BindingDiagnostic(p.Id, "MultipleClipArguments", "A clip can only have one argument provider.")));

            foreach (var provider in providers.Values)
            {
                try { EffectStages.Validate(provider); }
                catch (Exception ex) { diagnostics.Add(new(provider.Id, "UnsupportedStage", ex.Message)); }
                foreach (var binding in provider.EnumerateFieldBindings())
                    if (EffectProviderOutputExtensions.TryParseOutputSourceId(binding.Value, out var id, out _)
                        && providers.TryGetValue(id, out var source) && source.Stage != provider.Stage)
                        diagnostics.Add(new(provider.Id, "CrossStageBinding", $"Binding '{binding.Key}' must use a stage endpoint.") { FieldId = binding.Key });
            }

            var finalProviders = providers.Values.Where(p => p.IsFinalOutputSource()).ToList();
            foreach (var group in finalProviders.GroupBy(p => p.Stage).Where(g => g.Count() > 1))
                diagnostics.AddRange(group.Select(p => new BindingDiagnostic(p.Id, "MultipleFinalOutputs", $"Multiple providers are connected to {group.Key} output.")));

            foreach (var provider in providers.Values)
            {
                var pictureInputs = provider.InFields
                    .Where(field => field.Value.FieldType.HasFlag(EffectArgumentFieldType.IPicture))
                    .Select(field => field.Key)
                    .ToList();
                if (pictureInputs.Count != 0 && !provider.HasMainPictureInput())
                    diagnostics.Add(new(provider.Id, "UnsupportedPictureInputs", $"Provider {provider.Id} must use '__Input__' as its only picture input."));

                if (provider.TypeOfEffect == EffectType.Transform && (provider.IsFinalOutputSource() || pictureInputs.Count > 0))
                    diagnostics.Add(new(provider.Id, "TransformPictureBinding", $"Transform {provider.Id} cannot join the picture chain."));
                if (provider is ClipArgumentProvider && (provider.IsFinalOutputSource() || pictureInputs.Count > 0))
                    diagnostics.Add(new(provider.Id, "ClipArgumentPictureBinding", $"Clip argument provider {provider.Id} cannot join the picture chain."));
                if (provider is ClipArgumentProvider arguments)
                    foreach (var key in arguments.StaticValues.Keys.Except(arguments.Fields.Keys))
                        diagnostics.Add(new(provider.Id, "UnknownClipArgument", $"Clip argument '{key}' is unavailable on this clip.") { FieldId = key });

                var input = provider.GetMainInputSource();
                if (input == IEffectProvider.NoConnectionGUID.ToString() || input == IEffectProvider.InputAnchorGUID.ToString())
                    continue;
                if (!Guid.TryParse(input, out var sourceId) || !providers.TryGetValue(sourceId, out var source))
                {
                    diagnostics.Add(new(provider.Id, "DanglingPictureInput", $"Provider {provider.Id} references missing picture source '{input}'."));
                    continue;
                }
                if (!source.CanConnectContent(provider))
                    diagnostics.Add(new(provider.Id, "IncompatibleContentInput", $"Provider {sourceId} cannot feed the {provider.TypeOfEffect} input of {provider.Id}."));
                if (sourceId == provider.Id)
                    diagnostics.Add(new(provider.Id, "SelfPictureBinding", $"Provider {provider.Id} uses itself as picture input."));
                if (source.Target.HasFlag(EffectTarget.ValueProvider) || source.TypeOfEffect == EffectType.Transform)
                    diagnostics.Add(new(provider.Id, "InvalidPictureSource", $"Value provider {sourceId} cannot be used as a picture input."));
            }

            foreach (var provider in providers.Values)
            {
                var seen = new HashSet<Guid>();
                var current = provider;
                while (true)
                {
                    if (!seen.Add(current.Id))
                    {
                        diagnostics.Add(new(provider.Id, "PictureCycle", $"Picture binding cycle detected from provider {provider.Id}."));
                        break;
                    }
                    var source = current.GetMainInputSource();
                    if (!Guid.TryParse(source, out var sourceId) || !providers.TryGetValue(sourceId, out var next)) break;
                    current = next;
                }
            }

            foreach (var provider in providers.Values)
            {
                foreach (var binding in provider.EnumerateFieldBindings())
                {
                    if (!provider.Fields.ContainsKey(binding.Key))
                        diagnostics.Add(new(provider.Id, "UnknownFieldBinding", $"Provider {provider.Id} does not own field '{binding.Key}'.") { FieldId = binding.Key });
                    if (binding.Value.StartsWith("builtin://", StringComparison.Ordinal)) continue;
                    if (Guid.TryParse(binding.Value, out var sourceId))
                    {
                        if (providers.TryGetValue(sourceId, out var fieldSource))
                        {
                            if (!fieldSource.Target.HasFlag(EffectTarget.ValueProvider))
                                diagnostics.Add(new(provider.Id, "InvalidFieldSource", $"Field '{binding.Key}' references non-value provider {sourceId}.") { FieldId = binding.Key });
                            continue;
                        }
                    }
                    diagnostics.Add(new(provider.Id, "DanglingFieldBinding", $"Field '{binding.Key}' references missing source '{binding.Value}'.") { FieldId = binding.Key });
                }
            }

            foreach (var finalProvider in finalProviders)
            {
                var current = finalProvider;
                var seen = new HashSet<Guid>();
                while (seen.Add(current.Id))
                {
                    var source = current.GetMainInputSource();
                    if (source == IEffectProvider.InputAnchorGUID.ToString()) break;
                    if (!Guid.TryParse(source, out var sourceId) || !providers.TryGetValue(sourceId, out var next))
                    {
                        diagnostics.Add(new(finalProvider.Id, "BrokenActivePath", $"Final provider {finalProvider.Id} does not have a complete path to the source picture."));
                        break;
                    }
                    current = next;
                }
            }

            return diagnostics.Distinct().ToList();
        }

        public static HashSet<Guid> GetActivePictureProviderIds(IReadOnlyDictionary<Guid, IEffectProvider>? providers, EffectFieldTypeResolution? types = null)
        {
            if (providers is null || providers.Count == 0) return [];
            var errors = ValidateBindings(providers, types);
            if (errors.Count != 0)
                throw new InvalidOperationException("Invalid effect binding graph: " + string.Join(" ", errors.Select(e => e.Message)));

            if (DynamicEffectBindings.RequiresGraph(providers))
            {
                var active = new HashSet<Guid>();
                void Visit(Guid id)
                {
                    if (!providers.ContainsKey(id) || !active.Add(id)) return;
                    foreach (var source in GetInputDependencyIds(providers[id]).Concat(GetBoundProviderDependencyIds(providers[id]))) Visit(source);
                }
                foreach (var p in providers.Values.Where(p => p.IsFinalOutputSource()
                    || p is IClipValueEndpointProvider { IsExport: true, Enabled: true }
                        && p.GetMainInputSource() != IEffectProvider.NoConnectionGUID.ToString())) Visit(p.Id);
                return active;
            }

            var result = new HashSet<Guid>();
            foreach (var finalProvider in providers.Values.Where(p => p.IsFinalOutputSource()))
            {
                var current = finalProvider;
                while (result.Add(current.Id))
                {
                    var source = current.GetMainInputSource();
                    if (source == IEffectProvider.InputAnchorGUID.ToString()) break;
                    current = providers[Guid.Parse(source)];
                }
            }
            return result;
        }

        /// <summary>
        /// 将新添加的 EffectProvider 自动接入到输出链中：插在距离输出画面最近的同Target Provider 与输出画面之间。
        /// </summary>
        public static void AutoConnectProviderToOutput(
            IDictionary<Guid, IEffectProvider>? effectProviders,
            IEffectProvider newProvider,
            EffectTarget effectTarget)
            => AutoConnectProviderToOutput(effectProviders, newProvider, effectTarget, null);

        public static void AutoConnectProviderToOutput(
            IDictionary<Guid, IEffectProvider>? effectProviders,
            IEffectProvider newProvider,
            EffectTarget effectTarget,
            EffectFieldTypeResolution? types)
        {
            if (effectProviders is null) throw new ArgumentNullException(nameof(effectProviders));
            if (newProvider.Stage == EffectStage.Render && newProvider.TypeOfEffect is EffectType.AudioNormalEffect
                or EffectType.AudioContinuousEffect or EffectType.ClipPositionProvider or EffectType.ContinuousClipPositionProvider)
            {
                string field = newProvider.TypeOfEffect is EffectType.AudioNormalEffect or EffectType.AudioContinuousEffect
                    ? RenderOutputProvider.AudioKey : RenderOutputProvider.PositionKey;
                var contentType = field == RenderOutputProvider.AudioKey
                    ? EffectArgumentFieldType.AudioSample : EffectArgumentFieldType.SizeAndPosition;
                types ??= new EffectFieldTypeResolution(effectProviders.ToDictionary());
                var outputs = newProvider.GetOutputFields().Where(p =>
                    EffectFieldTypes.AreCompatible(types.GetOutputType(newProvider, p.Key), contentType)).ToArray();
                if (newProvider.InFields.ContainsKey(EffectProviderAnchorExtensions.InputKey)
                    && EffectFieldTypes.AreCompatible(contentType, types.GetInputType(newProvider, EffectProviderAnchorExtensions.InputKey))
                    && outputs.Length == 1)
                {
                    var output = RenderOutputProvider.Ensure(effectProviders);
                    newProvider.SetMainInputSource(output.AnchorsBindingState.GetValueOrDefault(field)
                        ?? (field == RenderOutputProvider.AudioKey ? ValueProviderFrameContext.ClipAudioProviderId : ValueProviderFrameContext.ClipPositionProviderId));
                    output.SetFieldBinding(field, newProvider.HasNamedOutputs()
                        ? EffectProviderOutputExtensions.CreateOutputSourceId(newProvider.Id, outputs[0].Key) : newProvider.Id.ToString());
                    return;
                }
            }
            if (newProvider.Stage == EffectStage.Composition && newProvider.IsRenderingAudioEffect())
            {
                types ??= new EffectFieldTypeResolution(effectProviders.ToDictionary());
                var outputs = newProvider.GetOutputFields().Where(p =>
                    EffectFieldTypes.AreCompatible(types.GetOutputType(newProvider, p.Key), EffectArgumentFieldType.AudioSample)).ToArray();
                if (newProvider.InFields.ContainsKey(EffectProviderAnchorExtensions.InputKey)
                    && EffectFieldTypes.AreCompatible(EffectArgumentFieldType.AudioSample, types.GetInputType(newProvider, EffectProviderAnchorExtensions.InputKey))
                    && outputs.Length == 1)
                {
                    var output = AudioOutputProvider.Ensure(effectProviders);
                    var source = output.AnchorsBindingState.GetValueOrDefault(AudioOutputProvider.AudioKey);
                    if (string.IsNullOrWhiteSpace(source) || source == IEffectProvider.NoConnectionGUID.ToString())
                        source = effectProviders.Values.LastOrDefault(p => p.TypeOfEffect == EffectType.AudioMixtureProvider)?.GetFinalOutputSourceId()
                            ?? IEffectProvider.NoConnectionGUID.ToString();
                    newProvider.SetMainInputSource(source);
                    output.SetFieldBinding(AudioOutputProvider.AudioKey, newProvider.HasNamedOutputs()
                        ? EffectProviderOutputExtensions.CreateOutputSourceId(newProvider.Id, outputs[0].Key) : newProvider.Id.ToString());
                    return;
                }
            }
            if (newProvider.TypeOfEffect == EffectType.MixtureProvider)
            {
                Compose.MixtureBindings.EnsureSources(effectProviders);
                var previous = effectProviders.Values.FirstOrDefault(p => p.Id != newProvider.Id && p.Stage == EffectStage.Composition && p.IsFinalOutputSource());
                newProvider.SetFieldBinding(MixtureProviderBase.UpperInputKey, previous?.GetFinalOutputSourceId()
                    ?? effectProviders.Values.OfType<Compose.MixtureSourceProvider>().First(p => !p.IsUnder).Id.ToString());
                newProvider.SetFieldBinding(MixtureProviderBase.LowerInputKey,
                    effectProviders.Values.OfType<Compose.MixtureSourceProvider>().First(p => p.IsUnder).Id.ToString());
                SetFinalOutput(effectProviders, newProvider.Id, EffectStage.Composition);
                return;
            }
            if (newProvider.TypeOfEffect == EffectType.AudioMixtureProvider)
            {
                Compose.AudioMixtureBindings.EnsureSources(effectProviders);
                var previousAudio = effectProviders.Values.FirstOrDefault(p => p.Id != newProvider.Id && p.Stage == EffectStage.Composition && p.TypeOfEffect == EffectType.AudioMixtureProvider);
                string upper = previousAudio is not null && previousAudio.TryGetFieldBinding(AudioMixtureProviderBase.UpperInputKey, out var previousUpper)
                    ? previousUpper : effectProviders.Values.OfType<Compose.AudioMixtureSourceProvider>().First(p => !p.IsUnder).Id.ToString();
                string lower = previousAudio is not null && previousAudio.TryGetFieldBinding(AudioMixtureProviderBase.LowerInputKey, out var previousLower)
                    ? previousLower : effectProviders.Values.OfType<Compose.AudioMixtureSourceProvider>().First(p => p.IsUnder).Id.ToString();
                if (previousAudio is not null) RemoveProvider(effectProviders, previousAudio.Id);
                newProvider.SetFieldBinding(AudioMixtureProviderBase.UpperInputKey, upper);
                newProvider.SetFieldBinding(AudioMixtureProviderBase.LowerInputKey, lower);
                AudioOutputProvider.Ensure(effectProviders).SetFieldBinding(AudioOutputProvider.AudioKey, newProvider.GetFinalOutputSourceId());
                return;
            }
            if (newProvider.Stage == EffectStage.SpeedVariance)
            {
                newProvider.DisconnectMainInput();
                if (newProvider.TypeOfEffect == EffectType.SpeedVarianceProvider
                    && !effectProviders.Values.Any(p => p.Id != newProvider.Id && p.Stage == EffectStage.SpeedVariance && p.IsFinalOutputSource()))
                    SetFinalOutput(effectProviders, newProvider.Id, EffectStage.SpeedVariance);
                return;
            }
            if (!newProvider.Target.HasFlag(EffectTarget.ValueProvider)
                && !(newProvider.Stage == EffectStage.Composition && newProvider.IsRenderingPictureEffect())
                && newProvider.Stage is not (EffectStage.Render or EffectStage.VectorContent or EffectStage.Text))
            {
                newProvider.DisconnectMainInput();
                newProvider.SetFinalOutputSource(false);
                return;
            }
            var stage = newProvider.Stage;
            var lastProvider = effectProviders.Values.FirstOrDefault(p => p.Id != newProvider.Id && p.IsFinalOutputSource()
                && p.Stage == stage);
            var proposedSource = lastProvider?.GetFinalOutputSourceId() ?? IEffectProvider.InputAnchorGUID.ToString();
            var all = effectProviders.ToDictionary();
            all[newProvider.Id] = newProvider;
            types ??= new EffectFieldTypeResolution(all, new Dictionary<Guid, IReadOnlyDictionary<string, string>>
            {
                [newProvider.Id] = new Dictionary<string, string>(newProvider.AnchorsBindingState) { [EffectProviderAnchorExtensions.InputKey] = proposedSource },
            });
            bool pictureInput = newProvider.InFields.ContainsKey(EffectProviderAnchorExtensions.InputKey)
                && EffectFieldTypes.AreCompatible(stage.GetContentType(), types.GetInputType(newProvider, EffectProviderAnchorExtensions.InputKey));
            if (!pictureInput || !newProvider.TryGetOutputField(null, out _)
                || !EffectFieldTypes.AreCompatible(types.GetOutputType(newProvider), stage.GetContentType()))
            {
                if (pictureInput)
                    newProvider.SetMainInputSource(effectProviders.Values.FirstOrDefault(p => p.Id != newProvider.Id
                        && p.IsFinalOutputSource() && p.CanConnectContent(newProvider, p.GetFinalOutputFieldId(), types))?.GetFinalOutputSourceId()
                        ?? IEffectProvider.InputAnchorGUID.ToString());
                else newProvider.DisconnectMainInput();
                newProvider.SetFinalOutputSource(false);
                return;
            }
            var lastSource = lastProvider?.GetFinalOutputSourceId();
            if (lastProvider is not null && !lastProvider.CanConnectContent(newProvider, lastProvider.GetFinalOutputFieldId(), types))
            {
                // Specialized native effects must precede the evaluated VectorPicture effects.
                var roots = effectProviders.Values.Where(p => p.Id != newProvider.Id
                    && p.Stage == stage
                    && p.GetMainInputSource() == IEffectProvider.InputAnchorGUID.ToString()).ToArray();
                if (roots.Length == 0 || roots.Any(root => !newProvider.CanConnectContent(root)))
                    throw new ArgumentException("Incompatible native content effect.");
                newProvider.SetMainInputSource(IEffectProvider.InputAnchorGUID);
                foreach (var root in roots) root.SetMainInputSource(newProvider.Id);
                newProvider.SetFinalOutputSource(false);
                return;
            }
            foreach (var provider in effectProviders.Values.Where(p => p.Stage == stage)) provider.SetFinalOutputSource(false);
            if (lastProvider != null)
            {
                newProvider.SetMainInputSource(lastSource!);
            }
            else
            {
                newProvider.SetMainInputSource(IEffectProvider.InputAnchorGUID);
            }
            newProvider.SetFinalOutputSource(true, null, types);
        }

        /// <summary>Inserts a picture provider immediately after the source picture, preserving every fan-out branch.</summary>
        public static void AutoConnectProviderToInput(
            IDictionary<Guid, IEffectProvider> effectProviders,
            IEffectProvider newProvider)
        {
            var stage = newProvider.Stage;
            var all = effectProviders.ToDictionary();
            all[newProvider.Id] = newProvider;
            var types = new EffectFieldTypeResolution(all, new Dictionary<Guid, IReadOnlyDictionary<string, string>>
            {
                [newProvider.Id] = new Dictionary<string, string>(newProvider.AnchorsBindingState)
                { [EffectProviderAnchorExtensions.InputKey] = IEffectProvider.InputAnchorGUID.ToString() },
            });
            if (!newProvider.InFields.ContainsKey(EffectProviderAnchorExtensions.InputKey)
                || !EffectFieldTypes.AreCompatible(stage.GetContentType(), types.GetInputType(newProvider, EffectProviderAnchorExtensions.InputKey))
                || !newProvider.TryGetOutputField(null, out _)
                || !EffectFieldTypes.AreCompatible(types.GetOutputType(newProvider), stage.GetContentType()))
                return;

            var roots = effectProviders.Values
                .Where(provider => provider.Id != newProvider.Id
                    && provider.Stage == newProvider.Stage
                    && provider.GetMainInputSource() == IEffectProvider.InputAnchorGUID.ToString())
                .ToList();
            var hasFinalOutput = effectProviders.Values
                .Any(provider => provider.Id != newProvider.Id && provider.Stage == newProvider.Stage && provider.IsFinalOutputSource());
            if (roots.Any(root => !newProvider.CanConnectContent(root, null, types))) throw new ArgumentException("Incompatible content effect.");
            newProvider.SetMainInputSource(IEffectProvider.InputAnchorGUID);
            newProvider.SetFinalOutputSource(!hasFinalOutput, null, types);
            foreach (var root in roots) root.SetMainInputSource(newProvider.Id);
        }

        /// <summary>
        /// 判断两个 EffectTarget 是否兼容（可连接）。
        /// </summary>
        public static bool AreTargetsCompatible(EffectTarget a, EffectTarget b)
        {
            var aBase = a & ~(EffectTarget.IsKeyFramed | EffectTarget.IsNotVisibleInEffectEditor | EffectTarget.IsNotVisibleInNewEffectSelector);
            var bBase = b & ~(EffectTarget.IsKeyFramed | EffectTarget.IsNotVisibleInEffectEditor | EffectTarget.IsNotVisibleInNewEffectSelector);
            if (aBase == EffectTarget.NotSpecified || bBase == EffectTarget.NotSpecified)
                return true;
            return (aBase & bBase) != 0;
        }

        /// <summary>Materializes runtime Fields exclusively from stored binding configuration.</summary>
        public static void MaterializeFields(IEnumerable<IEffectProvider> providers)
        {
            foreach (var provider in providers)
            {
                if (provider is ClipArgumentProvider clipArguments)
                {
                    clipArguments.ClearRuntimeFields();
                    continue;
                }
                var fields = provider.Fields ?? [];
                foreach (var input in provider.InFields.Where(p => p.Key != EffectProviderAnchorExtensions.InputKey))
                    if (!fields.ContainsKey(input.Key)) fields[input.Key] = input.Value;
                foreach (var fieldKey in fields.Keys.ToList())
                {
                    var field = fields[fieldKey];
                    object? fallback = field switch
                    {
                        StaticEffectArgumentField staticField => staticField.Value,
                        DynamicEffectParamField dynamicField => dynamicField.StaticFallbackValue,
                        _ => field.TypeContract is null ? field.DefaultValue : EffectFieldTypes.DefaultValue(field),
                    };

                    if (provider.TryGetFieldBinding(fieldKey, out var sourceId))
                        fields[fieldKey] = new DynamicEffectParamField
                        {
                            Id = fieldKey,
                            FieldType = field.FieldType,
                            TypeContract = field.TypeContract,
                            DataFormat = field.DataFormat,
                            BoundProviderId = sourceId,
                            StaticFallbackValue = fallback,
                            DefaultValue = field.DefaultValue,
                            MinValue = field.MinValue,
                            MaxValue = field.MaxValue,
                            PresetOptions = field.PresetOptions,
                            Remarks = field.Remarks,
                        };
                    else if (field is not StaticEffectArgumentField)
                        fields[fieldKey] = new StaticEffectArgumentField
                        {
                            Id = fieldKey,
                            FieldType = field.FieldType,
                            TypeContract = field.TypeContract,
                            DataFormat = field.DataFormat,
                            Value = (field.TypeContract is not null ? EffectFieldTypes.ConvertInput(field.FieldType, fallback)
                                : field.FieldType.HasFlag(EffectArgumentFieldType.Any) ? fallback : EffectParamConvert.Normalize(fallback))
                                ?? (field.TypeContract is null ? new object() : null!),
                            DefaultValue = field.DefaultValue,
                            MinValue = field.MinValue,
                            MaxValue = field.MaxValue,
                            PresetOptions = field.PresetOptions,
                            Remarks = field.Remarks,
                        };
                }
                provider.Fields = fields;
            }
        }

        public static void SetFinalOutput(IDictionary<Guid, IEffectProvider> providers, Guid? providerId,
            EffectStage stage = EffectStage.Render, string? outputId = null, EffectFieldTypeResolution? types = null)
        {
            if (providerId.HasValue) types ??= new EffectFieldTypeResolution(providers.ToDictionary());
            if (providerId.HasValue
                && (!providers.TryGetValue(providerId.Value, out var selected)
                    || !DynamicEffectBindings.CanBindOutput(selected)
                    || !selected.TryGetOutputField(outputId, out _)
                    || !(EffectFieldTypes.AreCompatible(types!.GetOutputType(selected, outputId), selected.Stage.GetContentType())
                        || selected.Stage == EffectStage.Composition && types.GetOutputType(selected, outputId).BaseType() == EffectArgumentFieldType.AudioSample)))
            {
                throw new ArgumentException($"Provider '{providerId}' cannot be used as the stage output.", nameof(providerId));
            }

            if (providerId.HasValue) stage = providers[providerId.Value].Stage;
            foreach (var provider in providers.Values.Where(p => p.Stage == stage))
                provider.SetFinalOutputSource(providerId.HasValue && provider.Id == providerId.Value,
                    providerId.HasValue && provider.Id == providerId.Value ? outputId : null, types);
        }

        public static void RemoveReferencesTo(IEnumerable<IEffectProvider> providers, string sourceId)
        {
            bool Matches(string source) => source == sourceId || Guid.TryParse(sourceId, out var id)
                && EffectProviderOutputExtensions.TryParseOutputSourceId(source, out var sourceProvider, out _) && sourceProvider == id;
            foreach (var provider in providers)
            {
                if (Matches(provider.GetMainInputSource())) provider.DisconnectMainInput();
                foreach (var binding in provider.EnumerateFieldBindings().Where(b => Matches(b.Value)).ToList())
                    provider.ClearFieldBinding(binding.Key);
            }
        }

        public static bool RemoveProvider(IDictionary<Guid, IEffectProvider> providers, Guid providerId)
        {
            if (!providers.ContainsKey(providerId)) return false;
            RemoveReferencesTo(providers.Values, providerId.ToString());
            return providers.Remove(providerId);
        }

        /// <summary>
        /// 生成一张描述该 Clip 的 EffectProvider 渲染绑定关系的 Mermaid 图。
        /// 反映 <see cref="IEffectProvider.Build()"/> 实际构建 effect 时使用的 <see cref="IEffectProvider.Fields"/>
        /// 绑定关系（动态字段绑定 / 内联值提供器），以及 <see cref="IEffectProvider.AnchorsBindingState"/>
        /// 中的输入/输出锚点连接。图中包含各阶段的输入和输出终端节点，
        /// 连接线上标注接收侧的锚点键 / 字段 Id。
        /// </summary>
        /// <remarks>
        /// 图以 <see cref="IEffectProvider.Build()"/> 的角度绘制，而非 <see cref="RebuildAllEffects"/> 的角度，
        /// 因此能反映内联后的真实绑定状态，但无法表达渲染后实际子效果条目的顺序。
        /// </remarks>
        public static string GenerateRenderTimeMermaidDiagram(IReadOnlyDictionary<Guid, IEffectProvider>? effectProviders)
            => GenerateRenderTimeMermaidDiagram(effectProviders, null);

        public static string GenerateRenderTimeMermaidDiagram(IReadOnlyDictionary<Guid, IEffectProvider>? effectProviders,
            IReadOnlyList<EffectGroup>? groups)
        {
            if (effectProviders is null || effectProviders.Count == 0)
                return "graph TD;\n    empty[\"无 EffectProvider 数据\"];";

            var sb = new StringBuilder();
            sb.AppendLine("graph TD;");

            var nodeByProvider = AssignNodes(sb, effectProviders.Values, p =>
            {
                var displayName = string.IsNullOrWhiteSpace(p.Name) ? p.TypeName : p.Name;
                var flags = p.Target.HasFlag(EffectTarget.ValueProvider) ? " (值提供器)" : "";
                if (!p.Enabled) flags += " (已禁用)";
                return $"{p.TypeName}: {displayName}{flags}";
            }, groups);
            AppendTerminalNodes(sb, effectProviders.Values);
            AppendAnchorEdges(sb, effectProviders, nodeByProvider);
            AppendFieldBindingEdges(sb, effectProviders, nodeByProvider, useRenderTimeFields: true);
            return sb.ToString();
        }

        /// <summary>
        /// 生成一张描述该 Clip 的 EffectProvider 存储绑定关系的 Mermaid 图。
        /// 直接反映规范化后的 <see cref="IEffectProvider.AnchorsBindingState"/>：
        /// 主图片输入、最终输出标记，以及以普通 field id 为 key 的值来源配置。
        /// 包含各阶段的输入和输出终端节点，连接线上标注锚点键 / 字段 Id。
        /// </summary>
        /// <remarks>
        /// 该图表示磁盘/保存模型，不反映渲染时内联后的字段绑定状态。
        /// </remarks>
        public static string GenerateStoredMermaidDiagram(IReadOnlyDictionary<Guid, IEffectProvider>? effectProviders)
            => GenerateStoredMermaidDiagram(effectProviders, null);

        public static string GenerateStoredMermaidDiagram(IReadOnlyDictionary<Guid, IEffectProvider>? effectProviders,
            IReadOnlyList<EffectGroup>? groups)
        {
            if (effectProviders is null || effectProviders.Count == 0)
                return "graph TD;\n    empty[\"无 EffectProvider 数据\"];";

            var sb = new StringBuilder();
            sb.AppendLine("graph TD;");

            var nodeByProvider = AssignNodes(sb, effectProviders.Values, p => p.TypeName, groups);
            AppendTerminalNodes(sb, effectProviders.Values);
            AppendAnchorEdges(sb, effectProviders, nodeByProvider);
            AppendFieldBindingEdges(sb, effectProviders, nodeByProvider, useRenderTimeFields: false);
            return sb.ToString();
        }

        /// <summary>
        /// 为每个 provider 生成节点定义，返回 <see cref="Guid"/> → Mermaid 节点 id 的映射。
        /// </summary>
        private static Dictionary<Guid, string> AssignNodes(StringBuilder sb, IEnumerable<IEffectProvider> providers,
            Func<IEffectProvider, string> labelBuilder, IReadOnlyList<EffectGroup>? groups)
        {
            var nodeByProvider = new Dictionary<Guid, string>();
            var labels = new Dictionary<Guid, string>();
            int counter = 0;
            foreach (var p in providers)
            {
                nodeByProvider[p.Id] = "P" + counter++;
                labels[p.Id] = labelBuilder(p);
            }
            AppendMermaidNodes(sb, nodeByProvider, labels, groups);
            return nodeByProvider;
        }

        /// <summary>按 Effect 组层级输出节点，未分组节点留在图的顶层。</summary>
        public static void AppendMermaidNodes(StringBuilder sb, IReadOnlyDictionary<Guid, string> nodeIds,
            IReadOnlyDictionary<Guid, string> labels, IReadOnlyList<EffectGroup>? groups = null)
        {
            var written = new HashSet<Guid>();
            void AppendNode(Guid id, string indent)
            {
                if (nodeIds.TryGetValue(id, out var nodeId) && written.Add(id))
                    sb.AppendLine($"{indent}{nodeId}[\"{EscapeMermaidText(labels[id])}\"];");
            }

            if (groups is { Count: > 0 })
            {
                var groupById = groups.Where(g => EffectGroupHelper.Members(g, groups).Any(nodeIds.ContainsKey))
                    .ToDictionary(g => g.Id);
                var childIds = groups.SelectMany(g => g.ChildGroupIds).ToHashSet();
                void AppendGroup(EffectGroup group, string indent)
                {
                    sb.AppendLine($"{indent}subgraph G{group.Id:N}[\"{EscapeMermaidText(string.IsNullOrWhiteSpace(group.Name) ? "Effect 组" : group.Name)}\"]");
                    foreach (var id in group.ProviderIds) AppendNode(id, indent + "    ");
                    foreach (var id in group.ChildGroupIds)
                        if (groupById.TryGetValue(id, out var child)) AppendGroup(child, indent + "    ");
                    sb.AppendLine($"{indent}end");
                }
                foreach (var group in groupById.Values.Where(g => !childIds.Contains(g.Id)))
                    AppendGroup(group, "    ");
            }

            foreach (var id in nodeIds.Keys) AppendNode(id, "    ");
        }

        /// <summary>
        /// 定义各阶段的输入和输出终端节点。
        /// </summary>
        private static void AppendTerminalNodes(StringBuilder sb, IEnumerable<IEffectProvider> providers)
        {
            foreach (var stage in providers.Select(p => p.Stage).Distinct())
            {
                sb.AppendLine($"    INPUT_{stage}[\"输入 ({stage})\"];");
                sb.AppendLine($"    OUTPUT_{stage}[\"输出 ({stage})\"];");
            }
        }

        /// <summary>
        /// 根据输入/输出锚点连接生成边：输入锚 → 本 Provider（标注接收锚点键），
        /// 本 Provider → 输出锚（标注输出键 <c>__Output__</c>），并连接到终端节点。
        /// 输出锚直接指向 <see cref="IEffectProvider.OutputAnchorGUID"/> 的节点连到"输出"。
        /// </summary>
        private static void AppendAnchorEdges(StringBuilder sb, IReadOnlyDictionary<Guid, IEffectProvider> effectProviders, Dictionary<Guid, string> nodeByProvider)
        {
            var anchorLines = new List<string>();
            foreach (var p in effectProviders.Values)
            {
                var input = p.GetMainInputSource();
                if (input == IEffectProvider.InputAnchorGUID.ToString())
                {
                    anchorLines.Add($"    INPUT_{p.Stage} -->|\"{EscapeMermaidText(EffectProviderAnchorExtensions.InputKey)}\"| {nodeByProvider[p.Id]};");
                }
                else if (EffectProviderOutputExtensions.TryParseOutputSourceId(input, out var sourceId, out var outputId) && effectProviders.ContainsKey(sourceId))
                {
                    anchorLines.Add($"    {nodeByProvider[sourceId]} -->|\"{EscapeMermaidText(outputId ?? EffectProviderAnchorExtensions.InputKey)}\"| {nodeByProvider[p.Id]};");
                }

                if (p.IsFinalOutputSource())
                {
                    anchorLines.Add($"    {nodeByProvider[p.Id]} -->|\"{EscapeMermaidText(p.GetFinalOutputFieldId() ?? EffectProviderAnchorExtensions.OutputKey)}\"| OUTPUT_{p.Stage};");
                }
            }

            foreach (var stage in effectProviders.Values.Select(p => p.Stage).Distinct())
            {
                if (!effectProviders.Values.Any(p => p.Stage == stage && p.IsFinalOutputSource()))
                    anchorLines.Add($"    INPUT_{stage} --> OUTPUT_{stage};");
            }

            foreach (var line in anchorLines.Distinct())
                sb.AppendLine(line);
        }

        /// <summary>
        /// 根据字段绑定生成边。渲染时使用 <see cref="IEffectProvider.Fields"/>（反映内联后的动态绑定），
        /// 存储时使用 <see cref="IEffectProvider.AnchorsBindingState"/> 中以普通字段 Id 为 key 的条目。
        /// 连接线上标注字段 Id，以及绑定模式（动态 / 内联）。
        /// </summary>
        private static void AppendFieldBindingEdges(StringBuilder sb, IReadOnlyDictionary<Guid, IEffectProvider> effectProviders, Dictionary<Guid, string> nodeByProvider, bool useRenderTimeFields)
        {
            var fieldEdges = new List<string>();
            foreach (var consumer in effectProviders.Values)
            {
                var sourceIdAndFieldId = new List<(Guid SourceId, string FieldId, string Mode)>();
                if (useRenderTimeFields)
                {
                    Dictionary<string, IEffectArgumentField>? fields;
                    try
                    {
                        fields = consumer.Fields;
                    }
                    catch
                    {
                        continue; // 字段物化失败：与 InlineValueProvidersIntoConsumers 保持一致。
                    }
                    if (fields is null) continue;

                    foreach (var field in fields.Values)
                    {
                        string? sourceIdString = field switch
                        {
                            DynamicEffectParamField df => df.BoundProviderId,
                            IValueProviderEffect vpe => vpe.BindedEffectProvidingSystemID,
                            _ => null,
                        };
                        if (sourceIdString is null) continue;
                        if (EffectProviderOutputExtensions.TryParseOutputSourceId(sourceIdString, out var sourceId, out var outputId)
                            && effectProviders.TryGetValue(sourceId, out var source)
                            && source is not ClipArgumentProvider)
                        {
                            sourceIdAndFieldId.Add((sourceId, outputId is null ? field.Id : $"{outputId} → {field.Id}", field is IValueProviderEffect ? "内联" : "动态"));
                        }
                    }
                }
                else
                {
                    if (consumer.AnchorsBindingState is null) continue;
                    foreach (var kvp in consumer.AnchorsBindingState)
                    {
                        if (kvp.Key == EffectProviderAnchorExtensions.InputKey
                            || EffectProviderAnchorExtensions.IsOutputBindingKey(kvp.Key))
                            continue;
                        if (EffectProviderOutputExtensions.TryParseOutputSourceId(kvp.Value, out var sourceId, out var outputId)
                            && effectProviders.TryGetValue(sourceId, out var source)
                            && source is not ClipArgumentProvider)
                        {
                            sourceIdAndFieldId.Add((sourceId, outputId is null ? kvp.Key : $"{outputId} → {kvp.Key}", "动态"));
                        }
                    }
                }

                foreach (var (sourceId, fieldId, mode) in sourceIdAndFieldId)
                {
                    fieldEdges.Add($"    {nodeByProvider[sourceId]} -->|\"{EscapeMermaidText(fieldId)} ({mode})\"| {nodeByProvider[consumer.Id]};");
                }
            }

            foreach (var line in fieldEdges.Distinct())
                sb.AppendLine(line);
        }

        /// <summary>
        /// 转义 Mermaid 节点、连线与分组标题。
        /// </summary>
        public static string EscapeMermaidText(string text)
        {
            if (text is null) return "";
            return text
                .Replace("#", "#35;")
                .Replace("&", "#38;")
                .Replace("\"", "#quot;")
                .Replace("<", "#60;")
                .Replace(">", "#62;")
                .Replace("|", "#124;")
                .Replace("\r\n", "<br/>")
                .Replace("\r", "<br/>")
                .Replace("\n", "<br/>");
        }
    }
}
