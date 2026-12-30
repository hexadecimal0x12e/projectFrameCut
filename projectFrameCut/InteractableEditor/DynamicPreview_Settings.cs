using projectFrameCut.LivePreview;
using projectFrameCut.Setting.SettingManager;
using System.Globalization;
using Path = System.IO.Path;

namespace projectFrameCut.InteractableEditor;

public sealed partial class DynamicPreview
{
    public static string DiskCacheRoot { get; set { if (Directory.Exists(value)) field = value; } } = Path.Combine(MauiProgram.DataPath, "RenderCache", "legacyFallBackCache");
    public static NativePreviewOutputMode DefaultOutputMode { get; set; } = NativePreviewOutputMode.Required;
    public static long TargetResolutionPixels { get; set; }

    /// <summary>
    /// When a <see cref="Render.VectorContent.Components.ComponentGroup"/> has more child components
    /// than this threshold, its preview is rasterized to a bitmap instead of being split into
    /// individual MAUI Path objects. This prevents GPU overload or platform path-count limits
    /// when a group contains a very large number of sub-components (e.g. an imported SVG with
    /// hundreds of paths). Set to <c>int.MaxValue</c> to disable early rasterization entirely.
    /// Default is 50.
    /// </summary>
    public static int GroupRasterizationChildThreshold { get; set; } = 128;
}

internal enum DynamicPreviewPlaybackMode
{
    RealtimeFirst,
    RealtimeOnly,
    BufferedOnly,
}

internal static class DynamicPreviewSettings
{
    public const string TargetPixelsSettingKey = "Edit_DynamicPreviewTargetPixels";
    public const string CacheSourceFramesSettingKey = "Edit_CacheDecodedPreviewFrames";

    public const string PlaybackModeSettingKey = "Edit_PreviewPlaybackMode";
    public const string RealtimeFallbackSecondsSettingKey = "Edit_RealtimeFallbackSeconds";
    public const string DiskCacheSettingKey = "Edit_PreviewDiskCache";
    public const string BufferSecondsSettingKey = "Edit_DynamicPreviewBufferSeconds";
    public const string RealtimeModeSettingKey = "Edit_PreviewRealtimeMode";
    public static int BufferSeconds => Math.Max(1, SettingsManager.GetSettingAs(BufferSecondsSettingKey, 5, 5));
    public static int RealtimeFallbackSeconds => Math.Max(1, SettingsManager.GetSettingAs(RealtimeFallbackSecondsSettingKey, 5, 5));
    public static DynamicPreviewPlaybackMode PlaybackMode
    {
        get
        {
            var raw = SettingsManager.GetSetting(PlaybackModeSettingKey, "");
            if (Enum.TryParse<DynamicPreviewPlaybackMode>(raw, ignoreCase: true, out var mode))
                return mode;
            if (SettingsManager.IsBoolSettingTrue(RealtimeModeSettingKey))
                return DynamicPreviewPlaybackMode.RealtimeOnly;
            var legacyCache = SettingsManager.GetSetting(DiskCacheSettingKey, "");
            if (legacyCache is "preview" or "previewAndSource")
                return DynamicPreviewPlaybackMode.BufferedOnly;
            return DynamicPreviewPlaybackMode.RealtimeFirst;
        }
    }
    public static bool RealtimeMode => PlaybackMode != DynamicPreviewPlaybackMode.BufferedOnly;
    public static string DiskCacheMode
    {
        get
        {
            var mode = SettingsManager.GetSetting(DiskCacheSettingKey, "");
            return mode is "preview" or "previewAndSource" ? mode
                : mode == "none" ? "preview"
                : SettingsManager.IsBoolSettingTrueOrDefault(CacheSourceFramesSettingKey, true) ? "previewAndSource" : "preview";
        }
    }
    public static bool MemoryOnly => false;
    public static bool CacheSourceFrames => DiskCacheMode == "previewAndSource";
    public static Dictionary<string, string> PlaybackModeOptions => new()
    {
        [SettingsManager.SettingLocalizedResources.Edit_PreviewPlaybackMode_RealtimeFirst] = nameof(DynamicPreviewPlaybackMode.RealtimeFirst),
        [SettingsManager.SettingLocalizedResources.Edit_PreviewPlaybackMode_RealtimeOnly] = nameof(DynamicPreviewPlaybackMode.RealtimeOnly),
        [SettingsManager.SettingLocalizedResources.Edit_PreviewPlaybackMode_BufferedOnly] = nameof(DynamicPreviewPlaybackMode.BufferedOnly),
    };
    public static Dictionary<string, string> DiskCacheOptions => new()
    {
        [SettingsManager.SettingLocalizedResources.Edit_PreviewDiskCache_Preview] = "preview",
        [SettingsManager.SettingLocalizedResources.Edit_PreviewDiskCache_All] = "previewAndSource"
    };

    public static void SetPlaybackMode(DynamicPreviewPlaybackMode mode)
    {
        SettingsManager.WriteSetting(PlaybackModeSettingKey, mode.ToString());
        LogDiagnostic($"Preview playback mode changed to {mode}.");
    }

    public static Dictionary<string, long> TargetResolutionOptions => new()
    {
        [SettingsManager.SettingLocalizedResources.Edit_DynamicPreviewTargetResolution_Project] = 0,
        ["360P"] = 640L * 360,
        ["480P"] = 853L * 480,
        ["720P"] = 1280L * 720,
        ["1080P"] = 1920L * 1080,
        ["2K"] = 2560L * 1440,
        ["4K"] = 3840L * 2160,
    };

    public static void SetTargetResolution(long pixels)
    {
        SettingsManager.WriteSetting(TargetPixelsSettingKey, pixels.ToString(CultureInfo.InvariantCulture));
        DynamicPreview.TargetResolutionPixels = pixels;
        LogDiagnostic($"Dynamic preview target resolution changed to {pixels} pixels (0 = fit preview area).");
    }
}
