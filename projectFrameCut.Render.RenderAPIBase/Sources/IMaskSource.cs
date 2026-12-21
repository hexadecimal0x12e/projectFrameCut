using projectFrameCut.Drawing.Base;
using projectFrameCut.Render.RenderAPIBase.EffectAndMixture;

namespace projectFrameCut.Render.RenderAPIBase.Sources;

public interface IMaskSource
{
    bool IsDeterministic { get; }
    /// <summary>
    /// Whether the mask output is invariant across frames. Keep the default <see langword="false"/> unless confirmed.
    /// </summary>
    bool IsFrameIndependent => false;
    string TypeName { get; }
    IReadOnlyList<EffectArgumentFieldDescriptor> Fields { get; }

    /// <summary>The caller owns the backdrop and any distinct picture returned by this method.</summary>
    IPicture Process(IPicture backdrop, IReadOnlyDictionary<string, object> arguments,
        float scale, CancellationToken token);

    object ReadArgument(string id, object? value) => ReadArgumentCore(this, id, value);

    internal static object ReadArgumentCore(IMaskSource source, string id, object? value)
    {
        var field = source.Fields.Single(f => f.Id == id);
        value = EffectParamConvert.Normalize(value ?? field.DefaultValue);
        var type = field.FieldType & (EffectArgumentFieldType)0x3FF;
        if (type == EffectArgumentFieldType.Boolean)
        {
            if (!EffectParamConvert.TryConvertToBool(value, out bool b))
                throw new ArgumentException($"Invalid mask argument {source.TypeName}/{id}: {value}.");
            return b;
        }
        if (type == EffectArgumentFieldType.Integer)
        {
            if (!EffectParamConvert.TryConvertToInt(value, out int n))
                throw new ArgumentException($"Invalid mask argument {source.TypeName}/{id}: {value}.");
            return Math.Clamp(n, int.TryParse(field.MinValue, out int min) ? min : int.MinValue,
                int.TryParse(field.MaxValue, out int max) ? max : int.MaxValue);
        }
        if (type == EffectArgumentFieldType.Numeric)
        {
            if (!EffectParamConvert.TryConvertToFloat(value, out float n) || !float.IsFinite(n))
                throw new ArgumentException($"Invalid mask argument {source.TypeName}/{id}: {value}.");
            return Math.Clamp(n,
                float.TryParse(field.MinValue, System.Globalization.CultureInfo.InvariantCulture, out float min) ? min : float.MinValue,
                float.TryParse(field.MaxValue, System.Globalization.CultureInfo.InvariantCulture, out float max) ? max : float.MaxValue);
        }
        return value ?? field.DefaultValue;
    }
}
