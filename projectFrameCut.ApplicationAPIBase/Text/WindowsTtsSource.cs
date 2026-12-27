#if WINDOWS
using projectFrameCut.Render.RenderAPIBase.EffectAndMixture;
using projectFrameCut.Render.RenderAPIBase.Sources;
using projectFrameCut.Shared;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security;
using Windows.Media.SpeechSynthesis;

namespace projectFrameCut.ApplicationAPIBase.Text;

public sealed class WindowsTtsSystemProvider : ITtsSystemProvider
{
    public const string ProviderTypeName = "WindowsTts";
    internal const string SapiPrefix = "sapi:";

    private IReadOnlyDictionary<ITtsSystemProvider.TtsSourceDescriptor, Func<ITtsSource>>? timbres;

    public string TypeName => ProviderTypeName;

    public IReadOnlyDictionary<ITtsSystemProvider.TtsSourceDescriptor, Func<ITtsSource>> Timbres => timbres ??= BuildTimbres();

    private static IReadOnlyDictionary<ITtsSystemProvider.TtsSourceDescriptor, Func<ITtsSource>> BuildTimbres()
    {
        var result = new Dictionary<ITtsSystemProvider.TtsSourceDescriptor, Func<ITtsSource>>();
        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var voice in SpeechSynthesizer.AllVoices)
        {
            if (string.IsNullOrWhiteSpace(voice.Id) || !seenIds.Add(voice.Id)) continue;
            string id = voice.Id;
            string name = string.IsNullOrWhiteSpace(voice.DisplayName) ? id : voice.DisplayName;
            string language = NormalizeLanguageTag(voice.Language);
            string description = string.IsNullOrWhiteSpace(voice.Description)
                ? $"Windows Speech ({voice.Gender})"
                : voice.Description;

            var descriptor = new ITtsSystemProvider.TtsSourceDescriptor(
                TimbreIdentifier: id,
                DisplayName: name,
                Description: description,
                MainSupportedLanguage: language,
                AdditionalSupportedLanguages: string.Empty);

            result[descriptor] = () => new WindowsSpeechTtsSource(id, name, language);
        }

        try
        {
            dynamic synthesizer = WindowsTtsAudioHelper.CreateSapiObject("SAPI.SpVoice");
            try
            {
                foreach (var voice in WindowsTtsAudioHelper.EnumerateNaturalVoices((object)synthesizer))
                {
                    string timbreId = SapiPrefix + voice.Id;
                    if (!seenIds.Add(timbreId)) continue;
                    string rawVoiceId = voice.Id;
                    string name = string.IsNullOrWhiteSpace(voice.Name) ? voice.Label : voice.Name;
                    string description = string.IsNullOrWhiteSpace(voice.Label) ? "Windows SAPI Natural Voice" : voice.Label;
                    string language = NormalizeLanguageTag(voice.Language);

                    var descriptor = new ITtsSystemProvider.TtsSourceDescriptor(
                        TimbreIdentifier: timbreId,
                        DisplayName: name,
                        Description: description,
                        MainSupportedLanguage: language,
                        AdditionalSupportedLanguages: string.Empty);

                    result[descriptor] = () => new WindowsSapiNaturalTtsSource(rawVoiceId, name, language);
                }
            }
            finally { Marshal.ReleaseComObject((object)synthesizer); }
        }
        catch (COMException ex)
        {
            Logger.Log(ex, "Enumerate local SAPI natural voices", nameof(WindowsTtsSystemProvider));
        }

        return result;
    }

    internal static string NormalizeLanguageTag(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        string trimmed = raw.Trim();
        if (int.TryParse(trimmed, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int lcid) && lcid > 0)
        {
            try { return CultureInfo.GetCultureInfo(lcid).Name; }
            catch (CultureNotFoundException) { }
        }
        return trimmed;
    }
}

public sealed class WindowsSpeechTtsSource : ITtsSource
{
    public const string SynthesizerTypeName = "WindowsSpeechTts";

    public WindowsSpeechTtsSource(string voiceId, string displayName, string language)
    {
        TimbreIdentifier = voiceId;
        DisplayName = displayName;
        Language = language;
    }

    public string TypeName => SynthesizerTypeName;
    public string TimbreIdentifier { get; }
    public string DisplayName { get; }
    public string Language { get; }

    public IReadOnlyList<EffectArgumentFieldDescriptor> Fields => WindowsTtsAudioHelper.Fields;

    public async Task<IAudioSamples<float>> SynthesizeAsync(string text, IReadOnlyDictionary<string, object> arguments,
        CancellationToken cancellationToken = default)
    {
        var source = (ITtsSource)this;
        float rate = (float)source.ReadArgument(WindowsTtsAudioHelper.RateKey, arguments.GetValueOrDefault(WindowsTtsAudioHelper.RateKey));
        float pitch = (float)source.ReadArgument(WindowsTtsAudioHelper.PitchKey, arguments.GetValueOrDefault(WindowsTtsAudioHelper.PitchKey));

        using var synthesizer = new SpeechSynthesizer();
        synthesizer.Voice = SpeechSynthesizer.AllVoices.FirstOrDefault(v =>
            string.Equals(v.Id, TimbreIdentifier, StringComparison.OrdinalIgnoreCase)) ?? SpeechSynthesizer.DefaultVoice;
        synthesizer.Options.SpeakingRate = rate;
        synthesizer.Options.AudioPitch = pitch;

        using var speech = await synthesizer.SynthesizeTextToStreamAsync(text).AsTask(cancellationToken).ConfigureAwait(false);
        using var wave = new MemoryStream();
        using (var input = speech.AsStreamForRead())
            await input.CopyToAsync(wave, cancellationToken).ConfigureAwait(false);
        wave.Position = 0;
        return WindowsTtsAudioHelper.ReadPcm(wave);
    }
}

public sealed class WindowsSapiNaturalTtsSource : ITtsSource
{
    public const string SynthesizerTypeName = "WindowsSapiNaturalTts";
    private readonly string rawVoiceId;

    public WindowsSapiNaturalTtsSource(string rawVoiceId, string displayName, string language)
    {
        this.rawVoiceId = rawVoiceId;
        TimbreIdentifier = WindowsTtsSystemProvider.SapiPrefix + rawVoiceId;
        DisplayName = displayName;
        Language = language;
    }

    public string TypeName => SynthesizerTypeName;
    public string TimbreIdentifier { get; }
    public string DisplayName { get; }
    public string Language { get; }

    public IReadOnlyList<EffectArgumentFieldDescriptor> Fields => WindowsTtsAudioHelper.Fields;

    public Task<IAudioSamples<float>> SynthesizeAsync(string text, IReadOnlyDictionary<string, object> arguments,
        CancellationToken cancellationToken = default)
    {
        var source = (ITtsSource)this;
        float rate = (float)source.ReadArgument(WindowsTtsAudioHelper.RateKey, arguments.GetValueOrDefault(WindowsTtsAudioHelper.RateKey));
        float pitch = (float)source.ReadArgument(WindowsTtsAudioHelper.PitchKey, arguments.GetValueOrDefault(WindowsTtsAudioHelper.PitchKey));
        return Task.Run<IAudioSamples<float>>(
            () => WindowsTtsAudioHelper.SynthesizeNaturalVoice(text, rawVoiceId, rate, pitch, cancellationToken),
            cancellationToken);
    }
}

internal static class WindowsTtsAudioHelper
{
    public const string RateKey = "SpeakingRate";
    public const string PitchKey = "Pitch";

    public static IReadOnlyList<EffectArgumentFieldDescriptor> Fields { get; } =
    [
        new()
        {
            Id = RateKey, LocalizedNameKey = "Tts_SpeakingRate", DisplayName = "Speaking rate",
            FieldType = EffectArgumentFieldType.Numeric | EffectArgumentFieldType.HasMinValue | EffectArgumentFieldType.HasMaxValue,
            DefaultValue = "1", MinValue = "0.5", MaxValue = "6",
        },
        new()
        {
            Id = PitchKey, LocalizedNameKey = "Tts_Pitch", DisplayName = "Pitch",
            FieldType = EffectArgumentFieldType.Numeric | EffectArgumentFieldType.HasMinValue | EffectArgumentFieldType.HasMaxValue,
            DefaultValue = "1", MinValue = "0", MaxValue = "2",
        }
    ];

    public static object CreateSapiObject(string progId) => Activator.CreateInstance(Type.GetTypeFromProgID(progId, throwOnError: true)!)!;

    public static IEnumerable<(object Token, string Id, string Label, string Name, string Language)> EnumerateNaturalVoices(object synthesizer)
    {
        dynamic tokens = ((dynamic)synthesizer).GetVoices("", "");
        try
        {
            for (int i = 0; i < (int)tokens.Count; i++)
            {
                dynamic token = tokens.Item(i);
                try
                {
                    string id = token.Id;
                    if (id.Contains(@"\TokenEnums\NaturalVoiceEnumerator\", StringComparison.OrdinalIgnoreCase)
                        && ((string)token.GetAttribute("NaturalVoiceType")).Split(';').Contains("Local", StringComparer.OrdinalIgnoreCase))
                        yield return ((object)token, id, (string)token.GetDescription(0),
                            (string)token.GetAttribute("Name"), (string)token.GetAttribute("Locale"));
                }
                finally { Marshal.ReleaseComObject((object)token); }
            }
        }
        finally { Marshal.ReleaseComObject((object)tokens); }
    }

    public static FloatAudioSamples SynthesizeNaturalVoice(string text, string voiceId, float rate, float pitch, CancellationToken token)
    {
        const int pcm24kHz16BitMono = 26;
        const int sampleRate = 24000;
        const int speakAsync = 1, purgeBeforeSpeak = 2, speakXml = 8;
        dynamic synth = CreateSapiObject("SAPI.SpVoice");
        dynamic? stream = null;
        try
        {
            bool selected = false;
            foreach (var voice in EnumerateNaturalVoices((object)synth))
            {
                if (!string.Equals(voice.Id, voiceId, StringComparison.OrdinalIgnoreCase)) continue;
                synth.Voice = (dynamic)voice.Token;
                selected = true;
                break;
            }
            if (!selected) throw new InvalidOperationException($"Local SAPI natural voice '{voiceId}' is unavailable.");

            stream = CreateSapiObject("SAPI.SpMemoryStream");
            dynamic format = stream.Format;
            try
            {
                format.Type = pcm24kHz16BitMono;
                stream.Format = format;
            }
            finally { Marshal.ReleaseComObject((object)format); }
            synth.AllowAudioOutputFormatChangesOnNextSet = false;
            synth.AudioOutputStream = stream;
            synth.Rate = Math.Clamp((int)Math.Round(Math.Log(rate, 3) * 10), -10, 10);
            int sapiPitch = Math.Clamp((int)Math.Round((pitch - 1) * 20), -10, 10);
            token.ThrowIfCancellationRequested();
            synth.Speak($"""<pitch absmiddle="{sapiPitch}">{SecurityElement.Escape(text)}</pitch>""", speakAsync | speakXml);
            while (!(bool)synth.WaitUntilDone(50))
            {
                if (!token.IsCancellationRequested) continue;
                synth.Speak("", speakAsync | purgeBeforeSpeak);
                token.ThrowIfCancellationRequested();
            }
            token.ThrowIfCancellationRequested();
            dynamic status = synth.Status;
            try { Marshal.ThrowExceptionForHR((int)status.LastHResult); }
            finally { Marshal.ReleaseComObject((object)status); }
            byte[] pcm = stream.GetData();
            format = stream.Format;
            try
            {
                if ((int)format.Type != pcm24kHz16BitMono || pcm.Length == 0 || pcm.Length % sizeof(short) != 0)
                    throw new InvalidDataException($"Local SAPI natural voice '{voiceId}' returned invalid PCM audio.");
            }
            finally { Marshal.ReleaseComObject((object)format); }
            using var reader = new BinaryReader(new MemoryStream(pcm, writable: false));
            return ReadSamples(reader, pcm.Length / sizeof(short), 1, sampleRate);
        }
        finally
        {
            Marshal.ReleaseComObject((object)synth);
            if (stream is not null) Marshal.ReleaseComObject((object)stream);
        }
    }

    public static FloatAudioSamples ReadPcm(Stream wave)
    {
        using var reader = new BinaryReader(wave);
        if (reader.ReadUInt32() != 0x46464952) throw new InvalidDataException("Expected a RIFF speech stream.");
        reader.ReadUInt32();
        if (reader.ReadUInt32() != 0x45564157) throw new InvalidDataException("Expected a WAVE speech stream.");

        int channels = 0, rate = 0;
        long dataStart = 0;
        uint dataLength = 0;
        while (wave.Length - wave.Position >= 8)
        {
            uint type = reader.ReadUInt32();
            uint length = reader.ReadUInt32();
            long next = wave.Position + length;
            if (next > wave.Length) throw new InvalidDataException("Truncated speech stream.");
            if (type == 0x20746d66 && length >= 16)
            {
                int format = reader.ReadUInt16();
                channels = reader.ReadUInt16();
                rate = reader.ReadInt32();
                reader.ReadUInt32();
                int alignment = reader.ReadUInt16();
                if (reader.ReadUInt16() != 16 || format != 1 || channels == 0 || rate <= 0 || alignment != channels * 2)
                    throw new InvalidDataException("Expected 16-bit PCM speech.");
            }
            else if (type == 0x61746164)
            {
                dataStart = wave.Position;
                dataLength = length;
            }
            wave.Position = next + (length & 1);
        }
        if (channels == 0 || dataStart == 0 || dataLength % (channels * 2) != 0)
            throw new InvalidDataException("Invalid PCM speech stream.");

        wave.Position = dataStart;
        return ReadSamples(reader, checked((int)(dataLength / (channels * 2))), channels, rate);
    }

    private static FloatAudioSamples ReadSamples(BinaryReader reader, int count, int channels, int rate)
    {
        var samples = Enumerable.Range(0, channels).Select(_ => new float[count]).ToArray();
        for (int i = 0; i < count; i++)
            for (int c = 0; c < channels; c++)
                samples[c][i] = reader.ReadInt16() / 32768f;
        return new FloatAudioSamples { Channels = samples, SampleCount = count, SamplePerSecond = rate };
    }
}
#endif
