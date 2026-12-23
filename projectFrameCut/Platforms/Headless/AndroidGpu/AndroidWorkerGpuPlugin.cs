#if ANDROID_WORKER
using projectFrameCut.Render.HwAccelEngine;
using projectFrameCut.Render.RenderAPIBase.ClipAndTrack;
using projectFrameCut.Render.RenderAPIBase.EffectAndMixture;
using projectFrameCut.Render.RenderAPIBase.Plugins;
using projectFrameCut.Render.RenderAPIBase.Sources;
using projectFrameCut.Shared;
using System.Text.Json;

namespace projectFrameCut.Platforms.Headless.AndroidGpu;

internal sealed class AndroidWorkerGpuPlugin : IPluginBase
{
    public string PluginID => "projectFrameCut.Render.HwAccelEngine";
    public int PluginAPIVersion => IPluginBase.CurrentPluginAPIVersion;
    public string Name => "Android Worker Vulkan/OpenGL ES Accelerator Plugin";
    public string Author => "hexadecimal0x12e";
    public string Description => "Headless Vulkan and OpenGL ES 3.1 GPU compute acceleration for Android worker processes.";
    public Version Version => typeof(AndroidWorkerGpuPlugin).Assembly.GetName().Version ?? new(1, 8);
    public string AuthorUrl => string.Empty;
    public string? PublishingUrl => null;
    public IReadOnlyDictionary<string, string> Properties => new Dictionary<string, string> { ["IsInternalPlugin"] = "true" };
    public Dictionary<string, Dictionary<string, string>> LocalizationProvider => [];
    public Dictionary<string, Func<IEffectProvider>> EffectProviderProvider => [];
    public IReadOnlyDictionary<EffectImplementationKey, Func<IEffect>> EffectImplementationProvider => HardwareEffectFactories.Create();
    public Dictionary<string, IVideoSource> VideoSourceProvider => [];
    public Dictionary<string, string> Configuration { get; set; } = [];
    public Dictionary<string, Dictionary<string, string>> ConfigurationDisplayString => [];
    public Dictionary<string, Func<string, string, ISoundTrack>> SoundTrackProvider => [];
    public Dictionary<string, Func<string, IAudioSource>> AudioSourceProvider => [];
    public Dictionary<string, Func<string, IVideoWriter>> VideoWriterProvider => [];
    public IMessagingService MessagingQueue { get; set; } = null!;
    public Dictionary<string, Func<IMaskSource>> MaskSourceProvider => [];

    public IClip ClipCreator(JsonElement element) => throw new NotSupportedException();
    public ISoundTrack SoundTrackCreator(JsonElement element) => throw new NotSupportedException();

    public bool OnLoaded(out string failedReason)
    {
        var configuredBackend = SettingsManager.GetSetting("render_AndroidHWAccelType", "vulkan");
        try
        {
            AndroidWorkerExecutionHelper.SetPreferredBackend(configuredBackend);
            var status = AndroidWorkerExecutionHelper.EnsureBackendSupported();
            IVectorContentClip.GlobalDefaultRasterizer =
                SettingsManager.IsBoolSettingTrueOrDefault("render_enableHwAccelRasterizer", true)
                    ? new projectFrameCut.Render.HwAccelEngine.VectorRasterizer.VectorToPictureHwAccel()
                    : new projectFrameCut.Render.RenderAPIBase.VectorContent.CpuVectorPictureRasterizer();
            failedReason = string.Empty;
            Log($"[AndroidWorkerGPU] Active backend: {AndroidWorkerExecutionHelper.PreferredBackend}, device: {status.DeviceInfo ?? "unknown"}.");
            return true;
        }
        catch (Exception ex)
        {
            failedReason = ex.Message;
            Log(ex, "Initialize Android worker GPU backend", nameof(AndroidWorkerGpuPlugin));
            throw;
        }
    }

    public void OnClosing()
    {
        AndroidWorkerExecutionHelper.ReleaseSharedResources();
        Log("[AndroidWorkerGPU] Released shared GPU resources.");
    }
}
#endif
