using projectFrameCut.Render.RenderAPIBase.EffectAndMixture;
using projectFrameCut.Render.RenderAPIBase.Plugins;
using projectFrameCut.Shared;
using System.Globalization;

namespace projectFrameCut.Render.RenderAPIBase.Sources;

public interface ITtsSystemProvider : IExtensibleObject
{

    /// <summary>
    /// Different TTS Timbres can provide by this provider.
    /// </summary>
    IReadOnlyDictionary<TtsSourceDescriptor, Func<ITtsSource>> Timbres { get; }

    /// <summary>
    /// A identifier for the timbre, which is unique across all TTS systems. It is used to identify the timbre in the TTS system. 
    /// </summary>
    /// <param name="TimbreIdentifier">A unique identifier for the timbre.</param>
    /// <param name="DisplayName">The display name of the timbre.</param>
    /// <param name="Description">A description of the timbre.</param>
    /// <param name="MainSupportedLanguage">The main language supported by the timbre in BCP-47 Tag format.</param>
    /// <param name="AdditionalSupportedLanguages">Additional languages supported by the timbre in BCP-47 Tag format. Separate them with commas like "en-us,ja-jp".</param>
    public record struct TtsSourceDescriptor(string TimbreIdentifier, string DisplayName, string Description, string MainSupportedLanguage, string AdditionalSupportedLanguages);
}

public interface ITtsSource : IExtensibleObject
{
    /// <summary>
    /// The identifier of the synthesizer. Different timbre can use all same synthesizer or different synthesizers, but each has a unique identifier. The identifier is used for the TTS system to identify the synthesizer. 
    /// </summary>
    public new string TypeName { get; }

    /// <summary>
    /// A unique id of the timbre.
    /// </summary>
    public string TimbreIdentifier { get; }

    /// <summary>
    /// Parameters that can be passed to the TTS system to control the synthesis process. The keys are the parameter names, and the values are the parameter values. The parameters are defined by the TTS system and may vary between different systems.
    /// </summary>
    IReadOnlyList<EffectArgumentFieldDescriptor> Fields { get; }

    /// <summary>
    /// Whether the synthesized audio is invariant across frames. Keep the default <see langword="false"/> unless confirmed.
    /// </summary>
    bool IsFrameIndependent => false;

    /// <summary>
    /// Compose text to audio samples asynchronously. The text can contain multiple sentences, and the TTS system will synthesize them into a single audio sample. The arguments can be used to control the synthesis process, such as pitch, speed, and volume. The cancellation token can be used to cancel the synthesis process.
    /// </summary>
    /// <param name="text"></param>
    /// <param name="arguments"></param>
    /// <param name="cancellationToken"></param>
    /// <returns></returns>
    Task<IAudioSamples<float>> SynthesizeAsync(string text, IReadOnlyDictionary<string, object> arguments, CancellationToken cancellationToken = default);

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
