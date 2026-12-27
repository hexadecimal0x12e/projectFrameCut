using projectFrameCut.Render.Plugin;
using projectFrameCut.Render.RenderAPIBase.Sources;
using System.Text;
using static LocalizedResources.SimpleLocalizerBaseGeneratedHelper_PropertyPanel;

namespace projectFrameCut.Services;

internal static class TtsPreviewService
{
#if WINDOWS
    public static bool IsSupported => true;
#else
    public static bool IsSupported => false;
#endif

    public static string ResolvePreviewText(string displayName, string? languageTag)
    {
        var locales = ISimpleLocalizerBase_PropertyPanel.GetMapping();
        var locale = languageTag is { Length: > 0 } language ? locales.GetValueOrDefault(language) : null;
        if (locale is null && languageTag is { Length: > 0 } tag)
        {
            string root = tag.Split('-')[0];
            if (tag is "zh-HK" or "zh-MO" or "zh-Hant") locale = locales.GetValueOrDefault("zh-TW");
            locale ??= locales.FirstOrDefault(p => p.Key.Split('-')[0].Equals(root, StringComparison.OrdinalIgnoreCase)).Value;
        }
        return (locale ?? locales["en-US"]).Tts_PreviewText(displayName);
    }

    public static Task PreviewTimbreAsync(PluginManager.RegisteredTtsTimbre timbre, CancellationToken token)
    {
        if (!IsSupported) throw new PlatformNotSupportedException("TTS preview playback is only supported on Windows.");
        var source = timbre.Factory()
            ?? throw new InvalidOperationException($"TTS timbre '{timbre.Descriptor.TimbreIdentifier}' factory returned null.");
        source.Initialize();
        var arguments = source.Fields.ToDictionary(f => f.Id, f => source.ReadArgument(f.Id, null));
        string displayName = string.IsNullOrWhiteSpace(timbre.Descriptor.DisplayName)
            ? timbre.Descriptor.TimbreIdentifier
            : timbre.Descriptor.DisplayName;
        string text = ResolvePreviewText(displayName, timbre.Descriptor.MainSupportedLanguage);
        return PlayAsync(source, arguments, text, token);
    }

    public static async Task PlayAsync(ITtsSource source, IReadOnlyDictionary<string, object> arguments, string text, CancellationToken token)
    {
#if WINDOWS
        using var wave = new MemoryStream();
        await Task.Run(async () =>
        {
            var samples = await source.SynthesizeAsync(text, arguments, token).ConfigureAwait(false);
            int count = samples.SampleCount;
            if (count == 0) return;
            var channels = Enumerable.Range(0, samples.channelCount).Select(samples.GetSamples).ToArray();
            short blockAlign = checked((short)(channels.Length * sizeof(short)));
            int bytes = checked(count * blockAlign);
            wave.Capacity = checked(44 + bytes);
            using var writer = new BinaryWriter(wave, Encoding.UTF8, leaveOpen: true);
            writer.Write("RIFF"u8);
            writer.Write(36 + bytes);
            writer.Write("WAVEfmt "u8);
            writer.Write(16);
            writer.Write((short)1);
            writer.Write((short)channels.Length);
            writer.Write(samples.SamplePerSecond);
            writer.Write(samples.SamplePerSecond * blockAlign);
            writer.Write(blockAlign);
            writer.Write((short)16);
            writer.Write("data"u8);
            writer.Write(bytes);
            for (int i = 0; i < count; i++)
            {
                if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
                foreach (var channel in channels)
                    writer.Write((short)Math.Clamp(channel[i] * 32768f, short.MinValue, short.MaxValue));
            }
        }, token);
        if (wave.Length == 0) return;
        token.ThrowIfCancellationRequested();
        wave.Position = 0;
        using var input = wave.AsRandomAccessStream();
        using var media = global::Windows.Media.Core.MediaSource.CreateFromStream(input, "audio/wav");
        using var player = new global::Windows.Media.Playback.MediaPlayer();
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        player.MediaEnded += (_, _) => completion.TrySetResult();
        player.MediaFailed += (_, e) => completion.TrySetException(new InvalidOperationException(e.ErrorMessage));
        player.Source = media;
        player.Play();
        await completion.Task.WaitAsync(token);
#else
        await Task.CompletedTask;
        throw new PlatformNotSupportedException("TTS preview playback is only supported on Windows.");
#endif
    }
}
