using FFmpeg.AutoGen;
using Microsoft.Maui.ApplicationModel;
using projectFrameCut.Shared;
using System;
using System.Runtime;
using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics.X86;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using projectFrameCut.Setting.SettingManager;
using projectFrameCut.Render.RenderAPIBase.Project;
using projectFrameCut.Render.Diagnostics;
using projectFrameCut.Render.Rendering;
using projectFrameCut.Render.RenderAPIBase.ClipAndTrack;
using projectFrameCut.Render.Plugin;
using projectFrameCut.Services;
using projectFrameCut.DraftStuff;
using projectFrameCut.Render.EncodeAndDecode;
using JsonElement = System.Text.Json.JsonElement;
using System.Runtime.InteropServices;

using projectFrameCut.ApplicationAPIBase.Helpers;
using projectFrameCut.ApplicationAPIBase.Views.TabbedView;
using System.Globalization;


using static System.Net.Mime.MediaTypeNames;
using projectFrameCut.Render.Compose;
using projectFrameCut.Render.ClipsAndTracks;
using System.Reflection;
using projectFrameCut.Drawing.Base;
using projectFrameCut.Render.HwAccelEngine;
using projectFrameCut.Render.RenderAPIBase.Context;
using projectFrameCut.Render.Benchmark;
using projectFrameCut.Render.Contracts;
using projectFrameCut.Drawing.Base.Picture;
using Switch = Microsoft.Maui.Controls.Switch;










#if ANDROID
using projectFrameCut.Render.HwAccelEngine.Platforms.Android;
using projectFrameCut.Platforms.Android;

#elif WINDOWS

using Woohoo.Platform.Windows.Taskbar;

#endif

namespace projectFrameCut;

public enum PostRenderAction
{
    None,
    CloseApp,
    Shutdown,
    Hibernate,
    Standby,
}

public sealed class RenderOutputStreamConfig
{
    public Guid OutputId { get; init; }
    public string Name { get; set; } = string.Empty;
    public int MarkerCount { get; init; }
    public bool FollowMainOutput { get; set; }
    public string Resolution { get; set; } = string.Empty;
    public string Width { get; set; } = string.Empty;
    public string Height { get; set; } = string.Empty;
    public string BitDepth { get; set; } = "8bit";
    public string EncodingDisplay { get; set; } = string.Empty;
    public string CustomEncoding { get; set; } = string.Empty;
    public string BitRateDisplay { get; set; } = string.Empty;
    public string CustomBitRateMbps { get; set; } = string.Empty;
    public bool IncludeAudio { get; set; } = true;
    public string OutputPath { get; set; } = string.Empty;
}

public partial class RenderPage : ContentPage
{
    private string RenderCacheDirectory => RemoteSession?.LocalRenderRoot is { } root ? Path.Combine(root, "cache", "render")
        : _isRemoteProject ? Path.Combine(MauiProgram.DataPath, "RenderCache")
        : ProjectCachePaths.GetTemporaryRoot(_workingPath, Path.Combine(MauiProgram.DataPath, "RenderCache"));
    public string _workingPath;
    ProjectJSONStructure _project;
    DraftStructureJSON _draft;
    uint _duration;
    private readonly List<RenderOutputStreamConfig> _renderOutputConfigs = [];
    private bool _outputTabsInitialized;
    private readonly Dictionary<string, AssetItem> _projectAssets = new();
    private readonly bool _isRemoteProject;
    private GuiRenderOptions? _launchOptions;
    private bool _launchRenderStarted;
    private bool _renderInProgress;
    private RenderSchedulingOptions _renderSchedulingOptions = null!;
    private readonly object _automaticRenderStatusGate = new();
    private string? _lastAutomaticRenderStatus;
    private RenderJob? _lastAutomaticRenderJob;
    private long _nextAutomaticRenderStatusTimestamp;

    public bool running;


    private readonly StringBuilder _logBuffer = new StringBuilder();
    private readonly ConcurrentQueue<string> _logQueue = new ConcurrentQueue<string>();
    private System.Timers.Timer? _logUpdateTimer;
    private readonly SemaphoreSlim _logSemaphore = new SemaphoreSlim(1, 1);
    private readonly SemaphoreSlim _previewUpdateSemaphore = new SemaphoreSlim(1, 1);
    private ToolbarItem? _toggleLogToolbarItem;
    private bool _isLogPanelVisible;

    private System.Timers.Timer? _screenSaverTimer;
    private System.Timers.Timer? _moveHintTimer;
    private const int ScreenSaverTimeout = 15000;

    public bool ProjectUsesHDR => _project.Properties.TryGetValue("EnableHDR", out var enableHDR) && bool.TryParse(enableHDR, out var enableHDRBool) && enableHDRBool;


#if WINDOWS
    Platforms.Windows.ffmpegHelper ffmpeg = new projectFrameCut.Platforms.Windows.ffmpegHelper();
#endif

    private CancellationTokenSource _cts = new CancellationTokenSource();
    private Guid _renderRpcSessionId = Guid.NewGuid();
    private Guid? _activeRenderRpcJobId;
    private string? _activeCliPreviewPath;
    private string? _activeCliPreviewStateToken;
    private bool _cliStatusRequestTimedOut;
    private bool _backgroundRenderRequested;
    private bool _keepRenderInBackground;
    private bool _renderDetached;
    private RenderJob? _renderJobToRestore;
    private CancellationTokenSource? _countdownCts;
    private RenderSleepRequest? _renderSleepRequest;
#if !WINDOWS && !MACCATALYST && !MACOS
    private bool? _previousKeepScreenOn;
#endif

    public RenderPage()
    {
        InitializeComponent();
        LoadSchedulingOptions();
        var vmDefault = new RenderPageViewModel();
        try
        {
            var defaultResolution = SettingsManager.GetSetting("render_DefaultResolution", vmDefault.Resoultion);
            if (vmDefault.ExportOptions_Resolution.Contains(defaultResolution, StringComparer.Ordinal)
                || defaultResolution == Localized.RenderPage_CustomOption)
            {
                vmDefault.Resoultion = defaultResolution;
            }
            vmDefault.FramerateDisplay = SettingsManager.GetSetting("render_DefaultFramerate", vmDefault.FramerateDisplay);
            vmDefault.BitDepthDisplay = SettingsManager.GetSetting("render_DefaultBitDepth", vmDefault.BitDepthDisplay);
            vmDefault.ApplyDefaultBitRate();
            if (Enum.TryParse<PostRenderAction>(SettingsManager.GetSetting("render_DefaultPostRenderAction", "None"), out var action))
            {
                vmDefault.SelectedPostRenderActionEnum = action;
            }
        }
        catch { }
        BindingContext = vmDefault;
        DebugView.IsVisible = SettingsManager.IsBoolSettingTrue("DeveloperMode");
        SizeChanged += (_, _) => UpdatePreviewViewportSizing();
        InitializeLogTimer();
        InitializeLogPanel();
        InitializeScreenSaverTimer();
        ScreenSaverOverlay.InputTransparent = true;
        ScreenSaverOverlay.CascadeInputTransparent = true;
        InitializeOutputTabs();
    }

    public RenderPage(string path, uint projectDuration, ProjectJSONStructure projectInfo, DraftStructureJSON draft,
        RenderJob? renderJob = null, IEnumerable<AssetItem>? assets = null, bool isRemoteProject = false)
    {
        InitializeComponent();
        LoadSchedulingOptions();
        _workingPath = path;
        _duration = projectDuration;
        _project = projectInfo;
        _isRemoteProject = isRemoteProject;
        _renderJobToRestore = renderJob;
        OnPropertyChanged(nameof(ProjectUsesHDR));
        HDRHintLabel.IsVisible = ProjectUsesHDR;

        _draft = draft;
        foreach (var asset in assets ?? [])
            if (!string.IsNullOrWhiteSpace(asset.AssetId)) _projectAssets[asset.AssetId] = asset;
        Title = Localized.RenderPage_ExportTitle(projectInfo.ProjectName);
        ScreenSaverOverlay.InputTransparent = true;
        ScreenSaverOverlay.CascadeInputTransparent = true;
        var vm = new RenderPageViewModel(
            ProjectUsesHDR,
            Math.Max(1, projectInfo.RelativeWidth),
            Math.Max(1, projectInfo.RelativeHeight))
        {
            ProjectFrameRate = Math.Max(1u, projectInfo.TargetFrameRate),
        };
        try
        {
            var defaultResolution = SettingsManager.GetSetting("render_DefaultResolution", vm.Resoultion);
            if (vm.ExportOptions_Resolution.Contains(defaultResolution, StringComparer.Ordinal)
                || defaultResolution == Localized.RenderPage_CustomOption)
            {
                vm.Resoultion = defaultResolution;
            }
            vm.FramerateDisplay = SettingsManager.GetSetting("render_DefaultFramerate", vm.FramerateDisplay);
            vm.BitDepthDisplay = SettingsManager.GetSetting("render_DefaultBitDepth", vm.BitDepthDisplay);
            vm.ApplyDefaultBitRate();
            if (Enum.TryParse<PostRenderAction>(SettingsManager.GetSetting("render_DefaultPostRenderAction", "None"), out var action))
            {
                vm.SelectedPostRenderActionEnum = action;
            }
            if (ProjectUsesHDR) vm.BitDepth = "10bit";
        }
        catch { }
        BindingContext = vm;
        SizeChanged += (_, _) => UpdatePreviewViewportSizing();
        CancelRender.IsEnabled = false;
        DebugView.IsVisible = SettingsManager.IsBoolSettingTrue("DeveloperMode");
        InitializeLogTimer();
        InitializeLogPanel();
        InitializeScreenSaverTimer();
        InitializeOutputTabs();
        RebuildOutputTabs();
    }

    internal void ApplyLaunchOptions(GuiRenderOptions options)
    {
        if (BindingContext is not RenderPageViewModel vm) return;
        if (ProjectUsesHDR && options.BitDepth.HasValue && options.BitDepth != 10)
            throw new ArgumentException("HDR projects require --bitDepth=10.");
        _launchOptions = options;
        if (options.Width.HasValue || options.Height.HasValue)
        {
            vm.Resoultion = Localized.RenderPage_CustomOption;
            if (options.Width is int width) vm.Width = width.ToString(CultureInfo.InvariantCulture);
            if (options.Height is int height) vm.Height = height.ToString(CultureInfo.InvariantCulture);
        }
        if (options.FrameRate is int fps) vm.Framerate = fps.ToString(CultureInfo.InvariantCulture);
        if (options.BitDepth is int bitDepth) vm.BitDepth = $"{bitDepth}bit";
        if (options.Encoder is string encoder) vm.Encoding = encoder == "auto" ? "" : encoder;
        if (options.BitRateMbps is string bitRate)
        {
            if (bitRate.Equals("auto", StringComparison.OrdinalIgnoreCase))
                vm.BitRateDisplay = Localized.RenderPage_BitRateAuto;
            else
            {
                vm.CustomBitRateMbps = bitRate;
                vm.BitRateDisplay = Localized.RenderPage_CustomOption;
            }
        }
        if (options.MaxParallelThreads is int workers)
        {
            OverrideScheduling.IsChecked = true;
            MaxParallelThreadsCount.Value = workers;
        }
        if (options.IncrementalRendering is bool incremental) vm.IncrementalRendering = incremental;
        if (options.OutputPath is not null) vm.SelectedPostRenderActionEnum = PostRenderAction.CloseApp;
        if (options.HasOverrides) Log("Applied GUI render startup options for this session.");
    }

    private sealed record RenderSchedulingOptions(
        int MaxParallelWorkers, bool AllowWorkerOversubscription, int RenderAheadFrames,
        bool EnableThreadAffinity, int[] WorkerCPUCoreIndexs, bool EnableMemoryBudget,
        long MaxBufferedBytes, bool EnableGpuBufferPoolLimit, long GpuBufferPoolMaxBytes,
        bool EnableChunkRender, string ChunkSizeMode, uint? ChunkFrames, double ChunkSeconds,
        bool ChunkResume, bool ChunkKeepFiles);

    protected override void OnAppearing()
    {
        base.OnAppearing();
        if (!running && !OverrideScheduling.IsChecked) LoadSchedulingOptions();
    }

    private void OverrideScheduling_CheckedChanged(object sender, CheckedChangedEventArgs e)
    {
        LoadSchedulingOptions();
    }

    private void ChunkSizeModePicker_SelectedIndexChanged(object sender, EventArgs e)
    {
        UpdateChunkSizeModeInputs();
    }

    private void UpdateChunkSizeModeInputs()
    {
        bool isSeconds = ChunkSizeModePicker.SelectedIndex == 1;
        ChunkFramesEntry.IsEnabled = !isSeconds;
        ChunkSecondsEntry.IsEnabled = isSeconds;
    }

    private void LoadSchedulingOptions()
    {
        var sl = SettingsManager.SettingLocalizedResources;
        MaxParallelThreadsCount.Maximum = Math.Max(64, RenderSchedulingSettings.MaxParallelWorkers);
        MaxParallelThreadsCount.Value = RenderSchedulingSettings.MaxParallelWorkers;
        MaxParallelThreadsCountLabel.Text = Localized.RenderPage_MaxParallelThreadsCount((int)Math.Round(MaxParallelThreadsCount.Value));
        RenderAheadFramesEntry.Text = RenderSchedulingSettings.RenderAheadFrames.ToString(CultureInfo.InvariantCulture);
        AllowWorkerOversubscriptionCheckBox.IsChecked = RenderSchedulingSettings.AllowWorkerOversubscription;
        EnableThreadAffinityCheckBox.IsChecked = RenderSchedulingSettings.EnableThreadAffinity;
        bool supportsAffinity = false;
        try
        {
            supportsAffinity = (OperatingSystem.IsWindows() || OperatingSystem.IsLinux() || OperatingSystem.IsAndroid())
                && ThreadAffinityHelper.GetCpuCoreGroups().Count > 1;
        }
        catch (Exception ex)
        {
            Log(ex, "detect render thread affinity support", this);
        }
        EnableThreadAffinityCheckBox.IsEnabled = supportsAffinity;
        ThreadAffinityUnsupportedHint.IsVisible = !supportsAffinity;
        CoreAffinityOverrideEntry.Text = string.Join(",", RenderSchedulingSettings.WorkerCPUCoreIndexs);
        EnableMemoryBudgetCheckBox.IsChecked = RenderSchedulingSettings.EnableMemoryBudget;
        MaxBufferedMiBEntry.Text = (RenderSchedulingSettings.MaxBufferedBytes / (1024 * 1024)).ToString(CultureInfo.InvariantCulture);
        EnableGpuBufferPoolLimitCheckBox.IsChecked = RenderSchedulingSettings.EnableGpuBufferPoolLimit;
        GpuBufferPoolMiBEntry.Text = (RenderSchedulingSettings.GpuBufferPoolMaxBytes / (1024 * 1024)).ToString(CultureInfo.InvariantCulture);
        ChunkResumeCheckBox.IsChecked = SettingsManager.IsBoolSettingTrueOrDefault("render_chunkResume", true);
        EnableChunkRenderCheckBox.IsChecked = SettingsManager.IsBoolSettingTrueOrDefault("render_enableChunkRender", false);
        ChunkSizeModePicker.ItemsSource = new[] { sl.Render_ChunkRender_SizeMode_Frames, sl.Render_ChunkRender_SizeMode_Seconds };
        ChunkSizeModePicker.SelectedIndex = string.Equals(SettingsManager.GetSetting("render_chunkSizeMode", "frames"), "seconds", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
        ChunkFramesEntry.Text = SettingsManager.GetSetting("render_chunkFrames", "3600");
        ChunkSecondsEntry.Text = SettingsManager.GetSetting("render_chunkSeconds", "60");
        ChunkKeepFilesCheckBox.IsChecked = SettingsManager.IsBoolSettingTrue("render_chunkKeepFiles");
        UpdateChunkSizeModeInputs();
    }

    private RenderSchedulingOptions GetRenderSchedulingOptions()
    {
        uint? defaultChunkFrames = SettingsManager.IsSettingExists("render_chunkFrames")
            ? (uint)Math.Max(1, SettingsManager.GetSettingAs("render_chunkFrames", 3600, 3600))
            : null;
        double defaultChunkSeconds = SettingsManager.GetSettingAs("render_chunkSeconds", 60d, 60d);
        if (defaultChunkSeconds <= 0 || double.IsNaN(defaultChunkSeconds) || double.IsInfinity(defaultChunkSeconds))
            defaultChunkSeconds = 60d;

        var options = new RenderSchedulingOptions(
            RenderSchedulingSettings.MaxParallelWorkers, RenderSchedulingSettings.AllowWorkerOversubscription,
            RenderSchedulingSettings.RenderAheadFrames, RenderSchedulingSettings.EnableThreadAffinity,
            RenderSchedulingSettings.WorkerCPUCoreIndexs, RenderSchedulingSettings.EnableMemoryBudget,
            RenderSchedulingSettings.MaxBufferedBytes, RenderSchedulingSettings.EnableGpuBufferPoolLimit,
            RenderSchedulingSettings.GpuBufferPoolMaxBytes,
            SettingsManager.IsBoolSettingTrueOrDefault("render_enableChunkRender", false),
            SettingsManager.GetSetting("render_chunkSizeMode", "frames"),
            defaultChunkFrames,
            defaultChunkSeconds,
            SettingsManager.IsBoolSettingTrueOrDefault("render_chunkResume", true),
            SettingsManager.IsBoolSettingTrue("render_chunkKeepFiles"));
        if (!OverrideScheduling.IsChecked) return options;

        var sl = SettingsManager.SettingLocalizedResources;
        var cores = (CoreAffinityOverrideEntry.Text ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (cores.Any(c => !int.TryParse(c, out var index) || index < 0))
            throw new ArgumentException(sl.Render_SchedulingInvalidValue(sl.Render_CoreAffinityOverride));

        bool enableChunkRender = EnableChunkRenderCheckBox.IsChecked;
        string chunkSizeMode = ChunkSizeModePicker.SelectedIndex == 1 ? "seconds" : "frames";

        return options with
        {
            MaxParallelWorkers = Math.Max(1, (int)Math.Round(MaxParallelThreadsCount.Value)),
            AllowWorkerOversubscription = AllowWorkerOversubscriptionCheckBox.IsChecked,
            RenderAheadFrames = (int)ReadSchedulingNumber(RenderAheadFramesEntry.Text, sl.Render_RenderAheadFrames, 0, int.MaxValue),
            EnableThreadAffinity = EnableThreadAffinityCheckBox.IsChecked,
            WorkerCPUCoreIndexs = cores.Select(int.Parse).Distinct().ToArray(),
            EnableMemoryBudget = EnableMemoryBudgetCheckBox.IsChecked,
            MaxBufferedBytes = EnableMemoryBudgetCheckBox.IsChecked
                ? ReadSchedulingNumber(MaxBufferedMiBEntry.Text, sl.Render_MaxBufferedMiB, 0, long.MaxValue / (1024 * 1024)) * 1024 * 1024
                : options.MaxBufferedBytes,
            EnableGpuBufferPoolLimit = EnableGpuBufferPoolLimitCheckBox.IsChecked,
            GpuBufferPoolMaxBytes = EnableGpuBufferPoolLimitCheckBox.IsChecked
                ? ReadSchedulingNumber(GpuBufferPoolMiBEntry.Text, sl.Render_GpuBufferPoolMiB, 1, long.MaxValue / (1024 * 1024)) * 1024 * 1024
                : options.GpuBufferPoolMaxBytes,
            EnableChunkRender = enableChunkRender,
            ChunkSizeMode = chunkSizeMode,
            ChunkFrames = enableChunkRender && chunkSizeMode == "frames"
                ? (uint)ReadSchedulingNumber(ChunkFramesEntry.Text, sl.Render_ChunkRender_Frames, 1, uint.MaxValue)
                : options.ChunkFrames,
            ChunkSeconds = enableChunkRender && chunkSizeMode == "seconds"
                ? ReadSchedulingPositiveDouble(ChunkSecondsEntry.Text, sl.Render_ChunkRender_Seconds)
                : options.ChunkSeconds,
            ChunkResume = ChunkResumeCheckBox.IsChecked,
            ChunkKeepFiles = enableChunkRender ? ChunkKeepFilesCheckBox.IsChecked : options.ChunkKeepFiles
        };
    }

    private void InitializeOutputTabs()
    {
        if (_outputTabsInitialized) return;
        _outputTabsInitialized = true;
        if (RenderOptionPanel.Parent is Microsoft.Maui.Controls.Layout parent)
            parent.Children.Remove(RenderOptionPanel);
        OutputTabs.TabItems.Clear();
        OutputTabs.TabItems.Add(new TabbedViewItem
        {
            Header = "主输出",
            Tag = "main",
            Content = RenderOptionPanel,
        });
        OutputTabs.SelectedIndex = 0;
        OutputTabs.IsTabBarVisible = false;
        OutputTabs.IsVisible = RenderOptionPanel.IsVisible;
    }

    private void RebuildOutputTabs()
    {
        if (!_outputTabsInitialized) InitializeOutputTabs();
        if (BindingContext is not RenderPageViewModel vm)
            return;
        while (OutputTabs.TabItems.Count > 1)
            OutputTabs.TabItems.RemoveAt(1);
        _renderOutputConfigs.Clear();
        if (_draft?.Clips is null)
        {
            OutputTabs.IsTabBarVisible = false;
            OutputTabs.IsVisible = RenderOptionPanel.IsVisible;
            return;
        }

        var groups = _draft.Clips
            .Where(RenderOutputClip.IsRenderOutput)
            .GroupBy(RenderOutputClip.GetOutputId)
            .OrderBy(group => group.Key)
            .ToArray();
        foreach (var group in groups)
        {
            var first = group.First();
            var settings = RenderOutputSettings.FromExtraData(first.MetaData);
            string name = string.IsNullOrWhiteSpace(settings.Name) ? first.Name : settings.Name;
            string resolution = settings.FollowMainOutput || settings.Width <= 0 || settings.Height <= 0
                ? vm.Resoultion
                : $"{settings.Width}x{settings.Height}";
            if (!vm.ExportOptions_Resolution.Contains(resolution, StringComparer.Ordinal))
                resolution = Localized.RenderPage_CustomOption;
            var config = new RenderOutputStreamConfig
            {
                OutputId = group.Key,
                Name = name,
                MarkerCount = group.Count(),
                FollowMainOutput = settings.FollowMainOutput,
                Resolution = resolution,
                Width = (settings.Width > 0 ? settings.Width : ParseDimension(vm.Width, 1920)).ToString(CultureInfo.InvariantCulture),
                Height = (settings.Height > 0 ? settings.Height : ParseDimension(vm.Height, 1080)).ToString(CultureInfo.InvariantCulture),
                BitDepth = vm.BitDepth,
                EncodingDisplay = vm.EncodingDisplay,
                CustomEncoding = vm.CustomEncoding,
                BitRateDisplay = vm.BitRateDisplay,
                CustomBitRateMbps = vm.CustomBitRateMbps,
                IncludeAudio = settings.IncludeAudio,
                OutputPath = settings.OutputPath,
            };
            _renderOutputConfigs.Add(config);
            OutputTabs.TabItems.Add(new TabbedViewItem
            {
                Header = name,
                Tag = group.Key.ToString("N"),
                Content = BuildSubOutputOptions(config, vm),
            });
        }

        OutputTabs.IsTabBarVisible = OutputTabs.TabItems.Count > 1;
        if (OutputTabs.SelectedIndex >= OutputTabs.TabItems.Count)
            OutputTabs.SelectedIndex = 0;
        OutputTabs.IsVisible = RenderOptionPanel.IsVisible;
    }

    private View BuildSubOutputOptions(RenderOutputStreamConfig config, RenderPageViewModel main)
    {
        var stack = new VerticalStackLayout { Spacing = 10, Padding = new Thickness(24, 12, 24, 12) };
        stack.Children.Add(new Label
        {
            Text = $"输出：{config.Name}（{config.MarkerCount} 个标记片段）",
            FontAttributes = FontAttributes.Bold,
        });
        stack.Children.Add(new Label
        {
            Text = "输出位置将在开始渲染时选择。此处只配置该子流的画面和编码参数。",
            FontSize = 12,
            TextColor = Colors.Gray,
        });

        var followSwitch = new Switch { IsToggled = config.FollowMainOutput };
        var resolutionPicker = new Picker
        {
            Title = "分辨率",
            ItemsSource = main.ExportOptions_Resolution,
            SelectedItem = config.Resolution,
        };
        var widthEntry = new Entry { Text = config.Width, Placeholder = "Width", Keyboard = Keyboard.Numeric };
        var heightEntry = new Entry { Text = config.Height, Placeholder = "Height", Keyboard = Keyboard.Numeric };
        var customResolutionRow = new HorizontalStackLayout
        {
            Spacing = 8,
            Children = { widthEntry, heightEntry },
        };
        void UpdateResolutionState()
        {
            bool custom = resolutionPicker.SelectedItem?.ToString() == Localized.RenderPage_CustomOption;
            bool enabled = !config.FollowMainOutput;
            resolutionPicker.IsEnabled = enabled;
            widthEntry.IsEnabled = enabled && custom;
            heightEntry.IsEnabled = enabled && custom;
            customResolutionRow.IsVisible = enabled && custom;
        }
        resolutionPicker.SelectedIndexChanged += (_, _) =>
        {
            config.Resolution = resolutionPicker.SelectedItem?.ToString() ?? Localized.RenderPage_CustomOption;
            if (config.Resolution != Localized.RenderPage_CustomOption)
            {
                var parts = config.Resolution.Split('x', 2, StringSplitOptions.TrimEntries);
                if (parts.Length == 2)
                {
                    config.Width = parts[0];
                    config.Height = parts[1];
                    widthEntry.Text = config.Width;
                    heightEntry.Text = config.Height;
                }
            }
            UpdateResolutionState();
        };
        widthEntry.TextChanged += (_, _) => config.Width = widthEntry.Text ?? string.Empty;
        heightEntry.TextChanged += (_, _) => config.Height = heightEntry.Text ?? string.Empty;
        followSwitch.Toggled += (_, _) => { config.FollowMainOutput = followSwitch.IsToggled; UpdateResolutionState(); };

        stack.Children.Add(new HorizontalStackLayout
        {
            Spacing = 8,
            Children = { new Label { Text = "跟随主输出分辨率", VerticalOptions = LayoutOptions.Center }, followSwitch },
        });
        stack.Children.Add(resolutionPicker);
        stack.Children.Add(customResolutionRow);
        UpdateResolutionState();

        var advancedStack = new VerticalStackLayout { Spacing = 8 };
        var bitDepthPicker = new Picker
        {
            Title = "像素位深",
            ItemsSource = main.ExportOptions_BitDepth,
            SelectedItem = config.BitDepth,
        };
        bitDepthPicker.SelectedIndexChanged += (_, _) => config.BitDepth = bitDepthPicker.SelectedItem?.ToString() ?? config.BitDepth;
        advancedStack.Children.Add(bitDepthPicker);

        var encodingPicker = new Picker
        {
            Title = "编码器",
            ItemsSource = main.ExportOptions_Encoding,
            SelectedItem = config.EncodingDisplay,
        };
        var customEncodingEntry = new Entry { Text = config.CustomEncoding, Placeholder = "libx264 / hevc_nvenc", IsVisible = false };
        customEncodingEntry.IsVisible = config.EncodingDisplay == Localized.RenderPage_CustomOption;
        encodingPicker.SelectedIndexChanged += (_, _) =>
        {
            config.EncodingDisplay = encodingPicker.SelectedItem?.ToString() ?? Localized._Default;
            bool custom = config.EncodingDisplay == Localized.RenderPage_CustomOption;
            customEncodingEntry.IsVisible = custom;
            encodingPicker.IsEnabled = true;
        };
        customEncodingEntry.TextChanged += (_, _) => config.CustomEncoding = customEncodingEntry.Text ?? string.Empty;
        advancedStack.Children.Add(encodingPicker);
        advancedStack.Children.Add(customEncodingEntry);

        var bitRatePicker = new Picker
        {
            Title = "码率",
            ItemsSource = main.ExportOptions_BitRate,
            SelectedItem = config.BitRateDisplay,
        };
        var customBitRateEntry = new Entry { Text = config.CustomBitRateMbps, Placeholder = "Mbps", Keyboard = Keyboard.Numeric, IsVisible = false };
        bitRatePicker.SelectedIndexChanged += (_, _) =>
        {
            config.BitRateDisplay = bitRatePicker.SelectedItem?.ToString() ?? Localized.RenderPage_BitRateAuto;
            customBitRateEntry.IsVisible = config.BitRateDisplay == Localized.RenderPage_CustomOption;
        };
        customBitRateEntry.TextChanged += (_, _) => config.CustomBitRateMbps = customBitRateEntry.Text ?? string.Empty;
        customBitRateEntry.IsVisible = config.BitRateDisplay == Localized.RenderPage_CustomOption;
        advancedStack.Children.Add(bitRatePicker);
        advancedStack.Children.Add(customBitRateEntry);

        var audioSwitch = new Switch { IsToggled = config.IncludeAudio };
        audioSwitch.Toggled += (_, _) => config.IncludeAudio = audioSwitch.IsToggled;
        advancedStack.Children.Add(new HorizontalStackLayout
        {
            Spacing = 8,
            Children = { new Label { Text = "包含音频", VerticalOptions = LayoutOptions.Center }, audioSwitch },
        });

        var advanced = new CommunityToolkit.Maui.Views.Expander
        {
            IsExpanded = false,
            Header = new Label
            {
                Text = "高级选项",
                FontAttributes = FontAttributes.Bold,
                FontSize = 16,
                Padding = new Thickness(0, 4),
            },
            Content = advancedStack,
        };
        stack.Children.Add(advanced);

        return new ScrollView { Content = stack };
    }

    private async Task<bool> ConfirmMultiOutputAsync()
    {
        if (_renderOutputConfigs.Count == 0 || _launchOptions?.OutputPath is not null) return true;
        return await DisplayAlertAsync("多输出",
            $"此项目包含 {_renderOutputConfigs.Count} 个额外输出。\n接下来会依次为主输出和每个子输出选择保存位置。",
            Localized._Confirm, Localized._Cancel);
    }

    private async Task<List<RenderOutputRequest>?> PickRenderOutputRequestsAsync(RenderPageViewModel vm, string mainExtension, bool remote = false)
    {
        if (_renderOutputConfigs.Count == 0) return [];

        var requests = new List<RenderOutputRequest>(_renderOutputConfigs.Count);
        foreach (var config in _renderOutputConfigs)
        {
            string extension = ResolveSubOutputExtension(config.EncodingDisplay == Localized._Default ? vm.Encoding : config.CustomEncoding, mainExtension);
            if (remote)
            {
                // Sub outputs are rendered on the server; keep them inside the uploaded project.
                var relative = $"cache/render/multiOutput/{RenderOutputSettings.SafeFileName(config.Name)}_{config.OutputId.ToString("N")[..8]}{extension}";
                var output = new RenderOutputRequest
                {
                    OutputId = config.OutputId,
                    Name = config.Name,
                    OutputPath = relative,
                    IncludeAudio = config.IncludeAudio,
                    FollowMainOutput = config.FollowMainOutput,
                    Width = ParseDimension(config.Width, 0),
                    Height = ParseDimension(config.Height, 0),
                    PixelFormat = PixelFormatForBitDepth(config.BitDepth),
                    Encoder = ResolveSubOutputEncoder(config, vm),
                    FrameRate = Math.Max(1, (int)Math.Round(double.Parse(vm.Framerate, CultureInfo.InvariantCulture))),
                };
                output.BitRate = ReadSubOutputBitRate(config, out long? remoteBitRate) ? remoteBitRate ?? 0 : throw new ArgumentException($"Invalid bit rate for output '{config.Name}'.");
                requests.Add(output);
                continue;
            }
            string path = config.OutputPath;
            if (_launchOptions?.OutputPath is null || string.IsNullOrWhiteSpace(path))
            {
                string defaultName = $"{RenderOutputSettings.SafeFileName(_project.ProjectName ?? "project")}_{RenderOutputSettings.SafeFileName(config.Name)}_{DateTime.Now:yyyyMMdd_HHmmss}{extension}";
#if WINDOWS
                if (_launchOptions?.OutputPath is null)
                {
                    path = await FileSystemService.PickASavePath(defaultName, MauiProgram.DataPath);
                    if (string.IsNullOrWhiteSpace(path)) return null;
                }
                if (string.IsNullOrWhiteSpace(path))
                    path = Path.Combine(RenderCacheDirectory, defaultName);
#else
                path = Path.Combine(RenderCacheDirectory, defaultName);
#endif
            }
            if (string.IsNullOrWhiteSpace(path)) return null;
            config.OutputPath = path;
            var request = new RenderOutputRequest
            {
                OutputId = config.OutputId,
                Name = config.Name,
                OutputPath = path,
                IncludeAudio = config.IncludeAudio,
                FollowMainOutput = config.FollowMainOutput,
                Width = ParseDimension(config.Width, 0),
                Height = ParseDimension(config.Height, 0),
                PixelFormat = PixelFormatForBitDepth(config.BitDepth),
                Encoder = ResolveSubOutputEncoder(config, vm),
                FrameRate = Math.Max(1, (int)Math.Round(double.Parse(vm.Framerate, CultureInfo.InvariantCulture))),
            };
            request.BitRate = ReadSubOutputBitRate(config, out long? bitRate) ? bitRate ?? 0 : throw new ArgumentException($"Invalid bit rate for output '{config.Name}'.");
            requests.Add(request);
        }
        return requests;
    }

    private string ResolveSubOutputEncoder(RenderOutputStreamConfig config, RenderPageViewModel main)
    {
        string requested = config.EncodingDisplay switch
        {
            var display when display == Localized._Default => main.Encoding,
            "H.264 (AVC)" => "h264",
            "H.265 (HEVC)" => "hevc",
            "AV1" => "av1",
            "VP9" => "libvpx-vp9",
            var display when display == Localized.RenderPage_CustomOption => config.CustomEncoding,
            _ => config.EncodingDisplay,
        };
        if (string.IsNullOrWhiteSpace(requested)) return ResolveEncoderOptions(main).Encoder;
        var available = GetAvailableVideoEncoders();
        bool preferHardware = SettingsManager.IsBoolSettingTrueOrDefault("codec_PreferredHWAccelEncoding", true);
        return ResolveRequestedEncoder(requested, available, preferHardware, ProjectUsesHDR).Encoder;
    }

    private static string ResolveSubOutputExtension(string encoder, string fallbackExtension)
    {
        if (encoder.Contains("ffv1", StringComparison.OrdinalIgnoreCase)) return ".mkv";
        if (encoder.Contains("prores", StringComparison.OrdinalIgnoreCase)) return ".mov";
        if (encoder.Contains("vp9", StringComparison.OrdinalIgnoreCase) || encoder.Contains("av1", StringComparison.OrdinalIgnoreCase)) return ".webm";
        return string.IsNullOrWhiteSpace(fallbackExtension) ? ".mp4" : fallbackExtension;
    }

    private static string PixelFormatForBitDepth(string bitDepth) => bitDepth switch
    {
        "8bit" => "AV_PIX_FMT_YUV420P",
        "10bit" => "AV_PIX_FMT_YUV420P10LE",
        "12bit" => "AV_PIX_FMT_YUV420P12LE",
        _ => "AV_PIX_FMT_GBRP16LE",
    };

    private static bool ReadSubOutputBitRate(RenderOutputStreamConfig config, out long? bitRate)
    {
        string mbps = config.BitRateDisplay == Localized.RenderPage_BitRateAuto ? string.Empty
            : config.BitRateDisplay == Localized.RenderPage_CustomOption ? config.CustomBitRateMbps
            : config.BitRateDisplay.Length > 5 ? config.BitRateDisplay[..^5] : config.BitRateDisplay;
        return RenderPageViewModel.TryParseVideoBitRate(mbps, out bitRate);
    }

    private void SetRenderOptionsVisible(bool visible)
    {
        RenderOptionPanel.IsVisible = visible;
        OutputTabs.IsVisible = visible;
    }

    private static long ReadSchedulingNumber(string? text, string name, long min, long max)
    {
        if (!long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) || value < min || value > max)
            throw new ArgumentException(SettingsManager.SettingLocalizedResources.Render_SchedulingInvalidValue(name));
        return value;
    }

    private static double ReadSchedulingPositiveDouble(string? text, string name)
    {
        if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) || value <= 0 || double.IsNaN(value) || double.IsInfinity(value))
            throw new ArgumentException(SettingsManager.SettingLocalizedResources.Render_SchedulingInvalidValue(name));
        return value;
    }

    private void InitializeLogTimer()
    {
        _logUpdateTimer = new System.Timers.Timer(800);
        _logUpdateTimer.Elapsed += async (s, e) => await FlushLogQueue();
        _logUpdateTimer.AutoReset = true;
    }

    private void InitializeLogPanel()
    {
        SetLogPanelVisible(false);

        _toggleLogToolbarItem = new ToolbarItem
        {
            Order = ToolbarItemOrder.Secondary
        };
        _toggleLogToolbarItem.Clicked += ToggleLogPanel_Clicked;
        ToolbarItems.Add(_toggleLogToolbarItem);
        UpdateLogPanelToggleText();
    }

    private void ToggleLogPanel_Clicked(object? sender, EventArgs e)
    {
        SetLogPanelVisible(!_isLogPanelVisible);
    }

    private void SetLogPanelVisible(bool visible)
    {
        _isLogPanelVisible = visible;
        LoggingBox.IsVisible = visible;
        LoggingBox.HeightRequest = visible ? -1 : 0;
        LoggingRowDefinition.Height = visible ? GridLength.Star : new GridLength(0);
        UpdateRenderLayoutForLogPanel();
        UpdateLogPanelToggleText();
        UpdateLogRefreshState();

        if (visible)
        {
            _ = FlushLogQueue();
        }
    }

    private void UpdateRenderLayoutForLogPanel()
    {
        if (!running)
        {
            PreviewRowDefinition.Height = RenderOptionPanel.IsVisible ? GridLength.Star : GridLength.Auto;
            ProgressRowDefinition.Height = RenderOptionPanel.IsVisible ? GridLength.Auto : GridLength.Star;
            PreviewLayout.VerticalOptions = LayoutOptions.Start;
            if (PreviewLayout.RowDefinitions.Count > 1)
            {
                PreviewLayout.RowDefinitions[1].Height = GridLength.Auto;
            }
            UpdatePreviewViewportSizing();
            return;
        }

        if (_isLogPanelVisible)
        {
            PreviewRowDefinition.Height = GridLength.Auto;
            ProgressRowDefinition.Height = GridLength.Star;
            PreviewLayout.VerticalOptions = LayoutOptions.Start;
            if (PreviewLayout.RowDefinitions.Count > 1)
            {
                PreviewLayout.RowDefinitions[1].Height = GridLength.Auto;
            }
        }
        else
        {
            PreviewRowDefinition.Height = GridLength.Star;
            ProgressRowDefinition.Height = GridLength.Auto;
            PreviewLayout.VerticalOptions = LayoutOptions.Fill;
            if (PreviewLayout.RowDefinitions.Count > 1)
            {
                PreviewLayout.RowDefinitions[1].Height = GridLength.Star;
            }
        }

        UpdatePreviewViewportSizing();
    }

    private void UpdatePreviewViewportSizing()
    {
        if (PreviewBorder is null || PreviewLayout is null)
        {
            return;
        }

        if (PreviewLayout.Width <= 0 || PreviewLayout.Height <= 0)
        {
            return;
        }

        var horizontalPadding = 64d;
        var availableWidth = Math.Max(0, PreviewLayout.Width - horizontalPadding);
        var availableHeight = Math.Max(0, PreviewLayout.Height - 48);

        if (availableWidth <= 0 || availableHeight <= 0)
        {
            return;
        }

        var heightRatio = _isLogPanelVisible ? 0.72d : 0.9d;
        var widthRatio = _isLogPanelVisible ? 0.88d : 0.96d;

        PreviewBorder.MaximumWidthRequest = availableWidth * widthRatio;
        PreviewBorder.MaximumHeightRequest = availableHeight * heightRatio;
        PreviewImage.MaximumWidthRequest = PreviewBorder.MaximumWidthRequest - 8;
        PreviewImage.MaximumHeightRequest = PreviewBorder.MaximumHeightRequest - 8;
    }

    private void UpdateLogPanelToggleText()
    {
        var text = _isLogPanelVisible ? Localized.RenderPage_HideLogs : Localized.RenderPage_ShowLogs;
        if (_toggleLogToolbarItem is not null)
        {
            _toggleLogToolbarItem.Text = text;
        }

        if (ToggleLogPanelButton is not null)
        {
            ToggleLogPanelButton.Text = text;
        }
    }

    private void UpdateLogRefreshState()
    {
        if (_logUpdateTimer is null)
        {
            return;
        }

        if (running && _isLogPanelVisible)
        {
            _logUpdateTimer.Start();
        }
        else
        {
            _logUpdateTimer.Stop();
        }
    }

    private void InitializeScreenSaverTimer()
    {
        _screenSaverTimer = new System.Timers.Timer(ScreenSaverTimeout);
        _screenSaverTimer.Elapsed += (s, e) => Dispatcher.Dispatch(() =>
        {
            ScreenSaverOverlay.IsVisible = true;
            ScreenSaverOverlay.InputTransparent = false;
            ScreenSaverOverlay.CascadeInputTransparent = false;
            StartMovingHint();
        });
        _screenSaverTimer.AutoReset = false;

        _moveHintTimer = new System.Timers.Timer(10000);
        _moveHintTimer.Elapsed += (s, e) => Dispatcher.Dispatch(MoveHintLabel);
        _moveHintTimer.AutoReset = true;
    }

    private void StopScreenSaverTimer()
    {
        _screenSaverTimer?.Stop();
        ScreenSaverOverlay.IsVisible = false;
        ScreenSaverOverlay.InputTransparent = true;
        ScreenSaverOverlay.CascadeInputTransparent = true;
        StopMovingHint();
    }

    private void StartMovingHint()
    {
        MoveHintLabel();
        _moveHintTimer?.Start();
    }

    private void StopMovingHint()
    {
        _moveHintTimer?.Stop();
        HintLabel.TranslationX = 0;
        HintLabel.TranslationY = 0;
    }

    private void MoveHintLabel()
    {
        if (ScreenSaverOverlay.Width <= 0 || ScreenSaverOverlay.Height <= 0) return;

        double rangeX = (ScreenSaverOverlay.Width - HintLabel.Width) / 2;
        double rangeY = (ScreenSaverOverlay.Height - HintLabel.Height) / 2;

        if (rangeX < 0) rangeX = 0;
        if (rangeY < 0) rangeY = 0;

        var rnd = Random.Shared;
        HintLabel.TranslationX = (rnd.NextDouble() * 2 - 1) * rangeX;
        HintLabel.TranslationY = (rnd.NextDouble() * 2 - 1) * rangeY;
    }

    private void ScreenSaverOverlay_Tapped(object sender, EventArgs e)
    {
        ScreenSaverOverlay.IsVisible = false;
        StopMovingHint();
        if (running)
        {
            _screenSaverTimer?.Stop();
            _screenSaverTimer?.Start();
        }
    }

    private async Task FlushLogQueue()
    {
        if (!_isLogPanelVisible || _logQueue.IsEmpty) return;
        await _logSemaphore.WaitAsync();
        try
        {
            var batch = new StringBuilder();
            int count = 0;
            const int maxBatchSize = 50; // ÿ����ദ�� 50 ����־

            while (count < maxBatchSize && _logQueue.TryDequeue(out var logEntry))
            {
                batch.AppendLine(logEntry);
                count++;
            }

            if (batch.Length > 0)
            {
                var batchText = batch.ToString();
                _logBuffer.Append(batchText);
                await Dispatcher.DispatchAsync(() =>
                {
                    LoggingBox.Text = _logBuffer.ToString();
                });
            }
        }
        finally
        {
            _logSemaphore.Release();
        }
    }


    protected override async void OnNavigatingFrom(NavigatingFromEventArgs e)
    {
        base.OnNavigatingFrom(e);
#if ANDROID
        if (e.DestinationPage is Platforms.Android.AndroidWorkerLaunchPage) return;
#endif
        if (RemoteSession is { } remote)
        {
            try { _cts.Cancel(); } catch (ObjectDisposedException) { }
            try { await remote.CloseAsync(); }
            catch (Exception ex) { Log(ex, "Close remote project after export", this); }
            return;
        }
        // The export page always returns to HomePage, which closes the project.
        // Tear down this project's render backend so the render process cannot
        // leak memory after the project is gone.
        _keepRenderInBackground = _activeRenderRpcJobId.HasValue && RenderRpcBootstrap.SupportsCliRenderProcess;
        if (!_keepRenderInBackground)
        {
            try { _cts.Cancel(); } catch { }
        }
        else
        {
            _renderDetached = true;
            RenderRpcBootstrap.DetachActiveCliRender();
        }
        if (!_keepRenderInBackground)
        {
            try { RenderRpcBootstrap.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
            catch (Exception ex) { Log(ex, "Dispose render backend", this); }
        }
        try { EditingRpcBootstrap.DisposeAsync(_workingPath).AsTask().GetAwaiter().GetResult(); }
        catch (Exception ex) { Log(ex, "Dispose editing backend", this); }
        try { ProjectPluginService.UnloadProjectPluginsAsync().GetAwaiter().GetResult(); }
        catch (Exception ex) { Log(ex, "Unload project plugins", this); }
        try { ProjectExternalSourceService.CloseAsync(_workingPath).GetAwaiter().GetResult(); }
        catch (Exception ex) { Log(ex, "Unload project external sources", this); }
    }

    protected override bool OnBackButtonPressed()
    {
        StopScreenSaverTimer();
        if (running) return true;
        Navigation.PopToRootAsync();
        return true;
    }

    private async void ContentPage_Loaded(object sender, EventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_workingPath))
        {
            await DisplayAlertAsync(Localized._Info, Localized.RenderPage_NoDraft, Localized._OK);
            return;
        }
        if (_cts.IsCancellationRequested || running) return;
        if (_renderJobToRestore is RenderJob job)
        {
            _renderJobToRestore = null;
            await RestoreRenderJobAsync(job);
            return;
        }
        try
        {
            if (RemoteSession is { } remote)
                await ProjectExternalSourceService.SelectRemoteAsync(this, remote, _workingPath, _cts.Token);
            else
                await ProjectExternalSourceService.SelectAsync(this, _workingPath);
            await InitializeRenderTargetsAsync();
            if (_launchOptions?.OutputPath is string outputPath && !_launchRenderStarted)
            {
                _launchRenderStarted = true;
                Log($"Starting automatic GUI render to '{outputPath}'.");
                await RenderProjectAsync();
            }
        }
        catch (Exception ex)
        {
            Log(ex, "Initialize render page", this);
            await DisplayAlertAsync(Localized._Error, ex.Message, Localized._OK);
        }
    }

    internal Task ShowAPopup(View content)
    {
        Popup.Content = content;
        PopupOverlay.IsVisible = true;
        PopupOverlay_SizeChanged(this, EventArgs.Empty);
        return Task.CompletedTask;
    }

    internal Task HidePopup()
    {
        PopupOverlay.IsVisible = false;
        Popup.Content = null;
        return Task.CompletedTask;
    }

    private void PopupOverlay_SizeChanged(object? sender, EventArgs e)
    {
        var width = PopupOverlay.Width > 0 ? PopupOverlay.Width : Width;
        var height = PopupOverlay.Height > 0 ? PopupOverlay.Height : Height;
        if (width > 0) Popup.WidthRequest = Math.Min(640, Math.Max(0, width - 40));
        if (height > 0) Popup.HeightRequest = Math.Min(600, Math.Max(0, height - 40));
    }

    #region rendering
    private async Task ReloadSavedTimelineAsync()
    {
        if (_isRemoteProject) return;
        var (draft, assets) = projectFrameCut.Editing.ProjectHistoryStore.ReadForRender(_workingPath, _project, DraftPage.DraftJSONOption);
        foreach (var clip in draft.Clips)
            DraftImportAndExportHelper.MigrateLegacyPlaceResizeToTargetRect(clip, _project);
        _draft = draft;
        _duration = Math.Max(draft.Duration, draft.AudioDuration);
        _projectAssets.Clear();
        foreach (var asset in assets)
            if (!string.IsNullOrWhiteSpace(asset.AssetId)) _projectAssets[asset.AssetId] = asset;
        RebuildOutputTabs();
        await RefreshRenderAssetsAsync(_cts.Token);
    }

    [DebuggerNonUserCode]
    void _WriteToLogBox(string s, string l)
    {
        if (!s.StartsWith("[Render]") && !s.StartsWith("[Preparer]"))
        {
            _logQueue.Enqueue($"[{l}] {s}");
        }
    }

    private async void StartRender_Clicked(object sender, EventArgs e)
        => await RenderProjectAsync();

    private async Task RenderProjectAsync()
    {
        if (running || _renderInProgress) return;
        if (BindingContext is not RenderPageViewModel options) return;
        if (!options.TryGetFinalVideoBitRate(out var finalBitRate))
        {
            await DisplayAlertAsync(Localized._Error, Localized.RenderPage_InvalidBitRate, Localized._OK);
            return;
        }
        if (_cts.IsCancellationRequested)
        {
            _cts.Dispose();
            _cts = new CancellationTokenSource();
        }
        cancelled = false;
        _lastAutomaticRenderStatus = null;
        _lastAutomaticRenderJob = null;
        _nextAutomaticRenderStatusTimestamp = 0;
        _renderInProgress = true;
        bool completed = false;
        try
        {
            if (_launchOptions?.OutputPath is string outputPath)
            {
                if (!_launchOptions.Overwrite && File.Exists(outputPath))
                    throw new IOException($"Output file already exists: '{outputPath}'. Use --overwrite=true to replace it.");
                Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
            }
            await ReloadSavedTimelineAsync();
            var cacheDir = RenderCacheDirectory;
            Directory.CreateDirectory(cacheDir);
            await PrepareUIForRender();

            if (BindingContext is RenderPageViewModel vm)
            {
                var encoderSelection = ResolveEncoderOptions(vm);
                var fmt = vm.BitDepth switch
                {
                    "8bit" => "AV_PIX_FMT_YUV420P",
                    "10bit" => "AV_PIX_FMT_YUV420P10LE",
                    "12bit" => "AV_PIX_FMT_YUV420P12LE",
                    _ => "AV_PIX_FMT_GBRP16LE"
                };
                var enc = encoderSelection.Encoder;
                var ext = encoderSelection.Extension;
                if (vm.UseAlphaBrightnessPackage) ext = ".mkv";
                if (vm.UseAlphaBrightnessPackage) fmt = "AV_PIX_FMT_YUV420P10LE";

                running = true;
                Log($"Output options:\r\n{vm.BuildSummary()}\r\nEncoder: {enc}\r\nHardware acceleration: {encoderSelection.UseHardwareAcceleration}");
                string vidOutputPath = Path.Combine(cacheDir, $"{_project.ProjectName}_{DateTime.Now:yyyyMMdd_HHmmss}{ext}");
                string audOutputPath = Path.Combine(cacheDir, $"{_project.ProjectName}_{DateTime.Now:yyyyMMdd_HHmmss}.wav");
                string compOutputPath = Path.Combine(cacheDir, $"{_project.ProjectName}_{DateTime.Now:yyyyMMdd_HHmmss}.composed{ext}");
                await ApplyRemoteRenderModeAsync(_cts.Token);
                if (_remoteRenderTarget is { } remoteTarget)
                {
                    var remoteOutputs = await PickRenderOutputRequestsAsync(vm, ext, remote: true);
                    if (remoteOutputs is null) return;
                    var artifact = await RenderProjectOnRemoteTargetAsync(remoteTarget, vm, enc, ext, fmt, remoteOutputs, _cts.Token,
                        _isRemoteProject ? RemoteSession : null);
                    completed = artifact is not null;
                    return;
                }
                if (!await ConfirmMultiOutputAsync()) return;
#if WINDOWS
                var resultPath = _launchOptions?.OutputPath
                    ?? await FileSystemService.PickASavePath($"{_project.ProjectName}_{DateTime.Now:yyyyMMdd_HHmmss}{ext}", MauiProgram.DataPath);
                if (string.IsNullOrWhiteSpace(resultPath)) return;
#else
                string resultPath = _launchOptions?.OutputPath ?? compOutputPath;
#endif
                if (_cts.IsCancellationRequested) return;
                var renderOutputRequests = await PickRenderOutputRequestsAsync(vm, ext);
                if (renderOutputRequests is null) return;

                var mtdDict = new Dictionary<string, string>
                {
                    { "title", _project.ProjectName ?? "Project" },
                    { "author", $"projectFrameCut user - {SettingsManager.GetSetting("UserName", "User")}" },
                    { "artist", $"projectFrameCut user - {SettingsManager.GetSetting("UserName", "User")}" },
                    { "language", new CultureInfo(Localized._LocaleId_).ThreeLetterISOLanguageName },
                    { "year", DateTime.Now.Year.ToString() },
                    { "encoder", $"{MauiProgram.AssemblyName} v{Assembly.GetExecutingAssembly().GetName().Version} ({MauiProgram.ProgramConfig}@{MauiProgram.ProgramCommit})" },
                    { "copyright", $"Made by {Localized.AppBrand}" }
                };

                if (RemoteSession is { } remote)
                {
                    await RenderProjectViaSessionAsync(remote, vm, Path.GetFileName(resultPath), resultPath, enc, fmt, includeAudio: true,
                        renderOutputRequests, keepOnServer: false, _cts.Token);
                    if (finalBitRate is long remoteBitRate)
                    {
                        SetSubProg("FinalEncoding");
                        await Task.Run(() => VideoResizer.ReencodeToBitRate(resultPath, resultPath, enc, remoteBitRate, _cts.Token), _cts.Token);
                    }
                    completed = true;
                    if (_launchOptions?.OutputPath is not null) return;
#if ANDROID
                    await MediaStoreSaver.SaveMediaFileAsync(resultPath, Path.GetFileName(resultPath), "video/mp4",
                        subFolder: Localized.AppBrand, mediaType: MediaStoreSaver.MediaType.Video);
#elif WINDOWS
                    await FileSystemService.ShowFileInFolderAsync(resultPath);
#endif
                    return;
                }

                if (!vm.UseAlphaBrightnessPackage && RenderRpcBootstrap.SupportsCliRenderProcess && !string.IsNullOrWhiteSpace(_workingPath))
                {
                    var detached = await RenderProjectViaCliAsync(vm, resultPath, enc, fmt, encoderSelection.UseHardwareAcceleration,
                        finalVideoBitRate: finalBitRate, outputs: renderOutputRequests);
                    if (detached) return;
                    if (new FileInfo(resultPath).Length == 0) throw new InvalidDataException("The renderer produced an empty output file.");
                    completed = true;
                    if (_launchOptions?.OutputPath is not null) return;
#if ANDROID
                    var savedPath = await MediaStoreSaver.SaveMediaFileAsync(resultPath, Path.GetFileName(resultPath), "video/mp4", subFolder: Localized.AppBrand, mediaType: MediaStoreSaver.MediaType.Video);
                    if (!string.IsNullOrWhiteSpace(savedPath) && !SettingsManager.IsBoolSettingTrue("DeveloperMode"))
                    {
                        try { File.Delete(resultPath); } catch { }
                    }
#elif WINDOWS
                    await FileSystemService.ShowFileInFolderAsync(resultPath);
#endif
                    return;
                }

                try
                {
                    await ComposeAudio(vm, audOutputPath);

                }
                catch (Exception ex)
                {

                    Log(ex, "compose audio", this);
                    if (cancelled) return;
                    await DisplayAlertAsync(Localized._Error, Localized.RenderPage_Fail(ex), Localized._OK);
                    if (Debugger.IsAttached && await DisplayAlertAsync(Localized._Info, "Throw?", Localized._OK, Localized._Cancel)) throw;
                    return;
                }
                if (_cts.IsCancellationRequested) return;

                try
                {
                    await DoCompute(vm, vidOutputPath, mtdDict, audOutputPath, outputs: renderOutputRequests);
                }
                catch (Exception ex)
                {
                    Log(ex, "render frames", this);
                    if (cancelled) return;
                    await DisplayAlertAsync(Localized._Error, Localized.RenderPage_Fail(ex), Localized._OK);
                    if (Debugger.IsAttached && await DisplayAlertAsync(Localized._Info, "Throw?", Localized._OK, Localized._Cancel)) throw;
                    return;
                }

                if (_cts.IsCancellationRequested) return;

                double targetFps = double.Parse(vm.Framerate);
                if (!vm.UseAlphaBrightnessPackage && Math.Abs(targetFps - Math.Round(targetFps)) > 0.001)
                {
                    Log($"Resampling video from {(int)Math.Round(targetFps)} to {targetFps}...");
                    SetSubProg("Resample");
#if WINDOWS
                    var tempVid = vidOutputPath + ".temp" + ext;
                    if (File.Exists(vidOutputPath))
                    {
                        File.Move(vidOutputPath, tempVid);
                        await Task.Run(async () =>
                        {
                            string args = $"-i \"{tempVid}\" -r {targetFps} -c:v {enc} -crf 18 -preset fast \"{vidOutputPath}\"";
                            if (enc == "ffv1") args = $"-i \"{tempVid}\" -r {targetFps} -c:v ffv1 \"{vidOutputPath}\"";

                            await ffmpeg.Run(args);
                        }, _cts.Token);
                        File.Delete(tempVid);
                    }
#endif
                }


                if (_cts.IsCancellationRequested) return;
                SetSubProg("FinalEncoding");

                await Task.Run(() =>
                {
                    if (vm.UseAlphaBrightnessPackage)
                    {
                        if (finalBitRate is long bitRate)
                            VideoResizer.ReencodeToBitRate(vidOutputPath, resultPath, enc, bitRate, _cts.Token);
                        else
                            File.Move(vidOutputPath, resultPath, true);
                    }
                    else
                    {
                        VideoAudioMuxer.MuxFromFiles(vidOutputPath, audOutputPath, resultPath, true, mtdDict,
                            finalBitRate, enc, _cts.Token);
                    }
                    if (!SettingsManager.IsBoolSettingTrue("DeveloperMode"))
                    {
                        try
                        {
                            if (!vm.UseAlphaBrightnessPackage || finalBitRate.HasValue) File.Delete(vidOutputPath);
                            File.Delete(audOutputPath);
                        }
                        catch { }
                    }
                });
                if (new FileInfo(resultPath).Length == 0) throw new InvalidDataException("The renderer produced an empty output file.");
                completed = true;
                if (_launchOptions?.OutputPath is not null) return;

                try
                {
#if ANDROID
                    var path = await MediaStoreSaver.SaveMediaFileAsync(resultPath, $"{_project.ProjectName}_{DateTime.Now:yyyyMMdd_HHmmss}{ext}", ext switch { ".mp4" => "video/mp4", ".mov" => "video/quicktime", ".mkv" => "video/x-matroska", _ => "video/mp4" }, subFolder: Localized.AppBrand, mediaType: MediaStoreSaver.MediaType.Video);
                    if (!string.IsNullOrWhiteSpace(path) && !SettingsManager.IsBoolSettingTrue("DeveloperMode"))
                    {
                        try
                        {
                            File.Delete(resultPath);
                        }
                        catch { }
                    }
#else
                    //await Task.Run(() => File.Move(compOutputPath, resultPath));

#endif
#if WINDOWS
                    await FileSystemService.ShowFileInFolderAsync(resultPath);
#endif


                }
                catch (Exception ex)
                {
                    Log(ex, "save media", this);
                }


            }
        }
        catch (Exception ex)
        {
            Log(ex, "render", this);
            if (cancelled) return;
            await DisplayAlertAsync(Localized._Error, Localized.RenderPage_Fail(ex), Localized._OK);
            if (Debugger.IsAttached && await DisplayAlertAsync(Localized._Info, "Throw?", Localized._OK, Localized._Cancel)) throw;
            return;
        }
        finally
        {
            _renderInProgress = false;
            if (_renderDetached)
                CleanupUIAfterDetach();
            else
                await CleanupUIForRenderDone(completed, exitAfterRender: _launchOptions?.OutputPath is not null);
            _backgroundRenderRequested = false;
        }

    }

    private async Task<bool> RenderProjectViaCliAsync(RenderPageViewModel vm, string resultPath, string encoder, string pixelFormat,
        bool useHardwareAcceleration, bool writeToVoid = false, long? finalVideoBitRate = null,
        IReadOnlyList<RenderOutputRequest>? outputs = null)
    {
        SetSubProg("PrepareDraft");
        _currentCliRenderStage = string.Empty;
        var chunkOptions = GetConfiguredChunkRenderOptions((int)Math.Round(double.Parse(vm.Framerate, CultureInfo.InvariantCulture)), _renderSchedulingOptions);
        _activeCliPreviewPath = Path.Combine(RenderCacheDirectory, $"render-preview-{Guid.NewGuid():N}");
        _activeCliPreviewStateToken = null;
        _cliStatusRequestTimedOut = false;
        var options = new CliRenderProcessOptions
        {
            ProjectRoot = _workingPath,
            CacheRoot = ProjectCachePaths.Initialize(_workingPath, _project.ProjectName),
            AllowedExternalSources = ProjectExternalSourceService.GetApprovals(_workingPath),
            ProjectName = _project.ProjectName ?? Path.GetFileName(_workingPath),
            OutputPath = resultPath,
            UserDataRoot = MauiProgram.DataPath,
            FFmpegLibraryPath = FFmpeg.AutoGen.ffmpeg.RootPath,
            Width = int.Parse(vm.Width),
            Height = int.Parse(vm.Height),
            FrameRate = (int)Math.Round(double.Parse(vm.Framerate)),
            Encoder = encoder,
            FinalVideoBitRate = finalVideoBitRate,
            Outputs = outputs?.ToList() ?? [],
            PixelFormat = pixelFormat,
            MaxParallelThreads = _renderSchedulingOptions.MaxParallelWorkers,
            AllowWorkerOversubscription = _renderSchedulingOptions.AllowWorkerOversubscription,
            RenderAheadFrames = _renderSchedulingOptions.RenderAheadFrames,
            EnableMemoryBudget = _renderSchedulingOptions.EnableMemoryBudget,
            MaxBufferedBytes = _renderSchedulingOptions.MaxBufferedBytes,
            EnableGpuBufferPoolLimit = _renderSchedulingOptions.EnableGpuBufferPoolLimit,
            GpuBufferPoolMaxBytes = _renderSchedulingOptions.GpuBufferPoolMaxBytes,
            GcOption = int.TryParse(SettingsManager.GetSetting("render_GCOption", "0"), out var gcOption) ? gcOption : 0,
            EnableThreadAffinity = _renderSchedulingOptions.EnableThreadAffinity,
            WorkerCPUCoreIndexs = _renderSchedulingOptions.WorkerCPUCoreIndexs,
            ReuseDynamicPreviewCache = SettingsManager.IsBoolSettingTrueOrDefault("render_reuseDynamicPreviewCache", false),
            EnableDeferredComposition = vm.IncrementalRendering,
            RenderSkippedFrames = vm.RenderSkippedFrames,
            ChunkRender = chunkOptions.Enabled && !writeToVoid,
            ChunkFrames = chunkOptions.ChunkFrames,
            ChunkSeconds = chunkOptions.ChunkSeconds,
            ChunkResume = chunkOptions.Resume,
            ChunkKeepFiles = chunkOptions.KeepChunkFiles,
            Background = _backgroundRenderRequested,
            TempPath = RenderCacheDirectory,
            PreviewPath = _activeCliPreviewPath,
            UseHwAccelDecoder = SettingsManager.IsBoolSettingTrueOrDefault("codec_PreferredHWAccelDecoding", true),
            UseHwAccelEncoder = useHardwareAcceleration,
            WriteToVoid = writeToVoid,
            DumpDiagData = SettingsManager.IsBoolSettingTrue("render_DumpDiagData"),
            DiagReportPath = SettingsManager.IsBoolSettingTrue("render_DumpDiagData")
                ? RenderDiagnostics.GetDefaultRoot(MauiProgram.DataPath)
                : null
        };
#if ANDROID
        var token = _cts.Token;
        var jobId = await Task.Run(() => RenderRpcBootstrap.StartCliRender(options, token), token);
#else
        var jobId = RenderRpcBootstrap.StartCliRender(options);
#endif
        _activeRenderRpcJobId = jobId;
        SetSubProg("Render");

        var job = await TryGetCliRenderJobStatusAsync(jobId, _cts.Token)
            ?? new RenderJob { JobId = jobId, State = RenderJobState.Queued };
        if (_backgroundRenderRequested)
        {
            _keepRenderInBackground = true;
            _renderDetached = true;
            await Navigation.PopToRootAsync();
            return true;
        }

        try
        {
            while (job.State is RenderJobState.Queued or RenderJobState.Running)
            {
                _cts.Token.ThrowIfCancellationRequested();
                await ApplyRenderJobStatusAsync(job);
                await RefreshCliPreviewAsync();
                await Task.Delay(500, _cts.Token);
                job = await TryGetCliRenderJobStatusAsync(job.JobId, _cts.Token) ?? job;
            }

            await ApplyRenderJobStatusAsync(job);
            if (job.State == RenderJobState.Canceled) throw new OperationCanceledException(_cts.Token);
            if (job.State != RenderJobState.Completed)
            {
                if (job.Error is not null) job.Error.ThrowAsException();
                throw new InvalidOperationException($"Render job ended in state {job.State}.");
            }
            if (!writeToVoid && !File.Exists(resultPath))
                throw new FileNotFoundException("The CLI renderer completed without producing the requested output file.", resultPath);
            await SubProgress.ProgressTo(1, 100, Easing.Linear);
            try { await RenderRpcBootstrap.Client.CloseProjectAsync(Guid.Empty); } catch { }
            return false;
        }
        catch (OperationCanceledException)
        {
            if (!_keepRenderInBackground)
            {
                try { await RenderRpcBootstrap.Client.CancelJobAsync(job.JobId); } catch { }
            }
            throw;
        }
        finally
        {
            if (!_keepRenderInBackground) _activeRenderRpcJobId = null;
            if (!_keepRenderInBackground && _activeCliPreviewPath is string previewPath)
            {
                foreach (var path in new[]
                {
                    VideoBuilder.GetPreviewStatePath(previewPath),
                    VideoBuilder.GetPreviewSlotPath(previewPath, 'A'),
                    VideoBuilder.GetPreviewSlotPath(previewPath, 'B'),
                    VideoBuilder.GetPreviewSlotPath(previewPath, 'A') + ".tmp",
                    VideoBuilder.GetPreviewSlotPath(previewPath, 'B') + ".tmp",
                    VideoBuilder.GetPreviewStatePath(previewPath) + ".tmp"
                })
                {
                    try { File.Delete(path); } catch { }
                }
                _activeCliPreviewPath = null;
            }
        }
    }

    private async Task RefreshCliPreviewAsync()
    {
        var path = _activeCliPreviewPath;
        if (string.IsNullOrWhiteSpace(path)) return;

        var statePath = VideoBuilder.GetPreviewStatePath(path);
        var stateToken = VideoBuilder.ReadPreviewStateToken(statePath);
        if (stateToken.Length == 0 || stateToken == _activeCliPreviewStateToken) return;
        var slot = stateToken[0];

        var slotPath = VideoBuilder.GetPreviewSlotPath(path, slot);
        if (!File.Exists(slotPath)) return;

        byte[] bytes;
        try
        {
            await using var stream = new FileStream(slotPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var buffer = new MemoryStream();
            await stream.CopyToAsync(buffer);
            bytes = buffer.ToArray();
        }
        catch (IOException) { return; }
        catch (UnauthorizedAccessException) { return; }

        _activeCliPreviewStateToken = stateToken;
        await Dispatcher.DispatchAsync(() =>
            PreviewImage.Source = ImageSource.FromStream(() => new MemoryStream(bytes)));
    }

    private async Task<RenderJob?> TryGetCliRenderJobStatusAsync(Guid jobId, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            var statusTask = RenderRpcBootstrap.Client.GetJobStatusAsync(jobId, timeout.Token).AsTask();
            while (!statusTask.IsCompleted)
            {
                await Task.WhenAny(statusTask, Task.Delay(250, timeout.Token));
                if (!statusTask.IsCompleted) await RefreshCliPreviewAsync();
            }
            var job = await statusTask;
            if (_cliStatusRequestTimedOut)
            {
                _cliStatusRequestTimedOut = false;
                Log("Render RPC status polling recovered.");
            }
            return job;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            if (!_cliStatusRequestTimedOut)
            {
                _cliStatusRequestTimedOut = true;
                Log("Render RPC status polling timed out; preview refresh and polling will continue.", "warn");
            }
            return null;
        }
    }

    private async Task RestoreRenderJobAsync(RenderJob job)
    {
        try
        {
            _activeCliPreviewPath = RenderRpcBootstrap.ActiveCliPreviewPath;
            _activeCliPreviewStateToken = null;
            _cliStatusRequestTimedOut = false;
            _activeRenderRpcJobId = job.JobId;
            _currentCliRenderStage = string.Empty;
            _backgroundRenderRequested = job.Background;
            _keepRenderInBackground = job.Background && job.State is (RenderJobState.Queued or RenderJobState.Running);
            await PrepareUIForRender();
            SetSubProg("Render");
            await RefreshCliPreviewAsync();
            await ApplyRenderJobStatusAsync(job);
            if (job.State is RenderJobState.Queued or RenderJobState.Running)
                await WaitForRenderJobAsync(job);
            else
            {
                try { await RenderRpcBootstrap.Client.CloseProjectAsync(Guid.Empty); } catch { }
                _activeRenderRpcJobId = null;
                await CleanupUIForRenderDone(job.State == RenderJobState.Completed);
            }
        }
        catch (Exception ex)
        {
            ReleaseRenderSleepRequest();
            Log(ex, "Restore render job", this);
        }
    }

    private void CleanupUIAfterDetach()
    {
        ReleaseRenderSleepRequest();
        _logUpdateTimer?.Stop();
        _screenSaverTimer?.Stop();
        StopScreenSaverTimer();
        MyLoggerExtensions.OnLog -= _WriteToLogBox;
        running = false;
    }

    private async Task WaitForRenderJobAsync(RenderJob job)
    {
        while (job.State is RenderJobState.Queued or RenderJobState.Running)
        {
            await Task.Delay(250, _cts.Token);
            await RefreshCliPreviewAsync();
            job = await TryGetCliRenderJobStatusAsync(job.JobId, _cts.Token) ?? job;
            await ApplyRenderJobStatusAsync(job);
        }
        try { await RenderRpcBootstrap.Client.CloseProjectAsync(Guid.Empty); } catch { }
        _activeRenderRpcJobId = null;
        await CleanupUIForRenderDone(job.State == RenderJobState.Completed);
    }

    private async Task ApplyRenderJobStatusAsync(RenderJob job)
    {
        WriteAutomaticRenderStatus(job);
        await Dispatcher.DispatchAsync(async () =>
        {
            if (UpdateHashPreparationProgress(job.HashPreparationCompleted,
                job.State is RenderJobState.Queued or RenderJobState.Running ? job.HashPreparationTotal : 0)) return;
            ApplyCliRenderStage(job);
            await SubProgress.ProgressTo(Math.Clamp(job.Progress, 0, 1), 100, Easing.Linear);
            var eta = TimeSpan.FromTicks(Math.Max(0, job.EstimatedRemainingTicks));
            var fpsText = job.CurrentFps > 0 ? $", {job.CurrentFps:N2} FPS" : string.Empty;
            SubProgLabel.Text = $"{_currentSubProgText} ({job.Progress:P1}, ETA {FormatRenderEta(eta)}{fpsText})";
            if (job.State == RenderJobState.Failed && job.Error is not null)
                LoggingBox.Text = job.Error.Message;
        });
    }

    private void WriteAutomaticRenderStatus(RenderJob job)
    {
        if (_launchOptions?.OutputPath is null) return;
        lock (_automaticRenderStatusGate)
        {
            var now = Stopwatch.GetTimestamp();
            if (job.State == RenderJobState.Running && job.Progress < 1
                && _lastAutomaticRenderJob is { } last && last.State == job.State && last.Stage == job.Stage
                && now < _nextAutomaticRenderStatusTimestamp) return;
            var status = FormattableString.Invariant(
                $"[RenderStatus] state={job.State} stage={job.Stage} progress={Math.Clamp(job.Progress, 0, 1) * 100:F2}% fps={job.CurrentFps:F2} frame={job.CompletedFrames}/{job.TotalFrames} eta={FormatRenderEta(TimeSpan.FromTicks(Math.Max(0, job.EstimatedRemainingTicks)))}");
            if (job.HashPreparationTotal > 0)
                status += FormattableString.Invariant($" hash={job.HashPreparationCompleted}/{job.HashPreparationTotal}");
            if (status == _lastAutomaticRenderStatus) return;
            Console.Error.WriteLine(status);
            _lastAutomaticRenderStatus = status;
            _lastAutomaticRenderJob = job;
            _nextAutomaticRenderStatusTimestamp = now + Stopwatch.Frequency / 4;
        }
    }

    private static string FormatRenderEta(TimeSpan eta)
        => $"{eta.Ticks / TimeSpan.TicksPerHour:00}:{eta.Minutes:00}:{eta.Seconds:00}";

    private async void RenderToVoidButton_Clicked(object sender, EventArgs e)
    {
        try
        {
            await ReloadSavedTimelineAsync();
            await PrepareUIForRender();

            if (BindingContext is RenderPageViewModel vm)
            {
                running = true;

                if (RenderRpcBootstrap.SupportsCliRenderProcess && !string.IsNullOrWhiteSpace(_workingPath))
                {
                    var encoderSelection = ResolveEncoderOptions(vm);
                    var fmt = vm.BitDepth switch
                    {
                        "8bit" => "AV_PIX_FMT_YUV420P",
                        "10bit" => "AV_PIX_FMT_YUV420P10LE",
                        "12bit" => "AV_PIX_FMT_YUV420P12LE",
                        _ => "AV_PIX_FMT_GBRP16LE"
                    };
                    var voidOutputPath = Path.Combine(RenderCacheDirectory, $"render-void-{Guid.NewGuid():N}.tmp");
                    await RenderProjectViaCliAsync(vm, voidOutputPath, encoderSelection.Encoder, fmt, encoderSelection.UseHardwareAcceleration, writeToVoid: true);
                    return;
                }

                try
                {
                    await DoCompute(vm, "", null!, null, "blank");
                }
                catch (Exception ex)
                {
                    Log(ex, "render frames", this);
                    await DisplayAlertAsync(Localized._Error, Localized.RenderPage_Fail(ex), Localized._OK);
                    if (Debugger.IsAttached && await DisplayAlertAsync(Localized._Info, "Throw?", Localized._OK, Localized._Cancel)) throw;
                    return;
                }

            }
        }
        catch (Exception ex)
        {
            Log(ex, "render", this);
            await DisplayAlertAsync(Localized._Error, Localized.RenderPage_Fail(ex), Localized._OK);
            if (Debugger.IsAttached && await DisplayAlertAsync(Localized._Info, "Throw?", Localized._OK, Localized._Cancel)) throw;
            return;
        }
        finally
        {
            await CleanupUIForRenderDone();
        }

    }

    private async void RenderNoWritingButton_Clicked(object sender, EventArgs e)
    {
        try
        {
            await ReloadSavedTimelineAsync();
            await PrepareUIForRender();

            if (BindingContext is RenderPageViewModel vm)
            {
                running = true;

                try
                {
                    await DoCompute(vm, "", null!, null, "null");
                }
                catch (Exception ex)
                {
                    Log(ex, "render frames", this);
                    await DisplayAlertAsync(Localized._Error, Localized.RenderPage_Fail(ex), Localized._OK);
                    if (Debugger.IsAttached && await DisplayAlertAsync(Localized._Info, "Throw?", Localized._OK, Localized._Cancel)) throw;
                    return;
                }

            }
        }
        catch (Exception ex)
        {
            Log(ex, "render", this);
            await DisplayAlertAsync(Localized._Error, Localized.RenderPage_Fail(ex), Localized._OK);
            if (Debugger.IsAttached && await DisplayAlertAsync(Localized._Info, "Throw?", Localized._OK, Localized._Cancel)) throw;
            return;
        }
        finally
        {
            await CleanupUIForRenderDone();
        }
    }

    private sealed record EncoderSelection(string Encoder, bool UseHardwareAcceleration, string Extension);

    private const long FourKPixelCount = 3840L * 2160;

    private EncoderSelection ResolveEncoderOptions(RenderPageViewModel vm)
    {
        var width = ParseDimension(vm.Width, 3840);
        var height = ParseDimension(vm.Height, 2160);
        var hdr = vm.HDREnabled || (_project is not null && ProjectUsesHDR);
        var preferHardware = SettingsManager.IsBoolSettingTrueOrDefault("codec_PreferredHWAccelEncoding", true)
            && (hdr || (!OperatingSystem.IsAndroid() && !OperatingSystem.IsIOS()));
        var available = GetAvailableVideoEncoders();

        if (!string.IsNullOrWhiteSpace(vm.Encoding))
        {
            var requested = ResolveRequestedEncoder(vm.Encoding, available, preferHardware, hdr);
            return CreateEncoderSelection(requested.Encoder, requested.UseHardwareAcceleration);
        }

        string[] families = hdr || vm.BitDepth != "8bit"
            ? ["hevc", "av1", "h264"]
            : (long)width * height >= FourKPixelCount
                ? ["av1", "hevc", "h264"]
                : ["h264", "hevc", "av1"];

        foreach (var family in families)
        {
            if (preferHardware && FindHardwareEncoder(family, available, hdr) is string hardwareEncoder)
                return CreateEncoderSelection(hardwareEncoder, true);
            if (FindSoftwareEncoder(family, available) is string softwareEncoder)
                return CreateEncoderSelection(softwareEncoder, false);
        }

        var fallback = available
            .Where(c => !IsHardwareEncoder(c) && !c.Equals("wrapped_avframe", StringComparison.OrdinalIgnoreCase))
            .OrderBy(c => c switch
            {
                "mpeg4" => 0,
                "vp9" or "libvpx-vp9" => 1,
                "ffv1" => 2,
                _ => 3
            })
            .FirstOrDefault()
            ?? (hdr || vm.BitDepth != "8bit" ? "libx265" : "libx264");
        return CreateEncoderSelection(fallback, false);
    }

    private static (string Encoder, bool UseHardwareAcceleration) ResolveRequestedEncoder(
        string requested,
        HashSet<string> available,
        bool preferHardware,
        bool hdr)
    {
        requested = requested.Trim();
        var family = GetCodecFamily(requested);
        if (family is not null && requested is not "libx264" and not "libx265")
        {
            if (preferHardware && FindHardwareEncoder(family, available, hdr) is string hardwareEncoder)
                return (hardwareEncoder, true);
            if (FindSoftwareEncoder(family, available) is string softwareEncoder)
                return (softwareEncoder, false);
        }

        if (available.Contains(requested) || available.Count == 0)
            return (requested, IsHardwareEncoder(requested) && (!hdr || HDRVideoWriterFP16.CanUseHardwareHdrEncoder(requested)));

        return (requested, IsHardwareEncoder(requested) && (!hdr || HDRVideoWriterFP16.CanUseHardwareHdrEncoder(requested)));
    }

    private static HashSet<string> GetAvailableVideoEncoders()
    {
        try
        {
            return FFmpegHelper.CodecUtils
                .GetCodecsByType(AVMediaType.AVMEDIA_TYPE_VIDEO, true)
                .Select(c => c.Name)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
        }
        catch
        {
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }
    }

    private static string? FindSoftwareEncoder(string family, HashSet<string> available)
    {
        string[] candidates = family switch
        {
            "h264" => ["libx264", "h264"],
            "hevc" => ["libx265", "hevc", "h265"],
            "av1" => ["libaom-av1", "libsvtav1", "svtav1", "librav1e", "rav1e", "av1"],
            _ => []
        };
        return candidates.FirstOrDefault(available.Contains);
    }

    private static string? FindHardwareEncoder(string family, HashSet<string> available, bool requireHdr)
    {
        string[] roots = family == "hevc" ? ["hevc", "h265"] : [family];
        var suffixes = GetHardwareEncoderSuffixes();
        foreach (var root in roots)
        {
            foreach (var suffix in suffixes)
            {
                var candidate = root + suffix;
                if (available.Contains(candidate) && (!requireHdr || HDRVideoWriterFP16.CanUseHardwareHdrEncoder(candidate))) return candidate;
            }
        }
        return available.FirstOrDefault(c => IsHardwareEncoder(c)
            && GetCodecFamily(c) == family
            && (!requireHdr || HDRVideoWriterFP16.CanUseHardwareHdrEncoder(c)));
    }

    private static string[] GetHardwareEncoderSuffixes()
    {
        if (OperatingSystem.IsMacCatalyst() || OperatingSystem.IsMacOS()) return ["_videotoolbox"];
        if (OperatingSystem.IsWindows()) return ["_nvenc", "_amf", "_qsv", "_vaapi", "_videotoolbox", "_mediacodec", "_mf"];
        return ["_vaapi", "_nvenc", "_qsv", "_amf", "_videotoolbox", "_mediacodec", "_mf"];
    }

    private static string? GetCodecFamily(string codec)
    {
        var name = codec.Trim().ToLowerInvariant();
        if (name is "h264" or "avc" or "avc1" or "x264" or "libx264" || name.StartsWith("h264_")) return "h264";
        if (name is "h265" or "hevc" or "h265/hevc" or "x265" or "libx265" || name.StartsWith("hevc_")) return "hevc";
        if (name is "av1" or "libaom-av1" or "svtav1" or "libsvtav1" or "rav1e" or "librav1e" || name.StartsWith("av1_")) return "av1";
        return null;
    }

    private static bool IsHardwareEncoder(string codec)
        => codec.Contains("_nvenc", StringComparison.OrdinalIgnoreCase)
            || codec.Contains("_amf", StringComparison.OrdinalIgnoreCase)
            || codec.Contains("_qsv", StringComparison.OrdinalIgnoreCase)
            || codec.Contains("_vaapi", StringComparison.OrdinalIgnoreCase)
            || codec.Contains("_videotoolbox", StringComparison.OrdinalIgnoreCase)
            || codec.Contains("_mediacodec", StringComparison.OrdinalIgnoreCase)
            || codec.EndsWith("_mf", StringComparison.OrdinalIgnoreCase);

    private static EncoderSelection CreateEncoderSelection(string encoder, bool useHardwareAcceleration)
        => new(encoder, useHardwareAcceleration, GetEncoderExtension(encoder));

    private static string GetEncoderExtension(string encoder)
    {
        var name = encoder.ToLowerInvariant();
        if (name.Contains("h264") || name.Contains("hevc") || name.Contains("h265") || name == "mpeg4") return ".mp4";
        if (name.Contains("prores") || name.Contains("dnx")) return ".mov";
        return ".mkv";
    }

    private static int ParseDimension(string value, int fallback)
        => int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var result) && result > 0
            ? result
            : fallback;


    double totalProg = 0, lastProg = 0;
    string _currentSubProgText = "";
    string _currentCliRenderStage = "";
    VideoBuilder? builder = null;


    void SetSubProg(string s)
    {
        lastProg = totalProg;
        string label;
        try
        {
            label = Localized.DynamicLookup($"RenderPage_SubProg_{s}");
        }
        catch (Exception)
        {
            label = s;
        }
        _currentSubProgText = label;
        Dispatcher.Dispatch(() =>
        {
            SubProgLabel.Text = label;

        });
    }

    async Task DoCompute(RenderPageViewModel vm, string outputPath, Dictionary<string, string>? metadata = null,
        string? audioPath = null, string? writerOverride = null, IReadOnlyList<RenderOutputRequest>? outputs = null)
    {
        IClip[] clips = [];
        IClip[] draftClips = [];
        ISoundTrack[] audioTracks = [];
        Renderer? renderer = null;
        RenderDiagnosticSession? diagnosticSession = null;
        RenderDiagnosticOutcome diagnosticOutcome = RenderDiagnosticOutcome.Completed;
        try
        {
            var encoderSelection = ResolveEncoderOptions(vm);
            var fmt = vm.BitDepth switch
            {
                "8bit" => "AV_PIX_FMT_YUV420P",
                "10bit" => "AV_PIX_FMT_YUV420P10LE",
                "12bit" => "AV_PIX_FMT_YUV420P12LE",
                _ => "AV_PIX_FMT_GBRP16LE"
            };
            var enc = encoderSelection.Encoder;
            var ext = encoderSelection.Extension;

            var bpp = vm.BitDepth switch
            {
                "8bit" => IPicture.PicturePixelMode.BytePicture,
                _ => IPicture.PicturePixelMode.UShortPicture
            };

            if (vm.UseAlphaBrightnessPackage)
            {
                bpp = IPicture.PicturePixelMode.UShortPicture;
                fmt = "AV_PIX_FMT_YUV420P10LE";
                ext = ".mkv";
            }

            if (ProjectUsesHDR)
            {
                bpp = IPicture.PicturePixelMode.UShortPicture;
                fmt = "AV_PIX_FMT_YUV420P10LE";
                ext = vm.UseAlphaBrightnessPackage ? ".mkv" : ".mp4";
            }
            Log($"Selected video encoder: {enc}; hardware acceleration: {encoderSelection.UseHardwareAcceleration}");
            bool dumpDiagData = SettingsManager.IsBoolSettingTrue("render_DumpDiagData");

            await SubProgress.ProgressTo(0, 250, Easing.Linear);

            Log($"Parallel options: Physical core count: {Environment.ProcessorCount}, Enable Thread Affinity: {_renderSchedulingOptions.EnableThreadAffinity}, Worker target cores: {string.Join(",", _renderSchedulingOptions.WorkerCPUCoreIndexs)}, parallelThreadCount: {_renderSchedulingOptions.MaxParallelWorkers}");

#if ANDROID
            AndroidExecutionHelper.AddPlatformComputeViewHandler = new((v) =>
            {
                ComputeView.Children.Clear();
                v.WidthRequest = 50;
                v.HeightRequest = 50;
                ComputeView.Children.Add(v);
            });
            AndroidExecutionHelper.Init();
#elif iDevices

#elif WINDOWS
            AcceleratorsManager.IsRendering = true;
            if (!AcceleratorsManager.Accelerators.Any()) throw new InvalidDataException("No valid ILGPU accelerators found.");

            TaskbarManager.Instance.SetProgressState(TaskbarProgressBarState.Indeterminate);
#endif
            var draftSrc = _draft ?? throw new NullReferenceException();

            Log($"Draft loaded: duration {draftSrc.Duration}, saved on {draftSrc.SavedAt}, {draftSrc.Clips.Length} clips.");

            if (draftSrc.Duration <= 1)
            {
                await DisplayAlertAsync(Localized._Info, "No clips in the draft.", Localized._OK);
                return;
            }

            var duration = Math.Max(draftSrc.Duration, draftSrc.AudioDuration);

            draftClips = DraftImportAndExportHelper.JSONToIClips(draftSrc, false, projectAssets: _projectAssets);
            clips = draftClips.Where(c => c.ClipType != ClipMode.AudioClip).ToArray();
            var tracks = DraftImportAndExportHelper.JSONToISoundTracks(draftSrc, false, _projectAssets).ToList();
            SoundTrackMetadata.AddMissingLegacyTracks(draftSrc, draftClips, tracks, log: message => Log(message, "warn"), initialize: false);
            audioTracks = tracks.ToArray();

            if (clips == null || clips.Length == 0)
            {
                Log("ERROR: No clips in the whole draft.");
                return;
            }

            foreach (var item in clips)
            {
                await Task.Run(() => item.ReInit(bpp));
            }

            SetSubProg("PrepareDraft");

            int width = int.Parse(vm.Width);
            int height = int.Parse(vm.Height);
            int fps = (int)Math.Round(double.Parse(vm.Framerate));
            var gcOption = int.TryParse(SettingsManager.GetSetting("render_GCOption", "0"), out var value1) ? value1 : 0;

            if (!string.IsNullOrWhiteSpace(writerOverride))
            {
                switch (writerOverride)
                {
                    case "blank":
                        Log("writeToVoid is enabled, no file will be written, only rendering will be performed.", "warn");
                        builder = new VideoBuilder(new BlackholeVideoWriter() { Width = width, Height = height, FramePerSecond = fps, PixelFormat = fmt, OutputPath = "/dev/null" })
                        {
                            EnablePreview = true,
                            minFrameCountToGeneratePreview = 1,
                            DoGCAfterEachWrite = gcOption > 0,
                            DisposeFrameAfterEachWrite = true,
                            Duration = duration,
                            LogStat = false,
                            BlockWrite = true,
                            EnableDiskCacheRouting = SettingsManager.IsBoolSettingTrueOrDefault("render_enableDiskCacheRouting", true),
                            DiskCacheMaxFrameCount = SettingsManager.GetSettingAs("render_MaxDiskBufferCount", 500, 500),
                            DiskCacheThreshold = SettingsManager.GetSettingAs("render_DiskBufferThreshold", 0.7, 0.7)
                        };
                        break;
                    case "null":
                        Log("writer is disabled.", "warn");
                        builder = null;
                        break;
                }
            }
            else
            {
                if (string.IsNullOrWhiteSpace(outputPath)) throw new InvalidOperationException("No output path specified for rendering.");
                Directory.CreateDirectory(Path.GetDirectoryName(outputPath) ?? throw new NullReferenceException());

                if (vm.UseAlphaBrightnessPackage)
                {
                    var channels = (vm.PreserveAlpha ? AuxiliaryVideoChannels.Alpha : AuxiliaryVideoChannels.None)
                        | (vm.PreserveHdrBrightness ? AuxiliaryVideoChannels.Brightness : AuxiliaryVideoChannels.None);
                    builder = new VideoBuilder(new AlphaBrightnessVideoWriter
                    {
                        Width = width,
                        Height = height,
                        FramePerSecond = fps,
                        OutputPath = outputPath,
                        CodecName = enc,
                        PixelFormat = fmt,
                        Metadata = metadata,
                        Channels = channels
                    })
                    {
                        EnablePreview = true,
                        DoGCAfterEachWrite = gcOption > 0,
                        DisposeFrameAfterEachWrite = true,
                        Duration = duration,
                        LogStat = false,
                        BlockWrite = true
                    };
                }
                else
                {
                    var writerType = ProjectUsesHDR
                        ? "HDRVideoWriterFP16"
                        : encoderSelection.UseHardwareAcceleration ? "VideoWriterHWAccelFP16" : "VideoWriterFP16";
                    builder = new VideoBuilder(outputPath, width, height, fps, enc, fmt, writerType)
                    {
                        EnablePreview = true,
                        DoGCAfterEachWrite = gcOption > 0,
                        DisposeFrameAfterEachWrite = true,
                        Duration = duration,
                        LogStat = false,
                        BlockWrite = true
                    };
                }
            }


            if (builder is not null)
                builder.DiskCacheDirectory = Path.Combine(ProjectCachePaths.GetTemporaryRoot(_workingPath, MauiProgram.CachePath), "RenderingCache");
            if (!vm.UseAlphaBrightnessPackage) builder?.Writer?.Metadata = metadata ?? new();

            renderer = new Renderer
            {
                AudioSamples = new AudioSampleSource(draftClips, audioTracks, fps, 96000),
                builder = builder,
                Clips = clips,
                RenderOutputBaseDirectory = _workingPath,
                EnableRenderOutputs = builder is not null,
                RenderOutputOverrides = outputs?.ToDictionary(output => output.OutputId),
                TargetWidth = width,
                TargetHeight = height,
                ProjectRelativeWidth = Math.Max(1, _project.RelativeWidth),
                ProjectRelativeHeight = Math.Max(1, _project.RelativeHeight),
                Duration = duration,
                SourceFrameRate = Math.Max(1u, _project.TargetFrameRate),
                OutputFrameRate = fps,
                RenderSkippedFrames = vm.RenderSkippedFrames,
                LogRenderState = false,
                LogStaticsData = true,
                GCOption = gcOption,
                Use16Bit = bpp == IPicture.PicturePixelMode.UShortPicture,
                MaxThreads = _renderSchedulingOptions.MaxParallelWorkers,
                AllowWorkerOversubscription = _renderSchedulingOptions.AllowWorkerOversubscription,
                RenderAheadFrames = _renderSchedulingOptions.RenderAheadFrames,
                EnableMemoryBudget = _renderSchedulingOptions.EnableMemoryBudget,
                MaxBufferedBytes = _renderSchedulingOptions.MaxBufferedBytes,
                EnableGpuBufferPoolLimit = _renderSchedulingOptions.EnableGpuBufferPoolLimit,
                GpuBufferPoolMaxBytes = _renderSchedulingOptions.GpuBufferPoolMaxBytes,
                EnableThreadAffinity = _renderSchedulingOptions.EnableThreadAffinity,
                WorkerCPUCoreIndexs = _renderSchedulingOptions.WorkerCPUCoreIndexs,
                ReuseDynamicPreviewCache = SettingsManager.IsBoolSettingTrueOrDefault("render_reuseDynamicPreviewCache", false),
                EnableDeferredComposition = vm.IncrementalRendering,
                ResumeInterruptedRender = _renderSchedulingOptions.ChunkResume,
                RenderResumeSignature = vm.IncrementalRendering
                    ? FrameHashHelper.CreateRenderResumeSignature(_project, draftSrc,
                        _projectAssets.Values.Concat(LocalAssetLibrary.Snapshot.Values)) : null,
                DynamicPreviewCacheProjectRoot = _workingPath,
                UseHDR = ProjectUsesHDR,
                MaximumHDRBrightness = _project.Properties.TryGetValue("HdrMaximumBrightness", out var maxHdrBrightness) && int.TryParse(maxHdrBrightness, out var maxHdrBrightnessInt) ? maxHdrBrightnessInt : 1000,
                SDRClipsBrightnessInHDRMode =
                    _project.Properties.TryGetValue("SdrClipBrightness", out var sdrBrightnessInHdr) && int.TryParse(sdrBrightnessInHdr, out var sdrBrightnessInHdrInt)
                        ? sdrBrightnessInHdrInt
                        : (_project.Properties.TryGetValue("sdrClipBrightness", out var legacySdrBrightnessInHdr) && int.TryParse(legacySdrBrightnessInHdr, out var legacySdrBrightnessInHdrInt)
                            ? legacySdrBrightnessInHdrInt
                            : 203),
                AudioFilePath = audioPath
            };

            if (dumpDiagData)
            {
                string? appInfo = null;
                try { appInfo = Setting.SettingPages.DiagnosticSettingPage.GetAppInfo(includeCodec: false, includeAssembly: false); } catch { }
                diagnosticSession = RenderDiagnostics.Start(renderer, new RenderDiagnosticsOptions
                {
                    ProjectName = _project.ProjectName,
                    OutputPath = outputPath,
                    CaptureFrameStages = true,
                    CaptureProcessStacks = true,
                    CapturePictureLifecycle = true,
                    CaptureLogs = true,
                    ApplicationVersion = Assembly.GetExecutingAssembly()?.GetName()?.Version?.ToString(),
                    ApplicationInfo = appInfo,
                });
            }

            renderer.OnHashPreparationProgressChanged += (completed, total) =>
            {
                if (_launchOptions?.OutputPath is not null)
                    WriteAutomaticRenderStatus(new RenderJob
                    {
                        State = RenderJobState.Running,
                        Stage = "PrepareDraft",
                        TotalFrames = renderer.OutputDuration,
                        HashPreparationCompleted = completed,
                        HashPreparationTotal = total
                    });
                Dispatcher.Dispatch(() =>
                {
                    if (UpdateHashPreparationProgress(completed, total)) return;
                    SubProgress.Progress = 0;
                    SubProgLabel.Text = _currentSubProgText;
                });
            };
            renderer.OnProgressChanged += (p, etr) =>
            {
                if (_launchOptions?.OutputPath is not null)
                    WriteAutomaticRenderStatus(new RenderJob
                    {
                        State = RenderJobState.Running,
                        Stage = "Render",
                        Progress = p,
                        CurrentFps = renderer.CurrentFps,
                        CompletedFrames = Math.Clamp((long)renderer.CurrentFinished, 0, renderer.OutputDuration),
                        TotalFrames = renderer.OutputDuration,
                        EstimatedRemainingTicks = etr.Ticks
                    });
                string fpsStr = renderer.CurrentFps > 0 ? $"{renderer.CurrentFps:n2}" : "--";
                var timeStr = etr.TotalSeconds >= 5 ? (etr.TotalHours >= 1 ? FormatRenderEta(etr) : etr.ToString(@"mm\:ss")) : "--";
                Dispatcher.Dispatch(async () =>
                {
                    await SubProgress.ProgressTo(p, 250, Easing.Linear);
                    SubProgLabel.Text = $"{_currentSubProgText} ({(renderer.CurrentSecondPerFrame <= 1.5 ? Localized.RenderPage_LongStat(p, timeStr, fpsStr) : Localized.RenderPage_LongStat_SecondPerFrame(p, timeStr, renderer.CurrentFps > 0 ? $"{(1 / renderer.CurrentFps):n2}" : "--"))})";
                    if (ScreenSaverOverlay.IsVisible)
                    {
                        HintLabel.Text = $"{Localized.RenderPage_ClickToShowUI}{Environment.NewLine}{Localized.RenderPage_Stat(p, timeStr)} | {fpsStr}fps";
                    }
                });

#if WINDOWS
                TaskbarManager.Instance.SetProgressValue(Math.Clamp((int)(p * 100), 1, 100), 100);
#endif
            };

            builder?.OnPreviewGenerated += async (s, e) =>
            {
                if (!_previewUpdateSemaphore.Wait(0))
                {
                    e.Dispose();
                    return;
                }

                try
                {
                    var src = e.ToImageSource();
                    if (src is not null)
                    {
                        Dispatcher.Dispatch(() =>
                        {
                            PreviewImage.Source = src;
                        });
                    }
                }
                catch (Exception)
                {
                    // ignored
                }
                finally
                {
                    e.Dispose();
                    await Task.Delay(50);
                    _previewUpdateSemaphore.Release();
                }
            };

            diagnosticSession?.AddMilestone("PrepareRender_Start");
            await Task.Run(() => renderer.PrepareRender(_cts.Token), _cts.Token);
            diagnosticSession?.AddMilestone("PrepareRender_End");
            if (_cts.IsCancellationRequested) return;

            Stopwatch sw1 = new();
            SetSubProg("Render");
            Log("Start render...");

            IPicture? cover = null;
            try
            {
                if (_project.ThumbPath is string p && !string.IsNullOrWhiteSpace(p))
                {
                    if (File.Exists(p))
                    {
                        cover = PictureFP16.Load(p);
                        Log($"Loaded cover image from {_project.ThumbPath}");
                    }
                    else
                    {
                        Log($"Cover image path {_project.ThumbPath} set but does not exist.", "warn");
                    }
                }
            }
            catch (Exception ex)
            {
                Log(ex, "Load cover", this);
            }

            sw1.Restart();
            diagnosticSession?.AddMilestone("GoRender_Start");
            await Task.Run(async () =>
            {
                await renderer.GoRender(_cts.Token, cover);
                diagnosticSession?.AddMilestone("GoRender_End");
                if (renderer.Composer is DeferredRenderComposer deferred)
                {
                    await deferred.WriteVideoAsync(builder, _cts.Token);
                    diagnosticSession?.AddMilestone("DeferredWriteVideo_End");
                }
            }, _cts.Token);
            Log($"Render done,total elapsed {sw1}, avg elapsed {renderer.EachElapsedForPreparing.Average(t => t.TotalSeconds)} spf to prepare and {renderer.EachElapsed.Average(t => t.TotalSeconds)} spf to render");

            SetSubProg("WriteVideo");
            Log("Closing result video stream...");
            builder?.Writer.Finish();
            diagnosticSession?.AddMilestone("WriterFinish_End");

            Log($"Releasing resources...");

            // Drop references to large graphs ASAP.
            builder?.Dispose();
            builder = null!;
#if WINDOWS
            var origMode = GCSettings.LargeObjectHeapCompactionMode;
            GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
            GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
            GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
            GCSettings.LargeObjectHeapCompactionMode = origMode;
            TaskbarManager.Instance.SetProgressState(TaskbarProgressBarState.NoProgress);
#else
            GC.Collect();
            GC.WaitForPendingFinalizers();
#endif

            Log($"All done! Total elapsed {sw1}.");




        }
        catch (OperationCanceledException) when (_cts.IsCancellationRequested)
        {
            diagnosticOutcome = RenderDiagnosticOutcome.Cancelled("Cancelled by user");
            throw;
        }
        catch (Exception ex)
        {
            diagnosticOutcome = RenderDiagnosticOutcome.Failed(ex);
            Log(ex, "Render", this);
            throw;
        }
        finally
        {
            if (diagnosticSession is not null)
            {
                try
                {
                    await diagnosticSession.CompleteAsync(RenderDiagnostics.GetDefaultRoot(MauiProgram.DataPath), diagnosticOutcome);
                }
                catch (Exception ex)
                {
                    Log(ex, "Save render diagnostics", this);
                }
            }
            renderer?.Composer?.Dispose();
            builder?.Dispose();
            builder = null;
            foreach (var clip in draftClips) clip.Dispose();
            foreach (var track in audioTracks) track.Dispose();
        }


    }

    async Task ComposeAudio(RenderPageViewModel vm, string outputPath)
    {
        var draftSrc = _draft ?? throw new NullReferenceException();

        Log($"Draft loaded: audio duration {draftSrc.AudioDuration}, saved on {draftSrc.SavedAt}, {draftSrc.Clips.Length} clips.");

        if (Math.Max(draftSrc.Duration, draftSrc.AudioDuration) <= 1)
        {
            await DisplayAlertAsync(Localized._Info, "Draft invalid", Localized._OK);
            return;
        }

        var clips = DraftImportAndExportHelper.JSONToIClips(draftSrc, false, projectAssets: _projectAssets);
        var tracks = DraftImportAndExportHelper.JSONToISoundTracks(draftSrc, projectAssets: _projectAssets).ToList();
        SoundTrackMetadata.AddMissingLegacyTracks(draftSrc, clips, tracks, log: message => Log(message, "warn"));

        if (tracks.Count == 0)
        {
            foreach (var clip in clips) clip.Dispose();
            Log("No sound clips in the whole draft. returning...");
            return;
        }

        Log($"Found {tracks.Count} soundtracks.");

        var writer = new AudioWriter(outputPath, 96000, 2, "pcm_s16le");

        var composer = new AudioComposer<float>
        {
            Clips = clips,
            SoundTracks = tracks.ToArray(),
            Writer = writer
        };

        SetSubProg("ComposeAudio");

        composer.OnProgressChanged += (p, etr) =>
        {
            if (_launchOptions?.OutputPath is not null)
                WriteAutomaticRenderStatus(new RenderJob
                {
                    State = RenderJobState.Running,
                    Stage = "ComposeAudio",
                    Progress = p,
                    TotalFrames = _duration,
                    EstimatedRemainingTicks = etr.Ticks
                });
            Dispatcher.Dispatch(async () =>
            {
                string timeStr = "";
                if (etr.TotalSeconds > 0)
                {
                    timeStr = (etr.TotalHours >= 1 ? FormatRenderEta(etr) : etr.ToString(@"mm\:ss"));
                    SubProgLabel.Text = $"{_currentSubProgText} ({timeStr})";
                }
                await SubProgress.ProgressTo(p, 25, Easing.Linear);

                if (ScreenSaverOverlay.IsVisible)
                {
                    HintLabel.Text = $"{Localized.RenderPage_ClickToShowUI}{Environment.NewLine}{Localized.RenderPage_Stat(p, timeStr)}";
                }
            });
        };

        await Task.Run(() => composer.Compose((int)_project.TargetFrameRate, 96000, 2, SettingsManager.GetSettingAs<int>("Render_AudioComposeBufferSize", 40960, 40960), _cts.Token));

        writer.Finish();
        writer.Dispose();

        foreach (var item in clips)
        {
            item?.Dispose();
        }
        foreach (var item in tracks)
        {
            item?.Dispose();
        }
        return;

    }



    #endregion

    private async Task PerformPostRenderAction()
    {
        if (BindingContext is RenderPageViewModel vm)
        {
            var action = vm.SelectedPostRenderActionEnum;
#if WINDOWS
            await MainThread.InvokeOnMainThreadAsync(async () =>
            {
                var window = Microsoft.Maui.Controls.Application.Current?.Windows[0];
                if (window?.Handler?.PlatformView is Microsoft.UI.Xaml.Window nativeWindow)
                {
                    var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(nativeWindow);
                    WinUI.App.FlashWindow(hwnd, true);
                }

                if (action == PostRenderAction.None)
                {
                    WinUI.App.MessageBeep(0x00000040);
                    return;
                }
            });
#endif

            if (action == PostRenderAction.None)
            {
                if (await DisplayAlertAsync(Localized._Info, Localized.RenderPage_Done, Localized.RenderPage_BackToHome, Localized._OK)) await Navigation.PopToRootAsync();
                return;
            }


            _countdownCts?.Cancel();
            _countdownCts = new CancellationTokenSource();
            vm.IsCountdownVisible = true;

            try
            {
                for (int i = 30; i > 0; i--)
                {
                    if (_countdownCts.IsCancellationRequested)
                    {
                        Log("Post-render action cancelled by user.");
                        vm.IsCountdownVisible = false;
                        return;
                    }
                    vm.CountdownText = Localized.RenderPage_PostRenderAction_Countdown(i, RenderPageViewModel.PostRenderActionNames.ReverseLookup(action, action.ToString()));
                    await Task.Delay(1000, _countdownCts.Token);
                }
            }
            catch (TaskCanceledException)
            {
                Log("Post-render action cancelled.");
                vm.IsCountdownVisible = false;
                return;
            }

            vm.IsCountdownVisible = false;
            Log($"Performing post-render action: {action}");

            await ExecutePostRenderPowerActionAsync(action);
        }
    }

    private async Task ExecutePostRenderPowerActionAsync(PostRenderAction action)
    {
        try
        {
            if (action == PostRenderAction.CloseApp) Environment.Exit(32767);
#if WINDOWS
            switch (action)
            {
                case PostRenderAction.CloseApp:
                    Environment.Exit(0);
                    break;
                case PostRenderAction.Shutdown:
                    WinUI.App.ExitWindowsEx(0x00000001 | 0x00400000 | 0x00000004 | 0x00000010, 0x00040000 | 0x80000000);
                    break;
                case PostRenderAction.Hibernate:
                    if (!WinUI.App.SetSuspendState(true, true, false)) //user may disabled hibernate
                    {
                        WinUI.App.EnterStandby();
                    }
                    break;
                case PostRenderAction.Standby:
                    WinUI.App.EnterStandby();
                    break;
            }
            return;
#endif
            var startInfo = new ProcessStartInfo
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true
            };
            if (OperatingSystem.IsMacCatalyst() || OperatingSystem.IsMacOS())
            {
                startInfo.FileName = "/usr/bin/osascript";
                startInfo.ArgumentList.Add("-e");
                startInfo.ArgumentList.Add(action == PostRenderAction.Shutdown
                    ? "tell application \"System Events\" to shut down"
                    : "tell application \"System Events\" to sleep");
            }
            else if (OperatingSystem.IsLinux())
            {
                startInfo.FileName = "systemctl";
                startInfo.ArgumentList.Add("--no-ask-password");
                startInfo.ArgumentList.Add(action switch
                {
                    PostRenderAction.Shutdown => "poweroff",
                    PostRenderAction.Hibernate => "hibernate",
                    PostRenderAction.Standby => "suspend",
                    _ => throw new ArgumentOutOfRangeException(nameof(action), action, null)
                });
            }
            else
            {
                return;
            }

            Log($"Starting post-render power command: {startInfo.FileName}, action: {action}");
            using var process = Process.Start(startInfo)
                ?? throw new InvalidOperationException($"Unable to start {startInfo.FileName}.");
            var error = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();
            var message = (await error).Trim();
            if (process.ExitCode != 0)
                throw new InvalidOperationException($"{startInfo.FileName} exited with code {process.ExitCode}: {message}");
            Log($"Post-render power command completed: {action}");
        }
        catch (Exception ex)
        {
            Log(ex, $"Post-render power action {action}", this);
            await DisplayAlertAsync(Localized._Error, Localized.RenderPage_Fail(ex), Localized._OK);
        }
    }

    private void CancelPostRenderCountdown_Clicked(object sender, EventArgs e)
    {
        _countdownCts?.Cancel();
    }


    private void MaxParallelThreadsCount_ValueChanged(object sender, ValueChangedEventArgs e)
    {
        MaxParallelThreadsCountLabel.Text = Localized.RenderPage_MaxParallelThreadsCount((int)Math.Round(e.NewValue));
    }

    private async void MoreOptions_Clicked(object sender, EventArgs e)
    {
        await Navigation.PushAsync(new Setting.SettingPages.RenderSettingPage());
    }

    private async void PerformPostRenderActionNowTestButton_Clicked(object sender, EventArgs e)
    {
        await PerformPostRenderAction();
    }

    private void ExportProjectJSONButton_Clicked(object sender, EventArgs e)
    {
        DraftJSONViewer.Text = JsonSerializer.Serialize(_draft, DraftPage.DraftJSONOption);
        DraftJSONViewer.IsVisible = true;
    }

    bool cancelled = false;

    private async void CancelRender_Clicked(object sender, EventArgs e)
    {
        if (!running) return;
        var sure = await DisplayAlertAsync(Localized._Warn, Localized.RenderPage_CancelRender_Warn, Localized._OK, Localized._Cancel);
        if (sure)
        {
            cancelled = true;
            Log("Render cancelled.");
            if (_activeRenderRpcJobId is Guid rpcJobId)
            {
                try { await RenderRpcBootstrap.CancelCliRenderAsync(rpcJobId); } catch { }
            }
            _cts.Cancel();
            _logUpdateTimer?.Stop();
            _screenSaverTimer?.Stop();
            ScreenSaverOverlay.IsVisible = false;
            StopMovingHint();
            await FlushLogQueue();
            SetRenderOptionsVisible(false);
            CancelRender.IsEnabled = false;
            MyLoggerExtensions.OnLog -= _WriteToLogBox;

            MoreOptions.IsEnabled = true;
            PreviewLayout.IsVisible = false;
            running = false;
            UpdateRenderLayoutForLogPanel();
            UpdateLogRefreshState();
        }
    }

    private async void GenerateStandaloneArgs_Clicked(object sender, EventArgs e)
    {
        if (BindingContext is not RenderPageViewModel vm)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(_workingPath) || _project is null)
        {
            await DisplayAlertAsync(Localized._Info, Localized.RenderPage_NoDraft, Localized._OK);
            return;
        }

        if (!TryParseRenderSettings(vm, out var width, out var height, out var fps)
            || !vm.TryGetFinalVideoBitRate(out var finalBitRate))
        {
            await DisplayAlertAsync(Localized._Error, "Invalid render settings.", Localized._OK);
            return;
        }

        RenderSchedulingOptions scheduling;
        try
        {
            scheduling = GetRenderSchedulingOptions();
        }
        catch (ArgumentException ex)
        {
            Log(ex, "read render scheduling options", this);
            await DisplayAlertAsync(Localized._Error, ex.Message, Localized._OK);
            return;
        }

        var encoderSelection = ResolveEncoderOptions(vm);
        var (pixelFormat, encoder, ext) = GetStandaloneOutputOptions(vm.BitDepth, encoderSelection.Encoder);

#if WINDOWS
        var outputPath = await FileSystemService.PickASavePath($"{_project.ProjectName}_{DateTime.Now:yyyyMMdd_HHmmss}{ext}", MauiProgram.DataPath);
#else
        var outputDir = RenderCacheDirectory;
        var projectName = string.IsNullOrWhiteSpace(_project.ProjectName) ? "project" : _project.ProjectName;
        var outputPath = Path.Combine(outputDir, $"{projectName}_{DateTime.Now:yyyyMMdd_HHmmss}{ext}");
#endif


        var args = BuildStandaloneRenderArgs(width, height, fps, pixelFormat, encoder, outputPath, encoderSelection.UseHardwareAcceleration, finalBitRate, scheduling);
        await DisplayPromptAsync(Localized._Info, "Copy the args below:", Localized._OK, null, initialValue: args);
    }

    private static bool TryParseRenderSettings(RenderPageViewModel vm, out int width, out int height, out int fps)
    {
        width = 0;
        height = 0;
        fps = 0;

        if (!int.TryParse(vm.Width, NumberStyles.Integer, CultureInfo.InvariantCulture, out width))
        {
            return false;
        }

        if (!int.TryParse(vm.Height, NumberStyles.Integer, CultureInfo.InvariantCulture, out height))
        {
            return false;
        }

        if (!double.TryParse(vm.Framerate, NumberStyles.Float, CultureInfo.InvariantCulture, out var fpsDouble))
        {
            return false;
        }

        fps = (int)Math.Round(fpsDouble);
        return width > 0 && height > 0 && fps > 0;
    }

    private static (string PixelFormat, string Encoder, string Extension) GetStandaloneOutputOptions(string bitDepth, string encoder)
    {
        var pixelFormat = bitDepth switch
        {
            "8bit" => "AV_PIX_FMT_YUV420P",
            "10bit" => "AV_PIX_FMT_YUV420P10LE",
            "12bit" => "AV_PIX_FMT_YUV420P12LE",
            _ => "AV_PIX_FMT_GBRP16LE"
        };
        return (pixelFormat, encoder, GetEncoderExtension(encoder));
    }



    private async void ExportAudioOnly_Clicked(object sender, EventArgs e)
    {
        if (BindingContext is not RenderPageViewModel vm) return;
#if WINDOWS
        var resultPath = await FileSystemService.PickASavePath($"{_project.ProjectName}_{DateTime.Now:yyyyMMdd_HHmmss}.wav", MauiProgram.DataPath);
        if (string.IsNullOrWhiteSpace(resultPath)) return;
#else
        string resultPath = Path.Combine(RenderCacheDirectory, $"{_project.ProjectName}_{DateTime.Now:yyyyMMdd_HHmmss}.wav");
#endif
        try
        {
            await ReloadSavedTimelineAsync();
            if (RemoteSession is not null || RenderRpcBootstrap.SupportsCliRenderProcess)
                await RenderAudioViaRpcAsync(vm, resultPath);
            else
                await ComposeAudio(vm, resultPath);
        }
        catch (Exception ex)
        {
            Log(ex, "compose media", this);
            if (Debugger.IsAttached && await DisplayAlertAsync(Localized._Info, "Throw?", Localized._OK, Localized._Cancel)) throw;
            await Dispatcher.DispatchAsync(async () =>
            {
                await DisplayAlertAsync(Localized._Error, Localized.RenderPage_Fail(ex), Localized._OK);
            });
            return;
        }
#if ANDROID
        var ext = ".wav";
        var path = await MediaStoreSaver.SaveMediaFileAsync(resultPath, $"{_project.ProjectName}_{DateTime.Now:yyyyMMdd_HHmmss}{ext}", ext switch { ".mp4" => "video/mp4", ".mov" => "video/quicktime", ".mkv" => "video/x-matroska", _ => "video/mp4" }, subFolder: Localized.AppBrand, mediaType: MediaStoreSaver.MediaType.Video);
        if (!string.IsNullOrWhiteSpace(path) && !SettingsManager.IsBoolSettingTrue("DeveloperMode"))
        {
            try
            {
                File.Delete(resultPath);
            }
            catch { }
        }
#endif
    }

    private bool UpdateHashPreparationProgress(long completed, long total)
    {
        if (total <= 0) return false;
        SubProgress.Progress = Math.Clamp((double)completed / total, 0, 1);
        SubProgLabel.Text = $"{Localized.RenderPage_HashPreparationProgress} ({completed:N0}/{total:N0}, {SubProgress.Progress:P1})";
        if (ScreenSaverOverlay.IsVisible)
        {
            HintLabel.Text = $"{Localized.RenderPage_ClickToShowUI}{Environment.NewLine}{SubProgLabel.Text}";
        }
        return true;
    }

    void ApplyCliRenderStage(RenderJob job)
    {
        if (string.IsNullOrWhiteSpace(job.Stage) || job.Stage == _currentCliRenderStage) return;
        _currentCliRenderStage = job.Stage;
        SetSubProg(job.Stage);
    }

    private async Task RenderAudioViaRpcAsync(RenderPageViewModel vm, string resultPath)
    {
        if (RemoteSession is { } remote)
        {
            var session = await OpenRemoteRenderAsync(remote, _renderRpcSessionId, _cts.Token);
            try
            {
                var audio = await remote.Client.RenderAudioSegmentAsync(new()
                {
                    SessionId = session.SessionId, Length = session.Duration, SampleRate = 96000, Channels = 2,
                    FrameRate = Math.Max(1, (int)Math.Round(double.Parse(vm.Framerate, CultureInfo.InvariantCulture)))
                }, _cts.Token);
                await CopyRenderArtifactAsync(remote, audio, resultPath, _cts.Token);
            }
            finally { await remote.Client.CloseProjectAsync(session.SessionId); }
            return;
        }
#if ANDROID
        var token = _cts.Token;
        await Task.Run(() => RenderRpcBootstrap.Initialize(_workingPath, projectName: _project.ProjectName, cancellationToken: token,
            useEditing: EditingRpcBootstrap.ForProject(_workingPath) is not null), token);
#else
        RenderRpcBootstrap.Initialize(_workingPath, projectName: _project.ProjectName,
            useEditing: EditingRpcBootstrap.ForProject(_workingPath) is not null);
#endif
        await RenderRpcBootstrap.Client.OpenProjectAsync(new OpenProjectRequest
        {
            SessionId = _renderRpcSessionId,
            UseSuppliedState = true,
            ProjectRoot = _workingPath,
            CacheRoot = ProjectCachePaths.Initialize(_workingPath, _project.ProjectName),
            AllowedExternalSources = ProjectExternalSourceService.GetApprovals(_workingPath),
            ProjectJson = JsonSerializer.Serialize(_project, DraftPage.DraftJSONOption),
            TimelineJson = JsonSerializer.Serialize(_draft, DraftPage.DraftJSONOption),
            ProjectWidth = Math.Max(1, _project.RelativeWidth),
            ProjectHeight = Math.Max(1, _project.RelativeHeight),
            FrameRate = Math.Max(1, (int)_project.TargetFrameRate),
            ProxyRoot = ProjectCachePaths.ResolvePath(_workingPath, "proxy"),
            Assets = LocalAssetLibrary.Snapshot.Concat(_projectAssets).GroupBy(item => item.Key)
                .Select(group => group.Last()).Select(static item => new AssetPathEntry { AssetId = item.Key, Path = item.Value.Path ?? string.Empty })
                .Where(static item => !string.IsNullOrWhiteSpace(item.Path)).ToList(),
        }, _cts.Token);
        try
        {
            var artifact = await RenderRpcBootstrap.Client.RenderAudioSegmentAsync(new AudioSegmentRequest
            {
                SessionId = _renderRpcSessionId,
                StartFrame = 0,
                Length = _duration,
                FrameRate = Math.Max(1, (int)Math.Round(double.Parse(vm.Framerate, CultureInfo.InvariantCulture))),
                SampleRate = 96000,
                Channels = 2,
            }, _cts.Token);
            var source = RenderRpcBootstrap.ResolveArtifactPath(_workingPath, artifact);
            Directory.CreateDirectory(Path.GetDirectoryName(resultPath)!);
            File.Copy(source, resultPath, overwrite: true);
        }
        finally
        {
            try { await RenderRpcBootstrap.Client.CloseProjectAsync(_renderRpcSessionId); } catch { }
        }
    }

    private async void ExportVideoOnly_Clicked(object sender, EventArgs e)
    {
        if (BindingContext is not RenderPageViewModel vm) return;
        if (!vm.TryGetFinalVideoBitRate(out var finalBitRate))
        {
            await DisplayAlertAsync(Localized._Error, Localized.RenderPage_InvalidBitRate, Localized._OK);
            return;
        }
        var ext = ResolveEncoderOptions(vm).Extension;
#if WINDOWS
        var resultPath = await FileSystemService.PickASavePath($"{_project.ProjectName}_{DateTime.Now:yyyyMMdd_HHmmss}{ext}", MauiProgram.DataPath);
        if (string.IsNullOrWhiteSpace(resultPath)) return;
#else
        string resultPath = Path.Combine(RenderCacheDirectory, $"{_project.ProjectName}_{DateTime.Now:yyyyMMdd_HHmmss}{ext}");
#endif
        try
        {
            await ReloadSavedTimelineAsync();
            await PrepareUIForRender();
            if (RemoteSession is { } remote)
            {
                var encoder = ResolveEncoderOptions(vm);
                await RenderProjectViaSessionAsync(remote, vm, Path.GetFileName(resultPath), resultPath, encoder.Encoder,
                    vm.BitDepth == "10bit" ? "AV_PIX_FMT_YUV420P10LE" : "AV_PIX_FMT_YUV420P", includeAudio: false, null,
                    keepOnServer: false, _cts.Token);
            }
            else await DoCompute(vm, resultPath);
            if (finalBitRate is long bitRate)
            {
                SetSubProg("FinalEncoding");
                await Task.Run(() => VideoResizer.ReencodeToBitRate(resultPath, resultPath,
                    ResolveEncoderOptions(vm).Encoder, bitRate, _cts.Token), _cts.Token);
            }
        }
        catch (Exception ex)
        {
            Log(ex, "compose media", this);
            if (Debugger.IsAttached && await DisplayAlertAsync(Localized._Info, "Throw?", Localized._OK, Localized._Cancel)) throw;
            await Dispatcher.DispatchAsync(async () =>
            {
                await DisplayAlertAsync(Localized._Error, Localized.RenderPage_Fail(ex), Localized._OK);
            });
            return;
        }
        finally
        {
            await CleanupUIForRenderDone();
        }
#if ANDROID
        var path = await MediaStoreSaver.SaveMediaFileAsync(resultPath, $"{_project.ProjectName}_{DateTime.Now:yyyyMMdd_HHmmss}{ext}", ext switch { ".mp4" => "video/mp4", ".mov" => "video/quicktime", ".mkv" => "video/x-matroska", _ => "video/mp4" }, subFolder: Localized.AppBrand, mediaType: MediaStoreSaver.MediaType.Video);
        if (!string.IsNullOrWhiteSpace(path) && !SettingsManager.IsBoolSettingTrue("DeveloperMode"))
        {
            try
            {
                File.Delete(resultPath);
            }
            catch { }
        }
#endif

    }

    private async void ExportAlphaHdr_Clicked(object sender, EventArgs e)
    {
        if (BindingContext is not RenderPageViewModel vm) return;
        if (!vm.TryGetFinalVideoBitRate(out var finalBitRate))
        {
            await DisplayAlertAsync(Localized._Error, Localized.RenderPage_InvalidBitRate, Localized._OK);
            return;
        }
#if WINDOWS
        var resultPath = await FileSystemService.PickASavePath($"{_project.ProjectName}_{DateTime.Now:yyyyMMdd_HHmmss}.mkv", MauiProgram.DataPath);
        if (string.IsNullOrWhiteSpace(resultPath)) return;
#else
        string resultPath = Path.Combine(RenderCacheDirectory, $"{_project.ProjectName}_{DateTime.Now:yyyyMMdd_HHmmss}.mkv");
#endif
        try
        {
            await PrepareUIForRender();
            var options = new RenderPageViewModel(ProjectUsesHDR)
            {
                Encoding = vm.Encoding,
                BitDepth = "10bit",
                Width = vm.Width,
                Height = vm.Height,
                Framerate = vm.Framerate,
                PreserveAlpha = true,
                PreserveHdrBrightness = ProjectUsesHDR
            };
            if (RemoteSession is { LocalRenderRoot: not null } remote)
                await RenderProjectViaSessionAsync(remote, options, Path.GetFileName(resultPath), resultPath, ResolveEncoderOptions(options).Encoder,
                    "AV_PIX_FMT_YUV420P10LE", includeAudio: false, null, keepOnServer: false, _cts.Token);
            else await DoCompute(options, resultPath);
            if (finalBitRate is long bitRate)
            {
                SetSubProg("FinalEncoding");
                await Task.Run(() => VideoResizer.ReencodeToBitRate(resultPath, resultPath,
                    ResolveEncoderOptions(vm).Encoder, bitRate, _cts.Token), _cts.Token);
            }
        }
        catch (Exception ex)
        {
            Log(ex, "export alpha/hdr", this);
            await DisplayAlertAsync(Localized._Error, Localized.RenderPage_Fail(ex), Localized._OK);
        }
        finally
        {
            await CleanupUIForRenderDone();
        }
    }

    private async void Export16bitRawVideo_Clicked(object sender, EventArgs e)
    {
        if (BindingContext is not RenderPageViewModel vm) return;
#if WINDOWS
        var resultPath = await FileSystemService.PickASavePath($"{_project.ProjectName}_{DateTime.Now:yyyyMMdd_HHmmss}.mkv", MauiProgram.DataPath);
        if (string.IsNullOrWhiteSpace(resultPath)) return;
#else
        string resultPath = Path.Combine(RenderCacheDirectory, $"{_project.ProjectName}_{DateTime.Now:yyyyMMdd_HHmmss}.mkv");
#endif
        try
        {
            await PrepareUIForRender();
            var options = new RenderPageViewModel { Encoding = "ffv1", BitDepth = "16bit", Width = vm.Width, Height = vm.Height, Framerate = vm.Framerate };
            if (RemoteSession is { LocalRenderRoot: not null } remote)
                await RenderProjectViaSessionAsync(remote, options, Path.GetFileName(resultPath), resultPath, "ffv1", "AV_PIX_FMT_GBRP16LE",
                    includeAudio: false, null, keepOnServer: false, _cts.Token);
            else await DoCompute(options, resultPath);
        }
        catch (Exception ex)
        {
            Log(ex, "compose media", this);
            if (Debugger.IsAttached && await DisplayAlertAsync(Localized._Info, "Throw?", Localized._OK, Localized._Cancel)) throw;
            await Dispatcher.DispatchAsync(async () =>
            {
                await DisplayAlertAsync(Localized._Error, Localized.RenderPage_Fail(ex), Localized._OK);
            });
            return;
        }
        finally
        {
            await CleanupUIForRenderDone();
        }
#if ANDROID
        var ext = ".mkv";
        var path = await MediaStoreSaver.SaveMediaFileAsync(resultPath, $"{_project.ProjectName}_{DateTime.Now:yyyyMMdd_HHmmss}{ext}", ext switch { ".mp4" => "video/mp4", ".mov" => "video/quicktime", ".mkv" => "video/x-matroska", _ => "video/mp4" }, subFolder: Localized.AppBrand, mediaType: MediaStoreSaver.MediaType.Video);
        if (!string.IsNullOrWhiteSpace(path) && !SettingsManager.IsBoolSettingTrue("DeveloperMode"))
        {
            try
            {
                File.Delete(resultPath);
            }
            catch { }
        }
#endif
    }

    private async Task PrepareUIForRender()
    {
        _renderSchedulingOptions = GetRenderSchedulingOptions();
#if WINDOWS || MACCATALYST || MACOS
        _renderSleepRequest ??= RenderSleepRequest.Acquire();
#else
        _previousKeepScreenOn ??= DeviceDisplay.Current.KeepScreenOn;
        DeviceDisplay.Current.KeepScreenOn = true;
#endif
        running = true;
        Shell.SetNavBarIsVisible(this, false);
        NavigationPage.SetHasNavigationBar(this, false);
#if WINDOWS
        AppShell.instance.CollapseNavView();
        AppShell.instance.HideNavView();
#endif
        SetRenderOptionsVisible(false);
        PreviewLayout.IsVisible = true;
        ProgressBox.IsVisible = true;
        UpdateRenderLayoutForLogPanel();
        CancelRender.IsEnabled = true;
        MoreOptions.IsEnabled = false;
        AdvancedOptionsExpander.IsEnabled = false;
        await SubProgress.ProgressTo(0, 250, Easing.Linear);

        _logBuffer.Clear();
        _logQueue.Clear();
        LoggingBox.Text = string.Empty;
        UpdateLogRefreshState();
        if (!SettingsManager.IsSettingExists("render_EnableScreenSaver"))
        {
#if ANDROID || IOS //oled screen, avoid burn-in
            SettingsManager.WriteSetting("render_EnableScreenSaver", "true");
#else
            SettingsManager.WriteSetting("render_EnableScreenSaver", "false");
#endif
        }
        if (SettingsManager.IsBoolSettingTrue("render_EnableScreenSaver"))
        {
            _screenSaverTimer?.Stop();
            _screenSaverTimer?.Start();
            StopMovingHint();
        }



        MyLoggerExtensions.OnLog += _WriteToLogBox;
    }

    private async Task CleanupUIForRenderDone(bool completed = true, bool exitAfterRender = false)
    {
        ReleaseRenderSleepRequest();
        _logUpdateTimer?.Stop();
        _screenSaverTimer?.Stop();
        ScreenSaverOverlay.IsVisible = false;
        StopMovingHint();
        StopScreenSaverTimer();
        await FlushLogQueue();
        MyLoggerExtensions.OnLog -= _WriteToLogBox;

        running = false;
        UpdateRenderLayoutForLogPanel();
        CancelRender.IsEnabled = false;
        AdvancedOptionsExpander.IsEnabled = true;
        UpdateLogRefreshState();

        StopScreenSaverTimer();
        Shell.SetNavBarIsVisible(this, true);
        NavigationPage.SetHasNavigationBar(this, true);
        if (!completed || cancelled || _cts.IsCancellationRequested)
        {
            SetRenderOptionsVisible(false);
            MoreOptions.IsEnabled = true;
            UpdateRenderLayoutForLogPanel();
            return;
        }
        if (exitAfterRender)
        {
            WriteAutomaticRenderStatus(new RenderJob
            {
                State = RenderJobState.Completed,
                Stage = "Completed",
                Progress = 1,
                CompletedFrames = _duration,
                TotalFrames = _duration
            });
            Log($"Automatic GUI render completed: '{_launchOptions?.OutputPath}'. Exiting application.");
            await RenderRpcBootstrap.DisposeAsync();
            await EditingRpcBootstrap.DisposeAsync(_workingPath);
            await ProjectPluginService.UnloadProjectPluginsAsync();
            await ProjectExternalSourceService.CloseAsync(_workingPath);
            Microsoft.Maui.Controls.Application.Current?.Quit();
            return;
        }
        await PerformPostRenderAction();
    }

    private void ReleaseRenderSleepRequest()
    {
        _renderSleepRequest?.Dispose();
        _renderSleepRequest = null;
#if !WINDOWS && !MACCATALYST && !MACOS
        if (_previousKeepScreenOn is bool keepScreenOn)
        {
            DeviceDisplay.Current.KeepScreenOn = keepScreenOn;
            _previousKeepScreenOn = null;
        }
#endif
    }

    private string BuildStandaloneRenderArgs(int width, int height, int fps, string pixelFormat, string encoder, string outputPath, bool useHardwareAcceleration, long? finalVideoBitRate, RenderSchedulingOptions scheduling)
    {
        var args = new List<string>
        {
            $"-project={_workingPath}",
            $"--dataRoot={MauiProgram.BasicDataPath}",
            $"--userDataRoot={MauiProgram.DataPath}",
            $"--projectCacheRoot={ProjectCachePaths.RedirectRoot}",
            $"--projectCacheDirectory={ProjectCachePaths.Initialize(_workingPath, _project.ProjectName)}",
            $"-output={outputPath}",
            $"-output_options={width},{height},{fps},{pixelFormat},{encoder}",
            $"-assetDbFile={Path.Combine(MauiProgram.DataPath, "My Assets", ".database", "database.json")}",
            $"-FFmpegLibraryPath={FFmpeg.AutoGen.ffmpeg.RootPath}"
        };

        var allowedSources = ProjectExternalSourceService.GetApprovals(_workingPath);
        if (allowedSources.Count > 0) args.Add("--allowExternalSources=" + string.Join(',', allowedSources.Select(x => x.ImportId)));
        args.Add($"-maxParallelThreads={scheduling.MaxParallelWorkers}");
        args.Add($"-allowWorkerOversubscription={scheduling.AllowWorkerOversubscription}");
        args.Add($"-renderAheadFrames={scheduling.RenderAheadFrames}");
        args.Add($"-enableThreadAffinity={scheduling.EnableThreadAffinity}");
        args.Add($"-coreAffinityOverride={string.Join(",", scheduling.WorkerCPUCoreIndexs)}");
        args.Add($"-enableMemoryBudget={scheduling.EnableMemoryBudget}");
        args.Add($"-maxBufferedBytes={scheduling.MaxBufferedBytes}");
        args.Add($"-enableGpuBufferPoolLimit={scheduling.EnableGpuBufferPoolLimit}");
        args.Add($"-gpuBufferPoolMaxBytes={scheduling.GpuBufferPoolMaxBytes}");
        args.Add($"-preferHwAccelEncoder={useHardwareAcceleration}");
        if (finalVideoBitRate is long bitRate) args.Add($"-finalVideoBitRate={bitRate}");
        args.Add($"-reuseDynamicPreviewCache={SettingsManager.IsBoolSettingTrueOrDefault("render_reuseDynamicPreviewCache", false)}");
        args.Add($"--incrementalRendering={((RenderPageViewModel)BindingContext).IncrementalRendering}");

        if (int.TryParse(SettingsManager.GetSetting("render_GCOption", "0"), out var gcOption) && gcOption is >= 0 and <= 2)
        {
            args.Add($"-GCOptions={gcOption}");
        }

        var chunkOptions = GetConfiguredChunkRenderOptions(fps, scheduling);
        args.Add($"-chunkRender={chunkOptions.Enabled}");
        if (chunkOptions.ChunkFrames is uint chunkFrames) args.Add($"-chunkFrames={chunkFrames}");
        if (chunkOptions.ChunkSeconds is double chunkSeconds) args.Add($"-chunkSeconds={chunkSeconds.ToString(CultureInfo.InvariantCulture)}");
        args.Add($"-chunkResume={chunkOptions.Resume}");
        args.Add($"-chunkKeepFiles={chunkOptions.KeepChunkFiles}");

#if WINDOWS || LINUX
        var accelerators = AcceleratorsManager.GetConfiguration();
        args.Add($"-multiAccelerator={accelerators.EnableMultiAccel}");
        args.Add($"-acceleratorDeviceName={accelerators.MainAcceleratorName}");
        args.Add($"-acceleratorDeviceNames={string.Join(",", accelerators.RenderingAcceleratorNames)}");
#endif

        if (SettingsManager.IsBoolSettingTrue("render_DumpDiagData"))
        {
            args.Add($"-diagReportPath={RenderDiagnostics.GetDefaultRoot(MauiProgram.DataPath)}");
        }

        return "render  " + string.Join(" ", args.Select(s => $"\"{s}\""));
    }

    private ChunkRenderOptions GetConfiguredChunkRenderOptions(int frameRate, RenderSchedulingOptions scheduling)
    {
        bool enabled = scheduling.EnableChunkRender
            && !((RenderPageViewModel)BindingContext).IncrementalRendering;
        uint? frames = null;
        double? seconds = null;
        if (string.Equals(scheduling.ChunkSizeMode, "seconds", StringComparison.OrdinalIgnoreCase))
        {
            seconds = scheduling.ChunkSeconds;
            if (seconds <= 0 || double.IsNaN(seconds.Value) || double.IsInfinity(seconds.Value)) seconds = 60d;
        }
        else
        {
            frames = scheduling.ChunkFrames ?? (uint)(Math.Max(1, frameRate) * 60);
        }
        return new ChunkRenderOptions
        {
            Enabled = enabled,
            ChunkFrames = frames,
            ChunkSeconds = seconds,
            Resume = scheduling.ChunkResume,
            KeepChunkFiles = scheduling.ChunkKeepFiles
        };
    }
}


public class RenderPageViewModel : INotifyPropertyChanged
{
    private const long Pixels720P = 1280L * 720;
    private const long Pixels1080P = 1920L * 1080;
    private const long Pixels2K = 2560L * 1440;
    private const long Pixels4K = 3840L * 2160;
    private const long Pixels8K = 7680L * 4320;

    bool _hdrEnabled;
    public bool HDREnabled => _hdrEnabled;
    bool _incrementalRendering;
    public bool IncrementalRendering { get => _incrementalRendering; set => SetProperty(ref _incrementalRendering, value); }
    bool _preserveAlpha;
    public bool PreserveAlpha { get => _preserveAlpha; set { if (SetProperty(ref _preserveAlpha, value)) OnPropertyChanged(nameof(UseAlphaBrightnessPackage)); } }
    bool _preserveHdrBrightness;
    public bool PreserveHdrBrightness { get => _preserveHdrBrightness; set { if (SetProperty(ref _preserveHdrBrightness, value)) OnPropertyChanged(nameof(UseAlphaBrightnessPackage)); } }
    public bool UseAlphaBrightnessPackage => PreserveAlpha || PreserveHdrBrightness;
    private readonly string[] _exportOptionsResolution;

    public RenderPageViewModel()
        : this(false, 3840, 2160)
    {
    }

    public RenderPageViewModel(bool hdrEnabled)
        : this(hdrEnabled, 3840, 2160)
    {
    }

    public RenderPageViewModel(bool hdrEnabled, int projectWidth, int projectHeight)
    {
        _hdrEnabled = hdrEnabled;
        _exportOptionsResolution = BuildResolutionOptions(projectWidth, projectHeight);
        _resoultion = string.Empty;
        var r = GetScaledResolution(projectWidth, projectHeight, Pixels4K);
        Resoultion = BuildResolutionOption(r.Width, r.Height);
    }

    public string[] ExportOptions_Resolution => _exportOptionsResolution;

    private static string[] BuildResolutionOptions(int projectWidth, int projectHeight)
    {
        projectWidth = Math.Max(1, projectWidth);
        projectHeight = Math.Max(1, projectHeight);

        var options = new List<(int Width, int Height)>();
        foreach (var targetPixels in new[] { Pixels720P, Pixels1080P, Pixels2K, Pixels4K })
        {
            options.Add(GetScaledResolution(projectWidth, projectHeight, targetPixels));
        }

        if (projectWidth > projectHeight)
        {
            options.Add(GetScaledResolution(projectWidth, projectHeight, Pixels8K));
        }

        options.Add((projectWidth, projectHeight));

        return options
            .Distinct()
            .OrderBy(option => (long)option.Width * option.Height)
            .ThenBy(option => option.Width)
            .Select(option => BuildResolutionOption(option.Width, option.Height))
            .Append(Localized.RenderPage_CustomOption)
            .ToArray();
    }

    private static (int Width, int Height) GetScaledResolution(int projectWidth, int projectHeight, long targetPixels)
    {
        var scale = Math.Sqrt(targetPixels / (double)((long)projectWidth * projectHeight));
        return (RoundToEven(projectWidth * scale), RoundToEven(projectHeight * scale));
    }

    private static int RoundToEven(double value)
    {
        return Math.Max(2, (int)(Math.Round(value / 2, MidpointRounding.AwayFromZero) * 2));
    }

    private static string BuildResolutionOption(int width, int height) => $"{width}x{height}";

    public string[] ExportOptions_Framerate { get; } =
        ["23.97", "24", "29.97", "30", "44.96", "45", "59.94", "60", "89.91", "90", "119.88", "120", Localized.RenderPage_CustomOption];

    public string[] ExportOptions_BitDepth
    {
        get
        {
            if (HDREnabled)
            {
                return ["10bit"];
            }
            else
            {
                return ["8bit", "10bit", "12bit"];
            }
        }

    }

    public static PostRenderAction GetPlatformPostRenderAction(PostRenderAction action)
        => action == PostRenderAction.Hibernate && (OperatingSystem.IsMacCatalyst() || OperatingSystem.IsMacOS())
            ? PostRenderAction.Standby
            : action;

    public static Dictionary<string, PostRenderAction> PostRenderActionNames = Enum.GetValues<PostRenderAction>()
        .Where(a => GetPlatformPostRenderAction(a) == a)
        .Where(a => a != PostRenderAction.Standby || OperatingSystem.IsWindows()
            || OperatingSystem.IsMacCatalyst() || OperatingSystem.IsMacOS() || OperatingSystem.IsLinux())
        .ToDictionary(a => Localized.DynamicLookup($"RenderPage_PostRenderAction_{a}"), a => a);

    public string[] PostRenderActions { get; } = PostRenderActionNames.Keys.ToArray();

    PostRenderAction _selectedPostRenderAction = PostRenderAction.None;

    public string SelectedPostRenderAction
    {
        get => PostRenderActionNames.ReverseLookup(_selectedPostRenderAction, Localized.RenderPage_PostRenderAction_None) ?? "None";
        set
        {
            if (value is null) return;
            _selectedPostRenderAction = PostRenderActionNames.GetValueOrDefault(value, PostRenderAction.None);
            SetProperty(ref _selectedPostRenderAction, _selectedPostRenderAction);
        }
    }

    public PostRenderAction SelectedPostRenderActionEnum
    {
        get => _selectedPostRenderAction;
        set
        {
            _selectedPostRenderAction = GetPlatformPostRenderAction(value);
            OnPropertyChanged(nameof(SelectedPostRenderAction));
        }
    }

    bool _isCountdownVisible = false;
    public bool IsCountdownVisible
    {
        get => _isCountdownVisible;
        set => SetProperty(ref _isCountdownVisible, value);
    }

    string _countdownText = "";
    public string CountdownText
    {
        get => _countdownText;
        set => SetProperty(ref _countdownText, value);
    }

    string _resoultion = "3840x2160";
    public string Resoultion
    {
        get => _resoultion;
        set
        {
            if (value is null) return;
            if (SetProperty(ref _resoultion, value))
            {
                OnPropertyChanged(nameof(IsCustomResolutionVisible));
                if (!string.IsNullOrWhiteSpace(value) &&
                    value != Localized.RenderPage_CustomOption &&
                    value.Contains('x'))
                {
                    var parts = value.Split('x', 2, StringSplitOptions.TrimEntries);
                    if (parts.Length == 2)
                    {
                        _width = parts[0];
                        _height = parts[1];
                        OnPropertyChanged(nameof(Width));   // ����
                        OnPropertyChanged(nameof(Height));  // ����
                    }
                }
            }
        }
    }

    double _projectFrameRate = 60;
    public double ProjectFrameRate
    {
        get => _projectFrameRate;
        set
        {
            if (SetProperty(ref _projectFrameRate, value))
            {
                OnPropertyChanged(nameof(IsOutputFpsLowerThanProject));
                OnPropertyChanged(nameof(IsOutputFpsHigherThanProject));
            }
        }
    }

    bool _renderSkippedFrames;
    public bool RenderSkippedFrames
    {
        get => _renderSkippedFrames;
        set => SetProperty(ref _renderSkippedFrames, value);
    }

    private bool TryGetParsedFramerate(out double fps)
        => double.TryParse(Framerate, NumberStyles.Float, CultureInfo.InvariantCulture, out fps) && double.IsFinite(fps) && fps > 0;

    public bool IsOutputFpsLowerThanProject =>
        ProjectFrameRate > 0 && TryGetParsedFramerate(out var fps) && fps < ProjectFrameRate - 1e-6;

    public bool IsOutputFpsHigherThanProject =>
        ProjectFrameRate > 0 && TryGetParsedFramerate(out var fps) && fps > ProjectFrameRate + 1e-6;

    string _framerate = "60";
    public string Framerate
    {
        get
        {
            if (_framerate == Localized.RenderPage_CustomOption) return "";
            else return _framerate;
        }
        set
        {
            if (SetProperty(ref _framerate, value))
            {
                OnPropertyChanged(nameof(FramerateDisplay));
                OnPropertyChanged(nameof(IsCustomFramerateVisible));
                OnPropertyChanged(nameof(IsOutputFpsLowerThanProject));
                OnPropertyChanged(nameof(IsOutputFpsHigherThanProject));
            }
        }
    }

    public string FramerateDisplay
    {
        get
        {
            if (ExportOptions_Framerate.Any((x) => x == Framerate)) return Framerate;
            else return Localized.RenderPage_CustomOption;
        }
        set
        {
            if (value is null) return;
            if (value != Localized.RenderPage_CustomOption)
                Framerate = value;
            else if (ExportOptions_Framerate.Contains(Framerate))
                Framerate = "";
        }
    }

    private readonly Dictionary<string, string> _encodingOptions = new()
    {
        [Localized._Default] = "",
        ["H.264 (AVC)"] = "h264",
        ["H.265 (HEVC)"] = "hevc",
        ["AV1"] = "av1",
        ["VP9"] = "libvpx-vp9"
    };
    public string[] ExportOptions_Encoding => [.. _encodingOptions.Keys, Localized.RenderPage_CustomOption];

    string _encodingDisplay = Localized._Default;
    public string EncodingDisplay
    {
        get => _encodingDisplay;
        set
        {
            if (value is null) return;
            if (!ExportOptions_Encoding.Contains(value) || !SetProperty(ref _encodingDisplay, value)) return;
            OnPropertyChanged(nameof(IsCustomEncodingVisible));
            OnPropertyChanged(nameof(Encoding));
        }
    }

    string _customEncoding = "";
    public string CustomEncoding
    {
        get => _customEncoding;
        set
        {
            if (SetProperty(ref _customEncoding, value ?? "")) OnPropertyChanged(nameof(Encoding));
        }
    }

    public bool IsCustomEncodingVisible => EncodingDisplay == Localized.RenderPage_CustomOption;

    public string Encoding
    {
        get => IsCustomEncodingVisible ? CustomEncoding.Trim() : _encodingOptions.GetValueOrDefault(EncodingDisplay, "");
        set
        {
            foreach (var option in _encodingOptions)
            {
                if (option.Value == (value?.Trim() ?? ""))
                {
                    EncodingDisplay = option.Key;
                    return;
                }
            }
            CustomEncoding = value;
            EncodingDisplay = Localized.RenderPage_CustomOption;
        }
    }

    public static Dictionary<string, string> BitRateOptions { get; } = new()
    {
        [Localized.RenderPage_BitRateAuto] = "auto",
        ["5 Mbps"] = "5",
        ["10 Mbps"] = "10",
        ["20 Mbps"] = "20",
        ["30 Mbps"] = "30",
        ["50 Mbps"] = "50",
        ["100 Mbps"] = "100",
        [Localized.RenderPage_CustomOption] = "custom"
    };

    public string[] ExportOptions_BitRate { get; } = BitRateOptions.Keys.ToArray();

    public void ApplyDefaultBitRate()
    {
        CustomBitRateMbps = SettingsManager.GetSetting("render_DefaultCustomBitRateMbps", "");
        BitRateDisplay = BitRateOptions.ReverseLookup(SettingsManager.GetSetting("render_DefaultBitRate", "auto"), Localized.RenderPage_BitRateAuto);
        if (!TryGetFinalVideoBitRate(out _)) BitRateDisplay = Localized.RenderPage_BitRateAuto;
    }

    string _bitRateDisplay = Localized.RenderPage_BitRateAuto;
    public string BitRateDisplay
    {
        get => _bitRateDisplay;
        set
        {
            if (value is null) return;
            if (!ExportOptions_BitRate.Contains(value) || !SetProperty(ref _bitRateDisplay, value)) return;
            OnPropertyChanged(nameof(IsCustomBitRateVisible));
            OnPropertyChanged(nameof(FinalBitRateMbps));
        }
    }

    string _customBitRateMbps = "";
    public string CustomBitRateMbps
    {
        get => _customBitRateMbps;
        set
        {
            if (SetProperty(ref _customBitRateMbps, value ?? "")) OnPropertyChanged(nameof(FinalBitRateMbps));
        }
    }

    public bool IsCustomBitRateVisible => BitRateDisplay == Localized.RenderPage_CustomOption;
    public string FinalBitRateMbps => BitRateDisplay == Localized.RenderPage_BitRateAuto
        ? "" : IsCustomBitRateVisible ? CustomBitRateMbps : BitRateDisplay[..^5];

    public bool TryGetFinalVideoBitRate(out long? bitRate)
        => TryParseVideoBitRate(FinalBitRateMbps, out bitRate);

    public static bool TryParseVideoBitRate(string mbps, out long? bitRate)
    {
        bitRate = null;
        if (string.IsNullOrWhiteSpace(mbps)) return true;
        if (!decimal.TryParse(mbps.Trim(), NumberStyles.AllowDecimalPoint, CultureInfo.CurrentCulture, out var value)
            && !decimal.TryParse(mbps.Trim(), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out value)) return false;
        if (value < 0.000001m || value > long.MaxValue / 1_000_000m) return false;
        bitRate = (long)(value * 1_000_000m);
        return true;
    }

    string _bitDepth = "8bit";
    public string BitDepth
    {
        get
        {
            if (_bitDepth == Localized.RenderPage_CustomOption) return "";
            else return _bitDepth;
        }
        set
        {
            if (SetProperty(ref _bitDepth, value))
            {
                OnPropertyChanged(nameof(BitDepthDisplay));
                OnPropertyChanged(nameof(IsCustomBitDepthVisible));
            }
        }
    }

    public string BitDepthDisplay
    {
        get
        {
            if (ExportOptions_BitDepth.Any((x) => x == BitDepth)) return BitDepth;
            else return Localized.RenderPage_CustomOption;
        }
        set
        {
            if (value is null) return;
            BitDepth = value;
        }
    }

    string _width = "3840";
    public string Width
    {
        get => _width;
        set
        {
            SetProperty(ref _width, value);

        }
    }

    string _height = "2160";
    public string Height
    {
        get => _height;
        set
        {
            SetProperty(ref _height, value);
        }
    }


    public bool IsCustomResolutionVisible => _resoultion == Localized.RenderPage_CustomOption;
    public bool IsCustomFramerateVisible => !ExportOptions_Framerate.Where((x) => x != Localized.RenderPage_CustomOption).Any((x) => x == _framerate);
    public bool IsCustomBitDepthVisible => !ExportOptions_BitDepth.Where((x) => x != Localized.RenderPage_CustomOption).Any((x) => x == _bitDepth);

    public string BuildSummary() =>
        $"{_width}x{_height} @ {_framerate} fps\nEncoder override: {(string.IsNullOrWhiteSpace(Encoding) ? "auto" : Encoding)}\nBitDepth: {_bitDepth}";

    public event PropertyChangedEventHandler? PropertyChanged;
    protected void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    protected bool SetProperty<T>(ref T storage, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(storage, value)) return false;
        storage = value!;
        OnPropertyChanged(name);
        return true;
    }

}
