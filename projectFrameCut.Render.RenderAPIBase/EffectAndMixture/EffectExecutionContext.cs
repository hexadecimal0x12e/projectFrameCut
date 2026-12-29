using projectFrameCut.Drawing.Base;
using projectFrameCut.Render.RenderAPIBase.ClipAndTrack;
using System.Globalization;
using System.Text.Json;

namespace projectFrameCut.Render.RenderAPIBase.EffectAndMixture;

public sealed class EffectExecutionContext
{
    public object? Input { get; init; }
    public IReadOnlyDictionary<string, object?> Parameters { get; init; } = new Dictionary<string, object?>();
    public IReadOnlyDictionary<string, EffectArgumentFieldType> InputTypes { get; init; } = new Dictionary<string, EffectArgumentFieldType>();
    public IReadOnlyDictionary<string, EffectArgumentFieldType> OutputTypes { get; init; } = new Dictionary<string, EffectArgumentFieldType>();
    public IReadOnlyDictionary<string, EffectPortTypeContract?> OutputContracts { get; init; } = new Dictionary<string, EffectPortTypeContract?>();
    public IReadOnlyDictionary<string, object> Metadata { get; init; } = new Dictionary<string, object>();
    public string PrimaryInput { get; init; } = EffectProviderAnchorExtensions.InputKey;
    public IDictionary<Guid, IFullDynamicValueProviderEffect.ValueProviderFieldPayload>? Variables { get; init; }
    public IFullDynamicNodeRuntimeServices? NodeServices { get; init; }
    internal bool PicturesPrepared { get; init; }
    public IClip? Clip { get; init; }
    public uint FrameIndex { get; init; }
    public int AudioSampleIndex { get; init; }
    public float Progress { get; init; }
    public float ClipProgress { get; init; }
    public int TargetWidth { get; init; }
    public int TargetHeight { get; init; }
    public int RelativeWidth { get; init; }
    public int RelativeHeight { get; init; }
    public CancellationToken CancellationToken { get; init; }
}

public static class EffectFieldTypes
{
    private const EffectArgumentFieldType CollectionMask = EffectArgumentFieldType.Array | EffectArgumentFieldType.StringDictionary;

    public static bool IsArray(this EffectArgumentFieldType type) =>
        type.HasFlag(EffectArgumentFieldType.Array);

    public static bool IsStringDictionary(this EffectArgumentFieldType type) =>
        type.HasFlag(EffectArgumentFieldType.StringDictionary);

    public static bool IsCollection(this EffectArgumentFieldType type) =>
        type.IsArray() || type.IsStringDictionary();

    public static EffectArgumentFieldType ElementType(this EffectArgumentFieldType type) =>
        type & ~CollectionMask;

    public static bool IsHwAccelPicture(this EffectArgumentFieldType type) =>
        !type.IsCollection() && !type.HasFlag(EffectArgumentFieldType.Any) && type.HasFlag(EffectArgumentFieldType.HwAccelPicture);

    public static bool IsVector(this EffectArgumentFieldType type) =>
        !type.IsCollection() && !type.HasFlag(EffectArgumentFieldType.Any) && type.HasFlag(EffectArgumentFieldType.VectorPicture);

    public static bool IsContent(this EffectArgumentFieldType type) => type.IsVector() || type.IsPicture();

    public static bool IsPicture(this EffectArgumentFieldType type) =>
        !type.IsCollection() && !type.HasFlag(EffectArgumentFieldType.Any) && !type.IsVector()
            && (type.HasFlag(EffectArgumentFieldType.IPicture) || type.HasFlag(EffectArgumentFieldType.FrameAsParameterFlow));

    public static EffectArgumentFieldType BaseType(this EffectArgumentFieldType type)
    {
        var element = type.ElementType();
        return element.HasFlag(EffectArgumentFieldType.Any) ? EffectArgumentFieldType.Any
            : element.IsVector() ? EffectArgumentFieldType.VectorPicture
            : element.IsHwAccelPicture() ? EffectArgumentFieldType.HwAccelPicture
            : element.IsPicture() ? EffectArgumentFieldType.IPicture : element & (EffectArgumentFieldType)(0xFFFF | (1 << 26));
    }

    public static bool AreCompatible(IEffectArgumentField source, IEffectArgumentField target) =>
        AreCompatible(source.FieldType, target.FieldType, source.TypeContract, target.TypeContract);

    public static bool AreCompatible(EffectArgumentFieldType source, EffectArgumentFieldType target) =>
        AreCompatible(source, target, null, null);

    public static bool AreCompatible(EffectArgumentFieldType source, EffectArgumentFieldType target,
        EffectPortTypeContract? sourceContract, EffectPortTypeContract? targetContract)
    {
        if (source.HasFlag(EffectArgumentFieldType.Any)) return false;
        if (target.HasFlag(EffectArgumentFieldType.Any) && !target.IsCollection()) return true;
        if (source.IsCollection() || target.IsCollection())
        {
            if (target.IsStringDictionary())
                return source.IsStringDictionary() && AreCompatible(source.ElementType(), target.ElementType(), sourceContract, targetContract);
            if (source.IsStringDictionary())
                return false;
            if (target.IsArray())
            {
                if (source.IsArray())
                    return AreCompatible(source.ElementType(), target.ElementType(), sourceContract, targetContract);
                if (!source.IsCollection())
                    return AreCompatible(source, target.ElementType(), sourceContract, targetContract);
                return false;
            }
            if (source.IsArray())
                return false;
        }
        if (source.HasFlag(EffectArgumentFieldType.CustomType) || target.HasFlag(EffectArgumentFieldType.CustomType))
            return source.BaseType() == EffectArgumentFieldType.CustomType && target.BaseType() == EffectArgumentFieldType.CustomType
                && sourceContract?.IsCompatibleWith(targetContract) == true;
        if (source.IsPicture() && target.IsPicture()) return true;
        source = source.BaseType();
        target = target.BaseType();
        if (source == target || source == EffectArgumentFieldType.Unknown || target == EffectArgumentFieldType.Unknown) return true;
        if (IsNumeric(source) && IsNumeric(target)) return true;
        return source == EffectArgumentFieldType.SizeAndPosition && target is EffectArgumentFieldType.Size or EffectArgumentFieldType.Position
            || target == EffectArgumentFieldType.SizeAndPosition && source is EffectArgumentFieldType.Size or EffectArgumentFieldType.Position;
    }

    private static bool IsNumeric(EffectArgumentFieldType type) => type is EffectArgumentFieldType.Integer
        or EffectArgumentFieldType.UnsignedInteger or EffectArgumentFieldType.Long or EffectArgumentFieldType.UnsignedLong or EffectArgumentFieldType.Numeric;

    public static object? DefaultValue(IEffectArgumentField field) => field.FieldType.IsCollection() ? null
        : field.TypeContract is { } contract
        ? string.IsNullOrWhiteSpace(field.DefaultValue) ? null : contract.CreateValue(JsonSerializer.Deserialize<JsonElement>(field.DefaultValue))
        : field.FieldType.BaseType() switch
    {
        EffectArgumentFieldType.IPicture or EffectArgumentFieldType.HwAccelPicture or EffectArgumentFieldType.VectorPicture or EffectArgumentFieldType.AudioSample or EffectArgumentFieldType.SpeedVariance => null,
        EffectArgumentFieldType.Integer => EffectParamConvert.TryConvertToInt(field.DefaultValue, out var i) ? i : 0,
        EffectArgumentFieldType.UnsignedInteger => uint.TryParse(field.DefaultValue, out var u) ? u : 0u,
        EffectArgumentFieldType.Long => long.TryParse(field.DefaultValue, out var l) ? l : 0L,
        EffectArgumentFieldType.UnsignedLong => ulong.TryParse(field.DefaultValue, out var ul) ? ul : 0UL,
        EffectArgumentFieldType.Numeric => EffectParamConvert.TryConvertToFloat(field.DefaultValue, out var f) ? f : 0f,
        EffectArgumentFieldType.Boolean => EffectParamConvert.TryConvertToBool(field.DefaultValue, out var b) && b,
        _ => field.DefaultValue,
    };

    public static bool Accepts(EffectArgumentFieldType type, object? value) => Accepts(type, value, null);

    public static bool Accepts(EffectArgumentFieldType type, object? value, EffectPortTypeContract? contract)
    {
        if (value is null) return true;
        if (type.IsArray())
        {
            if (value is Func<int, IFullDynamicValueProviderEffect.ValueProviderFieldPayload>) return true;
            if (value is not IFullDynamicValueProviderEffect.ValueProviderFieldPayload[] arr) return false;
            var elementType = type.ElementType();
            for (int i = 0; i < arr.Length; i++)
            {
                var elem = arr[i];
                if (ValueProviderFieldPayloadHelper.IsInactive(elem) || ValueProviderFieldPayloadHelper.IsFailed(elem))
                    continue;
                if (!Accepts(elementType, ValueProviderFieldPayloadHelper.ToObject(elem), contract))
                    return false;
            }
            return true;
        }
        if (type.IsStringDictionary())
        {
            if (value is Func<string, IFullDynamicValueProviderEffect.ValueProviderFieldPayload>) return true;
            if (value is not Dictionary<string, IFullDynamicValueProviderEffect.ValueProviderFieldPayload> dict) return false;
            var elementType = type.ElementType();
            foreach (var val in dict.Values)
            {
                if (ValueProviderFieldPayloadHelper.IsInactive(val) || ValueProviderFieldPayloadHelper.IsFailed(val))
                    continue;
                if (!Accepts(elementType, ValueProviderFieldPayloadHelper.ToObject(val), contract))
                    return false;
            }
            return true;
        }
        if (type.BaseType() == EffectArgumentFieldType.CustomType && contract is not null)
            return value is CustomEffectPortValue custom && string.Equals(custom.ContractId, contract.Id, StringComparison.Ordinal);
        return type.BaseType() switch
        {
            EffectArgumentFieldType.Unknown or EffectArgumentFieldType.Any => true,
            EffectArgumentFieldType.IPicture => value is IPicture,
            EffectArgumentFieldType.HwAccelPicture => value is IPicture,
            EffectArgumentFieldType.VectorPicture => value is projectFrameCut.Drawing.Vector.VectorPicture,
            EffectArgumentFieldType.AudioSample => value is projectFrameCut.Shared.IAudioSamples<float>,
            EffectArgumentFieldType.SpeedVariance => value is ISpeedVarianceProvider,
            EffectArgumentFieldType.Integer or EffectArgumentFieldType.UnsignedInteger or EffectArgumentFieldType.Long
                or EffectArgumentFieldType.UnsignedLong or EffectArgumentFieldType.Numeric => value is sbyte or byte or short or ushort or int or uint or long or ulong or Half or float or double or decimal or Int128 or UInt128,
            EffectArgumentFieldType.Boolean => value is bool,
            EffectArgumentFieldType.String => value is string,
            EffectArgumentFieldType.Size or EffectArgumentFieldType.Position or EffectArgumentFieldType.SizeAndPosition => value is projectFrameCut.Shared.ClipPositionTuple,
            EffectArgumentFieldType.Color => value is PictureExtensions.Pixel<byte> or PictureExtensions.Pixel<ushort> or PictureExtensions.Pixel<float16>,
            _ => value is not IPicture and not projectFrameCut.Drawing.Vector.VectorPicture,
        };
    }

    /// <summary>Infers the port type from a static field value.</summary>
    public static EffectArgumentFieldType InferValueType(object? value) => value switch
    {
        IFullDynamicValueProviderEffect.ValueProviderFieldPayload[] arr => InferElementType(arr) | EffectArgumentFieldType.Array,
        Func<int, IFullDynamicValueProviderEffect.ValueProviderFieldPayload> => EffectArgumentFieldType.Any | EffectArgumentFieldType.Array,
        Dictionary<string, IFullDynamicValueProviderEffect.ValueProviderFieldPayload> dict => InferElementType(dict.Values) | EffectArgumentFieldType.StringDictionary,
        Func<string, IFullDynamicValueProviderEffect.ValueProviderFieldPayload> => EffectArgumentFieldType.Any | EffectArgumentFieldType.StringDictionary,
        bool => EffectArgumentFieldType.Boolean,
        sbyte or byte or short or ushort or int or uint => EffectArgumentFieldType.Integer,
        long or nint => EffectArgumentFieldType.Long,
        ulong or nuint => EffectArgumentFieldType.UnsignedLong,
        Half or float or double or decimal or Int128 or UInt128 => EffectArgumentFieldType.Numeric,
        string { Length: > 0 } => EffectArgumentFieldType.String,
        projectFrameCut.Drawing.Vector.VectorPicture => EffectArgumentFieldType.VectorPicture,
        IPicture => EffectArgumentFieldType.IPicture,
        projectFrameCut.Shared.IAudioSamples<float> => EffectArgumentFieldType.AudioSample,
        projectFrameCut.Shared.ClipPositionTuple => EffectArgumentFieldType.SizeAndPosition,
        PictureExtensions.Pixel<byte> or PictureExtensions.Pixel<ushort> or PictureExtensions.Pixel<float16> => EffectArgumentFieldType.Color,
        _ => EffectArgumentFieldType.Any,
    };

    private static EffectArgumentFieldType InferElementType(IEnumerable<IFullDynamicValueProviderEffect.ValueProviderFieldPayload> items)
    {
        foreach (var item in items)
        {
            if (ValueProviderFieldPayloadHelper.IsInactive(item) || ValueProviderFieldPayloadHelper.IsFailed(item))
                continue;
            var obj = ValueProviderFieldPayloadHelper.ToObject(item);
            if (obj is null) continue;
            return InferValueType(obj);
        }
        return EffectArgumentFieldType.Any;
    }

    public static object? ConvertInput(EffectArgumentFieldType type, object? value, bool convertPictures = true)
    {
        if (type.IsArray())
        {
            if (value is null) return null;
            if (value is Func<int, IFullDynamicValueProviderEffect.ValueProviderFieldPayload>) return value;
            var elementType = type.ElementType();
            if (value is IFullDynamicValueProviderEffect.ValueProviderFieldPayload[] arr)
            {
                var converted = new IFullDynamicValueProviderEffect.ValueProviderFieldPayload[arr.Length];
                for (int i = 0; i < arr.Length; i++)
                {
                    var elem = arr[i];
                    if (ValueProviderFieldPayloadHelper.IsInactive(elem) || ValueProviderFieldPayloadHelper.IsFailed(elem))
                    {
                        converted[i] = elem;
                        continue;
                    }
                    var convertedElem = ConvertInput(elementType, ValueProviderFieldPayloadHelper.ToObject(elem), convertPictures);
                    converted[i] = ValueProviderFieldPayloadHelper.FromObject(convertedElem);
                }
                return converted;
            }
            if (value is not Dictionary<string, IFullDynamicValueProviderEffect.ValueProviderFieldPayload>
                and not Func<string, IFullDynamicValueProviderEffect.ValueProviderFieldPayload>)
            {
                var convertedSingle = ConvertInput(elementType, value, convertPictures);
                return new IFullDynamicValueProviderEffect.ValueProviderFieldPayload[] { ValueProviderFieldPayloadHelper.FromObject(convertedSingle) };
            }
            return value;
        }
        if (type.IsStringDictionary())
        {
            if (value is null) return null;
            if (value is Func<string, IFullDynamicValueProviderEffect.ValueProviderFieldPayload>) return value;
            var elementType = type.ElementType();
            if (value is Dictionary<string, IFullDynamicValueProviderEffect.ValueProviderFieldPayload> dict)
            {
                var converted = new Dictionary<string, IFullDynamicValueProviderEffect.ValueProviderFieldPayload>(dict.Count, StringComparer.Ordinal);
                foreach (var (k, v) in dict)
                {
                    if (ValueProviderFieldPayloadHelper.IsInactive(v) || ValueProviderFieldPayloadHelper.IsFailed(v))
                    {
                        converted[k] = v;
                        continue;
                    }
                    var convertedVal = ConvertInput(elementType, ValueProviderFieldPayloadHelper.ToObject(v), convertPictures);
                    converted[k] = ValueProviderFieldPayloadHelper.FromObject(convertedVal);
                }
                return converted;
            }
            return value;
        }
        if (value is projectFrameCut.Shared.IAudioSamples<float> audio)
            return CopyAudio(audio);
        if (value is JsonElement { ValueKind: JsonValueKind.Object } custom
            && custom.TryGetProperty(nameof(CustomEffectPortValue.ContractId), out _)
            && custom.TryGetProperty(nameof(CustomEffectPortValue.Data), out _))
            return custom.Deserialize<CustomEffectPortValue>();
        if (type.HasFlag(EffectArgumentFieldType.Any)) return value;
        if (type.BaseType() == EffectArgumentFieldType.CustomType)
            return value is JsonElement { ValueKind: JsonValueKind.Null } ? null : value;
        if (convertPictures && type.IsPicture() && value is IPicture picture)
            return type.IsHwAccelPicture() ? EffectPictureProcessing.Upload(picture) : EffectPictureProcessing.Materialize(picture);
        if (value is JsonElement json) value = json.ValueKind switch
        {
            JsonValueKind.String => json.GetString(),
            JsonValueKind.Number when json.TryGetInt64(out var i) => i,
            JsonValueKind.Number when json.TryGetUInt64(out var u) => u,
            JsonValueKind.Number => json.GetDouble(),
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Null => null,
            _ => value,
        };
        if (value is null) return null;
        if (type.BaseType() == EffectArgumentFieldType.Color && value is string color)
        {
            color = color.TrimStart('#');
            if (color.Length is not (6 or 8) || !uint.TryParse(color, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var rgba))
                throw new FormatException("A color must use #RRGGBB or #AARRGGBB.");
            return new PictureExtensions.Pixel<ushort>
            {
                r = (ushort)(((rgba >> 16) & 255) * 257),
                g = (ushort)(((rgba >> 8) & 255) * 257),
                b = (ushort)((rgba & 255) * 257),
                a = color.Length == 8 ? (Half)((rgba >> 24) / 255f) : Half.One,
            };
        }
        var target = type.BaseType() switch
        {
            EffectArgumentFieldType.Integer => typeof(int),
            EffectArgumentFieldType.UnsignedInteger => typeof(uint),
            EffectArgumentFieldType.Long => typeof(long),
            EffectArgumentFieldType.UnsignedLong => typeof(ulong),
            EffectArgumentFieldType.Numeric => typeof(float),
            EffectArgumentFieldType.Boolean => typeof(bool),
            _ => null,
        };
        if (target is null) return value;
        if (value is Int128 i128) value = target == typeof(float) ? (object)(float)i128 : checked((decimal)i128);
        if (value is UInt128 u128) value = target == typeof(float) ? (object)(float)u128 : checked((decimal)u128);
        return Convert.ChangeType(value is Half h ? (float)h : value, target, CultureInfo.InvariantCulture);
    }

    public static projectFrameCut.Shared.FloatAudioSamples CopyAudio(projectFrameCut.Shared.IAudioSamples<float> audio) => new()
    {
        Channels = Enumerable.Range(0, audio.channelCount).Select(c => audio.GetSamples(c).AsSpan(0, audio.SampleCount).ToArray()).ToArray(),
        SampleCount = audio.SampleCount,
        SamplePerSecond = audio.SamplePerSecond,
    };
}
