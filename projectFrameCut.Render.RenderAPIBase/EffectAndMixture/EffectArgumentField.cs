using System.Text.Json;

namespace projectFrameCut.Render.RenderAPIBase.EffectAndMixture
{
    /// <summary>
    /// The interface for an effect argument field, which is used to describe the properties of a field that can be set/bind in an effect provider.
    /// </summary>
    public interface IEffectArgumentField
    {
        /// <summary>
        /// The id of the field, which is used to identify the field in the effect provider.
        /// </summary>
        public string Id { get; }
        /// <summary>
        /// Indicates the type name of the field, which is used to determine how to process the field.
        /// </summary>
        public string TypeName { get; }
        /// <summary>
        /// Indicate which plugin this field comes from, which is used to determine which plugin to use when creating the field.
        /// </summary>
        public string FromPlugin { get; }
        /// <summary>
        /// Indicate whether the field is dynamic, which means the field can be changed at runtime and the effect provider should handle the change accordingly.
        /// </summary>
        public bool IsDynamic { get; }
        /// <summary>
        /// Determine the type of the field, which is used to determine how to process the field.
        /// </summary>
        public EffectArgumentFieldType FieldType { get; }

        /// <summary>The shared contract for a <see cref="EffectArgumentFieldType.CustomType"/> port.</summary>
        public EffectPortTypeContract? TypeContract => null;

        /// <summary>
        /// A field used for defining format of data flows, depends on case of use.
        /// </summary>
        /// <remarks>
        /// When <see cref="FieldType"/> is <see cref="EffectArgumentFieldType.IPicture"/>, this is used internally used field for defining type for which pipeline will use while processing this field.
        /// <b>DO NOT set or override this it in your plugin implementation at this case.</b>
        /// <br />
        /// When <see cref="FieldType"/> is <see cref="EffectArgumentFieldType.CustomType"/>, this is used to declare a <see cref="CustomEffectPortEditorConfiguration"/> here.
        /// </remarks>
        [System.Text.Json.Serialization.JsonIgnore]
        public object? DataFormat => null;

        /// <summary>
        /// The default value of the settable field, used to initialize the field's value when creating a new effect bundle.
        /// </summary>
        public string DefaultValue { get; set; }
        /// <summary>
        /// The minimum value of the settable field, used to validate the field's value.
        /// </summary>
        public string MinValue { get; set; }
        /// <summary>
        /// The maximum value of the settable field, used to validate the field's value.
        /// </summary>
        public string MaxValue { get; set; }

        /// <summary>
        /// A list of preset options for the enum type settable field, used to provide a set of enum options for the field.
        /// </summary>
        public string[]? PresetOptions { get; set; }
        /// <summary>
        /// A simple remark or note about the settable field, used for agentic working.
        /// </summary>
        public string? Remarks { get; set; }

        /// <summary>
        /// Indicates whether the field's value can change at render time while targeting frame changes.
        /// When true, the effect receives <see cref="GetGetter"/> as a <see cref="Func{T}"/> in its <see cref="IEffect.Parameters"/>.
        /// When false, the value is evaluated once at build time and stored as a static value.
        /// </summary>
        public bool IsDynamicAtRenderTime { get; }

        /// <summary>
        /// Get a getter for the field's current value. The getter should be implemented by the effect provider
        /// and should return the current value of the field. For dynamic fields, this returns a closure that
        /// re-evaluates every call; for static fields it returns a constant.
        /// </summary>
        /// <returns>A function that returns the current value of the field.</returns>
        public Func<object> GetGetter();
    }

    /// <summary>
    /// Determine the type of the <see cref="IEffectArgumentField"/>
    /// </summary>
    [Flags]
    public enum EffectArgumentFieldType
    {
        /// <summary>
        /// The type of the field is unknown or not specified.
        /// </summary>
        Unknown = 0,

        /// <summary>
        /// A field that represents a picture, which is a <see cref="projectFrameCut.Drawing.Base.IPicture"/>
        /// </summary>
        IPicture = 1 << 1,

        /// <summary>
        /// An integer (<see langword="int"/>) type field.
        /// </summary>
        Integer = 1 << 2,
        /// <summary>
        /// An unsigned integer (<see langword="uint"/>) type field.
        /// </summary>
        /// <remarks>
        /// Mostly used for parameters that represent frame (projectFrameCut uses uint as frame index at most case).
        /// </remarks>
        UnsignedInteger = 1 << 3,
        /// <summary>
        /// A long (<see langword="long"/>) type field.
        /// </summary>
        Long = 1 << 4,
        /// <summary>
        /// A unsigned long (<see langword="ulong"/>) type field.
        /// </summary>
        UnsignedLong = 1 << 5,
        /// <summary>
        /// A numeric type field indicates a floating-point number, which is mostly represented by <see langword="float"/>.
        /// </summary>
        /// <remarks>
        /// Mostly represent a <see langword="float"/> value. 
        /// Some times it can be a <see langword="double"/> value.
        /// The effect creator will automatically convert the value to the correct type when passing the value to the effect provider.
        /// </remarks>
        Numeric = 1 << 6,

        /// <summary>
        /// A string type field.
        /// </summary>
        /// <remarks>
        /// If the field doesn't have <see cref="Mandatory"/> bit set, the default value will be same as <see cref="IEffectArgumentField.DefaultValue"/>.
        /// </remarks>
        String = 1 << 7,
        /// <summary>
        /// A boolean type field.
        /// </summary>
        /// <remarks>
        /// represents <see langword="true"/> or <see langword="false"/>.
        /// If the field doesn't have <see cref="Mandatory"/> bit set, the default value will be same as <see cref="IEffectArgumentField.DefaultValue"/> parsed to a boolean value, or <see langword="false"/> if the default value is not a valid boolean value.
        /// </remarks>
        Boolean = 1 << 8,
        /// <summary>
        /// A field that represents a 16bit with alpha color value.
        /// </summary>
        /// <remarks>
        /// Results should be a <see cref="Drawing.Base.PictureExtensions.Pixel{T}"/> like this:
        /// the R,G,B values are 16bit/8bit unsigned integers or a <see cref="float16"/> floating number for API v9+, and A is a float or a <see cref="float16"/> between 0.0 and 1.0, or null for no-alpha mode.
        /// </remarks>
        Color = 1 << 9,

        /// <summary>
        /// A size type field, which is a pair of width and height values.
        /// </summary>
        /// <remarks>
        /// Results should be a <see cref="Shared.ClipPositionTuple"/>.
        /// Only the <see cref="Shared.ClipPositionTuple.TargetWidth"/> and <see cref="Shared.ClipPositionTuple.TargetHeight"/> properties are used.
        /// <br />
        /// Width and Height are both integers, and should be positive values.
        /// Other properties of <see cref="Shared.ClipPositionTuple"/> are unset and should be ignored.
        /// </remarks>
        Size = 1 << 10,
        /// <summary>
        /// A position type field, which is a pair of X and Y values.
        /// </summary>
        /// <remarks>
        /// Results should be a <see cref="Shared.ClipPositionTuple"/>.
        /// Only the <see cref="Shared.ClipPositionTuple.TargetX"/> and <see cref="Shared.ClipPositionTuple.TargetY"/> properties are used.
        /// <br />
        /// X and Y are both integers, and should be positive values, starting from the top-left corner of the canvas.
        /// Other properties of <see cref="Shared.ClipPositionTuple"/> are unset and should be ignored.
        /// </remarks>
        Position = 1 << 11,
        /// <summary>
        /// A field that represents both size and position, which is a combination of <see cref="Size"/> and <see cref="Position"/>.
        /// </summary>
        /// <remarks>
        /// Results should be a <see cref="Shared.ClipPositionTuple"/>.
        /// <br />
        /// All fields of <see cref="Shared.ClipPositionTuple"/> are used to present the size and position of the effect.
        /// </remarks>
        SizeAndPosition = Size | Position,

        /// <summary>
        /// A field that represents a frame in <see cref="IPicture"/>, but flows as a parameter instead of the rendering pipeline. 
        /// This is used for effects that need to process a frame as a parameter, but not as a rendering target.
        /// </summary>
        /// <remarks>
        /// Connects to picture outputs as a named parameter in the dynamic effect graph.
        /// </remarks>
        FrameAsParameterFlow = 1 << 12,

        /// <summary>
        /// Indicate a Vector content picture.
        /// </summary>
        VectorPicture = IPicture | (1 << 13),

        /// <summary>A device-resident image represented by <see cref="IHwAccelPicture"/>.</summary>
        HwAccelPicture = IPicture | (1 << 14),

        /// <summary>Floating-point audio samples represented by <see cref="Shared.IAudioSamples{T}"/>.</summary>
        AudioSample = 1 << 15,

        /// <summary>
        /// Indicate that the field is a mandatory field, which means it must be set before the effect can be applied.
        /// </summary>
        Mandatory = 1 << 16,
        /// <summary>
        /// Indicate that the field has a minimum value, which means the value of the field should not be less than the specified minimum value.
        /// </summary>
        HasMinValue = 1 << 17,
        /// <summary>
        /// Indicate that the field has a maximum value, which means the value of the field should not be greater than the specified maximum value.
        /// </summary>
        HasMaxValue = 1 << 18,

        /// <summary>
        /// If set, the field will not be visible in the effect panel, which means the user cannot see or modify the field in the effect panel.
        /// </summary>
        NotVisibleInEffectPanel = 1 << 19,
        /// <summary>
        /// Indicate that the field is for internal use only, which means the field is used by the effect provider internally and should not be modified by the user.
        /// </summary>
        InternalUseOnly = 1 << 20,

        /// <summary>
        /// Indicate that the field cannot be a static value.
        /// If set, the field must be a dynamic value, and in Effect UI Panel the static value input will be disabled, and the user must bind a dynamic value to the field.
        /// </summary>
        /// <remarks>
        /// DO NOT Define both <see cref="CanNotBeStatic"/> and <see cref="CannotBeDynamic"/> at the same time, as it will make a exception.
        /// </remarks>
        CanNotBeStatic = 1 << 21,
        /// <summary>
        /// Indicate that the field cannot be a dynamic value.
        /// If set, the field must be a static value, and in Effect UI Panel the dynamic value binding option will be disabled, and the user must set a static value to the field.
        /// </summary>
        /// <remarks>
        /// DO NOT Define both <see cref="CanNotBeStatic"/> and <see cref="CannotBeDynamic"/> at the same time, as it will make a exception.
        /// </remarks>
        CannotBeDynamic = 1 << 22,

        /// <summary>
        /// Indicate that the field supports 8-bit color input.
        /// </summary>
        /// <remarks>
        /// Only meaningful when the field is a <see cref="IPicture"/> or <see cref="FrameAsParameterFlow"/> or <see cref="Color"/> type field. 
        /// </remarks>
        Supports8BitColor = 1 << 23,
        /// <summary>
        /// Indicate that the field supports 16-bit color input.
        /// </summary>
        /// <remarks>
        /// Only meaningful when the field is a <see cref="IPicture"/> or <see cref="FrameAsParameterFlow"/> or <see cref="Color"/> type field. 
        /// </remarks>
        Supports16BitColor = 1 << 24,
        /// <summary>
        /// Indicate that the field supports 16-bit color with Brightness channel input.
        /// </summary>
        /// <remarks>
        /// Only meaningful when the field is a <see cref="IPicture"/> or <see cref="FrameAsParameterFlow"/> type field. 
        /// </remarks>
        SupportsHDR = 1 << 25,

        /// <summary>
        /// Accepts any input object or declares a field whose actual type is resolved by the provider.
        /// </summary>
        Any = 1 << 31,

        /// <summary>A runtime speed mapping carried by ISpeedVarianceProvider.</summary>
        SpeedVariance = 1 << 26,

        /// <summary>
        /// Indicates that the field carries an array of dynamic payloads (<see cref="IFullDynamicValueProviderEffect.ValueProviderFieldPayload"/>[]).
        /// Combine with a base element type (e.g. <see cref="Integer"/> | <see cref="Array"/>) or with <see cref="Any"/> / <see cref="Unknown"/>.
        /// </summary>
        Array = 1 << 27,

        /// <summary>
        /// Indicates that the field carries a string-keyed dictionary of dynamic payloads (<see cref="Dictionary{TKey, TValue}"/> of <see langword="string"/> to <see cref="IFullDynamicValueProviderEffect.ValueProviderFieldPayload"/>).
        /// Mutually exclusive with <see cref="Array"/>; combine with a base value type (e.g. <see cref="Numeric"/> | <see cref="StringDictionary"/>) or with <see cref="Any"/> / <see cref="Unknown"/>.
        /// </summary>
        StringDictionary = 1 << 28,

        /// <summary>
        /// A custom port carrying <see cref="CustomEffectPortValue"/> under <see cref="IEffectArgumentField.TypeContract"/>.
        /// </summary>
        /// <remarks>
        /// Contracts with exactly the same ID are compatible across plugins, regardless of their display names.
        /// </remarks>
        CustomType = 1 << 32,
    }

    /// <summary>A clip argument that can retain its original property value until explicitly overridden.</summary>
    public record ClipArgumentField : StaticEffectArgumentField, IEffectArgumentField
    {
        public new string TypeName => nameof(ClipArgumentField);
        public bool UsesClipValue { get; init; }

        [System.Diagnostics.CodeAnalysis.SetsRequiredMembers]
        public ClipArgumentField(object value, EffectArgumentFieldType fieldType) : base(value, fieldType) { }
    }

    /// <summary>
    /// A static effect argument field that holds a value of type <see cref="object"/>.
    /// This class is used to represent a static value for an effect argument field, which is not dynamic and does not change at runtime.
    /// </summary>
    public record StaticEffectArgumentField : StaticEffectArgumentField<object>
    {
        [System.Diagnostics.CodeAnalysis.SetsRequiredMembers]
        public StaticEffectArgumentField(object value, EffectArgumentFieldType fieldType) : base(value, fieldType)
        {
        }

        public StaticEffectArgumentField() : base()
        {
        }
    }

    /// <summary>
    /// A static effect argument field that holds a value of type <typeparamref name="T"/>.
    /// </summary>
    /// <typeparam name="T"></typeparam>
    public record StaticEffectArgumentField<T> : IEffectArgumentField where T : notnull
    {
        public string Id { get; set; } = "Static value";

        public string TypeName => "StaticEffectArgumentField";

        public string FromPlugin => "projectFrameCut.Render.Plugins.InternalPluginBase";

        public bool IsDynamic => false;

        /// <summary>
        /// Determine the type of the field, which is used to determine how to process the field.
        /// </summary>
        public required EffectArgumentFieldType FieldType { get; set; }
        public EffectPortTypeContract? TypeContract { get; set; }
        [System.Text.Json.Serialization.JsonIgnore]
        public object? DataFormat { get; set; }

        /// <summary>
        /// The value of the static effect argument field. This property is required and must be set when creating an instance of <see cref="StaticEffectArgumentField{T}"/>.
        /// </summary>
        public required T Value { get; set; }

        public string DefaultValue { get; set; } = default(T)?.ToString() ?? string.Empty;
        public string MinValue { get; set; } = default(T)?.ToString() ?? string.Empty;
        public string MaxValue { get; set; } = default(T)?.ToString() ?? string.Empty;
        public string[]? PresetOptions { get; set; }
        public string? Remarks { get; set; }

        [System.Diagnostics.CodeAnalysis.SetsRequiredMembers]
        public StaticEffectArgumentField(T value, EffectArgumentFieldType fieldType)
        {
            FieldType = fieldType;
            Value = value;
        }

        public StaticEffectArgumentField() { }

        public bool IsDynamicAtRenderTime => false;

        public Func<object> GetGetter() => () => TypeContract is null ? Value : EffectFieldTypes.ConvertInput(FieldType, Value)!;
    }

    /// <summary>
    /// A descriptor for an effect argument field, which is a minimal implementation of the <see cref="IEffectArgumentField"/> interface.
    /// </summary>
    /// <remarks>
    /// When used as a normal effect argument field, the <see cref="DefaultValue"/> property is used as the initial value of the field, and the <see cref="GetGetter"/> method returns a function that always returns the <see cref="DefaultValue"/>.
    /// </remarks>
    public record EffectArgumentFieldDescriptor : IEffectArgumentField
    {
        public string Id { get; set; } = string.Empty;
        // Display metadata is independent of the persisted binding key.
        public string? DisplayName { get; set; }
        public string? LocalizedNameKey { get; set; }
        public string TypeName { get; set; } = string.Empty;
        public string FromPlugin { get; set; } = string.Empty;
        public bool IsDynamic { get; set; } = false;
        public EffectArgumentFieldType FieldType { get; set; } = EffectArgumentFieldType.Unknown;
        public EffectPortTypeContract? TypeContract { get; set; }
        [System.Text.Json.Serialization.JsonIgnore]
        public object? DataFormat { get; set; }
        public string DefaultValue { get; set; } = string.Empty;
        public string MinValue { get; set; } = string.Empty;
        public string MaxValue { get; set; } = string.Empty;
        public string[]? PresetOptions { get; set; }
        public string? Remarks { get; set; }

        public bool IsDynamicAtRenderTime => false;

        public Func<object> GetGetter()
        {
            return () => TypeContract is null ? DefaultValue : EffectFieldTypes.DefaultValue(this)!;
        }
    }

    /// <summary>A plugin-independent data contract. IDs are case-sensitive and must identify the same payload schema.</summary>
    public sealed record EffectPortTypeContract
    {
        public string Id { get; }
        public string DisplayName { get; }
        public string? Description { get; }

        public EffectPortTypeContract(string id, string displayName, string? description = null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(id);
            ArgumentException.ThrowIfNullOrWhiteSpace(displayName);
            Id = id;
            DisplayName = displayName;
            Description = description;
        }

        public bool IsCompatibleWith(EffectPortTypeContract? other) => string.Equals(Id, other?.Id, StringComparison.Ordinal);

        public CustomEffectPortValue CreateValue<T>(T value, JsonSerializerOptions? options = null) =>
            new(Id, JsonSerializer.SerializeToElement(value, options));

        public T? ReadValue<T>(CustomEffectPortValue value, JsonSerializerOptions? options = null)
        {
            ArgumentNullException.ThrowIfNull(value);
            if (!string.Equals(Id, value.ContractId, StringComparison.Ordinal))
                throw new ArgumentException($"Expected port contract '{Id}', received '{value.ContractId}'.", nameof(value));
            return JsonSerializer.Deserialize<T>(value.Data, options);
        }
    }

    /// <summary>Optional desktop editors for a custom port, stored in its DataFormat metadata.</summary>
    public readonly record struct CustomEffectPortEditorConfiguration
    {
        public CustomEffectPortEditorLaunchOption? Windows { get; init; }
        public CustomEffectPortEditorLaunchOption? MacOS { get; init; }
        public CustomEffectPortEditorLaunchOption? Linux { get; init; }

        public CustomEffectPortEditorLaunchOption? GetCurrentPlatform() =>
            OperatingSystem.IsWindows() ? Windows : OperatingSystem.IsMacOS() ? MacOS : OperatingSystem.IsLinux() ? Linux : null;
    }

    public sealed record CustomEffectPortEditorLaunchOption
    {
        /// <summary>Absolute executable path or a path relative to the owning plugin directory.</summary>
        public string EntryPoint { get; init; } = string.Empty;
        public string[] Arguments { get; init; } = [];
        public bool UseShellExecute { get; init; }
        public bool CreateNoWindow { get; init; } = true;
    }

    /// <summary>Serializable custom port data, independent of either plugin's CLR types.</summary>
    public sealed record CustomEffectPortValue
    {
        [System.Text.Json.Serialization.JsonPropertyName(nameof(ContractId))]
        public string ContractId { get; }
        [System.Text.Json.Serialization.JsonPropertyName(nameof(Data))]
        public JsonElement Data { get; }

        public CustomEffectPortValue(string contractId, JsonElement data)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(contractId);
            if (data.ValueKind == JsonValueKind.Undefined)
                throw new ArgumentException("Custom port data must contain a JSON value.", nameof(data));
            ContractId = contractId;
            Data = data.Clone();
        }
    }
}
