using projectFrameCut.Drawing.Base;
using projectFrameCut.Shared;
using System;
using System.Collections.Generic;
using System.Text.Json;

namespace projectFrameCut.Render.RenderAPIBase.EffectAndMixture
{
    /// <summary>
    /// A highly abstract base class for effect providers. It provides the common plumbing for field definitions, parameter serialization, and effect building.
    /// <para />
    /// It implements <see cref="IEffectProvider"/> (core contract) WITHOUT any UI capability.
    /// The property-panel UI is provided separately by the App-layer <c>EffectProviderUI</c> wrappers.
    /// </summary>
    /// <remarks>
    /// The instance state is driven by <see cref="Fields"/> / <see cref="AnchorsBindingState"/>.
    /// Implementations are created through the shared registry.
    /// <para />
    /// the stateless factory members (<see cref="RestoreInstance(EffectImplementType, Dictionary{string, object})"/> /
    /// <see cref="RestoreInstanceWithDefaultType"/>) and the stateful <see cref="Build()"/> all route into the shared registry.
    /// </remarks>
    public abstract class EffectProviderBase : IEffectProvider
    {

        /// <summary>
        /// The parameter key used to pass the desired <see cref="EffectImplementType"/> into <see cref="Build()"/>.
        /// It is stored in provider metadata.
        /// </summary>
        public const string ImplementTypeParameterKey = "ImplementType";
        /// <summary>
        /// The key of the primary input anchor in <see cref="AnchorsBindingState"/>.
        /// </summary>
        public const string PrimaryInputAnchorKey = "__Input__";
        /// <summary>
        /// The key of the output anchor in <see cref="AnchorsBindingState"/>.
        /// </summary>
        public const string OutputAnchorKey = "__Output__";
        /// <summary>
        /// The reserved parameter key that tells a provider to build the continuous variant of an effect.
        /// Consumed by <see cref="CropEffectProvider"/> to select between the normal crop and the progress cropper.
        /// </summary>
        public const string IsContinuousEffectParameterKey = IEffectProvider.IsContinuousEffectParameterKey;

        /// <summary>
        /// Internal storage for field values.
        /// Keyed by field Id.
        /// </summary>
        private Dictionary<string, object> _fieldValues = new();
        private readonly Dictionary<string, object> _fieldDataFormats = new();

        /// <summary>
        /// Runtime-only value providers injected for the current effect build.
        /// They deliberately live outside <see cref="_fieldValues"/> so materialization never
        /// mistakes a previous build's inline object for persisted binding configuration.
        /// </summary>
        private readonly Dictionary<string, IValueProviderEffect> _inlinedFieldValues = new();

        /// <summary>
        /// Indicates whether the effect is deterministic or not. Non-deterministic effects may produce different outputs for the same inputs.
        /// </summary>
        public abstract bool IsDeterministic { get; }

        /// <summary>
        /// Whether this node's output does not depend on the frame, progress, runtime context, time, or random state.
        /// Defaults to <see langword="false"/>; implementations must confirm invariance before overriding to <see langword="true"/>.
        /// </summary>
        public virtual bool IsFrameIndependent => false;

        protected EffectProviderBase()
        {
            MetaData = new Dictionary<string, object>();
        }

        #region Identity

        public abstract string TypeName { get; }

        public abstract string FromPlugin { get; }

        public abstract EffectType TypeOfEffect { get; }

        public abstract EffectTarget Target { get; }

        public abstract IReadOnlyList<EffectStage> SupportedStages { get; }
        private EffectStage? stage;
        public virtual EffectStage Stage
        {
            get => stage ?? SupportedStages[0];
            set => stage = this.SupportsStage(value) ? value
                : throw new ArgumentOutOfRangeException(nameof(value), value, "Unsupported effect stage.");
        }

        public virtual bool Enabled { get; set; } = true;

        public Guid Id { get; set; } = Guid.NewGuid();

        public virtual string Name { get; set; } = "New Effect";

        #endregion

        #region Anchors definition

        public IReadOnlyDictionary<string, EffectArgumentFieldDescriptor> InFields => DefineInFields();

        public IReadOnlyDictionary<string, EffectArgumentFieldDescriptor> OutFields => DefineOutFields();

        public virtual EffectArgumentFieldType ResolveFieldType(string fieldId, bool isInput, EffectFieldTypeContext context) =>
            (isInput ? context.State.Fields : context.State.Outputs).TryGetValue(fieldId, out var field)
                ? field.FieldType : EffectArgumentFieldType.Any;

        public virtual object? ResolveDataFormat(string fieldId, bool isInput, EffectFieldTypeContext context) =>
            PictureDataFormats.Resolve(this, fieldId, isInput, context);

        /// <summary>
        /// The single source of truth of the anchor bindings.
        /// Kept as a live backing dictionary. Read and mutate it through the
        /// <see cref="EffectProviderAnchorExtensions"/> helpers.
        /// </summary>
        private readonly Dictionary<string, string> _anchors = new()
        {
            { PrimaryInputAnchorKey, IEffectProvider.NoConnectionGUID.ToString() },
            { OutputAnchorKey, IEffectProvider.NoConnectionGUID.ToString() },
        };

        public Dictionary<string, string> AnchorsBindingState
        {
            get => _anchors;
            set
            {
                if (value is null) return;
                _anchors.Clear();
                foreach (var kv in value) _anchors[kv.Key] = kv.Value;
                if (!_anchors.ContainsKey(PrimaryInputAnchorKey)) _anchors[PrimaryInputAnchorKey] = IEffectProvider.NoConnectionGUID.ToString();
                if (!_anchors.ContainsKey(OutputAnchorKey)) _anchors[OutputAnchorKey] = IEffectProvider.NoConnectionGUID.ToString();
            }
        }

        /// <summary>
        /// The current settable fields, materialized from <see cref="DefineFields"/> and <see cref="_fieldValues"/>.
        /// A field bound to a value provider (via the <c>__Binding_{id}</c> reserved key) is returned
        /// as a <see cref="DynamicEffectParamField"/>; otherwise a <see cref="StaticEffectArgumentField"/> is returned.
        /// The setter merges the given field values back into <see cref="_fieldValues"/>.
        /// </summary>
        public Dictionary<string, IEffectArgumentField> Fields
        {
            get
            {
                var result = new Dictionary<string, IEffectArgumentField>();
                foreach (var desc in ParameterFields())
                {
                    object value = _fieldValues.TryGetValue(desc.Id, out var raw) && raw is not null
                        ? raw
                        : ParseDefault(desc);
                    if (desc.TypeContract is not null) value = EffectFieldTypes.ConvertInput(desc.FieldType, value)!;
                    var bindingKey = BoundParameterKey(desc.Id);
                    if (_fieldValues.TryGetValue(bindingKey, out var bsRaw) && bsRaw is not null)
                    {
                        var boundSourceId = bsRaw as string ?? bsRaw?.ToString();
                        result[desc.Id] = new DynamicEffectParamField
                        {
                            Id = desc.Id,
                            FieldType = desc.FieldType,
                            TypeContract = desc.TypeContract,
                            DataFormat = _fieldDataFormats.GetValueOrDefault(desc.Id) ?? desc.DataFormat,
                            BoundProviderId = boundSourceId,
                            StaticFallbackValue = value,
                            DefaultValue = desc.DefaultValue,
                            MinValue = desc.MinValue,
                            MaxValue = desc.MaxValue,
                            PresetOptions = desc.PresetOptions,
                            Remarks = desc.Remarks,
                        };
                    }
                    else
                    {
                        result[desc.Id] = new StaticEffectArgumentField
                        {
                            Id = desc.Id,
                            FieldType = desc.FieldType,
                            TypeContract = desc.TypeContract,
                            DataFormat = _fieldDataFormats.GetValueOrDefault(desc.Id) ?? desc.DataFormat,
                            Value = value,
                            DefaultValue = desc.DefaultValue,
                            MinValue = desc.MinValue,
                            MaxValue = desc.MaxValue,
                            PresetOptions = desc.PresetOptions,
                            Remarks = desc.Remarks,
                        };
                    }
                }
                return result;
            }
            set
            {
                if (value is null) return;
                foreach (var kvp in value)
                {
                    if (kvp.Value is null) continue;
                    if (kvp.Value.DataFormat is { } format) _fieldDataFormats[kvp.Key] = format;
                    else _fieldDataFormats.Remove(kvp.Key);
                    var bindingKey = BoundParameterKey(kvp.Key);
                    if (kvp.Value is DynamicEffectParamField df && df.BoundProviderId is { } boundId)
                    {
                        _inlinedFieldValues.Remove(kvp.Key);
                        _fieldValues[bindingKey] = boundId;
                        _fieldValues[kvp.Key] = df.StaticFallbackValue; // null → getter 走 ParseDefault
                    }
                    else if (kvp.Value is IValueProviderEffect vpe)
                    {
                        // Inline objects are runtime-only. Keep the persisted source id and static fallback intact.
                        _inlinedFieldValues[kvp.Key] = vpe;
                    }
                    else
                    {
                        _inlinedFieldValues.Remove(kvp.Key);
                        _fieldValues.Remove(bindingKey);                // 静态写入 = 解除绑定
                        _fieldValues[kvp.Key] = kvp.Value is StaticEffectArgumentField sf ? sf.Value : kvp.Value.GetGetter()();
                    }
                }
            }
        }

        public Dictionary<string, object> MetaData { get; set; }

        #endregion

        #region Field metadata (subclasses implement)

        /// <summary>
        /// Define the settable argument fields of the effect.
        /// Each field maps to a parameter key in <see cref="Parameters"/>.
        /// </summary>
        protected abstract IReadOnlyList<EffectArgumentFieldDescriptor> DefineFields();

        private IEnumerable<EffectArgumentFieldDescriptor> ParameterFields() => DefineFields()
            .Concat(DefineInFields().Where(p => p.Key != PrimaryInputAnchorKey).Select(p => p.Value))
            .Concat(DefineContinuousEffectFields())
            .DistinctBy(p => p.Id);

        private IReadOnlyList<EffectArgumentFieldDescriptor> DefineContinuousEffectFields()
        {
            if (TypeOfEffect is not (EffectType.ContinuousEffect or EffectType.ContinuousTextEffect)
                && !(TypeName == "Crop" && MetaData.ContainsKey(IsContinuousEffectParameterKey))) return [];
            const EffectArgumentFieldType flags = EffectArgumentFieldType.NotVisibleInEffectPanel | EffectArgumentFieldType.CannotBeDynamic;
            return
            [
                Field(nameof(IContinuousEffect.IsScoped), EffectArgumentFieldType.Boolean | flags, "false"),
                Field(nameof(IContinuousEffect.StartPoint), EffectArgumentFieldType.Integer | flags, "0", min: "0"),
                Field(nameof(IContinuousEffect.EndPoint), EffectArgumentFieldType.Integer | flags, "0", min: "0")
            ];
        }

        /// <summary>
        /// Define the input fields (anchors) of the effect. Defaults to a single IPicture input.
        /// </summary>
        protected virtual IReadOnlyDictionary<string, EffectArgumentFieldDescriptor> DefineInFields() => new Dictionary<string, EffectArgumentFieldDescriptor>
        {
            [PrimaryInputAnchorKey] = Field(PrimaryInputAnchorKey, ContentType, ""),
        };

        private EffectArgumentFieldType ContentType => TypeOfEffect switch
        {
            EffectType.SpeedVarianceProvider => EffectArgumentFieldType.SpeedVariance,
            EffectType.ClipPositionProvider or EffectType.ContinuousClipPositionProvider => EffectArgumentFieldType.SizeAndPosition,
            EffectType.AudioNormalEffect or EffectType.AudioContinuousEffect => EffectArgumentFieldType.AudioSample,
            _ => Stage.GetContentType(),
        };

        protected virtual IReadOnlyDictionary<string, EffectArgumentFieldDescriptor> DefineOutFields() =>
            SingleOutput(Field(OutputAnchorKey, ContentType, ""));

        protected static IReadOnlyDictionary<string, EffectArgumentFieldDescriptor> SingleOutput(EffectArgumentFieldDescriptor field) =>
            new Dictionary<string, EffectArgumentFieldDescriptor> { [field.Id] = field };

        /// <summary>
        /// A compact helper for subclasses to declare a settable argument field.
        /// </summary>
        protected EffectArgumentFieldDescriptor Field(
            string id,
            EffectArgumentFieldType fieldType,
            string defaultValue,
            string? min = null,
            string? max = null,
            string[]? presetOptions = null,
            string? remarks = null,
            string? typeName = null)
        {
            var ft = fieldType;
            if (min is not null) ft |= EffectArgumentFieldType.HasMinValue;
            if (max is not null) ft |= EffectArgumentFieldType.HasMaxValue;

            return new EffectArgumentFieldDescriptor
            {
                Id = id,
                TypeName = typeName ?? EffectProviderContractMapping.FieldTypeToParamType(fieldType),
                FromPlugin = FromPlugin,
                FieldType = ft,
                DefaultValue = defaultValue,
                MinValue = min ?? "",
                MaxValue = max ?? "",
                PresetOptions = presetOptions,
                Remarks = remarks,
            };
        }

        #endregion

        #region Stateless factory members (IEffectProvider)

        /// <summary>
        /// The supported implementation types, resolved by <see cref="SupportedImplementTypes"/>.
        /// </summary>
        public EffectImplementType[] SupportsImplementTypes
        {
            get
            {
                var typeName = TypeName == "Crop" && MetaData.ContainsKey(IsContinuousEffectParameterKey)
                    ? "ProgressCrop"
                    : TypeName;
                if (typeName is "BlendModeMixture" or "OverlayBlend")
                    typeName = (_fieldValues.GetValueOrDefault("MixtureType")?.ToString()
                        ?? DefineFields().FirstOrDefault(f => f.Id == "MixtureType")?.DefaultValue ?? "OverlayBlend") + "Mixture";
                return Plugins.IPluginBase.EffectImplementations.GetImplementTypes(typeName);
            }
        }

        /// <summary>
        /// The default implementation type, derived from the first supported type.
        /// </summary>
        public EffectImplementType DefaultImplementType
        {
            get
            {
                if (SupportsImplementTypes.Contains(EffectImplementType.StaticOrHalfDynamicValueProvider))
                    return EffectImplementType.StaticOrHalfDynamicValueProvider;
                var declared = SupportedImplementTypes();
                return declared.Length > 0 ? declared[0] : EffectImplementType.NotSpecified;
            }
        }

        /// <summary>
        /// The supported implementation types of this provider. Defaults to <see cref="EffectImplementType.NotSpecified"/>.
        /// </summary>
        protected virtual EffectImplementType[] SupportedImplementTypes() => [EffectImplementType.NotSpecified];

        /// <summary>
        /// Build the specified effect implementation type (stateless factory, single effect).
        /// </summary>
        public IEffect RestoreInstance(EffectImplementType implementType, Dictionary<string, object>? parameters = null)
        {
            var p = parameters ?? BuildDynamicParameters();
            var effects = BuildRegisteredEffects(implementType, p);
            if (effects is null || effects.Length == 0)
            {
                throw new InvalidOperationException($"EffectProvider '{TypeName}' returned no registered effects.");
            }
            return effects[0];
        }

        /// <summary>
        /// Build an effect with the default implementation type (stateless factory).
        /// </summary>
        public IEffect RestoreInstanceWithDefaultType(Dictionary<string, object>? parameters = null)
        {
            return RestoreInstance(DefaultImplementType, parameters);
        }

        /// <summary>
        /// Create a fresh effect instance of this provider's default implementation type.
        /// This is the "blank effect" entry point used by <see cref="EffectProvider"/>.
        /// </summary>
        public virtual IEffect CreateNewEffect() => RestoreInstanceWithDefaultType(null);

        /// <summary>
        /// A factory delegate that creates a new effect instance via <see cref="CreateNewEffect"/>.
        /// Registered in <see cref="IEffectProvider"/> dictionaries that need a blank effect creator.
        /// </summary>
        public Func<IEffect> EffectProvider => CreateNewEffect;

        #endregion

        #region Helpers

        /// <summary>
        /// The reserved parameter key that stores the binding source of a field: <c>__Binding_{fieldId}</c>.
        /// </summary>
        public static string BoundParameterKey(string fieldId) => DynamicParam.BindingPrefix + fieldId;

        /// <summary>
        /// Set a field value in the internal storage. Used by subclasses to initialize default values.
        /// </summary>
        protected void SetField(string fieldId, object value)
        {
            _fieldValues[fieldId] = value;
        }

        protected object? GetField(string fieldId) => _fieldValues.GetValueOrDefault(fieldId);

        #endregion

        #region Build pipeline


        /// <summary>
        /// Stateful build: resolves the <see cref="ImplementTypeParameterKey"/> from the current
        /// <see cref="_fieldValues"/> and creates the effect(s). Returns the effect stack in render order.
        /// </summary>
        public virtual IEffect[] Build()
        {
            var imp = ResolveImplementType(SupportedImplementTypes(), DefaultImplementType);
            var p = BuildDynamicParameters();
            return BuildRegisteredEffects(imp, p);
        }

        public virtual IEffect[] Build<TPicture>() where TPicture : IPicture =>
            BuildRegisteredEffects(ResolveImplementType(SupportedImplementTypes(), DefaultImplementType), BuildDynamicParameters(),
                (typeName, implementation, parameters) => Plugins.IPluginBase.EffectImplementations.Create<TPicture>(typeName, implementation, DefaultImplementType, parameters));

        public virtual IEffect[] Build(EffectImplementType implementation, Dictionary<string, object> parameters, object? dataFormat = null) =>
            BuildRegisteredEffects(implementation, parameters,
                (name, type, p) => Plugins.IPluginBase.EffectImplementations.CreateForDataFormat(name, type, DefaultImplementType, p, dataFormat));

        private IEffect[] BuildRegisteredEffects(EffectImplementType implementType, Dictionary<string, object> parameters,
            Func<string, EffectImplementType, Dictionary<string, object>, IEffect>? create = null)
        {
            this.ValidateOutputFields();
            var typeName = TypeName;
            if (typeName == "Crop" && (MetaData.ContainsKey(IsContinuousEffectParameterKey) || parameters.ContainsKey(IsContinuousEffectParameterKey)))
                typeName = "ProgressCrop";

            return [create is null ? Plugins.IPluginBase.EffectImplementations.Create(typeName, implementType, DefaultImplementType, parameters)
                : create(typeName, implementType, parameters)];
        }

        /// <summary>
        /// Build the parameter dictionary for the effect factory.
        /// For each field, if <see cref="IEffectArgumentField.IsDynamicAtRenderTime"/> is true,
        /// the value is a <see cref="Func{T}"/> (the getter closure); otherwise it is the evaluated static value.
        /// </summary>
        protected Dictionary<string, object> BuildDynamicParameters()
        {
            var result = new Dictionary<string, object>();
            foreach (var desc in ParameterFields())
            {
                var bindingKey = BoundParameterKey(desc.Id);
                if (_inlinedFieldValues.TryGetValue(desc.Id, out var inline))
                {
                    result[desc.Id] = inline.GetGetter();
                    continue;
                }
                if (_fieldValues.TryGetValue(bindingKey, out var bsRaw) && bsRaw is not null)
                {
                    var boundSourceId = bsRaw as string ?? bsRaw?.ToString();
                    var field = new DynamicEffectParamField
                    {
                        Id = desc.Id,
                        FieldType = desc.FieldType,
                        TypeContract = desc.TypeContract,
                        BoundProviderId = boundSourceId,
                        StaticFallbackValue = _fieldValues.TryGetValue(desc.Id, out var raw) && raw is not null ? raw : ParseDefault(desc),
                    };
                    result[desc.Id] = field.GetGetter(); // Func<object> — dynamic
                }
                else
                {
                    var value = _fieldValues.TryGetValue(desc.Id, out var raw) && raw is not null
                        ? raw
                        : ParseDefault(desc);
                    // Unconnected picture/audio/speed input ports have no static value; omit them instead of emitting null.
                    if (value is null) continue;
                    result[desc.Id] = desc.TypeContract is null ? value : EffectFieldTypes.ConvertInput(desc.FieldType, value)!;
                }
            }
            return result;
        }

        /// <summary>
        /// Reads the <see cref="ImplementTypeParameterKey"/> from <see cref="MetaData"/>.
        /// </summary>
        protected EffectImplementType ResolveImplementType(IReadOnlyList<EffectImplementType> supported, EffectImplementType defaultType = EffectImplementType.NotSpecified)
        {
            EffectImplementType requested = defaultType;
            if (MetaData.TryGetValue(ImplementTypeParameterKey, out var raw) && raw is not null)
            {
                if (raw is EffectImplementType e) requested = e;
                else if (raw is int i && Enum.IsDefined(typeof(EffectImplementType), i)) requested = (EffectImplementType)i;
                else if (raw is string s && Enum.TryParse<EffectImplementType>(s, out var parsed)) requested = parsed;
                else if (raw is JsonElement je && je.ValueKind == JsonValueKind.Number && je.TryGetInt32(out var ji) && Enum.IsDefined(typeof(EffectImplementType), ji)) requested = (EffectImplementType)ji;
            }
            return requested;
        }

        private static object ParseDefault(EffectArgumentFieldDescriptor desc)
        {
            if (desc.TypeContract is not null) return EffectFieldTypes.DefaultValue(desc)!;
            if (desc.FieldType.BaseType() is EffectArgumentFieldType.AudioSample or EffectArgumentFieldType.SpeedVariance) return null!;
            if (desc.FieldType.HasFlag(EffectArgumentFieldType.Any)) return desc.DefaultValue;
            var baseType = desc.FieldType & (EffectArgumentFieldType)0x3FF;
            return baseType switch
            {
                EffectArgumentFieldType.Boolean => EffectParamConvert.TryConvertToBool(desc.DefaultValue, out var b) ? b : false,
                EffectArgumentFieldType.UnsignedInteger => EffectParamConvert.TryConvertToUShort(desc.DefaultValue, out var us) ? us : (ushort)0,
                EffectArgumentFieldType.Integer => EffectParamConvert.TryConvertToInt(desc.DefaultValue, out var i) ? i : 0,
                EffectArgumentFieldType.Numeric => EffectParamConvert.TryConvertToFloat(desc.DefaultValue, out var f) ? f : 0f,
                _ => desc.DefaultValue,
            };
        }

        #endregion
    }
}
