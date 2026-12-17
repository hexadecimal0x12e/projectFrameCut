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
    public static bool IsHwAccelPicture(this EffectArgumentFieldType type) =>
        !type.HasFlag(EffectArgumentFieldType.Any) && type.HasFlag(EffectArgumentFieldType.HwAccelPicture);

    public static bool IsVector(this EffectArgumentFieldType type) =>
        !type.HasFlag(EffectArgumentFieldType.Any) && type.HasFlag(EffectArgumentFieldType.VectorPicture);

    public static bool IsContent(this EffectArgumentFieldType type) => type.IsVector() || type.IsPicture();

    public static bool IsPicture(this EffectArgumentFieldType type) =>
        !type.HasFlag(EffectArgumentFieldType.Any) && !type.IsVector()
            && (type.HasFlag(EffectArgumentFieldType.IPicture) || type.HasFlag(EffectArgumentFieldType.FrameAsParameterFlow));

    public static EffectArgumentFieldType BaseType(this EffectArgumentFieldType type) =>
        type.HasFlag(EffectArgumentFieldType.Any) ? EffectArgumentFieldType.Any
            : type.IsVector() ? EffectArgumentFieldType.VectorPicture
            : type.IsHwAccelPicture() ? EffectArgumentFieldType.HwAccelPicture
            : type.IsPicture() ? EffectArgumentFieldType.IPicture : type & (EffectArgumentFieldType)(0xFFFF | (1 << 26));

    public static bool AreCompatible(IEffectArgumentField source, IEffectArgumentField target) =>
        AreCompatible(source.FieldType, target.FieldType, source.TypeContract, target.TypeContract);

    public static bool AreCompatible(EffectArgumentFieldType source, EffectArgumentFieldType target) =>
        AreCompatible(source, target, null, null);

    public static bool AreCompatible(EffectArgumentFieldType source, EffectArgumentFieldType target,
        EffectPortTypeContract? sourceContract, EffectPortTypeContract? targetContract)
    {
        if (source.HasFlag(EffectArgumentFieldType.Any)) return false;
        if (target.HasFlag(EffectArgumentFieldType.Any)) return true;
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

    public static object? DefaultValue(IEffectArgumentField field) => field.TypeContract is { } contract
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
            EffectArgumentFieldType.Color => value is PictureExtensions.Pixel<byte> or PictureExtensions.Pixel<ushort>,
            _ => value is not IPicture and not projectFrameCut.Drawing.Vector.VectorPicture,
        };
    }

    /// <summary>Infers the port type from a static field value.</summary>
    public static EffectArgumentFieldType InferValueType(object? value) => value switch
    {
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
        PictureExtensions.Pixel<byte> or PictureExtensions.Pixel<ushort> => EffectArgumentFieldType.Color,
        _ => EffectArgumentFieldType.Any,
    };

    public static object? ConvertInput(EffectArgumentFieldType type, object? value, bool convertPictures = true)
    {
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
