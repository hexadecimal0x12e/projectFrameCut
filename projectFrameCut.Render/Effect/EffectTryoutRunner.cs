using projectFrameCut.Drawing.Base;
using projectFrameCut.Drawing.Base.Picture;
using projectFrameCut.Drawing.Processing.Resizing;
using projectFrameCut.Drawing.Text.Entry;
using projectFrameCut.Drawing.Vector;
using projectFrameCut.Drawing.Vector.ImportExport;
using projectFrameCut.Render.ClipsAndTracks;
using projectFrameCut.Render.Compose;
using projectFrameCut.Render.Contracts;
using projectFrameCut.Render.Plugin;
using projectFrameCut.Render.RenderAPIBase.ClipAndTrack;
using projectFrameCut.Render.RenderAPIBase.Context;
using projectFrameCut.Render.RenderAPIBase.EffectAndMixture;
using projectFrameCut.Render.RenderAPIBase.Project;
using projectFrameCut.Render.Rendering;
using projectFrameCut.Shared;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using static projectFrameCut.Render.RenderAPIBase.EffectAndMixture.IFullDynamicValueProviderEffect;

namespace projectFrameCut.Render.Effect;

public sealed class EffectTryoutOptions
{
    public Func<string, string>? AssetPathResolver { get; init; }
    public Func<Guid, uint, int, int, IPicture>? ClipFrameResolver { get; init; }
    public int DefaultProjectWidth { get; init; }
    public int DefaultProjectHeight { get; init; }
    public uint DefaultTotalFrames { get; init; }
    public int FrameRate { get; init; } = 30;
}

/// <summary>
/// Executes a single <see cref="IEffectProvider"/> in isolation with controlled inputs
/// and captures every declared output (picture, vector, audio, speed map, position, color, scalar, custom, or inactive).
/// </summary>
public static class EffectTryoutRunner
{
    public const string TransformLeftInputKey = "__Left__";
    public const string TransformRightInputKey = "__Right__";
    public const string TransformSideInputKey = "__Side__";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
    };

    public static EffectTryoutResponse Run(EffectTryoutRequest request, EffectTryoutOptions? options = null, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        options ??= new EffectTryoutOptions();
        var stopwatch = Stopwatch.StartNew();
        var response = new EffectTryoutResponse();

        int width = request.Width > 0 ? request.Width : 512;
        int height = request.Height > 0 ? request.Height : 512;
        if (width is <= 0 or > 16384 || height is <= 0 or > 16384)
            throw new ArgumentException("Effect tryout width and height must be between 1 and 16384.");
        int projectWidth = request.ProjectWidth > 0 ? request.ProjectWidth : (options.DefaultProjectWidth > 0 ? options.DefaultProjectWidth : width);
        int projectHeight = request.ProjectHeight > 0 ? request.ProjectHeight : (options.DefaultProjectHeight > 0 ? options.DefaultProjectHeight : height);
        int maxPreview = request.MaxPreviewDimension < 0 ? 0 : request.MaxPreviewDimension;
        uint clipDuration = Math.Max(1u, request.ClipDuration);
        uint totalFrames = request.TotalProjectFrames > 0 ? request.TotalProjectFrames : Math.Max(clipDuration, options.DefaultTotalFrames);
        int sampleRate = request.AudioSampleRate >= 8000 ? request.AudioSampleRate : 48000;
        int audioChannels = Math.Clamp(request.AudioChannels > 0 ? request.AudioChannels : 2, 1, 8);
        int frameRate = Math.Max(1, options.FrameRate);

        var ownedPictures = new HashSet<IPicture>(ReferenceEqualityComparer.Instance);
        var ownedDisposables = new List<IDisposable>();

        IPicture TrackPicture(IPicture picture)
        {
            ownedPictures.Add(picture);
            return picture;
        }

        try
        {
            using var effects = new EffectRuntimeContext();
            using var effectScope = effects.Enter();
            using var gpu = new HwAccelPictureSession();
            using var gpuScope = new HwAccelPictureScope(gpu);
            using var gpuEntry = gpuScope.Enter();

            var provider = ResolveProvider(request, response);
            if (provider is IDisposable disposableProvider) ownedDisposables.Add(disposableProvider);

            response.TypeName = provider.TypeName;
            response.ProviderName = provider.Name;
            response.Stage = provider.Stage.ToString();
            response.SupportedImplementTypes = provider.SupportsImplementTypes.Select(t => t.ToString()).ToList();

            var initialPosition = ParseClipPosition(request.PositionJson, width, height);
            var syntheticClip = new SolidColorClip
            {
                Id = Guid.NewGuid(),
                Name = $"EffectTryout:{provider.TypeName}",
                StartFrame = 0,
                Duration = clipDuration,
                FrameTime = 1f / frameRate,
                TargetWidth = initialPosition.TargetWidth > 0 ? initialPosition.TargetWidth : width,
                TargetHeight = initialPosition.TargetHeight > 0 ? initialPosition.TargetHeight : height,
                TargetX = initialPosition.TargetX,
                TargetY = initialPosition.TargetY,
                Rotation = initialPosition.Rotation,
                Opacity = initialPosition.Opacity,
                OutputWidth = width,
                OutputHeight = height,
                UseFixedOutputSize = true,
                ExtraData = new Dictionary<string, object>(),
            };

            // Collect input descriptors (including synthetic inputs for Transforms and TextEffects).
            var inputDescriptors = CollectInputDescriptors(provider);
            var resolvedInputs = new Dictionary<string, object?>(StringComparer.Ordinal);
            var resolvedInputTypes = new Dictionary<string, EffectArgumentFieldType>(StringComparer.Ordinal);
            var resolvedContracts = new Dictionary<string, EffectPortTypeContract?>(StringComparer.Ordinal);
            var inactiveInputs = new HashSet<string>(StringComparer.Ordinal);

            // Clear any pre-existing graph bindings on the tryout provider copy so it runs standalone.
            var cleanAnchors = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [EffectProviderAnchorExtensions.InputKey] = IEffectProvider.NoConnectionGUID.ToString(),
                [EffectProviderAnchorExtensions.OutputKey] = IEffectProvider.NoConnectionGUID.ToString(),
            };
            provider.AnchorsBindingState = cleanAnchors;

            var stubProviders = new Dictionary<Guid, IEffectProvider> { [provider.Id] = provider };

            foreach (var (key, descriptor) in inputDescriptors)
            {
                token.ThrowIfCancellationRequested();
                bool hasExplicit = request.Inputs.TryGetValue(key, out var explicitInput) && explicitInput is not null;

                object? value;
                EffectArgumentFieldType concreteType;
                EffectPortTypeContract? contract = descriptor.TypeContract;

                if (hasExplicit)
                {
                    if (explicitInput!.Kind == EffectTryoutInputKind.Inactive)
                    {
                        inactiveInputs.Add(key);
                        value = EffectBranchState.Inactive;
                        concreteType = ResolveHintedType(explicitInput, descriptor.FieldType);
                    }
                    else
                    {
                        (value, concreteType, contract) = MaterializeExplicitInput(
                            key, explicitInput, descriptor, width, height, sampleRate, audioChannels, frameRate,
                            request.FrameIndex, options, TrackPicture, token);
                    }
                }
                else
                {
                    (value, concreteType) = MaterializeDefaultInput(
                        provider, key, descriptor, width, height, sampleRate, audioChannels, frameRate, TrackPicture);
                }

                resolvedInputs[key] = value;
                resolvedInputTypes[key] = concreteType;
                resolvedContracts[key] = contract;

                // Attach a virtual stub upstream provider for any non-empty input type so EffectFieldTypeResolution
                // resolves Any/CustomType/PictureDataFormat ports faithfully.
                if (descriptor.Id == key && provider.InFields.ContainsKey(key) || provider.Fields.ContainsKey(key))
                {
                    var bindingType = concreteType.BaseType() == EffectArgumentFieldType.Unknown
                        ? descriptor.FieldType
                        : concreteType;
                    bool shouldBindStub = !descriptor.FieldType.HasFlag(EffectArgumentFieldType.CannotBeDynamic)
                        && (descriptor.FieldType.HasFlag(EffectArgumentFieldType.Any)
                            || descriptor.FieldType.IsContent()
                            || descriptor.FieldType.BaseType() is EffectArgumentFieldType.AudioSample or EffectArgumentFieldType.SpeedVariance or EffectArgumentFieldType.CustomType
                            || key == EffectProviderAnchorExtensions.InputKey
                            || key is MixtureProviderBase.UpperInputKey or MixtureProviderBase.LowerInputKey);

                    if (shouldBindStub && !bindingType.HasFlag(EffectArgumentFieldType.Any) && bindingType.BaseType() != EffectArgumentFieldType.Unknown)
                    {
                        object? dataFormat = value is IPicture picVal ? PictureDataFormats.FromPicture(picVal) : null;
                        var stub = new TryoutStubInputProvider(provider.Stage, bindingType, contract, dataFormat);
                        stubProviders[stub.Id] = stub;
                        cleanAnchors[key] = stub.Id.ToString();
                    }
                }

                // Also mirror concrete scalar values onto provider.Fields so ResolveFieldType / Build see updated static fields.
                if (!inactiveInputs.Contains(key) && provider.Fields.ContainsKey(key)
                    && !descriptor.FieldType.IsContent()
                    && descriptor.FieldType.BaseType() is not (EffectArgumentFieldType.AudioSample or EffectArgumentFieldType.SpeedVariance)
                    && value is not IPicture and not VectorPicture and not IAudioSamples and not ISpeedVarianceProvider and not null)
                {
                    var updated = new Dictionary<string, IEffectArgumentField>(provider.Fields)
                    {
                        [key] = new StaticEffectArgumentField
                        {
                            Id = key,
                            FieldType = descriptor.FieldType,
                            TypeContract = contract,
                            DataFormat = descriptor.DataFormat,
                            Value = value,
                            DefaultValue = descriptor.DefaultValue,
                            MinValue = descriptor.MinValue,
                            MaxValue = descriptor.MaxValue,
                            PresetOptions = descriptor.PresetOptions,
                            Remarks = descriptor.Remarks,
                        },
                    };
                    provider.Fields = updated;
                }
            }

            provider.AnchorsBindingState = cleanAnchors;

            var typeResolution = new EffectFieldTypeResolution(stubProviders, inputDataFormat: PictureDataFormat.CpuFP16);

            // Populate port descriptors and echoed input snapshots.
            foreach (var (key, descriptor) in inputDescriptors)
            {
                var resolvedType = provider.InFields.ContainsKey(key) || provider.Fields.ContainsKey(key)
                    ? typeResolution.GetInputType(provider, key)
                    : resolvedInputTypes.GetValueOrDefault(key, descriptor.FieldType);
                if (resolvedType.BaseType() == EffectArgumentFieldType.Unknown) resolvedType = resolvedInputTypes.GetValueOrDefault(key, descriptor.FieldType);

                response.InputPorts.Add(new EffectTryoutPortDescriptor
                {
                    FieldId = key,
                    DisplayName = descriptor.DisplayName ?? key,
                    FieldType = FormatFieldType(resolvedType),
                    DefaultValue = descriptor.DefaultValue ?? "",
                    IsInput = true,
                    IsRequired = descriptor.FieldType.HasFlag(EffectArgumentFieldType.Mandatory),
                    TypeContractId = (resolvedContracts.GetValueOrDefault(key) ?? descriptor.TypeContract)?.Id,
                });

                bool isInactive = inactiveInputs.Contains(key);
                var rawVal = isInactive ? null : resolvedInputs.GetValueOrDefault(key);
                response.Inputs[key] = SnapshotValue(key, descriptor.DisplayName ?? key, resolvedType, rawVal, isInactive,
                    width, height, Math.Min(256, maxPreview > 0 ? maxPreview : 256), clipDuration, request.FrameIndex, token);
            }

            var outputFields = CollectOutputDescriptors(provider);
            foreach (var (outKey, outDesc) in outputFields)
            {
                var resolvedType = provider.TryGetOutputField(outKey, out _)
                    ? typeResolution.GetOutputType(provider, outKey)
                    : outDesc.FieldType;
                response.OutputPorts.Add(new EffectTryoutPortDescriptor
                {
                    FieldId = outKey,
                    DisplayName = outDesc.DisplayName ?? outKey,
                    FieldType = FormatFieldType(resolvedType),
                    DefaultValue = outDesc.DefaultValue ?? "",
                    IsInput = false,
                    IsRequired = false,
                    TypeContractId = (provider.TryGetOutputField(outKey, out _) ? typeResolution.GetOutputContract(provider, outKey) : outDesc.TypeContract)?.Id,
                });
            }

            // Build effect stack.
            var implementation = ResolveImplementation(provider, request.ImplementType);
            response.ImplementType = implementation.ToString();

            var buildParameters = new Dictionary<string, object>(StringComparer.Ordinal);
            foreach (var (key, val) in resolvedInputs)
            {
                if (inactiveInputs.Contains(key) || val is null) continue;
                if (ReferenceEquals(val, EffectBranchState.Inactive)) continue;
                if (key == EffectProviderAnchorExtensions.InputKey) continue;
                if (val is IPicture or VectorPicture or IAudioSamples or ISpeedVarianceProvider) continue;
                buildParameters[key] = val;
            }
            if (provider.MetaData.TryGetValue(IEffectProvider.IsContinuousEffectParameterKey, out var continuousFlag) && continuousFlag is not null)
                buildParameters[IEffectProvider.IsContinuousEffectParameterKey] = continuousFlag;

            IEffect[] builtEffects = BuildProviderEffects(provider, implementation, buildParameters, typeResolution);
            foreach (var built in builtEffects)
            {
                if (built is IDisposable d) ownedDisposables.Add(d);
                built.Enabled = true;
                built.BindedEffectProvidingSystemID = provider.Id.ToString();
                if (built.RelativeWidth <= 0) built.RelativeWidth = projectWidth;
                if (built.RelativeHeight <= 0) built.RelativeHeight = projectHeight;
                if (built is ISourceReplacementEffect srcReplace) srcReplace.ProjectFrameRate = frameRate;
                built.Initialize();
            }

            // Prepare runtime context scopes.
            var contextValues = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (var (key, val) in resolvedInputs)
            {
                if (inactiveInputs.Contains(key)) continue;
                contextValues[$"tryout://{provider.Id}/{key}"] = val;
                if (cleanAnchors.TryGetValue(key, out var bindingId) && bindingId != IEffectProvider.NoConnectionGUID.ToString())
                    contextValues[bindingId] = val;
            }

            using var projectScope = ValueProviderFrameContext.PushProject(totalFrames);
            using var clipScope = ValueProviderFrameContext.PushClip(syntheticClip);
            using var frameScope = ValueProviderFrameContext.PushFrame(request.FrameIndex, request.Progress, reuseComputed: false, token);
            using var valueScope = ValueProviderFrameContext.PushValues(contextValues);
            using var speedScope = provider.Stage == EffectStage.SpeedVariance
                ? ValueProviderFrameContext.PushSpeedFrame(request.FrameIndex, clipDuration, clipDuration, token)
                : null;

            var executionContext = new EffectExecutionContext
            {
                Input = inactiveInputs.Contains(EffectProviderAnchorExtensions.InputKey) ? null : resolvedInputs.GetValueOrDefault(EffectProviderAnchorExtensions.InputKey),
                Parameters = resolvedInputs.Where(p => !inactiveInputs.Contains(p.Key)).ToDictionary(p => p.Key, p => p.Value),
                InputTypes = inputDescriptors.Keys.ToDictionary(k => k, k => provider.InFields.ContainsKey(k) || provider.Fields.ContainsKey(k)
                    ? typeResolution.GetInputType(provider, k) : resolvedInputTypes.GetValueOrDefault(k)),
                Clip = syntheticClip,
                FrameIndex = request.FrameIndex,
                AudioSampleIndex = (int)Math.Max(0, Math.Round((double)request.FrameIndex * sampleRate / frameRate)),
                Progress = request.Progress,
                ClipProgress = request.Progress,
                TargetWidth = width,
                TargetHeight = height,
                RelativeWidth = projectWidth,
                RelativeHeight = projectHeight,
                CancellationToken = token,
            };

            // Execute and collect ALL outputs.
            var rawOutputs = ExecuteProvider(provider, builtEffects, outputFields, resolvedInputs, inactiveInputs,
                typeResolution, executionContext, initialPosition, width, height, clipDuration, contextValues, TrackPicture, token);

            foreach (var (outKey, outDesc) in outputFields)
            {
                var resolvedType = provider.TryGetOutputField(outKey, out _)
                    ? typeResolution.GetOutputType(provider, outKey)
                    : outDesc.FieldType;
                if (!rawOutputs.TryGetValue(outKey, out var outcome))
                {
                    response.Outputs[outKey] = new EffectTryoutOutputValue
                    {
                        FieldId = outKey,
                        DisplayName = outDesc.DisplayName ?? outKey,
                        FieldType = FormatFieldType(resolvedType),
                        ValueKind = "Inactive",
                        Text = "Inactive",
                        Inactive = true,
                    };
                    continue;
                }

                if (outcome.Error is not null)
                {
                    response.Outputs[outKey] = new EffectTryoutOutputValue
                    {
                        FieldId = outKey,
                        DisplayName = outDesc.DisplayName ?? outKey,
                        FieldType = FormatFieldType(resolvedType),
                        ValueKind = "Error",
                        Text = outcome.Error,
                        Error = outcome.Error,
                    };
                    response.Diagnostics.Add(new EffectBindingPreviewDiagnostic
                    {
                        ProviderId = provider.Id,
                        FieldId = outKey,
                        Message = outcome.Error,
                    });
                    response.Error ??= outcome.Error;
                    continue;
                }

                bool isInactive = outcome.Inactive || ReferenceEquals(outcome.Value, EffectBranchState.Inactive);
                var val = isInactive ? null : outcome.Value;
                if (val is IPicture pic) TrackPicture(pic);
                response.Outputs[outKey] = SnapshotValue(outKey, outDesc.DisplayName ?? outKey, resolvedType, val, isInactive,
                    width, height, maxPreview, clipDuration, request.FrameIndex, token);
            }

            response.Success = string.IsNullOrWhiteSpace(response.Error);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            var origin = EffectProviderFailure.Read(ex);
            var message = EffectProviderFailure.Describe(ex);
            response.Success = false;
            response.Error = message;
            response.Diagnostics.Add(new EffectBindingPreviewDiagnostic
            {
                ProviderId = origin.ProviderId ?? Guid.Empty,
                FieldId = origin.FieldId,
                Message = message,
            });
            Logger.Log(ex, $"Effect tryout failed for '{request.TypeName}'", typeof(EffectTryoutRunner));
        }
        finally
        {
            foreach (var pic in ownedPictures)
            {
                try { pic.Dispose(); } catch { }
            }
            foreach (var obj in ownedDisposables.Distinct(ReferenceEqualityComparer.Instance))
            {
                if (obj is IDisposable disposable)
                    try { disposable.Dispose(); } catch { }
            }
            stopwatch.Stop();
            response.ElapsedMilliseconds = stopwatch.Elapsed.TotalMilliseconds;
        }

        return response;
    }

    private sealed record OutputOutcome(object? Value, bool Inactive = false, string? Error = null);

    private static IEffectProvider ResolveProvider(EffectTryoutRequest request, EffectTryoutResponse response)
    {
        IEffectProvider provider;
        if (!string.IsNullOrWhiteSpace(request.ProviderJson))
        {
            var dto = JsonSerializer.Deserialize<EffectProviderJSONStructure>(request.ProviderJson, JsonOptions)
                ?? throw new ArgumentException("ProviderJson is invalid.");
            if (dto.Stage is null)
            {
                var factories = EffectHelper.EffectsProviderEnum;
                if (factories.TryGetValue(dto.TypeName, out var factory))
                {
                    var sample = factory();
                    try { dto.Stage = sample.SupportedStages.FirstOrDefault(EffectStage.Render); }
                    finally { (sample as IDisposable)?.Dispose(); }
                }
                else dto.Stage = EffectStage.Render;
            }
            var restored = EffectBindingHelper.MigrateToEffectProviders([dto], null, out var diagnostics, normalizeBindings: false);
            foreach (var diag in diagnostics)
                response.Diagnostics.Add(new EffectBindingPreviewDiagnostic
                {
                    ProviderId = diag.ProviderId ?? Guid.Empty,
                    FieldId = diag.FieldId,
                    Message = diag.Message,
                });
            provider = restored.Values.FirstOrDefault()
                ?? throw new ArgumentException(diagnostics.FirstOrDefault()?.Message ?? $"Could not restore effect provider '{dto.TypeName}'.");
        }
        else if (!string.IsNullOrWhiteSpace(request.TypeName))
        {
            var factories = EffectHelper.EffectsProviderEnum;
            if (!factories.TryGetValue(request.TypeName, out var factory)
                && (request.TypeName != "OverlayBlend" || !factories.TryGetValue("BlendModeMixture", out factory)))
                throw new ArgumentException($"Effect provider type '{request.TypeName}' was not found.");
            provider = factory();
            provider.Id = Guid.NewGuid();
        }
        else
        {
            throw new ArgumentException("Either TypeName or ProviderJson must be specified.");
        }

        if (request.Stage is { } stageInt)
        {
            var stage = (EffectStage)stageInt;
            if (!provider.SupportsStage(stage))
                throw new ArgumentException($"Effect provider '{provider.TypeName}' does not support stage '{stage}'.");
            provider.Stage = stage;
        }

        if (request.ImplementType is { } implInt)
        {
            provider.MetaData ??= new Dictionary<string, object>();
            provider.MetaData[EffectProviderBase.ImplementTypeParameterKey] = (EffectImplementType)implInt;
        }

        provider.Enabled = true;
        return provider;
    }

    private static Dictionary<string, EffectArgumentFieldDescriptor> CollectInputDescriptors(IEffectProvider provider)
    {
        var result = new Dictionary<string, EffectArgumentFieldDescriptor>(StringComparer.Ordinal);
        foreach (var (key, field) in DynamicEffectBindings.InputFields(provider))
        {
            result[key] = field is EffectArgumentFieldDescriptor desc ? desc with { Id = key } : new EffectArgumentFieldDescriptor
            {
                Id = key,
                DisplayName = key,
                TypeName = field.TypeName,
                FromPlugin = field.FromPlugin,
                IsDynamic = field.IsDynamic,
                FieldType = field.FieldType,
                TypeContract = field.TypeContract,
                DataFormat = field.DataFormat,
                DefaultValue = field.DefaultValue,
                MinValue = field.MinValue,
                MaxValue = field.MaxValue,
                PresetOptions = field.PresetOptions,
                Remarks = field.Remarks,
            };
        }

        if (provider.TypeOfEffect == EffectType.Transform)
        {
            result.TryAdd(TransformLeftInputKey, new EffectArgumentFieldDescriptor
            {
                Id = TransformLeftInputKey,
                DisplayName = "Left Picture",
                FieldType = EffectArgumentFieldType.IPicture | EffectArgumentFieldType.Mandatory,
            });
            result.TryAdd(TransformRightInputKey, new EffectArgumentFieldDescriptor
            {
                Id = TransformRightInputKey,
                DisplayName = "Right Picture",
                FieldType = EffectArgumentFieldType.IPicture,
            });
            result.TryAdd(TransformSideInputKey, new EffectArgumentFieldDescriptor
            {
                Id = TransformSideInputKey,
                DisplayName = "Side",
                FieldType = EffectArgumentFieldType.String,
                DefaultValue = nameof(TransformSide.Left),
                PresetOptions = [nameof(TransformSide.Left), nameof(TransformSide.Right)],
            });
        }
        else if (provider.TypeOfEffect is EffectType.TextEffect or EffectType.ContinuousTextEffect
            && !result.ContainsKey(EffectProviderAnchorExtensions.InputKey))
        {
            result[EffectProviderAnchorExtensions.InputKey] = new EffectArgumentFieldDescriptor
            {
                Id = EffectProviderAnchorExtensions.InputKey,
                DisplayName = "Text Input",
                FieldType = EffectArgumentFieldType.String,
                DefaultValue = "Sample Text",
            };
        }

        return result;
    }

    private static Dictionary<string, EffectArgumentFieldDescriptor> CollectOutputDescriptors(IEffectProvider provider)
    {
        if (provider.TypeOfEffect == EffectType.Transform)
        {
            return new Dictionary<string, EffectArgumentFieldDescriptor>(StringComparer.Ordinal)
            {
                [EffectProviderAnchorExtensions.OutputKey] = new EffectArgumentFieldDescriptor
                {
                    Id = EffectProviderAnchorExtensions.OutputKey,
                    DisplayName = "Output",
                    FieldType = EffectArgumentFieldType.IPicture,
                },
            };
        }
        if (provider.TypeOfEffect is EffectType.TextEffect or EffectType.ContinuousTextEffect)
        {
            return new Dictionary<string, EffectArgumentFieldDescriptor>(StringComparer.Ordinal)
            {
                [EffectProviderAnchorExtensions.OutputKey] = new EffectArgumentFieldDescriptor
                {
                    Id = EffectProviderAnchorExtensions.OutputKey,
                    DisplayName = "Text Entries",
                    FieldType = EffectArgumentFieldType.String,
                },
            };
        }
        var outputs = provider.GetOutputFields();
        return outputs.ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal);
    }

    private static EffectImplementType ResolveImplementation(IEffectProvider provider, int? requestedImpl)
    {
        if (requestedImpl is { } raw && Enum.IsDefined((EffectImplementType)raw) && (EffectImplementType)raw != EffectImplementType.NotSpecified)
            return (EffectImplementType)raw;
        var supported = provider.SupportsImplementTypes ?? [];
        if (provider.MetaData.TryGetValue(EffectProviderBase.ImplementTypeParameterKey, out var meta)
            && Enum.TryParse<EffectImplementType>(meta?.ToString(), out var parsed)
            && parsed != EffectImplementType.NotSpecified
            && (supported.Length == 0 || supported.Contains(parsed)))
            return parsed;
        if (supported.Contains(EffectImplementType.FullDynamicValueProvider))
            return EffectImplementType.FullDynamicValueProvider;
        if (EffectHelper.GetPicturePreference(provider.TypeName) is { } pref
            && (supported.Length == 0 || supported.Contains(pref)))
            return pref;
        var def = provider.DefaultImplementType;
        if (supported.Length > 0 && !supported.Contains(def))
            return supported[0];
        return def;
    }

    private static IEffect[] BuildProviderEffects(IEffectProvider provider, EffectImplementType implementation,
        Dictionary<string, object> parameters, EffectFieldTypeResolution typeResolution)
    {
        try
        {
            var dataFormat = typeResolution.GetBuildDataFormat(provider);
            return provider.Build(implementation, parameters, dataFormat);
        }
        catch (NotSupportedException)
        {
            return provider.Build();
        }
    }

    private static Dictionary<string, OutputOutcome> ExecuteProvider(
        IEffectProvider provider,
        IEffect[] effects,
        Dictionary<string, EffectArgumentFieldDescriptor> outputFields,
        Dictionary<string, object?> resolvedInputs,
        HashSet<string> inactiveInputs,
        EffectFieldTypeResolution types,
        EffectExecutionContext context,
        ClipPositionTuple initialPosition,
        int width,
        int height,
        uint clipDuration,
        Dictionary<string, object?> contextValues,
        Func<IPicture, IPicture> trackPicture,
        CancellationToken token)
    {
        var results = new Dictionary<string, OutputOutcome>(StringComparer.Ordinal);
        if (effects.Length == 0)
        {
            var pass = inactiveInputs.Contains(EffectProviderAnchorExtensions.InputKey)
                ? new OutputOutcome(null, Inactive: true)
                : new OutputOutcome(resolvedInputs.GetValueOrDefault(EffectProviderAnchorExtensions.InputKey));
            foreach (var key in outputFields.Keys) results[key] = pass;
            return results;
        }

        // FullDynamic execution path: supports lazy/branching evaluation and multi-port state reporting.
        if (effects.Length == 1 && effects[0] is IFullDynamicValueProviderEffect fullDynamic)
        {
            return ExecuteFullDynamic(provider, fullDynamic, outputFields, resolvedInputs, inactiveInputs,
                types, context, initialPosition, width, height, trackPicture, token);
        }

        // Special single-node control-flow semantics when not using FullDynamic.
        if (provider is IsUpstreamAvailableOrDefaultEffectProvider)
        {
            bool primaryUnavailable = inactiveInputs.Contains(EffectProviderAnchorExtensions.InputKey)
                || resolvedInputs.GetValueOrDefault(EffectProviderAnchorExtensions.InputKey) is null;
            if (primaryUnavailable)
            {
                bool fallbackInactive = inactiveInputs.Contains("DefaultValue");
                var fallbackVal = fallbackInactive ? null : resolvedInputs.GetValueOrDefault("DefaultValue");
                foreach (var key in outputFields.Keys)
                    results[key] = new OutputOutcome(fallbackVal, Inactive: fallbackInactive);
                return results;
            }
        }
        if (provider is IfConditionNodeEffectProvider)
        {
            bool cond = resolvedInputs.GetValueOrDefault(IfConditionNodeEffectProvider.ConditionKey) is true;
            string branchKey = cond ? "TrueValue" : "FalseValue";
            bool branchInactive = inactiveInputs.Contains(branchKey) || resolvedInputs.GetValueOrDefault(branchKey) is null;
            var branchVal = branchInactive ? null : resolvedInputs.GetValueOrDefault(branchKey);
            foreach (var key in outputFields.Keys)
                results[key] = new OutputOutcome(branchVal, Inactive: branchInactive);
            return results;
        }
        if (provider is ConditionalLoopNodeEffectProvider)
        {
            bool cond = resolvedInputs.GetValueOrDefault(ConditionalLoopNodeEffectProvider.ConditionKey) is true;
            bool startInactive = inactiveInputs.Contains(ConditionalLoopNodeEffectProvider.StartValueKey);
            var startVal = startInactive ? null : resolvedInputs.GetValueOrDefault(ConditionalLoopNodeEffectProvider.StartValueKey);
            results[ConditionalLoopNodeEffectProvider.LoopOutputKey] = cond && !startInactive
                ? new OutputOutcome(startVal) : new OutputOutcome(null, Inactive: true);
            results[ConditionalLoopNodeEffectProvider.ExitOutputKey] = !cond && !startInactive
                ? new OutputOutcome(startVal) : new OutputOutcome(null, Inactive: true);
            return results;
        }

        // If the primary input is explicitly Inactive on a regular node, propagate Inactive.
        if (inactiveInputs.Contains(EffectProviderAnchorExtensions.InputKey))
        {
            foreach (var key in outputFields.Keys) results[key] = new OutputOutcome(null, Inactive: true);
            return results;
        }

        object? current = resolvedInputs.GetValueOrDefault(EffectProviderAnchorExtensions.InputKey);
        IReadOnlyDictionary<string, object?>? multiOutputs = null;
        var position = initialPosition;

        foreach (var effect in effects)
        {
            token.ThrowIfCancellationRequested();
            multiOutputs = null;

            if (effect is ITransform transform)
            {
                var left = resolvedInputs.GetValueOrDefault(TransformLeftInputKey) as IPicture
                    ?? throw new InvalidOperationException("Transform tryout requires a left picture input (__Left__).");
                var right = resolvedInputs.GetValueOrDefault(TransformRightInputKey) as IPicture;
                var sideStr = resolvedInputs.GetValueOrDefault(TransformSideInputKey)?.ToString();
                var side = Enum.TryParse<TransformSide>(sideStr, ignoreCase: true, out var parsedSide)
                    ? parsedSide : TransformSide.Left;
                current = EffectPictureProcessing.Transform(transform, left, right, context.Progress, side, width, height);
            }
            else if (effect is ITextEffect textEffect)
            {
                var entries = ParseTextEntries(current);
                current = textEffect.Process(entries);
            }
            else if (effect is IContinuousTextEffect continuousText)
            {
                var entries = ParseTextEntries(current);
                current = continuousText.Process(entries, context.Progress);
            }
            else if (effect is ISourceReplacementEffect sourceReplacement)
            {
                var sourcePic = current as IPicture ?? trackPicture(SynthesizePatternPicture("checkerboard", width, height));
                current = sourceReplacement.Compute(context.Clip!, sourcePic, width, height, context.FrameIndex, IPicture.PicturePixelMode.Float16Picture);
            }
            else if (effect is ISpeedVarianceProvider speed)
            {
                var upstream = resolvedInputs.GetValueOrDefault(EffectProviderAnchorExtensions.InputKey) as ISpeedVarianceProvider;
                current = upstream is not null and not SpeedVarianceStage.InputProvider
                    ? SpeedVarianceComposition.Compose(speed, upstream) : speed;
            }
            else if (effect is IMixture mixture)
            {
                var upper = resolvedInputs.GetValueOrDefault(MixtureProviderBase.UpperInputKey) as IPicture
                    ?? throw new InvalidOperationException("Mixture requires an upper picture (__Upper__).");
                var lower = resolvedInputs.GetValueOrDefault(MixtureProviderBase.LowerInputKey) as IPicture
                    ?? throw new InvalidOperationException("Mixture requires a lower picture (__Lower__).");
                var upperPos = resolvedInputs.GetValueOrDefault(MixtureProviderBase.ContentPositionKey) is ClipPositionTuple cp
                    ? cp : new ClipPositionTuple(0, 0, upper.Width, upper.Height, false);
                var lowerPos = new ClipPositionTuple(0, 0, lower.Width, lower.Height, false);
                var pixelMode = IPicture.PicturePixelMode.Float16Picture;
                if (mixture is ClassicOverlayMixture)
                {
                    current = EffectPictureProcessing.Mix(mixture, null,
                        [new MixtureLayer(lower, lowerPos), new MixtureLayer(upper, upperPos)],
                        pixelMode, width, height);
                }
                else
                {
                    var basePic = lower;
                    if (lower.Width != width || lower.Height != height)
                    {
                        basePic = trackPicture(EffectPictureProcessing.Mix(ClassicOverlayMixture.Default, null,
                            [new MixtureLayer(lower, lowerPos)], pixelMode, width, height));
                    }
                    current = EffectPictureProcessing.Mix(mixture, basePic, [new MixtureLayer(upper, upperPos)],
                        pixelMode, width, height);
                }
            }
            else if (effect is IAudioMixture audioMixer)
            {
                var upper = resolvedInputs.GetValueOrDefault(AudioMixtureProviderBase.UpperInputKey) as IAudioSamples<float>
                    ?? throw new InvalidOperationException("Audio mixture requires upper audio (__Upper__).");
                var lower = resolvedInputs.GetValueOrDefault(AudioMixtureProviderBase.LowerInputKey) as IAudioSamples<float>
                    ?? throw new InvalidOperationException("Audio mixture requires lower audio (__Lower__).");
                current = audioMixer.Mix(upper, lower);
            }
            else
            {
                var stepContext = new EffectExecutionContext
                {
                    Input = current,
                    Parameters = context.Parameters,
                    InputTypes = context.InputTypes,
                    Clip = context.Clip,
                    FrameIndex = context.FrameIndex,
                    AudioSampleIndex = context.AudioSampleIndex,
                    Progress = context.Progress,
                    ClipProgress = context.ClipProgress,
                    TargetWidth = width,
                    TargetHeight = height,
                    RelativeWidth = context.RelativeWidth,
                    RelativeHeight = context.RelativeHeight,
                    CancellationToken = token,
                };
                var computed = EffectPictureProcessing.Compute(effect, stepContext, contextValues);
                if (effect is IMultipleOutputEffect)
                {
                    multiOutputs = computed as IReadOnlyDictionary<string, object?>
                        ?? throw new InvalidOperationException($"Provider '{provider.TypeName}' returned no output dictionary.");
                    foreach (var p in multiOutputs.Values.OfType<IPicture>()) trackPicture(p);
                }
                else if (effect is IClipPositionProvider or IContinuousClipPositionProvider)
                {
                    if (computed is ClipPositionTuple pos)
                    {
                        position = position.Apply(pos);
                        current = position;
                    }
                    else current = computed;
                }
                else
                {
                    current = computed;
                }
            }

            if (current is IPicture producedPic) trackPicture(producedPic);
        }

        if (multiOutputs is not null)
        {
            foreach (var (k, v) in multiOutputs)
                results[k] = ReferenceEquals(v, EffectBranchState.Inactive)
                    ? new OutputOutcome(null, Inactive: true) : new OutputOutcome(v);
        }
        else
        {
            var firstOut = outputFields.Keys.FirstOrDefault() ?? EffectProviderAnchorExtensions.OutputKey;
            results[firstOut] = ReferenceEquals(current, EffectBranchState.Inactive)
                ? new OutputOutcome(null, Inactive: true) : new OutputOutcome(current);
        }

        return results;
    }

    private static Dictionary<string, OutputOutcome> ExecuteFullDynamic(
        IEffectProvider provider,
        IFullDynamicValueProviderEffect effect,
        Dictionary<string, EffectArgumentFieldDescriptor> outputFields,
        Dictionary<string, object?> resolvedInputs,
        HashSet<string> inactiveInputs,
        EffectFieldTypeResolution types,
        EffectExecutionContext frameContext,
        ClipPositionTuple initialPosition,
        int width,
        int height,
        Func<IPicture, IPicture> trackPicture,
        CancellationToken token)
    {
        var results = new Dictionary<string, OutputOutcome>(StringComparer.Ordinal);
        var inputTypes = new Dictionary<string, EffectArgumentFieldType>(StringComparer.Ordinal);
        foreach (var key in resolvedInputs.Keys)
            inputTypes[key] = provider.InFields.ContainsKey(key) || provider.Fields.ContainsKey(key)
                ? types.GetInputType(provider, key) : EffectFieldTypes.InferValueType(resolvedInputs[key]);

        var outputTypes = new Dictionary<string, EffectArgumentFieldType>(StringComparer.Ordinal);
        var outputContracts = new Dictionary<string, EffectPortTypeContract?>(StringComparer.Ordinal);
        foreach (var (key, desc) in outputFields)
        {
            outputTypes[key] = provider.TryGetOutputField(key, out _) ? types.GetOutputType(provider, key) : desc.FieldType;
            outputContracts[key] = provider.TryGetOutputField(key, out _) ? types.GetOutputContract(provider, key) : desc.TypeContract;
        }

        var services = new TryoutFullDynamicServices(provider, resolvedInputs, inactiveInputs, initialPosition, width, height, trackPicture);
        var invocationId = Guid.NewGuid();
        try
        {
            var fdContext = new FullDynamicEffectContext
            {
                InvocationId = invocationId,
                Frame = frameContext,
                Services = services,
                Metadata = provider.MetaData ?? new Dictionary<string, object>(),
                InputTypes = inputTypes,
                OutputTypes = outputTypes,
                OutputContracts = outputContracts,
            };

            IReadOnlyDictionary<string, FullDynamicValueProviderEffectOutputResult> states;
            try
            {
                states = effect.EvaluateState(fdContext);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                var err = EffectProviderFailure.Describe(ex);
                foreach (var port in outputFields.Keys) results[port] = new OutputOutcome(null, Error: err);
                return results;
            }

            foreach (var port in outputFields.Keys)
            {
                token.ThrowIfCancellationRequested();
                if (!states.TryGetValue(port, out var state))
                {
                    results[port] = new OutputOutcome(null, Error: $"Effect did not report state for output port '{port}'.");
                    continue;
                }
                if (state.State == FullDynamicValueProviderEffectOutputAnchorState.Inactive)
                {
                    results[port] = new OutputOutcome(null, Inactive: true);
                    continue;
                }
                if (state.State is FullDynamicValueProviderEffectOutputAnchorState.CannotToCompute or FullDynamicValueProviderEffectOutputAnchorState.NotComputed)
                {
                    results[port] = new OutputOutcome(null, Error: string.IsNullOrWhiteSpace(state.Message) ? state.State.ToString() : state.Message);
                    continue;
                }
                try
                {
                    var val = effect.ComputeValue(fdContext, port);
                    if (val is IPicture p) trackPicture(p);
                    results[port] = ReferenceEquals(val, EffectBranchState.Inactive)
                        ? new OutputOutcome(null, Inactive: true) : new OutputOutcome(val);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    results[port] = new OutputOutcome(null, Error: EffectProviderFailure.Describe(ex));
                }
            }
        }
        finally
        {
            services.Dispose();
        }
        return results;
    }

    private sealed class TryoutFullDynamicServices(
        IEffectProvider provider,
        Dictionary<string, object?> inputs,
        HashSet<string> inactiveInputs,
        ClipPositionTuple initialPosition,
        int width,
        int height,
        Func<IPicture, IPicture> trackPicture) : IFullDynamicExecutionServices, IDisposable
    {
        private readonly Dictionary<Guid, object?> variables = [];
        private readonly Dictionary<object, object?> computed = [];
        private readonly List<Action> releases = [];

        public IReadOnlyDictionary<Guid, object?> Variables => variables;
        public void OnCompleted(Action release) => releases.Add(release);

        public FullDynamicInput InspectInput(string port, bool request = true)
        {
            if (inactiveInputs.Contains(port))
                return new FullDynamicInput(FullDynamicInputState.Inactive);
            return new FullDynamicInput(FullDynamicInputState.Available, inputs.GetValueOrDefault(port));
        }

        public object? ReadInput(string port)
        {
            if (inactiveInputs.Contains(port)) return null;
            return inputs.GetValueOrDefault(port);
        }

        public object? GetOrCompute(object key, Func<object?> compute)
        {
            if (!computed.TryGetValue(key, out var val)) computed[key] = val = compute();
            return val;
        }

        public object? ReadVariable(Guid id, Func<object?> initialValue)
        {
            if (!variables.TryGetValue(id, out var val)) variables[id] = val = initialValue();
            return val;
        }

        public void WriteVariable(Guid id, object? value) => variables[id] = value;

        public object? ComputeEffect(IEffect effect, EffectExecutionContext context)
        {
            var parameters = context.Parameters.ToDictionary(p => p.Key, p => p.Value is IPicture pic ? trackPicture(EffectPictureProcessing.Copy(pic)) : p.Value);
            object? input = parameters.GetValueOrDefault(EffectProviderAnchorExtensions.InputKey);
            var values = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (var p in parameters) values[$"full://{provider.Id}/{p.Key}"] = p.Value;
            using var valueScope = ValueProviderFrameContext.PushValues(values);
            IRenderContext.CurrentFrameBuffer = input as IPicture;
            object? result;
            if (effect is IAudioMixture audioMixer)
            {
                var upper = parameters.GetValueOrDefault(AudioMixtureProviderBase.UpperInputKey) as IAudioSamples<float>
                    ?? throw new InvalidOperationException("Upper audio unavailable.");
                var lower = parameters.GetValueOrDefault(AudioMixtureProviderBase.LowerInputKey) as IAudioSamples<float>
                    ?? throw new InvalidOperationException("Lower audio unavailable.");
                result = audioMixer.Mix(upper, lower);
            }
            else if (effect is IMixture mixture)
            {
                var upper = parameters.GetValueOrDefault(MixtureProviderBase.UpperInputKey) as IPicture
                    ?? throw new InvalidOperationException("Upper picture unavailable.");
                var lower = parameters.GetValueOrDefault(MixtureProviderBase.LowerInputKey) as IPicture
                    ?? throw new InvalidOperationException("Lower picture unavailable.");
                var up = parameters.GetValueOrDefault(MixtureProviderBase.ContentPositionKey) is ClipPositionTuple cp
                    ? cp : new ClipPositionTuple(0, 0, upper.Width, upper.Height, false);
                var lo = new ClipPositionTuple(0, 0, lower.Width, lower.Height, false);
                var pixelMode = IPicture.PicturePixelMode.Float16Picture;
                if (mixture is ClassicOverlayMixture)
                    result = EffectPictureProcessing.Mix(mixture, null, [new MixtureLayer(lower, lo), new MixtureLayer(upper, up)], pixelMode, width, height);
                else
                {
                    if (lower.Width != width || lower.Height != height)
                        lower = trackPicture(EffectPictureProcessing.Mix(ClassicOverlayMixture.Default, null, [new MixtureLayer(lower, lo)], pixelMode, width, height));
                    result = EffectPictureProcessing.Mix(mixture, lower, [new MixtureLayer(upper, up)], pixelMode, width, height);
                }
            }
            else
            {
                result = EffectPictureProcessing.Compute(effect, new EffectExecutionContext
                {
                    Input = input,
                    Parameters = parameters,
                    InputTypes = context.InputTypes,
                    Clip = context.Clip,
                    FrameIndex = context.FrameIndex,
                    AudioSampleIndex = context.AudioSampleIndex,
                    Progress = context.Progress,
                    ClipProgress = context.ClipProgress,
                    TargetWidth = width,
                    TargetHeight = height,
                    RelativeWidth = context.RelativeWidth,
                    RelativeHeight = context.RelativeHeight,
                    CancellationToken = context.CancellationToken,
                }, values);
            }
            if (result is IPicture picOut) trackPicture(picOut);
            if (result is IReadOnlyDictionary<string, object?> dict)
                foreach (var p in dict.Values.OfType<IPicture>()) trackPicture(p);
            if (result is ClipPositionTuple pos && effect is IClipPositionProvider or IContinuousClipPositionProvider)
                result = initialPosition.Apply(pos);
            return result;
        }

        public void Dispose()
        {
            foreach (var r in releases)
                try { r(); } catch { }
            releases.Clear();
        }
    }

    // ── Input Materialization ────────────────────────────────────────────

    private static EffectArgumentFieldType ResolveHintedType(EffectTryoutInput input, EffectArgumentFieldType declared)
    {
        if (input.FieldTypeHint != 0) return (EffectArgumentFieldType)input.FieldTypeHint;
        return declared;
    }

    private static (object? Value, EffectArgumentFieldType ConcreteType, EffectPortTypeContract? Contract) MaterializeExplicitInput(
        string key,
        EffectTryoutInput input,
        EffectArgumentFieldDescriptor descriptor,
        int defaultWidth,
        int defaultHeight,
        int sampleRate,
        int audioChannels,
        int frameRate,
        uint defaultFrameIndex,
        EffectTryoutOptions options,
        Func<IPicture, IPicture> trackPicture,
        CancellationToken token)
    {
        int w = input.Width > 0 ? input.Width : defaultWidth;
        int h = input.Height > 0 ? input.Height : defaultHeight;
        var targetType = ResolveHintedType(input, descriptor.FieldType);
        var contract = descriptor.TypeContract;
        if (contract is null && !string.IsNullOrWhiteSpace(input.CustomContractId))
            contract = new EffectPortTypeContract(input.CustomContractId, input.CustomContractId);

        switch (input.Kind)
        {
            case EffectTryoutInputKind.PictureFile:
            {
                if (string.IsNullOrWhiteSpace(input.TextValue))
                    throw new ArgumentException($"Input '{key}' requires a file path or asset reference.");
                var resolved = options.AssetPathResolver?.Invoke(input.TextValue) ?? input.TextValue;
                var loaded = LoadPictureFromPath(resolved, input.Width > 0 ? w : 0, input.Height > 0 ? h : 0);
                trackPicture(loaded);
                return (loaded, EffectArgumentFieldType.IPicture, null);
            }
            case EffectTryoutInputKind.PicturePng:
            {
                if (input.BinaryData is not { Length: > 0 })
                    throw new ArgumentException($"Input '{key}' requires non-empty image bytes.");
                var loaded = LoadPictureFromBytes(input.BinaryData, input.Width > 0 ? w : 0, input.Height > 0 ? h : 0);
                trackPicture(loaded);
                return (loaded, EffectArgumentFieldType.IPicture, null);
            }
            case EffectTryoutInputKind.PictureSolidColor:
            {
                var pic = SynthesizeSolidPicture(string.IsNullOrWhiteSpace(input.TextValue) ? "#FF4080FF" : input.TextValue, w, h);
                trackPicture(pic);
                return (pic, EffectArgumentFieldType.IPicture, null);
            }
            case EffectTryoutInputKind.PicturePattern:
            {
                var pic = SynthesizePatternPicture(string.IsNullOrWhiteSpace(input.TextValue) ? "checkerboard" : input.TextValue, w, h);
                trackPicture(pic);
                return (pic, EffectArgumentFieldType.IPicture, null);
            }
            case EffectTryoutInputKind.ClipFrame:
            {
                if (options.ClipFrameResolver is null)
                    throw new InvalidOperationException($"Input '{key}' requested ClipFrame, which requires an active SessionId.");
                if (input.ClipId == Guid.Empty)
                    throw new ArgumentException($"Input '{key}' requires a valid ClipId.");
                uint frame = input.FrameIndex > 0 ? input.FrameIndex : defaultFrameIndex;
                var pic = options.ClipFrameResolver(input.ClipId, frame, w, h);
                trackPicture(pic);
                return (pic, EffectArgumentFieldType.IPicture, null);
            }
            case EffectTryoutInputKind.VectorSvg:
            {
                var vec = LoadVectorPicture(input.TextValue, w, h, options);
                return (vec, EffectArgumentFieldType.VectorPicture, null);
            }
            case EffectTryoutInputKind.AudioTone:
            {
                var audio = SynthesizeAudioTone(input.JsonValue, sampleRate, audioChannels, frameRate);
                return (audio, EffectArgumentFieldType.AudioSample, null);
            }
            case EffectTryoutInputKind.AudioSilence:
            {
                var audio = SynthesizeAudioSilence(input.JsonValue, sampleRate, audioChannels, frameRate);
                return (audio, EffectArgumentFieldType.AudioSample, null);
            }
            case EffectTryoutInputKind.AudioWav:
            {
                if (input.BinaryData is not { Length: > 44 })
                    throw new ArgumentException($"Input '{key}' requires valid PCM16 WAV bytes.");
                var audio = DecodeAudioWavPcm16(input.BinaryData);
                return (audio, EffectArgumentFieldType.AudioSample, null);
            }
            case EffectTryoutInputKind.SpeedLinear:
            {
                var speed = SynthesizeSpeedVariance(string.IsNullOrWhiteSpace(input.JsonValue) ? input.TextValue : input.JsonValue);
                return (speed, EffectArgumentFieldType.SpeedVariance, null);
            }
            default:
            {
                return ParseScalarOrStructuredValue(input, targetType, contract, w, h, trackPicture);
            }
        }
    }

    private static (object? Value, EffectArgumentFieldType ConcreteType) MaterializeDefaultInput(
        IEffectProvider provider,
        string key,
        EffectArgumentFieldDescriptor descriptor,
        int width,
        int height,
        int sampleRate,
        int audioChannels,
        int frameRate,
        Func<IPicture, IPicture> trackPicture)
    {
        var baseType = descriptor.FieldType.BaseType();
        if (descriptor.FieldType.IsVector())
            return (LoadVectorPicture(null, width, height, null), EffectArgumentFieldType.VectorPicture);
        if (descriptor.FieldType.IsPicture())
        {
            string pattern = key is MixtureProviderBase.UpperInputKey or TransformRightInputKey ? "gradient" : "checkerboard";
            var pic = SynthesizePatternPicture(pattern, width, height);
            trackPicture(pic);
            return (pic, EffectArgumentFieldType.IPicture);
        }
        if (baseType == EffectArgumentFieldType.AudioSample)
            return (SynthesizeAudioTone(null, sampleRate, audioChannels, frameRate), EffectArgumentFieldType.AudioSample);
        if (baseType == EffectArgumentFieldType.SpeedVariance)
            return (new SpeedVarianceStage.InputProvider(), EffectArgumentFieldType.SpeedVariance);
        if (baseType is EffectArgumentFieldType.Size or EffectArgumentFieldType.Position or EffectArgumentFieldType.SizeAndPosition)
        {
            if (provider.TypeOfEffect == EffectType.MixtureProvider && key == MixtureProviderBase.ContentPositionKey)
                return (null, descriptor.FieldType);
            return (new ClipPositionTuple(0, 0, width, height, false), EffectArgumentFieldType.SizeAndPosition);
        }

        object? raw = null;
        if (provider.Fields.TryGetValue(key, out var field))
        {
            raw = field switch
            {
                StaticEffectArgumentField s => s.Value,
                DynamicEffectParamField d => d.StaticFallbackValue,
                _ => EffectFieldTypes.DefaultValue(field),
            };
        }
        raw ??= EffectFieldTypes.DefaultValue(descriptor);
        if (raw is string { Length: 0 } && descriptor.FieldType.HasFlag(EffectArgumentFieldType.Any)) raw = null;

        var concrete = descriptor.FieldType.HasFlag(EffectArgumentFieldType.Any)
            ? EffectFieldTypes.InferValueType(raw)
            : descriptor.FieldType;
        if (raw is not null && !concrete.HasFlag(EffectArgumentFieldType.Any))
        {
            try { raw = EffectFieldTypes.ConvertInput(concrete, raw, convertPictures: false); }
            catch { }
        }
        return (raw, concrete);
    }

    private static (object? Value, EffectArgumentFieldType ConcreteType, EffectPortTypeContract? Contract) ParseScalarOrStructuredValue(
        EffectTryoutInput input,
        EffectArgumentFieldType targetType,
        EffectPortTypeContract? contract,
        int width,
        int height,
        Func<IPicture, IPicture> trackPicture)
    {
        bool hasJson = !string.IsNullOrWhiteSpace(input.JsonValue);
        string rawText = hasJson ? input.JsonValue : input.TextValue;
        var baseType = targetType.BaseType();

        // Allow passing color/pattern shorthand if target is picture.
        if (targetType.IsPicture())
        {
            if (rawText.StartsWith('#'))
                return (trackPicture(SynthesizeSolidPicture(rawText, width, height)), EffectArgumentFieldType.IPicture, null);
            return (trackPicture(SynthesizePatternPicture(string.IsNullOrWhiteSpace(rawText) ? "checkerboard" : rawText, width, height)),
                EffectArgumentFieldType.IPicture, null);
        }
        if (targetType.IsVector())
            return (LoadVectorPicture(rawText, width, height, null), EffectArgumentFieldType.VectorPicture, null);
        if (baseType == EffectArgumentFieldType.Size || baseType == EffectArgumentFieldType.Position || baseType == EffectArgumentFieldType.SizeAndPosition)
        {
            var pos = ParseClipPosition(rawText, width, height);
            return (pos, EffectArgumentFieldType.SizeAndPosition, null);
        }
        if (baseType == EffectArgumentFieldType.Color)
        {
            var pixel = ParseColorPixel(rawText);
            return (pixel, EffectArgumentFieldType.Color, null);
        }
        if (baseType == EffectArgumentFieldType.CustomType || contract is not null)
        {
            if (string.IsNullOrWhiteSpace(rawText)) return (null, EffectArgumentFieldType.CustomType, contract);
            using var doc = JsonDocument.Parse(rawText);
            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty(nameof(CustomEffectPortValue.ContractId), out var cid)
                && doc.RootElement.TryGetProperty(nameof(CustomEffectPortValue.Data), out var data))
            {
                var id = cid.GetString() ?? contract?.Id ?? throw new ArgumentException("Custom port value is missing ContractId.");
                var effectiveContract = contract ?? new EffectPortTypeContract(id, id);
                return (new CustomEffectPortValue(id, data.Clone()), EffectArgumentFieldType.CustomType, effectiveContract);
            }
            if (contract is null) throw new ArgumentException("Custom port input requires a ContractId.");
            return (new CustomEffectPortValue(contract.Id, doc.RootElement.Clone()), EffectArgumentFieldType.CustomType, contract);
        }

        // For Any-typed fields, infer the concrete CLR type from JSON (or plain text).
        if (targetType.HasFlag(EffectArgumentFieldType.Any) || baseType == EffectArgumentFieldType.Unknown)
        {
            if (string.IsNullOrWhiteSpace(rawText)) return (null, EffectArgumentFieldType.Any, null);
            if (hasJson)
            {
                using var doc = JsonDocument.Parse(rawText);
                object? inferred = doc.RootElement.ValueKind switch
                {
                    JsonValueKind.Null => null,
                    JsonValueKind.True => true,
                    JsonValueKind.False => false,
                    JsonValueKind.Number when doc.RootElement.TryGetInt32(out var i) => i,
                    JsonValueKind.Number when doc.RootElement.TryGetInt64(out var l) => l,
                    JsonValueKind.Number => (float)doc.RootElement.GetDouble(),
                    JsonValueKind.String => doc.RootElement.GetString(),
                    JsonValueKind.Object when doc.RootElement.TryGetProperty(nameof(CustomEffectPortValue.ContractId), out var cid)
                        && doc.RootElement.TryGetProperty(nameof(CustomEffectPortValue.Data), out var data) =>
                        new CustomEffectPortValue(cid.GetString()!, data.Clone()),
                    _ => rawText,
                };
                if (inferred is CustomEffectPortValue customVal)
                    return (customVal, EffectArgumentFieldType.CustomType, new EffectPortTypeContract(customVal.ContractId, customVal.ContractId));
                return (inferred, EffectFieldTypes.InferValueType(inferred), null);
            }
            if (bool.TryParse(rawText, out var parsedBool)) return (parsedBool, EffectArgumentFieldType.Boolean, null);
            if (int.TryParse(rawText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedInt)) return (parsedInt, EffectArgumentFieldType.Integer, null);
            if (float.TryParse(rawText, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsedFloat)) return (parsedFloat, EffectArgumentFieldType.Numeric, null);
            return (rawText, EffectArgumentFieldType.String, null);
        }

        object? rawObj = rawText;
        if (hasJson)
        {
            try
            {
                using var doc = JsonDocument.Parse(rawText);
                rawObj = doc.RootElement.Clone();
            }
            catch (JsonException)
            {
                rawObj = rawText;
            }
        }
        var converted = EffectFieldTypes.ConvertInput(targetType, rawObj, convertPictures: false);
        return (converted, targetType, null);
    }

    // ── Synthetic & File Media Helpers ───────────────────────────────────

    private static IPicture LoadPictureFromPath(string path, int resizeWidth, int resizeHeight)
    {
        if (!File.Exists(path)) throw new FileNotFoundException("Tryout picture file was not found.", path);
        IPicture loaded;
        try
        {
            loaded = PictureFP16.Load(path);
        }
        catch (Exception ex) when (ex is InvalidDataException or NotSupportedException)
        {
            using var video = PluginManager.CreateVideoSource(path);
            video.Initialize();
            var frame = video.GetFrame(0U);
            if (frame is PictureFP16) loaded = frame;
            else using (frame) loaded = PictureFP16.FromPicture(frame);
        }
        if (resizeWidth > 0 && resizeHeight > 0 && (loaded.Width != resizeWidth || loaded.Height != resizeHeight))
        {
            using (loaded) return loaded.Resize(resizeWidth, resizeHeight, false);
        }
        return loaded;
    }

    private static IPicture LoadPictureFromBytes(byte[] bytes, int resizeWidth, int resizeHeight)
    {
        var temp = Path.Combine(Path.GetTempPath(), $"pjfc-tryout-{Guid.NewGuid():N}.png");
        try
        {
            File.WriteAllBytes(temp, bytes);
            return LoadPictureFromPath(temp, resizeWidth, resizeHeight);
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch { }
        }
    }

    private static IPicture SynthesizeSolidPicture(string colorHex, int width, int height)
    {
        var pixel = ParseColorPixel(colorHex);
        return PictureFP16.GenerateSolidColor(width, height,
            (Half)(pixel.r / 65535f), (Half)(pixel.g / 65535f), (Half)(pixel.b / 65535f), pixel.a);
    }

    private static IPicture SynthesizePatternPicture(string pattern, int width, int height)
    {
        var normalized = (pattern ?? "checkerboard").Trim().ToLowerInvariant();
        if (normalized == "transparent")
            return Timeline.CreateTransparentFrame(width, height, IPicture.PicturePixelMode.Float16Picture);

        var pic = new PictureFP16(width, height);
        pic.SetAlpha(true);
        using var edit = pic.Edit();
        int cell = Math.Max(8, Math.Min(width, height) / 16);

        if (normalized == "gradient")
        {
            for (int y = 0; y < height; y++)
            {
                float fy = height > 1 ? (float)y / (height - 1) : 0f;
                int row = y * width;
                for (int x = 0; x < width; x++)
                {
                    float fx = width > 1 ? (float)x / (width - 1) : 0f;
                    int idx = row + x;
                    edit.Red[idx] = (Half)fx;
                    edit.Green[idx] = (Half)fy;
                    edit.Blue[idx] = (Half)(1f - 0.5f * (fx + fy));
                    edit.Alpha[idx] = Half.One;
                }
            }
            return pic;
        }

        if (normalized is "colorbars" or "bars" or "smpte")
        {
            (float r, float g, float b)[] bars =
            [
                (1f, 1f, 1f), (1f, 1f, 0f), (0f, 1f, 1f), (0f, 1f, 0f),
                (1f, 0f, 1f), (1f, 0f, 0f), (0f, 0f, 1f), (0.05f, 0.05f, 0.05f),
            ];
            for (int y = 0; y < height; y++)
            {
                int row = y * width;
                for (int x = 0; x < width; x++)
                {
                    int bar = Math.Clamp(x * bars.Length / Math.Max(1, width), 0, bars.Length - 1);
                    int idx = row + x;
                    edit.Red[idx] = (Half)bars[bar].r;
                    edit.Green[idx] = (Half)bars[bar].g;
                    edit.Blue[idx] = (Half)bars[bar].b;
                    edit.Alpha[idx] = Half.One;
                }
            }
            return pic;
        }

        // Default: rich checkerboard with subtle color gradient + center circle so spatial/color effects stand out clearly.
        float cx = width * 0.5f, cy = height * 0.5f, radius = Math.Min(width, height) * 0.28f;
        for (int y = 0; y < height; y++)
        {
            float fy = height > 1 ? (float)y / (height - 1) : 0f;
            int row = y * width;
            for (int x = 0; x < width; x++)
            {
                float fx = width > 1 ? (float)x / (width - 1) : 0f;
                int idx = row + x;
                bool light = ((x / cell) + (y / cell)) % 2 == 0;
                float dx = x - cx, dy = y - cy;
                bool inCircle = dx * dx + dy * dy <= radius * radius;
                if (inCircle)
                {
                    edit.Red[idx] = (Half)(0.2f + 0.8f * fx);
                    edit.Green[idx] = (Half)(0.85f - 0.5f * fy);
                    edit.Blue[idx] = (Half)(0.25f + 0.7f * fy);
                }
                else
                {
                    float baseLuma = light ? 0.82f : 0.24f;
                    edit.Red[idx] = (Half)Math.Clamp(baseLuma + (fx - 0.5f) * 0.16f, 0f, 1f);
                    edit.Green[idx] = (Half)Math.Clamp(baseLuma, 0f, 1f);
                    edit.Blue[idx] = (Half)Math.Clamp(baseLuma + (fy - 0.5f) * 0.16f, 0f, 1f);
                }
                edit.Alpha[idx] = Half.One;
            }
        }
        return pic;
    }

    private static VectorPicture LoadVectorPicture(string? textOrPath, int width, int height, EffectTryoutOptions? options)
    {
        if (!string.IsNullOrWhiteSpace(textOrPath) && !textOrPath.TrimStart().StartsWith('<'))
        {
            var resolved = options?.AssetPathResolver?.Invoke(textOrPath) ?? textOrPath;
            if (File.Exists(resolved))
            {
                var doc = SVGToVectorElement.ImportFromFile(resolved);
                return new VectorPicture { Elements = [.. doc.Elements] };
            }
        }

        string svg = !string.IsNullOrWhiteSpace(textOrPath) && textOrPath.TrimStart().StartsWith('<')
            ? textOrPath
            : $"""
               <svg xmlns="http://www.w3.org/2000/svg" width="{width}" height="{height}" viewBox="0 0 {width} {height}">
                 <rect x="{width * 0.12:F0}" y="{height * 0.12:F0}" width="{width * 0.76:F0}" height="{height * 0.76:F0}" rx="{Math.Min(width, height) * 0.08:F0}" fill="#2E86DE" stroke="#FFFFFF" stroke-width="6"/>
                 <circle cx="{width * 0.5:F0}" cy="{height * 0.5:F0}" r="{Math.Min(width, height) * 0.22:F0}" fill="#FF9F43" stroke="#1E272E" stroke-width="4"/>
               </svg>
               """;

        var temp = Path.Combine(Path.GetTempPath(), $"pjfc-tryout-{Guid.NewGuid():N}.svg");
        try
        {
            File.WriteAllText(temp, svg);
            var doc = SVGToVectorElement.ImportFromFile(temp);
            return new VectorPicture { Elements = [.. doc.Elements] };
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch { }
        }
    }

    private static FloatAudioSamples SynthesizeAudioTone(string? jsonConfig, int defaultSampleRate, int defaultChannels, int frameRate)
    {
        double frequency = 440.0;
        float amplitude = 0.5f;
        int sampleRate = defaultSampleRate;
        int channels = defaultChannels;
        int sampleCount = Math.Max(64, sampleRate / Math.Max(1, frameRate));

        if (!string.IsNullOrWhiteSpace(jsonConfig))
        {
            try
            {
                using var doc = JsonDocument.Parse(jsonConfig);
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    if (TryGetPropertyIgnoreCase(doc.RootElement, "Frequency", out var f) && f.TryGetDouble(out var fv)) frequency = fv;
                    if (TryGetPropertyIgnoreCase(doc.RootElement, "Amplitude", out var a) && a.TryGetSingle(out var av)) amplitude = av;
                    if (TryGetPropertyIgnoreCase(doc.RootElement, "SampleRate", out var sr) && sr.TryGetInt32(out var srv) && srv >= 8000) sampleRate = srv;
                    if (TryGetPropertyIgnoreCase(doc.RootElement, "Channels", out var ch) && ch.TryGetInt32(out var chv)) channels = Math.Clamp(chv, 1, 8);
                    if (TryGetPropertyIgnoreCase(doc.RootElement, "SampleCount", out var sc) && sc.TryGetInt32(out var scv) && scv > 0) sampleCount = scv;
                }
                else if (doc.RootElement.ValueKind == JsonValueKind.Number && doc.RootElement.TryGetDouble(out var freqNum))
                {
                    frequency = freqNum;
                }
            }
            catch { }
        }

        var data = new float[channels][];
        for (int c = 0; c < channels; c++)
        {
            var samples = new float[sampleCount];
            for (int i = 0; i < sampleCount; i++)
                samples[i] = (float)(amplitude * Math.Sin(2.0 * Math.PI * frequency * i / sampleRate));
            data[c] = samples;
        }
        return new FloatAudioSamples
        {
            Channels = data,
            SampleCount = sampleCount,
            SamplePerSecond = sampleRate,
        };
    }

    private static FloatAudioSamples SynthesizeAudioSilence(string? jsonConfig, int defaultSampleRate, int defaultChannels, int frameRate)
    {
        int sampleRate = defaultSampleRate;
        int channels = defaultChannels;
        int sampleCount = Math.Max(64, sampleRate / Math.Max(1, frameRate));
        if (!string.IsNullOrWhiteSpace(jsonConfig))
        {
            try
            {
                using var doc = JsonDocument.Parse(jsonConfig);
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    if (TryGetPropertyIgnoreCase(doc.RootElement, "SampleRate", out var sr) && sr.TryGetInt32(out var srv) && srv >= 8000) sampleRate = srv;
                    if (TryGetPropertyIgnoreCase(doc.RootElement, "Channels", out var ch) && ch.TryGetInt32(out var chv)) channels = Math.Clamp(chv, 1, 8);
                    if (TryGetPropertyIgnoreCase(doc.RootElement, "SampleCount", out var sc) && sc.TryGetInt32(out var scv) && scv > 0) sampleCount = scv;
                }
            }
            catch { }
        }
        return new FloatAudioSamples
        {
            Channels = Enumerable.Range(0, channels).Select(_ => new float[sampleCount]).ToArray(),
            SampleCount = sampleCount,
            SamplePerSecond = sampleRate,
        };
    }

    private static ClassicSpeedVarianceProvider SynthesizeSpeedVariance(string? textOrJson)
    {
        float ratio = 1f;
        if (!string.IsNullOrWhiteSpace(textOrJson))
        {
            if (float.TryParse(textOrJson.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) && parsed > 0)
                ratio = parsed;
            else
            {
                try
                {
                    using var doc = JsonDocument.Parse(textOrJson);
                    if (doc.RootElement.ValueKind == JsonValueKind.Object
                        && TryGetPropertyIgnoreCase(doc.RootElement, "Ratio", out var r) && r.TryGetSingle(out var rv) && rv > 0)
                        ratio = rv;
                }
                catch { }
            }
        }
        var speed = new ClassicSpeedVarianceProvider { Parameters = new Dictionary<string, object> { ["Ratio"] = ratio } };
        speed.Initialize();
        return speed;
    }

    private static PictureExtensions.Pixel<ushort> ParseColorPixel(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return new PictureExtensions.Pixel<ushort> { r = 65535, g = 65535, b = 65535, a = Half.One };
        var trimmed = raw.Trim();
        if (trimmed.StartsWith('{'))
        {
            using var doc = JsonDocument.Parse(trimmed);
            var root = doc.RootElement;
            ushort r = TryGetPropertyIgnoreCase(root, "r", out var re) ? (ushort)Math.Clamp(re.GetInt32(), 0, 65535) : (ushort)0;
            ushort g = TryGetPropertyIgnoreCase(root, "g", out var ge) ? (ushort)Math.Clamp(ge.GetInt32(), 0, 65535) : (ushort)0;
            ushort b = TryGetPropertyIgnoreCase(root, "b", out var be) ? (ushort)Math.Clamp(be.GetInt32(), 0, 65535) : (ushort)0;
            Half a = TryGetPropertyIgnoreCase(root, "a", out var ae) ? (Half)ae.GetSingle() : Half.One;
            return new PictureExtensions.Pixel<ushort> { r = r, g = g, b = b, a = a };
        }
        return (PictureExtensions.Pixel<ushort>)EffectFieldTypes.ConvertInput(EffectArgumentFieldType.Color, trimmed, false)!;
    }

    private static ClipPositionTuple ParseClipPosition(string? raw, int defaultWidth, int defaultHeight)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return new ClipPositionTuple(0, 0, defaultWidth, defaultHeight, false);
        try
        {
            using var doc = JsonDocument.Parse(raw);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                var root = doc.RootElement;
                int x = TryGetInt(root, "TargetX") ?? TryGetInt(root, "X") ?? 0;
                int y = TryGetInt(root, "TargetY") ?? TryGetInt(root, "Y") ?? 0;
                int w = TryGetInt(root, "TargetWidth") ?? TryGetInt(root, "Width") ?? defaultWidth;
                int h = TryGetInt(root, "TargetHeight") ?? TryGetInt(root, "Height") ?? defaultHeight;
                float rot = TryGetFloat(root, "Rotation") ?? 0f;
                float opa = TryGetFloat(root, "Opacity") ?? 1f;
                bool isDelta = TryGetPropertyIgnoreCase(root, "IsDelta", out var d) && d.ValueKind == JsonValueKind.True
                    || TryGetPropertyIgnoreCase(root, "IsRelative", out var r) && r.ValueKind == JsonValueKind.True;
                return new ClipPositionTuple(x, y, w, h, isDelta, rot, opa);
            }
        }
        catch { }
        return new ClipPositionTuple(0, 0, defaultWidth, defaultHeight, false);

        static int? TryGetInt(JsonElement obj, string name) =>
            TryGetPropertyIgnoreCase(obj, name, out var el) && el.TryGetInt32(out var v) ? v : null;
        static float? TryGetFloat(JsonElement obj, string name) =>
            TryGetPropertyIgnoreCase(obj, name, out var el) && el.TryGetSingle(out var v) ? v : null;
    }

    private static TextEntry[] ParseTextEntries(object? input)
    {
        if (input is TextEntry[] array) return array;
        if (input is string text && !string.IsNullOrWhiteSpace(text))
        {
            var trimmed = text.Trim();
            if (trimmed.StartsWith('['))
            {
                try
                {
                    if (JsonSerializer.Deserialize<TextEntry[]>(trimmed, JsonOptions) is { Length: > 0 } parsed)
                        return parsed;
                }
                catch { }
            }
            return [new TextEntry { Text = text, FontName = "HarmonyOS Sans SC" }];
        }
        return [new TextEntry { Text = "Sample Text", FontName = "HarmonyOS Sans SC" }];
    }

    private static bool TryGetPropertyIgnoreCase(JsonElement obj, string name, out JsonElement value)
    {
        foreach (var prop in obj.EnumerateObject())
        {
            if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = prop.Value;
                return true;
            }
        }
        value = default;
        return false;
    }

    // ── Output Snapshotting ──────────────────────────────────────────────

    internal static EffectTryoutOutputValue SnapshotValue(
        string fieldId,
        string displayName,
        EffectArgumentFieldType fieldType,
        object? value,
        bool inactive,
        int canvasWidth,
        int canvasHeight,
        int maxPreviewDimension,
        uint clipDuration,
        uint queryFrame,
        CancellationToken token,
        bool includeMedia = true)
    {
        token.ThrowIfCancellationRequested();
        var output = new EffectTryoutOutputValue
        {
            FieldId = fieldId,
            DisplayName = displayName,
            FieldType = FormatFieldType(fieldType),
            Inactive = inactive,
            IsVector = value is VectorPicture,
        };

        if (inactive)
        {
            output.ValueKind = "Inactive";
            output.Text = "Inactive";
            output.JsonValue = "null";
            return output;
        }

        if (value is null)
        {
            output.ValueKind = "Null";
            output.Text = "null";
            output.JsonValue = "null";
            return output;
        }

        switch (value)
        {
            case IPicture picture:
            {
                output.ValueKind = "Picture";
                output.ImageWidth = picture.Width;
                output.ImageHeight = picture.Height;
                output.Text = $"{picture.Width}×{picture.Height} ({picture.BitPerPixel})";
                output.JsonValue = JsonSerializer.Serialize(new
                {
                    Width = picture.Width,
                    Height = picture.Height,
                    PixelMode = picture.BitPerPixel.ToString(),
                    IsHwAccel = picture is IHwAccelPicture,
                });
                if (includeMedia)
                    output.Png = EncodePreviewPng(picture, maxPreviewDimension);
                return output;
            }
            case VectorPicture vector:
            {
                output.ValueKind = "VectorPicture";
                output.IsVector = true;
                output.Text = $"Vector ({vector.Elements.Count} elements)";
                output.JsonValue = JsonSerializer.Serialize(new { ElementCount = vector.Elements.Count });
                if (includeMedia)
                {
                    try
                    {
                        using var raster = IVectorContentClip.GlobalDefaultRasterizer.Convert(vector, canvasWidth, canvasHeight, true, cancellationToken: token);
                        output.ImageWidth = raster.Width;
                        output.ImageHeight = raster.Height;
                        output.Png = EncodePreviewPng(raster, maxPreviewDimension);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        output.Error = $"Vector rasterization failed: {ex.Message}";
                    }
                }
                return output;
            }
            case IAudioSamples<float> floatAudio:
            {
                double peak = 0;
                double sumSq = 0;
                long total = 0;
                for (int c = 0; c < floatAudio.channelCount; c++)
                {
                    var ch = floatAudio.GetSamples(c);
                    int len = Math.Min(floatAudio.SampleCount, ch.Length);
                    for (int i = 0; i < len; i++)
                    {
                        double s = ch[i];
                        double abs = Math.Abs(s);
                        if (abs > peak) peak = abs;
                        sumSq += s * s;
                        total++;
                    }
                }
                double rms = total > 0 ? Math.Sqrt(sumSq / total) : 0;
                output.ValueKind = "AudioSample";
                if (includeMedia)
                    output.AudioWav = EncodeAudioWavPcm16(floatAudio);
                output.Text = $"{floatAudio.SampleCount} samples · {floatAudio.SamplePerSecond} Hz · {floatAudio.channelCount} ch · Peak {peak:F4} · RMS {rms:F4}";
                output.JsonValue = JsonSerializer.Serialize(new
                {
                    floatAudio.SampleCount,
                    SampleRate = floatAudio.SamplePerSecond,
                    Channels = floatAudio.channelCount,
                    Peak = Math.Round(peak, 6),
                    Rms = Math.Round(rms, 6),
                });
                return output;
            }
            case IAudioSamples audio:
            {
                output.ValueKind = "AudioSample";
                output.Text = $"{audio.SampleCount} samples · {audio.SamplePerSecond} Hz · {audio.channelCount} ch";
                output.JsonValue = JsonSerializer.Serialize(new
                {
                    audio.SampleCount,
                    SampleRate = audio.SamplePerSecond,
                    Channels = audio.channelCount,
                });
                return output;
            }
            case ISpeedVarianceProvider speed:
            {
                var map = SpeedVarianceStage.GetMap(speed, clipDuration, clipDuration);
                uint safeQuery = map.Length > 0 ? Math.Min(queryFrame, map.Length - 1) : 0;
                uint? mapped = map.Length > 0 ? map.GetSourceFrame(safeQuery) : null;
                var samples = new List<object>();
                int samplePoints = (int)Math.Min(map.Length <= 4096 ? 10u : 256u, map.Length);
                for (int i = 0; i < samplePoints; i++)
                {
                    uint f = samplePoints <= 1 ? 0 : (uint)Math.Round((double)i * (map.Length - 1) / (samplePoints - 1));
                    samples.Add(new { OutputFrame = f, SourceFrame = map.GetSourceFrame(f) });
                }
                uint[]? frameMap = null;
                if (map.Length > 0 && map.Length <= 4096)
                {
                    frameMap = new uint[map.Length];
                    for (uint f = 0; f < map.Length; f++)
                        frameMap[f] = map.GetSourceFrame(f);
                }
                output.ValueKind = "SpeedVariance";
                output.Text = $"{speed.Name}: length {clipDuration} → {map.Length}, frame {safeQuery} → {(mapped?.ToString(CultureInfo.InvariantCulture) ?? "-")}";
                output.JsonValue = JsonSerializer.Serialize(new
                {
                    Name = speed.Name,
                    InputLength = clipDuration,
                    OutputLength = map.Length,
                    QueryFrame = safeQuery,
                    MappedSourceFrame = mapped,
                    FrameMap = frameMap,
                    Samples = samples,
                });
                return output;
            }
            case ClipPositionTuple pos:
            {
                output.ValueKind = "Position";
                output.Text = $"X={pos.TargetX}, Y={pos.TargetY}, W={pos.TargetWidth}, H={pos.TargetHeight}, Rot={pos.Rotation:0.##}°, Opacity={pos.Opacity:0.###}";
                output.JsonValue = JsonSerializer.Serialize(new
                {
                    pos.TargetX,
                    pos.TargetY,
                    pos.TargetWidth,
                    pos.TargetHeight,
                    pos.IsDelta,
                    pos.Rotation,
                    pos.Opacity,
                });
                return output;
            }
            case PictureExtensions.Pixel<ushort> p16:
            {
                byte r = (byte)Math.Clamp((int)Math.Round(p16.r / 257.0), 0, 255);
                byte g = (byte)Math.Clamp((int)Math.Round(p16.g / 257.0), 0, 255);
                byte b = (byte)Math.Clamp((int)Math.Round(p16.b / 257.0), 0, 255);
                byte a = (byte)Math.Clamp((int)Math.Round((float)p16.a * 255.0), 0, 255);
                output.ValueKind = "Color";
                output.Text = $"#{a:X2}{r:X2}{g:X2}{b:X2} (R={p16.r}, G={p16.g}, B={p16.b}, A={(float)p16.a:0.###})";
                output.JsonValue = JsonSerializer.Serialize(new { p16.r, p16.g, p16.b, a = (float)p16.a, Hex = $"#{a:X2}{r:X2}{g:X2}{b:X2}" });
                return output;
            }
            case PictureExtensions.Pixel<byte> p8:
            {
                byte a = (byte)Math.Clamp((int)Math.Round((float)p8.a * 255.0), 0, 255);
                output.ValueKind = "Color";
                output.Text = $"#{a:X2}{p8.r:X2}{p8.g:X2}{p8.b:X2}";
                output.JsonValue = JsonSerializer.Serialize(new { p8.r, p8.g, p8.b, a = (float)p8.a, Hex = $"#{a:X2}{p8.r:X2}{p8.g:X2}{p8.b:X2}" });
                return output;
            }
            case CustomEffectPortValue custom:
            {
                output.ValueKind = "Custom";
                output.Text = $"{custom.ContractId}: {custom.Data.GetRawText()}";
                output.JsonValue = JsonSerializer.Serialize(custom);
                return output;
            }
            case TextEntry[] entries:
            {
                output.ValueKind = "TextEntries";
                output.Text = string.Join(" | ", entries.Select(e => $"\"{e.Text}\" (A={(float)e.FillA:0.###})"));
                output.JsonValue = JsonSerializer.Serialize(entries, JsonOptions);
                return output;
            }
            case float f:
            {
                output.ValueKind = "Scalar";
                output.Text = f.ToString("0.######", CultureInfo.InvariantCulture);
                output.JsonValue = JsonSerializer.Serialize(f, JsonOptions);
                return output;
            }
            case double d:
            {
                output.ValueKind = "Scalar";
                output.Text = d.ToString("0.######", CultureInfo.InvariantCulture);
                output.JsonValue = JsonSerializer.Serialize(d, JsonOptions);
                return output;
            }
            case Half h:
            {
                float hf = (float)h;
                output.ValueKind = "Scalar";
                output.Text = hf.ToString("0.######", CultureInfo.InvariantCulture);
                output.JsonValue = JsonSerializer.Serialize(hf, JsonOptions);
                return output;
            }
            case bool b:
            {
                output.ValueKind = "Scalar";
                output.Text = b ? "true" : "false";
                output.JsonValue = b ? "true" : "false";
                return output;
            }
            case string s:
            {
                output.ValueKind = "Scalar";
                output.Text = s;
                output.JsonValue = JsonSerializer.Serialize(s);
                return output;
            }
            case sbyte or byte or short or ushort or int or uint or long or ulong or decimal:
            {
                output.ValueKind = "Scalar";
                output.Text = Convert.ToString(value, CultureInfo.InvariantCulture) ?? "";
                output.JsonValue = JsonSerializer.Serialize(value, JsonOptions);
                return output;
            }
            default:
            {
                output.ValueKind = "Object";
                output.Text = value.ToString() ?? "";
                try { output.JsonValue = JsonSerializer.Serialize(value, JsonOptions); }
                catch { output.JsonValue = JsonSerializer.Serialize(output.Text); }
                return output;
            }
        }
    }

    private static byte[] EncodePreviewPng(IPicture picture, int maxDimension)
    {
        IPicture? resized = null;
        IPicture? downloaded = null;
        try
        {
            IPicture source = picture;
            if (maxDimension > 0 && Math.Max(source.Width, source.Height) > maxDimension)
            {
                double scale = (double)maxDimension / Math.Max(source.Width, source.Height);
                resized = EffectPictureProcessing.Resize(source,
                    Math.Max(1, (int)Math.Round(source.Width * scale)),
                    Math.Max(1, (int)Math.Round(source.Height * scale)), false);
                source = resized;
            }
            if (source is IHwAccelPicture gpu)
            {
                downloaded = gpu.Download();
                source = downloaded;
            }
            return PreviewFrameData.ToPng(source);
        }
        finally
        {
            downloaded?.Dispose();
            resized?.Dispose();
        }
    }

    private static byte[] EncodeAudioWavPcm16(IAudioSamples<float> audio, int maxSeconds = 15)
    {
        int channels = audio.channelCount;
        int sampleRate = audio.SamplePerSecond;
        if (channels <= 0 || sampleRate <= 0 || audio.SampleCount <= 0) return [];

        int maxSamples = checked(sampleRate * Math.Max(1, maxSeconds));
        int count = Math.Min(audio.SampleCount, maxSamples);
        var channelBuffers = new float[channels][];
        for (int c = 0; c < channels; c++)
        {
            var buf = audio.GetSamples(c);
            channelBuffers[c] = buf;
            if (buf.Length < count) count = buf.Length;
        }
        if (count <= 0) return [];

        int blockAlign = channels * sizeof(short);
        int dataBytes = checked(count * blockAlign);
        var wav = new byte[44 + dataBytes];
        using var ms = new MemoryStream(wav, writable: true);
        using var writer = new BinaryWriter(ms, System.Text.Encoding.ASCII, leaveOpen: true);
        writer.Write("RIFF"u8);
        writer.Write(36 + dataBytes);
        writer.Write("WAVEfmt "u8);
        writer.Write(16);
        writer.Write((short)1); // PCM
        writer.Write((short)channels);
        writer.Write(sampleRate);
        writer.Write(sampleRate * blockAlign);
        writer.Write((short)blockAlign);
        writer.Write((short)16);
        writer.Write("data"u8);
        writer.Write(dataBytes);
        for (int i = 0; i < count; i++)
        {
            for (int c = 0; c < channels; c++)
            {
                float s = channelBuffers[c][i];
                if (!float.IsFinite(s)) s = 0f;
                short pcm = (short)Math.Clamp(Math.Round(s * short.MaxValue), short.MinValue, short.MaxValue);
                writer.Write(pcm);
            }
        }
        return wav;
    }

    private static FloatAudioSamples DecodeAudioWavPcm16(byte[] wav)
    {
        if (wav.Length < 44)
            throw new ArgumentException("WAV data is too short.");
        int channels = 0;
        int sampleRate = 0;
        int bitsPerSample = 0;
        int dataOffset = -1;
        int dataLength = 0;
        int pos = 12;
        while (pos + 8 <= wav.Length)
        {
            var chunkId = System.Text.Encoding.ASCII.GetString(wav, pos, 4);
            int chunkSize = BitConverter.ToInt32(wav, pos + 4);
            if (chunkSize < 0) break;
            int payloadStart = pos + 8;
            if (chunkId == "fmt " && chunkSize >= 16 && payloadStart + 16 <= wav.Length)
            {
                channels = BitConverter.ToInt16(wav, payloadStart + 2);
                sampleRate = BitConverter.ToInt32(wav, payloadStart + 4);
                bitsPerSample = BitConverter.ToInt16(wav, payloadStart + 14);
            }
            else if (chunkId == "data")
            {
                dataOffset = payloadStart;
                dataLength = Math.Min(chunkSize, wav.Length - payloadStart);
                break;
            }
            pos = payloadStart + chunkSize + (chunkSize & 1);
        }
        if (channels <= 0 || sampleRate <= 0 || bitsPerSample != 16 || dataOffset < 0)
            throw new ArgumentException("Unsupported WAV format; expected PCM16.");
        int frameSize = channels * sizeof(short);
        int sampleCount = dataLength / frameSize;
        var channelData = new float[channels][];
        for (int c = 0; c < channels; c++) channelData[c] = new float[sampleCount];
        for (int i = 0; i < sampleCount; i++)
        {
            int frameOffset = dataOffset + i * frameSize;
            for (int c = 0; c < channels; c++)
            {
                short pcm = BitConverter.ToInt16(wav, frameOffset + c * sizeof(short));
                channelData[c][i] = pcm / 32767f;
            }
        }
        return new FloatAudioSamples
        {
            Channels = channelData,
            SampleCount = sampleCount,
            SamplePerSecond = sampleRate,
        };
    }

    private static string FormatFieldType(EffectArgumentFieldType type)
    {
        var baseType = type.BaseType();
        return baseType == EffectArgumentFieldType.Unknown ? type.ToString() : baseType.ToString();
    }

    /// <summary>
    /// Synthetic upstream provider used purely for <see cref="EffectFieldTypeResolution"/>
    /// so <c>Any</c>-typed or <c>CustomType</c>-typed ports resolve to the controlled tryout input types.
    /// </summary>
    private sealed class TryoutStubInputProvider(
        EffectStage stage,
        EffectArgumentFieldType outputType,
        EffectPortTypeContract? contract,
        object? dataFormat) : IEffectProvider
    {
        public bool IsDeterministic => true;
        public bool IsFrameIndependent => true;
        public string TypeName => "__TryoutInputStub__";
        public string FromPlugin => InternalPluginBase.InternalPluginBaseID;
        public EffectType TypeOfEffect => EffectType.NonIPictureOutputValueProvider;
        public EffectTarget Target => EffectTarget.ValueProvider | EffectTarget.InternalUse;
        public IReadOnlyList<EffectStage> SupportedStages => EffectStages.Values;
        public EffectStage Stage { get; set; } = stage;
        public bool Enabled { get; set; } = true;
        public Guid Id { get; set; } = Guid.NewGuid();
        public string Name { get; set; } = "Tryout Input";
        public IReadOnlyDictionary<string, EffectArgumentFieldDescriptor> InFields { get; } = new Dictionary<string, EffectArgumentFieldDescriptor>();
        public EffectArgumentFieldDescriptor OutField { get; } = new()
        {
            Id = EffectProviderAnchorExtensions.OutputKey,
            FieldType = outputType,
            TypeContract = contract,
            DataFormat = dataFormat,
        };
        public Dictionary<string, string> AnchorsBindingState { get; set; } = [];
        public Dictionary<string, IEffectArgumentField> Fields { get; set; } = [];
        public Dictionary<string, object> MetaData { get; set; } = [];
        public object? ResolveDataFormat(string fieldId, bool isInput, EffectFieldTypeContext context) => dataFormat;
        public IEffect[] Build() => [];
        public IEffect RestoreInstance(EffectImplementType implementType, Dictionary<string, object>? parameters = null) =>
            throw new NotSupportedException();
    }
}
