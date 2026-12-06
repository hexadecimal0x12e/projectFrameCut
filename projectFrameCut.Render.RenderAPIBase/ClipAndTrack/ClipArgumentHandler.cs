using projectFrameCut.Render.RenderAPIBase.EffectAndMixture;
using System.Reflection;

namespace projectFrameCut.Render.RenderAPIBase.ClipAndTrack;

public enum ClipArgumentEvaluation
{
    Automatic,
    Initialization,
    PerFrame,
}

public record ClipArgumentFieldDescriptor : EffectArgumentFieldDescriptor
{
    [System.Text.Json.Serialization.JsonIgnore]
    public required Func<IClip, object> ReadValue { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public Action<IClip, object>? WriteValue { get; init; }
    public ClipArgumentEvaluation Evaluation { get; init; }
}

public static class ClipArgumentHandler
{
    public const string ShouldRenderKey = "ShouldRender";
    private static readonly MethodInfo CloneMethod = typeof(object).GetMethod("MemberwiseClone", BindingFlags.Instance | BindingFlags.NonPublic)!;

    public static IReadOnlyDictionary<string, ClipArgumentFieldDescriptor> DefaultFields { get; } =
        new ClipArgumentFieldDescriptor[]
        {
            Field(nameof(IClip.TargetX), c => c.TargetX, (c, v) => c.TargetX = (int)v, localizedNameKey: "Effect_ClipPosition_TargetX"),
            Field(nameof(IClip.TargetY), c => c.TargetY, (c, v) => c.TargetY = (int)v, localizedNameKey: "Effect_ClipPosition_TargetY"),
            Field(nameof(IClip.TargetWidth), c => c.TargetWidth, (c, v) => c.TargetWidth = (int)v, localizedNameKey: "Effect_ClipPosition_TargetWidth"),
            Field(nameof(IClip.TargetHeight), c => c.TargetHeight, (c, v) => c.TargetHeight = (int)v, localizedNameKey: "Effect_ClipPosition_TargetHeight"),
            Field(nameof(IClip.StartingX), c => c.StartingX, (c, v) => c.StartingX = Math.Max(0, (int)v), localizedNameKey: "Effect_Crop_StartX"),
            Field(nameof(IClip.StartingY), c => c.StartingY, (c, v) => c.StartingY = Math.Max(0, (int)v), localizedNameKey: "Effect_Crop_StartY"),
            Field(nameof(IClip.Rotation), c => c.Rotation, (c, v) => c.Rotation = (float)v, EffectArgumentFieldType.Numeric, localizedNameKey: "Effect_ClipPosition_Rotation"),
            Field(nameof(IClip.Opacity), c => c.Opacity, (c, v) => c.Opacity = Math.Clamp((float)v, 0, 1), EffectArgumentFieldType.Numeric, "1"),
        }.ToDictionary(f => f.Id);

    public static ClipArgumentFieldDescriptor Field(string id, Func<IClip, object> read, Action<IClip, object> write,
        EffectArgumentFieldType type = EffectArgumentFieldType.Integer, string defaultValue = "0", string? localizedNameKey = null) => new()
    {
        Id = id, FieldType = type, DefaultValue = defaultValue, ReadValue = read, WriteValue = write, LocalizedNameKey = localizedNameKey,
    };

    public static void Apply(IClip clip, ClipArgumentFieldDescriptor field, object value)
    {
        if (field.WriteValue is null) throw new InvalidOperationException($"Clip argument '{field.Id}' is read-only.");
        object converted = EffectFieldTypes.ConvertInput(field.FieldType, value)
            ?? throw new ArgumentException($"Invalid clip argument '{field.Id}': {value}.");
        if (converted is float number && !float.IsFinite(number))
            throw new ArgumentException($"Invalid clip argument '{field.Id}': {value}.");
        field.WriteValue(clip, converted);
    }
    public static IReadOnlyDictionary<string, ClipArgumentFieldDescriptor> SourceCropFields { get; } =
        new Dictionary<string, ClipArgumentFieldDescriptor>(DefaultFields)
        {
            ["Crop.Enabled"] = Field("Crop.Enabled", c => EffectParamConvert.TryConvertToBool(
                    c.ExtraData?.GetValueOrDefault("__Internal_DirectCropEnabled__"), out bool b) && b,
                (c, v) => c.ExtraData["__Internal_DirectCropEnabled__"] = v, EffectArgumentFieldType.Boolean, "False", "Effect_ClipArguments_Crop_Enabled"),
            ["Crop.Width"] = Field("Crop.Width", c => EffectParamConvert.TryConvertToInt(
                    c.ExtraData?.GetValueOrDefault("__Internal_DirectCropWidth__"), out int n) ? n : 0,
                (c, v) => c.ExtraData["__Internal_DirectCropWidth__"] = v, localizedNameKey: "Effect_Crop_Width"),
            ["Crop.Height"] = Field("Crop.Height", c => EffectParamConvert.TryConvertToInt(
                    c.ExtraData?.GetValueOrDefault("__Internal_DirectCropHeight__"), out int n) ? n : 0,
                (c, v) => c.ExtraData["__Internal_DirectCropHeight__"] = v, localizedNameKey: "Effect_Crop_Height"),
        };

    // Frame copies retain their concrete interfaces and borrow the source's resources.
    public static IClip Copy(IClip clip) => (IClip)CloneMethod.Invoke(clip, null)!;

    internal static void SetBinding(IClip clip, string id, string? source)
    {
        var provider = clip.EffectProvidersInstances?.OfType<ClipArgumentProvider>().FirstOrDefault()
            ?? throw new InvalidOperationException("The clip argument provider is required.");
        if (string.IsNullOrEmpty(source) || source == IEffectProvider.NoConnectionGUID.ToString())
            provider.ClearFieldBinding(id);
        else
            provider.SetFieldBinding(id, source);
    }

    public static IClip Handle(IClip clip, IReadOnlyDictionary<string, object> arguments)
    {
        var result = clip.CopyForFrame();
        var fields = clip.ArgumentFields;
        foreach (var (key, value) in arguments)
        {
            var field = fields.GetValueOrDefault(key);
            if (field?.WriteValue is null) field = DefaultFields.GetValueOrDefault(key);
            Apply(result, field ?? throw new ArgumentException($"Clip '{clip.TypeName}' has no handler for '{key}'."), value);
        }
        return result;
    }
}
