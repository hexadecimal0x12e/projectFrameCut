using projectFrameCut.Render.RenderAPIBase.EffectAndMixture;
using projectFrameCut.Shared;
using System.Globalization;

namespace projectFrameCut.Render.RenderAPIBase.Sources;

public interface ITtsSource
{
    IReadOnlyList<EffectArgumentFieldDescriptor> Fields { get; }
    /// <summary>
    /// Whether the synthesized audio is invariant across frames. Keep the default <see langword="false"/> unless confirmed.
    /// </summary>
    bool IsFrameIndependent => false;

    Task<IAudioSamples<float>> SynthesizeAsync(string text, IReadOnlyDictionary<string, object> arguments,
        CancellationToken cancellationToken = default);

    object ReadArgument(string id, object? value)
    {
        var field = Fields.Single(f => f.Id == id);
        var converted = EffectFieldTypes.ConvertInput(field.FieldType, value) ?? EffectFieldTypes.DefaultValue(field);
        if (converted is float number)
        {
            if (!float.IsFinite(number)) throw new ArgumentException($"Invalid TTS argument '{id}': {value}.");
            return Math.Clamp(number,
                float.TryParse(field.MinValue, CultureInfo.InvariantCulture, out float min) ? min : float.MinValue,
                float.TryParse(field.MaxValue, CultureInfo.InvariantCulture, out float max) ? max : float.MaxValue);
        }
        if (converted is int integer)
            return Math.Clamp(integer, int.TryParse(field.MinValue, out int lower) ? lower : int.MinValue,
                int.TryParse(field.MaxValue, out int upper) ? upper : int.MaxValue);
        return converted ?? field.DefaultValue;
    }
}
