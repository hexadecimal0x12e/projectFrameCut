#if WINDOWS
using projectFrameCut.Render.RenderAPIBase.EffectAndMixture;
using projectFrameCut.Render.RenderAPIBase.Sources;
using projectFrameCut.Shared;
using System.Runtime.InteropServices;
using System.Security;
using Windows.Media.SpeechSynthesis;

namespace projectFrameCut.ApplicationAPIBase.Text;

public sealed class WindowsTtsSource : ITtsSource
{
    private const string VoiceKey = "Voice";
    private const string RateKey = "SpeakingRate";
    private const string PitchKey = "Pitch";
    private const string DefaultVoice = "default";
    private const string SapiPrefix = "sapi:";

    private IReadOnlyList<EffectArgumentFieldDescriptor>? fields;
    private readonly Dictionary<string, (string Name, string Language)> naturalVoices = new(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyList<EffectArgumentFieldDescriptor> Fields => fields ??=
    [
        VoiceField(),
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

    private EffectArgumentFieldDescriptor VoiceField()
    {
        var voices = new Dictionary<string, string> { [DefaultVoice] = "System default" };
        foreach (var voice in SpeechSynthesizer.AllVoices)
            voices[voice.Id] = $"{voice.DisplayName} ({voice.Language})";
        try
        {
            dynamic synthesizer = CreateSapiObject("SAPI.SpVoice");
            try
            {
                foreach (var voice in EnumerateNaturalVoices((object)synthesizer))
                {
                    voices[SapiPrefix + voice.Id] = voice.Label;
                    naturalVoices[SapiPrefix + voice.Id] = (voice.Name, voice.Language);
                }
            }
            finally { Marshal.ReleaseComObject((object)synthesizer); }
        }
        catch (COMException ex)
        {
            Logger.Log(ex, "Enumerate local SAPI natural voices", nameof(WindowsTtsSource));
        }
        return new()
        {
            Id = VoiceKey, LocalizedNameKey = "Tts_Voice", DisplayName = "Voice",
            FieldType = EffectArgumentFieldType.String, DefaultValue = DefaultVoice,
            PresetOptions = voices.Keys.ToArray(), DataFormat = voices,
        };
    }

    public async Task<IAudioSamples<float>> SynthesizeAsync(string text, IReadOnlyDictionary<string, object> arguments,
        CancellationToken cancellationToken = default)
    {
        var source = (ITtsSource)this;
        string voiceId = GetVoiceId(arguments);
        float rate = (float)source.ReadArgument(RateKey, arguments.GetValueOrDefault(RateKey));
        float pitch = (float)source.ReadArgument(PitchKey, arguments.GetValueOrDefault(PitchKey));
        if (voiceId.StartsWith(SapiPrefix, StringComparison.Ordinal))
            return await Task.Run(() => SynthesizeNaturalVoice(text, voiceId[SapiPrefix.Length..], rate, pitch, cancellationToken),
                cancellationToken).ConfigureAwait(false);

        using var synthesizer = new SpeechSynthesizer();
        synthesizer.Voice = GetWindowsVoice(voiceId);
        synthesizer.Options.SpeakingRate = rate;
        synthesizer.Options.AudioPitch = pitch;
        using var speech = await synthesizer.SynthesizeTextToStreamAsync(text).AsTask(cancellationToken).ConfigureAwait(false);
        using var wave = new MemoryStream();
        using (var input = speech.AsStreamForRead())
            await input.CopyToAsync(wave, cancellationToken).ConfigureAwait(false);
        wave.Position = 0;
        return ReadPcm(wave);
    }

    public (string Name, string? Language) GetVoiceInfo(IReadOnlyDictionary<string, object> arguments)
    {
        string id = GetVoiceId(arguments);
        if (id.StartsWith(SapiPrefix, StringComparison.Ordinal))
        {
            if (naturalVoices.TryGetValue(id, out var naturalVoice)) return naturalVoice;
            throw new InvalidOperationException($"Local SAPI natural voice '{id[SapiPrefix.Length..]}' is unavailable.");
        }
        var voice = GetWindowsVoice(id);
        return (voice.DisplayName, voice.Language);
    }

    private string GetVoiceId(IReadOnlyDictionary<string, object> arguments)
    {
        string id = (string)((ITtsSource)this).ReadArgument(VoiceKey, arguments.GetValueOrDefault(VoiceKey));
        if (id != DefaultVoice && !id.StartsWith(SapiPrefix, StringComparison.Ordinal)
            && Fields[0].DataFormat is IReadOnlyDictionary<string, string> labels)
            return labels.FirstOrDefault(p => p.Key.StartsWith(SapiPrefix, StringComparison.Ordinal) && p.Value == id).Key ?? id;
        return id;
    }

    private static VoiceInformation GetWindowsVoice(string id) =>
        (id == DefaultVoice ? null : SpeechSynthesizer.AllVoices.FirstOrDefault(v => v.Id == id || v.DisplayName == id
            || $"{v.DisplayName} ({v.Language})" == id)) ?? SpeechSynthesizer.DefaultVoice;

    private static object CreateSapiObject(string progId) => Activator.CreateInstance(Type.GetTypeFromProgID(progId, throwOnError: true)!)!;

    private static IEnumerable<(object Token, string Id, string Label, string Name, string Language)> EnumerateNaturalVoices(object synthesizer)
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

    private static FloatAudioSamples SynthesizeNaturalVoice(string text, string voiceId, float rate, float pitch, CancellationToken token)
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

    private static FloatAudioSamples ReadPcm(Stream wave)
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
