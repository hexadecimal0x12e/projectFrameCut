using projectFrameCut.Editing;
using Microsoft.Maui.Controls.Shapes;
using Microsoft.Maui.Devices;
using Microsoft.Maui.Storage;
using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using Microsoft.Maui.Layouts;
using Microsoft.Maui.Graphics;

using Path = System.IO.Path;
using Grid = Microsoft.Maui.Controls.Grid;
using Image = Microsoft.Maui.Controls.Image;
using Application = Microsoft.Maui.Controls.Application;
using AssetCardItemViewModel = projectFrameCut.ViewModels.AssetItemViewModel;

using projectFrameCut.Render;
using projectFrameCut.Render.ClipsAndTracks;
using projectFrameCut.Render.Contracts;
using projectFrameCut.Render.RenderAPIBase.Project;
using projectFrameCut.Render.RenderAPIBase.Text;
using projectFrameCut.Render.Text;
using projectFrameCut.Render.Plugin;
using projectFrameCut.Shared;
using projectFrameCut.IntegratedAPIServer;
using projectFrameCut.DraftStuff;
using projectFrameCut.Controls;

using projectFrameCut.Setting.SettingManager;
using projectFrameCut.LivePreview;
using CommunityToolkit.Maui.Views;
using CommunityToolkit.Maui.Core;
using projectFrameCut.Services;
using projectFrameCut.Render.EncodeAndDecode;
using projectFrameCut.Asset;
using projectFrameCut.ViewModels;
using projectFrameCut.Render.Rendering;
using projectFrameCut.Render.Effect;
using System.Runtime;
using projectFrameCut.ApplicationAPIBase.Views.PropertyPanelBuilders;
using projectFrameCut.ApplicationAPIBase.Views.MultiWindowView;
using CommunityToolkit.Maui.Alerts;
using projectFrameCut.ApplicationAPIBase.Helpers;
using projectFrameCut.ApplicationAPIBase.Effect;
using ITransform = projectFrameCut.Render.RenderAPIBase.ClipAndTrack.ITransform;
using projectFrameCut.Render.RenderAPIBase.Plugins;
using System.Reflection;
using projectFrameCut.Render.RenderAPIBase.ClipAndTrack;
using projectFrameCut.Render.RenderAPIBase.EffectAndMixture;
using projectFrameCut.Render.Contracts;
using System.Runtime.InteropServices;
using projectFrameCut.ApplicationAPIBase.Project;
using projectFrameCut.ApplicationAPIBase.Views.TabbedView;
using projectFrameCut.ApplicationAPIBase.Workspace;
using projectFrameCut.ApplicationAPIBase.Workspace.Modules;
using projectFrameCut.InteractableEditor;
using projectFrameCut.Drawing.Processing.Resizing;
using projectFrameCut.Drawing.Base;
using projectFrameCut.ApplicationPluginBase.Effect;
using CommunityToolkit.Maui.Extensions;
using projectFrameCut.ApplicationAPIBase.Plugins;
using projectFrameCut.ApplicationAPIBase.Interaction;
using CommunityToolkit.Maui.Storage;
using System.Security.Cryptography;
using System.Globalization;
using System.Text.Json.Nodes;

#if WINDOWS
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using System.Reflection.Metadata.Ecma335;

#endif

#if iDevices
using Foundation;
using UIKit;
using MobileCoreServices;
#if IOS
using projectFrameCut.Render.HwAccelEngine.Platforms.iOS;
#endif
#endif

#if ANDROID
using projectFrameCut.Render.HwAccelEngine.Platforms.Android;
using projectFrameCut.Render.HwAccelEngine;
using Microsoft.Maui.Platform;
using projectFrameCut.Render.RPCProtocol;
#endif

namespace projectFrameCut;

public partial class DraftPage : ContentPage, IDraftPage
{
    #region const
    public const int ClipHeight = 62;
    const double MinClipWidth = 30.0;
    const double NarrowTrackHeaderWindowThreshold = 720.0;
    const double NarrowTrackHeaderColumnWidth = 88.0;
    const string MaterialIconFontFamily = "Icons";
    const string MaterialIconPlay = "\ue037";
    const string MaterialIconPause = "\ue034";
    const string MaterialIconClose = "\ue5cd";
    public const int SubTrackOffset = 10000;
    internal HashSet<uint> MutedTracks { get; } = [];

    private const string QuickCommandsSetting = "Edit_QuickCommands";
    private const int QuickCommandsSettingVersion = 2;
    private const string EnableQuickCommandShortcutsSetting = "Edit_EnableQuickCommandShortcuts";
    private static readonly string[] DefaultQuickCommandIds =
    [
        "undo",
        "redo",
        "add_clip",
        "copy",
        "paste",
        "export_current_frame",
        "toggle_multiselect",
        "toggle_keyframe"
    ];
    public const string DefaultQuickCommandOption = @"{""version"":2,""commands"":[""undo"",""redo"",""add_clip"",""copy"",""paste"",""export_current_frame"",""toggle_multiselect"",""toggle_keyframe""]}";
    private readonly Dictionary<string, Func<QuickCommandItem?>> _commandRegistry = new(StringComparer.Ordinal);

    private sealed record QuickCommandSettingsPayload(
        [property: JsonPropertyName("version")] int Version,
        [property: JsonPropertyName("commands")] string?[]? Commands);

    public readonly string[] DirectoriesNeeded =
    [
        "saveSlots",
        "assets",
        "proxy"
    ];

    static readonly JsonSerializerOptions savingOpts = DraftImportAndExportHelper.DraftJSONOption;

    public static JsonSerializerOptions DraftJSONOption => savingOpts;
    #endregion

    #region members

    ClipElementUI? _selected = null;
    internal string SelectedTimingTab { get; set; } = "timing";
    readonly HashSet<Guid> _selectedClipIds = [];
    readonly ConcurrentDictionary<Guid, Brush?> _selectedOrigColorByClipId = new();
    private long _selectionUiVersion;
    private readonly List<TimelineClipboardItem> _timelineClipboard = [];
    private bool _timelineClipboardFromCut = false;
    private double _currentFrame = 0;
    public double CurrentFrame => _currentFrame;

    TapGestureRecognizer nopGesture = new(), rulerTapGesture = new(), playheadTapGesture = new();
    PanGestureRecognizer playheadPanGesture = new();

    int trackCount = 0;
    double _startPreviewHeight = 0;
    double tracksZoomOffest = 1d;

    string popupShowingDirection = "none";
    CommunityToolkit.Maui.Views.Popup? _currentCommunityToolkitPopup = null;
    // Parameters for resizing popup when window size changes
    private double _popupHeightRatio = 0;
    private double _popupWidthRatio = 0;
    private Grid? _popupResizeLayer;


    private Size WindowSize = new(500, 500);
    private bool _hasTriedRestoreMainMultiWindowViewState = false;
    private bool _hasAppliedDefaultMainMultiWindowLayout = false;
    private projectFrameCut.ApplicationAPIBase.Workspace.Workspace _workspace = null!;
    private WorkspaceWindowHost _workspaceWindowHost = null!;
    private MultiWindowItem PreviewSubwindow = null!;
    private MultiWindowItem PropertiesSubwindow = null!;
    private MultiWindowItem HistorySubWindow = null!;
    private MultiWindowItem TimelineSubwindow = null!;
    private MultiWindowItem AssetSubwindow = null!;
    private MultiWindowItem ResourcesSubwindow = null!;
    private MultiWindowItem AddClipSubwindow = null!;
    private MultiWindowItem? _lastFocusedNonResourcesWindow;
    private ResourcesPage? _embeddedResourcesPage;
    private TabbedView? _fixedClipInfoTabs;
    private TabbedView? _fixedClipInfoPopupTabs;
    private bool _syncingFixedClipInfoTabs;
    private int _fixedClipInfoVersion;

    private double SnapGridPixels = 10.0;
    private double SnapThresholdPixels = 8.0;
    private bool SnapEnabled = true;
    private Func<int, double, ClipElementUI>? _pendingClipPlacementFactory = null;
    private string? _pendingClipPlacementName = null;
    private Predicate<int>? _pendingClipPlacementTrackFilter = null;
    private Action? _pendingClipPlacementAfterPlacement = null;
    private readonly Dictionary<string, (int Track, double X)> _keyboardMoveOriginalPlacement = new();
    private List<ClipElementUI> _keyboardMoveClips = [];
    private bool _keyboardMoveHasMoved = false;
    private int _keyboardMoveTrackDelta = 0;
    private double _keyboardMovePixelDelta = 0;
    private Microsoft.Maui.Dispatching.IDispatcherTimer? _quickAddLongPressTimer;
    private (int TrackId, double StartX, Point Anchor)? _quickAddPressCandidate;
    private bool _suppressTimelineTapOnce;
    private bool _suppressClipTapOnce;
    private BoxView? _quickAddScrim;
    private View? _quickAddTail;
    private Border? _quickAddMenu;
    private Label? _quickAddErrorLabel;
    private QuickAddSource? _quickAddSource;
    private int _quickAddTrackId;
    private double _quickAddStartX;
    private Point _quickAddAnchor;
    private const double QuickAddCardWidth = 180, QuickAddCardHeight = 160;
    private const double QuickAddHeaderHeight = 44;
    private const double QuickAddCardSpacing = 8, QuickAddCardPadding = 4;
    private BoxView? _draftContextMenuScrim;
    private GraphicsView? _draftContextMenuTail;
    private Border? _draftContextMenu;
    private Point _draftContextMenuAnchor;
    private double _draftContextMenuNaturalHeight;
    private double DraftContextMenuWidth = 300;
    private double DraftContextMenuMaxHeight = 420;
    private const string OverlayPopupExpandAnimationName = "OverlayPopupExpand";
#if WINDOWS
    private Guid? _panAuthorizedClipId = null;
    private Microsoft.UI.Xaml.Controls.ScrollViewer? _timelineTouchViewer;
    private Microsoft.UI.Xaml.Controls.ScrollViewer? _timelineTouchTracksViewer;
    private readonly Dictionary<uint, Windows.Foundation.Point> _timelineTouchPoints = [];
    private readonly Dictionary<uint, Microsoft.UI.Xaml.Input.Pointer> _timelineTouchPointers = [];
    private uint _timelinePinchPointerA;
    private uint _timelinePinchPointerB;
    private double _timelinePinchStartZoom = 1d;
    private double _timelinePinchStartDistance = 1d;
    private bool _timelineTouchZoomActive;
    private bool _timelineTouchScrollDisabled;
    private Microsoft.UI.Xaml.Controls.ScrollMode _timelineSavedHorizontalScrollMode;
    private Microsoft.UI.Xaml.Controls.ScrollMode _tracksSavedVerticalScrollMode;
#endif
    readonly ConcurrentDictionary<Guid, Guid> _ghostByClipId = new();  // original clip ID → ghost clip ID
    readonly ConcurrentDictionary<Guid, Guid> _shadowByClipId = new(); // original clip ID → shadow clip ID


    DenoiseHelper Xdenoiser = new(), Ydenoiser = new();

    private double _playbackStartFrame = 0;
    private string? _nextPlaybackPath = null, _lastPlaybackPath = null;
    private bool _isPreRendering = false;
    private bool _isLivePreviewPlayerEventsHooked = false;
    private Grid? _livePreviewRealtimeHost = null;
    private string? _fullContinuousAudioPath = null;
    private Stopwatch? _continuousAudioStopwatch = null;
    private double _continuousAudioStartFrame = 0;
    private DateTime _lastDynamicPreviewUIUpdate = DateTime.MinValue;

    readonly SemaphoreSlim saveLocker = new(1, 1);
    private readonly object _editingVersionGate = new();
    private int _activeEditingMutations;
    private EditingRevision? _editingVersion;
    private string? _initialEditingChangeReason;
    private CancellationTokenSource? _generatedSoundTrackSyncCts;
    private CancellationTokenSource? _remoteSaveCancellation;

    private bool _historyPanelDirty = true;
    private int _renderProjectPrepared;

    bool AlreadyDisappeared = false;

    ConcurrentDictionary<string, DraftTasks> RunningTasks = new();

    private readonly ConcurrentDictionary<Guid, CancellationTokenSource> _perClipThumbCts = new();
    private static readonly SemaphoreSlim TimelineThumbFileCheckGate = new(4);
    private readonly Dictionary<Guid, OnClipUIPreview> _activeClipPreviews = new();
    internal const int ThumbTargetWidth = 320;

    private bool _hasResolvedInitialPreviewFrame = false;

    private IHistoryGraphProvider? _activeHistoryProvider;
    private RemoteProjectSession? _remoteProjectSession;
    private bool _remoteSessionDetached;
    private int RemoteProjectSyncIntervalMs = 2000;
    private CancellationTokenSource? _remoteProjectMonitorCts;
    private CancellationTokenSource? _localEditingMonitorCts;
    private long _remoteChangePromptedRevision = -1;
    private string _remoteChangePromptedHash = string.Empty;
    private int RenderBackendHealthCheckIntervalMs = 5000;
    private TimeSpan RenderBackendReconnectTimeout = TimeSpan.FromSeconds(30);
    private readonly SemaphoreSlim _renderBackendRestartLock = new(1, 1);
    private CancellationTokenSource? _renderBackendWatchdogCts;
    private DateTime? _renderBackendDisconnectedSinceUtc;
    private int _renderBackendRecoveryPending;
    private int _renderBackendRecoveryFailures;
    private long _renderBackendRetryAfter;
    // Set while navigating to the export page so OnNavigatingFrom can tell a
    // same-project navigation apart from actually closing the project. The value
    // is captured synchronously at the start of OnNavigatingFrom before any await.
    private bool _navigatingToRenderPage;


    DateTime lastSyncTime = DateTime.MinValue;

    #endregion

    #region public members 
    public Border Popup = new();
    public LivePreviewer previewer = new();
    public ClipInfoBuilder infoBuilder;
    public InteractableEditor.InteractableEditor ClipEditor;
    public ILightweightInteractableEditor FastPreviewEditor;
    public ILightweightInteractableEditor PreviewFormEditor;
    public InteractableEditor.DynamicPreview DynamicPreviewProvider;
    private CancellationTokenSource? _dynamicPreviewCts;
    private readonly object _dynamicPreviewCtsLock = new();
    public ProjectAddClipView AddClipView = null!;

    public ProjectJSONStructure ProjectInfo { get; set; }
    public IWorkspace Workspace => _workspace;
    public ConcurrentDictionary<Guid, ClipElementUI> Clips = new();
    public ConcurrentDictionary<int, AbsoluteLayout> Tracks = new();
    public ConcurrentDictionary<string, AssetItem> Assets = new();

    public string WorkingPath { get; set; } = "";
    public event EventHandler<ClipUpdateEventArgs>? OnClipChanged;
    public ConcurrentDictionary<long, DraftPageLogItem> HistoryLogs = new();

    public double SecondsPerFrame { get; set; } = 1 / 30d;
    public double FramePerPixel { get; set; } = 1d;
    public uint ProjectDuration { get; set; } = 0;

    public ICommand AddCommand { get; private set; }
    public ICommand AddTrackCommand { get; private set; }
    public ICommand AddSubTrackCommand { get; private set; }
    public ICommand ExportCommand { get; private set; }
    public ICommand GoRenderCommand { get; private set; }
    public ICommand SettingsCommand { get; private set; }
    public ICommand UndoCommand { get; private set; }
    public ICommand RedoCommand { get; private set; }
    public ICommand SelectCommand { get; private set; }
    public ICommand ShowClipInfoPanelCommand { get; private set; }
    public ICommand SpiltCommand { get; private set; }
    public ICommand SpiltOrCombineCommand { get; private set; }
    public ICommand MoveCommand { get; private set; }
    public ICommand CombineCommand { get; private set; }
    public ICommand DeleteCommand { get; private set; }
    public ICommand CopyCommand { get; private set; }
    public ICommand CutCommand { get; private set; }
    public ICommand PasteCommand { get; private set; }
    public ICommand DuplicateCommand { get; private set; }
    public ICommand SaveCommand { get; private set; }
    public ICommand GotoCommand { get; private set; }
    public ICommand EscapeCommand { get; private set; }
    public ICommand PlayPauseCommand { get; private set; }
    public ICommand PreviousFrameCommand { get; private set; }
    public ICommand NextFrameCommand { get; private set; }
    public ICommand CleanRenderCacheCommand { get; private set; }
    public ICommand RestartBackendCommand { get; private set; }
    public ICommand CreateRpcTokenCommand { get; private set; }
    public ICommand ToggleRemoteHttpRpcCommand { get; private set; }
    public ICommand ArrowRightCommand { get; private set; }
    public ICommand ArrowLeftCommand { get; private set; }
    public ICommand ArrowUpCommand { get; private set; }
    public ICommand ArrowDownCommand { get; private set; }
    public ICommand ReturnCommand { get; private set; }
    public ICommand ExitNoSaveCommand { get; private set; }
    public ICommand ExitCommand { get; private set; }
    public ICommand ManageWindowCommand { get; private set; }
    public ICommand ShowAssetPanelCommand { get; private set; }
    public ICommand ShowResourcesPanelCommand { get; private set; }
    public ICommand ResetMultiWindowViewCommand { get; private set; }
    public ICommand TogglePreviewFormCommand { get; private set; }
    public ICommand AddTransformToNeighborsCommand { get; private set; }
    public ICommand AddHorizontalReferenceLineCommand { get; private set; }
    public ICommand AddVerticalReferenceLineCommand { get; private set; }
    public ICommand ClearReferenceLinesCommand { get; private set; }
    public ICommand ManageReferenceLinesCommand { get; private set; }
    public ICommand ZoomCommand { get; private set; }
    public ICommand SetTimelineScrollLockCommand { get; private set; }
    public ICommand ToggleKeyframeRecordingCommand { get; private set; }
    public ICommand ToggleLockScrollViewAfterSelectionCommand { get; private set; }
    public ICommand ToggleMultiSelectCommand { get; private set; }
    public ICommand ToggleReverseScrollLockKeyBehaviorCommand { get; private set; }
    public ICommand TimelineScrollCommand { get; private set; }
    public ICommand FollowPlayheadCommand { get; private set; }
    public ICommand ConfigureQuickCommandSlotCommand { get; private set; }
    public ICommand ManageQuickCommandsCommand { get; private set; }
    public ICommand ShowCommandPanelCommand { get; private set; }
    public ICommand ExportCurrentFrameCommand { get; private set; } = null!;
    public ICommand ExportSelectedClipFrameCommand { get; private set; } = null!;
    public ObservableCollection<QuickCommandItem> QuickCommands { get; } = [];
    public ObservableCollection<QuickCommandSlot> QuickCommandSlots { get; } = [];

    public bool _ShouldShowClipMoveControlInCenterInfoBar => !IsMobileForm || SelectedClip is null;
    public bool _ShouldShowCenterCompactControlGrid => IsMobileForm && SelectedClip is not null;
    public bool IsClipMoving
    {
        get;
        set
        {
            if (field == value)
            {
                return;
            }

            field = value;
            OnPropertyChanged(nameof(IsClipMoving));
        }
    } = false;
    public bool SelectedAnyClip => _selected is not null || _selectedClipIds.Count > 0;
    public ClipElementUI? SelectedClip => _selected;
    public event EventHandler? SelectedClipChanged;
    public bool UnNullUseCompactLayout => IsMobileForm;
    public bool IsPopupShowing => Popup.IsVisible;
    public bool IsTimelineScrollEnabled { get; set { if (field == value) return; field = value; OnPropertyChanged(nameof(IsTimelineScrollEnabled)); RefreshToggleCommandStates(); } }
    public bool AllowExit { get; set; } = true;
    public bool ProjectPageOnlyMode { get; set; } = false;
    public bool BetterAccessibilityMode { get; set; } = false;
    #endregion

    #region options
    public string ProjectName { get; set { field = value; OnPropertyChanged(); } } = "Unknown project";
    public bool ShowShadow { get; set; } = true;
    public bool LogUIMessageToLogger { get; set; } = false;
    public bool Denoise { get; set; } = false;
    public Guid CurrentSnapshotID { get; set; } = Guid.Empty;
    public bool IsReadonly { get; set; } = false;
    public bool IsRemoteProject => _remoteProjectSession is not null;
    internal RemoteProjectSession? RemoteSession => _remoteProjectSession;
    internal EditingSessionRole SessionRole => _remoteProjectSession?.SessionRole ?? EditingSessionRole.Owner;
    internal bool IsSessionOwner => EditingClient is not null && SessionRole == EditingSessionRole.Owner;
    internal bool HasRemoteExternalSourceSelection => _remoteProjectSession?.HasExternalSourceSelection == true;
    /// <summary>The local daemon or a local pipe/socket RPC server shares this machine's filesystem, so local assets can be referenced as well as copied.</summary>
    internal bool CanReferenceLocalAssets => !IsRemoteProject || _remoteProjectSession?.IsLocalAssets == true;
    internal bool IsSplitRendering => _remoteProjectSession?.LocalRenderRoot is not null;
    private bool UsesLocalRenderBackend => !IsRemoteProject || IsSplitRendering;
    public TimeSpan SyncCooldown { get; set; } = TimeSpan.FromMilliseconds(500);
    public bool AlwaysShowToolbarBtns { get; set; }
    public bool ShowBackendConsole { get; set; } = false;
    public bool LoadProjectPlugins
    {
        get => field;
        set
        {
            if (field == value) return;
            field = value;
            previewer.DisableProjectPlugins = !value;
        }
    } = true;
    public int LiveVideoPreviewBufferLength { get; set; } = 50;
    public int LivePreviewResolutionFactor { get; set; } = 15;
    public int DefaultPreviewWidth { get; set; } = 1280;
    public int DefaultPreviewHeight { get; set; } = 720;
    public string ProxyOption { get; set; }
    public double PreviewAreaHeight { get; set; } = 250;
    public bool AutoSavePreviewAreaHeight { get; set; } = true;
    /// <summary>Initial form override. Use SwitchFormAsync to change the active form.</summary>
    public bool? UseCompactLayout { get; set; } = null;
    public bool IsFixedLayout { get; set; }
    public int QuickCommandSlotCount { get; set; } = DeviceInfo.Idiom switch
    {
        var t when t == DeviceIdiom.Desktop => 8,
        var t when t == DeviceIdiom.Tablet => 6,
        var t when t == DeviceIdiom.Phone => 3,
        _ => 8
    };
    public bool LockScrollViewAfterSelection { get { return field; } set { if (field == value) return; field = value; OnPropertyChanged(nameof(LockScrollViewAfterSelection)); RefreshToggleCommandStates(); } }
    public bool EnableClipInfoPopup { get; set; }
    public bool UseCommunityToolkitPopupInsteadOfOverlayLayer { get { return (OperatingSystem.IsMacCatalyst() || OperatingSystem.IsIOS()) || field; } set; }
    public bool MultiSelectEnabled { get { return field; } set { if (field == value) return; field = value; OnPropertyChanged(nameof(MultiSelectEnabled)); RefreshToggleCommandStates(); } }
    public bool IsPopupClosableByTapBackground { get; set; } = true;
    public bool UseDynamicPreview
    {
        get => field;
        set
        {
            if (field == value) return;
            field = value;
            SwitchPreviewEditorHost();
        }
    } = true;
    public bool UseLightweightDynamicPreviewHost
    {
        get => field;
        set
        {
            if (field == value) return;
            field = value;
            SwitchPreviewEditorHost();
        }
    }
    public int DynamicPreviewTimeout { get; set; } = 4096;
    private bool _propertyPreviewTimedOut;
    private readonly SemaphoreSlim _propertyPreviewLock = new(1, 1);
    private int _propertyPreviewVersion;
    public bool ReverseScrollLockKeyBehavior { get { return field; } set { if (field == value) return; field = value; OnPropertyChanged(nameof(ReverseScrollLockKeyBehavior)); RefreshToggleCommandStates(); } } = false;
    public bool EnableTimelineQuickAdd { get; set; } = false;
    internal bool AllowUnauthorizedRpcStaticIdPipe { get; set; } = MauiProgram.AllowUnauthorizedRpcStaticIdPipe;
    public bool IsKeyframeRecordingEnabled
    {
        get => ClipEditor?.EnableKeyframeRecording ?? false;
        set
        {
            if (ClipEditor is null || ClipEditor.EnableKeyframeRecording == value) return;
            ClipEditor.EnableKeyframeRecording = value;
            OnPropertyChanged();
            RefreshToggleCommandStates();
        }
    }

    #endregion

    #region init
#pragma warning disable CS8618
    public DraftPage()
    {
        RegisterCommands();
        InitializeComponent();
        RegisterImageColorPickerExtension();
        BindingContext = this;
        UpdateExternalRpcUi(ExternalRpcPipeSettings.Load(MauiProgram.BasicDataPath).AllowExternalRPC);
        InitializeQuickCommands();
        RegisterAddTrackButtonGestures();
        if (!BetterAccessibilityMode) DisableTabFocusOnWindows(AddTrackButton);
        SetPlayPauseIconToPlay();
        SetStateBusy();
        SetStatusText(Localized.DraftPage_PleaseWait);
        ClipEditor = new InteractableEditor.InteractableEditor { IsVisible = true, HorizontalOptions = LayoutOptions.Fill, VerticalOptions = LayoutOptions.Fill };
        InitializeLightweightPreviewEditors();
        DynamicPreviewProvider = new InteractableEditor.DynamicPreview();
        DynamicPreviewProvider.ClipInitializationFailed += OnClipInitializationFailed;
        DynamicPreviewProvider.ClipInitializationRecovered += OnClipInitializationRecovered;
        ClipEditorHost.Content = ClipEditor;
        ClipEditor.SetRealtimePreviewContent(EnsureRealtimePreviewHost());
        ApplyClipEditorPreviewOverlayMode();
        ClipEditor.Init(OnClipEditorUpdate, 1920, 1080);
        ClipEditor.SetAssets(Assets);
        ClipEditor.ConfigurePreviewRefresh(RefreshPreviewFromCurrentProviderAsync);
        ClipEditor.ConfigureFullScreenPreview(() => SwitchFormAsync(DraftPageForm.Preview));
        ClipEditor.ConfigureOverviewImageSource(RenderOverviewImageSourceAsync);
        ClipEditor.ConfigureManageReferenceLinesRequested(() =>
        {
            ShowManageReferenceLinesPopup(ClipEditor, async (v) => await Dispatcher.DispatchAsync(async () => await ShowAPopup(new ScrollView { Content = v }, mode: "dialog")), async () => await Dispatcher.DispatchAsync(async () => await HidePopup()));
        });
        ClipEditor.ConfigureDefaultColorPickerRequested(currentColor =>
        {
            _ = ShowReferenceLineColorPicker(currentColor);
        });
        ClipEditor.ConfigureOverlayClipTap(OnClipEditorOverlayTappedAsync);
        ClipEditor.ConfigureOverlayClipDoubleTap(OnClipEditorOverlayDoubleTappedAsync);
        ClipEditor.ConfigureBlankAreaTap(OnClipEditorBlankAreaTappedAsync);
        ClipEditor.ConfigureKeyframeCandidateCaptured(OnClipEditorKeyframeCandidateCaptured);
        ClipEditor.ConfigureGetClipInstanceCallback(OnGetClipInstanceCallback);
        ConfigureVectorHandles();
        HookPreviewSurfaceSizeSync();
        OverlayLayer.IsVisible = false;
#if ANDROID
        OverlayLayer.InputTransparent = false;
#endif
        ApplyUnauthorizedRpcWarning();
        ClipEditorHost.InputTransparent = false;

        TrackCalculator.HeightPerTrack = ClipHeight;
        infoBuilder = new ClipInfoBuilder(this);
        var page = this;
        AddClipView = new ProjectAddClipView(ref page);
        AddATrack(0);
        ProjectInfo = new ProjectJSONStructure();
        RulerLayout.Drawable = new TimelineRulerDrawable(this);
        InitializeWorkspace();
    }

    public DraftPage(ProjectJSONStructure info, ConcurrentDictionary<Guid, ClipElementUI> clips, ConcurrentDictionary<string, AssetItem> assets, int initialTrackCount, string workingDir, string title = "Untitled draft", bool isReadonly = false)
        : this(info, clips, assets, initialTrackCount, workingDir, title, isReadonly, false)
    {
    }

    internal DraftPage(ProjectJSONStructure info, ConcurrentDictionary<Guid, ClipElementUI> clips, ConcurrentDictionary<string, AssetItem> assets,
        int initialTrackCount, string workingDir, string title, bool isReadonly, bool deferLoadedUiInitialization,
        IEnumerable<uint>? mutedTracks = null, RemoteProjectSession? remoteSession = null)
#pragma warning restore CS8618
    {
        ArgumentNullException.ThrowIfNull(info, nameof(info));
        ArgumentNullException.ThrowIfNull(clips, nameof(clips));
        _remoteProjectSession = remoteSession;
        if (remoteSession is not null)
        {
            previewer.RpcClient = remoteSession.Client;
            previewer.LocalProjectRoot = remoteSession.GetArtifactCacheRoot(info.ProjectUniqueId);
            previewer.RenderProjectRoot = remoteSession.LocalRenderRoot ?? remoteSession.ProjectRoot;
            previewer.UseLocalRenderCache = IsSplitRendering;
            if (IsSplitRendering) previewer.FindCachedSource = remoteSession.FindCachedSource;
        }
        previewer.AllowedExternalSourcesProvider = GetRenderExternalSourceApprovals;
        BindingContext = this;
        ProjectInfo = info;
        ProjectInfo.NormallyExited = false;
        ProjectInfo.UserDefinedProperties ??= new();
        SecondsPerFrame = ProjectInfo.TargetFrameRate > 0 ? 1d / ProjectInfo.TargetFrameRate : 1d / 30d;
        CurrentSnapshotID = ProjectInfo.LastSnapshotID;
        WorkingPath = workingDir;
        if (!IsRemoteProject && Directory.Exists(workingDir)) Environment.CurrentDirectory = workingDir;
        RegisterCommands();
        InitializeComponent();
        RegisterImageColorPickerExtension();
        RulerLayout.Drawable = new TimelineRulerDrawable(this);
        LogDiagnostic($"Initialized timeline ruler at {ProjectInfo.TargetFrameRate} fps.");
        UpdateExternalRpcUi(ExternalRpcPipeSettings.Load(MauiProgram.BasicDataPath).AllowExternalRPC);
        InitializeQuickCommands();
        RegisterAddTrackButtonGestures();
        if (!BetterAccessibilityMode) DisableTabFocusOnWindows(AddTrackButton);
        SetPlayPauseIconToPlay();
        SetStateBusy();
        SetStatusText(Localized.DraftPage_PleaseWait);
        ClipEditor = new InteractableEditor.InteractableEditor { IsVisible = true, HorizontalOptions = LayoutOptions.Fill, VerticalOptions = LayoutOptions.Fill };
        InitializeLightweightPreviewEditors();
        DynamicPreviewProvider = new InteractableEditor.DynamicPreview();
        DynamicPreviewProvider.ClipInitializationFailed += OnClipInitializationFailed;
        DynamicPreviewProvider.ClipInitializationRecovered += OnClipInitializationRecovered;
        ClipEditorHost.Content = ClipEditor;
        ClipEditor.Init(OnClipEditorUpdate, 1920, 1080);
        ClipEditor.SetRealtimePreviewContent(EnsureRealtimePreviewHost());
        ClipEditor.ConfigurePreviewRefresh(RefreshPreviewFromCurrentProviderAsync)
                  .ConfigureFullScreenPreview(() => SwitchFormAsync(DraftPageForm.Preview))
                  .ConfigureOverviewImageSource(RenderOverviewImageSourceAsync)
                  .ConfigureOverlayClipTap(OnClipEditorOverlayTappedAsync)
                  .ConfigureOverlayClipDoubleTap(OnClipEditorOverlayDoubleTappedAsync)
                  .ConfigureBlankAreaTap(OnClipEditorBlankAreaTappedAsync)
                  .ConfigureKeyframeCandidateCaptured(OnClipEditorKeyframeCandidateCaptured)
                  .ConfigureGetClipInstanceCallback(OnGetClipInstanceCallback)
                  .ConfigureReferenceLinesChanged(() =>
                  {
                      ProjectInfo.Properties["ReferenceLines"] = ClipEditor.GetReferenceLinesJson();
                      SetStateOK(Localized.DraftPage_EverythingFine);
                      return Task.CompletedTask;
                  })
                 .ConfigureManageReferenceLinesRequested(() =>
                  {
                      ShowManageReferenceLinesPopup(ClipEditor, async (v) => await Dispatcher.DispatchAsync(async () => await ShowAPopup(new ScrollView { Content = v }, mode: "dialog")), async () => await Dispatcher.DispatchAsync(async () => await HidePopup()));
                  })
                  .ConfigureDefaultColorPickerRequested((currentColor) =>
                  {
                      _ = ShowReferenceLineColorPicker(currentColor);
                  })
                  .SetAssets(Assets);

        ConfigureVectorHandles();
        ApplyClipEditorPreviewOverlayMode();
        HookPreviewSurfaceSizeSync();

        OverlayLayer.IsVisible = false;
#if ANDROID
        OverlayLayer.InputTransparent = false;
#endif
        ApplyUnauthorizedRpcWarning();

        Clips = clips;
        Assets = assets ?? new();
        // The fluent editor setup above runs before the constructor assigns the loaded asset map.
        // Rebind assets immediately. Clips are bound after their track views have been created,
        // because binding can synchronously request render instances from the track UI.
        ClipEditor.SetAssets(Assets);
        Tracks = new ConcurrentDictionary<int, AbsoluteLayout>();
        trackCount = initialTrackCount;
        ProjectName = ProjectInfo.ProjectName ??= title;
        IsReadonly = isReadonly;
        if (mutedTracks is not null) MutedTracks.UnionWith(mutedTracks);

        var page = this;
        infoBuilder = new ClipInfoBuilder(this);
        AddClipView = new ProjectAddClipView(ref page);
        TrackCalculator.HeightPerTrack = ClipHeight;


        if (!deferLoadedUiInitialization)
        {
            InitializeLoadedUiAsync(false).GetAwaiter().GetResult();
        }
    }

    internal async Task InitializeLoadedUiAsync(bool yieldToDispatcher, CancellationToken cancellationToken = default)
    {
        int completed = 0;
        var trackIds = Clips.Values.Select(c => c.origTrack ?? 0)
            .Concat(MutedTracks.Where(id => id <= int.MaxValue).Select(id => (int)id))
            .Concat(ReadAnnotations().Select(a => a.TrackId).Where(id => id >= 0))
            .ToArray();
        var maxMainTrack = trackIds.Where(id => id < SubTrackOffset).DefaultIfEmpty(0).Max();
        for (int i = 0; i <= maxMainTrack; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            AddATrack(i);
            if (yieldToDispatcher && ++completed % 4 == 0) await Task.Delay(1, cancellationToken);
        }
        var maxSubTrack = trackIds.Where(id => id >= SubTrackOffset).DefaultIfEmpty(SubTrackOffset - 1).Max();
        for (int i = SubTrackOffset; i <= maxSubTrack; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            AddASubTrack(i);
            if (yieldToDispatcher && ++completed % 4 == 0) await Task.Delay(1, cancellationToken);
        }
        foreach (var kv in Clips.OrderBy(kv => kv.Value.origTrack ?? 0).ThenBy(kv => kv.Value.origX))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var item = kv.Value;
            int t = item.origTrack ?? 0;
            if (!Tracks.ContainsKey(t)) AddATrack(t);
            AddAClip(item, false);
            RegisterClip(item, false);
            if (yieldToDispatcher && ++completed % 4 == 0) await Task.Delay(1, cancellationToken);
        }
        NormalizeLoadedClipFrameSemantics();
        cancellationToken.ThrowIfCancellationRequested();
        if (yieldToDispatcher) await Task.Delay(1, cancellationToken);
        await UpdateAdjacencyForTrack(cancellationToken);
        UpdateTimelineWidth();
        RefreshAnnotationMarkers();
        // Preview initialization can be slow (especially for vector content), so make the editor's
        // clip map available before the page becomes interactive, but only after every clip has a
        // corresponding element in Tracks.
        _ = ClipEditor.UpdateClips(Clips);
        cancellationToken.ThrowIfCancellationRequested();
        if (yieldToDispatcher) await Task.Delay(1, cancellationToken);
        await InitializeWorkspaceAsync(yieldToDispatcher, cancellationToken);
    }

    private async Task CreateRpcTokenAsync()
    {
        try
        {
            if (AlreadyDisappeared) return;
            if (AllowUnauthorizedRpcStaticIdPipe)
            {
                if (string.IsNullOrWhiteSpace(WorkingPath)) throw new InvalidOperationException("No local project is open.");
                var staticToken = ComputeStaticIdRpcPipeToken(WorkingPath);
                if (!string.IsNullOrWhiteSpace(await DisplayPromptAsync(Localized._Info, Localized.DraftPage_CreateRpcToken_SuccessUnauthCopy, Localized.DraftPage_MenuBar_Edit_Copy, Localized._OK, staticToken, staticToken.Length, Keyboard.Text, staticToken)))
                    await Microsoft.Maui.ApplicationModel.DataTransfer.Clipboard.SetTextAsync(staticToken);
                return;
            }
            ExternalRpcPipeSettings.EnsureAllowed(MauiProgram.BasicDataPath);
            if (IsRemoteProject && !(IsSplitRendering && _remoteProjectSession?.IsLocalDaemon == true))
                throw new NotSupportedException("External pipes must be created on the local render backend.");
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var client = GetRenderWorkerClient() ?? throw new InvalidOperationException("The render RPC backend is unavailable.");
            var editing = ProjectEditing ?? throw new InvalidOperationException("No editing project is open.");
            var sessionId = await EnsureGuiRpcSessionAsync(client, timeout.Token);
            var token = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
            await editing.CreateAdditionalPipeAsync(token, timeout.Token);
            CreateAdditionalPipeResponse result;
            try
            {
                result = await client.CreateGuiProjectPipeAsync(new CreateGuiProjectPipeRequest { SessionId = sessionId, Token = token }, timeout.Token);
            }
            catch
            {
                try { await editing.RevokeAdditionalPipeAsync(token, CancellationToken.None); }
                catch (Exception ex) { Log(ex, "Revoke incomplete external RPC pipe", this); }
                throw;
            }
            if (AlreadyDisappeared) return;
            ExternalRpcPipeSettings.EnsureAllowed(MauiProgram.BasicDataPath);
            if (await DisplayAlertAsync(Localized._Warn, Localized.DraftPage_CreateRpcToken_Warn, Localized._Confirm, Localized._Cancel) && !string.IsNullOrWhiteSpace(await DisplayPromptAsync(Localized._Info, Localized.DraftPage_CreateRpcToken_SuccessCopy, Localized.DraftPage_MenuBar_Edit_Copy, Localized._OK, result.Prefix, result.Prefix.Length, Keyboard.Text, result.Prefix)))
            {
                ExternalRpcPipeSettings.EnsureAllowed(MauiProgram.BasicDataPath);
                await Microsoft.Maui.ApplicationModel.DataTransfer.Clipboard.SetTextAsync(result.Prefix);
            }
        }
        catch (Exception ex)
        {
            Log(ex, "Create external RPC token", this);
            if (!AlreadyDisappeared)
                await DisplayAlertAsync(Localized._Error, Localized.DraftPage_CreateRpcTokenFailed, Localized._OK);
        }
    }

    private void RegisterCommands()
    {
        calculationPages.Add(new WeakReference<DraftPage>(this));
        AddCommand = new Command(() => AddClip_Clicked(this, EventArgs.Empty));
        AddTrackCommand = new Command(() => AddTrack(false));
        AddSubTrackCommand = new Command(() => AddTrack(true));
        ExportCommand = new Command(() => OnExportedClick(this, EventArgs.Empty));
        ExportCurrentFrameCommand = new Command(async () => await ExportCurrentFrameAsync(false));
        ExportSelectedClipFrameCommand = new Command(async () => await ExportCurrentFrameAsync(true));
        GoRenderCommand = new Command(() => OnExportedClick(this, EventArgs.Empty));
        SettingsCommand = new Command(() => SettingsClick(this, EventArgs.Empty));
        UndoCommand = new Command(async () => await UndoChanges());
        RedoCommand = new Command(async () => await RedoChanges());
        SelectCommand = new Command(async () => await SelectAClip());
        ShowClipInfoPanelCommand = new Command(async () => { if (_selectedClipIds.Count == 1) await ShowAPopup(clip: _selected, border: _selected?.Clip); else SetStateFail(Localized.DraftPage_SelectExactlyOneToContinue); });
        SpiltCommand = new Command(() => Split_Clicked(this, EventArgs.Empty));
        SpiltOrCombineCommand = new Command(async () => { if (MultiSelectEnabled) await CombineSelection(); else Split_Clicked(this, null!); });
        CombineCommand = new Command(async () => await CombineSelection());
        MoveCommand = new Command(async () => await MoveSelection());
        DeleteCommand = new Command(() => DeleteAClip());
        CopyCommand = new Command(() => CaptureSelectionToClipboard(false));
        CutCommand = new Command(async () => await CutSelectionAsync());
        PasteCommand = new Command(async () => await PasteClipboardAsync());
        DuplicateCommand = new Command(async () => await DuplicateSelectionAsync());
        SaveCommand = new Command(() => OnRefreshButtonClicked(this, EventArgs.Empty));
        GotoCommand = new Command(async () => await GotoButtonClicked());
        PlayPauseCommand = new Command(async () => PlayPauseButton_Clicked(this, EventArgs.Empty));
        PreviousFrameCommand = new Command(async () => await MovePlayhead(-1));
        NextFrameCommand = new Command(async () => await MovePlayhead(1));
        CleanRenderCacheCommand = new Command(async () => await CleanRenderCache());
        RestartBackendCommand = new Command(async () => await RestartRenderBackendAsync(showErrorDialog: true));
        CreateRpcTokenCommand = new Command(async () => await CreateRpcTokenAsync());
        ToggleRemoteHttpRpcCommand = new Command(async () => await ShowRemoteHttpRpcPopupAsync());
        ArrowLeftCommand = new Command(async () => await HandleMoveArrowAsync(-SnapGridPixels, 0));
        ArrowRightCommand = new Command(async () => await HandleMoveArrowAsync(SnapGridPixels, 0));
        ArrowUpCommand = new Command(async () => await HandleMoveArrowAsync(0, -1));
        ArrowDownCommand = new Command(async () => await HandleMoveArrowAsync(0, 1));
        ExitNoSaveCommand = new Command(async () => await Exit(false));
        ExitCommand = new Command(async () => await Exit(true));
        ManageWindowCommand = new Command<string?>(ExecuteManageWindowCommand);
        ShowAssetPanelCommand = new Command(async () => await ShowAssetPanelAsync());
        ShowResourcesPanelCommand = new Command(async () => await ShowResourcesPanelAsync());
        ResetMultiWindowViewCommand = new Command(() => ResetLayout());
        TogglePreviewFormCommand = new Command(async () => await TogglePreviewFormAsync());
        ZoomCommand = new Command<string?>(async (param) => await Task.FromResult(param switch { "+" => PerformZoom(1.2), "0" => PerformZoom(1.0 / tracksZoomOffest), "-" => PerformZoom(1.0 / 1.2), _ => -1 }));
        AddHorizontalReferenceLineCommand = new Command(() =>
        {
            ClipEditor.AddAReferenceLine(InteractableEditor.InteractableEditor.ReferenceLineOrientation.Horizontal);
            SetStatusText(Localized.DraftPage_MenuBar_View_ReferenceLines_AddHint);
        });
        AddVerticalReferenceLineCommand = new Command(() =>
        {
            ClipEditor.AddAReferenceLine(InteractableEditor.InteractableEditor.ReferenceLineOrientation.Vertical);
            SetStatusText(Localized.DraftPage_MenuBar_View_ReferenceLines_AddHint);
        });
        ClearReferenceLinesCommand = new Command(() => ClipEditor.ClearReferenceLines());
        ManageReferenceLinesCommand = new Command(() => { ShowManageReferenceLinesPopup(ClipEditor, async (v) => await Dispatcher.DispatchAsync(async () => await ShowAPopup(new ScrollView { Content = v }, mode: "dialog")), async () => await Dispatcher.DispatchAsync(async () => await HidePopup())); });
        SetTimelineScrollLockCommand = new Command(() => ToggleTimelineScroll());
        ToggleKeyframeRecordingCommand = new Command(() => IsKeyframeRecordingEnabled = !IsKeyframeRecordingEnabled);
        ToggleLockScrollViewAfterSelectionCommand = new Command(() => LockScrollViewAfterSelection = !LockScrollViewAfterSelection);
        ToggleMultiSelectCommand = new Command(() => MultiSelectEnabled = !MultiSelectEnabled);
        ToggleReverseScrollLockKeyBehaviorCommand = new Command(() => ReverseScrollLockKeyBehavior = !ReverseScrollLockKeyBehavior);
        TimelineScrollCommand = new Command<string>(async (i) =>
        {
            if (double.TryParse(i, out var offset))
                await HandleMoveArrowAsync(offset, 0, invertScrollLockBehavior: true);
        });
        FollowPlayheadCommand = new Command(async () => await ScrollTimelineToPlayhead());
        ConfigureQuickCommandSlotCommand = new Command<int>(async index => await ConfigureQuickCommandSlotAsync(index));
        ManageQuickCommandsCommand = new Command(async () => await ShowQuickCommandManagerAsync());
        ShowCommandPanelCommand = new Command(async () => await ShowCommandPanelAsync());

        EscapeCommand =
            new Command(async () =>
            {
                if (IsPreviewForm && _previewFormFullScreen)
                {
                    SetPreviewFormFullScreen(false);
                }
                else if (IsClipMoving)
                {
                    CancelPendingClipPlacement();
                    SetStateOK();
                    SetStatusText(Localized.DraftPage_Tasks_Status_Canceled);
                }
                else if (_pendingClipPlacementFactory is not null)
                {
                    CancelPendingClipPlacement();
                    SetStateOK();
                    SetStatusText(Localized.DraftPage_Tasks_Status_Canceled);
                }
                else if (ClipEditor.IsPlacingReferenceLine)
                {
                    ClipEditor.AddAReferenceLine(null);
                    SetStateOK();
                    SetStatusText(Localized.DraftPage_Tasks_Status_Canceled);
                }
                else if (_draftContextMenu is not null)
                {
                    HideDraftContextMenu();
                }
                else if (_quickAddMenu is not null)
                {
                    HideQuickAddMenu();
                }
                else if (popupShowingDirection != "none")
                {
                    await HidePopup();
                }
                else if (SelectedAnyClip)
                {
                    UnSelectTapGesture_Tapped(this, null!);
                }

            });

        ReturnCommand =
            new Command(async () =>
            {
                if (IsClipMoving)
                {
                    await ConfirmKeyboardMoveAsync();
                }

            });


    }

    private static void DisableTabFocusOnWindows(View? view)
    {
#if WINDOWS
        if (view is null)
        {
            return;
        }

        void Apply()
        {
            if (view.Handler?.PlatformView is Microsoft.UI.Xaml.FrameworkElement fe)
            {
                fe.IsTabStop = false;
            }
        }

        view.HandlerChanged += (_, _) => Apply();
        Apply();
#endif
    }

    private bool Inited = false;

    public Task PostInit() => PostInit(CancellationToken.None);

    internal async Task PostInit(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (Inited) return;
        Inited = true;
        if (!IsRemoteProject) previewer.LocalProjectRoot = WorkingPath;
        ProjectCachePaths.Initialize(previewer.ProjectRoot, ProjectInfo.ProjectName);
        if (ProjectCachePaths.TakeRedirectError(previewer.ProjectRoot) is { } cacheError)
        {
            var dialogHost = Window?.Page ?? App.Current?.Windows.FirstOrDefault()?.Page ?? this;
            await dialogHost.DisplayAlertAsync(Localized._Warn,
                $"{SettingsManager.SettingLocalizedResources.General_ProjectCache_Fallback}\n{cacheError.Message}", Localized._OK).WaitAsync(cancellationToken);
        }
#if WINDOWS || LINUX
        projectFrameCut.Render.HwAccelEngine.AcceleratorsManager.UseExternalBackend = IsRemoteProject
            ? !IsSplitRendering || RenderServerProcessManager.SupportsCliRenderProcess
            : RenderServerProcessManager.SupportsCliRenderProcess;
#endif
        await _workspace.StartAsync(cancellationToken);
        if (ResourcesSubwindow is not null && MainMultiWindowView.Children.Contains(ResourcesSubwindow))
            _ = Dispatcher.DispatchAsync(() => _embeddedResourcesPage?.EnsureEmbeddedInitializedAsync() ?? Task.CompletedTask);
        if (!IsRemoteProject && GetEditingVersion()?.IsDirty == true)
            _workspace.GetModule<ProjectModule>().MarkDirty(_initialEditingChangeReason);
        if (!IsRemoteProject && ProjectEditing is not null)
        {
            _localEditingMonitorCts = new();
            _ = MonitorLocalEditingChangesAsync(_localEditingMonitorCts.Token);
        }
        if (ProjectEditing is not null)
        {
            SeedKnownServerClips(Clips.Keys);
            _ = RefreshClipLocksAsync();
        }
        OnClipChanged += ForwardClipChangeToWorkspace;
        SelectedClipChanged += ForwardSelectionToWorkspace;

        ApplyClipEditorPreviewOverlayMode();

        string dynamicPreviewCacheRoot = IsRemoteProject && !IsSplitRendering
            ? ProjectCachePaths.GetRoot(previewer.ProjectRoot)
            : ProjectCachePaths.ResolvePath(previewer.ProjectRoot, "thumbs/clipLocalFallback");
        if (IsRemoteProject)
        {
            Directory.CreateDirectory(dynamicPreviewCacheRoot);
        }
        DynamicPreview.DiskCacheRoot = dynamicPreviewCacheRoot;

        previewWidth = ProjectInfo.RelativeWidth;
        previewHeight = ProjectInfo.RelativeHeight;
        previewer.ProjectRelativeWidth = ProjectInfo.RelativeWidth;
        previewer.ProjectRelativeHeight = ProjectInfo.RelativeHeight;
        previewer.targetFrameRate = Math.Max(1, (int)ProjectInfo.TargetFrameRate);
        previewer.ProjectJson = JsonSerializer.Serialize(ProjectInfo, savingOpts);
        previewer.TempPath = ProjectCachePaths.ResolvePath(previewer.ProjectRoot, "thumbs");
        previewer.ProjectName = ProjectName;
        previewer.ProjectAssetsProvider = () => Assets;
        DynamicPreviewProvider.SetLivePreviewer(ref previewer!);
        ClipEditor.ConfigurePreviewVolume(previewer.PreviewVolume, ApplyPreviewVolumeAsync);
        DynamicPreviewProvider.ProjectHdrEnabled = () => ProjectInfo.Properties.TryGetValue("EnableHDR", out var hdr) && bool.TryParse(hdr, out var enabled) && enabled;
        ClipEditor.ProjectHdrEnabled = DynamicPreviewProvider.ProjectHdrEnabled;
        DynamicPreviewProvider.PreviewWarmupSeconds = SettingsManager.GetSettingAs("Edit_PreviewWarmupSeconds", 5, 5);
        DynamicPreviewProvider.PreviewWarmupEnabled = SettingsManager.IsBoolSettingTrueOrDefault("Edit_PreviewWarmupEnabled", true);
        ClipEditor.UpdateVideoResolution(ProjectInfo.RelativeWidth, ProjectInfo.RelativeHeight);
        FastPreviewEditor.SetVideoSize(ProjectInfo.RelativeWidth, ProjectInfo.RelativeHeight);

        if (ProjectInfo.Properties.TryGetValue("ReferenceLines", out var refLinesJson))
        {
            ClipEditor.RestoreReferenceLinesFromJson(refLinesJson);
        }

        nopGesture.Tapped += (s, e) =>
        {
#if ANDROID
            OverlayLayer.IsVisible = false;
#endif
        };


        if (!IsRemoteProject && !string.IsNullOrWhiteSpace(WorkingPath))
        {
            foreach (var item in DirectoriesNeeded)
            {
                Directory.CreateDirectory(ProjectCachePaths.ResolvePath(WorkingPath, item));
            }
        }

#if ANDROID
        AndroidExecutionHelper.AddPlatformComputeViewHandler = new((v) =>
        {
            ComputeView.Children.Clear();
            v.WidthRequest = 50;
            v.HeightRequest = 50;
            ComputeView.Children.Add(v);

        });
        AndroidExecutionHelper.Init();
#elif IOS
#elif WINDOWS || LINUX
        if (!projectFrameCut.Render.HwAccelEngine.AcceleratorsManager.UseExternalBackend &&
            projectFrameCut.Render.HwAccelEngine.AcceleratorsManager.DefaultAccelerator is null)
            throw new InvalidDataException("No valid ILGPU accelerator found.");
#endif

        await Dispatcher.DispatchAsync(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!UseDynamicPreview)
            {
                var resString = $"{ProjectInfo.RelativeWidth}x{ProjectInfo.RelativeHeight}";
                if (ClipEditor.PreviewResolutionOptions.Contains(resString))
                {
                    ClipEditor.SelectPreviewResolution(resString);
                }
            }

            rulerTapGesture.Tapped += PlayheadTapped;
            playheadTapGesture.Tapped += PlayheadTapped;
            playheadPanGesture.PanUpdated += PlayheadPanUpdated;
            OnClipChanged += DraftChanged;
            UpdatePlayheadPosition();
            Loaded += DraftPage_Loaded;
            if (this.Window is not null)
            {
                this.Window.SizeChanged += Window_SizeChanged;
            }
        });
    }

    internal void ApplyLaunchEnvironment(DraftLaunchEnvironment? environment)
    {
        if (environment is null) return;
        LoadProjectPlugins = environment.LoadProjectPlugins;
        UseDynamicPreview = environment.UseDynamicPreview;
        UseLightweightDynamicPreviewHost = environment.UseLightweightDynamicPreviewHost;
        ProjectPageOnlyMode = environment.PushToNavStackRoot;

        static bool IsHandledElsewhere(string name) =>
            name is nameof(DraftLaunchEnvironment.UseDaemon)
                or nameof(DraftLaunchEnvironment.UseIndependentEditingService)
                or nameof(DraftLaunchEnvironment.UseExternalBackend)
                or nameof(DraftLaunchEnvironment.LoadProjectPlugins)
                or nameof(DraftLaunchEnvironment.ShowBackendConsole)
                or nameof(DraftLaunchEnvironment.UseDynamicPreview)
                or nameof(DraftLaunchEnvironment.UseLightweightDynamicPreviewHost)
                or nameof(DraftLaunchEnvironment.PushToNavStackRoot);

        void ApplyValue(string name, object? value)
        {
            if (IsHandledElsewhere(name)) return;
            var targetName = name == nameof(DraftLaunchEnvironment.DraggingDenoise) ? nameof(Denoise) : name;
            var property = GetType().GetProperty(targetName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (property?.GetSetMethod(true) is not null)
            {
                property.SetValue(this, value);
                return;
            }

            var field = GetType().GetField(targetName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                ?? throw new InvalidOperationException($"Draft launch option '{name}' has no matching DraftPage member.");
            field.SetValue(this, value);
        }

        foreach (var property in typeof(DraftLaunchEnvironment).GetProperties(BindingFlags.Instance | BindingFlags.Public))
            ApplyValue(property.Name, property.GetValue(environment));
        foreach (var field in typeof(DraftLaunchEnvironment).GetFields(BindingFlags.Instance | BindingFlags.Public))
            ApplyValue(field.Name, field.GetValue(environment));
        if (UseCompactLayout is not null) InitialForm = null;
        ApplyUnauthorizedRpcWarning();
    }

    internal async Task PrepareRenderBackendAsync(CancellationToken cancellationToken)
    {
        bool restart = false;
        var nextRestart = DateTime.MinValue;
        int failures = 0;
        void DelayNextRestart()
        {
            failures = Math.Min(failures + 1, 4);
            nextRestart = DateTime.UtcNow.AddSeconds(Math.Min(30, 5 << (failures - 1)));
        }
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (restart)
            {
                var delay = nextRestart - DateTime.UtcNow;
                if (delay > TimeSpan.Zero) await Task.Delay(delay, cancellationToken);
                var client = GetRenderWorkerClient();
                bool restarted;
                try
                {
                    restarted = await RestartRenderWorkerAsync(client, cancellationToken);
                }
                catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
                {
                    Log(ex, "Restart render RPC backend during project loading", this);
                    DelayNextRestart();
                    continue;
                }
                cancellationToken.ThrowIfCancellationRequested();
                if (!restarted) throw new InvalidOperationException("The render backend changed during project loading.");
            }

            var exitedWorker = RenderWorkerExit;
            try
            {
                await Dispatcher.DispatchAsync(async () =>
                {
                    var draft = DraftImportAndExportHelper.ExportFromDraftPage(this, includeUiOnlyClips: !IsRemoteProject);
                    if (IsRemoteProject && GetEditingVersion() is { } version)
                        await SyncPreviewFromEditingAsync(version, draft, cancellationToken);
                    else
                        await UpdatePreviewDraftAsync(draft, cancellationToken, new() { NoSave = true }).WaitAsync(cancellationToken);
                    DynamicPreviewProvider.SetClips(previewer.Clips);
                });
                cancellationToken.ThrowIfCancellationRequested();
                Interlocked.Exchange(ref _renderProjectPrepared, 1);
                LogDiagnostic($"Prepared render RPC project {ProjectName} before navigation.");
                return;
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested && UsesLocalRenderBackend &&
                (ex is RenderPipeException || exitedWorker?.IsCompletedSuccessfully == true ||
                 (exitedWorker is not null && (ex is IOException or ObjectDisposedException))))
            {
                if (ex is not RenderPipeException && exitedWorker is not null && !exitedWorker.IsCompletedSuccessfully)
                {
                    var completed = await Task.WhenAny(exitedWorker, Task.Delay(500, cancellationToken));
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!ReferenceEquals(completed, exitedWorker)) throw;
                }
                Log(ex, "Render RPC backend disconnected during project loading", this);
                if (restart) DelayNextRestart();
                restart = true;
            }
        }
    }

    private async void DraftPage_Loaded(object? sender, EventArgs e)
    {
#if ANDROID
        ApplyAndroidNavigationBarInset();
#endif
        StartRemoteProjectMonitor();
#if WINDOWS
        EnableExternalRpcCloseConfirmation();
#endif
        if (Debugger.IsAttached) MyLoggerExtensions.OnExceptionLog += MyLoggerExtensions_OnExceptionLog; //user don't want to see a lot of confused error message

        if (UpperContent.Children[0] is Grid previewGrid && previewGrid is not MultiWindowView && PreviewAreaHeight > 100)
        {
            if (AutoSavePreviewAreaHeight)
            {
                var heightString = SettingsManager.GetSetting("Edit_UpperContentHeight", "250");
                var height = double.TryParse(heightString, out var h1) ? h1 : 250;
                previewGrid.HeightRequest = height;
            }
            else
            {
                previewGrid.HeightRequest = PreviewAreaHeight;
            }

            // MultiWindowView uses translation + WidthRequest for window layout; forcing Grid columns
            // here shifts window origins and can push snapped windows outside of the viewport.
            if (previewGrid is not MultiWindowView && previewGrid.ColumnDefinitions.Count < 2)
            {
                previewGrid.ColumnDefinitions.Clear();
                previewGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                previewGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            }
            else if (previewGrid is not MultiWindowView)
            {
                previewGrid.ColumnDefinitions[0].Width = new GridLength(1, GridUnitType.Star);
                previewGrid.ColumnDefinitions[1].Width = new GridLength(1, GridUnitType.Star);

                int colIndex = 0;
                foreach (var child in previewGrid.Children)
                {
                    if (child.GetType().Name == "MultiWindowItem" && colIndex < 2)
                    {
                        Grid.SetColumn((BindableObject)child, colIndex);
                        colIndex++;
                    }
                }
            }
        }

        PlayheadLine.TranslationX = TrackHeadLayout.Width;
        RegisterQuickCommandShortcuts();
        if (Width < Height) RightMenuBar.IsVisible = false;

        RulerLayout.GestureRecognizers.Add(rulerTapGesture);
        PlayheadLine.GestureRecognizers.Add(playheadTapGesture);
        PlayheadLine.GestureRecognizers.Add(playheadPanGesture);

        UpdatePlayheadHeight();
        Window.SizeChanged += Window_SizeChanged;
        var bgTap = new TapGestureRecognizer();
        bgTap.Tapped += async (s, e) => await HidePopup();
        OverlayLayer.GestureRecognizers.Clear();
        OverlayLayer.GestureRecognizers.Add(bgTap);
        OverlayLayer.SizeChanged -= OverlayLayer_SizeChanged;
        OverlayLayer.SizeChanged += OverlayLayer_SizeChanged;

        var previewResolutionOptions = new List<string> {
                Localized.DraftPage_DynamicPreview,
                "1280x720",
                "1920x1080",
                "2560x1440",
                "3840x2160",
                "7680x4320",
                Localized.DraftPage_PrevResultion_Custom
                };
        var selectedPreviewResolution = UseDynamicPreview
            ? previewResolutionOptions[0]
            : $"{previewWidth}x{previewHeight}";
        if (!previewResolutionOptions.Contains(selectedPreviewResolution))
        {
            selectedPreviewResolution = previewResolutionOptions[1];
        }
        ClipEditor.ConfigurePreviewResolution(
            previewResolutionOptions,
            selectedPreviewResolution,
            OnPreviewResolutionChangedAsync,
            OnDynamicPreviewTargetResolutionChangedAsync);

        var w = this.Window?.Width ?? 0;
        var h = this.Window?.Height ?? 0;
        if (w > 0 && h > 0)
        {
            WindowSize = new Size(w, h);
        }

        var safeZoneRad = UIServices.GetWindowCornerRadius();
        StatusBarGrid.Margin = new Thickness(safeZoneRad, StatusBarGrid.Margin.Top, safeZoneRad, StatusBarGrid.Margin.Bottom);
        UpdateTrackHeaderLayoutForViewport();
#if WINDOWS
        TimelineScrollView_HandlerChanged(TracksAndClipsLayout, EventArgs.Empty);
        TimelineScrollView_HandlerChanged(TimelineScrollView, EventArgs.Empty);
        LogDiagnostic("Configured shared timeline scroll input before native ScrollViewer processing.");
#endif

        if (!Tracks.Any()) AddATrack(0);
        UpdatePlayheadHeight();

        RefreshHistorySubWindowContent();
        _ = EnsureProjectResourceHistoryEnabledAsync();
        ApplyDefaultMainMultiWindowLayout();
        DropGestureRecognizer fileDropGesture = new();
        fileDropGesture.AllowDrop = true;
        fileDropGesture.DragOver += File_DragOver;
        fileDropGesture.Drop += File_Drop;
        AddClipView.GestureRecognizers.Add(fileDropGesture);
        AddClipView.ClipAdded += async (s, args) =>
        {
            this.Popup.Content = null;
            _transformMenuActivatedCenterClip = null;
            _transformMenuActivatedHandle = "none";
            await HidePopup();
        };
        CurrentPlayheadLabel.Text = $"{TimeSpan.FromSeconds(_currentFrame * SecondsPerFrame):mm\\:ss\\.ff} / {TimeSpan.FromSeconds(ProjectDuration * SecondsPerFrame):mm\\:ss\\.ff}";
        if (!SupportsRemoteHttpRpc || !SettingsManager.IsBoolSettingTrue("remote_EnableRemoteRPC")) ProjectNameMenuBarItem.Remove(RemoteHttpRpcMenuItem);
        StartAdaptiveFormMonitoring();
        await SwitchFormAsync(IsPreviewForm ? DraftPageForm.Preview : GetInitialForm());
        RestoreInteractableEditorState();
        StartRenderBackendWatchdog();
        await DraftChangedAsync(sender, new ClipUpdateEventArgs { NoSave = true });
        SetStateOK();
        SetStatusText(Localized.DraftPage_EverythingFine);

        foreach (var clip in Clips.Values)
        {
            StartPerClipThumbGeneration(clip);
        }
        try
        {
            bool hasExternalSources = false;
            if (RemoteSession is { } remote)
                hasExternalSources = await ProjectExternalSourceService.SelectRemoteAsync(this, remote, WorkingPath);
            else
            {
                await ProjectExternalSourceService.SelectAsync(this, WorkingPath);
                hasExternalSources = ProjectExternalSourceService.GetApprovals(WorkingPath).Count > 0;
            }
            if (!AlreadyDisappeared)
            {
                if (hasExternalSources)
                {
                    Log("Reinitializing preview after loading project external sources.");
                    await DraftChangedAsync(this, new ClipUpdateEventArgs { NoSave = true });
                }
                else
                {
                    await RefreshPreviewFromCurrentProviderAsync();
                }
            }
        }
        catch (Exception ex) { Log(ex, "Select project external sources", this); }
        await ShowMissingAssetFilesAsync();
    }

    private void RestoreInteractableEditorState()
    {
        if (ClipEditor == null || ProjectInfo?.Properties == null) return;

        if (ProjectInfo.Properties.TryGetValue("InteractableEditor_LockLayout", out var lockLayoutStr) &&
            bool.TryParse(lockLayoutStr, out var lockLayout))
        {
            ClipEditor.LockLayout = lockLayout;
        }

        if (ProjectInfo.Properties.TryGetValue("InteractableEditor_EnableSnapping", out var enableSnappingStr) &&
            bool.TryParse(enableSnappingStr, out var enableSnapping))
        {
            ClipEditor.EnableSnapping = enableSnapping;
        }

        if (ProjectInfo.Properties.TryGetValue("InteractableEditor_DisallowClipOutOfBounds", out var disallowClipOutOfBoundsStr) &&
            bool.TryParse(disallowClipOutOfBoundsStr, out var disallowClipOutOfBounds))
        {
            ClipEditor.DisallowClipOutOfBounds = disallowClipOutOfBounds;
        }

        if (ProjectInfo.Properties.TryGetValue("InteractableEditor_ShowReferenceLines", out var showReferenceLinesStr) &&
            bool.TryParse(showReferenceLinesStr, out var showReferenceLines))
        {
            ClipEditor.ShowReferenceLines = showReferenceLines;
        }

        if (ProjectInfo.Properties.TryGetValue("InteractableEditor_UseCheckerboardBackground", out var useCheckerboardBackgroundStr) &&
            bool.TryParse(useCheckerboardBackgroundStr, out var useCheckerboardBackground))
        {
            ClipEditor.UseCheckerboardBackground = useCheckerboardBackground;
        }

        if (ProjectInfo.Properties.TryGetValue("InteractableEditor_EnableKeyframeRecording", out var enableKeyframeRecordingStr) &&
            bool.TryParse(enableKeyframeRecordingStr, out var enableKeyframeRecording))
        {
            IsKeyframeRecordingEnabled = enableKeyframeRecording;
        }
    }

    internal void NormalizeLoadedClipFrameSemantics()
    {
        foreach (var clip in Clips.Values)
        {
            var data = clip.ExtraData ??= new();
            var dto = new ClipDraftDTO
            {
                ClipType = clip.ClipType,
                MetaData = data,
                SourceDuration = clip.maxFrameCount,
                Duration = clip.lengthInFrame,
                RelativeStartFrame = clip.relativeStartFrame,
                FrameTime = (float)clip.sourceSecondPerFrame
            };
            TimelineEditing.NormalizeFrameSemantics(dto, ProjectInfo.TargetFrameRate, SecondsPerFrame);
            if (dto.Duration == clip.lengthInFrame && dto.RelativeStartFrame == clip.relativeStartFrame
                && dto.SourceDuration == clip.maxFrameCount) continue;
            clip.maxFrameCount = (uint)dto.SourceDuration.GetValueOrDefault();
            clip.lengthInFrame = dto.Duration;
            clip.relativeStartFrame = dto.RelativeStartFrame;
            clip.ProjectTiming();
        }
    }

    private void InitializeLightweightPreviewEditors()
    {
        var useNative = LightweightInteractableEditorFactory.IsNativeViewEnabled();
        FastPreviewEditor = LightweightInteractableEditorFactory.Create(useNative);
        var fastView = (View)FastPreviewEditor;
        fastView.HorizontalOptions = LayoutOptions.Fill;
        fastView.VerticalOptions = LayoutOptions.Fill;
        fastView.SetBinding(
            LightweightInteractableEditorFactory.GetAllowClipOutOfBoundsProperty(FastPreviewEditor),
            new Binding(nameof(ClipEditor.AllowClipOutOfBounds), source: ClipEditor, mode: BindingMode.OneWay));

        FastPreviewEditor.ConfigureOverviewImageSource(RenderOverviewImageSourceAsync);

        PreviewFormEditor = LightweightInteractableEditorFactory.Create(useNative);
        PreviewFormEditor.ConfigureOverviewImageSource(RenderOverviewImageSourceAsync);
        var previewFormView = (View)PreviewFormEditor;
        previewFormView.HorizontalOptions = LayoutOptions.Fill;
        previewFormView.VerticalOptions = LayoutOptions.Fill;
        previewFormView.AutomationId = "Draft_PreviewFormEditor";
        PreviewFormEditorHost.Content = previewFormView;
    }

    private void HookPreviewSurfaceSizeSync()
    {
        ClipEditorHost.SizeChanged += PreviewSurface_SizeChanged;
        ((VisualElement)PreviewFormEditor).SizeChanged += PreviewSurface_SizeChanged;
        SyncPreviewSurfaceSize();
    }

    private void PreviewSurface_SizeChanged(object? sender, EventArgs e)
    {
        SyncPreviewSurfaceSize();
    }

    private bool ShouldUseLightweightPreviewHost => !IsPreviewForm && UseDynamicPreview && UseLightweightDynamicPreviewHost && isPlaying;

    private IInteractableEditor ActivePreviewEditor => IsPreviewForm
        ? PreviewFormEditor
        : ShouldUseLightweightPreviewHost ? FastPreviewEditor : ClipEditor;

    private void SwitchPreviewEditorHost()
    {
        if (ClipEditorHost is null || ClipEditor is null || FastPreviewEditor is null) return;

        var previous = ClipEditorHost.Content;
        var next = ShouldUseLightweightPreviewHost
            ? (View)FastPreviewEditor
            : ClipEditor;

        FastPreviewEditor.SetVideoSize(ProjectInfo?.RelativeWidth > 0 ? ProjectInfo.RelativeWidth : 1920,
            ProjectInfo?.RelativeHeight > 0 ? ProjectInfo.RelativeHeight : 1080);
        PreviewFormEditor.SetVideoSize(ProjectInfo?.RelativeWidth > 0 ? ProjectInfo.RelativeWidth : 1920,
            ProjectInfo?.RelativeHeight > 0 ? ProjectInfo.RelativeHeight : 1080);
        SyncClipEditorCurrentFrame();
        SyncPreviewSurfaceSize();

        if (!ReferenceEquals(previous, next))
        {
            if (previous is InteractableEditor.InteractableEditor fromEditor
                && next is InteractableEditor.LightweightInteractableEditor toLight)
            {
                toLight.ApplyViewportState(fromEditor.GetViewportState());
            }
            else if (previous is InteractableEditor.LightweightInteractableEditor fromLight
                && next is InteractableEditor.InteractableEditor toEditor)
            {
                toEditor.ApplyViewportState(fromLight.GetViewportState());
            }
            ClipEditorHost.Content = next;
        }
    }

    private void SyncPreviewSurfaceSize()
    {
        // Use the InteractableEditor's own rendered size (which is what
        // OnSizeAllocated would deliver). The previous version used the
        // ClipEditorHost's outer size, which includes the host's Padding and
        // causes the canvas to be reported larger than the visible preview
        // area, drifting the clip overlay away from the video. When the
        // editor's Width/Height haven't been laid out yet we fall back to
        // the host's inner content area (host size minus padding), which is
        // exactly what OnSizeAllocated will hand the editor.
        var activeView = (VisualElement)ActivePreviewEditor;
        var width = activeView.Width;
        var height = activeView.Height;

        if (!IsPreviewForm && (width <= 0 || height <= 0))
        {
            width = Math.Max(0, ClipEditorHost.Width - ClipEditorHost.Padding.HorizontalThickness);
            height = Math.Max(0, ClipEditorHost.Height - ClipEditorHost.Padding.VerticalThickness);
        }

        if (width <= 0 || height <= 0)
        {
            return;
        }

        // Explicitly push the editor's correct rendered size into both
        // consumers. The DynamicPreviewProvider renders the live preview
        // image at this size, and ClipEditor.UpdateCanvasSize is what
        // drives _canvasWidth/_canvasHeight used by GetRenderRect(). We
        // CANNOT rely solely on InteractableEditor.OnSizeAllocated: in
        // deeply nested ControlTemplate hosts (MultiWindowItem wraps the
        // ClipEditorHost in a template with a title bar row) the size
        // allocation can be deferred or skipped, leaving _canvasWidth/
        // _canvasHeight at their default (800x240) and causing the clip
        // selection rectangle to drift away from the preview. The value
        // we pass here matches what OnSizeAllocated would deliver, so
        // calling it is race-free with the layout-driven path.
        ClipEditor.UpdateCanvasSize(width, height);
        FastPreviewEditor.SetCanvasSize(width, height);
        if (IsPreviewForm) PreviewFormEditor.SetCanvasSize(width, height);
        DynamicPreviewProvider.UpdateCanvasSize(width, height);
    }

    private void ApplyClipEditorPreviewOverlayMode()
    {
        ClipEditor.ShowRenderRectOverlay = UseDynamicPreview;
        ClipEditor.ShowClipPreviewOverlays = UseDynamicPreview;
    }

    private void ApplyDefaultMainMultiWindowLayout()
    {
        if (_hasAppliedDefaultMainMultiWindowLayout)
        {
            return;
        }

        if (!IsWorkspaceForm || !MainMultiWindowView.IsVisible) return;
        if (MainMultiWindowView.Width <= 0 || MainMultiWindowView.Height <= 0) return;
        try
        {
            _workspaceWindowHost.ApplyDefaultLayout();
            ApplyTraditionalEditorLayout();
            _hasAppliedDefaultMainMultiWindowLayout = true;
        }
        catch (COMException ex) { Log(ex, "Apply workspace default window layout", this); }
    }

    private void ApplyTraditionalEditorLayout()
    {
        if (!MainMultiWindowView.Children.Contains(AddClipSubwindow))
        {
            return;
        }

        var width = MainMultiWindowView.Width;
        var height = MainMultiWindowView.Height;
        if (width <= 0 || height <= 0) return;

        MainMultiWindowView.SnapWindowToRelativeBounds(AddClipSubwindow, new Rect(0, 0, 0.28, 0.55), bringToFront: false);
        MainMultiWindowView.SnapWindowToRelativeBounds(PreviewSubwindow, new Rect(0.28, 0, 0.47, 0.55), bringToFront: false);
        MainMultiWindowView.SnapWindowToRelativeBounds(PropertiesSubwindow, new Rect(0.75, 0, 0.25, 0.55), bringToFront: false);
        MainMultiWindowView.SnapWindowToRelativeBounds(TimelineSubwindow, new Rect(0, 0.55, 1, 0.45), bringToFront: false);
    }

    #endregion

    #region workspace
    private void InitializeWorkspace()
        => InitializeWorkspaceAsync(false).GetAwaiter().GetResult();

    private async Task InitializeWorkspaceAsync(bool yieldToDispatcher, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        InitializeTimelinePinchGesture();
        var draft = DraftImportAndExportHelper.ExportFromDraftPage(this, wrapSoundtrackAsClip: true, includeUiOnlyClips: true, fixOverlap: false, rebuildEffects: false);
        var storageRoot = IsRemoteProject ? previewer.LocalProjectRoot : WorkingPath;
        IWorkspaceStorage storage = string.IsNullOrWhiteSpace(storageRoot) ? NullWorkspaceStorage.Instance : new FileWorkspaceStorage(storageRoot);
        _workspace = new projectFrameCut.ApplicationAPIBase.Workspace.Workspace(
            ProjectInfo.ProjectUniqueId == Guid.Empty ? Guid.CreateVersion7().ToString("N") : ProjectInfo.ProjectUniqueId.ToString("N"),
            "timeline",
            storage: storage);
        _workspace
            .RegisterModule(new ProjectModule(ProjectInfo, WorkingPath, IsReadonly))
            .RegisterModule(new TimelineModule(draft))
            .RegisterModule(new HistoryModule())
            .RegisterModule(new AssetModule(Assets.Values))
            .RegisterModule(new ResourceModule())
            .RegisterModule(new PreviewModule())
            .RegisterModule(new PropertyModule());
        foreach (var pluginModule in PluginManager.LoadedPlugins.Values.OfType<IWorkspaceModule>())
            _workspace.RegisterModule(pluginModule);
        if (yieldToDispatcher) await Task.Delay(1, cancellationToken);

        AddClipHost.Content = AddClipView;

        WorkspaceViewPool.Remove(ClipEditorHost);
        WorkspaceViewPool.Remove(RightContentBorder);
        WorkspaceViewPool.Remove(AddClipHost);
        if (LowerContent.Parent is Grid timelineParent) timelineParent.Remove(LowerContent);
        if (yieldToDispatcher) await Task.Delay(1, cancellationToken);

        _workspaceWindowHost = new WorkspaceWindowHost(
            _workspace,
            MainMultiWindowView,
            new WorkspaceViewContext(this),
            SettingsManager.IsBoolSettingTrueOrDefault("Edit_RememberWindowLayout", true)
                ? new DictionaryWorkspaceLayoutStore(ProjectInfo.Properties)
                : null);
        _workspaceWindowHost.WindowCreationFailed += (_, ex) => Log(ex, "Create workspace module window", this);
        var workspaceExperienceProviders = new List<IWorkspaceExperienceProvider>
        {
            new DraftWorkspaceExperienceProvider(PreviewModule.ModuleId,
            [
                new WorkspaceExperienceDefinition
                {
                    WindowKey = "preview.main", ModuleId = PreviewModule.ModuleId, Title = Localized.AssetPage_ShowPreview,
                    IsClosable = true, IsNavigationVisible = false, CreateContent = () => ClipEditorHost,
                    DefaultPlacement = new WorkspaceWindowPlacement { SnapZone = WindowSnapZone.TopLeftQuarter }
                }
            ]),
            new DraftWorkspaceExperienceProvider(TimelineModule.ModuleId,
            [
                new WorkspaceExperienceDefinition
                {
                    WindowKey = "timeline.main", ModuleId = TimelineModule.ModuleId, Title = Localized.DraftPage_MenuBar_Timeline,
                    IsClosable = true, IsNavigationVisible = false, CreateContent = () => LowerContent,
                    DefaultPlacement = new WorkspaceWindowPlacement { SnapZone = WindowSnapZone.BottomHalf, Height = 500 }
                }
            ]),
            new DraftWorkspaceExperienceProvider(PropertyModule.ModuleId,
            [
                new WorkspaceExperienceDefinition
                {
                    WindowKey = "properties.main", ModuleId = PropertyModule.ModuleId, Title = Localized.PropertyPanel,
                    IsClosable = true, IsNavigationVisible = false,  CreateContent = () => RightContentBorder,
                    DefaultPlacement = new WorkspaceWindowPlacement { SnapZone = WindowSnapZone.TopRightQuarter }
                }
            ]),
            new DraftWorkspaceExperienceProvider(AssetModule.ModuleId,
            [
                new WorkspaceExperienceDefinition
                {
                    WindowKey = "clips.add", ModuleId = AssetModule.ModuleId, Title = Localized.DraftPage_CenterMenuBar_AddClip,
                    IsInitiallyVisible = false, IsNavigationVisible = false,  CreateContent = () => AddClipHost,
                    DefaultPlacement = new WorkspaceWindowPlacement { Width = 720, Height = 600, X = 24, Y = 24 }
                },
                new WorkspaceExperienceDefinition
                {
                    WindowKey = "assets.browser", ModuleId = AssetModule.ModuleId, Title = Localized.DraftPage_AssetPanel_LocalAssets,
                    IsInitiallyVisible = false, IsNavigationVisible = false, CreateContent = CreateWorkspaceAssetView,
                    DefaultPlacement = new WorkspaceWindowPlacement { Width = 520, Height = 600, X = 24, Y = 24 }
                }
            ]),
            new DraftWorkspaceExperienceProvider(ResourceModule.ModuleId,
            [
                new WorkspaceExperienceDefinition
                {
                    WindowKey = "resources.browser", ModuleId = ResourceModule.ModuleId, Title = Localized.ResourcesPage_Title,
                    IsInitiallyVisible = false, IsNavigationVisible = false, CreateContent = CreateWorkspaceResourcesView,
                    DefaultPlacement = new WorkspaceWindowPlacement { Width = 780, Height = 600, X = 32, Y = 32 }
                }
            ]),
            new DraftWorkspaceExperienceProvider(HistoryModule.ModuleId,
            [
                new WorkspaceExperienceDefinition
                {
                    WindowKey = "history.main", ModuleId = HistoryModule.ModuleId, Title = Localized.DraftPage_MenuBar_Edit_History,
                    IsInitiallyVisible = false, IsNavigationVisible = false,  CreateContent = () => new DraftSettingPage(this, historyOnly: true).HistoryTabContent,
                    DefaultPlacement = new WorkspaceWindowPlacement { Width = 880, Height = 620, X = 40, Y = 40 }
                }
            ])
        };
        workspaceExperienceProviders.AddRange(PluginManager.LoadedPlugins.Values.OfType<IWorkspaceExperienceProvider>());
        cancellationToken.ThrowIfCancellationRequested();
        _workspaceWindowHost.Compose(workspaceExperienceProviders);
        _hasAppliedDefaultMainMultiWindowLayout = _workspaceWindowHost.WasLayoutRestored;
        MainMultiWindowView.SizeChanged += MainMultiWindowView_SizeChanged;

        PreviewSubwindow = _workspaceWindowHost.GetWindow("preview.main");
        TimelineSubwindow = _workspaceWindowHost.GetWindow("timeline.main");
        PropertiesSubwindow = _workspaceWindowHost.GetWindow("properties.main");
        AddClipSubwindow = _workspaceWindowHost.GetWindow("clips.add");
        AssetSubwindow = _workspaceWindowHost.GetWindow("assets.browser");
        ResourcesSubwindow = _workspaceWindowHost.GetWindow("resources.browser");
        ResourcesSubwindow.MinimumWindowWidth = 520;
        ResourcesSubwindow.MinimumWindowHeight = 400;
        HistorySubWindow = _workspaceWindowHost.GetWindow("history.main");
        HistorySubWindow.MinimumWindowWidth = 560;
        HistorySubWindow.MinimumWindowHeight = 400;

        // A fresh workspace starts with the media/add panel docked into the editor.
        // Restored projects keep their saved layout and can open it from the toolbar.
        if (!_workspaceWindowHost.WasLayoutRestored)
        {
            _workspaceWindowHost.OpenWindow("clips.add");
        }
        PopulateWorkspaceWindowMenu();
        MainMultiWindowView.WindowClosed += (_, window) =>
        {
            if (ReferenceEquals(_lastFocusedNonResourcesWindow, window)) _lastFocusedNonResourcesWindow = null;
        };
        MainMultiWindowView.WindowFocused += (_, window) =>
        {
            if (!ReferenceEquals(window, ResourcesSubwindow)) _lastFocusedNonResourcesWindow = window;
        };
        cancellationToken.ThrowIfCancellationRequested();
    }

    private View CreateWorkspaceAssetView()
    {
        var page = this;
        var view = new ProjectAssetView(ref page);
        var drop = new DropGestureRecognizer { AllowDrop = true };
        drop.DragOver += File_DragOver;
        drop.Drop += File_Drop;
        view.GestureRecognizers.Add(drop);
        return view;
    }

    private View CreateWorkspaceResourcesView()
    {
        _embeddedResourcesPage = new ResourcesPage(this);
        return _embeddedResourcesPage.ExtractEmbeddedContent();
    }

    internal async Task EnsureProjectResourceHistoryEnabledAsync()
    {
        if (IsReadonly || EditingClient is not { } editing) return;
        try
        {
            var resClient = new ProjectResourceClient(editing);
            await resClient.SetHistoryEnabledAsync("project", enabled: true).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Shared.Logger.Log(ex, "Enable project resource library history from DraftPage");
        }
    }

    internal void OnEmbeddedProjectResourcesChanged()
    {
        if (_workspace is not null && _workspace.State is not (WorkspaceState.Disposed or WorkspaceState.Faulted)
            && _workspace.TryGetModule<ResourceModule>(out var resourceModule))
        {
            resourceModule?.NotifyChanged();
        }
        if (AddClipView?.BindingContext is ProjectAddClipViewModel addClipVm)
        {
            _ = addClipVm.InitializeCatalogResourcesAsync();
        }
    }

    internal DraftEffectBindingView? GetFocusedEffectBindingView()
    {
        if (IsMobileForm && Popup.IsVisible && Popup.Content is DraftEffectBindingView mobileBindView)
            return mobileBindView;
        if (_lastFocusedNonResourcesWindow is { IsVisible: true, IsMinimized: false, Content: DraftEffectBindingView bindView } window
            && MainMultiWindowView.Windows.Contains(window))
            return bindView;
        return null;
    }

    internal async Task ShowAddTextStylePopupAsync(TextClipPreset preset)
    {
        if (IsReadonly) return;
        if (TextStyleStore.GetError(preset) is { } error)
        {
            await DisplayAlertAsync(Localized._Error, error, Localized._OK);
            return;
        }
        if (AddClipView?.BindingContext is not ProjectAddClipViewModel addClipVm) return;

        var titleLabel = new Label
        {
            Text = string.IsNullOrWhiteSpace(preset.Name) ? Localized.ResourcesPage_Kind_TextStyle : preset.Name,
            FontAttributes = FontAttributes.Bold,
            FontSize = 16
        };
        var editor = new Editor
        {
            Placeholder = Localized.DraftPage_AddClipView_AddText_InputPlaceholder,
            Text = preset.SampleText ?? string.Empty,
            MinimumHeightRequest = 96,
            VerticalOptions = LayoutOptions.Fill,
            IsSpellCheckEnabled = true
        };
        var subTrackCheckBox = new CheckBox
        {
            IsChecked = addClipVm.TextClipInSubTrack,
            VerticalOptions = LayoutOptions.Center
        };
        var subTrackRow = new HorizontalStackLayout
        {
            Spacing = 4,
            Children =
            {
                subTrackCheckBox,
                new Label
                {
                    Text = Localized.DraftPage_AddClipView_AddText_ShouldInSubtrack,
                    VerticalOptions = LayoutOptions.Center
                }
            }
        };
        var addButton = new Button
        {
            Text = Localized.TextStyles_Add,
            IsEnabled = !string.IsNullOrWhiteSpace(editor.Text)
        };
        var cancelButton = new Button
        {
            Text = Localized._Cancel
        };

        editor.TextChanged += (_, e) => addButton.IsEnabled = !string.IsNullOrWhiteSpace(e.NewTextValue);
        cancelButton.Clicked += async (_, _) => await HidePopup();
        addButton.Clicked += async (_, _) =>
        {
            var text = editor.Text ?? string.Empty;
            if (string.IsNullOrWhiteSpace(text)) return;
            var inSubTrack = subTrackCheckBox.IsChecked;
            await HidePopup();
            await addClipVm.AddTextClipWithPresetAsync(preset, text, inSubTrack);
        };

        var buttonsRow = new HorizontalStackLayout
        {
            Spacing = 8,
            HorizontalOptions = LayoutOptions.End,
            Children = { cancelButton, addButton }
        };
        var panel = new Grid
        {
            Padding = new Thickness(8),
            RowSpacing = 12,
            RowDefinitions =
            {
                new RowDefinition(GridLength.Auto),
                new RowDefinition(GridLength.Star),
                new RowDefinition(GridLength.Auto),
                new RowDefinition(GridLength.Auto)
            }
        };

        panel.Add(titleLabel, 0, 0);
        panel.Add(editor, 0, 1);
        panel.Add(subTrackRow, 0, 2);
        panel.Add(buttonsRow, 0, 3);

        await ShowAPopup(panel, mode: "dialog", disableScrollWrapping: true, dialogHeight: 300, dialogWidth: 460);
        Dispatcher.Dispatch(() => editor.Focus());
    }

    private void ForwardClipChangeToWorkspace(object? sender, ClipUpdateEventArgs args)
    {
        if (IsGuiBatchOverlayVisible && args.DetailInfo != "RPC batch") return;
        if (_workspace.State is WorkspaceState.Disposed or WorkspaceState.Faulted) return;
        var draft = DraftImportAndExportHelper.ExportFromDraftPage(this, wrapSoundtrackAsClip: true, includeUiOnlyClips: true, fixOverlap: false, rebuildEffects: false);
        _workspace.GetModule<TimelineModule>().ResetDraft(draft);
        if (!args.NoSave)
        {
            if (!IsReadonly) ProjectInfo.NormallyExited = false;
            _workspace.GetModule<ProjectModule>().MarkDirty(args.ToString());
            _workspace.GetModule<HistoryModule>().Capture(args.ToString());
        }
    }

    private void ForwardSelectionToWorkspace(object? sender, EventArgs args)
    {
        var selected = _selectedClipIds.ToHashSet();
        if (_selected is not null) selected.Add(_selected.Id);
        _workspace.GetModule<PropertyModule>().SetSelection(selected);
    }

    private sealed class DraftWorkspaceExperienceProvider(string moduleId, IReadOnlyCollection<WorkspaceExperienceDefinition> windows) : IWorkspaceExperienceProvider
    {
        public string ModuleId { get; } = moduleId;
        public IReadOnlyCollection<WorkspaceExperienceDefinition> GetWindows(IWorkspace workspace, WorkspaceViewContext context) => windows;
    }

    private sealed class TimelineRulerDrawable(DraftPage page) : IDrawable
    {
        public void Draw(ICanvas canvas, RectF dirtyRect)
        {
            double pixelsPerFrame = page.FrameToPixel(1);
            long fps = page.ProjectInfo.TargetFrameRate > 0 ? page.ProjectInfo.TargetFrameRate : 30;
            double pixelsPerSecond = pixelsPerFrame * fps;
            float left = (float)Math.Max(0, page.TrackHeadLayout.Width);
            float width = (float)Math.Min(dirtyRect.Width - left, page.TimelineScrollView.Width);
            if (!double.IsFinite(pixelsPerFrame) || pixelsPerFrame <= 0 || width <= 0) return;

            double scrollX = Math.Max(0, page.TimelineScrollView.ScrollX);
            long lastFrame = (long)Math.Ceiling((scrollX + width) / pixelsPerFrame);
            bool dark = Application.Current?.RequestedTheme != AppTheme.Light;
            var tickColor = dark ? Colors.LightGray : Colors.DimGray;
            var minorColor = dark ? Colors.Gray : Colors.DarkGray;
            var font = Microsoft.Maui.Graphics.Font.Default;
            const float fontSize = 10;
            canvas.SaveState();
            canvas.ClipRectangle(left, 0, width, dirtyRect.Height);
            canvas.Antialias = true;
            canvas.StrokeSize = 1;
            canvas.Font = font;
            canvas.FontSize = fontSize;
            canvas.FontColor = dark ? Colors.LightGray : Colors.Black;

            double labelSpacing = Math.Max(32, canvas.GetStringSize($"{lastFrame:0}f", font, fontSize).Width + 12);
            long labelStep = GetStep(labelSpacing / pixelsPerFrame);
            bool showFrames = labelStep < fps;
            if (!showFrames) labelStep = GetStep(labelSpacing / pixelsPerSecond) * fps;

            long tickStep = labelStep;
            if (labelStep % 10 == 0 && labelStep * pixelsPerFrame / 10 >= 8) tickStep /= 10;
            else if (labelStep % 5 == 0 && labelStep * pixelsPerFrame / 5 >= 8) tickStep /= 5;
            else if (labelStep % 2 == 0 && labelStep * pixelsPerFrame / 2 >= 8) tickStep /= 2;

            long firstFrame = (long)Math.Floor(scrollX / pixelsPerFrame / labelStep) * labelStep;
            float centerY = dirtyRect.Height / 2;
            float labelRight = float.NegativeInfinity;

            // Only draw ticks in the viewport; project duration does not affect drawing cost.
            for (long frame = firstFrame; frame <= lastFrame; frame += tickStep)
            {
                float x = (float)(left + frame * pixelsPerFrame - scrollX);
                if (frame % labelStep == 0)
                {
                    canvas.StrokeColor = tickColor;
                    canvas.DrawLine(x, centerY - 6, x, centerY + 6);
                    string text = showFrames ? $"{frame:0}f" : $"{frame / fps:0}s";
                    float textWidth = canvas.GetStringSize(text, font, fontSize).Width;
                    canvas.DrawString(text, x + 3, 0, textWidth + 1, dirtyRect.Height,
                        HorizontalAlignment.Left, VerticalAlignment.Center);
                    labelRight = x + textWidth + 7;
                }
                else if (x >= labelRight)
                {
                    canvas.StrokeColor = minorColor;
                    canvas.DrawLine(x, centerY - 4, x, centerY + 4);
                }
            }
            canvas.RestoreState();
        }

        private static long GetStep(double minimum)
        {
            if (minimum <= 1) return 1;
            double power = Math.Pow(10, Math.Floor(Math.Log10(minimum)));
            if (minimum <= power) return (long)power;
            if (minimum <= power * 2) return (long)(power * 2);
            if (minimum <= power * 5) return (long)(power * 5);
            return (long)(power * 10);
        }
    }
    #endregion

    #region add stuff
    public ClipElementUI CreateAndAddClip(
        double startX,
        double width,
        int trackIndex,
        Guid? id = null,
        string? labelText = null,
        Brush? background = null,
        Border? prototype = null,
        bool resolveOverlap = true,
        uint relativeStart = 0,
        uint maxFrames = 0,
        ClipElementUI? sourceElement = null)
    {
        if (!Tracks.ContainsKey(trackIndex))
            throw new ArgumentOutOfRangeException(nameof(trackIndex));

        var element = ClipElementUI.CreateClip(startX, width, trackIndex, id, labelText, background, prototype, relativeStart, maxFrames);
        if (sourceElement is not null)
        {
            element.ClipType = sourceElement.ClipType;
            element.FromPlugin = sourceElement.FromPlugin;
            element.TypeName = sourceElement.TypeName;
            element.SourcePath = sourceElement.SourcePath;
            element.sourceSecondPerFrame = sourceElement.sourceSecondPerFrame;
            element.TargetX = sourceElement.TargetX;
            element.TargetY = sourceElement.TargetY;
            element.TargetWidth = sourceElement.TargetWidth;
            element.TargetHeight = sourceElement.TargetHeight;
            element.Rotation = sourceElement.Rotation;
            element.StartingX = sourceElement.StartingX;
            element.StartingY = sourceElement.StartingY;
            element.AllowFreeScaleResize = sourceElement.AllowFreeScaleResize;
            element.maxFrameCount = sourceElement.maxFrameCount;
            element.isInfiniteLength = sourceElement.isInfiniteLength;
            element.ExtraData = new Dictionary<string, object>(sourceElement.ExtraData);
            element.EffectProviders = EffectBindingHelper.MigrateToEffectProviders(TransformProcessing.CopySingleInputs(
                sourceElement.EffectProviders?.Values.Select(EffectBindingHelper.SerializeProvider).ToArray()), null);
            ClipInfoBuilder.RebuildAllEffects(element);
            element.ExtraData.Remove(SoundTrackMetadata.ProbeSourceKey);
            element.ExtraData.Remove(SoundTrackMetadata.ProbeHasStreamKey);

        }
        element.ApplySpeedRatio();
        RegisterClip(element, resolveOverlap);
        AddAClip(element);
        StartPerClipThumbGeneration(element);

        return element;
    }

    public ClipElementUI CreateFromAsset(AssetItem asset, int trackIndex, string fromPlugin = InternalPluginBase.InternalPluginBaseID, string? path = null, double startPoint = 0)
    {
        if (asset.GetClipMode() == ClipMode.SubtitleClip)
        {
            var data = projectFrameCut.Render.Subtitles.SubtitleImporter.Read(path ?? asset.Path ?? throw new InvalidDataException("Subtitle asset path is missing.")).Data;
            data.Style.FontSize = Math.Max(12, ProjectInfo.RelativeHeight * 48f / 1080);
            data.Style.StrokeThickness = Math.Max(1, ProjectInfo.RelativeHeight * 2f / 1080);
            data.BottomMargin = Math.Max(12, ProjectInfo.RelativeHeight * 60f / 1080);
            uint duration = Math.Max(1u, SubtitleData.FrameAt(data.Cues.Max(c => c.EndMilliseconds), ProjectInfo.TargetFrameRate));
            var subtitle = ClipElementUI.CreateClip(startPoint, FrameToPixel(duration), trackIndex, labelText: asset.Name);
            subtitle.ClipType = ClipMode.SubtitleClip;
            subtitle.FromPlugin = InternalPluginBase.InternalPluginBaseID;
            subtitle.sourceSecondPerFrame = 1f / ProjectInfo.TargetFrameRate;
            subtitle.TargetWidth = ProjectInfo.RelativeWidth;
            subtitle.TargetHeight = ProjectInfo.RelativeHeight;
            subtitle.ExtraData[SubtitleData.MetadataKey] = data;
            subtitle.isInfiniteLength = true;
            return subtitle;
        }
        if (asset.GetClipMode() == ClipMode.VectorComponentClip)
            return VectorClipServices.CreateClip(this, VectorClipServices.Import(path ?? asset.Path ?? throw new InvalidDataException("Vector asset path is missing.")),
                trackIndex, startPoint, Math.Max(1u, SettingsManager.GetSettingAs<uint>("Edit_DefaultInfLengthClipLength", 300, 300)));

        var elem = ClipElementUI.CreateClip(
                           startX: startPoint,
                           width: FrameToPixel(asset.isInfiniteLength ? SettingsManager.GetSettingAs<uint>("Edit_DefaultInfLengthClipLength", 300, 300) : asset.GetLengthInFrames(ProjectInfo.TargetFrameRate)),
                           trackIndex: trackIndex,
                           labelText: asset.Name,
                           background: ClipElementUI.DetermineAssetColor(asset.AssetType, asset.GetClipMode()),
                           maxFrames: asset.GetLengthInFrames(ProjectInfo.TargetFrameRate),
                           relativeStart: 0

                          );

        elem.SourcePath = path ?? $"${asset.AssetId}";
        elem.ClipType = asset.GetClipMode();
        elem.FromPlugin = fromPlugin;
        elem.sourceSecondPerFrame = asset.SecondPerFrame;
        //elem.SecondPerFrameRatio = 1f;
        elem.ExtraData = new();

        try
        {
            if (!IsRemoteProject && elem.ClipType == ClipMode.VideoClip)
            {
                var resolvedPath = path ?? asset.Path;
                if (!string.IsNullOrEmpty(resolvedPath) && File.Exists(resolvedPath))
                {
                    try
                    {
                        if (HDRDecoderContextFP16.IsHdrVideo(resolvedPath))
                        {
                            elem.ExtraData["TargetDecoder"] = "HDRDecoderContextFP16";
                        }
                    }
                    catch (Exception ex)
                    {
                        Log(ex, $"Detect HDR for video clip {resolvedPath}", this);
                    }
                }
            }

            elem.UpdateSourceDuration(ProjectInfo.TargetFrameRate);
        }
        catch (Exception ex)
        {
            Log(ex, $"Update VideoClip info for {elem.DisplayName}", this);
        }

        return elem;
    }

    public ClipElementUI CreateFromAsset(AssetItem asset, int trackIndex, double startX, string fromPlugin = InternalPluginBase.InternalPluginBaseID, string? path = null)
    {
        var elem = CreateFromAsset(asset, trackIndex, fromPlugin, path);
        elem.origX = startX;
        elem.Clip.TranslationX = startX;
        return elem;
    }

    private static View GetClipInteractionTarget(ClipElementUI clip)
    {
        return clip.Clip.Content as View ?? clip.Clip;
    }

    private static void RegisterClipCursor(View view, Func<PointerCursorKind> cursorKindGetter)
    {
        var pointerGesture = new PointerGestureRecognizer();
        pointerGesture.PointerEntered += (_, _) => PointerCursorHelper.SetCursor(view, cursorKindGetter());
        pointerGesture.PointerExited += (_, _) => PointerCursorHelper.SetCursor(view, null);
        view.GestureRecognizers.Add(pointerGesture);
    }

#if WINDOWS
    private static bool IsPointerWithinBorderBounds(Border border, PointerEventArgs e)
    {
        var position = e.GetPosition(border);
        if (position is null)
        {
            return false;
        }

        var width = border.Width > 0 ? border.Width : border.WidthRequest;
        var height = border.Height > 0 ? border.Height : border.HeightRequest;
        if (double.IsNaN(width) || width <= 0 || double.IsNaN(height) || height <= 0)
        {
            return true;
        }

        const double tolerance = 0.5;
        return position.Value.X >= -tolerance
            && position.Value.X <= width + tolerance
            && position.Value.Y >= -tolerance
            && position.Value.Y <= height + tolerance;
    }

    private void RegisterClipPanAuthorization(View interactionTarget, ClipElementUI clip)
    {
        var existingPointerGestures = interactionTarget.GestureRecognizers
            .OfType<PointerGestureRecognizer>()
            .Cast<IGestureRecognizer>()
            .ToList();

        foreach (var gesture in existingPointerGestures)
        {
            interactionTarget.GestureRecognizers.Remove(gesture);
        }

        var pointerGesture = new PointerGestureRecognizer();
        pointerGesture.PointerPressed += (s, e) =>
        {
            if (!IsPointerWithinBorderBounds(clip.Clip, e))
            {
                if (_panAuthorizedClipId == clip.Id)
                {
                    _panAuthorizedClipId = null;
                }
                return;
            }

            _panAuthorizedClipId = clip.Id;
        };
        pointerGesture.PointerReleased += (s, e) =>
        {
            if (_panAuthorizedClipId == clip.Id)
            {
                _panAuthorizedClipId = null;
            }
        };

        interactionTarget.GestureRecognizers.Add(pointerGesture);
    }

    private bool IsClipPanStartAuthorized(ClipElementUI clip)
    {
        if (_panAuthorizedClipId != clip.Id)
        {
            LogDiagnostic($"Ignored pan start for {clip.Id}: missing pointer press authorization.");
            return false;
        }

        _panAuthorizedClipId = null;
        return true;
    }
#endif

    public void RegisterClip(ClipElementUI element, bool resolveOverlap)
    {
        if (element.ClipType == ClipMode.ProjectReferenceClip) element.UpdateContent(null);
        if (resolveOverlap && element.TimingPage != this)
            element.TimelineStartFrame = EditPixelToFrame(Math.Max(0, element.origX));
        element.AttachTiming(this);
        var cid = element.Id;
        var clipInteractionTarget = GetClipInteractionTarget(element);

        var legacyPanGestures = element.Clip.GestureRecognizers
            .OfType<PanGestureRecognizer>()
            .Cast<IGestureRecognizer>()
            .ToList();
        foreach (var gesture in legacyPanGestures)
        {
            element.Clip.GestureRecognizers.Remove(gesture);
        }

        var clipPanGesture = new PanGestureRecognizer();
        clipPanGesture.PanUpdated += (s, e) => ClipPaned(element.Clip, e);

        var rightHandleGesture = new PanGestureRecognizer();
        rightHandleGesture.PanUpdated += (s, e) => RightHandlePaned(element.RightHandle, e);

        var leftHandleGesture = new PanGestureRecognizer();
        leftHandleGesture.PanUpdated += (s, e) => LeftHandlePanded(element.LeftHandle, e);

        var rightHandleClickGesture = new TapGestureRecognizer
        {
            NumberOfTapsRequired = 2
        };
        rightHandleClickGesture.Tapped += (s, e) => HandleTransformAdd(element, false, true);
        var leftHandleClickGesture = new TapGestureRecognizer
        {
            NumberOfTapsRequired = 2
        };
        leftHandleClickGesture.Tapped += (s, e) => HandleTransformAdd(element, true, false);

        var selectTapGesture = new TapGestureRecognizer
        {
            Buttons = ButtonsMask.Primary
        };
        selectTapGesture.Tapped += (s, e) => SelectTapGesture_Tapped(element.Clip, e);

        var contextSelectTapGesture = new TapGestureRecognizer
        {
            Buttons = ButtonsMask.Secondary
        };
        contextSelectTapGesture.Tapped += (s, e) => ContextSelectTapGesture_Tapped(element.Clip, e);

        var doubleTapGesture = new TapGestureRecognizer
        {
            NumberOfTapsRequired = 2
        };
        doubleTapGesture.Tapped += (s, e) => DoubleTapGesture_Tapped(element.Clip, e);

        clipInteractionTarget.GestureRecognizers.Add(clipPanGesture);
        clipInteractionTarget.GestureRecognizers.Add(selectTapGesture);
        clipInteractionTarget.GestureRecognizers.Add(contextSelectTapGesture);
        element.LeftHandle.GestureRecognizers.Add(leftHandleGesture);
        element.RightHandle.GestureRecognizers.Add(rightHandleGesture);
        element.LeftHandle.GestureRecognizers.Add(leftHandleClickGesture);
        element.RightHandle.GestureRecognizers.Add(rightHandleClickGesture);
        clipInteractionTarget.GestureRecognizers.Add(doubleTapGesture);

#if WINDOWS
        RegisterClipPanAuthorization(clipInteractionTarget, element);
#endif

        RegisterClipCursor(clipInteractionTarget, () => element.MovingStatus switch
        {
            ClipMovingStatus.Move => PointerCursorKind.Move,
            ClipMovingStatus.Resize => PointerCursorKind.HorizontalResize,
            _ => PointerCursorKind.Hand
        });
        RegisterClipCursor(element.LeftHandle, () => PointerCursorKind.HorizontalResize);
        RegisterClipCursor(element.RightHandle, () => PointerCursorKind.HorizontalResize);
        AttachTimelineLongPress(clipInteractionTarget,
            () => element.origTrack,
            () => element.origTrack is int t && Tracks.TryGetValue(t, out var l) ? l : null);




        // compute X
        if (resolveOverlap)
        {
            double snapped = element.CanSnapWhilePlacing ? SnapPixels(element.origX, cid, FrameToPixel(element.TimelineDuration)) : element.origX;
            element.Clip.TranslationX = ResolveOverlapStartPixels(element.origTrack ?? 0, cid, snapped,
                FrameToPixel(element.TimelineDuration), element.SubLayerIndex);
        }

        Clips.AddOrUpdate(element.Id, element, (_, _) => element);
    }

    public void AddAClip(ClipElementUI c) => AddAClip(c, true);

    internal void AddAClip(ClipElementUI c, bool updateLayout)
    {
        if (c.origTrack is null)
            throw new ArgumentNullException(nameof(c.origTrack));
        if (!Tracks.ContainsKey(c.origTrack ?? 0))
            throw new ArgumentOutOfRangeException(nameof(c.origTrack));

        c.Clip.IsVisible = c.ShouldDisplayInUI;
        Tracks[c.origTrack ?? 0].Children.Add(c.Clip);
        if (updateLayout)
        {
            _ = UpdateAdjacencyForTrack();
            UpdateTimelineWidth();
        }
        ApplyClipPreview(c);
        ApplyClipLockVisual(c);
        if (c.ClipType == ClipMode.VideoClip)
            EnsureGeneratedSoundTrack(c);
    }

    internal ClipElementUI? GetBoundSoundTrack(ClipElementUI clip)
    {
        if (!string.IsNullOrWhiteSpace(clip.BindedSoundTrack)
            && Guid.TryParse(clip.BindedSoundTrack, out var id)
            && Clips.TryGetValue(id, out var bound)
            && bound.ClipType == ClipMode.AudioClip)
            return bound;

        return Clips.Values.FirstOrDefault(c => c.ClipType == ClipMode.AudioClip
            && SoundTrackMetadata.ReadBool(c.ExtraData, SoundTrackMetadata.GeneratedFromVideoKey)
            && c.ExtraData.TryGetValue(SoundTrackMetadata.SourceClipIdKey, out var sourceId)
            && string.Equals(sourceId?.ToString(), clip.Id.ToString("D"), StringComparison.OrdinalIgnoreCase));
    }

    internal void SyncGeneratedSoundTracks()
    {
        foreach (var video in Clips.Values.Where(c => c.ClipType == ClipMode.VideoClip && !c.IsGhost && !c.IsShadow).ToArray())
        {
            SyncGeneratedSoundTrack(video);
        }
    }

    internal bool EnsureGeneratedSoundTrack(ClipElementUI video)
    {
        if (SoundTrackMetadata.ReadBool(video.ExtraData, SoundTrackMetadata.DetachedKey)) return false;
        var existing = GetBoundSoundTrack(video);
        if (existing is not null)
        {
            video.BindedSoundTrack = existing.Id.ToString("D");
            video.ExtraData.Remove(SoundTrackMetadata.DetachedKey);
            return true;
        }

        video.BindedSoundTrack = string.Empty;
        if (string.IsNullOrWhiteSpace(video.SourcePath) || video.SourcePath.StartsWith('#')) return false;

        string probeSource = video.SourcePath;
        string? resolvedPath = probeSource;
        if (probeSource.StartsWith('$'))
        {
            string assetId = probeSource[1..];
            if (Assets.TryGetValue(assetId, out var localAsset)) resolvedPath = localAsset.Path;
            else if (GlobalAssetSnapshot.TryGetValue(assetId, out var sharedAsset)) resolvedPath = sharedAsset.Path;
        }
        if (string.IsNullOrWhiteSpace(resolvedPath) || !File.Exists(resolvedPath)) return false;

        object? oldResult = null;
        bool alreadyProbed = video.ExtraData.TryGetValue(SoundTrackMetadata.ProbeSourceKey, out var oldSource)
            && string.Equals(oldSource?.ToString(), probeSource, StringComparison.Ordinal)
            && video.ExtraData.TryGetValue(SoundTrackMetadata.ProbeHasStreamKey, out oldResult);
        if (alreadyProbed && !SoundTrackMetadata.ReadBool(new Dictionary<string, object> { [SoundTrackMetadata.ProbeHasStreamKey] = oldResult! }, SoundTrackMetadata.ProbeHasStreamKey))
            return false;

        try
        {
            using var source = PluginManager.CreateAudioSource(resolvedPath);
            if (source.SamplePerSecond <= 0) throw new InvalidOperationException("The media has no readable audio stream.");
            video.ExtraData[SoundTrackMetadata.ProbeSourceKey] = probeSource;
            video.ExtraData[SoundTrackMetadata.ProbeHasStreamKey] = true;
        }
        catch (Exception ex)
        {
            video.ExtraData[SoundTrackMetadata.ProbeSourceKey] = probeSource;
            video.ExtraData[SoundTrackMetadata.ProbeHasStreamKey] = false;
            LogDiagnostic($"No audio stream was found for video clip {video.Id}: {ex.Message}");
            return false;
        }

        int trackIndex = video.origTrack ?? 0;
        var track = ClipElementUI.CreateClip(
            video.Clip.TranslationX,
            Math.Max(MinClipWidth, video.Clip.WidthRequest > 0 ? video.Clip.WidthRequest : video.origLength),
            trackIndex,
            labelText: $"{video.DisplayName}'s Audio",
            background: ClipElementUI.DetermineAssetColor(ClipMode.AudioClip),
            relativeStart: video.relativeStartFrame,
            maxFrames: video.maxFrameCount);
        track.ClipType = ClipMode.AudioClip;
        track.FromPlugin = InternalPluginBase.InternalPluginBaseID;
        track.TypeName = "NormalTrack";
        track.SourcePath = video.SourcePath;
        track.ShouldDisplayInUI = false;
        track.Clip.IsVisible = false;
        track.sourceSecondPerFrame = video.sourceSecondPerFrame;
        track.SubLayerIndex = video.SubLayerIndex;
        track.lengthInFrame = video.lengthInFrame;
        if (video.SpeedProvider is { } speed) track.Effects!["__GeneratedAudioSpeed__"] = speed;
        track.origLength = FrameToPixel(video.lengthInFrame);
        track.TimelineStartFrame = video.TimelineStartFrame;
        track.ExtraData[SoundTrackMetadata.SourceClipIdKey] = video.Id.ToString("D");
        track.ExtraData[SoundTrackMetadata.GeneratedFromVideoKey] = true;
        track.ExtraData[SoundTrackMetadata.EnabledKey] = true;
        track.ExtraData[SoundTrackMetadata.VolumeKey] = 1d;
        RegisterClip(track, false);
        AddAClip(track, false);
        video.BindedSoundTrack = track.Id.ToString("D");
        video.ExtraData.Remove(SoundTrackMetadata.DetachedKey);
        Log($"Created hidden soundtrack {track.Id} for video clip {video.Id}.");
        ScheduleGeneratedSoundTrackSync(video);
        return true;
    }

    private void ScheduleGeneratedSoundTrackSync(ClipElementUI video)
    {
        var cts = new CancellationTokenSource();
        var previous = Interlocked.Exchange(ref _generatedSoundTrackSyncCts, cts);
        previous?.Cancel();
        previous?.Dispose();
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(75, cts.Token);
                await Dispatcher.DispatchAsync(async () =>
                {
                    if (!cts.IsCancellationRequested)
                        await DraftChangedAsync(this, new ClipUpdateEventArgs
                        {
                            SourceId = video.Id,
                            SourceName = video.DisplayName,
                            Reason = ClipUpdateReason.PropertyChanged,
                            DetailInfo = $"Created hidden soundtrack for {video.DisplayName}",
                            NoSave = true,
                        });
                });
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
            catch (Exception ex) { Log(ex, "Synchronize generated soundtrack", this); }
            finally
            {
                if (ReferenceEquals(Interlocked.CompareExchange(ref _generatedSoundTrackSyncCts, null, cts), cts)) cts.Dispose();
            }
        });
    }

    private void CancelGeneratedSoundTrackSync()
    {
        var cts = Interlocked.Exchange(ref _generatedSoundTrackSyncCts, null);
        cts?.Cancel();
        cts?.Dispose();
    }

    private void SyncGeneratedSoundTrack(ClipElementUI video)
    {
        var track = GetBoundSoundTrack(video);
        if (track is null || !SoundTrackMetadata.ReadBool(track.ExtraData, SoundTrackMetadata.GeneratedFromVideoKey)) return;

        int targetTrack = video.origTrack ?? 0;
        if (track.origTrack != targetTrack && Tracks.TryGetValue(targetTrack, out var targetLayout))
        {
            if (track.origTrack is int oldTrack && Tracks.TryGetValue(oldTrack, out var oldLayout)) oldLayout.Children.Remove(track.Clip);
            targetLayout.Children.Add(track.Clip);
            track.origTrack = targetTrack;
        }

        track.SourcePath = video.SourcePath;
        track.SubLayerIndex = video.SubLayerIndex;
        track.Effects ??= new();
        foreach (var key in track.Effects.Where(p => p.Value is ISpeedVarianceProvider).Select(p => p.Key).ToArray())
            track.Effects.Remove(key);
        if (video.SpeedProvider is { } speed) track.Effects["__GeneratedAudioSpeed__"] = speed;
        track.lengthInFrame = video.lengthInFrame;
        track.SetTimelineStart(video.TimelineStartFrame ?? 0);
        track.relativeStartFrame = video.relativeStartFrame;
        track.maxFrameCount = video.maxFrameCount;
        track.sourceSecondPerFrame = video.sourceSecondPerFrame;
        track.ExtraData[SoundTrackMetadata.SourceClipIdKey] = video.Id.ToString("D");
        track.ShouldDisplayInUI = false;
        track.Clip.IsVisible = false;
        video.BindedSoundTrack = track.Id.ToString("D");
    }

    internal void SetClipAudioVolume(ClipElementUI clip, double volume)
    {
        var track = clip.ClipType == ClipMode.VideoClip ? GetBoundSoundTrack(clip) : clip;
        if (track is null) return;
        track.ExtraData[SoundTrackMetadata.VolumeKey] = Math.Clamp(volume, 0d, 1d);
    }

    internal void SetClipAudioEnabled(ClipElementUI clip, bool enabled)
    {
        var track = clip.ClipType == ClipMode.VideoClip ? GetBoundSoundTrack(clip) : clip;
        if (track is null) return;
        track.ExtraData[SoundTrackMetadata.EnabledKey] = enabled;
    }

    public async Task UnbindClipAudioAsync(ClipElementUI video, bool notify = true)
    {
        if (video.ClipType != ClipMode.VideoClip) return;
        SyncGeneratedSoundTrack(video);
        var track = GetBoundSoundTrack(video);
        if (track is null) return;

        int targetTrack = Tracks.Keys.Where(id => id < SubTrackOffset).DefaultIfEmpty(-1).Max() + 1;
        AddATrack(targetTrack);
        if (track.origTrack is int oldTrack && Tracks.TryGetValue(oldTrack, out var oldLayout)) oldLayout.Children.Remove(track.Clip);
        Tracks[targetTrack].Children.Add(track.Clip);
        track.origTrack = targetTrack;
        track.SubLayerIndex = targetTrack;
        track.ShouldDisplayInUI = true;
        track.Clip.IsVisible = true;
        track.ExtraData[SoundTrackMetadata.GeneratedFromVideoKey] = false;
        track.ExtraData.Remove(SoundTrackMetadata.SourceClipIdKey);
        video.BindedSoundTrack = string.Empty;
        video.ExtraData[SoundTrackMetadata.DetachedKey] = true;

        await UpdateAdjacencyForTrack();
        UpdateTimelineWidth();
        if (notify) OnClipChanged?.Invoke(this, new ClipUpdateEventArgs
        {
            SourceId = video.Id,
            SourceName = video.DisplayName,
            Reason = ClipUpdateReason.PropertyChanged,
            DetailInfo = $"Detached audio from {video.DisplayName}"
        });
        Log($"Detached soundtrack {track.Id} from video clip {video.Id}.");
    }

    internal int GetClipSourceFrameCount(ClipElementUI clip)
    {
        double frames = clip.maxFrameCount > 0 ? clip.maxFrameCount : (ulong)clip.relativeStartFrame + clip.lengthInFrame;
        if (ProjectInfo.TargetFrameRate > 0 && float.IsFinite(clip.sourceSecondPerFrame) && clip.sourceSecondPerFrame > 0)
            frames /= ProjectInfo.TargetFrameRate * (double)clip.sourceSecondPerFrame;
        return (int)Math.Clamp(Math.Round(frames), 1, int.MaxValue);
    }

    internal string? FindCachedRenderSource(string? source) => _remoteProjectSession?.FindCachedSource(source);

    internal string GetTimelineThumbnailDirectory(ClipElementUI clip)
        => ProjectCachePaths.ResolvePath(IsRemoteProject ? previewer.ProjectRoot : WorkingPath,
            ProjectCachePaths.TimelineThumbnailPath(clip.Id, FindCachedRenderSource(clip.SourcePath)));

    private void StartPerClipThumbGeneration(ClipElementUI clip)
    {
        if (clip.ClipType != ClipMode.VideoClip) return;
        if (string.IsNullOrWhiteSpace(clip.SourcePath)) return;
        var sourcePath = clip.SourcePath;
        RemoteAssetReference? remoteSource = null;
        if (!IsSplitRendering && sourcePath.StartsWith('$'))
        {
            if (!Assets.TryGetValue(sourcePath[1..], out var asset) && !GlobalAssetSnapshot.TryGetValue(sourcePath[1..], out asset)) return;
            if (string.IsNullOrWhiteSpace(asset.Path)) return;
            sourcePath = asset.Path;
            remoteSource = asset.RemoteSource;
        }
        if (clip.isInfiniteLength) return;
        if (string.IsNullOrWhiteSpace(WorkingPath)) return;
        if (IsSplitRendering && FindCachedRenderSource(sourcePath) is null) return;
        var clipId = clip.Id;
        var totalFrames = GetClipSourceFrameCount(clip);
        var outDir = GetTimelineThumbnailDirectory(clip);
        bool hadExisting = _perClipThumbCts.TryRemove(clipId, out var existingCts);
        if (hadExisting)
        {
            try { existingCts!.Cancel(); } catch { }
        }

        var cts = new CancellationTokenSource();
        _perClipThumbCts[clipId] = cts;
        var token = cts.Token;

        var completed = false;

        _ = Task.Run(async () =>
        {
            try
            {
                await TimelineThumbFileCheckGate.WaitAsync(token).ConfigureAwait(false);
                bool thumbnailsExist;
                try
                {
                    // Seed the image dimensions; visible tiles request their own source frames.
                    thumbnailsExist = File.Exists(Path.Combine(outDir, "0.png"));
                }
                finally { TimelineThumbFileCheckGate.Release(); }
                token.ThrowIfCancellationRequested();
                if (thumbnailsExist)
                {
                    completed = hadExisting || IsSplitRendering;
                    return;
                }
                var source = remoteSource is null || IsRemoteProject ? sourcePath : await RemoteAssetSources.ResolveAsync(remoteSource, token);
                await previewer.GenerateTimelineThumbnailsAsync(clipId, source, totalFrames,
                    1, 1, ThumbTargetWidth, token).ConfigureAwait(false);
                completed = true;
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                Log(ex, $"per-clip thumb gen failed for {clipId}", this);
            }
            finally
            {
                bool current = ((ICollection<KeyValuePair<Guid, CancellationTokenSource>>)_perClipThumbCts).Remove(new(clipId, cts))
                    && !token.IsCancellationRequested;
                cts.Dispose();
                if (completed && current)
                {
                    MainThread.BeginInvokeOnMainThread(async () =>
                    {
                        try
                        {
                            if (AlreadyDisappeared) return;
                            if (Clips.TryGetValue(clipId, out var currentClip)) ApplyClipPreview(currentClip, force: true);
                            if (Assets.Values.Any(a => a.ThumbnailPath == Path.Combine(outDir, "0.png")))
                                await AddClipView.RefreshAssetsAsync();
                        }
                        catch (Exception ex) { Log(ex, $"Refresh generated thumbnails for clip {clipId}", this); }
                    });
                }
            }
        });
    }

    private void ApplyClipPreview(ClipElementUI element, bool force = false)
    {
#if DIAGHUB_ENABLE_TRACE_SYSTEM
        using var previewMark = new UserMarkRange("Timeline.ClipPreview", $"clip={element.Id}");
#endif
        try
        {
            if (_activeClipPreviews.TryGetValue(element.Id, out var oldGen))
            {
                if (!force && oldGen.Refresh(element))
                {
                    element.ApplyInitializationFailureIndicator();
                    InvalidateClipPreviewViewport();
                    return;
                }
                oldGen.Dispose();
                _activeClipPreviews.Remove(element.Id);
            }

            if (element.ClipType is ClipMode.VideoClip or ClipMode.PhotoClip)
            {
                var previewGen = new OnClipUIPreview(this, element);
                _activeClipPreviews[element.Id] = previewGen;
                element.UpdateContent(previewGen.Update());
            }
            else
            {
                element.UpdateContent(null);
            }
            element.ApplyInitializationFailureIndicator();
            InvalidateClipPreviewViewport();

        }
        catch (Exception ex)
        {
            Log(ex, $"Apply clip preview for {element.Id}", this);
            if (_activeClipPreviews.Remove(element.Id, out var failed)) failed.Dispose();
            element.UpdateContent(null);
            InvalidateClipPreviewViewport();
        }
    }

    private async void Split_Clicked(object sender, EventArgs e)
    {
        var clip = _selected;
        if (clip is null || _selectedClipIds.Count != 1)
        {
            SetStatusText(Localized.DraftPage_OnlyAvailableWhenOneSelection);
            return;
        }
        if (!CanSessionEditClip(clip.Id))
        {
            ShowClipLockBlockedStatus(clip.Id);
            return;
        }
        try
        {
            uint frame = ClipTiming.RoundFrame(Math.Max(0, _currentFrame));
            var change = new ClipUpdateEventArgs
            {
                SourceId = clip.Id,
                SourceName = clip.DisplayName,
                Reason = ClipUpdateReason.ClipResized,
                DetailInfo = $"Split at frame {frame}"
            };
            if (IsReadonly || IsGuiBatchOverlayVisible) return;
            if (ProjectEditing is not null)
                await ExecuteUserEditAsync(ProjectEditKind.SplitClip, new { ClipId = clip.Id, FrameIndex = frame }, change);
            else
            {
                SplitClipAtFrame(clip, frame);
                OnClipChanged?.Invoke(clip.Id, change);
            }
            SetStatusText(Localized._Done);
        }
        catch (Exception ex)
        {
            Log(ex, "Split_Clicked", this);
            SetStatusText("Split failed");
        }
        finally
        {
            UpdateAdjacencyForTrack();
        }
    }




    private static string GetClipNameForChangeReason(ClipElementUI? clip, string? fallbackId = null)
    {
        if (!string.IsNullOrWhiteSpace(clip?.DisplayName))
        {
            return clip.DisplayName.Trim();
        }

        if (clip?.Id is not null)
        {
            return clip.Id.ToString();
        }

        return string.IsNullOrWhiteSpace(fallbackId) ? "Unknown Clip" : fallbackId.Trim();
    }

    private bool _suppressAddTrackButtonClick;

    private void RegisterAddTrackButtonGestures()
    {
        AddTrackButton.Pressed += (_, _) => _suppressAddTrackButtonClick = false;
        UIServices.RegisterSelectOrContextMenu(AddTrackButton, OnContextMenuClick: () =>
        {
#if ANDROID || IOS
            _suppressAddTrackButtonClick = true;
#endif
            AddTrack(true);
        });
    }

    private void AddTrackButton_Clicked(object sender, EventArgs e)
    {
        if (_suppressAddTrackButtonClick) return;
        AddTrack(false);
    }

    private void AddTrack(bool useSubTrack)
    {
        int newId = useSubTrack
            ? Tracks.Keys.Where(k => k >= SubTrackOffset).DefaultIfEmpty(SubTrackOffset - 1).Max() + 1
            : Tracks.Keys.Where(k => k < SubTrackOffset).DefaultIfEmpty(-1).Max() + 1;
        AddATrack(newId);
        string trackName = useSubTrack ? $"SubTrack {newId - SubTrackOffset}" : $"Track {newId}";
        Log($"Added {trackName}.");

        OnClipChanged?.Invoke(this, new ClipUpdateEventArgs
        {
            Reason = ClipUpdateReason.TrackAdd,
            SourceId = null,
            SourceName = trackName,
            DetailInfo = ClipUpdateEventArgs.BuildChangeReason(ClipUpdateReason.TrackAdd, details: $"{trackName} created")
        });
    }

    private int RecalculateMainTrackCount()
    {
        trackCount = Tracks.Keys.Count(k => k < SubTrackOffset);
        return trackCount;
    }

    private int? GetTrackIdFromHeaderBorder(Border? headerBorder)
    {
        if (headerBorder?.Content is not Grid grid)
        {
            return null;
        }

        var label = grid.Children.OfType<Label>().FirstOrDefault();
        return label?.BindingContext is int trackId ? trackId : null;
    }

    private void SetTrackIdToHeaderBorder(Border? headerBorder, int trackId)
    {
        if (headerBorder?.Content is not Grid grid)
        {
            return;
        }

        var label = grid.Children.OfType<Label>().FirstOrDefault();
        if (label is null)
        {
            return;
        }

        label.BindingContext = trackId;
        label.Text = BuildTrackHeaderText(trackId);
    }

    private void EnsureTrackExistsById(int trackId)
    {
        if (trackId < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(trackId));
        }

        while (!Tracks.ContainsKey(trackId))
        {
            if (trackId >= SubTrackOffset)
            {
                AddASubTrack(trackId);
            }
            else
            {
                AddATrack(trackId);
            }
        }
    }

    private void EnsureContinuousTrackIndices()
    {
        var remap = new Dictionary<int, int>();

        var mainContents = TrackContentLayout.Children.OfType<Border>().ToList();
        var mainHeaders = TrackHeadLayout.Children.OfType<Border>().ToList();
        for (int i = 0; i < mainContents.Count; i++)
        {
            var content = mainContents[i];
            var oldId = content.BindingContext is int oldTrackId ? oldTrackId : i;
            var newId = i;
            remap[oldId] = newId;

            content.BindingContext = newId;
            if (content.Content is AbsoluteLayout track)
            {
                track.BindingContext = newId;
            }

            if (i < mainHeaders.Count)
            {
                SetTrackIdToHeaderBorder(mainHeaders[i], newId);
            }
        }

        var subContents = SubTrackContentLayout.Children.OfType<Border>().ToList();
        var subHeaders = SubTrackHeadLayout.Children.OfType<Border>().ToList();
        for (int i = 0; i < subContents.Count; i++)
        {
            var content = subContents[i];
            var oldId = content.BindingContext is int oldTrackId ? oldTrackId : (SubTrackOffset + i);
            var newId = SubTrackOffset + i;
            remap[oldId] = newId;

            content.BindingContext = newId;
            if (content.Content is AbsoluteLayout track)
            {
                track.BindingContext = newId;
            }

            if (i < subHeaders.Count)
            {
                SetTrackIdToHeaderBorder(subHeaders[i], newId);
            }
        }

        var rebuiltTracks = new ConcurrentDictionary<int, AbsoluteLayout>();
        foreach (var content in mainContents.Concat(subContents))
        {
            if (content.BindingContext is int tid && content.Content is AbsoluteLayout track)
            {
                rebuiltTracks[tid] = track;
            }
        }
        Tracks = rebuiltTracks;
        ProjectAnnotations.RemapTracks(ProjectInfo.Properties, remap);
        var mutedTracks = remap.Where(entry => MutedTracks.Contains((uint)entry.Key)).Select(entry => (uint)entry.Value).ToArray();
        MutedTracks.Clear();
        MutedTracks.UnionWith(mutedTracks);

        foreach (var clip in Clips.Values)
        {
            if (clip.origTrack is int oldTrack && remap.TryGetValue(oldTrack, out var mappedTrack))
            {
                clip.origTrack = mappedTrack;
            }

            if (remap.TryGetValue(clip.SubLayerIndex, out var mappedSubLayer))
            {
                clip.SubLayerIndex = mappedSubLayer;
            }
        }

        foreach (var clipId in _keyboardMoveOriginalPlacement.Keys.ToList())
        {
            var placement = _keyboardMoveOriginalPlacement[clipId];
            if (remap.TryGetValue(placement.Track, out var mappedTrack))
            {
                _keyboardMoveOriginalPlacement[clipId] = (mappedTrack, placement.X);
            }
        }

        RecalculateMainTrackCount();
        UpdateTrackHeaderLayoutForViewport();
        UpdatePlayheadHeight();
        UpdateTimelineWidth();
        _ = UpdateAdjacencyForTrack();
    }

    private void RemoveTrackAndReindex(int trackId)
    {
        if (!Tracks.TryGetValue(trackId, out var trackLayout))
        {
            return;
        }

        var clipsToDelete = Clips.Values
            .Where(c => c is not null && c.origTrack == trackId)
            .ToList();

        foreach (var clip in clipsToDelete)
        {
            RemoveClipFromSelection(clip);
            trackLayout.Children.Remove(clip.Clip);
            Clips.TryRemove(clip.Id, out _);
            try
            {
                RemoveClipTransformBindings(clip.Id.ToString());
            }
            catch { }
        }

        if (trackId >= SubTrackOffset)
        {
            var head = SubTrackHeadLayout.Children
                .OfType<Border>()
                .FirstOrDefault(b => GetTrackIdFromHeaderBorder(b) == trackId);
            var content = SubTrackContentLayout.Children
                .OfType<Border>()
                .FirstOrDefault(b => b.BindingContext is int tid && tid == trackId);

            if (head is not null) SubTrackHeadLayout.Children.Remove(head);
            if (content is not null) SubTrackContentLayout.Children.Remove(content);
        }
        else
        {
            var head = TrackHeadLayout.Children
                .OfType<Border>()
                .FirstOrDefault(b => GetTrackIdFromHeaderBorder(b) == trackId);
            var content = TrackContentLayout.Children
                .OfType<Border>()
                .FirstOrDefault(b => b.BindingContext is int tid && tid == trackId);

            if (head is not null) TrackHeadLayout.Children.Remove(head);
            if (content is not null) TrackContentLayout.Children.Remove(content);
        }

        Tracks.TryRemove(trackId, out _);
        EnsureContinuousTrackIndices();
        _ = RefreshSelectionUiAsync();
    }

    public void AddATrack(int trackId)
    {
        if (trackId < 0)
        {
            trackId = 0;
        }

        if (trackId >= SubTrackOffset)
        {
            AddASubTrack(trackId);
            return;
        }

        var nextMainTrackId = Tracks.Keys.Where(k => k < SubTrackOffset).DefaultIfEmpty(-1).Max() + 1;
        if (trackId > nextMainTrackId)
        {
            for (int missing = nextMainTrackId; missing < trackId; missing++)
            {
                AddATrack(missing);
            }
        }

        if (Tracks.ContainsKey(trackId))
        {
            return;
        }

        var head = CreateTrackHeader(trackId);
        AbsoluteLayout track = new AbsoluteLayout();

        Border content = new Border
        {
            Content = track,
            HeightRequest = 60.0,
            Margin = new Thickness(0.0, 0.0, 0.0, 2.0),
            BindingContext = trackId
        };


        var UnselectTapGesture = new TapGestureRecognizer();
        UnselectTapGesture.Tapped += UnSelectTapGesture_Tapped;
        var timelineTrackTapGesture = new TapGestureRecognizer();
        timelineTrackTapGesture.Tapped += TimelineTrackTapGesture_Tapped;
        var contextTrackTapGesture = new TapGestureRecognizer { Buttons = ButtonsMask.Secondary };
        contextTrackTapGesture.Tapped += (_, e) => ContextTrackTapGesture_Tapped(track, trackId, e);

        track.BindingContext = trackId;
        track.GestureRecognizers.Add(timelineTrackTapGesture);
        track.GestureRecognizers.Add(contextTrackTapGesture);
        head.GestureRecognizers.Add(UnselectTapGesture);
        AttachTimelineLongPress(track, () => trackId, () => track);

        Tracks.AddOrUpdate(trackId, track, (_, _) => track);

        TrackHeadLayout.Children.Insert(TrackHeadLayout.Count, head);
        TrackContentLayout.Children.Add(content);
        RecalculateMainTrackCount();
        UpdateTrackHeaderLayoutForViewport();
        UpdatePlayheadHeight();
    }

    public void AddASubTrack(int trackId)
    {
        if (trackId < SubTrackOffset)
        {
            trackId = SubTrackOffset;
        }

        var nextSubTrackId = Tracks.Keys.Where(k => k >= SubTrackOffset).DefaultIfEmpty(SubTrackOffset - 1).Max() + 1;
        if (trackId > nextSubTrackId)
        {
            for (int missing = nextSubTrackId; missing < trackId; missing++)
            {
                AddASubTrack(missing);
            }
        }

        if (Tracks.ContainsKey(trackId)) return;

        var head = CreateTrackHeader(trackId);
        AbsoluteLayout track = new AbsoluteLayout();

        var UnselectTapGesture = new TapGestureRecognizer();
        UnselectTapGesture.Tapped += UnSelectTapGesture_Tapped;
        var timelineTrackTapGesture = new TapGestureRecognizer();
        timelineTrackTapGesture.Tapped += TimelineTrackTapGesture_Tapped;
        var contextTrackTapGesture = new TapGestureRecognizer { Buttons = ButtonsMask.Secondary };
        contextTrackTapGesture.Tapped += (_, e) => ContextTrackTapGesture_Tapped(track, trackId, e);

        track.BindingContext = trackId;
        track.GestureRecognizers.Add(timelineTrackTapGesture);
        track.GestureRecognizers.Add(contextTrackTapGesture);
        head.GestureRecognizers.Add(UnselectTapGesture);
        AttachTimelineLongPress(track, () => trackId, () => track);

        Tracks.AddOrUpdate(trackId, track, (_, _) => track);

        Border content = new Border
        {
            Content = track,
            HeightRequest = 60.0,
            Margin = new Thickness(0.0, 0.0, 0.0, 2.0),
            BindingContext = trackId
        };

        SubTrackHeadLayout.Children.Add(head);
        SubTrackContentLayout.Children.Add(content);
        UpdateTrackHeaderLayoutForViewport();
        UpdatePlayheadHeight();
    }

    private Border CreateTrackHeader(int trackId)
    {
        var label = new Label
        {
            Text = BuildTrackHeaderText(trackId),
            VerticalOptions = LayoutOptions.Center,
            LineBreakMode = LineBreakMode.TailTruncation,
            MaxLines = 1,
            BindingContext = trackId,
            AutomationId = $"Draft_TrackHeaderLabel_{trackId}"
        };
        var muteIcon = new FontImageSource { FontFamily = "Icons", Size = 18 };
        muteIcon.SetAppThemeColor(FontImageSource.ColorProperty, Colors.Black, Colors.White);
        var muteBtn = new ImageButton
        {
            Style = (Style)Resources["DraftTrackMuteButtonStyle"],
            Source = muteIcon,
            IsEnabled = !IsReadonly,
            AutomationId = $"Draft_TrackMute_{trackId}"
        };
        var removeBtn = new ImageButton
        {
            Source = ImageHelper.LoadFromAsset("icon_remove"),
            WidthRequest = 16,
            HeightRequest = 16,
            AutomationId = $"Draft_TrackRemove_{trackId}"
        };
        if (!BetterAccessibilityMode)
        {
            DisableTabFocusOnWindows(muteBtn);
            DisableTabFocusOnWindows(removeBtn);
        }

        var grid = new Grid
        {
            ColumnDefinitions =
            {
                new ColumnDefinition { Width = GridLength.Star },
                new ColumnDefinition { Width = GridLength.Auto },
                new ColumnDefinition { Width = GridLength.Auto }
            },
            Padding = 4
        };
        grid.Add(label, 0);
        grid.Add(muteBtn, 1);
        grid.Add(removeBtn, 2);
        var head = new Border
        {
            Content = grid,
            HeightRequest = 60.0,
            Margin = new Thickness(0.0, 0.0, 0.0, 2.0),
            AutomationId = $"Draft_TrackHeader_{trackId}"
        };
        UpdateTrackMuteButton(muteBtn, trackId);
        muteBtn.Clicked += async (_, _) =>
        {
            if (IsReadonly || IsGuiBatchOverlayVisible || GetTrackIdFromHeaderBorder(head) is not int id) return;
            bool muted = !MutedTracks.Contains((uint)id);
            var change = new ClipUpdateEventArgs
            {
                Reason = ClipUpdateReason.PropertyChanged,
                DetailInfo = muted ? Localized.DraftPage_Track_Mute : Localized.DraftPage_Track_Unmute,
                SourceName = BuildTrackHeaderText(id)
            };
            try
            {
                if (ProjectEditing is not null)
                    await ExecuteUserEditAsync(ProjectEditKind.SetTrackMuted, new { TrackId = id, Muted = muted }, change, refreshContent: false);
                else
                {
                    if (muted) MutedTracks.Add((uint)id);
                    else MutedTracks.Remove((uint)id);
                    UpdateTrackMuteButton(muteBtn, id);
                    OnClipChanged?.Invoke(this, change);
                }
            }
            catch (Exception ex) { Log(ex, "Change track mute", this); SetStateFail(ex.Message); }
        };
        removeBtn.Clicked += async (_, _) =>
        {
            if (IsReadonly || IsGuiBatchOverlayVisible || GetTrackIdFromHeaderBorder(head) is not int id) return;
            var change = new ClipUpdateEventArgs
            {
                Reason = ClipUpdateReason.PropertyChanged,
                DetailInfo = $"Removed track {id}",
                SourceName = BuildTrackHeaderText(id)
            };
            try
            {
                if (ProjectEditing is not null)
                    await ExecuteUserEditAsync(ProjectEditKind.RemoveTrack, new { TrackId = id }, change);
                else
                {
                    RemoveTrackAndReindex(id);
                    OnClipChanged?.Invoke(this, change);
                }
            }
            catch (Exception ex) { Log(ex, "Remove timeline track", this); SetStateFail(ex.Message); }
        };
        return head;
    }

    private void UpdateTrackMuteButton(ImageButton button, int trackId)
    {
        bool muted = MutedTracks.Contains((uint)trackId);
        ((FontImageSource)button.Source).Glyph = muted ? "\ue04f" : "\ue050";
        string action = muted ? Localized.DraftPage_Track_Unmute : Localized.DraftPage_Track_Mute;
        ToolTipProperties.SetText(button, action);
        SemanticProperties.SetDescription(button, action);
    }

    internal void RestoreMutedTracks(DraftStructureJSON draft)
    {
        MutedTracks.Clear();
        MutedTracks.UnionWith(draft.MutedTracks ?? []);
        foreach (uint id in MutedTracks.Where(id => id <= int.MaxValue).Order())
            EnsureTrackExistsById((int)id);
        RefreshTrackHeaderTexts();
    }

    private bool ShouldUseCompactTrackHeaderText()
    {
        var w = this.Window?.Width;
        if (w is not null && w > 0)
        {
            return IsMobileForm || w <= NarrowTrackHeaderWindowThreshold;
        }

        return IsMobileForm || (Width > 0 && Width <= NarrowTrackHeaderWindowThreshold);
    }

    private string BuildTrackHeaderText(int trackId)
    {
        if (ShouldUseCompactTrackHeaderText())
        {
            return trackId >= SubTrackOffset ? $"S{trackId - SubTrackOffset}" : $"#{trackId}";
        }

        return trackId >= SubTrackOffset
            ? Localized.DraftPage_Track_Sub(trackId - SubTrackOffset)
            : Localized.DraftPage_Track(trackId);
    }

    private void RefreshTrackHeaderTexts()
    {
        void RefreshContainer(Layout layout)
        {
            foreach (var child in layout.Children)
            {
                if (child is not Border { Content: Grid grid }) continue;
                var label = grid.Children.OfType<Label>().FirstOrDefault();
                if (label?.BindingContext is int trackId)
                {
                    label.Text = BuildTrackHeaderText(trackId);
                    if (grid.Children[1] is ImageButton muteBtn) UpdateTrackMuteButton(muteBtn, trackId);
                }
            }
        }

        RefreshContainer(TrackHeadLayout);
        RefreshContainer(SubTrackHeadLayout);
    }

    private void UpdateTrackHeaderLayoutForViewport()
    {
        if (TracksContentGrid?.ColumnDefinitions?.Count < 2)
        {
            return;
        }

        var compact = ShouldUseCompactTrackHeaderText();
        var headCol = compact
            ? new GridLength(NarrowTrackHeaderColumnWidth, GridUnitType.Absolute)
            : new GridLength(1, GridUnitType.Star);
        var contentCol = compact
            ? new GridLength(1, GridUnitType.Star)
            : new GridLength(8, GridUnitType.Star);

        TracksContentGrid.ColumnDefinitions[0].Width = headCol;
        TracksContentGrid.ColumnDefinitions[1].Width = contentCol;
        RefreshTrackHeaderTexts();
    }

    private async void AddClip_Clicked(object sender, EventArgs e)
    {
        await OpenWorkspaceWindowAsync("clips.add");
    }

    public void BeginClipPlacement(Func<int, double, ClipElementUI> clipFactory, Predicate<int>? trackFilter = null, string? name = null, Action? afterPlacement = null)
    {
        ArgumentNullException.ThrowIfNull(clipFactory);
        HideQuickAddMenu();
        _pendingClipPlacementName = name;
        _pendingClipPlacementFactory = clipFactory;
        _pendingClipPlacementTrackFilter = trackFilter;
        _pendingClipPlacementAfterPlacement = afterPlacement;
        SetStateOK();
        AddClip.IsVisible = false;
        AssetPanelButton.IsVisible = false;
        //SpiltButton.IsVisible = false;

        Dispatcher.Dispatch(() =>
        {
            if (IsMobileForm)
            {
                SetPlayPauseIconToClose();
                CurrentPlayheadLabel.IsVisible = false;
            }
        });

        LeftInfoLabel.Text = IsMobileForm ? Localized.DraftPage_AddClipView_ClickToPlace_Compact(name ?? "Clip") : Localized.DraftPage_AddClipView_ClickToPlace(name ?? "Clip");
        SetStatusText(Localized.DraftPage_AddClipView_ClickToPlace(name ?? "Clip"));
    }

    public void CancelPendingClipPlacement(string? statusText = null, bool restoreKeyboardPreview = true)
    {
        _pendingClipPlacementAfterPlacement = null;
        if (PendingScriptTemplate is { } runner)
        {
            PendingScriptTemplate = null;
            _ = runner.DisposeAsync();
        }
        if (IsClipMoving)
        {
            if (restoreKeyboardPreview)
            {
                RestoreKeyboardMovePreview();
            }
            EndKeyboardMoveSession();
        }

        _pendingClipPlacementFactory = null;
        _pendingClipPlacementTrackFilter = null;
        Dispatcher.Dispatch(() =>
        {
            LeftInfoLabel.Text = "";
            AddClip.IsVisible = true;
            AssetPanelButton.IsVisible = true;
            if (IsMobileForm)
            {
                SetPlayPauseIconToPlay();
                CurrentPlayheadLabel.IsVisible = true;
            }
        });
    }

    private async void TimelineTrackTapGesture_Tapped(object? sender, TappedEventArgs e)
    {
        if (_suppressTimelineTapOnce)
        {
            _suppressTimelineTapOnce = false;
            return;
        }

        if (IsClipMoving && _keyboardMoveHasMoved)
        {
            SetStatusText(Localized.DraftPage_KeyboardMove_Enabled);
            return;
        }

        if (_pendingClipPlacementFactory is null)
        {
            UnSelectTapGesture_Tapped(sender, e);
            return;
        }

        if (sender is not AbsoluteLayout trackLayout || trackLayout.BindingContext is not int trackId)
        {
            SetStatusText(Localized.DraftPage_AddClipView_ClickToPlace_InvaildPlace);
            return;
        }

        if (_pendingClipPlacementTrackFilter is not null && !_pendingClipPlacementTrackFilter(trackId))
        {
            SetStatusText(trackId >= SubTrackOffset
                ? Localized.DraftPage_AddClipView_ClickToPlace_InvaildPlace_MainOnly(_pendingClipPlacementName ?? "Clip")
                : Localized.DraftPage_AddClipView_ClickToPlace_InvaildPlace_SubOnly(_pendingClipPlacementName ?? "Clip"));
            return;
        }

        var position = e.GetPosition(trackLayout);
        if (position is null)
        {
            SetStatusText(Localized.DraftPage_AddClipView_ClickToPlace_InvaildPlace);
            return;
        }

        var clipFactory = _pendingClipPlacementFactory;
        var trackFilter = _pendingClipPlacementTrackFilter;
        _pendingClipPlacementFactory = null;
        _pendingClipPlacementTrackFilter = null;

        try
        {
            double startX = Math.Max(0, SnapPixels(position.Value.X));
            var clip = clipFactory(trackId, startX);
            string clipName = GetClipNameForChangeReason(clip, clip.Id.ToString());

            OnClipChanged?.Invoke(this, new ClipUpdateEventArgs
            {
                SourceId = clip.Id,
                SourceName = clipName,
                Reason = ClipUpdateReason.ClipAdded,
                DetailInfo = ClipUpdateEventArgs.BuildChangeReason(
                    ClipUpdateReason.ClipAdded,
                    clipName,
                    $"Placed at track {trackId}, x={Math.Round(startX, 2)}")
            });

            var afterPlacement = _pendingClipPlacementAfterPlacement;
            _pendingClipPlacementAfterPlacement = null;
            afterPlacement?.Invoke();

            SetStateOK();
            SetStatusText(Localized.DraftPage_AddClipView_ClickToPlace_Done(clip.DisplayName));
            await RefreshSelectionUiAsync();
            if (IsClipMoving)
            {
                EndKeyboardMoveSession();
            }
        }
        catch (Exception ex)
        {
            _pendingClipPlacementFactory = clipFactory;
            _pendingClipPlacementTrackFilter = trackFilter;
            Log(ex, "TimelineTrackTapGesture_Tapped", this);
            SetStateFail("Failed to place the clip");
        }
        finally
        {
            Dispatcher.Dispatch(() =>
            {
                if (IsMobileForm)
                {
                    SetPlayPauseIconToPlay();
                    CurrentPlayheadLabel.IsVisible = true;
                }
                AddClip.IsVisible = true;
                AssetPanelButton.IsVisible = true;
                LeftInfoLabel.Text = "";
            });

        }
    }
    #endregion

    #region select clip
    private bool IsClipSelected(ClipElementUI clip)
    {
        return _selectedClipIds.Contains(clip.Id);
    }

    private void AddClipToSelection(ClipElementUI clip)
    {
        if (!_selectedClipIds.Add(clip.Id)) return;
        _selectedOrigColorByClipId.TryAdd(clip.Id, clip.Clip.Background);
        clip.Clip.Background = Colors.YellowGreen;
        _selected = clip;
        OnPropertyChanged(nameof(SelectedAnyClip));
    }

    private void RemoveClipFromSelection(ClipElementUI clip)
    {
        if (!_selectedClipIds.Remove(clip.Id)) return;

        if (_selectedOrigColorByClipId.TryRemove(clip.Id, out var origColor))
        {
            clip.Clip.Background = origColor ?? ClipElementUI.DetermineAssetColor(clip.ClipType);
        }
        else
        {
            clip.ApplyClipColor();
        }

        if (_selected?.Id == clip.Id)
        {
            _selected = _selectedClipIds
                .Select(id => Clips.TryGetValue(id, out var selectedClip) ? selectedClip : null)
                .FirstOrDefault(c => c is not null);
        }
    }

    private void ClearSelectionInternal()
    {
        var selectedIds = _selectedClipIds.ToArray();
        foreach (var id in selectedIds)
        {
            if (Clips.TryGetValue(id, out var clip))
            {
                if (_selectedOrigColorByClipId.TryRemove(id, out var origColor))
                {
                    clip.Clip.Background = origColor ?? ClipElementUI.DetermineAssetColor(clip.ClipType);
                }
                else
                {
                    clip.ApplyClipColor();
                }
            }
        }

        _selectedClipIds.Clear();
        _selected = null;
        OnPropertyChanged(nameof(_ShouldShowClipMoveControlInCenterInfoBar));
        OnPropertyChanged(nameof(_ShouldShowCenterCompactControlGrid));
        OnPropertyChanged(nameof(SelectedAnyClip));
    }

    private async Task RefreshSelectionUiAsync(bool refreshPreview = true, string? selectedTab = null)
    {
#if DIAGHUB_ENABLE_TRACE_SYSTEM
        using var selectionMark = new UserMarkRange("Properties.RefreshSelection", $"selected={_selectedClipIds.Count}");
#endif
        var version = Interlocked.Increment(ref _selectionUiVersion);

        if (_selectedClipIds.Count == 0)
        {
            SetStatusText(Localized.DraftPage_EverythingFine);
            ClipEditor.SetClip(null, null);
            if (LockScrollViewAfterSelection) SetTimelineScrollEnabled(true);
            RightContentBorder.Content = CreatePropertiesPlaceholder(Localized.DraftPage_PropertyPanel_SelectToContinue);
            await RefreshFixedClipInfoAsync(null);
            SelectedClipChanged?.Invoke(this, EventArgs.Empty);
            return;
        }

        if (_selected is null || !_selectedClipIds.Contains(_selected.Id))
        {
            _selected = _selectedClipIds
                .Select(id => Clips.TryGetValue(id, out var selectedClip) ? selectedClip : null)
                .FirstOrDefault(c => c is not null);
        }

        if (_selectedClipIds.Count == 1 && _selected is not null)
        {
            var clip = _selected;
            var sw = Stopwatch.StartNew();
            SetStatusText(Localized.DraftPage_Selected(clip.DisplayName));
            if (LockScrollViewAfterSelection) SetTimelineScrollEnabled(false);
            SelectedClipChanged?.Invoke(this, EventArgs.Empty);
            bool canEditSelected = CanSessionEditClip(clip.Id);
            if (canEditSelected
                && clip.ClipType != ClipMode.AudioClip
                && clip.ClipType != ClipMode.MarkingClip
                && clip.ClipType != ClipMode.Special)
            {
                ClipEditor.SetClip(clip, Assets.TryGetValue(clip.Id.ToString(), out var asset) ? asset : null);
            }
            else
            {
                ClipEditor.SetClip(null, null);
            }

            await Task.Yield();
            if (version != Volatile.Read(ref _selectionUiVersion) || _selected?.Id != clip.Id) return;

            var previewTask = refreshPreview && clip.ClipType != ClipMode.AudioClip
                && clip.ClipType != ClipMode.MarkingClip
                && clip.ClipType != ClipMode.Special
                ? RefreshPreviewFromCurrentProviderAsync()
                : Task.CompletedTask;
            if (IsFixedLayout)
            {
                await RefreshFixedClipInfoAsync(clip);
            }
            else
            {
                RightContentBorder.Content = await BuildPropertyPanelOrLockPlaceholderAsync(clip, selectedTab);
            }
            await previewTask;
            if (version == Volatile.Read(ref _selectionUiVersion) && _selected?.Id == clip.Id)
            {
                LogDiagnostic($"Refreshed selection UI for clip {clip.Id} in {sw.ElapsedMilliseconds}ms");
            }
            return;
        }

        SetStatusText(Localized.DraftPage_SelectedManyClipsCount(_selectedClipIds.Count));
        ClipEditor.SetClip(null, null);
        if (LockScrollViewAfterSelection) SetTimelineScrollEnabled(false);
        RightContentBorder.Content = new Label
        {
            Text = Localized.DraftPage_SelectedManyClips,
            HorizontalOptions = LayoutOptions.Center,
            VerticalOptions = LayoutOptions.Center
        };
        await RefreshFixedClipInfoAsync(null);
        OnPropertyChanged(nameof(_ShouldShowClipMoveControlInCenterInfoBar));
        OnPropertyChanged(nameof(_ShouldShowCenterCompactControlGrid));
        OnPropertyChanged(nameof(SelectedAnyClip));
        SelectedClipChanged?.Invoke(this, EventArgs.Empty);
    }

    private async void DoubleTapGesture_Tapped(object? sender, TappedEventArgs e)
    {
        if (!IsMobileForm && !EnableClipInfoPopup) return;
        if (sender is not Border border) return;
        if (!IsTapWithinBorderInteractiveBounds(border, e)) return;
        if (border.BindingContext is not ClipElementUI clip) return;
        LogDiagnostic($"Clip {clip.Id} double clicked, state:{clip.MovingStatus}");
        await ShowAPopup(clip: clip, border: border);

    }

    private async void MultiSelectToggleButton_Toggled(object? sender, ToggledEventArgs e)
    {
        MultiSelectEnabled = e.Value;
        OnPropertyChanged(nameof(MultiSelectEnabled));
        if (!MultiSelectEnabled && _selectedClipIds.Count > 1)
        {
            var keep = _selected;
            ClearSelectionInternal();
            if (keep is not null)
            {
                AddClipToSelection(keep);
            }
        }

        await RefreshSelectionUiAsync();
    }

    private void KeyframeRecordingToggleButton_Toggled(object sender, ToggledEventArgs e)
    {
        IsKeyframeRecordingEnabled = e.Value;
    }

    private void ToggleTimelineScroll()
        => SetTimelineScrollEnabled(!IsTimelineScrollEnabled);


    private static bool IsTapWithinBorderInteractiveBounds(Border border, TappedEventArgs? e)
    {
        if (e is null)
        {
            return true;
        }

        var position = e.GetPosition(border);
        if (position is null)
        {
            return false;
        }

        var width = border.Width > 0 ? border.Width : border.WidthRequest;
        var height = border.Height > 0 ? border.Height : border.HeightRequest;
        if (double.IsNaN(width) || width <= 0 || double.IsNaN(height) || height <= 0)
        {
            return true;
        }

        const double tolerance = 0.5;
        return position.Value.X >= -tolerance
            && position.Value.X <= width + tolerance
            && position.Value.Y >= -tolerance
            && position.Value.Y <= height + tolerance;
    }


    private async void SelectTapGesture_Tapped(object? sender, TappedEventArgs e)
    {
        if (_suppressClipTapOnce)
        {
            _suppressClipTapOnce = false;
            return;
        }
        if (sender is not Border border) return;
        if (!IsTapWithinBorderInteractiveBounds(border, e)) return;
        if (border.BindingContext is not ClipElementUI clip) return;
        LogDiagnostic($"Clip {clip.Id} clicked, state:{clip.MovingStatus}");
        if (clip.MovingStatus != ClipMovingStatus.Free) return;

        if (MultiSelectEnabled)
        {
            if (IsClipSelected(clip))
            {
                RemoveClipFromSelection(clip);
            }
            else
            {
                AddClipToSelection(clip);
            }
        }
        else
        {
            ClearSelectionInternal();
            AddClipToSelection(clip);
        }

        OnPropertyChanged(nameof(_ShouldShowClipMoveControlInCenterInfoBar));
        OnPropertyChanged(nameof(_ShouldShowCenterCompactControlGrid));
        await RefreshSelectionUiAsync();
    }

    private Task OnClipEditorOverlayTappedAsync(Guid clipId)
    {
        if (MultiSelectEnabled || !Clips.TryGetValue(clipId, out var clip) || clip.MovingStatus != ClipMovingStatus.Free)
        {
            return Task.CompletedTask;
        }

        ClearSelectionInternal();
        AddClipToSelection(clip);
        OnPropertyChanged(nameof(_ShouldShowClipMoveControlInCenterInfoBar));
        OnPropertyChanged(nameof(_ShouldShowCenterCompactControlGrid));
        return RefreshSelectionUiAsync();
    }

    private async Task OnClipEditorOverlayDoubleTappedAsync(Guid clipId)
    {
        if (MultiSelectEnabled || !Clips.TryGetValue(clipId, out var clip) || clip.MovingStatus != ClipMovingStatus.Free)
        {
            return;
        }

        // Select the clip (same behavior as single tap)
        ClearSelectionInternal();
        AddClipToSelection(clip);
        OnPropertyChanged(nameof(_ShouldShowClipMoveControlInCenterInfoBar));
        OnPropertyChanged(nameof(_ShouldShowCenterCompactControlGrid));
        await RefreshSelectionUiAsync();

        // Then flash the clip in the timeline
        LogDiagnostic($"Clip {clip.Id} double-tapped in editor overlay, flashing in timeline");
        await FlashClipAsync(clip);
    }

    private async Task FlashClipAsync(ClipElementUI clip)
    {
        if (clip.Clip is null) return;

        var originalBackground = clip.Clip.Background;

        // Flash twice for a noticeable "闪一下" visual effect
        for (var i = 0; i < 2; i++)
        {
            clip.Clip.Background = Colors.White;
            await Task.Delay(100);
            clip.Clip.Background = originalBackground;
            await Task.Delay(100);
        }
    }

    private Task OnClipEditorBlankAreaTappedAsync()
    {
        // 不再在点击空白区域时取消选中，避免用户在预览区或其他地方误触导致
        // 属性面板被清空，从而无法继续编辑 Clip 属性。取消选中请用 Unselect 按钮。
        return Task.CompletedTask;
    }

    private async void ContextSelectTapGesture_Tapped(object? sender, TappedEventArgs e)
    {
        if (sender is not Border border) return;
        if (!IsTapWithinBorderInteractiveBounds(border, e)) return;
        if (border.BindingContext is not ClipElementUI clip) return;
        if (clip.MovingStatus != ClipMovingStatus.Free) return;
        if (IsClipMoving || _pendingClipPlacementFactory is not null) return;
        if (GetOverlayAnchor(e, border) is not Point anchor) return;

        var trackLayout = clip.origTrack is int trackId && Tracks.TryGetValue(trackId, out var layout)
            ? layout
            : null;
        double startX = trackLayout is not null && e.GetPosition(trackLayout) is Point position
            ? Math.Max(0, SnapPixels(position.X))
            : Math.Max(0, clip.Clip.TranslationX);
        await SelectContextClipAsync(clip);
        ShowDraftContextMenu(clip, clip.origTrack, startX, anchor);
    }

    public async Task SelectAClip(Guid? id = null)
    {
        ClipElementUI? clip = null;
        if (id is null)
        {
            var clipsKVP = Clips.Where(c => c.Value.ShouldDisplayInUI).ToDictionary(c => $"{c.Value.DisplayName} ({(string.IsNullOrWhiteSpace(c.Value.TypeName) ? c.Value.ClipType.ToString() : c.Value.TypeName)},{c.Value.Id})", c => c.Value);
            var selection = await DisplayActionSheetAsync(Localized.DraftPage_MenuBar_Edit_Select, Localized._Cancel, null, clipsKVP.Keys.ToArray());
            if (string.IsNullOrWhiteSpace(selection) || !clipsKVP.TryGetValue(selection, out clip)) return;
        }
        else if (id is Guid g)
        {
            if (!Clips.TryGetValue(g, out clip)) throw new KeyNotFoundException($"Clip with ID {id} not found");
        }

        if (clip is null)
        {
            throw new InvalidOperationException("The selected clip ID is invalid");
        }

        SelectTapGesture_Tapped(clip.Clip, null!);
    }

    private void UnSelectTapGesture_Tapped(object? sender, TappedEventArgs e)
    {
        if (_selectedClipIds.Count == 0) return;
        ClearSelectionInternal();
        _ = RefreshSelectionUiAsync();
    }

    public void UnselectClip(ClipElementUI? clip)
    {
        if (clip is null)
        {
            ClearSelectionInternal();
            _ = RefreshSelectionUiAsync();
            return;
        }

        RemoveClipFromSelection(clip);
        _ = RefreshSelectionUiAsync();
    }


    #endregion

    #region move clip
    private int GetTrackIdFromY(double absoluteY, bool isSubTrack)
    {
        VerticalStackLayout layout = isSubTrack ? SubTrackContentLayout : TrackContentLayout;
        double relativeY = absoluteY - GetAbsolutePosition(layout, null!).Y;
        foreach (var child in layout.Children)
        {
            if (child is Border b && b.BindingContext is int id
                && relativeY < b.Y + b.Height + b.Margin.Bottom)
            {
                return id;
            }
        }

        return -1;
    }

    private int GetClipDropTrack(Border border, int origTrack, double? translationY = null)
    {
        double centerY = GetAbsolutePosition(border, null!).Y
            + (translationY ?? border.TranslationY) - border.TranslationY
            + (border.Height > 0 ? border.Height : border.HeightRequest) / 2;
        return GetTrackIdFromY(centerY, origTrack >= SubTrackOffset);
    }

    private void ClipPaned(object? sender, PanUpdatedEventArgs e)
    {
        if (sender is not Border border) return;
        if (border.BindingContext is not ClipElementUI clip) return;
        if (_timelinePinching) return;

#if WINDOWS
        if (e.StatusType == GestureStatus.Started && !IsClipPanStartAuthorized(clip))
        {
            return;
        }
#endif
        if (e.StatusType == GestureStatus.Started && !CanSessionEditClip(clip.Id))
        {
            ShowClipLockBlockedStatus(clip.Id);
            return;
        }

        if (IsClipMoving)
        {
            if (e.StatusType == GestureStatus.Started)
            {
                SetStatusText(Localized.DraftPage_KeyboardMove_Enabled);
            }
            return;
        }

        if (clip.MovingStatus == ClipMovingStatus.Resize) return;
        var cid = clip.Id;

        if (clip.origTrack is null)
        {
            var kv = Tracks.FirstOrDefault(t => t.Value.Children.Contains(border));
            if (kv.Value != null) clip.origTrack = kv.Key;
        }
        int origTrack = clip.origTrack ?? 0;

        if (e.StatusType == GestureStatus.Running)
            HandlePanRunning(e, border, clip, cid, origTrack);
        else
            switch (e.StatusType)
            {
                case GestureStatus.Started:
                    HandlePanStarted(border, clip);
                    break;

                case GestureStatus.Completed:
                    HandlePanCompleted(border, clip, cid);
                    break;

                case GestureStatus.Canceled:
                    HandlePanCanceled(border, clip);
                    break;
            }
    }

    private void HandlePanStarted(Border border, ClipElementUI clip)
    {
        SetStateBusy();
        SetStatusText(Localized.DraftPage_WaitForUser);
        if (Denoise)
        {
            Xdenoiser.Reset();
            Ydenoiser.Reset();
        }
        clip.MovingStatus = ClipMovingStatus.Move;
        clip.layoutX = border.TranslationX;
        clip.layoutY = border.TranslationY;
        clip.defaultY = border.TranslationY;
    }

    private void HandlePanCanceled(Border border, ClipElementUI clip)
    {
        border.TranslationX = clip.layoutX;
        clip.MovingStatus = ClipMovingStatus.Free;
        border.TranslationY = 0;
        CleanupGhostAndShadow();
        _ = UpdateAdjacencyForTrack();
        SetStateOK();
        SetStatusText(Localized.DraftPage_EverythingFine);
    }

    private void HandlePanRunning(PanUpdatedEventArgs e, Border border, ClipElementUI clip, Guid cid, int origTrack)
    {
        if (clip.MovingStatus != ClipMovingStatus.Move) return;

        double xToBe = -1, yToBe = -1;

        if (Denoise)
        {
            xToBe = clip.layoutX + Xdenoiser.Process(e.TotalX);
            yToBe = clip.layoutY + Ydenoiser.Process(e.TotalY);
        }
        else
        {
            xToBe = clip.layoutX + e.TotalX;
            yToBe = clip.layoutY + e.TotalY;
        }

        bool ghostExists = _ghostByClipId.ContainsKey(cid);
        if (!ghostExists && GetClipDropTrack(border, origTrack, yToBe) != origTrack)
        {
            InitMoveBetweenTracks(clip, cid, border);
            ghostExists = true;
        }

        // If no ghost (still within same track), apply snapping and overlap resolution live
        if (!ghostExists)
        {
            double clipWidth = FrameToPixel(GetClipFrameRange(clip).Duration);
            int trackIndex = clip.origTrack ?? origTrack;
            double snapped = clip.CanSnapWhilePlacing ? SnapPixels(xToBe, cid, clipWidth) : FrameToPixel(EditPixelToFrame(Math.Max(0, xToBe)));
            double resolved = ResolveOverlapStartPixels(trackIndex, cid, snapped, clipWidth);
            border.TranslationX = resolved;
        }
        else
        {
            border.TranslationX = xToBe;
            border.TranslationY = yToBe;
            UpdateGhostAndShadow(border, cid, xToBe, origTrack);
        }
    }

    private void UpdateGhostAndShadow(Border border, Guid cid, double xToBe, int origTrack)
    {
        ClipElementUI ghostClip = Clips[_ghostByClipId[cid]];
        Point clipAbsolutePosition = GetAbsolutePosition(border, null!);
        Point overlayAbsolutePosition = GetAbsolutePosition(OverlayLayer, null!);
        ghostClip.Clip.TranslationX = clipAbsolutePosition.X - overlayAbsolutePosition.X - ghostClip.Clip.X;
        ghostClip.Clip.TranslationY = clipAbsolutePosition.Y - overlayAbsolutePosition.Y - ghostClip.Clip.Y;

        int newTrack = GetClipDropTrack(border, origTrack);

        ClipElementUI shadow = Clips[_shadowByClipId[cid]];
        // Apply snapping and overlap resolution for shadow placement
        double proposed = xToBe;
        double clipWidth = FrameToPixel(GetClipFrameRange(Clips[cid]).Duration);
        double snapped = SnapPixels(proposed, cid, clipWidth);
        if (Tracks.ContainsKey(newTrack))
        {
            // resolve overlaps on the target track
            var resolved = ResolveOverlapStartPixels(newTrack, cid, snapped, clipWidth);
            shadow.Clip.TranslationX = resolved;
        }
        else
        {
            shadow.Clip.TranslationX = snapped;
        }

        if (ShowShadow) UpdateShadowTrack(shadow, newTrack);
    }

    private void UpdateShadowTrack(ClipElementUI shadow, int newTrack)
    {
        if (shadow.origTrack == newTrack && shadow.Clip.Parent is not null) return;
        try
        {
            if (shadow.origTrack != newTrack)
                LogDiagnostic($"Drag shadow {shadow.Id} moved from track {shadow.origTrack} to {newTrack}.");
            if (shadow.origTrack.HasValue && Tracks.TryGetValue(shadow.origTrack.Value, out var oldTrackLayout))
            {
                oldTrackLayout.Children.Remove(shadow.Clip);
            }
            else
            {
                Tracks.Values
                    .FirstOrDefault(t => t.Children.Contains(shadow.Clip))
                    ?.Children.Remove(shadow.Clip);
            }

            bool canDrop = false;
            if (newTrack < SubTrackOffset)
            {
                canDrop = newTrack >= 0 && newTrack <= trackCount;
            }
            else
            {
                int maxSub = Tracks.Keys.Where(k => k >= SubTrackOffset).DefaultIfEmpty(SubTrackOffset - 1).Max();
                canDrop = newTrack <= maxSub + 1;
            }

            if (canDrop)
            {
                if (Tracks.ContainsKey(newTrack))
                {
                    Tracks[newTrack].Children.Add(shadow.Clip);
                    shadow.origTrack = newTrack;
                    SetStatusText(Localized.DraftPage_WaitForUser);
                }
                else
                {
                    shadow.origTrack = null;
                    SetStatusText(Localized.DraftPage_ReleaseToRemove);
                }

            }
            else
            {
                shadow.origTrack = null;
                SetStatusText(Localized.DraftPage_ReleaseToRemove);
            }
        }
        catch (Exception ex) //just ignore it, avoid crash
        {
            Log(ex, $"set shadow for {shadow.Id}", this);
        }
    }

    private async void HandlePanCompleted(Border border, ClipElementUI clip, Guid cid)
    {
        var subTrackCount = Tracks.Where(c => c.Key >= SubTrackOffset).Count();
        int mainTrackCount = Tracks.Where(c => c.Key < SubTrackOffset).Count();

        if (clip.MovingStatus != ClipMovingStatus.Move) return;

        if (ShowShadow && _shadowByClipId.TryRemove(cid, out var shadowId) && Clips.TryRemove(shadowId, out var shadowClip))
        {
            if (shadowClip.origTrack is int sTrack && Tracks.TryGetValue(sTrack, out var sLayout))
            {
                sLayout.Children.Remove(shadowClip.Clip);
            }
            else
            {
                Tracks.Values.FirstOrDefault(t => t.Children.Contains(shadowClip.Clip))?.Children.Remove(shadowClip.Clip);
            }
        }

        if (_ghostByClipId.TryRemove(cid, out var ghostId) && Clips.TryRemove(ghostId, out var ghostClip))
        {
            bool isSub = clip.origTrack >= SubTrackOffset;
            int newTrack = GetClipDropTrack(border, clip.origTrack ?? 0);
            LogDiagnostic($"Dropping clip {cid} from track {clip.origTrack} to {newTrack} at y={border.TranslationY}.");
            OverlayLayer.Children.Remove(ghostClip.Clip);

            if (clip.origTrack is int oldTrack && Tracks.TryGetValue(oldTrack, out var oldTrackLayout))
            {
                oldTrackLayout.Children.Remove(border);
            }

            if (newTrack == -1)
            {
                // Create new track
                if (isSub)
                {
                    // Find next available sub ID
                    int newId = Tracks.Keys.Where(k => k >= SubTrackOffset).DefaultIfEmpty(SubTrackOffset - 1).Max() + 1;
                    AddASubTrack(newId);
                    newTrack = newId;
                }
                else
                {
                    // Add main track
                    AddTrack(false);
                    newTrack = Tracks.Keys.Where(k => k < SubTrackOffset).Max();
                }
            }

            if (!Tracks.ContainsKey(newTrack))
            {
                if (_selectedClipIds.Contains(cid))
                {
                    _selectedClipIds.Remove(cid);
                    _selectedOrigColorByClipId.TryRemove(cid, out _);
                    if (_selected?.Id == cid) _selected = null;
                }
                Clips.TryRemove(cid, out _);
                SetStatusText(Localized.DraftPage_Removed);
                SetStateOK();
                LogDiagnostic($"clip {cid} removed.");
                return;
            }
            else
            {

                // snap X and resolve overlaps on target track before inserting
                double clipWidth = FrameToPixel(GetClipFrameRange(clip).Duration);
                double snappedX = clip.CanSnapWhilePlacing ? SnapPixels(border.TranslationX, cid, clipWidth) : border.TranslationX;
                double resolvedX = ResolveOverlapStartPixels(newTrack, cid, snappedX, clipWidth);
                border.TranslationX = resolvedX;

                if (clip.origTrack != newTrack)
                {
                    await ClipsTrackChanged(border, clip, newTrack);
                }
                else
                {
                    border.TranslationY = 0.0;
                    if (Tracks.TryGetValue(newTrack, out var currentTrack))
                    {
                        try
                        {
                            foreach (var item in Tracks)
                            {
                                item.Value.Children.Remove(border); //avoid add a same view to 2 different container, cause crash
                            }
                            currentTrack.Children.Add(border);
                        }
                        catch (Exception ex)
                        {
                            Log(ex, $"re-add clip {cid} to track {newTrack}", this);
                        }
                    }
                }
                Clips[cid].origTrack = newTrack;
            }

        }


        LogDiagnostic($"{cid} moved to {border.TranslationX},{border.TranslationY} in track:{clip.origTrack} ");
        clip.ProjectTiming();
        Log($"Committed clip {cid} position: track={clip.origTrack}, start={clip.TimelineStartFrame}, end={clip.TimelineEnd}.");
        string movedClipName = GetClipNameForChangeReason(clip, cid.ToString());
        OnClipChanged?.Invoke(cid, new ClipUpdateEventArgs
        {
            SourceId = cid,
            SourceName = movedClipName,
            Reason = ClipUpdateReason.ClipItselfMove,
            DetailInfo = ClipUpdateEventArgs.BuildChangeReason(
                ClipUpdateReason.ClipItselfMove,
                movedClipName,
                $"Moved to track {(clip.origTrack?.ToString() ?? "unknown")}, x={Math.Round(border.TranslationX, 2)}")
        });


        clip.MovingStatus = ClipMovingStatus.Free;
        CleanupGhostAndShadow();
        await UpdateAdjacencyForTrack();
        UpdateTimelineWidth();
        SetStateOK();
        SetStatusText(Localized.DraftPage_EverythingFine);
#if ANDROID
        OverlayLayer.IsVisible = false;
#endif


    }

    private async Task ClipsTrackChanged(Border border, ClipElementUI clip, int newTrack)
    {
        await Dispatcher.DispatchAsync(async () =>
        {
            try
            {
                border.TranslationY = 0;
                Tracks[newTrack].Add(border);
                Clips[clip.Id].defaultY = border.TranslationY;
                Clips[clip.Id].Clip = border;
                // update adjacency after adding to new track
                await UpdateAdjacencyForTrack(newTrack);
            }
            catch (Exception ex)
            {
                Log(ex, $"Set clip {clip.Id}", this);
                await DisplayAlertAsync(Localized._Info, Localized.DraftPage_FailToProcess, Localized._OK);
            }
        });

    }

    private void InitMoveBetweenTracks(ClipElementUI clipElementUI, Guid cid, Border border)
    {
#if ANDROID
        OverlayLayer.IsVisible = true;
#endif
        border.Stroke = Colors.Green;
        Border ghostBorder = new Border
        {
            Stroke = border.Stroke,
            StrokeThickness = border.StrokeThickness,
            Background = new SolidColorBrush(Colors.DeepSkyBlue),
            WidthRequest = border.WidthRequest,
            HeightRequest = border.HeightRequest,
            StrokeShape = border.StrokeShape,
        };

        var ghostId = Guid.NewGuid();
        ClipElementUI ghostElement = new ClipElementUI
        {
            Id = ghostId,
            IsGhost = true,
            layoutX = clipElementUI.layoutX,
            layoutY = clipElementUI.layoutY,
            defaultY = clipElementUI.defaultY,
            Clip = ghostBorder
        };

        _ghostByClipId[cid] = ghostId;

        Clips[cid].ghostLayoutX = clipElementUI.layoutX;
        Clips[cid].ghostLayoutY = clipElementUI.layoutY;
        Clips[ghostId] = ghostElement;
        OverlayLayer.Add(ghostBorder);

        Border shadowBorder = new Border
        {
            Stroke = border.Stroke,
            StrokeThickness = border.StrokeThickness,
            Background = new SolidColorBrush(Colors.DeepSkyBlue),
            WidthRequest = border.WidthRequest,
            HeightRequest = border.HeightRequest,
            StrokeShape = border.StrokeShape,
            Opacity = 0.45
        };

        var shadowId = Guid.NewGuid();
        ClipElementUI shadowElement = new ClipElementUI
        {
            Id = shadowId,
            IsShadow = true,
            Clip = shadowBorder,
            origTrack = null
        };
        _shadowByClipId[cid] = shadowId;
        Clips[shadowId] = shadowElement;
    }

    private void DeleteAClip(ClipElementUI? clip = null, bool suppressClipChangedEvent = false)
    {
        List<ClipElementUI> clipsToDelete = [];

        if (clip is not null)
        {
            clipsToDelete.Add(clip);
        }
        else if (_selectedClipIds.Count > 0)
        {
            clipsToDelete.AddRange(
                _selectedClipIds
                    .Select(id => Clips.TryGetValue(id, out var selectedClip) ? selectedClip : null)
                    .Where(c => c is not null)
                    .Cast<ClipElementUI>());
        }
        else if (_selected is not null)
        {
            clipsToDelete.Add(_selected);
        }

        if (clipsToDelete.Count == 0) return;
        if (!suppressClipChangedEvent && clipsToDelete.FirstOrDefault(c => !CanSessionEditClip(c.Id)) is { } blockedClip)
        {
            ShowClipLockBlockedStatus(blockedClip.Id);
            return;
        }

        foreach (var video in clipsToDelete.Where(c => c.ClipType == ClipMode.VideoClip).ToArray())
        {
            var track = GetBoundSoundTrack(video);
            if (track is not null
                && SoundTrackMetadata.ReadBool(track.ExtraData, SoundTrackMetadata.GeneratedFromVideoKey)
                && !clipsToDelete.Contains(track))
                clipsToDelete.Add(track);
        }

        var deletedNames = new List<string>(clipsToDelete.Count);

        foreach (var target in clipsToDelete)
        {
            RemoveClipFromSelection(target);

            if (target.origTrack is not null && Tracks.TryGetValue(target.origTrack.Value, out var trackLayout))
            {
                trackLayout.Children.Remove(target.Clip);
            }

            Clips.TryRemove(target.Id, out _);

            // Dispose the scroll-aware preview to unsubscribe from scroll events
            if (_activeClipPreviews.Remove(target.Id, out var previewGen))
                previewGen.Dispose();

            deletedNames.Add(GetClipNameForChangeReason(target, target.Id.ToString()));
            LogDiagnostic($"clip {target.Id} deleted.");

            try
            {
                RemoveClipTransformBindings(target.Id.ToString());
            }
            catch { }
        }

        if (!suppressClipChangedEvent)
        {
            var previewNames = string.Join(",", deletedNames.Take(3));
            var detail = deletedNames.Count <= 3
                ? $"Deleted {deletedNames.Count} clip(s): {previewNames}"
                : $"Deleted {deletedNames.Count} clip(s): {previewNames}, ...";

            OnClipChanged?.Invoke(this, new ClipUpdateEventArgs
            {
                Reason = ClipUpdateReason.ClipDeleted,
                DetailInfo = ClipUpdateEventArgs.BuildChangeReason(ClipUpdateReason.ClipDeleted, details: detail)
            });
        }

        InvalidateClipPreviewViewport();
        SetStatusText(Localized.DraftPage_Removed);
        if (!IsGuiRpcRequest) _ = RefreshSelectionUiAsync();
        OnPropertyChanged(nameof(_ShouldShowClipMoveControlInCenterInfoBar));
        OnPropertyChanged(nameof(_ShouldShowCenterCompactControlGrid));
        OnPropertyChanged(nameof(SelectedAnyClip));
    }

    private int CaptureSelectionToClipboard(bool fromCut)
    {
        var selection = _selectedClipIds
            .Select(id => Clips.TryGetValue(id, out var selectedClip) ? selectedClip : null)
            .Where(ShouldParticipateInTimelineLayout)
            .Cast<ClipElementUI>()
            .DistinctBy(c => c.Id)
            .OrderBy(c => c.origTrack ?? 0)
            .ThenBy(c => c.Clip.TranslationX)
            .ToList();

        if (selection.Count == 0 && ShouldParticipateInTimelineLayout(_selected))
        {
            selection.Add(_selected!);
        }

        if (selection.Count == 0)
        {
            SetStatusText(Localized.DraftPage_SelectOneOrManyToContinue);
            return 0;
        }

        _timelineClipboard.Clear();
        foreach (var clip in selection)
        {
            try
            {
                var dto = DraftImportAndExportHelper.ExportClipElementFromDraftPage(this, clip, wrapSoundtrackAsClip: true);
                var clonedDto = JsonSerializer.Deserialize<ClipDraftDTO>(JsonSerializer.Serialize(dto, savingOpts), savingOpts);
                if (clonedDto is null)
                {
                    continue;
                }

                _timelineClipboard.Add(new TimelineClipboardItem
                {
                    Dto = clonedDto,
                    TrackIndex = clip.origTrack ?? (int)clonedDto.LayerIndex
                });
            }
            catch (Exception ex)
            {
                Log(ex, $"copy clip {clip.Id}", this);
            }
        }

        _timelineClipboardFromCut = fromCut;

        if (_timelineClipboard.Count == 0)
        {
            SetStateFail(Localized.DraftPage_ClipboardNoContent);
            return 0;
        }

        SetStateOK();
        SetStatusText(fromCut
            ? Localized.DraftPage_CopyPaste_Cutted(_timelineClipboard.First().Dto.Name ?? "Clip")
            : Localized.DraftPage_CopyPaste_Copied(_timelineClipboard.First().Dto.Name ?? "Clip"));

        return _timelineClipboard.Count;
    }

    private async Task CutSelectionAsync()
    {
        var blocked = _selectedClipIds.Where(id => !CanSessionEditClip(id)).FirstOrDefault();
        if (blocked != Guid.Empty)
        {
            ShowClipLockBlockedStatus(blocked);
            return;
        }
        if (_selected is not null && !CanSessionEditClip(_selected.Id))
        {
            ShowClipLockBlockedStatus(_selected.Id);
            return;
        }
        var copied = CaptureSelectionToClipboard(true);
        if (copied <= 0)
        {
            return;
        }

        DeleteAClip(suppressClipChangedEvent: true);
        await UpdateAdjacencyForTrack();
        UpdateTimelineWidth();

        OnClipChanged?.Invoke(this, new ClipUpdateEventArgs
        {
            Reason = ClipUpdateReason.ClipDeleted,
            DetailInfo = ClipUpdateEventArgs.BuildChangeReason(
                ClipUpdateReason.ClipDeleted,
                details: $"Cut {copied} clip(s) from timeline")
        });
    }

    private async Task PasteClipboardAsync()
    {
        if (_timelineClipboard.Count == 0)
        {
            SetStatusText(Localized.DraftPage_ClipboardNoContent);
            return;
        }

        var orderedItems = _timelineClipboard
            .OrderBy(i => i.TrackIndex)
            .ThenBy(i => i.Dto.StartFrame)
            .ToList();

        int minTrack = orderedItems.Min(i => i.TrackIndex);
        uint minStartFrame = orderedItems.Min(i => i.Dto.StartFrame);
        string placementName = orderedItems.Count == 1
            ? (string.IsNullOrWhiteSpace(orderedItems[0].Dto.Name) ? "Clip" : orderedItems[0].Dto.Name)
            : $"{orderedItems.Count} Clips";

        BeginClipPlacement(
            (clickedTrack, clickedStartX) =>
            {
                return PlaceClipboardAt(clickedTrack, clickedStartX, orderedItems, minTrack, minStartFrame);
            },
            null,
            placementName);

        await Task.CompletedTask;
    }

    private async Task DuplicateSelectionAsync()
    {
        var origPasteboard = new List<TimelineClipboardItem>(_timelineClipboard);
        var origFromCut = _timelineClipboardFromCut.ToString();
        var copied = CaptureSelectionToClipboard(false);
        if (copied <= 0)
        {
            return;
        }

        await PasteClipboardAsync();
        _timelineClipboard.Clear();
        _timelineClipboard.AddRange(origPasteboard);
        _timelineClipboardFromCut = bool.Parse(origFromCut);
    }

    private ClipElementUI PlaceClipboardAt(int clickedTrack, double clickedStartX, List<TimelineClipboardItem> orderedItems, int minTrack, uint minStartFrame)
    {
        int trackDelta = clickedTrack - minTrack;
        int minTargetTrack = orderedItems.Min(i => i.TrackIndex + trackDelta);
        if (minTargetTrack < 0)
        {
            trackDelta += -minTargetTrack;
        }

        double targetStartPx = Math.Max(0, SnapPixels(clickedStartX));

        ClearSelectionInternal();

        var pastedClips = new List<ClipElementUI>();
        foreach (var item in orderedItems)
        {
            int targetTrack = item.TrackIndex + trackDelta;
            EnsureTrackForPaste(targetTrack);

            var dto = item.Dto;
            uint desiredStart = checked(EditPixelToFrame(targetStartPx) + (dto.StartFrame - minStartFrame));
            double desiredStartPx = FrameToPixel(desiredStart);
            double widthPx = FrameToPixel(dto.Duration);
            var pasted = ClipElementUI.CreateClip(
                startX: desiredStartPx,
                width: widthPx,
                trackIndex: targetTrack,
                id: Guid.NewGuid(),
                labelText: string.IsNullOrWhiteSpace(dto.Name) ? "Clip" : dto.Name,
                background: ClipElementUI.DetermineAssetColor(dto.ClipType),
                prototype: null,
                relativeStart: dto.RelativeStartFrame,
                maxFrames: (uint)Math.Max(dto.SourceDuration ?? dto.Duration, dto.Duration));

            pasted.TimelineStartFrame = desiredStart;
            pasted.lengthInFrame = Math.Max(1u, dto.Duration);
            pasted.DisplayName = string.IsNullOrWhiteSpace(dto.Name) ? pasted.DisplayName : dto.Name;
            pasted.SourcePath = dto.FilePath;
            pasted.ClipType = dto.ClipType;
            pasted.BindedSoundTrack = string.Empty;
            pasted.FromPlugin = dto.FromPlugin;
            pasted.TypeName = dto.TypeName;
            pasted.SubLayerIndex = (int)dto.SubLayerIndex;
            pasted.isInfiniteLength = dto.IsInfiniteLength;
            pasted.ShouldDisplayInUI = dto.ShouldDisplayInUI;
            pasted.Clip.IsVisible = dto.ShouldDisplayInUI;
            pasted.sourceSecondPerFrame = dto.FrameTime;
            //pasted.SecondPerFrameRatio = dto.SecondPerFrameRatio > 0 ? dto.SecondPerFrameRatio : 1f;
            pasted.TargetWidth = dto.TargetWidth;
            pasted.TargetHeight = dto.TargetHeight;
            pasted.TargetX = dto.TargetX;
            pasted.TargetY = dto.TargetY;
            pasted.Rotation = dto.Rotation;
            pasted.StartingX = dto.StartingX;
            pasted.StartingY = dto.StartingY;
            pasted.ExtraData = dto.MetaData?.ToDictionary(kv => kv.Key, kv => kv.Value) ?? new Dictionary<string, object>();
            if (pasted.ClipType == ClipMode.TextClip)
                TextClip.MigrateLegacyTextEntries(pasted.ExtraData);
            pasted.Effects = dto.Effects?.ToDictionary(
                e => string.IsNullOrWhiteSpace(e.Name) ? $"Effect-{Guid.NewGuid()}" : e.Name,
                e => PluginManager.CreateEffect(e, ProjectInfo.RelativeWidth, ProjectInfo.RelativeHeight));

            pasted.EffectProviders = EffectBindingHelper.MigrateToEffectProviders(TransformProcessing.CopySingleInputs(dto.EffectProviders), dto.EffectBundles);
            ClipInfoBuilder.RebuildAllEffects(pasted);

            pasted.ApplySpeedRatio();
            pasted.ApplyClipColor();
            pastedClips.Add(pasted);
        }
        double offset = ResolveGroupMove(pastedClips.Select(c => (c, c.origTrack!.Value, c.TimelineStartFrame!.Value)).ToArray());
        foreach (var pasted in pastedClips)
        {
            pasted.SetTimelineStart(EditPixelToFrame(FrameToPixel(pasted.TimelineStartFrame!.Value) + offset));
            RegisterClip(pasted, false);
            AddAClip(pasted, false);
        }
        foreach (var pasted in pastedClips)
        {
            if (pasted.ClipType == ClipMode.VideoClip) EnsureGeneratedSoundTrack(pasted);
            AddClipToSelection(pasted);
            string pastedName = GetClipNameForChangeReason(pasted, pasted.Id.ToString());

            OnClipChanged?.Invoke(this, new ClipUpdateEventArgs
            {
                SourceId = pasted.Id,
                SourceName = pastedName,
                Reason = ClipUpdateReason.ClipPasted,
                DetailInfo = ClipUpdateEventArgs.BuildChangeReason(
                    ClipUpdateReason.ClipPasted,
                    pastedName,
                    $"Pasted to track {pasted.origTrack}, frame={pasted.TimelineStartFrame}")
            });
        }

        _ = UpdateAdjacencyForTrack();
        UpdateTimelineWidth();

        if (_timelineClipboardFromCut)
        {
            _timelineClipboardFromCut = false;
        }

        SetStateOK();
        SetStatusText(Localized.DraftPage_CopyPaste_Pasted(pastedClips.First().DisplayName));

        return pastedClips.First();
    }

    private void EnsureTrackForPaste(int trackId)
    {
        EnsureTrackExistsById(trackId);
    }

    public async Task MoveSelection()
    {
        var clipsToMove = _selectedClipIds
            .Select(id => Clips.TryGetValue(id, out var selectedClip) ? selectedClip : null)
            .Where(ShouldParticipateInTimelineLayout)
            .Cast<ClipElementUI>()
            .ToList();


        if (clipsToMove.Count == 0 && ShouldParticipateInTimelineLayout(_selected))
        {
            clipsToMove.Add(_selected!);
        }

        if (clipsToMove.Count == 0)
        {
            SetStatusText(Localized.DraftPage_SelectOneOrManyToContinue);
            return;
        }

        if (clipsToMove.Any(c => c.origTrack is null))
        {
            SetStatusText("Selected clip has no valid track");
            return;
        }
        if (clipsToMove.FirstOrDefault(c => !CanSessionEditClip(c.Id)) is { } blockedMoveClip)
        {
            ShowClipLockBlockedStatus(blockedMoveClip.Id);
            return;
        }

        var orderedClips = clipsToMove
            .DistinctBy(c => c.Id)
            .OrderBy(c => c.Clip.TranslationX)
            .ThenBy(c => c.origTrack ?? 0)
            .ToList();

        var anchorClip = _selected is not null && orderedClips.Any(c => c.Id == _selected.Id)
            ? _selected
            : orderedClips.First();

        if (anchorClip?.origTrack is null)
        {
            SetStatusText("Selected clip has no valid track");
            return;
        }

        int anchorTrack = anchorClip.origTrack.Value;
        double anchorStartX = anchorClip.Clip.TranslationX;
        string placementName = orderedClips.Count == 1 ? anchorClip.DisplayName : $"{orderedClips.Count} Clips";

        bool CanPlaceSelectionAtTrack(int clickedTrack)
        {
            int trackDelta = clickedTrack - anchorTrack;
            foreach (var clip in orderedClips)
            {
                int targetTrack = (clip.origTrack ?? 0) + trackDelta;
                if (targetTrack < 0)
                {
                    return false;
                }
            }
            return true;
        }

        void EnsurePlacementTrackExists(int trackId)
        {
            EnsureTrackExistsById(trackId);
        }

        BeginClipPlacement(
            (clickedTrack, clickedStartX) =>
            {
                int trackDelta = clickedTrack - anchorTrack;
                double snappedAnchorX = SnapPixels(clickedStartX, excluded: orderedClips.Select(c => c.Id).ToHashSet());
                double moveDeltaX = Math.Max(snappedAnchorX - anchorStartX, -orderedClips.Min(c => c.Clip.TranslationX));

                foreach (var clip in orderedClips)
                {
                    foreach (var track in Tracks.Values)
                    {
                        track.Children.Remove(clip.Clip);
                    }
                }

                var movePlans = orderedClips
                    .Select(clip => new
                    {
                        Clip = clip,
                        TargetTrack = (clip.origTrack ?? 0) + trackDelta,
                        DesiredX = FrameToPixel(EditPixelToFrame(Math.Max(0, clip.Clip.TranslationX + moveDeltaX)))
                    })
                    .ToList();

                foreach (var targetTrack in movePlans.Select(plan => plan.TargetTrack).Distinct())
                {
                    EnsurePlacementTrackExists(targetTrack);
                }

                double groupOffset = ResolveGroupMove(movePlans.Select(p => (p.Clip, p.TargetTrack, EditPixelToFrame(p.DesiredX))).ToArray());
                foreach (var trackGroup in movePlans.GroupBy(plan => plan.TargetTrack))
                {
                    foreach (var plan in trackGroup.OrderBy(plan => plan.DesiredX))
                    {
                        var clip = plan.Clip;
                        double finalX = FrameToPixel(EditPixelToFrame(Math.Max(0, plan.DesiredX + groupOffset)));

                        clip.Clip.TranslationX = finalX;
                        clip.Clip.TranslationY = 0;
                        clip.origX = finalX;
                        clip.origTrack = trackGroup.Key;
                        clip.layoutX = finalX;
                        clip.layoutY = 0;
                        clip.defaultY = 0;
                        clip.MovingStatus = ClipMovingStatus.Free;
                        clip.ShouldDisplayInUI = true;
                        clip.Clip.IsVisible = true;

                        Tracks[trackGroup.Key].Children.Add(clip.Clip);
                        string movedGroupClipName = GetClipNameForChangeReason(clip, clip.Id.ToString());

                        OnClipChanged?.Invoke(clip.Id, new ClipUpdateEventArgs
                        {
                            SourceId = clip.Id,
                            SourceName = movedGroupClipName,
                            Reason = ClipUpdateReason.ClipItselfMove,
                            DetailInfo = ClipUpdateEventArgs.BuildChangeReason(
                                ClipUpdateReason.ClipItselfMove,
                                movedGroupClipName,
                                $"Moved as group to track {trackGroup.Key}, x={Math.Round(finalX, 2)}")
                        });
                    }
                }

                CleanupGhostAndShadow();
                _ = UpdateAdjacencyForTrack();
                UpdateTimelineWidth();

                return anchorClip;
            },
            CanPlaceSelectionAtTrack,
            placementName);

        StartKeyboardMoveSession(orderedClips);
        UnselectClip(null);
        await Task.CompletedTask;
    }

    private void StartKeyboardMoveSession(List<ClipElementUI> clips)
    {
        _keyboardMoveOriginalPlacement.Clear();
        _keyboardMoveClips = clips
            .Where(c => c.origTrack is not null)
            .DistinctBy(c => c.Id)
            .ToList();

        foreach (var clip in _keyboardMoveClips)
        {
            _keyboardMoveOriginalPlacement[clip.Id.ToString()] = (clip.origTrack!.Value, clip.Clip.TranslationX);
        }

        _keyboardMoveTrackDelta = 0;
        _keyboardMovePixelDelta = 0;
        _keyboardMoveHasMoved = false;
        IsClipMoving = true;
    }

    private void EndKeyboardMoveSession()
    {
        _keyboardMoveOriginalPlacement.Clear();
        _keyboardMoveClips = [];
        _keyboardMoveTrackDelta = 0;
        _keyboardMovePixelDelta = 0;
        _keyboardMoveHasMoved = false;
        IsClipMoving = false;
    }

    private async Task<bool> TryStartKeyboardMoveFromPendingPlacementAsync()
    {
        var clipFactory = _pendingClipPlacementFactory;
        var trackFilter = _pendingClipPlacementTrackFilter;
        if (clipFactory is null)
        {
            return false;
        }

        var trackCandidates = Tracks.Keys
            .OrderBy(trackId => trackId)
            .Where(trackId => trackFilter?.Invoke(trackId) ?? true)
            .ToList();

        int targetTrackId;
        if (trackCandidates.Count > 0)
        {
            targetTrackId = trackCandidates[0];
        }
        else
        {
            // Fall back to creating a common default track when placement starts from keyboard.
            targetTrackId = (trackFilter?.Invoke(0) ?? true) ? 0 : SubTrackOffset;
            if (trackFilter is not null && !trackFilter(targetTrackId))
            {
                SetStateFail("No available track for keyboard placement.");
                return false;
            }

            EnsureTrackExistsById(targetTrackId);
        }

        _pendingClipPlacementFactory = null;
        _pendingClipPlacementTrackFilter = null;

        try
        {
            var startFrame = (uint)Math.Max(0, _currentFrame);
            double startX = Math.Max(0, SnapPixels(FrameToPixel(startFrame)));
            var clip = clipFactory(targetTrackId, startX);
            string clipName = GetClipNameForChangeReason(clip, clip.Id.ToString());

            OnClipChanged?.Invoke(this, new ClipUpdateEventArgs
            {
                SourceId = clip.Id,
                SourceName = clipName,
                Reason = ClipUpdateReason.ClipAdded,
                DetailInfo = ClipUpdateEventArgs.BuildChangeReason(
                    ClipUpdateReason.ClipAdded,
                    clipName,
                    $"Placed by keyboard at track {targetTrackId}, frame {startFrame}, x={Math.Round(startX, 2)}")
            });

            StartKeyboardMoveSession([clip]);
            UnselectClip(null);
            SetStateOK();
            SetStatusText(Localized.DraftPage_KeyboardMove_Enabled);
            await RefreshSelectionUiAsync();
            return true;
        }
        catch (Exception ex)
        {
            _pendingClipPlacementFactory = clipFactory;
            _pendingClipPlacementTrackFilter = trackFilter;
            Log(ex, "TryStartKeyboardMoveFromPendingPlacementAsync", this);
            SetStateFail("Failed to place the clip");
            return false;
        }
    }

    private async Task HandleMoveArrowAsync(
        double pixelDelta,
        int trackDelta,
        bool invertScrollLockBehavior = false)
    {
        if (trackDelta == 0)
        {
            bool scrollLockEnabled = IsKeyboardScrollLockEnabled();
            bool shouldScrollTimeline = invertScrollLockBehavior
                ? scrollLockEnabled
                : !scrollLockEnabled;

            if (shouldScrollTimeline)
            {
                await ScrollTimelineByAsync(pixelDelta);
                return;
            }
        }

        if (!IsClipMoving)
        {
            if (_pendingClipPlacementFactory is not null)
            {
                if (!await TryStartKeyboardMoveFromPendingPlacementAsync())
                {
                    return;
                }
            }
            else
            {
                if (trackDelta == 0)
                {
                    await MovePlayhead(pixelDelta < 0 ? -10 : 10);
                }
                return;
            }
        }

        if (_keyboardMoveClips.Count == 0)
        {
            EndKeyboardMoveSession();
            return;
        }

        int nextTrackDelta = _keyboardMoveTrackDelta + trackDelta;
        if (_keyboardMoveClips.Any(c => (_keyboardMoveOriginalPlacement[c.Id.ToString()].Track + nextTrackDelta) < 0))
        {
            return;
        }

        _keyboardMoveTrackDelta = nextTrackDelta;
        _keyboardMovePixelDelta += pixelDelta;
        _keyboardMoveHasMoved = true;

        if (_pendingClipPlacementFactory is not null)
        {
            _pendingClipPlacementFactory = null;
            _pendingClipPlacementTrackFilter = null;
            SetStatusText(Localized.DraftPage_KeyboardMove_Enabled);
        }

        ApplyKeyboardMovePreview();
        await FollowKeyboardMoveViewportAsync();
    }

    private bool IsKeyboardScrollLockEnabled()
    {
#if WINDOWS
        var state = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(Windows.System.VirtualKey.Scroll);
        var locked = (state & Windows.UI.Core.CoreVirtualKeyStates.Locked) == Windows.UI.Core.CoreVirtualKeyStates.Locked;
        return ReverseScrollLockKeyBehavior ? !locked : locked;
#else
        return false;
#endif
    }

    private async Task ScrollTimelineByAsync(double pixelDelta)
    {
        await TimelineScrollView.ScrollToAsync(
            Math.Max(0, TimelineScrollView.ScrollX + pixelDelta),
            TimelineScrollView.ScrollY,
            true);
    }

    private async Task FollowKeyboardMoveViewportAsync()
    {
        if (_keyboardMoveClips.Count == 0)
        {
            return;
        }

        const double horizontalMargin = 80;
        const double verticalMargin = 20;

        double minX = double.MaxValue;
        double maxX = double.MinValue;
        double minY = double.MaxValue;
        double maxY = double.MinValue;

        var layoutAbs = GetAbsolutePosition(TracksAndClipsLayout, null!);

        foreach (var clip in _keyboardMoveClips)
        {
            double width = clip.Clip.Width > 0 ? clip.Clip.Width : clip.Clip.WidthRequest;
            if (width <= 0)
            {
                width = Math.Max(MinClipWidth, clip.origLength);
            }

            double startX = clip.Clip.TranslationX;
            minX = Math.Min(minX, startX);
            maxX = Math.Max(maxX, startX + width);

            var locatedTrack = Tracks.FirstOrDefault(kv => kv.Value.Children.Contains(clip.Clip));
            if (locatedTrack.Value is null)
            {
                continue;
            }

            var trackAbs = GetAbsolutePosition(locatedTrack.Value, null!);
            double clipYInViewport = trackAbs.Y - layoutAbs.Y + clip.Clip.TranslationY;
            double clipHeight = clip.Clip.Height > 0 ? clip.Clip.Height : clip.Clip.HeightRequest;
            if (clipHeight <= 0)
            {
                clipHeight = ClipHeight;
            }

            minY = Math.Min(minY, clipYInViewport);
            maxY = Math.Max(maxY, clipYInViewport + clipHeight);
        }

        if (minX < double.MaxValue && maxX > double.MinValue)
        {
            double currentScrollX = TimelineScrollView.ScrollX;
            double viewportWidth = TimelineScrollView.Width;
            if (viewportWidth > 0)
            {
                double targetX = currentScrollX;
                if (minX < currentScrollX + horizontalMargin)
                {
                    targetX = Math.Max(0, minX - horizontalMargin);
                }
                else if (maxX > currentScrollX + viewportWidth - horizontalMargin)
                {
                    targetX = Math.Max(0, maxX - viewportWidth + horizontalMargin);
                }

                if (Math.Abs(targetX - currentScrollX) > 0.5)
                {
                    await TimelineScrollView.ScrollToAsync(targetX, 0, true);
                }
            }
        }

        if (minY < double.MaxValue && maxY > double.MinValue)
        {
            double currentScrollY = TracksAndClipsLayout.ScrollY;
            double viewportHeight = TracksAndClipsLayout.Height;
            if (viewportHeight > 0)
            {
                double targetY = currentScrollY;
                if (minY < verticalMargin)
                {
                    targetY = Math.Max(0, currentScrollY + minY - verticalMargin);
                }
                else if (maxY > viewportHeight - verticalMargin)
                {
                    targetY = Math.Max(0, currentScrollY + maxY - (viewportHeight - verticalMargin));
                }

                if (Math.Abs(targetY - currentScrollY) > 0.5)
                {
                    await TracksAndClipsLayout.ScrollToAsync(0, targetY, true);
                }
            }
        }
    }

    private void ApplyKeyboardMovePreview()
    {
        double minX = _keyboardMoveClips.Min(c => _keyboardMoveOriginalPlacement[c.Id.ToString()].X);
        double delta = SnapPixels(Math.Max(0, minX + _keyboardMovePixelDelta),
            excluded: _keyboardMoveClips.Select(c => c.Id).ToHashSet()) - minX;
        var movePlans = _keyboardMoveClips
            .Select(clip =>
            {
                var basePlacement = _keyboardMoveOriginalPlacement[clip.Id.ToString()];
                return new
                {
                    Clip = clip,
                    TargetTrack = basePlacement.Track + _keyboardMoveTrackDelta,
                    DesiredX = FrameToPixel(EditPixelToFrame(Math.Max(0, basePlacement.X + delta)))
                };
            })
            .ToList();

        foreach (var targetTrack in movePlans.Select(plan => plan.TargetTrack).Distinct())
        {
            EnsureTrackExistsById(targetTrack);
        }

        foreach (var clip in _keyboardMoveClips)
        {
            foreach (var track in Tracks.Values)
            {
                track.Children.Remove(clip.Clip);
            }
        }

        double groupOffset = ResolveGroupMove(movePlans.Select(p => (p.Clip, p.TargetTrack, EditPixelToFrame(p.DesiredX))).ToArray());
        foreach (var trackGroup in movePlans.GroupBy(plan => plan.TargetTrack))
        {
            foreach (var plan in trackGroup.OrderBy(plan => plan.DesiredX))
            {
                double finalX = FrameToPixel(EditPixelToFrame(Math.Max(0, plan.DesiredX + groupOffset)));
                plan.Clip.origTrack = trackGroup.Key;
                plan.Clip.Clip.TranslationX = finalX;
                plan.Clip.Clip.TranslationY = 0;
                Tracks[trackGroup.Key].Children.Add(plan.Clip.Clip);
            }
        }

        _ = UpdateAdjacencyForTrack();
        UpdateTimelineWidth();
    }

    private void RestoreKeyboardMovePreview()
    {
        if (_keyboardMoveOriginalPlacement.Count == 0)
        {
            return;
        }

        foreach (var clip in _keyboardMoveClips)
        {
            if (!_keyboardMoveOriginalPlacement.TryGetValue(clip.Id.ToString(), out var basePlacement))
            {
                continue;
            }

            if (!Tracks.ContainsKey(basePlacement.Track))
            {
                EnsureTrackExistsById(basePlacement.Track);
            }

            foreach (var track in Tracks.Values)
            {
                track.Children.Remove(clip.Clip);
            }

            clip.origTrack = basePlacement.Track;
            clip.Clip.TranslationX = basePlacement.X;
            clip.Clip.TranslationY = 0;
            Tracks[basePlacement.Track].Children.Add(clip.Clip);
        }

        _ = UpdateAdjacencyForTrack();
        UpdateTimelineWidth();
    }

    private async Task ConfirmKeyboardMoveAsync()
    {
        if (!IsClipMoving)
        {
            return;
        }

        if (_keyboardMoveClips.Count == 0)
        {
            EndKeyboardMoveSession();
            return;
        }

        if (!_keyboardMoveHasMoved)
        {
            CancelPendingClipPlacement();
            return;
        }

        var changedCount = 0;
        foreach (var clip in _keyboardMoveClips)
        {
            foreach (var track in Tracks)
            {
                if (!track.Value.Children.Contains(clip.Clip))
                {
                    continue;
                }

                clip.origTrack = track.Key;
                clip.origX = clip.Clip.TranslationX;
                clip.layoutX = clip.Clip.TranslationX;
                clip.layoutY = 0;
                clip.defaultY = 0;
                clip.MovingStatus = ClipMovingStatus.Free;
                clip.ShouldDisplayInUI = true;
                clip.Clip.IsVisible = true;
                string keyboardMoveClipName = GetClipNameForChangeReason(clip, clip.Id.ToString());

                OnClipChanged?.Invoke(clip.Id, new ClipUpdateEventArgs
                {
                    SourceId = clip.Id,
                    SourceName = keyboardMoveClipName,
                    Reason = ClipUpdateReason.ClipItselfMove,
                    DetailInfo = ClipUpdateEventArgs.BuildChangeReason(
                        ClipUpdateReason.ClipItselfMove,
                        keyboardMoveClipName,
                        $"Keyboard move committed to track {track.Key}, x={Math.Round(clip.Clip.TranslationX, 2)}")
                });

                changedCount++;
                break;
            }
        }

        CleanupGhostAndShadow();
        _ = UpdateAdjacencyForTrack();
        UpdateTimelineWidth();

        CancelPendingClipPlacement(restoreKeyboardPreview: false);
        SetStateOK();
        SetStatusText(Localized._Done);
        await RefreshSelectionUiAsync();
    }

    #endregion

    #region resize clip
    private void LeftHandlePanded(object? sender, PanUpdatedEventArgs e) => HandleResizePan(sender, e, left: true);

    private void RightHandlePaned(object? sender, PanUpdatedEventArgs e) => HandleResizePan(sender, e, left: false);

    private void HandleResizePan(object? sender, PanUpdatedEventArgs e, bool left)
    {
        if (sender is not Border { BindingContext: ClipElementUI clip }) return;
        if (_timelinePinching) return;
        switch (e.StatusType)
        {
            case GestureStatus.Started:
                if (!CanSessionEditClip(clip.Id))
                {
                    ShowClipLockBlockedStatus(clip.Id);
                    return;
                }
                BeginHandleResize(clip);
                break;
            case GestureStatus.Running:
                PreviewHandleResize(clip, e.TotalX, left);
                break;
            case GestureStatus.Completed:
            case GestureStatus.Canceled:
                if (!_resizeTiming.Remove(clip.Id, out var before)) return;
                if (e.StatusType == GestureStatus.Canceled) RestoreResizeTiming(clip, before);
                clip.ProjectTiming();
                clip.Clip.BatchCommit();
                clip.MovingStatus = ClipMovingStatus.Free;
                if (e.StatusType == GestureStatus.Completed && before != (clip.TimelineStartFrame!.Value, clip.lengthInFrame, clip.relativeStartFrame))
                {
                    Log($"Resized clip {clip.Id}: {before} -> {(clip.TimelineStartFrame, clip.lengthInFrame, clip.relativeStartFrame)}, end={clip.TimelineEnd}.");
                    OnClipChanged?.Invoke(clip.Id, new ClipUpdateEventArgs
                    {
                        SourceId = clip.Id,
                        SourceName = clip.DisplayName,
                        Reason = ClipUpdateReason.ClipResized,
                        DetailInfo = ClipUpdateEventArgs.BuildChangeReason(ClipUpdateReason.ClipResized, clip.DisplayName,
                            $"start={clip.TimelineStartFrame}, length={clip.lengthInFrame}, sourceStart={clip.relativeStartFrame}")
                    });
                }
                ApplyClipPreview(clip);
                _ = UpdateAdjacencyForTrack();
                UpdateTimelineWidth();
                SetStateOK();
                break;
        }
    }
    #endregion

    #region properties
    private async Task<TabbedView> BuildPropertyPanel(ClipElementUI clip, string? selectedTab = null)
    {
#if DIAGHUB_ENABLE_TRACE_SYSTEM
        using var panelMark = new UserMarkRange("Properties.BuildPanel", $"clip={clip.Id}");
#endif
        if (clip is null)
        {
            Log("A null clip is provided.", "error");
            SetStateFail("No clip selected.");
            return new TabbedView
            {
                TabItems =
                {
                    new TabbedViewItem
                    {
                        Header = "Error",
                        Content = new Label
                        {
                            Text = "No clip are selected. This SHOULD is a bug, please feedback.\r\n" +
                            $"{Environment.StackTrace.Split(Environment.NewLine).Skip(1).Aggregate((a, b) => $"{a}{Environment.NewLine}{b}")}"
                        }
                    }
                }
            };
        }
        try
        {
        }
        catch (Exception ex)
        {
            Log(ex, $"build tools for {clip.Id}", this);

        }
        return await infoBuilder.Build(clip, OnClipPropertiesChanged, selectedTab);

    }


    private double CalculateExtendToWholeDraftWidth(ClipElementUI clip)
    {
        if (clip?.Clip == null) return clip?.origLength ?? 0;
        return FrameToPixel(GetTimelineDuration());
    }

    public async void OnClipPropertiesChanged(object? sender, PropertyPanelPropertyChangedEventArgs e)
    {
        static bool TryReadBool(object? raw, out bool result)
        {
            if (raw is bool b)
            {
                result = b;
                return true;
            }
            if (raw is JsonElement je)
            {
                if (je.ValueKind == JsonValueKind.True)
                {
                    result = true;
                    return true;
                }
                if (je.ValueKind == JsonValueKind.False)
                {
                    result = false;
                    return true;
                }
                if (je.ValueKind == JsonValueKind.String && bool.TryParse(je.GetString(), out var parsed))
                {
                    result = parsed;
                    return true;
                }
            }
            if (bool.TryParse(raw?.ToString(), out var fallback))
            {
                result = fallback;
                return true;
            }

            result = false;
            return false;
        }

        bool ttsTextChanged = e.Id == TtsClip.TextKey && e.Value is ClipElementUI;
        var clip = ttsTextChanged || e.Id == "__EFFECT_BINDING_CHANGED__" ? e.Value as ClipElementUI ?? _selected : _selected;
        if (clip is null) return;
#if DIAGHUB_ENABLE_TRACE_SYSTEM
        using var propertyMark = new UserMarkRange("Properties.Change", $"clip={clip.Id}, property={e.Id}");
#endif
        if (ShouldWarmClipPreview(e.Id)) DynamicPreviewProvider.CancelClipWarmup(clip.Id);

        if (ttsTextChanged || e.Id == "__EFFECT_BINDING_CHANGED__")
        {
            var changedClip = e.Value as ClipElementUI ?? clip;
            Clips[changedClip.Id] = changedClip;
            MarkHistoryPanelDirty();
            OnClipChanged?.Invoke(this, new ClipUpdateEventArgs
            {
                Reason = ClipUpdateReason.PropertyChanged,
                SourceId = changedClip.Id,
                SourceName = changedClip.DisplayName,
                DetailInfo = "__EFFECT_BINDING_CHANGED__",
                NoSave = false,
            });
            try
            {
                if (!ttsTextChanged)
                {
                    await ReRenderUI(changedClip);
                    if (ReferenceEquals(_selected, changedClip)) RefreshPropertyPanel(changedClip);
                }
                var d = DraftImportAndExportHelper.ExportFromDraftPage(
                    this,
                    includeUiOnlyClips: false,
                    rebuildEffects: false);
                await UpdatePreviewDraftAsync(d);
                DynamicPreviewProvider.SetClips(previewer.Clips);
                await RefreshPreviewAfterPropertyChangeAsync();
                StartClipPreviewWarmup(changedClip.Id);
            }
            catch (Exception refreshEx)
            {
                Log(refreshEx, "refresh preview after effect binding changed", this);
            }
            return;
        }

        if (e.Id == "__REFRESH_PANEL__")
        {
            Clips[clip.Id] = clip;
            await ReRenderUI(clip);
            RefreshPropertyPanel(clip);
            try
            {
                var d = DraftImportAndExportHelper.ExportFromDraftPage(this, includeUiOnlyClips: false);
                await UpdatePreviewDraftAsync(d);
                DynamicPreviewProvider.SetClips(previewer.Clips);
                await RefreshPreviewAfterPropertyChangeAsync();
                StartClipPreviewWarmup(clip.Id);
            }
            catch (Exception refreshEx)
            {
                Log(refreshEx, "refresh preview after effect binding changed", this);
            }
            return;
        }

        if (e.Id == "ExtendToWholeDraft")
        {
            bool requested = TryReadBool(e.Value, out var val) && val;
            clip.ExtraData ??= new Dictionary<string, object>();

            if (!requested)
            {
                // 关闭ExtendToWholeDraft时，恢复原始宽度
                clip.ExtraData["ExtendToWholeDraft"] = false;
                // 还原到原始长度
                clip.ProjectTiming();
            }
            else
            {
                bool isSubTrack = (clip.origTrack ?? -1) >= SubTrackOffset;
                bool hasOtherClipOnSameTrack = Clips.Values.Any(c =>
                    ShouldParticipateInTimelineLayout(c)
                    && c.Id != clip.Id
                    && c.origTrack == clip.origTrack);

                if (!isSubTrack)
                {
                    clip.ExtraData["ExtendToWholeDraft"] = false;
                    RefreshPropertyPanel(clip);

                }
                else if (hasOtherClipOnSameTrack)
                {
                    clip.ExtraData["ExtendToWholeDraft"] = false;
                    RefreshPropertyPanel(clip);

                }
                else
                {
                    // 接受ExtendToWholeDraft=true，计算并设置宽度
                    clip.ExtraData["ExtendToWholeDraft"] = true;
                    double extendedWidth = CalculateExtendToWholeDraftWidth(clip);
                    clip.Clip.WidthRequest = extendedWidth;
                    RefreshPropertyPanel(clip);

                }
            }
        }

        SetStatusText($"{clip.DisplayName}'s property '{e.Id}' changed from {e.OriginValue} to {e.Value}");

        Clips[clip.Id] = clip;

        OnClipChanged?.Invoke(this, new ClipUpdateEventArgs { Reason = ClipUpdateReason.PropertyChanged, SourceId = clip.Id, SourceName = clip.DisplayName, DetailInfo = e.Id, NoSave = false });
        MarkHistoryPanelDirty();


        await ReRenderUI(clip);

        if ((e.Id is "TextEntries" or SubtitleData.MetadataKey) && UseDynamicPreview)
        {
            var d = DraftImportAndExportHelper.ExportFromDraftPage(this, includeUiOnlyClips: false);
            await UpdatePreviewDraftAsync(d);
            DynamicPreviewProvider.SetClips(previewer.Clips);
            _ = RefreshPreviewAfterPropertyChangeAsync();
            StartClipPreviewWarmup(clip.Id);
        }

        SetStatusText(Localized.DraftPage_ClipPropertyUpdated(clip.DisplayName));


    }

    private static bool ShouldWarmClipPreview(string? propertyId)
        => !string.IsNullOrWhiteSpace(propertyId)
            && propertyId is not ("rotationDeg" or "opacity" or "allowFreeScaleResize" or "ExtendToWholeDraft")
            && !propertyId.StartsWith("place_", StringComparison.Ordinal);

    private async Task RefreshPreviewAfterPropertyChangeAsync(bool throwOnFailure = false, CancellationToken cancellationToken = default)
    {
        if (_propertyPreviewTimedOut || AlreadyDisappeared) return;
        using var busy = new PreviewBusyScope(this);
        var version = Interlocked.Increment(ref _propertyPreviewVersion);
        await _propertyPreviewLock.WaitAsync(cancellationToken);
        try
        {
            if (_propertyPreviewTimedOut || AlreadyDisappeared || version != _propertyPreviewVersion) return;
            var timeout = Math.Max(1, DynamicPreviewTimeout);
            var startedAt = Stopwatch.GetTimestamp();
            try
            {
                await Dispatcher.DispatchAsync(SyncClipEditorCurrentFrame);
                await RefreshPreviewFromCurrentProviderAsync(cancellationToken, throwOnFailure);
            }
            finally
            {
                if (Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds > timeout)
                {
                    _propertyPreviewTimedOut = true;
                    DynamicPreviewProvider.CancelClipWarmups();
                    LogDiagnostic($"Property preview exceeded {timeout} ms; automatic property previews stopped.");
                }
            }
        }
        finally
        {
            _propertyPreviewLock.Release();
        }
    }

    private void StartClipPreviewWarmup(Guid clipId)
    {
        if (AlreadyDisappeared || _propertyPreviewTimedOut) return;
        if (!DynamicPreviewProvider.PreviewWarmupEnabled) return;
        var (width, height) = DynamicPreviewProvider.ResolveDimensions(
            ProjectInfo.RelativeWidth, ProjectInfo.RelativeHeight, ClipEditor.Width, ClipEditor.Height);
        DynamicPreviewProvider.WarmClipFrames(clipId, (uint)Math.Clamp(_currentFrame, 0d, uint.MaxValue),
            Math.Max(1, (int)Math.Round((double)ProjectInfo.TargetFrameRate)), width, height,
            Math.Max(1, ProjectInfo.RelativeWidth), Math.Max(1, ProjectInfo.RelativeHeight));
    }

    public async void RefreshPropertyPanel(ClipElementUI clip, bool keepTab = true)
        => await RefreshPropertyPanelAsync(clip, keepTab);

    internal async Task RefreshPropertyPanelAsync(ClipElementUI clip, bool keepTab = true)
    {
        string? origTab = null;
        if (Popup.Content is ScrollView s && s.Content is TabbedView tv) origTab = tv.SelectedItem.Tag;
        if (Popup.Content is TabbedView tv1) origTab = tv1.SelectedItem.Tag;
        if (RightContentBorder.Content is ScrollView s2 && s2.Content is TabbedView tv2) origTab = tv2.SelectedItem.Tag;
        if (RightContentBorder.Content is TabbedView tv3) origTab = tv3.SelectedItem.Tag;
        var panel = await BuildPropertyPanelOrLockPlaceholderAsync(clip, keepTab ? origTab : null);
        await Dispatcher.DispatchAsync(() =>
        {
            if (Popup.IsVisible && popupShowingDirection != "none")
            {
                Popup.Content = panel;
            }
            else
            {
                RightContentBorder.Content = panel;
            }
            if (keepTab && !string.IsNullOrEmpty(origTab) && panel is TabbedView tabbedPanel)
            {
                tabbedPanel.SelectByTag(origTab);
            }
        });
    }

    internal void SelectPropertyTab(string tag)
    {
        if (RightContentBorder.Content is ScrollView s && s.Content is TabbedView tv) tv.SelectByTag(tag);
        else if (RightContentBorder.Content is TabbedView tv2) tv2.SelectByTag(tag);
    }

    private static readonly List<WeakReference<DraftPage>> calculationPages = [];

    internal static async Task RefreshCalculationSettingsAsync()
    {
        calculationPages.RemoveAll(p => !p.TryGetTarget(out _));
        foreach (var reference in calculationPages.ToArray())
        {
            if (!reference.TryGetTarget(out var page) || page.AlreadyDisappeared) continue;
            try
            {
                foreach (var clip in page.Clips.Values) ClipInfoBuilder.RebuildAllEffects(clip);
                page.ClearClipPreviews();
                await page.UpdatePreviewDraftAsync(DraftImportAndExportHelper.ExportFromDraftPage(page,
                    includeUiOnlyClips: false, rebuildEffects: false));
                page.DynamicPreviewProvider.SetClips(page.previewer.Clips);
                await page.RefreshPreviewAfterPropertyChangeAsync();
            }
            catch (Exception ex) { Logger.Log(ex, "Refresh dynamic calculation settings", page); }
        }
    }

    #endregion

    #region asset
    internal async Task<AssetItem?> AddAsset(string? path, bool showAssetPanel = false, bool? copyToProject = null,
        string? name = null, bool interactive = true, Page? transferOwner = null, FilePayloadDescriptor? filePayload = null)
    {
        if (IsReadonly) return null;
        if (path is null && filePayload is null) return null;
        if (filePayload is not null && string.IsNullOrWhiteSpace(filePayload.Id)) return null;
        SetStateBusy(Localized.DraftPage_PrepareAsset);
        try
        {
            copyToProject = !CanReferenceLocalAssets ? true : copyToProject ?? (interactive ? await AssetImportUi.PickImportModeAsync(this) : false);
            if (copyToProject is null) return null;
            if (filePayload is null && copyToProject == false && AssetImportUi.CanUseFilePayloads(EditingClient) && path is not null)
            {
                // Reference-mode imports that still arrive as a path (script/RPC callers)
                // are converted to a persistent payload when the capability exists.
                try
                {
                    var payloads = await EditingClient!.ImportLocalFilePayloadsAsync(new() { Sources = [path] });
                    if (payloads.Files.Count == 1) filePayload = payloads.Files[0];
                }
                catch (Exception ex) { Log(ex, $"Convert reference import '{path}' to a file payload", this); }
            }
            if (filePayload is null) path = Path.GetFullPath(path!);
            name ??= Path.GetFileNameWithoutExtension(filePayload?.Name ?? path!);
            var duplicate = interactive ? await AssetImportUi.CheckDuplicateAsync(this, name, Assets.Values) : (true, "");
            if (!duplicate.Item1) return null;
            var importRequest = new AssetLibraryRequest
            {
                Operation = AssetLibraryOperation.Import,
                Name = name,
                ReplaceId = duplicate.Item2,
                AssetType = AssetItem.GetAssetType(filePayload?.Name ?? path!),
                Copy = copyToProject.Value,
            };
            if (filePayload is null) importRequest.SourcePath = path!;
            else importRequest.FilePayloadId = filePayload.Id;
            var item = await MutateProjectAssetAsync(importRequest, transferOwner: interactive ? transferOwner ?? this : null);
            if (item.AssetType == AssetType.VectorComposition) NotifyVectorAssetChanged();
            await AddClipView.RefreshAssetsAsync();
            if (showAssetPanel)
            {
                await HidePopup();
                await ShowAssetPanelAsync();
            }
            bool createProxy = filePayload is null && item.AssetType == AssetType.Video && ProxyOption != "never" && (ProxyOption == "always" ||
                (interactive && await DisplayAlertAsync(Localized.DraftPage_CreateProxy(item.Name), Localized.DraftPage_CreateProxy_Info, Localized._Confirm, Localized._Cancel)));
            if (createProxy)
                RunningTasks[item.AssetId!] = new DraftTasks(item.AssetId!,
                    async ct =>
                    {
                        try { await MutateProjectAssetAsync(new() { Operation = AssetLibraryOperation.SetProxy, AssetId = item.AssetId!, Proxy = true }, ct); }
                        catch (Exception ex) when (ex is not OperationCanceledException) { Log(ex, $"Create proxy for {item.Name}"); }
                    }, $"Add asset {item.Name}", $"Add asset {item.Name}");
            SetStateOK(Localized.DraftPage_AssetAdded(name));
            return item;
        }
        catch (AssetTransferCanceledException) when (interactive) { return null; }
        catch (Exception ex)
        {
            Log(ex, $"Importing file {path}", this);
            if (!interactive) throw;
            if (AssetImportUi.IsSourceUnavailable(ex))
                await AssetImportUi.ShowSourceUnavailableAsync(this, name ?? filePayload?.Name ?? path ?? "");
            else
                await DisplayAlertAsync(Localized._Error, Localized._ExceptionTemplate(ex), Localized._OK);
            return null;
        }
        finally { SetStateOK(); }
    }
    internal Task<AssetItem?> AddFilePayloadAsset(FilePayloadDescriptor payload, bool showAssetPanel = false,
        bool? copyToProject = false, bool interactive = true, Page? transferOwner = null)
        => AddAsset(null, showAssetPanel, copyToProject, null, interactive, transferOwner, payload);

    private async void AssetPanelButton_Clicked(object sender, EventArgs e)
    {
        await ShowAssetPanelAsync();
    }

    private async Task ShowAssetPanelAsync()
    {
        try
        {
            await OpenWorkspaceWindowAsync("assets.browser");
        }
        catch (Exception ex)
        {
            Log(ex, "Show asset panel", this);
            throw;
        }
    }

    private async Task ShowResourcesPanelAsync()
    {
        try
        {
            await OpenWorkspaceWindowAsync("resources.browser");
        }
        catch (Exception ex)
        {
            Log(ex, "Show resources panel", this);
            throw;
        }
    }

    private bool _missingAssetFilesChecked;

    private async Task ShowMissingAssetFilesAsync()
    {
        if (_missingAssetFilesChecked || AlreadyDisappeared || IsRemoteProject) return;
        _missingAssetFilesChecked = true;
        try
        {
            var draft = DraftImportAndExportHelper.ExportFromDraftPage(this, rebuildEffects: false);
            var assets = Assets.Values.ToList();
            var files = await Task.Run(() => ProjectAssetFile.Collect(draft, assets, WorkingPath, GlobalAssetSnapshot));
            int missing = files.Count(f => f.IsMissing && f.ReferenceCount > 0);
            if (missing == 0 || AlreadyDisappeared) return;
            var settings = new DraftSettingPage(this);
            settings.tabView.SelectByTag("assetFiles");
            Log($"Opening project asset files settings for {missing} missing source files.");
            await ShowAPopup(settings.Content, mode: "dialog", disableScrollWrapping: true);
        }
        catch (Exception ex) { Log(ex, "Show missing project asset files", this); }
    }

    internal async Task UpdateAssetProxyAsync(AssetItem asset, bool remove, Page? transferOwner = null)
    {
        if (IsReadonly) throw new InvalidOperationException(Localized.DraftPage_CannotSave_Readonly);
        if (asset.GetClipMode() != ClipMode.VideoClip || asset.AssetId is not { } id) return;
        if (RunningTasks.TryGetValue(id, out var pending) && !pending.InnerTask.IsCompleted) await pending.InnerTask;
        if (!remove) asset = await PrepareAssetForUseAsync(asset, project: true, transferOwner: transferOwner ?? this);
        await _guiEditGate.WaitAsync();
        try
        {
            CancelGeneratedSoundTrackSync();
            if (isPlaying || previewer.HasDynamicPreview) await PauseLivePreview(refreshPreview: false);
            CancelDynamicPreview();
            DynamicPreviewProvider.CancelClipWarmups();
            await previewer.StopDynamicPreviewAsync(clearCache: true);
            var render = IsRemoteProject ? _remoteProjectSession?.Client : RenderRpcBootstrap.Client;
            if (render is not null) await render.CloseProjectAsync(previewer.RenderSessionId);
            try { await MutateProjectAssetAsync(new() { Operation = AssetLibraryOperation.SetProxy, AssetId = id, Proxy = !remove }); }
            finally
            {
                await UpdatePreviewDraftAsync(DraftImportAndExportHelper.ExportFromDraftPage(this, rebuildEffects: false));
                DynamicPreviewProvider.SetClips(previewer.Clips);
                await RefreshPreviewFromCurrentProviderAsync(CancellationToken.None, throwOnFailure: true);
            }
        }
        finally { _guiEditGate.Release(); }
    }

    internal async Task RelinkAssetFileAsync(ProjectAssetFile file, string replacementPath, Guid uploadId = default, CancellationToken ct = default)
    {
        if (IsReadonly) throw new InvalidOperationException(Localized.DraftPage_CannotSave_Readonly);
        await _guiEditGate.WaitAsync(ct);
        try
        {
            CancelGeneratedSoundTrackSync();
            if (isPlaying || previewer.HasDynamicPreview) await PauseLivePreview(refreshPreview: false);
            CancelDynamicPreview();
            DynamicPreviewProvider.CancelClipWarmups();
            await previewer.StopDynamicPreviewAsync(clearCache: true);
            var video = Clips.Values.FirstOrDefault(c => c.ClipType == ClipMode.VideoClip
                && ProjectReferencePart.Read(c.ExtraData) is null && file.Matches(c.SourcePath, WorkingPath));
            var thumbnail = video is null || IsSplitRendering ? null : Path.Combine(ProjectCachePaths.GetRoot(WorkingPath), "thumbs", "perClip", video.Id.ToString(), "timeline", "0.png");
            await ExecutePageEditAsync(ProjectEditKind.RelinkAsset,
                JsonSerializer.Serialize(new { file.Path, ReplacementPath = replacementPath, ThumbnailPath = thumbnail }, savingOpts),
                new() { Reason = ClipUpdateReason.PropertyChanged, DetailInfo = Localized.DraftSettingPage_AssetFiles_Relink }, ct, uploadId: uploadId);
            Log($"Relinked project source '{file.Path}'.");
        }
        finally { _guiEditGate.Release(); }
    }
    #endregion

    #region commands
    public async Task ShowCommandPanelAsync()
    {
        RefreshQuickCommands();

        var commandRows = new VerticalStackLayout { Spacing = 8 };
        var emptyLabel = new Label
        {
            Text = Localized.DraftPage_CommandPanel_NoResults,
            HorizontalOptions = LayoutOptions.Center,
            VerticalOptions = LayoutOptions.Center,
            Margin = new Thickness(12, 32),
            IsVisible = false
        };
        var rows = new List<(QuickCommandItem Item, Border View, string SearchText)>();
        var commands = QuickCommands.ToList();
        if (SettingsManager.IsBoolSettingTrue("DeveloperMode"))
        {
            commands.AddRange(GetDebugCommands().Select(x =>
                new QuickCommandItem($"debug:{x.Key}", x.Key, x.Value, "\ue868")));
        }

        async Task InvokeAsync(QuickCommandItem item)
        {
            if (!item.Command.CanExecute(item.Parameter)) return;
            await HidePopup(true);
            try
            {
                item.Command.Execute(item.Parameter);
                item.RefreshToggleState();
            }
            catch (Exception ex)
            {
                Log(ex, "Invoke command panel command", item.Key);
            }
        }

        foreach (var item in commands.OrderBy(x => x.Title, StringComparer.CurrentCultureIgnoreCase))
        {
            var type = item.IsToggle ? Localized.DraftPage_CommandPanel_ToggleCommand : Localized.DraftPage_CommandPanel_NormalCommand;
            var icon = new Label
            {
                Text = item.IconGlyph,
                FontFamily = item.FontFamily,
                FontSize = 24,
                HorizontalTextAlignment = TextAlignment.Center,
                VerticalTextAlignment = TextAlignment.Center,
                WidthRequest = 40
            };
            var title = new Label { Text = item.Title, FontSize = 16, FontAttributes = FontAttributes.Bold };
            var key = new Label { Text = item.Key, FontSize = 11, Opacity = 0.7, LineBreakMode = LineBreakMode.TailTruncation };
            var metadata = new Label
            {
                Text = $"{Localized.DraftPage_CommandPanel_Type}: {type}",
                FontSize = 12,
                Opacity = 0.8,
                LineBreakMode = LineBreakMode.WordWrap
            };
            var details = new VerticalStackLayout { Spacing = 2, Children = { title, key, metadata } };
            var invokeButton = new Button
            {
                Text = Localized.DraftPage_CommandPanel_Invoke,
                Padding = new Thickness(12, 6),
                VerticalOptions = LayoutOptions.Center,
                IsEnabled = item.IsEnabled,
                AutomationId = $"CommandPanel_Invoke_{item.Key}"
            };
            invokeButton.Clicked += async (_, _) => await InvokeAsync(item);

            var row = new Grid
            {
                ColumnSpacing = 10,
                ColumnDefinitions =
                {
                    new ColumnDefinition(GridLength.Auto),
                    new ColumnDefinition(GridLength.Star),
                    new ColumnDefinition(GridLength.Auto)
                }
            };
            row.Add(icon, 0, 0);
            row.Add(details, 1, 0);
            row.Add(invokeButton, 2, 0);

            var border = new Border
            {
                Padding = 10,
                StrokeThickness = 1,
                Stroke = Application.Current?.RequestedTheme == AppTheme.Dark ? Colors.DimGray : Colors.LightGray,
                StrokeShape = new RoundRectangle { CornerRadius = 8 },
                Content = row
            };
            commandRows.Children.Add(border);
            rows.Add((item, border, $"{item.Title}\n{item.Key}\n{type}"));
        }

        void Filter(string? query)
        {
            var hasQuery = !string.IsNullOrWhiteSpace(query);
            var visibleCount = 0;
            foreach (var row in rows)
            {
                row.View.IsVisible = !hasQuery || row.SearchText.Contains(query!, StringComparison.CurrentCultureIgnoreCase);
                if (row.View.IsVisible) visibleCount++;
            }
            emptyLabel.IsVisible = visibleCount == 0;
        }

        var search = new SearchBar { Placeholder = Localized.DraftPage_CommandPanel_Search, AutomationId = "CommandPanel_Search" };
        search.TextChanged += (_, e) => Filter(e.NewTextValue);
        search.SearchButtonPressed += async (_, _) =>
        {
            var first = rows.FirstOrDefault(x => x.View.IsVisible && x.Item.IsEnabled);
            if (first.Item is not null) await InvokeAsync(first.Item);
        };

        var panel = new Grid
        {
            RowSpacing = 10,
            HorizontalOptions = LayoutOptions.Fill,
            VerticalOptions = LayoutOptions.Fill,
            RowDefinitions =
            {
                new RowDefinition(GridLength.Auto),
                new RowDefinition(GridLength.Star)
            }
        };
        panel.Add(new VerticalStackLayout
        {
            Spacing = 6,
            MinimumHeightRequest = 86,
            Children =
            {
                new Label
                {
                    Text = Localized.DraftPage_CommandPanel,
                    Margin = new(0, 8, 0, 0),
                    FontSize = 22,
                    FontAttributes = FontAttributes.Bold
                },
                search
            }
        }, 0, 0);
        panel.Add(new ScrollView
        {
            Content = new VerticalStackLayout
            {
                Spacing = 0,
                Children = { commandRows, emptyLabel }
            }
        }, 0, 1);

        await ShowAPopup(panel, mode: "dialog", disableScrollWrapping: true);
        search.Focus();
    }

    #region quick command
    private void RefreshToggleCommandStates()
    {
        foreach (var command in QuickCommands.Where(x => x.IsToggle)) command.RefreshToggleState();
    }

    private void RegisterQuickCommandShortcuts()
    {
#if WINDOWS
        if (Handler?.PlatformView is Microsoft.UI.Xaml.FrameworkElement element)
        {
            element.KeyDown -= QuickCommandShortcuts_KeyDown;
            element.KeyDown += QuickCommandShortcuts_KeyDown;
        }
#endif
    }

#if WINDOWS
    private void QuickCommandShortcuts_KeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
    {
        if (_editorShortcutOwners.CurrentCount != 0) return;
        if (IsGuiBatchOverlayVisible) { e.Handled = true; return; }
        if (!SettingsManager.IsBoolSettingTrue(EnableQuickCommandShortcutsSetting)) return;

        var state = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(Windows.System.VirtualKey.Control);
        if (!state.HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down)) return;

        var index = e.Key switch
        {
            Windows.System.VirtualKey.Number1 => 0,
            Windows.System.VirtualKey.Number2 => 1,
            Windows.System.VirtualKey.Number3 => 2,
            Windows.System.VirtualKey.Number4 => 3,
            Windows.System.VirtualKey.Number5 => 4,
            Windows.System.VirtualKey.Number6 => 5,
            Windows.System.VirtualKey.Number7 => 6,
            Windows.System.VirtualKey.Number8 => 7,
            _ => -1
        };
        if (index < 0) return;

        var slot = QuickCommandSlots[index];
        if (slot.Item is null || !slot.Command.CanExecute(slot.CommandParameter)) return;
        slot.Command.Execute(slot.CommandParameter);
        e.Handled = true;
    }
#endif

    public void RegisterQuickCommand(string key, string title, ICommand command, object? parameter = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        ArgumentNullException.ThrowIfNull(command);

        var item = new QuickCommandItem($"manual:{key}", title, command, "\ue8b8", parameter);
        var existing = QuickCommands.FirstOrDefault(x => x.Key == item.Key);
        if (existing is not null) QuickCommands.Remove(existing);
        QuickCommands.Add(item);
        RebuildQuickCommandSlots();
    }

    private void RegisterStandardCommand(string id, Func<QuickCommandItem?> factory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentNullException.ThrowIfNull(factory);
        _commandRegistry[id] = factory;
    }

    private void InitializeCommandRegistry()
    {
        _commandRegistry.Clear();

        // Project
        RegisterStandardCommand("render", () => new("render", Localized.DraftPage_GoRender, GoRenderCommand, "\ue04b"));
        RegisterStandardCommand("save", () => new("save", Localized.DraftPage_MenuBar_Project_Save, SaveCommand, "\ue161"));
        RegisterStandardCommand("history", () => new("history", Localized.DraftPage_MenuBar_Edit_History, ManageWindowCommand, "\ue889", "history"));
        RegisterStandardCommand("clean_render_cache", () => new("clean_render_cache", Localized.DraftPage_MenuBar_Project_CleanRenderCache, CleanRenderCacheCommand, "\ue872"));
        RegisterStandardCommand("settings", () => new("settings", Localized.DraftPage_MenuBar_Project_Option, SettingsCommand, "\ue8b8"));
        RegisterStandardCommand("restart_backend", () => new("restart_backend", Localized.DraftPage_MenuBar_Project_RestartBackend, RestartBackendCommand, "\ue042"));
        RegisterStandardCommand("create_rpc_token", () => externalRpcUiAllowed == false ? null : new("create_rpc_token", Localized.DraftPage_CreateRpcToken, CreateRpcTokenCommand, "\ue73e"));
        RegisterStandardCommand("remote_http_rpc", () => new("remote_http_rpc", Localized.DraftPage_RemoteHttpRpc, ToggleRemoteHttpRpcCommand, "\ue328"));
        RegisterStandardCommand("exit_without_save", () => new("exit_without_save", Localized.DraftPage_MenuBar_Project_ExitWithoutSave, ExitNoSaveCommand, "\ue14a"));
        RegisterStandardCommand("save_and_exit", () => new("save_and_exit", Localized.DraftPage_MenuBar_Project_Exit, ExitCommand, "\ue879"));

        // Edit
        RegisterStandardCommand("copy", () => new("copy", Localized.DraftPage_MenuBar_Edit_Copy, CopyCommand, "\ue14d"));
        RegisterStandardCommand("cut", () => new("cut", Localized.DraftPage_MenuBar_Edit_Cut, CutCommand, "\ue14e"));
        RegisterStandardCommand("paste", () => new("paste", Localized.DraftPage_MenuBar_Edit_Paste, PasteCommand, "\ue14f"));
        RegisterStandardCommand("duplicate", () => new("duplicate", Localized.DraftPage_MenuBar_Edit_Duplicate, DuplicateCommand, "\ue14d"));
        RegisterStandardCommand("undo", () => new("undo", Localized.DraftPage_MenuBar_Edit_Undo, UndoCommand, "\ue166"));
        RegisterStandardCommand("redo", () => new("redo", Localized.DraftPage_MenuBar_Edit_Redo, RedoCommand, "\ue15a"));
        RegisterStandardCommand("move_left", () => new("move_left", IsClipMoving ? Localized.DraftPage_MenuBar_Edit_MoveLeft : Localized.DraftPage_MenuBar_Edit_PlayheadMoveLeft, ArrowLeftCommand, "\ue5c4"));
        RegisterStandardCommand("move_right", () => new("move_right", IsClipMoving ? Localized.DraftPage_MenuBar_Edit_MoveRight : Localized.DraftPage_MenuBar_Edit_PlayheadMoveRight, ArrowRightCommand, "\ue5c8"));
        RegisterStandardCommand("move_up", () => new("move_up", Localized.DraftPage_MenuBar_Edit_MoveUp, ArrowUpCommand, "\ue5d8"));
        RegisterStandardCommand("move_down", () => new("move_down", Localized.DraftPage_MenuBar_Edit_MoveDown, ArrowDownCommand, "\ue5db"));

        // Clip
        RegisterStandardCommand("add_clip", () => new("add_clip", Localized.DraftPage_MenuBar_Edit_Add, AddCommand, "\ue145"));
        RegisterStandardCommand("select_clip", () => new("select_clip", Localized.DraftPage_MenuBar_Edit_Select, SelectCommand, "\ue162"));
        RegisterStandardCommand("clip_properties", () => new("clip_properties", Localized.PropertyPanel, ShowClipInfoPanelCommand, "\ue8b8"));
        RegisterStandardCommand("asset_panel", () => new("asset_panel", Localized.DraftPage_CenterMenuBar_Asset, ShowAssetPanelCommand, "\ue413"));
        RegisterStandardCommand("resources_panel", () => new("resources_panel", Localized.ResourcesPage_Title, ShowResourcesPanelCommand, "\ue2c7"));
        RegisterStandardCommand("export_current_frame", () => new("export_current_frame", Localized.DraftPage_MenuBar_Clip_ExportCurrentFrame, ExportCurrentFrameCommand, "\ue3f4"));
        RegisterStandardCommand("export_selected_clip_frame", () => new("export_selected_clip_frame", Localized.DraftPage_MenuBar_Clip_ExportSelectedClipFrame, ExportSelectedClipFrameCommand, "\ue3f4"));
        RegisterStandardCommand("split_or_combine", () => new("split_or_combine", MultiSelectEnabled ? Localized.DraftPage_MenuBar_Edit_Combine : Localized.DraftPage_MenuBar_Edit_Spilt, SpiltOrCombineCommand, MultiSelectEnabled ? "\uf420" : "\ue14e"));
        RegisterStandardCommand("move_clip", () => new("move_clip", Localized.DraftPage_MenuBar_Edit_Move, MoveCommand, "\uf71e"));
        RegisterStandardCommand("delete_clip", () => new("delete_clip", Localized.DraftPage_MenuBar_Edit_DeleteClip, DeleteCommand, "\ue14a"));

        // Timeline
        RegisterStandardCommand("play_pause", () => new("play_pause", Localized.DraftPage_MenuBar_Edit_PlayPause, PlayPauseCommand, "\ue037"));
        RegisterStandardCommand("timeline_scroll_left", () => new("timeline_scroll_left", Localized.DraftPage_MenuBar_View_Timeline_ScrollLeft, TimelineScrollCommand, "\ue5c4", "-10"));
        RegisterStandardCommand("timeline_scroll_right", () => new("timeline_scroll_right", Localized.DraftPage_MenuBar_View_Timeline_ScrollRight, TimelineScrollCommand, "\ue5c8", "10"));
        RegisterStandardCommand("follow_playhead", () => new("follow_playhead", Localized.DraftPage_MenuBar_View_Timeline_FollowPlayhead, FollowPlayheadCommand, "\ue061"));
        RegisterStandardCommand("goto", () => new("goto", Localized.DraftPage_MenuBar_Edit_Goto, GotoCommand, "\ue8b6"));
        RegisterStandardCommand("previous_frame", () => new("previous_frame", Localized.DraftPage_MenuBar_Edit_GotoPreviousFrame, PreviousFrameCommand, "\ue045"));
        RegisterStandardCommand("next_frame", () => new("next_frame", Localized.DraftPage_MenuBar_Edit_GotoNextFrame, NextFrameCommand, "\ue044"));
        RegisterStandardCommand("add_horizontal_reference_line", () => new("add_horizontal_reference_line", Localized.DraftPage_MenuBar_View_ReferenceLines_Horizontal, AddHorizontalReferenceLineCommand, "\ue22c"));
        RegisterStandardCommand("add_vertical_reference_line", () => new("add_vertical_reference_line", Localized.DraftPage_MenuBar_View_ReferenceLines_Vertical, AddVerticalReferenceLineCommand, "\ue233"));
        RegisterStandardCommand("manage_reference_lines", () => new("manage_reference_lines", Localized.DraftPage_MenuBar_View_ReferenceLines_Manage, ManageReferenceLinesCommand, "\ue8b8"));
        RegisterStandardCommand("clear_reference_lines", () => new("clear_reference_lines", Localized.DraftPage_MenuBar_View_ReferenceLines_Clear, ClearReferenceLinesCommand, "\ue14c"));
        RegisterStandardCommand("add_track", () => new("add_track", Localized.DraftPage_MenuBar_Timeline_AddTrack, AddTrackCommand, "\ue145"));
        RegisterStandardCommand("add_sub_track", () => new("add_sub_track", Localized.DraftPage_MenuBar_Timeline_AddSubTrack, AddSubTrackCommand, "\ue145"));

        // View
        RegisterStandardCommand("zoom_in", () => new("zoom_in", Localized.DraftPage_MenuBar_View_ZoomIn, ZoomCommand, "\ue8ff", "-"));
        RegisterStandardCommand("zoom_reset", () => new("zoom_reset", Localized.DraftPage_MenuBar_View_ZoomReset, ZoomCommand, "\uea10", "0"));
        RegisterStandardCommand("zoom_out", () => new("zoom_out", Localized.DraftPage_MenuBar_View_ZoomOut, ZoomCommand, "\ue900", "+"));
        RegisterStandardCommand("preview_mode", () => new("preview_mode", Localized.DraftPage_MenuBar_View_PreviewMode, TogglePreviewFormCommand, "\ue5d0"));
        RegisterStandardCommand("switch_window", () => new("switch_window", Localized.DraftPage_MenuBar_View_Switch, ManageWindowCommand, "\xf742", "switch"));
        RegisterStandardCommand("close_extra_windows", () => new("close_extra_windows", Localized.DraftPage_MenuBar_View_CloseAdditional, ManageWindowCommand, "\xf230", "close-extra"));
        RegisterStandardCommand("close_active_window", () => new("close_active_window", Localized.DraftPage_MenuBar_View_CloseActive, ManageWindowCommand, "\xf745", "active"));
        RegisterStandardCommand("reset_view", () => new("reset_view", Localized.DraftPage_MenuBar_View_Reset, ResetMultiWindowViewCommand, "\xe042"));

        // Command
        RegisterStandardCommand("command_panel", () => new("command_panel", Localized.DraftPage_CommandPanel, ShowCommandPanelCommand, "\ue9a9"));
        RegisterStandardCommand("quick_command_manager", () => new("quick_command_manager", Localized.DraftPage_QuickCommand, ManageQuickCommandsCommand, "\ue8b8"));
        RegisterStandardCommand("confirm", () => new("confirm", Localized.DraftPage_MenuBar_Edit_Conform, ReturnCommand, "\ue5ca"));
        RegisterStandardCommand("escape", () => new("escape", Localized.DraftPage_MenuBar_Edit_Escape, EscapeCommand, "\ue14c"));

        // Toggle
        RegisterStandardCommand("toggle_multiselect", () => new("toggle_multiselect", Localized.DraftPage_CenterMenuBar_MultiSelect, ToggleMultiSelectCommand, "\ue162", toggleState: () => MultiSelectEnabled));
        RegisterStandardCommand("toggle_keyframe", () => new("toggle_keyframe", Localized.InteractableEditor_KeyFrame, ToggleKeyframeRecordingCommand, "\ue697", toggleState: () => IsKeyframeRecordingEnabled));
        RegisterStandardCommand("toggle_timeline_scroll", () => new("toggle_timeline_scroll", Localized.DraftPage_MenuBar_View_Timeline_LockScroll, SetTimelineScrollLockCommand, "\ue897", toggleState: () => IsTimelineScrollEnabled));
        RegisterStandardCommand("toggle_lock_after_selection", () => new("toggle_lock_after_selection", Localized.DraftPage_MenuBar_View_Timeline_LockScrollWhenSelected, ToggleLockScrollViewAfterSelectionCommand, "\ue897", toggleState: () => LockScrollViewAfterSelection));
        RegisterStandardCommand("toggle_reverse_scroll_key", () => new("toggle_reverse_scroll_key", Localized.DraftPage_MenuBar_View_Timeline_ReverseScrollBehavior, ToggleReverseScrollLockKeyBehaviorCommand, "\ue8d4", toggleState: () => ReverseScrollLockKeyBehavior));
    }

    private IEnumerable<QuickCommandItem> EnumerateRegisteredCommands()
    {
        if (_commandRegistry.Count == 0) InitializeCommandRegistry();
        foreach (var factory in _commandRegistry.Values)
        {
            var item = factory();
            if (item is not null) yield return item;
        }
    }

    private IEnumerable<QuickCommandItem> EnumerateExtensionMenuCommands()
    {
        if (ExtensionsMenuBar is null) yield break;
        foreach (var item in EnumerateMenuItems((System.Collections.IEnumerable)ExtensionsMenuBar, "0"))
        {
            if (item.Item.Command is null) continue;
            var key = $"ext:{item.Path}:{item.Item.Command.GetType().FullName}:{item.Item.CommandParameter}";
            yield return new QuickCommandItem(
                key,
                item.Item.Text ?? ExtensionsMenuBar.Text ?? "Command",
                item.Item.Command,
                (item.Item.IconImageSource as FontImageSource)?.Glyph ?? "\ue8b8",
                item.Item.CommandParameter);
        }
    }

    private IEnumerable<(string Path, MenuFlyoutItem Item)> EnumerateMenuItems(System.Collections.IEnumerable items, string path)
    {
        var index = 0;
        foreach (var child in items)
        {
            var childPath = $"{path}/{index++}";
            if (child is MenuFlyoutItem flyoutItem) yield return (childPath, flyoutItem);
            if (child is MenuFlyoutSubItem subItem)
            {
                foreach (var nested in EnumerateMenuItems((System.Collections.IEnumerable)subItem, childPath)) yield return nested;
            }
        }
    }

    private void InitializeQuickCommands()
    {
        InitializeCommandRegistry();
        QuickCommands.Clear();
        foreach (var command in EnumerateRegisteredCommands().Concat(EnumerateExtensionMenuCommands()).GroupBy(x => x.Key).Select(x => x.First()))
        {
            QuickCommands.Add(command);
        }
        for (var index = QuickCommandSlots.Count; index < QuickCommandSlotCount; index++) QuickCommandSlots.Add(new QuickCommandSlot(this, index));
        RebuildQuickCommandSlots();
    }

    private void RefreshQuickCommands()
    {
        var manualCommands = QuickCommands.Where(x => x.Key.StartsWith("manual:")).ToList();
        QuickCommands.Clear();
        foreach (var command in EnumerateRegisteredCommands().Concat(EnumerateExtensionMenuCommands()).Concat(manualCommands).GroupBy(x => x.Key).Select(x => x.First()))
        {
            QuickCommands.Add(command);
        }
        RebuildQuickCommandSlots();
    }

    private string?[] NormalizeQuickCommandSelection(IEnumerable<string?> values) =>
        values.Take(QuickCommandSlotCount)
            .Concat(Enumerable.Repeat<string?>(null, QuickCommandSlotCount))
            .Take(QuickCommandSlotCount)
            .ToArray();

    private void SaveQuickCommandSelection(string?[] selection)
    {
        var payload = new QuickCommandSettingsPayload(QuickCommandsSettingVersion, selection);
        SettingsManager.WriteSetting(QuickCommandsSetting, JsonSerializer.Serialize(payload));
    }

    private string?[] ResetQuickCommandSelection()
    {
        SettingsManager.WriteSetting(QuickCommandsSetting, DefaultQuickCommandOption);
        return NormalizeQuickCommandSelection(DefaultQuickCommandIds);
    }

    private static bool IsLegacyQuickCommandKey(string? key) =>
        !string.IsNullOrEmpty(key) &&
        (key.StartsWith("menu:", StringComparison.Ordinal) || key.StartsWith("toggle:", StringComparison.Ordinal));

    private string?[] GetQuickCommandSelection()
    {
        var raw = SettingsManager.GetSetting(QuickCommandsSetting, DefaultQuickCommandOption);
        if (string.IsNullOrWhiteSpace(raw)) return ResetQuickCommandSelection();
        try
        {
            var payload = JsonSerializer.Deserialize<QuickCommandSettingsPayload>(raw);
            if (payload is null || payload.Version != QuickCommandsSettingVersion || payload.Commands is null)
            {
                return ResetQuickCommandSelection();
            }

            var selection = NormalizeQuickCommandSelection(payload.Commands);
            var changed = false;
            for (var i = 0; i < selection.Length; i++)
            {
                if (IsLegacyQuickCommandKey(selection[i]))
                {
                    selection[i] = null;
                    changed = true;
                }
            }
            if (changed) SaveQuickCommandSelection(selection);
            return selection;
        }
        catch
        {
            return ResetQuickCommandSelection();
        }
    }

    private void RebuildQuickCommandSlots()
    {
        if (QuickCommandSlots.Count == 0) return;
        var selection = GetQuickCommandSelection();
        for (var index = 0; index < QuickCommandSlots.Count; index++) QuickCommandSlots[index].Item = QuickCommands.FirstOrDefault(x => x.Key == selection[index]);
    }

    private async Task ConfigureQuickCommandSlotAsync(int index, Func<Task>? afterSelected = null)
    {
        if (index < 0 || index >= QuickCommandSlots.Count) return;
        RefreshQuickCommands();

        var commands = QuickCommands.ToList();
        var rows = new List<(QuickCommandItem? Item, Border View, string SearchText)>();
        var commandRows = new VerticalStackLayout { Spacing = 8 };
        var emptyRow = new Border
        {
            Padding = 12,
            StrokeThickness = 1,
            Stroke = Application.Current?.RequestedTheme == AppTheme.Dark ? Colors.DimGray : Colors.LightGray,
            StrokeShape = new RoundRectangle { CornerRadius = 8 },
            Content = new Label { Text = Localized.TemplateExtractPage_Clear, FontSize = 16 }
        };
        emptyRow.GestureRecognizers.Add(new TapGestureRecognizer { Command = new Command(async () => await SelectQuickCommandAsync(index, null, afterSelected)) });
        commandRows.Children.Add(emptyRow);
        rows.Add((null, emptyRow, Localized.TemplateExtractPage_Clear));

        foreach (var item in commands)
        {
            var grid = new Grid
            {
                ColumnDefinitions =
                {
                    new ColumnDefinition(GridLength.Auto),
                    new ColumnDefinition(GridLength.Star)
                },
                ColumnSpacing = 10
            };
            grid.Add(new Label { Text = item.IconGlyph, FontFamily = item.FontFamily, FontSize = 24, WidthRequest = 40, HorizontalTextAlignment = TextAlignment.Center }, 0, 0);
            grid.Add(new VerticalStackLayout
            {
                Spacing = 2,
                Children =
                {
                    new Label { Text = item.Title, FontSize = 16, FontAttributes = FontAttributes.Bold },
                    new Label { Text = item.Key, FontSize = 11, Opacity = 0.7 }
                }
            }, 1, 0);
            var row = new Border
            {
                Padding = 10,
                StrokeThickness = 1,
                Stroke = Application.Current?.RequestedTheme == AppTheme.Dark ? Colors.DimGray : Colors.LightGray,
                StrokeShape = new RoundRectangle { CornerRadius = 8 },
                Content = grid
            };
            row.GestureRecognizers.Add(new TapGestureRecognizer { Command = new Command(async () => await SelectQuickCommandAsync(index, item, afterSelected)) });
            commandRows.Children.Add(row);
            rows.Add((item, row, $"{item.Title}\n{item.Key}"));
        }

        var emptyLabel = new Label { Text = Localized.DraftPage_CommandPanel_NoResults, HorizontalOptions = LayoutOptions.Center, Margin = new Thickness(12, 32), IsVisible = false };
        var search = new SearchBar { Placeholder = Localized.DraftPage_CommandPanel_Search, AutomationId = "QuickCommandPicker_Search" };
        search.TextChanged += (_, e) =>
        {
            var visible = 0;
            foreach (var row in rows)
            {
                row.View.IsVisible = string.IsNullOrWhiteSpace(e.NewTextValue) || row.SearchText.Contains(e.NewTextValue, StringComparison.CurrentCultureIgnoreCase);
                if (row.View.IsVisible) visible++;
            }
            emptyLabel.IsVisible = visible == 0;
        };
        var panel = new Grid
        {
            RowSpacing = 10,
            HorizontalOptions = LayoutOptions.Fill,
            VerticalOptions = LayoutOptions.Fill,
            RowDefinitions = { new RowDefinition(GridLength.Auto), new RowDefinition(GridLength.Star) }
        };
        panel.Add(new VerticalStackLayout
        {
            Spacing = 6,
            MinimumHeightRequest = 78,
            Children =
            {
                new Label { Text = $"{Localized.DraftPage_QuickCommand} #{index + 1}", FontSize = 22, FontAttributes = FontAttributes.Bold },
                search
            }
        }, 0, 0);
        panel.Add(new ScrollView { Content = new VerticalStackLayout { Spacing = 0, Children = { commandRows, emptyLabel } } }, 0, 1);
        await ShowAPopup(panel, mode: "dialog", disableScrollWrapping: true);
        search.Focus();
    }

    private async Task SelectQuickCommandAsync(int index, QuickCommandItem? item, Func<Task>? afterSelected = null)
    {
        var selection = GetQuickCommandSelection();
        selection[index] = item?.Key;
        SaveQuickCommandSelection(selection);
        RebuildQuickCommandSlots();
        await HidePopup(true);
        if (afterSelected is not null) await afterSelected();
    }

    private void QuickCommandButton_Loaded(object? sender, EventArgs e)
    {
        if (sender is not Border border) return;
        foreach (var gesture in border.GestureRecognizers.ToList()) border.GestureRecognizers.Remove(gesture);
        UIServices.RegisterSelectOrContextMenu(border, OnContextMenuClick: async () =>
        {
            if (border.BindingContext is not QuickCommandSlot slot) return;
            RefreshQuickCommands();
            await ConfigureQuickCommandSlotAsync(slot.Index);
        });
    }

    private async Task ShowQuickCommandManagerAsync()
    {
        RefreshQuickCommands();
        var configuredCount = QuickCommandSlots.Count(x => x.Item is not null);
        var rows = new VerticalStackLayout { Spacing = 8 };
        foreach (var slot in QuickCommandSlots)
        {
            var item = slot.Item;
            var details = new VerticalStackLayout
            {
                Spacing = 2,
                Children =
                {
                    new Label { Text = $"#{slot.Index + 1}  {item?.Title ?? Localized.TemplateExtractPage_Clear}", FontSize = 16, FontAttributes = FontAttributes.Bold },
                    new Label { Text = item?.Key ?? "", FontSize = 11, Opacity = 0.7 }
                }
            };
            var configure = new Button
            {
                Text = Localized.DraftPage_QuickCommand,
                Padding = new Thickness(10, 5),
                Command = new Command(async () =>
            {
                await HidePopup(true);
                await ConfigureQuickCommandSlotAsync(slot.Index, ShowQuickCommandManagerAsync);
            })
            };
            var grid = new Grid { ColumnDefinitions = { new ColumnDefinition(GridLength.Star), new ColumnDefinition(GridLength.Auto) }, ColumnSpacing = 10 };
            grid.Add(details, 0, 0);
            grid.Add(configure, 1, 0);
            rows.Children.Add(new Border
            {
                Padding = 10,
                StrokeThickness = 1,
                Stroke = Application.Current?.RequestedTheme == AppTheme.Dark ? Colors.DimGray : Colors.LightGray,
                StrokeShape = new RoundRectangle { CornerRadius = 8 },
                Content = grid
            });
        }
        var panel = new Grid
        {
            RowSpacing = 10,
            HorizontalOptions = LayoutOptions.Fill,
            VerticalOptions = LayoutOptions.Fill,
            RowDefinitions = { new RowDefinition(GridLength.Auto), new RowDefinition(GridLength.Star) }
        };
        panel.Add(new VerticalStackLayout
        {
            Spacing = 4,
            MinimumHeightRequest = 58,
            Children =
            {
                new Label { Text = Localized.DraftPage_QuickCommand, FontSize = 22, FontAttributes = FontAttributes.Bold },
                new Label { Text = $"{configuredCount}/{QuickCommandSlots.Count}  |  {QuickCommands.Count}", Opacity = 0.8 }
            }
        }, 0, 0);
        panel.Add(new ScrollView { Content = rows }, 0, 1);
        await ShowAPopup(panel, mode: "dialog", disableScrollWrapping: true);
    }
    #endregion

    #region custom title bar
    private bool _forceCustomTitleBar;

    public bool HasMobileTitleBar => _forceCustomTitleBar || DeviceInfo.Platform == DevicePlatform.Android || DeviceInfo.Platform == DevicePlatform.iOS;

    private async void MobileBack_Clicked(object? sender, EventArgs e)
    {
        try
        {
            if (IsGuiBatchOverlayVisible || !AllowExit) return;
            if (popupShowingDirection != "none") await HidePopup(true);
            else if (IsPreviewForm) await SwitchFormAsync(GetAdaptiveForm());
            else SendBackButtonPressed();
        }
        catch (Exception ex)
        {
            Log(ex, "Navigate back from mobile draft title bar", this);
        }
    }

    private async void MobileMenu_Clicked(object? sender, EventArgs e)
    {
        if (AlreadyDisappeared || IsGuiBatchOverlayVisible || sender is not Button { BindingContext: MenuBarItem menu } || !menu.IsEnabled) return;
        try
        {
            await HidePopup(true);
            await ShowAPopup(BuildMobileMenuPanel(menu), disableScrollWrapping: true, mode: "dialog");
        }
        catch (Exception ex)
        {
            Log(ex, $"Open mobile draft menu '{menu.Text}'", this);
        }
    }

    private async void MobileCommandPanel_Clicked(object? sender, EventArgs e)
    {
        if (AlreadyDisappeared || IsGuiBatchOverlayVisible) return;
        try
        {
            await HidePopup(true);
            await ShowCommandPanelAsync();
        }
        catch (Exception ex)
        {
            Log(ex, "Open mobile draft command panel", this);
        }
    }

    private View BuildMobileMenuPanel(MenuBarItem menu)
    {
        var style = (Style)Resources["DraftTitleBarButtonStyle"];
        var back = new Button { Text = Localized._Back, Style = style, IsVisible = false };
        var title = new Label { FontAttributes = FontAttributes.Bold, VerticalOptions = LayoutOptions.Center, LineBreakMode = LineBreakMode.TailTruncation };
        var close = new Button { Text = ApplicationAPIBase.Localize.APIBaseLocalizedResources.Localized.MultiWindowView_Close, Style = style };
        var header = new Grid
        {
            ColumnDefinitions = { new() { Width = GridLength.Auto }, new() { Width = GridLength.Star }, new() { Width = GridLength.Auto } },
            ColumnSpacing = 8,
            MinimumHeightRequest = 44
        };
        header.Add(back);
        header.Add(title, 1);
        header.Add(close, 2);
        var rows = new VerticalStackLayout { Spacing = 4 };
        var scroll = new ScrollView { Content = rows };
        var panel = new Grid
        {
            RowDefinitions = { new() { Height = GridLength.Auto }, new() { Height = GridLength.Star } },
            RowSpacing = 8
        };
        panel.Add(header);
        panel.Add(scroll, 0, 1);

        Action? previous = null;
        back.Clicked += (_, _) => previous?.Invoke();
        close.Clicked += async (_, _) =>
        {
            try
            {
                await HidePopup(true);
            }
            catch (Exception ex)
            {
                Log(ex, "Close mobile draft menu", this);
            }
        };

        void ShowItems(BindableObject owner, IEnumerable<IMenuElement> items, Action? goBack = null)
        {
            title.SetBinding(Label.TextProperty, new Binding(nameof(MenuItem.Text), source: owner));
            previous = goBack;
            back.IsVisible = goBack is not null;
            rows.Children.Clear();
            _ = scroll.ScrollToAsync(0, 0, false);
            foreach (var child in items)
            {
                if (child is MenuFlyoutSeparator)
                {
                    rows.Add(new BoxView { HeightRequest = 1, Margin = new Thickness(8, 4), Opacity = 0.2 });
                    continue;
                }
                if (child is not MenuFlyoutItem item) continue;
                var button = new Button
                {
                    Style = style,
                    Padding = new Thickness(12, 8),
                    LineBreakMode = LineBreakMode.WordWrap,
                    ContentLayout = new Button.ButtonContentLayout(Button.ButtonContentLayout.ImagePosition.Left, 12)
                };
                button.SetBinding(Button.TextProperty, new Binding(nameof(MenuItem.Text), source: item,
                    stringFormat: item is MenuFlyoutSubItem ? "{0}  ›" : null));
                button.SetBinding(Button.ImageSourceProperty, new Binding(nameof(MenuItem.IconImageSource), source: item));
                button.SetBinding(Button.IsEnabledProperty, new Binding(nameof(MenuItem.IsEnabled), source: item));
                button.Clicked += async (_, _) =>
                {
                    try
                    {
                        if (!item.IsEnabled) return;
                        if (item is MenuFlyoutSubItem sub)
                        {
                            ShowItems(sub, sub, () => ShowItems(owner, items, goBack));
                            return;
                        }
                        await HidePopup(true);
                        if (!AlreadyDisappeared && item.IsEnabled) ((IMenuItemController)item).Activate();
                    }
                    catch (Exception ex)
                    {
                        Log(ex, $"Run mobile draft menu item '{item.Text}'", this);
                    }
                };
                rows.Add(button);
            }
        }

        ShowItems(menu, menu);
        return panel;
    }
    #endregion
    #endregion

    #region adjust track and clip
    public async Task CombineClipsAsGroupAsync(IEnumerable<ClipElementUI> clips)
    {
        ArgumentNullException.ThrowIfNull(clips);

        try
        {
            var clipIds = clips
                .Select(c => c?.Id)
                .Where(id => id.HasValue)
                .Select(id => id!.Value)
                .Distinct()
                .ToArray();

            if (clipIds.Length < 2)
            {
                return;
            }

            // Run on the next UI cycle so placement status/selection updates can finish first.
            await Task.Yield();

            ClearSelectionInternal();
            foreach (var clipId in clipIds)
            {
                if (Clips.TryGetValue(clipId, out var clip) && clip.ShouldDisplayInUI)
                {
                    AddClipToSelection(clip);
                }
            }

            if (_selectedClipIds.Count < 2)
            {
                await RefreshSelectionUiAsync();
                return;
            }

            await CombineSelection();
        }
        catch (Exception ex)
        {
            Log(ex, "CombineClipsAsGroupAsync", this);
        }
    }

    private async Task CombineSelection(bool notify = true)
    {
        var selected = _selectedClipIds
            .Select(id => Clips.TryGetValue(id, out var clip) ? clip : null)
            .Where(c => c is not null)
            .Cast<ClipElementUI>()
            .Where(c => !c.IsGhost && !c.IsShadow)
            .ToList();

        if (notify && selected.Count >= 2 && ProjectEditing is not null && !IsReadonly)
        {
            var result = await ExecuteUserEditAsync(ProjectEditKind.JoinClips,
                new { ClipIds = selected.Select(c => c.Id).ToArray(), Name = $"Group ({selected.Count})" },
                new() { Reason = ClipUpdateReason.ClipGrouped });
            var id = JsonSerializer.Deserialize<Guid>(result.ResultJson);
            if (Clips.TryGetValue(id, out var group))
            {
                ClearSelectionInternal();
                AddClipToSelection(group);
                await RefreshSelectionUiAsync();
            }
            return;
        }

        if (selected.Count >= 2 && selected.All(c => c.ClipType == ClipMode.VectorComponentClip))
        {
            await CombineVectorClipsAsync(selected, notify);
            return;
        }

        if (selected.Count < 2)
        {
            SetStatusText("Please select at least 2 clips to combine");
            return;
        }

        var located = new List<(ClipElementUI clip, int layer)>();
        foreach (var clip in selected)
        {
            int currentLayer = clip.origTrack ?? -1;
            if (currentLayer < 0 || !Tracks.TryGetValue(currentLayer, out var trackLayout) || !trackLayout.Children.Contains(clip.Clip))
            {
                var found = Tracks.FirstOrDefault(kv => kv.Value.Children.Contains(clip.Clip));
                if (found.Value is null)
                {
                    continue;
                }
                currentLayer = found.Key;
            }
            located.Add((clip, currentLayer));
        }

        if (located.Count < 2)
        {
            SetStatusText("No enough visible clips found to combine");
            return;
        }

        int targetLayer = located.Min(x => x.layer);
        if (!Tracks.TryGetValue(targetLayer, out var targetTrack))
        {
            SetStatusText($"Target track {targetLayer} not found");
            return;
        }

        double minX = double.MaxValue;
        double maxX = double.MinValue;

        foreach (var (clip, oldLayer) in located)
        {
            double start = clip.Clip.TranslationX;
            double width = clip.Clip.WidthRequest > 0 ? clip.Clip.WidthRequest : clip.origLength;
            if (width <= 0) width = MinClipWidth;

            minX = Math.Min(minX, start);
            maxX = Math.Max(maxX, start + width);

            clip.SubLayerIndex = oldLayer;
            clip.origTrack = targetLayer;
            clip.ShouldDisplayInUI = false;
            clip.Clip.IsVisible = false;

            if (Tracks.TryGetValue(oldLayer, out var oldTrack) && !ReferenceEquals(oldTrack, targetTrack) && oldTrack.Children.Contains(clip.Clip))
            {
                oldTrack.Children.Remove(clip.Clip);
                targetTrack.Children.Add(clip.Clip);
            }
        }

        if (minX == double.MaxValue || maxX <= minX)
        {
            SetStatusText("Failed to determine combined area");
            return;
        }

        double markerWidth = Math.Max(MinClipWidth, maxX - minX);
        var marker = CreateAndAddClip(
            startX: minX,
            width: markerWidth,
            trackIndex: targetLayer,
            id: Guid.NewGuid(),
            labelText: $"Group ({located.Count})",
            background: new SolidColorBrush(Color.FromRgba(51, 136, 255, 96)),
            prototype: null,
            resolveOverlap: false,
            relativeStart: 0,
            maxFrames: (uint)Math.Max(1, PixelToFrame(markerWidth))
        );

        marker.ClipType = ClipMode.MarkingClip;
        marker.FromPlugin = InternalPluginBase.InternalPluginBaseID;
        marker.TypeName = "MarkingClip";
        marker.SubLayerIndex = targetLayer;
        marker.ShouldDisplayInUI = true;
        marker.LeftHandle.IsVisible = false;
        marker.RightHandle.IsVisible = false;
        marker.LeftHandle.GestureRecognizers.Clear();
        marker.RightHandle.GestureRecognizers.Clear();
        marker.ExtraData["GroupedClipIds"] = located.Select(x => x.clip.Id).ToArray();
        marker.ExtraData["IsGroupingMarker"] = true;

        ClearSelectionInternal();
        AddClipToSelection(marker);

        await UpdateAdjacencyForTrack(targetLayer);
        await ReRenderUI();
        await RefreshSelectionUiAsync();
        string markerName = GetClipNameForChangeReason(marker, marker.Id.ToString());

        if (notify) OnClipChanged?.Invoke(marker.Id, new ClipUpdateEventArgs
        {
            SourceId = marker.Id,
            SourceName = markerName,
            Reason = ClipUpdateReason.ClipGrouped,
            DetailInfo = ClipUpdateEventArgs.BuildChangeReason(
                ClipUpdateReason.ClipGrouped,
                markerName,
                $"Grouped {located.Count} clips into marker on track {targetLayer}")
        });

        SetStateOK();
        SetStatusText($"Combined {located.Count} clips in track {targetLayer}");

    }

    private static List<string> ExtractGroupedClipIds(ClipElementUI marker)
        => TimelineEditing.GroupMembers(marker.ExtraData?.GetValueOrDefault("GroupedClipIds"))
            .Select(id => id.ToString()).ToList();

    public async Task UnbindGroupingMarkerAsync(ClipElementUI marker, bool notify = true)
    {
        if (marker == null)
        {
            return;
        }

        if (marker.ClipType != ClipMode.MarkingClip)
        {
            SetStatusText("Selected clip is not a grouping marker");
            return;
        }

        var groupedIds = ExtractGroupedClipIds(marker);
        if (groupedIds.Count == 0)
        {
            SetStatusText("No grouped clips metadata found");
            return;
        }

        if (notify && ProjectEditing is not null && !IsReadonly)
        {
            await ExecuteUserEditAsync(ProjectEditKind.UngroupClips, new { ClipId = marker.Id },
                new() { SourceId = marker.Id, SourceName = marker.DisplayName, Reason = ClipUpdateReason.ClipUngrouped });
            return;
        }

        int fallbackTrack = marker.origTrack ?? marker.SubLayerIndex;
        int restoredCount = 0;
        string markerNameForUngroup = GetClipNameForChangeReason(marker, marker.Id.ToString());

        foreach (var clipId in groupedIds)
        {
            if (!Guid.TryParse(clipId, out var parsedGroupId) || !Clips.TryGetValue(parsedGroupId, out var groupedClip) || groupedClip?.Clip == null)
            {
                continue;
            }

            int targetTrack = groupedClip.SubLayerIndex;
            if (targetTrack < 0 || !Tracks.ContainsKey(targetTrack))
            {
                targetTrack = fallbackTrack;
            }

            if (!Tracks.TryGetValue(targetTrack, out var targetTrackLayout))
            {
                continue;
            }

            foreach (var kv in Tracks)
            {
                if (!ReferenceEquals(kv.Value, targetTrackLayout) && kv.Value.Children.Contains(groupedClip.Clip))
                {
                    kv.Value.Children.Remove(groupedClip.Clip);
                }
            }

            if (!targetTrackLayout.Children.Contains(groupedClip.Clip))
            {
                targetTrackLayout.Children.Add(groupedClip.Clip);
            }

            groupedClip.origTrack = targetTrack;
            groupedClip.ShouldDisplayInUI = true;
            groupedClip.Clip.IsVisible = true;
            restoredCount++;
            string groupedClipName = GetClipNameForChangeReason(groupedClip, groupedClip.Id.ToString());

            if (notify) OnClipChanged?.Invoke(groupedClip.Id, new ClipUpdateEventArgs
            {
                SourceId = groupedClip.Id,
                SourceName = groupedClipName,
                Reason = ClipUpdateReason.ClipUngrouped,
                DetailInfo = ClipUpdateEventArgs.BuildChangeReason(
                    ClipUpdateReason.ClipUngrouped,
                    groupedClipName,
                    $"Ungrouped from marker {markerNameForUngroup} to track {targetTrack}")
            });
        }

        RemoveClipFromSelection(marker);

        if (marker.origTrack is int markerTrack && Tracks.TryGetValue(markerTrack, out var markerTrackLayout))
        {
            markerTrackLayout.Children.Remove(marker.Clip);
        }
        else
        {
            foreach (var track in Tracks.Values)
            {
                track.Children.Remove(marker.Clip);
            }
        }

        Clips.TryRemove(marker.Id, out _);

        ClearSelectionInternal();
        foreach (var clipId in groupedIds)
        {
            if (Guid.TryParse(clipId, out var parsedGroupId) && Clips.TryGetValue(parsedGroupId, out var groupedClip) && groupedClip.ShouldDisplayInUI)
            {
                AddClipToSelection(groupedClip);
            }
        }

        await UpdateAdjacencyForTrack();
        await ReRenderUI();
        await RefreshSelectionUiAsync();

        SetStateOK();
        SetStatusText($"Unbound {restoredCount} clips");
    }

    private async Task ReRenderUI(ClipElementUI? changedClip = null)
    {
#if DIAGHUB_ENABLE_TRACE_SYSTEM
        using var refreshMark = new UserMarkRange("Timeline.RefreshUI", $"clips={Clips.Count}");
#endif
        SetStateBusy(Localized._Processing);
        try
        {
            var snapshot = changedClip is null ? Clips.Values.ToArray() : new[] { changedClip };

            await Dispatcher.DispatchAsync(() =>
            {
#if DIAGHUB_ENABLE_TRACE_SYSTEM
                using var viewsMark = new UserMarkRange("Timeline.UpdateClipViews", $"clips={snapshot.Length}");
#endif
                foreach (var clip in snapshot)
                {
                    if (clip.IsGhost || clip.IsShadow) continue;
                    if (clip == null) continue;

                    var border = clip.Clip;
                    if (border == null) continue;

                    try
                    {
                        border.BindingContext = clip;
                        clip.Clip = border;
                        border.IsVisible = clip.ShouldDisplayInUI;

                        // Update children: find label(s) and handle borders, rebind them and update texts
                        void UpdateLayoutChildren(Microsoft.Maui.Controls.Layout layout)
                        {
                            Border foundLeft = null;
                            Border foundRight = null;

                            foreach (var child in layout.Children)
                            {
                                if (child is Element elem && elem.ClassId is ClipElementUI.ClipLockBadgeClassId or "ClipInitializationFailureIndicator")
                                {
                                    continue;
                                }
                                if (child is Microsoft.Maui.Controls.Label lab)
                                {
                                    lab.Text = clip.DisplayName;
                                }
                                else if (child is Border b)
                                {
                                    b.BindingContext = clip;

                                    try
                                    {
                                        var col = Grid.GetColumn(b);
                                        if (col == 0) foundLeft = b;
                                        else if (col == 2) foundRight = b;
                                    }
                                    catch { /* ignore if not in a grid */ }
                                }
                                else if (child is Microsoft.Maui.Controls.Layout subLayout)
                                {
                                    // nested layout: search for labels/handles inside
                                    foreach (var sub in subLayout.Children)
                                    {
                                        if (sub is Element subElem && subElem.ClassId is ClipElementUI.ClipLockBadgeClassId or "ClipInitializationFailureIndicator")
                                        {
                                            continue;
                                        }
                                        if (sub is Microsoft.Maui.Controls.Label sl) sl.Text = clip.DisplayName;
                                        if (sub is Border sb)
                                        {
                                            sb.BindingContext = clip;
                                            try
                                            {
                                                var col2 = Grid.GetColumn(sb);
                                                if (col2 == 0) foundLeft = sb;
                                                else if (col2 == 2) foundRight = sb;
                                            }
                                            catch { }
                                        }
                                    }
                                }
                            }

                            // Assign discovered handles back to the model so later code relying on those refs keeps working
                            if (foundLeft != null) clip.LeftHandle = foundLeft;
                            if (foundRight != null) clip.RightHandle = foundRight;
                        }

                        if (border.Content is Microsoft.Maui.Controls.Grid g)
                        {
                            // grid may contain handles and nested layout
                            UpdateLayoutChildren(g);
                        }
                        else if (border.Content is Microsoft.Maui.Controls.Layout layout)
                        {
                            UpdateLayoutChildren(layout);
                        }
                        else if (border.Content == null)
                        {
                            // Content was lost/cleared - reconstruct it
                            Log($"Warning: Clip {clip.Id} Content is null in ReRenderUI, reconstructing...");

                            var titleLabel = new Microsoft.Maui.Controls.Label
                            {
                                Text = clip.DisplayName,
                                LineBreakMode = LineBreakMode.TailTruncation,
                                MaxLines = 1,
                                HorizontalOptions = LayoutOptions.Center,
                                VerticalOptions = LayoutOptions.Center,
                                HorizontalTextAlignment = TextAlignment.Center,
                                VerticalTextAlignment = TextAlignment.Center,
                                InputTransparent = true
                            };

                            var newContent = new HorizontalStackLayout
                            {
                                Children = { titleLabel },
                                HorizontalOptions = LayoutOptions.Center,
                                VerticalOptions = LayoutOptions.Center,
                                InputTransparent = true,
                                Padding = 0,
                                Spacing = 0
                            };

                            Grid.SetColumn(clip.LeftHandle, 0);
                            Grid.SetColumn(clip.RightHandle, 2);
                            Grid.SetColumn(newContent, 1);

                            var newGrid = new Grid
                            {
                                Children =
                                {
                                    clip.LeftHandle,
                                    newContent,
                                    clip.RightHandle
                                },
                                ColumnDefinitions =
                                {
                                    new ColumnDefinition { Width = new GridLength(30, GridUnitType.Absolute) },
                                    new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) },
                                    new ColumnDefinition { Width = new GridLength(30, GridUnitType.Absolute) }
                                }
                            };

                            border.Content = newGrid;
                            UpdateLayoutChildren(newGrid);
                        }

                        // Re-apply speed/width calculation and update length-in-frames
                        try
                        {
                            clip.ApplySpeedRatio();

                            static void RemovePanGestures(View? view)
                            {
                                if (view == null) return;
                                var panGestures = view.GestureRecognizers
                                    .OfType<PanGestureRecognizer>()
                                    .Cast<IGestureRecognizer>()
                                    .ToList();
                                foreach (var gesture in panGestures)
                                {
                                    view.GestureRecognizers.Remove(gesture);
                                }
                            }

                            static bool HasPanGesture(View? view)
                                => view != null && view.GestureRecognizers.OfType<PanGestureRecognizer>().Any();

                            // 如果启用了ExtendToWholeDraft，重新计算宽度以延伸到整个项目
                            if (clip.ExtraData != null &&
                                clip.ExtraData.TryGetValue("ExtendToWholeDraft", out var extendValue) &&
                                extendValue is bool isExtended && isExtended)
                            {
                                var clipInteractionTarget = GetClipInteractionTarget(clip);
                                double extendedWidth = CalculateExtendToWholeDraftWidth(clip);
                                clip.Clip.WidthRequest = extendedWidth;
                                clip.LeftHandle.IsVisible = false;
                                clip.RightHandle.IsVisible = false;
                                if (clip.Clip.StrokeShape is not Rectangle)
                                    clip.Clip.StrokeShape = new Rectangle();

                                // ExtendToWholeDraft 的 clip 不允许拖动或拉伸，移除所有 Pan 手势
                                RemovePanGestures(clip.Clip);
                                RemovePanGestures(clipInteractionTarget);
                                RemovePanGestures(clip.LeftHandle);
                                RemovePanGestures(clip.RightHandle);
                            }
                            else
                            {
                                var clipInteractionTarget = GetClipInteractionTarget(clip);
                                clip.LeftHandle.IsVisible = true;
                                clip.RightHandle.IsVisible = true;
                                // Remove legacy pan gesture from Border hit area, then keep pan on interaction target only.
                                RemovePanGestures(clip.Clip);
                                // 关闭 ExtendToWholeDraft 后恢复可拖动/拉伸的 Pan 手势
                                if (!HasPanGesture(clipInteractionTarget))
                                {
                                    var clipPanGesture = new PanGestureRecognizer();
                                    clipPanGesture.PanUpdated += (s, e) => ClipPaned(clip.Clip, e);
                                    clipInteractionTarget.GestureRecognizers.Add(clipPanGesture);
                                }

                                if (!HasPanGesture(clip.LeftHandle))
                                {
                                    var leftHandleGesture = new PanGestureRecognizer();
                                    leftHandleGesture.PanUpdated += (s, e) => LeftHandlePanded(clip.LeftHandle, e);
                                    clip.LeftHandle.GestureRecognizers.Add(leftHandleGesture);
                                }

                                if (!HasPanGesture(clip.RightHandle))
                                {
                                    var rightHandleGesture = new PanGestureRecognizer();
                                    rightHandleGesture.PanUpdated += (s, e) => RightHandlePaned(clip.RightHandle, e);
                                    clip.RightHandle.GestureRecognizers.Add(rightHandleGesture);
                                }
                            }
                        }
                        catch (Exception ex)
                        {
                            Log(ex, "ApplySpeedRatio in ReRenderUI", this);
                        }

                        try
                        {
                            ApplyClipPreview(clip);
                            ApplyClipLockVisual(clip);
                        }
                        catch (Exception ex)
                        {
                            Log(ex, $"Update on-clip preview for {clip.Id}", this);
                        }
                    }
                    catch (Exception ex)
                    {
                        Log(ex, "ReRenderUI update clip", this);
                    }
                }
            });

            // 更新所有已启用ExtendToWholeDraft的clips，使其宽度能随着其他clips的变化而调整
            UpdateAllExtendToWholeDraftClips();
            foreach (var item in new string[] { nameof(SelectedAnyClip), nameof(_ShouldShowClipMoveControlInCenterInfoBar), nameof(_ShouldShowCenterCompactControlGrid), nameof(UseCompactLayout), nameof(MultiSelectEnabled) })
            {
                OnPropertyChanged(item);
            }
            if (changedClip?.origTrack is int track)
                await UpdateAdjacencyForTrack(track);
            else
                await UpdateAdjacencyForTrack();
            LogDiagnostic($"Refreshed timeline UI for {snapshot.Length} clips.");
        }
        finally
        {
            SetStateOK();
        }
    }


    /// <summary>
    /// 更新所有已启用ExtendToWholeDraft的chips的宽度
    /// </summary>
    private void UpdateAllExtendToWholeDraftClips()
    {
        foreach (var clip in Clips.Values)
        {
            if (clip == null || clip.Clip == null) continue;
            if (!ShouldParticipateInTimelineLayout(clip)) continue;

            // 检查是否启用了ExtendToWholeDraft
            if (clip.ExtraData != null &&
                clip.ExtraData.TryGetValue("ExtendToWholeDraft", out var extendValue) &&
                extendValue is bool isExtended && isExtended)
            {
                try
                {
                    clip.ProjectTiming();
                }
                catch (Exception ex)
                {
                    Log(ex, "UpdateAllExtendToWholeDraftClips", this);
                }
            }
        }
    }

    public Task UpdateAdjacencyForTrack() => UpdateAdjacencyForTrack(CancellationToken.None);

    private async Task UpdateAdjacencyForTrack(CancellationToken cancellationToken)
    {
#if DIAGHUB_ENABLE_TRACE_SYSTEM
        using var adjacencyMark = new UserMarkRange("Timeline.UpdateAdjacency", $"tracks={Tracks.Count}");
#endif
        foreach (var item in Tracks.Keys)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await UpdateAdjacencyForTrack(item, cancellationToken, refreshShadows: false);
        }
        await Dispatcher.DispatchAsync(() =>
        {
            RefreshTransformShadows();
            TimelineTimingChanged?.Invoke();
        });
    }

    private async Task UpdateAdjacencyForTrack(int trackIndex, CancellationToken cancellationToken = default, bool refreshShadows = true)
    {
#if DIAGHUB_ENABLE_TRACE_SYSTEM
        using var trackMark = new UserMarkRange("Timeline.UpdateTrackAdjacency", $"track={trackIndex}");
#endif
        SetStateBusy(Localized._Processing);
        if (!Tracks.TryGetValue(trackIndex, out var track)) return;
        var byorder = track.Children.OfType<Border>()
            .Select(b => b.BindingContext)
            .OfType<ClipElementUI>()
            .Where(ShouldParticipateInTimelineLayout)
            .OrderBy(c => c.Id)
            .ToList();

        var ranges = byorder.Select(GetClipFrameRange).ToArray();
        var subLayers = byorder.Select(c => c.SubLayerIndex).ToArray();
        long version = _timelineTimingVersions.AddOrUpdate(trackIndex, 1, (_, current) => current + 1);
        const double defaultRadius = 20.0;
        var localRadius = new RoundRectangleRadiusType[byorder.Count];
        var starts = new Dictionary<(int, ulong), List<int>>();
        var ends = new Dictionary<(int, ulong), List<int>>();

        for (int i = 0; i < byorder.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            localRadius[i] = new RoundRectangleRadiusType { tl = defaultRadius, tr = defaultRadius, br = defaultRadius, bl = defaultRadius };
            ulong start = ranges[i].Start;
            ulong end = start + ranges[i].Duration;
            if (!starts.TryGetValue((subLayers[i], start), out var atStart))
                starts[(subLayers[i], start)] = atStart = [];
            if (!ends.TryGetValue((subLayers[i], end), out var atEnd))
                ends[(subLayers[i], end)] = atEnd = [];
            atStart.Add(i);
            atEnd.Add(i);
            if (cancellationToken.CanBeCanceled && i % 16 == 15) await Task.Delay(1, cancellationToken);
        }

        static int Neighbor(Dictionary<(int, ulong), List<int>> boundaries, (int, ulong) key, int self)
        {
            if (!boundaries.TryGetValue(key, out var indices)) return -1;
            return indices[0] != self ? indices[0] : indices.Count > 1 ? indices[1] : -1;
        }

        for (int i = 0; i < byorder.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ulong start = ranges[i].Start;
            ulong end = start + ranges[i].Duration;
            int li = Neighbor(ends, (subLayers[i], start), i);
            int ri = Neighbor(starts, (subLayers[i], end), i);
            if (li >= 0)
            {
                localRadius[i].tl = 0;
                localRadius[i].bl = 0;
                localRadius[li].tr = 0;
                localRadius[li].br = 0;
            }
            if (ri >= 0)
            {
                localRadius[i].tr = 0;
                localRadius[i].br = 0;
                localRadius[ri].tl = 0;
                localRadius[ri].bl = 0;
            }
            if (cancellationToken.CanBeCanceled && i % 16 == 15) await Task.Delay(1, cancellationToken);
        }

        await Dispatcher.DispatchAsync(() =>
        {
            if (!_timelineTimingVersions.TryGetValue(trackIndex, out var current) || version != current) return;
            for (int i = 0; i < byorder.Count; i++)
            {
                if (byorder[i].IsExtraDataOptionIsTrue("ExtendToWholeDraft")) continue;
                var r = localRadius[i];
                try
                {
                    var radius = new Microsoft.Maui.CornerRadius(r.tl, r.tr, r.bl, r.br);
                    if (byorder[i].Clip.StrokeShape is RoundRectangle shape)
                    {
                        if (!shape.CornerRadius.Equals(radius)) shape.CornerRadius = radius;
                    }
                    else byorder[i].Clip.StrokeShape = new RoundRectangle { CornerRadius = radius };
                }
                catch (Exception e)
                {
                    Log(e, "update round rectangle", this);
                    SetStateFail("Failed to update clip border.");
                }
            }
            if (refreshShadows)
            {
                RefreshTransformShadows();
                TimelineTimingChanged?.Invoke();
            }
            InvalidateClipPreviewViewport();
        });

    }

    public void CleanupGhostAndShadow()
    {
        foreach (var ghostId in _ghostByClipId.Values.ToArray())
        {
            if (Clips.TryRemove(ghostId, out var removed))
            {
                try
                {
                    if (removed?.Clip != null)
                    {
                        if (_activeClipPreviews.Remove(ghostId, out var oldPreview))
                            oldPreview.Dispose();

                        try { OverlayLayer?.Children.Remove(removed.Clip); } catch { }
                        foreach (var t in Tracks.Values.ToList())
                            try { t.Children.Remove(removed.Clip); } catch { }
                    }
                }
                catch { }
            }
        }
        _ghostByClipId.Clear();

        foreach (var shadowId in _shadowByClipId.Values.ToArray())
        {
            if (Clips.TryRemove(shadowId, out var removed))
            {
                try
                {
                    if (removed?.Clip != null)
                    {
                        if (_activeClipPreviews.Remove(shadowId, out var oldPreview))
                            oldPreview.Dispose();

                        try { OverlayLayer?.Children.Remove(removed.Clip); } catch { }
                        foreach (var t in Tracks.Values.ToList())
                            try { t.Children.Remove(removed.Clip); } catch { }
                    }
                }
                catch { }
            }
        }
        _shadowByClipId.Clear();
    }


    private void RulerPanUpdated(object? sender, PanUpdatedEventArgs e)
    {
        if (UpperContent.Children[0] is not Grid previewGrid) return;
        switch (e.StatusType)
        {
            case GestureStatus.Started:
                _startPreviewHeight = previewGrid.Height;
                break;
            case GestureStatus.Running:
                var h = _startPreviewHeight + (Denoise ? Ydenoiser.Process(e.TotalY) : e.TotalY);
                if (h < 100) h = 100;

                var pageHeight = Height > 0 ? Height : WindowSize.Height;
                if (pageHeight > 220 && h > pageHeight - 100) h = pageHeight - 100;

                previewGrid.HeightRequest = h;
                PreviewAreaHeight = h;
                break;
            case GestureStatus.Completed:
                if (AutoSavePreviewAreaHeight)
                {
                    SettingsManager.WriteSetting("Edit_UpperContentHeight", PreviewAreaHeight.ToString());
                }
                break;
        }
    }



    #endregion

    #region drag and drop
    private bool _isImportingAsset;

    public async void File_Drop(object? sender, DropEventArgs e)
    {
#if WINDOWS
        if (e.PlatformArgs?.DragEventArgs is { Handled: true }) return;
#endif
        if (IsReadonly || _isImportingAsset) return;
        _isImportingAsset = true;
#if WINDOWS
        if (e.PlatformArgs?.DragEventArgs is { } args) args.Handled = true;
        var deferral = e.PlatformArgs?.DragEventArgs?.GetDeferral();
#endif
        try
        {
#if WINDOWS
            await WinUI.App.BringToForeground(Window);
#endif
            var paths = (await FileDropHelper.GetFilePathsFromDrop(e)).Where(p => !string.IsNullOrWhiteSpace(p))
                .Distinct(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal).ToList();
#if WINDOWS
            deferral?.Complete();
            deferral = null;
#endif
            if (paths.Count == 0) return;
            var copyToProject = !CanReferenceLocalAssets ? true : await AssetImportUi.PickImportModeAsync(this);
            if (copyToProject is null) return;
            foreach (var path in paths) await AddAsset(path, copyToProject: copyToProject.Value);
        }
        catch (Exception ex)
        {
            Log(ex, "Import dropped project assets", this);
            await DisplayAlertAsync(Localized._Error, Localized._ExceptionTemplate(ex), Localized._OK);
        }
        finally
        {
            _isImportingAsset = false;
            SetStateOK();
#if WINDOWS
            deferral?.Complete();
#endif
        }
    }

    private async void File_DragOver(object? sender, DragEventArgs e)
    {
#if WINDOWS
        var platformArgs = e.PlatformArgs?.DragEventArgs;
        if (platformArgs is null)
        {
            return;
        }
        if (IsReadonly || _isImportingAsset)
        {
            platformArgs.AcceptedOperation = Windows.ApplicationModel.DataTransfer.DataPackageOperation.None;
            return;
        }

        if (platformArgs.DataView != null && platformArgs.DataView.Contains(StandardDataFormats.StorageItems))
        {
            platformArgs.AcceptedOperation = Windows.ApplicationModel.DataTransfer.DataPackageOperation.Copy;

            var dragUI = platformArgs.DragUIOverride;
            if (dragUI is not null)
            {
                dragUI.Caption = Localized.DraftPage_ImportAssetNotFinished;
                dragUI.IsCaptionVisible = true;
                dragUI.IsContentVisible = true;
            }

        }
        else
        {
            platformArgs.AcceptedOperation = Windows.ApplicationModel.DataTransfer.DataPackageOperation.None;
        }
#else
        e.AcceptedOperation = IsReadonly || _isImportingAsset ? DataPackageOperation.None : DataPackageOperation.Copy;

#endif
    }
    #endregion

    #region quick add menu

    private sealed record QuickAddSource(string Title, bool Project, Func<List<AssetItem>> Load)
    {
        public List<AssetItem> Items => _items ??= Load();
        private List<AssetItem>? _items;
        public View? Content { get; set; }
        public Action<int, double, double>? ResizeCards { get; set; }
    }

    private sealed class PopupTailDrawable(Color color, double baseX, double baseWidth, double tipX, bool showAbove) : IDrawable
    {
        public void Draw(ICanvas canvas, RectF dirtyRect)
        {
            canvas.FillColor = color;
            var path = new PathF();
            float baseY = showAbove ? 0 : dirtyRect.Height;
            path.MoveTo((float)baseX, baseY);
            path.LineTo((float)(baseX + baseWidth), baseY);
            path.LineTo((float)tipX, showAbove ? dirtyRect.Height : 0);
            path.Close();
            canvas.FillPath(path);
        }
    }

    private Border CreateOverlayPopupShell(
        View content,
        Action dismiss,
        out BoxView scrim,
        out GraphicsView tail)
    {
        var host = GetPopupHostSize();
        var colors = GetPopupColors();
        scrim = new BoxView
        {
            Color = Colors.Black,
            Opacity = 0,
            WidthRequest = host.Width,
            HeightRequest = host.Height
        };
        var scrimTap = new TapGestureRecognizer();
        scrimTap.Tapped += (_, _) => dismiss();
        scrim.GestureRecognizers.Add(scrimTap);

        tail = new GraphicsView
        {
            InputTransparent = true,
            Opacity = 0
        };

        var menu = new Border
        {
            BackgroundColor = colors.Background,
            Stroke = colors.Border,
            StrokeThickness = 1,
            StrokeShape = new RoundRectangle { CornerRadius = 100 },
            Padding = new Thickness(8, 6),
            Content = content,
            Opacity = 0
        };
        var nopTap = new TapGestureRecognizer();
        nopTap.Tapped += (_, _) => { };
        menu.GestureRecognizers.Add(nopTap);

        OverlayLayer.IsVisible = true;
        OverlayLayer.InputTransparent = false;
        return menu;
    }

    private void PositionOverlayPopup(
        Border menu,
        View tail,
        BoxView? scrim,
        Point anchor,
        double width,
        double height)
    {
        var host = GetPopupHostSize();
        if (host.Width <= 0 || host.Height <= 0) return;

        anchor = new Point(Math.Clamp(anchor.X, 0, host.Width),
            Math.Clamp(anchor.Y, 0, host.Height));
        const double tailHeight = 12;
        double margin = Math.Min(20, Math.Min(host.Width, host.Height) / 10);
        double above = Math.Max(0, anchor.Y - margin - tailHeight);
        double below = Math.Max(0, host.Height - margin - anchor.Y - tailHeight);
        bool showAbove = above >= below;
        double anchorSideHeight = Math.Max(above, below);
        width = Math.Clamp(width, 1, Math.Max(1, host.Width - margin * 2));
        height = Math.Clamp(height, 1, Math.Max(1, host.Height - margin * 2));
        double x = Math.Clamp(anchor.X - width / 2, margin,
            Math.Max(margin, host.Width - margin - width));
        double y = showAbove ? anchor.Y - tailHeight - height : anchor.Y + tailHeight;
        y = Math.Clamp(y, margin, Math.Max(margin, host.Height - margin - height));

        AbsoluteLayout.SetLayoutBounds(menu, new Rect(x, y, width, height));
        double tailWidth = Math.Min(26, width);
        double tailInset = Math.Min(12, (width - tailWidth) / 2);
        double tailX = Math.Clamp(anchor.X - tailWidth / 2, x + tailInset,
            Math.Max(x + tailInset, x + width - tailWidth - tailInset));
        double tailLeft = Math.Min(tailX, anchor.X);
        tail.IsVisible = height <= anchorSideHeight;
        if (tail.IsVisible)
        {
            AbsoluteLayout.SetLayoutBounds(tail, new Rect(tailLeft,
                showAbove ? y + height - 2 : y - tailHeight,
                Math.Max(tailX + tailWidth, anchor.X) - tailLeft, tailHeight + 2));
            if (tail is GraphicsView graphics)
            {
                graphics.Drawable = new PopupTailDrawable(menu.BackgroundColor,
                    tailX - tailLeft, tailWidth, anchor.X - tailLeft, showAbove);
                graphics.Invalidate();
            }
        }

        menu.AnchorX = (tailX + tailWidth / 2 - x) / width;
        menu.AnchorY = showAbove ? 1 : 0;
        if (scrim is not null)
        {
            scrim.WidthRequest = host.Width;
            scrim.HeightRequest = host.Height;
        }
    }

    private List<QuickAddSource> BuildQuickAddSources() =>
    [
        new QuickAddSource(Localized.DraftPage_AssetPanel_LocalAssets, true, () => Assets.Values.Where(a => a.AssetType != AssetType.Font).OrderBy(a => a.Name).ToList()),
        new QuickAddSource(Localized.DraftPage_AssetPanel_SharedAssets, false, () => GlobalAssetSnapshot.Values.Where(a => a.AssetType != AssetType.Font).OrderBy(a => a.Name).ToList()),
    ];

    private void AttachTimelineLongPress(View target, Func<int?> trackIdOf, Func<AbsoluteLayout?> trackLayoutOf)
    {
        if (IsReadonly) return;
        var gesture = new PointerGestureRecognizer();
        Point? pressLocal = null;

        gesture.PointerPressed += (s, e) =>
        {
            _suppressTimelineTapOnce = false;
            _suppressClipTapOnce = false;
            CancelQuickAddLongPress();
            if (IsReadonly || IsClipMoving || _pendingClipPlacementFactory is not null || !EnableTimelineQuickAdd) return;
            int? trackId = trackIdOf();
            var trackLayout = trackLayoutOf();
            if (trackId is null || trackLayout is null) return;
            var pos = e.GetPosition(trackLayout);
            if (pos is null) return;

            var anchor = e.GetPosition(OverlayLayer);
            if (anchor is null && target is VisualElement ve)
            {
                var rel = GetAbsolutePosition(ve, this);
                var overlayOffset = GetAbsolutePosition(OverlayLayer, this);
                var local = e.GetPosition(target) ?? new Point(0, 0);
                anchor = new Point(rel.X + local.X - overlayOffset.X, rel.Y + local.Y - overlayOffset.Y);
            }
            if (anchor is null) return;

            pressLocal = e.GetPosition(target);
            double startX = Math.Max(0, SnapPixels(pos.Value.X));
            _quickAddPressCandidate = (trackId.Value, startX, anchor.Value);

            var timer = Dispatcher.CreateTimer();
            timer.Interval = TimeSpan.FromMilliseconds(500);
            timer.IsRepeating = false;
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                _quickAddLongPressTimer = null;
                var candidate = _quickAddPressCandidate;
                _quickAddPressCandidate = null;
                if (candidate is null) return;
                if (IsReadonly || IsClipMoving || _pendingClipPlacementFactory is not null || !EnableTimelineQuickAdd) return;
                _suppressTimelineTapOnce = true;
                _suppressClipTapOnce = true;
                ShowQuickAddMenu(candidate.Value.TrackId, candidate.Value.StartX, candidate.Value.Anchor);
            };
            _quickAddLongPressTimer = timer;
            timer.Start();
        };
        gesture.PointerMoved += (s, e) =>
        {
            if (_quickAddPressCandidate is null || pressLocal is null) return;
            var p = e.GetPosition(target);
            if (p is null) return;
            if (Math.Abs(p.Value.X - pressLocal.Value.X) > 10 || Math.Abs(p.Value.Y - pressLocal.Value.Y) > 10)
                CancelQuickAddLongPress();
        };
        gesture.PointerReleased += (s, e) => CancelQuickAddLongPress();
        gesture.PointerExited += (s, e) => CancelQuickAddLongPress();
        target.GestureRecognizers.Add(gesture);
    }

    private void CancelQuickAddLongPress()
    {
        _quickAddLongPressTimer?.Stop();
        _quickAddLongPressTimer = null;
        _quickAddPressCandidate = null;
    }

    private async void ShowQuickAddMenu(int trackId, double startX, Point anchor)
    {
        HideQuickAddMenu();
        HideDraftContextMenu();
        _quickAddTrackId = trackId;
        _quickAddStartX = startX;
        var sources = BuildQuickAddSources();
        _quickAddSource = sources[0];
        var template = GetAddClipCardTemplate();

        _quickAddAnchor = anchor;

        var tabView = new TabbedView();
        tabView.HeadersPanel.HeightRequest = QuickAddHeaderHeight;
        foreach (var source in sources)
        {
            tabView.TabItems.Add(new TabbedViewItem
            {
                Header = source.Title,
                LazyContentFactory = () => source.Content ??= BuildQuickAddTabContent(source, template)
            });
        }
        tabView.OnTabSwitched += (_, _) =>
        {
            var source = sources[tabView.SelectedIndex];
            // SelectedItem can raise this event before the lazy content is displayed.
            if (source.Content is null || !ReferenceEquals(tabView.DisplayingContent, source.Content)) return;

            bool hadError = _quickAddErrorLabel?.IsVisible == true;
            if (ReferenceEquals(_quickAddSource, source) && !hadError) return;
            _quickAddSource = source;
            if (_quickAddErrorLabel is not null) _quickAddErrorLabel.IsVisible = false;
            UpdateQuickAddLayout();
        };

        _quickAddErrorLabel = new Label
        {
            TextColor = Color.FromArgb("#FF6B6B"),
            FontSize = 12,
            IsVisible = false,
            Margin = new Thickness(4, 4, 4, 0)
        };

        var content = new Grid
        {
            RowDefinitions = new RowDefinitionCollection
            {
                new RowDefinition(GridLength.Star),
                new RowDefinition(GridLength.Auto)
            }
        };
        content.Children.Add(tabView);
        content.Children.Add(_quickAddErrorLabel);
        Grid.SetRow(_quickAddErrorLabel, 1);

        _quickAddMenu = CreateOverlayPopupShell(content, HideQuickAddMenu,
            out var scrim, out var tail);
        _quickAddScrim = scrim;
        _quickAddTail = tail;
        UpdateQuickAddLayout();

        OverlayLayer.Add(scrim);
        OverlayLayer.Add(_quickAddTail);
        OverlayLayer.Add(_quickAddMenu);

        await AnimateQuickAddExpandAsync();
    }

    private void UpdateQuickAddLayout()
    {
        if (_quickAddMenu is null || _quickAddTail is not GraphicsView tail || _quickAddSource is null) return;
        var host = GetPopupHostSize();
        if (host.Width <= 0 || host.Height <= 0) return;
        var anchor = new Point(Math.Clamp(_quickAddAnchor.X, 0, host.Width),
            Math.Clamp(_quickAddAnchor.Y, 0, host.Height));
        const double tailHeight = 12;
        const double minContentHeight = QuickAddCardHeight * 1.5;
        const double widthPadding = 18 + QuickAddCardPadding * 2;
        const double heightPadding = 14 + QuickAddCardPadding * 2 + QuickAddHeaderHeight;
        double margin = Math.Min(20, Math.Min(host.Width, host.Height) / 10);
        double width = host.Width - margin * 2;
        double above = Math.Max(0, anchor.Y - margin - tailHeight);
        double below = Math.Max(0, host.Height - margin - anchor.Y - tailHeight);
        bool showAbove = above >= below;
        double anchorSideHeight = Math.Max(above, below);
        int count = _quickAddSource.ResizeCards is null ? 0 : _quickAddSource.Items.Count;
        double height = Math.Min(host.Height - margin * 2,
            Math.Max(anchorSideHeight, heightPadding + minContentHeight));
        int fittingColumns = Math.Clamp((int)((width - widthPadding + QuickAddCardSpacing)
            / (QuickAddCardWidth + QuickAddCardSpacing)), 1, 5);
        int maxColumns = Math.Min(fittingColumns, Math.Max(1, count));
        double minPanelWidth = widthPadding + QuickAddCardWidth;
        if (fittingColumns >= 2) minPanelWidth += QuickAddCardWidth + QuickAddCardSpacing;
        int columns = 1, bestVisible = -1, bestSlots = int.MaxValue;
        double panelWidth = 0, panelHeight = 0, cardHeight = QuickAddCardHeight;

        for (int c = maxColumns; c >= 1; c--)
        {
            double w = Math.Min(width, Math.Max(minPanelWidth,
                widthPadding + c * QuickAddCardWidth + (c - 1) * QuickAddCardSpacing));
            double chrome = heightPadding;
            if (_quickAddErrorLabel is { IsVisible: true } error)
                chrome += Math.Ceiling(((IView)error).Measure(Math.Max(1, w - 18), double.PositiveInfinity).Height);

            double available = Math.Max(0, height - chrome);
            int maxRows = Math.Clamp((int)((available + QuickAddCardSpacing)
                / (QuickAddCardHeight + QuickAddCardSpacing)), 1, 5);
            int rows = Math.Clamp((int)Math.Ceiling((double)count / c), 1, maxRows);
            int slots = c * rows;
            int visible = Math.Min(count, slots);
            if (visible < bestVisible || (visible == bestVisible && slots >= bestSlots)) continue;

            columns = c;
            bestVisible = visible;
            bestSlots = slots;
            panelWidth = w;
            cardHeight = Math.Clamp(available, 1, QuickAddCardHeight);
            double contentHeight = rows * cardHeight + (rows - 1) * QuickAddCardSpacing;
            // 还有卡片没显示完时，面板底部少显示半行：让下边裁在卡片中间形成“还有内容”的提示。
            // 面板高度仍限制在锚点一侧，避免把弹框顶出可用空间后偏离长按位置。
            double peekOffset = count > slots ? cardHeight * 0.5 : 0;
            panelHeight = Math.Min(height,
                chrome + Math.Max(minContentHeight, contentHeight - peekOffset));
        }

        _quickAddSource.ResizeCards?.Invoke(columns,
            Math.Clamp((panelWidth - widthPadding - (columns - 1) * QuickAddCardSpacing) / columns,
                1, QuickAddCardWidth), cardHeight);
        PositionOverlayPopup(_quickAddMenu, tail, _quickAddScrim, anchor, panelWidth, panelHeight);
    }

    private async Task AnimateQuickAddExpandAsync()
    {
        var menu = _quickAddMenu;
        if (menu is null) return;
        await AnimateOverlayPopupExpandAsync(menu, _quickAddTail, _quickAddScrim);
    }

    private async Task AnimateOverlayPopupExpandAsync(Border menu, View? tail, BoxView? scrim)
    {
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        const double startScaleX = 0.25, startScaleY = 0.08;
        const double midScaleX = 1.05, midScaleY = 0.92;
        const double endScaleX = 1, endScaleY = 1;
        const double startOpacity = 0, endOpacity = 1;
        const double startRadius = 100, midRadius = 20, endRadius = 8;
        const uint phase1Duration = 280, phase2Duration = 160;
        const double phase2StartRatio = 0.1;

        double phase2StartTime = phase1Duration * phase2StartRatio;
        double totalDuration = Math.Max(phase1Duration, phase2StartTime + phase2Duration);

        var anim = new Animation(t =>
        {
            double elapsed = t * totalDuration;
            double p1 = Math.Clamp(elapsed / phase1Duration, 0, 1);
            double raw2 = (elapsed - phase2StartTime) / phase2Duration;
            double p2 = Math.Clamp(raw2, 0, 1);
            p1 = Easing.CubicOut.Ease(p1);
            p2 = Easing.CubicInOut.Ease(p2);
            double w2 = Math.Clamp(raw2, 0, 1);
            double w1 = 1 - w2;

            double scaleX1 = startScaleX + (midScaleX - startScaleX) * p1;
            double scaleY1 = startScaleY + (midScaleY - startScaleY) * p1;
            double scaleX2 = midScaleX + (endScaleX - midScaleX) * p2;
            double scaleY2 = midScaleY + (endScaleY - midScaleY) * p2;
            double opacity1 = startOpacity + (endOpacity - startOpacity) * p1;
            double opacity2 = startOpacity + (endOpacity - startOpacity) * p2;
            double r1 = startRadius + (midRadius - startRadius) * p1;
            double r2 = midRadius + (endRadius - midRadius) * p2;

            menu.ScaleX = scaleX1 * w1 + scaleX2 * w2;
            menu.ScaleY = scaleY1 * w1 + scaleY2 * w2;
            double opacity = opacity1 * w1 + opacity2 * w2;
            menu.Opacity = opacity;
            menu.StrokeShape = new RoundRectangle { CornerRadius = new CornerRadius(r1 * w1 + r2 * w2) };
            if (tail is not null) tail.Opacity = opacity;
            if (scrim is not null) scrim.Opacity = 0.25 * opacity;
        }, 0, 1, Easing.Linear);

        anim.Commit(menu, OverlayPopupExpandAnimationName, 16, (uint)totalDuration, finished: (_, _) => completion.TrySetResult(true));
        // AbortAnimation 不会触发 finished 回调，超时兜底避免 async 方法悬挂
        await Task.WhenAny(completion.Task, Task.Delay((int)totalDuration + 250));

        // Animation.Commit 不保证最后一帧精确到达 t=1.0，手动复位最终状态
        menu.ScaleX = endScaleX;
        menu.ScaleY = endScaleY;
        menu.Opacity = endOpacity;
        menu.StrokeShape = new RoundRectangle { CornerRadius = endRadius };
        if (tail is not null) tail.Opacity = 1;
        if (scrim is not null) scrim.Opacity = 0.25;
    }

    private void HideQuickAddMenu()
    {
        CancelQuickAddLongPress();
        if (_quickAddMenu is null && _quickAddScrim is null && _quickAddTail is null) return;
        _suppressTimelineTapOnce = false;
        _suppressClipTapOnce = false;
        _quickAddMenu?.AbortAnimation(OverlayPopupExpandAnimationName);
        foreach (var view in new View?[] { _quickAddScrim, _quickAddTail, _quickAddMenu })
        {
            if (view is null) continue;
            try { OverlayLayer.Remove(view); } catch { }
        }
        _quickAddScrim = null;
        _quickAddTail = null;
        _quickAddMenu = null;
        _quickAddErrorLabel = null;
        _quickAddSource = null;
        if (popupShowingDirection == "none" && _draftContextMenu is null)
        {
            HideOverlayLayer();
        }
    }

    private View BuildQuickAddTabContent(QuickAddSource source, DataTemplate? template)
    {
        var items = source.Items;
        if (items.Count == 0 || template is null)
        {
            return new ScrollView
            {
                Content = new Label
                {
                    Text = items.Count == 0 ? "没有可添加的素材。" : "无法加载素材卡片模板。",
                    FontSize = 12,
                    Opacity = 0.7,
                    Margin = new Thickness(8)
                }
            };
        }

        var rows = new VerticalStackLayout
        {
            Spacing = QuickAddCardSpacing,
            Padding = new Thickness(QuickAddCardPadding),
            HorizontalOptions = LayoutOptions.Start
        };
        var scroll = new ScrollView
        {
            Content = rows,
            VerticalScrollBarVisibility = ScrollBarVisibility.Default
        };
        var cards = items.Select(a => BuildQuickAddCard(template, a, source.Project)).ToList();
        (int Columns, double Width, double Height) size = default;
        source.ResizeCards = (columns, width, height) =>
        {
            if (size == (columns, width, height)) return;
            if (size.Columns != columns)
            {
                foreach (HorizontalStackLayout row in rows.Children)
                    row.Children.Clear();
                rows.Children.Clear();
                for (int i = 0; i < cards.Count; i += columns)
                {
                    var row = new HorizontalStackLayout { Spacing = QuickAddCardSpacing };
                    for (int j = i; j < Math.Min(i + columns, cards.Count); j++)
                        row.Children.Add(cards[j]);
                    rows.Children.Add(row);
                }
            }
            foreach (var card in cards)
            {
                card.WidthRequest = width;
                card.HeightRequest = height;
            }
            size = (columns, width, height);
        };
        return scroll;
    }

    private View BuildQuickAddCard(DataTemplate template, AssetItem asset, bool project)
    {
        var card = (View)template.CreateContent();
        card.BindingContext = BuildQuickAddCardViewModel(asset, project);
        return card;
    }

    private DataTemplate? GetAddClipCardTemplate() =>
        AddClipView is not null
        && AddClipView.Resources.TryGetValue("AssetCardTemplate", out var value)
        && value is DataTemplate template
            ? template
            : null;

    private AssetCardItemViewModel BuildQuickAddCardViewModel(AssetItem asset, bool project)
    {
        var addClipViewModel = AddClipView?.MainTabView.BindingContext as ProjectAddClipViewModel;
        var reference = (project ? addClipViewModel?.LocalAssets : addClipViewModel?.SharedAssets)
            ?.FirstOrDefault(a => a.Id == asset.AssetId && a.RemoteSource is null);

        // 复制一份卡片 ViewModel：沿用添加面板卡片的描边颜色等外观信息，
        // 仅把“添加”命令替换为放置到长按位置。
        return new AssetCardItemViewModel(addClipViewModel!)
        {
            Id = reference?.Id ?? asset.AssetId ?? string.Empty,
            Name = reference?.Name ?? asset.Name,
            Type = reference?.Type ?? asset.AssetType.ToString(),
            DurationDisplay = reference?.DurationDisplay ?? asset.DurationDisplay,
            SourcePath = reference?.SourcePath ?? asset.Path ?? string.Empty,
            ThumbPath = reference?.ThumbPath ?? asset.ThumbnailPath,
            OriginalAsset = reference?.OriginalAsset ?? asset,
            IsRemote = reference?.IsRemote ?? false,
            ServerId = reference?.ServerId,
            ServerName = reference?.ServerName,
            ServerUrl = reference?.ServerUrl,
            BackgroundBrush = reference?.BackgroundBrush ?? ClipElementUI.DetermineAssetColor(asset.AssetType),
            AddAssetClipCommand = new Command(async () => await PlaceAssetAtQuickAddPoint(asset, project))
        };
    }

    private async Task PlaceAssetAtQuickAddPoint(AssetItem asset, bool project)
    {
        ArgumentNullException.ThrowIfNull(asset, nameof(asset));
        if (_quickAddMenu is null) return;
        if (IsReadonly)
        {
            ShowQuickAddError("Readonly mode.");
            return;
        }

        int trackId = _quickAddTrackId;
        double startX = _quickAddStartX;
        if (!Tracks.ContainsKey(trackId))
        {
            ShowQuickAddError(Localized.DraftPage_AddClipView_QuickPanel_NoTargetTrack);
            return;
        }

        try
        {
            var menu = _quickAddMenu;
            asset = await PrepareAssetForUseAsync(asset, project,
                localRead: asset.GetClipMode() is ClipMode.SubtitleClip or ClipMode.VectorComponentClip, transferOwner: this);
            if (!ReferenceEquals(menu, _quickAddMenu)) return;
            var clip = CreateFromAsset(asset, trackId, startX, InternalPluginBase.InternalPluginBaseID);
            var newRange = GetClipFrameRange(clip);
            bool overlap = Clips.Values
                .Where(c => c.Id != clip.Id && c.origTrack == trackId && c.SubLayerIndex == clip.SubLayerIndex
                    && ShouldParticipateInTimelineLayout(c))
                .Select(GetClipFrameRange)
                .Any(r => r.Duration > 0 && newRange.Duration > 0
                    && (ulong)r.Start < (ulong)newRange.Start + newRange.Duration
                    && (ulong)newRange.Start < (ulong)r.Start + r.Duration);
            if (overlap)
            {
                ShowQuickAddError(Localized.DraftPage_AddClipView_QuickPanel_NoSpace);
                return;
            }

            clip.TimelineStartFrame = newRange.Start;
            RegisterClip(clip, false);
            AddAClip(clip, true);
            StartPerClipThumbGeneration(clip);

            string clipName = GetClipNameForChangeReason(clip, clip.Id.ToString());
            OnClipChanged?.Invoke(this, new ClipUpdateEventArgs
            {
                SourceId = clip.Id,
                SourceName = clipName,
                Reason = ClipUpdateReason.ClipAdded,
                DetailInfo = ClipUpdateEventArgs.BuildChangeReason(
                    ClipUpdateReason.ClipAdded,
                    clipName,
                    $"Placed at track {trackId}, x={Math.Round(startX, 2)}")
            });

            SetStatusText(Localized.DraftPage_AddClipView_ClickToPlace_Done(clip.DisplayName));
            _ = RefreshSelectionUiAsync();
            HideQuickAddMenu();
        }
        catch (AssetTransferCanceledException) { }
        catch (Exception ex)
        {
            Log(ex, "PlaceAssetAtQuickAddPoint", this);
            ShowQuickAddError(Localized._ExceptionTemplate(ex));
        }
    }

    private void ShowQuickAddError(string message)
    {
        if (_quickAddErrorLabel is null) return;
        _quickAddErrorLabel.Text = message;
        _quickAddErrorLabel.IsVisible = true;
        UpdateQuickAddLayout();
    }

    #endregion

    #region draft context menu

    private sealed record DraftContextMenuAction(
        string Text,
        string Glyph,
        Func<Task> ExecuteAsync,
        bool IsEnabled = true,
        bool IsDestructive = false,
        bool StartsGroup = false);

    private void ContextTrackTapGesture_Tapped(View track, int trackId, TappedEventArgs e)
    {
        if (IsClipMoving || _pendingClipPlacementFactory is not null) return;
        if (GetOverlayAnchor(e, track) is not Point anchor) return;
        double startX = e.GetPosition(track) is Point position
            ? Math.Max(0, SnapPixels(position.X))
            : FrameToPixel((uint)CurrentFrame);
        ShowDraftContextMenu(null, trackId, startX, anchor);
    }

    private async Task SelectContextClipAsync(ClipElementUI clip)
    {
        if (_selectedClipIds.Contains(clip.Id)) return;
        if (!MultiSelectEnabled) ClearSelectionInternal();
        AddClipToSelection(clip);
        OnPropertyChanged(nameof(_ShouldShowClipMoveControlInCenterInfoBar));
        OnPropertyChanged(nameof(_ShouldShowCenterCompactControlGrid));
        await RefreshSelectionUiAsync();
    }

    private Point? GetOverlayAnchor(TappedEventArgs e, VisualElement target)
    {
        if (e.GetPosition(OverlayLayer) is Point overlayPosition) return overlayPosition;
        if (e.GetPosition(target) is not Point local) return null;
        var targetOffset = GetAbsolutePosition(target, this);
        var overlayOffset = GetAbsolutePosition(OverlayLayer, this);
        return new Point(targetOffset.X + local.X - overlayOffset.X,
            targetOffset.Y + local.Y - overlayOffset.Y);
    }

    private async void ShowDraftContextMenu(
        ClipElementUI? clip,
        int? trackId,
        double startX,
        Point anchor)
    {
        HideQuickAddMenu();
        HideDraftContextMenu();
        _draftContextMenuAnchor = anchor;

        var selectedClips = _selectedClipIds
            .Select(id => Clips.TryGetValue(id, out var selected) ? selected : null)
            .Where(selected => selected is not null)
            .Cast<IClipElementUI>()
            .ToList();
        var context = new DraftContextMenuContext(
            clip is null ? DraftContextMenuTargetKind.Track : DraftContextMenuTargetKind.Clip,
            clip,
            trackId,
            Math.Max(0, startX),
            EditPixelToFrame(Math.Max(0, startX)),
            IsReadonly,
            selectedClips);
        var actions = BuildDraftContextMenuActions(context, startX, anchor);
        var colors = GetPopupColors();
        var content = new VerticalStackLayout
        {
            Spacing = 0,
            Padding = new Thickness(4, 2)
        };
        //content.Add(new Label
        //{
        //    Text = clip?.DisplayName ?? Localized.DraftPage_ContextMenu_Edit,
        //    FontSize = 13,
        //    FontAttributes = FontAttributes.Bold,
        //    Margin = new Thickness(8, 4, 8, 6),
        //    HeightRequest = 30,
        //    VerticalTextAlignment = TextAlignment.Center,
        //    LineBreakMode = LineBreakMode.TailTruncation,
        //    MaxLines = 1
        //});

        int groupBreakCount = 0;
        foreach (var action in actions)
        {
            if (action.StartsGroup && content.Children.Count > 1)
            {
                content.Add(new BoxView
                {
                    HeightRequest = 1,
                    Margin = new Thickness(8, 3),
                    Color = colors.Border,
                    Opacity = 0.55
                });
                groupBreakCount++;
            }
            content.Add(BuildDraftContextMenuActionRow(action));
        }

        _draftContextMenuNaturalHeight = 20 + 44 + actions.Count * 40 + groupBreakCount * 7;
        _draftContextMenu = CreateOverlayPopupShell(
            new ScrollView
            {
                Content = content,
                VerticalScrollBarVisibility = ScrollBarVisibility.Default
            },
            HideDraftContextMenu,
            out var scrim,
            out var tail);
        if (CurrentForm == DraftPageForm.Mobile)
        {
            await ShowAPopup(_draftContextMenu, mode: "bottom", disableScrollWrapping: true);
        }
        else
        {
            _draftContextMenuScrim = scrim;
            _draftContextMenuTail = tail;
            UpdateDraftContextMenuLayout();
            OverlayLayer.Add(scrim);
            OverlayLayer.Add(tail);
            OverlayLayer.Add(_draftContextMenu);
            LogDiagnostic($"Open draft context menu: target={context.TargetKind}, track={trackId}, clip={clip?.Id}.");
            await AnimateOverlayPopupExpandAsync(_draftContextMenu, tail, scrim);
        }
    }

    private List<DraftContextMenuAction> BuildDraftContextMenuActions(
        DraftContextMenuContext context,
        double startX,
        Point anchor)
    {
        var targetClip = context.Clip as ClipElementUI ?? SelectedClip;
        bool hasSelection = targetClip is not null || SelectedAnyClip;
        bool canEdit = !context.IsReadOnly;
        bool canEditTarget = targetClip is null || CanSessionEditClip(targetClip.Id);
        bool canEditSelection = _selectedClipIds.Count > 0 ? _selectedClipIds.All(CanSessionEditClip) : canEditTarget;
        var actions = new List<DraftContextMenuAction>
        {
            new(Localized.DraftPage_ContextMenu_Annotation, "\ue266",
                () => AddAnnotationAsync(context.Frame, context.TrackId ?? targetClip?.origTrack ?? 0, targetClip),
                canEdit),
            new(Localized.DraftPage_MenuBar_Edit_Add, "\ue145", () =>
            {
                if (context.TrackId is not int trackId) return Task.CompletedTask;
                ShowQuickAddMenu(trackId, Math.Max(0, startX), anchor);
                return Task.CompletedTask;
            }, context.TrackId is not null && canEdit),
            new(Localized.DraftPage_ContextMenu_Edit, "\ue8b8",
                () => targetClip is null ? Task.CompletedTask
                    : ShowAPopup(clip: targetClip, border: targetClip.Clip),
                targetClip is not null, StartsGroup: true),
            new(Localized.DraftPage_MenuBar_Edit_Copy, "\ue14d", () =>
            {
                CaptureSelectionToClipboard(false);
                return Task.CompletedTask;
            }, hasSelection),
            new(Localized.DraftPage_MenuBar_Edit_Cut, "\ue14e", CutSelectionAsync,
                hasSelection && canEdit && canEditSelection),
            new(Localized.DraftPage_MenuBar_Edit_Paste, "\ue14f", PasteClipboardAsync,
                _timelineClipboard.Count > 0 && canEdit),
            new(Localized.DraftPage_MenuBar_Edit_Duplicate, "\ue14d", DuplicateSelectionAsync,
                hasSelection && canEdit),
            new(Localized.DraftPage_CenterMenuBar_Spilt, "\ue14e", () =>
            {
                Split_Clicked(this, EventArgs.Empty);
                return Task.CompletedTask;
            }, hasSelection && canEdit && canEditSelection)
        };

        if (targetClip is not null && RequiresLockToEditClip(targetClip.Id))
        {
            actions.Add(new(Localized.DraftPage_ClipLock_AcquireButton, "\ue897",
                () => AcquireClipLockAsync(targetClip), true, StartsGroup: true));
        }
        else if (targetClip is not null && IsClipLockedByCurrentSession(targetClip.Id))
        {
            actions.Add(new(Localized.DraftPage_ClipLock_ReleaseButton, "\ue898",
                () => ReleaseClipLockAsync(targetClip), true, StartsGroup: true));
        }

        if (targetClip is { ClipType: ClipMode.ProjectReferenceClip } projectReference)
        {
            actions.Add(new(Localized.ProjectReference_Ungroup, string.Empty,
                async () => await UngroupProjectReferenceAsync(projectReference),
                canEdit && canEditTarget, StartsGroup: true));
            if (ProjectReference.Read(projectReference.ExtraData)?.Mode == ProjectReferenceMode.Linked)
            {
                actions.Add(new(Localized.ProjectReference_Refresh, string.Empty,
                    async () => await RefreshProjectReferenceAsync(projectReference), canEdit && canEditTarget));
            }
        }

        actions.Add(new(Localized.DraftPage_ContextMenu_Delete, "\ue14a",
            () =>
            {
                DeleteAClip();
                return Task.CompletedTask;
            }, hasSelection && canEdit && canEditSelection, IsDestructive: true, StartsGroup: true));

        if (SettingsManager.IsBoolSettingTrue("DeveloperMode"))
        {
            actions.Add(new("Show JSON", string.Empty, () =>
            {
                if (targetClip is null) return Task.CompletedTask;
                var editor = new Editor
                {
                    IsReadOnly = false,
                    Text = JsonSerializer.Serialize(targetClip, savingOpts),
                };
                MainMultiWindowView.AddWindow(new MultiWindowItem { Content = editor });
                return Task.CompletedTask;
            }, targetClip is not null, StartsGroup: true));
        }

        bool firstPluginAction = true;
        foreach (var plugin in PluginManager.LoadedPlugins.Values.OfType<IApplicationPluginBase>())
        {
            try
            {
                foreach (var item in plugin.GetContextMenuActions(this, context) ?? [])
                {
                    if (string.IsNullOrWhiteSpace(item.Text) || item.ExecuteAsync is null) continue;
                    actions.Add(new(item.Text, item.Glyph, () => item.ExecuteAsync(context),
                        item.IsEnabled, item.IsDestructive, firstPluginAction || item.StartsGroup));
                    firstPluginAction = false;
                }
            }
            catch (Exception ex)
            {
                Log(ex, $"plugin {plugin.Name} draft context menu", this);
            }
        }

        return actions;
    }

    private View BuildDraftContextMenuActionRow(DraftContextMenuAction action)
    {
        var icon = new Label
        {
            Text = action.Glyph,
            FontFamily = MaterialIconFontFamily,
            FontSize = 18,
            WidthRequest = 24,
            HorizontalTextAlignment = TextAlignment.Center,
            VerticalTextAlignment = TextAlignment.Center,
            IsVisible = !string.IsNullOrWhiteSpace(action.Glyph)
        };
        var text = new Label
        {
            Text = action.Text,
            FontSize = 13,
            VerticalTextAlignment = TextAlignment.Center,
            LineBreakMode = LineBreakMode.TailTruncation,
            MaxLines = 1
        };
        if (action.IsDestructive)
        {
            icon.SetAppThemeColor(Label.TextColorProperty, Color.FromArgb("#D92D20"), Color.FromArgb("#FF8A80"));
            text.SetAppThemeColor(Label.TextColorProperty, Color.FromArgb("#D92D20"), Color.FromArgb("#FF8A80"));
        }
        else
        {
            icon.SetAppThemeColor(Label.TextColorProperty, Color.FromArgb("#3B3B3B"), Colors.White);
            text.SetAppThemeColor(Label.TextColorProperty, Color.FromArgb("#202020"), Colors.White);
        }

        var grid = new Grid
        {
            ColumnDefinitions =
            {
                new ColumnDefinition(new GridLength(28)),
                new ColumnDefinition(GridLength.Star)
            }
        };
        grid.Add(icon);
        grid.Add(text);
        Grid.SetColumn(text, 1);

        var row = new Border
        {
            Content = grid,
            HeightRequest = 40,
            Padding = new Thickness(8, 0),
            BackgroundColor = Colors.Transparent,
            StrokeThickness = 0,
            StrokeShape = new RoundRectangle { CornerRadius = 6 },
            Opacity = action.IsEnabled ? 1 : 0.38,
            InputTransparent = !action.IsEnabled
        };
        if (!action.IsEnabled) return row;

        Color hoverColor = Application.Current?.RequestedTheme == AppTheme.Dark
            ? Color.FromArgb("#24FFFFFF")
            : Color.FromArgb("#10000000");
        var hover = new PointerGestureRecognizer();
        hover.PointerEntered += (_, _) =>
        {
            row.BackgroundColor = hoverColor;
            PointerCursorHelper.SetCursor(row, PointerCursorKind.Hand);
        };
        hover.PointerExited += (_, _) =>
        {
            row.BackgroundColor = Colors.Transparent;
            PointerCursorHelper.SetCursor(row, null);
        };
        row.GestureRecognizers.Add(hover);

        var tap = new TapGestureRecognizer();
        tap.Tapped += async (_, _) =>
        {
            HideDraftContextMenu();
            try
            {
                await action.ExecuteAsync();
            }
            catch (Exception ex)
            {
                Log(ex, $"draft context menu action {action.Text}", this);
                SetStateFail(Localized._ExceptionTemplate(ex));
            }
        };
        row.GestureRecognizers.Add(tap);
        return row;
    }

    private void UpdateDraftContextMenuLayout()
    {
        if (_draftContextMenu is null || _draftContextMenuTail is null) return;
        var host = GetPopupHostSize();
        double margin = Math.Min(20, Math.Min(host.Width, host.Height) / 10);
        double width = Math.Min(DraftContextMenuWidth, Math.Max(1, host.Width - margin * 2));
        double height = Math.Min(Math.Min(DraftContextMenuMaxHeight, _draftContextMenuNaturalHeight),
            Math.Max(1, host.Height - margin * 2));
        PositionOverlayPopup(_draftContextMenu, _draftContextMenuTail, _draftContextMenuScrim,
            _draftContextMenuAnchor, width, height);
    }

    private void HideDraftContextMenu()
    {
        if (_draftContextMenu is null && _draftContextMenuScrim is null && _draftContextMenuTail is null) return;
        _draftContextMenu?.AbortAnimation(OverlayPopupExpandAnimationName);
        foreach (var view in new View?[] { _draftContextMenuScrim, _draftContextMenuTail, _draftContextMenu })
        {
            if (view is null) continue;
            try { OverlayLayer.Remove(view); } catch { }
        }
        _draftContextMenuScrim = null;
        _draftContextMenuTail = null;
        _draftContextMenu = null;
        _draftContextMenuNaturalHeight = 0;
        if (popupShowingDirection == "none" && _quickAddMenu is null)
        {
            HideOverlayLayer();
        }
    }

    #endregion

    #region popup
    private static (Color Background, Color Border) GetPopupColors()
    {
        var resources = Application.Current?.Resources;
        bool dark = Application.Current?.RequestedTheme == AppTheme.Dark;

        Color Get(string key, string fallbackKey)
        {
            if (resources?.TryGetValue(key, out var value) == true && value is Color color) return color;
            if (resources?.TryGetValue(fallbackKey, out value) == true && value is Color fallback) return fallback;
            return Colors.Transparent;
        }

        return dark
            ? (Get("PopupBackgroundColorDark", "Gray900"), Get("PopupBorderColorDark", "Gray600"))
            : (Get("PopupBackgroundColorLight", "White"), Get("PopupBorderColorLight", "Gray200"));
    }

    private async Task ShowCommunityToolkitPopup(CommunityToolkit.Maui.Views.Popup popup)
    {
        try
        {
            var colors = GetPopupColors();
            popup.BackgroundColor = colors.Background;
            await CommunityToolkit.Maui.Extensions.PopupExtensions.ShowPopupAsync(Navigation, popup, new CommunityToolkit.Maui.PopupOptions
            {
                CanBeDismissedByTappingOutsideOfPopup = popup.CanBeDismissedByTappingOutsideOfPopup,
                Shape = new RoundRectangle
                {
                    CornerRadius = 8,
                    BackgroundColor = colors.Background,
                    Stroke = colors.Border,
                    StrokeThickness = 1
                }
            });
        }
        catch (Exception ex)
        {
            Log(ex, "ShowCommunityToolkitPopup", this);
        }
    }

    public async Task ShowAPopup(View? content = null, View? border = null, ClipElementUI? clip = null, string mode = "bottom", bool disableScrollWrapping = false, double? dialogHeight = null, double? dialogWidth = null)
    {
        if (_mobileWindowModals.Count > 0)
        {
            await CloseAllMobileWindowModalsAsync();
        }
        HideDraftContextMenu();
        content ??= (border != null && clip != null) ? await BuildPropertyPanelOrLockPlaceholderAsync(clip) : new Label { Text = $"No content to show. This SHOULD is a bug, please feedback.\r\n{Environment.StackTrace.Split(Environment.NewLine).Skip(1).Aggregate((a, b) => $"{a}{Environment.NewLine}{b}")}" };
        disableScrollWrapping |= clip?.ClipType == ClipMode.VideoClip || clip?.ClipType == ClipMode.PhotoClip;

        OverlayLayer.IsVisible = true;
        OverlayLayer.InputTransparent = false;
        var popupHostSize = GetPopupHostSize();

        try
        {
            switch (mode)
            {
                case "dialog":
                    await ShowACenteredPopup(dialogHeight ?? popupHostSize.Height / 1.5, dialogWidth ?? popupHostSize.Width / 2, content, disableScrollWrapping);
                    break;
                default:
                    await ShowAFullscreenPopupInBottom(popupHostSize.Height / 1.2, content, disableScrollWrapping);
                    break;
            }
        }
        catch (Exception ex)
        {
            Log(ex, "ShowAPopup", clip);
            throw;
        }


    }


    private void ReAdjustPopupForWindowSize()
    {
        if (popupShowingDirection == "none") return;

        var size = GetPopupHostSize();
        if (size.Width <= 0 || size.Height <= 0) return;

        try
        {
            switch (popupShowingDirection)
            {
                case "bottom":
                    if (UseCommunityToolkitPopupInsteadOfOverlayLayer) return;
                    if (_popupHeightRatio > 0)
                    {
                        double newHeight = Math.Min(size.Height * _popupHeightRatio, size.Height - 20);
                        if (newHeight < 120) newHeight = 120;
                        Popup.WidthRequest = size.Width - 40;
                        Popup.HeightRequest = newHeight;
                        Popup.TranslationX = 15;
                        Popup.TranslationY = size.Height - newHeight;
                    }
                    break;
                case "dialog":
                    if (_popupHeightRatio > 0 && _popupWidthRatio > 0)
                    {
                        ApplyDialogPopupSize(size.Width * _popupWidthRatio, size.Height * _popupHeightRatio, size);
                    }
                    break;
            }
        }
        catch { }
    }

    private bool _unauthorizedRpcWarningLayoutHooked;
    private bool _updatingUnauthorizedRpcWarningLayout;
    private double _unauthorizedRpcWarningFullWidth;

    internal void ApplyUnauthorizedRpcWarning()
    {
        var enabled = AllowUnauthorizedRpcStaticIdPipe;
        UnauthorizedRpcWarningBadge.IsVisible = enabled;
        if (!enabled) return;
        if (!_unauthorizedRpcWarningLayoutHooked)
        {
            _unauthorizedRpcWarningLayoutHooked = true;
            BottomStatusBarHost.SizeChanged += (_, _) => UpdateUnauthorizedRpcWarningBadgeLayout();
            UnauthorizedRpcWarningBadge.SizeChanged += (_, _) => UpdateUnauthorizedRpcWarningBadgeLayout();
            StatusLabel.SizeChanged += (_, _) => UpdateUnauthorizedRpcWarningBadgeLayout();
            AlternativeStatusLabel.SizeChanged += (_, _) => UpdateUnauthorizedRpcWarningBadgeLayout();
        }
        UpdateUnauthorizedRpcWarningBadgeLayout();
        OverlayLayer.IsVisible = true;
        OverlayLayer.InputTransparent = true;
    }

    private void UpdateUnauthorizedRpcWarningBadgeLayout()
    {
        if (_updatingUnauthorizedRpcWarningLayout) return;
        if (!UnauthorizedRpcWarningBadge.IsVisible) return;

        _updatingUnauthorizedRpcWarningLayout = true;
        try
        {
            var textLabel = UnauthorizedRpcWarningTextLabel;
            // 文本可见时记录徽标的完整宽度，作为展示文本所需的最小横向空间
            if (textLabel.IsVisible && UnauthorizedRpcWarningBadge.Width > 0)
            {
                _unauthorizedRpcWarningFullWidth = UnauthorizedRpcWarningBadge.Width;
            }
            if (_unauthorizedRpcWarningFullWidth <= 0) return;

            double available = GetUnauthorizedRpcWarningAvailableWidth();
            if (available <= 0) return;

            bool showText = _unauthorizedRpcWarningFullWidth <= available;
            if (textLabel.IsVisible != showText)
            {
                textLabel.IsVisible = showText;
                // 仅保留标志时切换为“⚠️🔓”，并去掉图标右侧与文本的间距，保证标志视觉居中
                UnauthorizedRpcWarningIconLabel.Text = showText ? "⚠" : "⚠️🔓";
                UnauthorizedRpcWarningIconLabel.Margin = showText ? new Thickness(0, -1, 4, 0) : new Thickness(0, -1, 0, 0);
            }
        }
        finally
        {
            _updatingUnauthorizedRpcWarningLayout = false;
        }
    }

    private double GetUnauthorizedRpcWarningAvailableWidth()
    {
        if (BottomStatusBarHost.Width <= 0) return 0;
        if (StatusLabel.Parent is not VisualElement leftStack) return 0;
        if (AlternativeStatusLabel.Parent is not VisualElement rightStack) return 0;

        double leftEdge = GetAbsolutePosition(leftStack, BottomStatusBarHost).X + leftStack.Width;
        double rightEdge = GetAbsolutePosition(rightStack, BottomStatusBarHost).X;
        return rightEdge - leftEdge;
    }

    private void HideOverlayLayer()
    {
        OverlayLayer.InputTransparent = true;
        // 未授权静态 RPC 管道模式下保持 OverlayLayer 可见，确保警告标识一直显示
        if (!UnauthorizedRpcWarningBadge.IsVisible) OverlayLayer.IsVisible = false;
    }

    private Size GetPopupHostSize()
    {
        // 不能优先使用 OverlayLayer.Width/Height：窗口缩放时 OverlayLayer 通常是隐藏的，
        // 它缓存的是上一次显示时的旧尺寸（小窗口下会让弹框定位/钳制到大窗口的坐标而严重偏移）。
        // 这里改用当前页面尺寸减去 OverlayLayer 相对页面的偏移，始终得到最新的宿主区域。
        double pageWidth = Width > 0 ? Width : WindowSize.Width;
        double pageHeight = Height > 0 ? Height : WindowSize.Height;
        var origin = GetAbsolutePosition(OverlayLayer, this);
        double width = pageWidth - origin.X;
        double height = pageHeight - origin.Y;
        if (width > 0 && height > 0) return new Size(width, height);

        return new(
            OverlayLayer.Width > 0 ? OverlayLayer.Width : pageWidth,
            OverlayLayer.Height > 0 ? OverlayLayer.Height : pageHeight);
    }

    public async Task HidePopup(bool force = false)
    {
        var hadOverlayPopup = popupShowingDirection != "none" || _currentCommunityToolkitPopup is not null || OverlayLayer.IsVisible;
        await HideOverlayPopupAsync(force);
        if (force)
        {
            await CloseAllMobileWindowModalsAsync();
        }
        else if (!hadOverlayPopup && _mobileWindowModals.Count > 0)
        {
            await CloseTopMobileWindowModalAsync();
        }
    }

    private async Task HideOverlayPopupAsync(bool force = false)
    {
        if (!force && !IsPopupClosableByTapBackground) return;
        HideDraftContextMenu();
        if (UseCommunityToolkitPopupInsteadOfOverlayLayer)
        {
            try
            {
                await Navigation.ClosePopupAsync();
            }
            catch (PopupNotFoundException) { }
            catch (Exception) { throw; }
            _currentCommunityToolkitPopup = null;
            HideOverlayLayer();
        }
        else
        {
            OverlayLayer.InputTransparent = true;
            await HideFullscreenPopup();

            HideOverlayLayer();
        }

        popupShowingDirection = "none";
        _popupHeightRatio = 0;
        _popupWidthRatio = 0;
        _popupResizeLayer = null;
        OverlayLayer.BackgroundColor = Colors.Transparent;
    }

    private async Task ShowAFullscreenPopupInBottom(double height, View content, bool disableScrollWrapping = false)
    {
        popupShowingDirection = "bottom";
        var colors = GetPopupColors();

        OverlayLayer.IsVisible = true;
        OverlayLayer.InputTransparent = false;
        OverlayLayer.BackgroundColor = Colors.Transparent;

        var size = GetPopupHostSize();
        _popupHeightRatio = size.Height > 0 ? height / size.Height : 0;
        _popupWidthRatio = 0;

        Popup = new Border
        {
            WidthRequest = size.Width - 40,
            HeightRequest = height,
            TranslationX = 15,
            TranslationY = size.Height + 10,
            BackgroundColor = colors.Background,
            Stroke = colors.Border,

            StrokeShape = new RoundRectangle
            {
                CornerRadius = 8,
                StrokeThickness = 1
            },
            Padding = 12,
            Content = content,
            Opacity = 1.0
        };
        if (UseCommunityToolkitPopupInsteadOfOverlayLayer)
        {
            // 使用 CommunityToolkit Popup
            View popupContentView = disableScrollWrapping
                ? content
                : new ScrollView
                {
                    Content = content
                };

            popupContentView.WidthRequest = size.Width - 40;
            popupContentView.HeightRequest = height;

            _currentCommunityToolkitPopup = new CommunityToolkit.Maui.Views.Popup
            {
                Content = popupContentView,
                CanBeDismissedByTappingOutsideOfPopup = IsPopupClosableByTapBackground,
                VerticalOptions = LayoutOptions.End
            };

            await ShowCommunityToolkitPopup(_currentCommunityToolkitPopup);
        }
        else
        {
            try
            {
                OverlayLayer.InputTransparent = false;
                Popup.GestureRecognizers.Add(nopGesture);
                OverlayLayer.Add(Popup);
            }
            catch (Exception ex)
            {
                Log(ex, "Show popup", this);
                await DisplayAlertAsync(Localized._Error, "Cannot show a popup.", Localized._OK);
            }

            var targetY = height;
            try
            {
                await Task.WhenAll(Popup.TranslateToAsync(Popup.TranslationX, size.Height - targetY, 300, Easing.SinOut), AnimatePopupScrimAsync(300));
            }
            catch { }
        }
    }

    public async Task ShowACenteredPopup(double desiredHeight, double desiredWidth, View content, bool disableScrollWrapping = false)
    {
        popupShowingDirection = "dialog";
        var colors = GetPopupColors();

        OverlayLayer.IsVisible = true;
        OverlayLayer.InputTransparent = false;
        OverlayLayer.BackgroundColor = Colors.Transparent;


        var size = GetPopupHostSize();
        if (size.Width <= 0 || size.Height <= 0) size = new Size(this.Width, this.Height);
        if (size.Width <= 0 || size.Height <= 0) size = WindowSize;

        if (double.IsNaN(size.Width) || size.Width <= 0) size.Width = this.Width;
        if (double.IsNaN(size.Height) || size.Height <= 0) size.Height = this.Height;
        if (double.IsNaN(size.Width) || size.Width <= 0) size.Width = 1000;
        if (double.IsNaN(size.Height) || size.Height <= 0) size.Height = 800;

        const double minimumMargin = 50;
        double maxPopupWidth = Math.Max(0, size.Width - minimumMargin * 2);
        double maxPopupHeight = Math.Max(0, size.Height - minimumMargin * 2);
        double popupWidth = Math.Min(desiredWidth, maxPopupWidth);
        double popupHeight = Math.Min(desiredHeight, maxPopupHeight);
        View popupContent = UseCommunityToolkitPopupInsteadOfOverlayLayer && !disableScrollWrapping
            ? new ScrollView { Content = content }
            : content;
        bool useToolkitPopup = UseCommunityToolkitPopupInsteadOfOverlayLayer;
        _popupHeightRatio = size.Height > 0 ? popupHeight / size.Height : 0;
        _popupWidthRatio = size.Width > 0 ? popupWidth / size.Width : 0;

        try
        {
            if (_popupResizeLayer is not null)
                OverlayLayer.Remove(_popupResizeLayer);
        }
        catch { }

        Popup = new Border
        {
            BackgroundColor = colors.Background,
            Stroke = colors.Border,
            StrokeShape = new RoundRectangle
            {
                CornerRadius = 8,
                StrokeThickness = 1
            },
            Padding = useToolkitPopup ? 0 : 12,
            Shadow = new Shadow
            {
                Radius = 0,
                Brush = Colors.Transparent
            },
            Content = useToolkitPopup ? null : popupContent,
            HorizontalOptions = LayoutOptions.Fill,
            VerticalOptions = LayoutOptions.Fill
        };
        var popupResizeLayer = CreatePopupResizeLayer(
            popupContent, Popup, popupWidth, popupHeight, maxPopupWidth, maxPopupHeight, useToolkitPopup);
        _popupResizeLayer = popupResizeLayer;
        if (!useToolkitPopup)
        {
            popupResizeLayer.TranslationX = (size.Width - popupWidth) / 2.0;
            popupResizeLayer.TranslationY = size.Height + 10;
        }

        if (UseCommunityToolkitPopupInsteadOfOverlayLayer)
        {
            _currentCommunityToolkitPopup = new CommunityToolkit.Maui.Views.Popup
            {
                Content = popupResizeLayer,
                CanBeDismissedByTappingOutsideOfPopup = IsPopupClosableByTapBackground,
                HorizontalOptions = LayoutOptions.Center,
                VerticalOptions = LayoutOptions.Center
            };

            await ShowCommunityToolkitPopup(_currentCommunityToolkitPopup);
        }
        else
        {
            try
            {
                OverlayLayer.InputTransparent = false;
                popupResizeLayer.GestureRecognizers.Add(nopGesture);
                OverlayLayer.Add(popupResizeLayer);
            }
            catch (Exception ex)
            {
                Log(ex, "Show popup", this);
                await DisplayAlertAsync(Localized._Error, "Cannot show a popup.", Localized._OK);
            }

            const uint entranceMs = 220u;
            try
            {
                var entranceAnimations = new List<Task>
                {
                    popupResizeLayer.FadeToAsync(1.0, entranceMs, Easing.CubicOut),
                    popupResizeLayer.ScaleToAsync(1, entranceMs, Easing.CubicOut),
                    popupResizeLayer.TranslateToAsync(
                        (size.Width - popupWidth) / 2.0, (size.Height - popupHeight) / 2.0, entranceMs, Easing.CubicOut),
                    AnimatePopupScrimAsync(entranceMs)
                };
                await Task.WhenAll(entranceAnimations);
            }
            catch
            {
                try
                {
                    popupResizeLayer.Opacity = 1.0;
                    popupResizeLayer.Scale = 1;
                    popupResizeLayer.TranslationX = (size.Width - popupWidth) / 2.0;
                    popupResizeLayer.TranslationY = (size.Height - popupHeight) / 2.0;
                    OverlayLayer.BackgroundColor = Color.FromArgb("#55000000");
                }
                catch { }
            }

        }
    }

    private Grid CreatePopupResizeLayer(
        View content, Border popupBorder, double width, double height,
        double maxWidth, double maxHeight, bool useToolkitPopup)
    {
        const double handleSize = 12;
        var grid = new Grid
        {
            WidthRequest = width,
            HeightRequest = height,
            MaximumWidthRequest = maxWidth,
            MaximumHeightRequest = maxHeight,
            Opacity = useToolkitPopup ? 1 : 0,
            Scale = useToolkitPopup ? 1 : 0.97,
            CascadeInputTransparent = false,
            BackgroundColor = Colors.Transparent
        };
        if (useToolkitPopup)
        {
            grid.Children.Add(new ContentView { Content = content, Margin = handleSize });
        }
        else
        {
            grid.Children.Add(popupBorder);
        }

        var handles = new Grid
        {
            InputTransparent = true,
            CascadeInputTransparent = false,
            RowDefinitions =
            {
                new RowDefinition(handleSize),
                new RowDefinition(GridLength.Star),
                new RowDefinition(handleSize)
            },
            ColumnDefinitions =
            {
                new ColumnDefinition(handleSize),
                new ColumnDefinition(GridLength.Star),
                new ColumnDefinition(handleSize)
            }
        };
        grid.Children.Add(handles);

        void AddHandle(int row, int column, int horizontalDirection, int verticalDirection, PointerCursorKind cursorKind)
        {
            var handle = new BoxView
            {
                BackgroundColor = Color.FromArgb("#01000000"),
                InputTransparent = false
            };
            Grid.SetRow(handle, row);
            Grid.SetColumn(handle, column);
            handles.Children.Add(handle);
            PointerCursorHelper.SetCursor(handle, cursorKind);

            double startWidth = width, startHeight = height;
            Size startHostSize = default;
            var pan = new PanGestureRecognizer();
            pan.PanUpdated += (_, e) =>
            {
                if (e.StatusType == GestureStatus.Started)
                {
                    startWidth = grid.WidthRequest > 0 ? grid.WidthRequest : grid.Width;
                    startHeight = grid.HeightRequest > 0 ? grid.HeightRequest : grid.Height;
                    startHostSize = GetPopupHostSize();
                }
                else if (e.StatusType == GestureStatus.Running)
                {
                    ApplyDialogPopupSize(
                        startWidth + e.TotalX * horizontalDirection,
                        startHeight + e.TotalY * verticalDirection,
                        startHostSize);
                }
            };
            handle.GestureRecognizers.Add(pan);
        }

        AddHandle(0, 0, -1, -1, PointerCursorKind.NorthwestSoutheastResize);
        AddHandle(0, 1, 0, -1, PointerCursorKind.VerticalResize);
        AddHandle(0, 2, 1, -1, PointerCursorKind.NortheastSouthwestResize);
        AddHandle(1, 0, -1, 0, PointerCursorKind.HorizontalResize);
        AddHandle(1, 2, 1, 0, PointerCursorKind.HorizontalResize);
        AddHandle(2, 0, -1, 1, PointerCursorKind.NortheastSouthwestResize);
        AddHandle(2, 1, 0, 1, PointerCursorKind.VerticalResize);
        AddHandle(2, 2, 1, 1, PointerCursorKind.NorthwestSoutheastResize);
        return grid;
    }

    private void ApplyDialogPopupSize(double width, double height, Size? hostSize = null)
    {
        if (_popupResizeLayer is null) return;
        var size = hostSize ?? GetPopupHostSize();
        if (size.Width <= 0 || size.Height <= 0) return;

        const double minimumMargin = 50;
        double maxWidth = Math.Max(0, size.Width - minimumMargin * 2);
        double maxHeight = Math.Max(0, size.Height - minimumMargin * 2);
        width = Math.Clamp(width, Math.Min(200, maxWidth), maxWidth);
        height = Math.Clamp(height, Math.Min(120, maxHeight), maxHeight);

        if (_popupResizeLayer.MaximumWidthRequest != maxWidth)
            _popupResizeLayer.MaximumWidthRequest = maxWidth;
        if (_popupResizeLayer.MaximumHeightRequest != maxHeight)
            _popupResizeLayer.MaximumHeightRequest = maxHeight;
        if (_popupResizeLayer.WidthRequest != width) _popupResizeLayer.WidthRequest = width;
        if (_popupResizeLayer.HeightRequest != height) _popupResizeLayer.HeightRequest = height;
        _popupWidthRatio = width / size.Width;
        _popupHeightRatio = height / size.Height;

        if (!UseCommunityToolkitPopupInsteadOfOverlayLayer)
        {
            double x = (size.Width - width) / 2.0;
            double y = (size.Height - height) / 2.0;
            if (_popupResizeLayer.TranslationX != x) _popupResizeLayer.TranslationX = x;
            if (_popupResizeLayer.TranslationY != y) _popupResizeLayer.TranslationY = y;
        }
    }


    private Task AnimatePopupScrimAsync(uint length)
    {
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        new Animation(progress =>
        {
            OverlayLayer.BackgroundColor = Color.FromRgba(0, 0, 0, 0.33 * progress);
        }).Commit(
            OverlayLayer,
            "PopupScrim",
            16,
            length,
            Easing.CubicOut,
            (_, _) => completion.TrySetResult(true));
        return completion.Task;
    }

    private async Task HideFullscreenPopup()
    {
        var size = GetPopupHostSize();
        try
        {
            switch (popupShowingDirection)
            {
                case "bottom":
                    await Popup.TranslateToAsync(Popup.TranslationX, size.Height + 10, 300, Easing.SinIn);
                    break;
                case "dialog":
                    if (_popupResizeLayer is not null)
                    {
                        await Task.WhenAll(
                            _popupResizeLayer.FadeToAsync(0, 180u, Easing.CubicIn),
                            _popupResizeLayer.ScaleToAsync(0.97, 180u, Easing.CubicIn),
                            _popupResizeLayer.TranslateToAsync(
                                _popupResizeLayer.TranslationX, size.Height + 10, 220u, Easing.CubicIn)
                        );
                    }
                    break;
            }
        }
        catch { }

        Popup.Content = null;
        if (popupShowingDirection == "dialog" && _popupResizeLayer is not null)
            OverlayLayer.Remove(_popupResizeLayer);
        else
            OverlayLayer.Remove(Popup);
        OverlayLayer.InputTransparent = true;
        OverlayLayer.BackgroundColor = Colors.Transparent;
        popupShowingDirection = "none";

    }


    private void ActivateMultiWindowItem(MultiWindowItem window)
    {
        if (window == HistorySubWindow && _historyPanelDirty)
        {
            RefreshHistorySubWindowContent();
        }
        else if (window == ResourcesSubwindow && _embeddedResourcesPage is not null)
        {
            _ = _embeddedResourcesPage.EnsureEmbeddedInitializedAsync();
        }

        if (window.IsInStandaloneWindowMode)
        {
            if (window.Window is { } hostWindow) Application.Current?.ActivateWindow(hostWindow);
            return;
        }

        if (!MainMultiWindowView.Children.Contains(window))
        {
            MainMultiWindowView.AddWindow(window);
        }

        if (window.IsMinimized)
        {
            window.Minimize();
        }

        window.IsVisible = true;
        MainMultiWindowView.BringToFront(window);
    }

    private async void ExecuteManageWindowCommand(string? action)
    {
        switch (action)
        {
            case var c when c?.StartsWith("window:", StringComparison.Ordinal) == true:
                {
                    await OpenWorkspaceWindowAsync(c["window:".Length..]);
                    break;
                }
            case var c when Guid.TryParse(c, out var wid):
                {
                    if (_workspaceWindowHost is not null)
                    {
                        var match = _workspaceWindowHost.Windows.FirstOrDefault(x => x.Value.WindowID == wid);
                        if (!string.IsNullOrEmpty(match.Key))
                        {
                            await OpenWorkspaceWindowAsync(match.Key);
                            break;
                        }
                    }
                    if (MainMultiWindowView.Windows.FirstOrDefault(x => x.WindowID == wid) is MultiWindowItem window)
                    {
                        await OpenFormWindowAsync(window);
                    }
                    break;
                }
            case "switch":
                try
                {
                    var currentIndex = Array.IndexOf(MainMultiWindowView.Windows.ToArray(), MainMultiWindowView.ActiveWindow);
                    if (currentIndex >= 0 && (currentIndex + 1) < MainMultiWindowView.Windows.Count)
                    {
                        MainMultiWindowView.BringToFront(MainMultiWindowView.Windows.ToArray()[currentIndex + 1]);
                    }
                    else if (MainMultiWindowView.Windows.Any())
                    {
                        MainMultiWindowView.BringToFront(MainMultiWindowView.Windows.ToArray()[0]);
                    }
                }
                catch { }
                break;
            case "taskbar":
                try
                {
                    if (MainMultiWindowView.TaskbarVisibility == TaskbarVisibilityMode.AlwaysHidden)
                    {
                        MainMultiWindowView.TaskbarVisibility = TaskbarVisibilityMode.Auto;
                    }
                    else
                    {
                        MainMultiWindowView.TaskbarVisibility = TaskbarVisibilityMode.AlwaysHidden;
                    }
                }
                catch
                {
                    MainMultiWindowView.TaskbarVisibility = TaskbarVisibilityMode.Auto;
                }
                break;
            case "active":
                if (MainMultiWindowView?.ActiveWindow?.IsClosable ?? false) MainMultiWindowView?.ActiveWindow?.Close(false);
                break;
            case "setting-history":
            case "history":
                if (HistoryGraphView.PreferToWindow)
                {
                    if (IsPopupShowing) await HidePopup();
                    await OpenWorkspaceWindowAsync("history.main");
                }
                else
                {
                    SettingsClick(this, new());
                    if (Popup.Content is TabbedView tv)
                    {
                        tv.SelectByTag("history");
                    }
                }
                break;
            case "setting-sessions":
                SettingsClick(this, new());
                if (Popup.Content is TabbedView tv1)
                {
                    tv1.SelectByTag("sessions");
                }
                break;
            case "messages":
                SettingsClick(this, new());
                if (Popup.Content is TabbedView tv2)
                {
                    tv2.SelectByTag("messages");
                }
                break;
            //case "preview":
            //    ActivateMultiWindowItem(PreviewSubwindow);
            //    break;
            //case "properties":
            //    ActivateMultiWindowItem(PropertiesSubwindow);
            //    break;
            case "close-extra":
                foreach (var window in MainMultiWindowView.Children.OfType<MultiWindowItem>().Where(x => x.IsClosable).ToList())
                {
                    MainMultiWindowView.CloseWindow(window);
                }
                break;
        }
    }


    private void ResetLayout()
    {
        foreach (var window in MainMultiWindowView.Children.OfType<MultiWindowItem>().Where(x => x.IsClosable).ToList())
        {
            MainMultiWindowView.CloseWindow(window);
        }
        _workspaceWindowHost.OpenWindow("preview.main");
        _workspaceWindowHost.OpenWindow("timeline.main");
        _workspaceWindowHost.OpenWindow("properties.main");
        if (IsWorkspaceForm)
        {
            _workspaceWindowHost.OpenWindow("clips.add");
        }
        _hasAppliedDefaultMainMultiWindowLayout = false;
        ApplyDefaultMainMultiWindowLayout();
    }

    public static void ShowManageReferenceLinesPopup(InteractableEditor.InteractableEditor ClipEditor, Action<View> ShowPopupCallback, Action ClosePopupCallback)
    {
        var panel = new VerticalStackLayout { Spacing = 6, Padding = new Thickness(10) };

        var lines = ClipEditor.ReferenceLines;
        if (lines.Count == 0)
        {
            panel.Children.Add(new Label
            {
                Text = Localized.DraftPage_ManageReferenceLines_NoLines,
                TextColor = Colors.Gray
            });
        }
        else
        {
            panel.Children.Add(new Label
            {
                Text = $"{Localized.DraftPage_MenuBar_View_ReferenceLines_Manage} ({lines.Count})",
                FontAttributes = FontAttributes.Bold,
                FontSize = 16,
                TextColor = Colors.White
            });

            var linesList = new VerticalStackLayout { Spacing = 4 };
            foreach (var kvp in lines)
            {
                var id = kvp.Key;
                var line = kvp.Value;
                var row = new HorizontalStackLayout { Spacing = 6 };

                var lineColorSwatch = new Border
                {
                    WidthRequest = 24,
                    HeightRequest = 24,
                    BackgroundColor = line.Color,
                    StrokeThickness = 1,
                    Stroke = Colors.Gray,
                    StrokeShape = new Microsoft.Maui.Controls.Shapes.RoundRectangle { CornerRadius = 3 },
                    VerticalOptions = LayoutOptions.Center
                };
                var lineColorTap = new TapGestureRecognizer();
                var capturedId = id;
                lineColorTap.Tapped += async (_, _) =>
                {
                    if (!ClipEditor.ReferenceLines.TryGetValue(capturedId, out var refLine))
                        return;
                    var linePicker = new ApplicationAPIBase.Views.Pickers.ColorPicker { SelectedColor = refLine.Color };
                    linePicker.SelectedColorChanged += (_, color) =>
                    {
                        ClipEditor.UpdateReferenceLineColor(capturedId, color);
                        lineColorSwatch.BackgroundColor = color;
                    };
                    var popupView = new VerticalStackLayout
                    {
                        Spacing = 10,
                        Padding = new Thickness(10, 0),
                        Children =
                        {
                            new Button
                            {
                                Text = Localized._Hide,
                                Command = new Command(ClosePopupCallback)
                            },
                            linePicker,
                        }
                    };
                    ShowPopupCallback(popupView);
                };
                lineColorSwatch.GestureRecognizers.Add(lineColorTap);

                var orientationChar = line.Orientation == InteractableEditor.InteractableEditor.ReferenceLineOrientation.Horizontal ? "H" : "V";
                var infoLabel = new Label
                {
                    Text = $"{orientationChar} {line.Position:F1}",
                    VerticalOptions = LayoutOptions.Center,
                    WidthRequest = 120,
                    TextColor = Colors.White
                };

                var lineThicknessEntry = new Entry
                {
                    Text = line.Thickness.ToString("F1"),
                    WidthRequest = 50,
                    Keyboard = Keyboard.Numeric,
                    VerticalOptions = LayoutOptions.Center,
                    HorizontalTextAlignment = TextAlignment.Center
                };
                lineThicknessEntry.Completed += (_, _) =>
                {
                    if (double.TryParse(lineThicknessEntry.Text, out var t))
                        ClipEditor.UpdateReferenceLineThickness(capturedId, t);
                    else
                        lineThicknessEntry.Text = ClipEditor.ReferenceLines.TryGetValue(capturedId, out var rl) ? rl.Thickness.ToString("F1") : "1.0";
                };
                lineThicknessEntry.Unfocused += (_, _) =>
                {
                    if (double.TryParse(lineThicknessEntry.Text, out var t))
                        ClipEditor.UpdateReferenceLineThickness(capturedId, t);
                    else
                        lineThicknessEntry.Text = ClipEditor.ReferenceLines.TryGetValue(capturedId, out var rl) ? rl.Thickness.ToString("F1") : "1.0";
                };

                var deleteButton = new Button
                {
                    Text = "✕",
                    WidthRequest = 32,
                    HeightRequest = 32,
                    Padding = new Thickness(0),
                    BackgroundColor = Colors.Transparent,
                    TextColor = Colors.Red,
                    FontSize = 14
                };
                deleteButton.Clicked += (_, _) =>
                {
                    ClipEditor.RemoveReferenceLine(capturedId);
                    linesList.Children.Remove(row);
                    ShowPopupCallback(panel);
                };

                row.Children.Add(lineColorSwatch);
                row.Children.Add(infoLabel);
                row.Children.Add(lineThicknessEntry);
                row.Children.Add(deleteButton);
                linesList.Children.Add(row);
            }
            panel.Children.Add(linesList);
        }

        var closeButton = new Button
        {
            Text = Localized._Hide,
            Margin = new Thickness(0, 8, 0, 0),
            Command = new Command(ClosePopupCallback)
        };
        panel.Children.Add(closeButton);

        ShowPopupCallback(panel);
    }

    private async Task ShowReferenceLineColorPicker(Color currentColor)
    {
        var picker = new ApplicationAPIBase.Views.Pickers.ColorPicker { SelectedColor = currentColor };
        picker.SelectedColorChanged += (_, color) =>
        {
            ClipEditor.DefaultReferenceLineColor = color;
        };

        var popupView = new VerticalStackLayout
        {
            Spacing = 10,
            Padding = new Thickness(10, 0),
            Children =
            {
                new Button
                {
                    Text = Localized._Hide,
                    Command = new Command(async () => await HidePopup(true))
                },
                picker,
            }
        };
        await ShowAPopup(new ScrollView { Content = popupView }, mode: "dialog");
    }

    #endregion

    #region compute stuff
    [DebuggerNonUserCode()]
    public uint PixelToFrame(double px)
    {
        double frame = px * FramePerPixel * tracksZoomOffest;
        if (!double.IsFinite(frame) || frame <= 0d)
        {
            return 0;
        }

        if (frame >= uint.MaxValue)
        {
            return uint.MaxValue;
        }

        return (uint)frame;
    }

    /// <summary>
    /// Opens a project stored on a headless projectFrameCut device. The returned
    /// page uses the same editor controls as a local project; Save commits the
    /// current page snapshot through the remote protobuf RPC session.
    /// </summary>
    public static async Task<DraftPage> OpenRemoteAsync(
        Uri serverUri,
        string token,
        string? clientId = null,
        CancellationToken cancellationToken = default)
    {
        RemoteProjectSession session = await RemoteProjectSession.OpenAsync(
            serverUri, token, clientId, cancellationToken);
        try
        {
            return await CreateFromRemoteSessionAsync(session, cancellationToken);
        }
        catch
        {
            await session.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// Opens a project hosted by a local RPC server using either an RPC token
    /// (such as one created by DraftPage) or a full named-pipe / Unix domain socket
    /// path template whose <c>&lt;server&gt;</c> placeholder is replaced with the
    /// concrete service name (such as <c>editing</c> and <c>render</c>).
    /// </summary>
    public static async Task<DraftPage> OpenLocalRpcAsync(
        string tokenOrEndpointTemplate,
        string? token = null,
        string? clientId = null,
        CancellationToken cancellationToken = default)
    {
        RemoteProjectSession session = await RemoteProjectSession.OpenLocalRpcAsync(
            tokenOrEndpointTemplate, token, clientId, cancellationToken);
        try
        {
            return await CreateFromRemoteSessionAsync(session, cancellationToken);
        }
        catch
        {
            await session.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// Builds an editor page over an already-open remote session. The returned
    /// page takes ownership of the session and closes it when the page exits.
    /// </summary>
    internal static async Task<DraftPage> CreateFromRemoteSessionAsync(RemoteProjectSession session, CancellationToken cancellationToken = default)
    {
        var (project, draft, remoteAssets) = await Task.Run(() => (session.Project, session.Draft, session.Assets), cancellationToken);
        (ConcurrentDictionary<Guid, ClipElementUI> clips, int trackCount) =
            await DraftImportAndExportHelper.ImportFromJSONAsync(draft, project, cancellationToken);
        var assets = new ConcurrentDictionary<string, AssetItem>(
            remoteAssets.Where(static asset => !string.IsNullOrWhiteSpace(asset.AssetId))
                .ToDictionary(asset => asset.AssetId!, asset => asset));

        cancellationToken.ThrowIfCancellationRequested();
        var page = new DraftPage(
            project,
            clips,
            assets,
            trackCount,
            session.ProjectRoot,
            project.ProjectName ?? "Remote project",
            isReadonly: false,
            deferLoadedUiInitialization: true,
            mutedTracks: draft.MutedTracks,
            remoteSession: session);
        page.InitializeEditingVersion(session.Revision);
        page.previewer.RenderSessionId = Guid.NewGuid();
        page.previewer.RemoteAssets = remoteAssets
            .Where(static asset => !string.IsNullOrWhiteSpace(asset.AssetId) && !string.IsNullOrWhiteSpace(asset.Path))
            .Select(static asset => new AssetPathEntry { AssetId = asset.AssetId!, Path = asset.Path! })
            .ToList();
        if (!page.IsSplitRendering)
            page.previewer.ArtifactResolver = (artifact, ct) => session.MaterializeArtifactAsync(artifact, page.previewer.ProjectRoot, ct);
        page.ProjectName = project.ProjectName ?? "Remote project";
        try
        {
            try { await page.LoadGlobalAssetsAsync(cancellationToken); }
            catch (Exception ex) when (ex is not OperationCanceledException) { Log(ex, "Load remote global assets", page); }
            await page.InitializeLoadedUiAsync(yieldToDispatcher: true, cancellationToken);
            return page;
        }
        catch
        {
            await page.DisposeRemoteStartupAsync();
            throw;
        }
    }

    internal void DetachRemoteSessionForReplacement()
    {
        StopRemoteProjectMonitor();
        _remoteProjectSession = null;
        _remoteSessionDetached = true;
        ExitNoSave = true;
    }

    internal async Task CloseRemoteRenderSessionAsync()
    {
        if (_remoteProjectSession is not { } session) return;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try { await session.Client.CloseProjectAsync(previewer.RenderSessionId, timeout.Token); }
        catch (RenderRpcException ex) when (ex.Error.Code == RenderErrorCode.SessionNotFound) { }
        catch (Exception ex) { Log(ex, "Close remote render project session", this); }
    }

    internal async Task DisposeRemoteStartupAsync()
    {
        StopRemoteProjectMonitor();
        if (Inited) await CloseRemoteRenderSessionAsync();
        previewer.CleanupMaterializedPreviews();
        try
        {
            if (_embeddedResourcesPage is not null) await _embeddedResourcesPage.DisposeEmbeddedAsync();
        }
        catch (Exception ex) { Log(ex, "Dispose embedded resources page after opening failed", this); }
        try
        {
            if (_workspaceWindowHost is not null) await _workspaceWindowHost.DisposeAsync();
        }
        catch (Exception ex) { Log(ex, "Dispose remote workspace windows after opening failed", this); }
        try
        {
            if (_workspace is not null) await _workspace.DisposeAsync();
        }
        catch (Exception ex) { Log(ex, "Dispose remote workspace after opening failed", this); }
    }

    private void StartRemoteProjectMonitor()
    {
        RemoteProjectSession? session = _remoteProjectSession;
        if (session is null || _remoteProjectMonitorCts is not null) return;

        var cancellation = new CancellationTokenSource();
        _remoteProjectMonitorCts = cancellation;
        _ = MonitorRemoteProjectChangesAsync(session, cancellation.Token);
    }

    private void StopRemoteProjectMonitor()
    {
        CancellationTokenSource? cancellation = _remoteProjectMonitorCts;
        _remoteProjectMonitorCts = null;
        if (cancellation is null) return;
        try { cancellation.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    private async Task MonitorRemoteProjectChangesAsync(
        RemoteProjectSession session,
        CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                await Task.Delay(RemoteProjectSyncIntervalMs, cancellationToken).ConfigureAwait(false);
                if (AlreadyDisappeared || !ReferenceEquals(_remoteProjectSession, session)) return;
                if (Volatile.Read(ref _activeEditingMutations) > 0) continue;

                EditingRevision latest;
                try
                {
                    latest = await session.Editing.GetRevisionAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    return;
                }
                catch (RenderRpcException ex) when (ex.Error.Code is RenderErrorCode.Unauthorized or RenderErrorCode.SessionNotFound)
                {
                    await Dispatcher.DispatchAsync(async () =>
                    {
                        if (AlreadyDisappeared || !ReferenceEquals(_remoteProjectSession, session)) return;
                        IsReadonly = true;
                        await DisplayAlertAsync(Localized._Error, Localized.DraftPage_SessionTerminated, Localized._OK);
                        if (ProjectPageOnlyMode) Environment.Exit(0);
                        else await Navigation.PopToRootAsync();
                    });
                    return;
                }
                catch (RenderPipeException rpex) when (session?.Connection?.IsLocalDaemon == true)
                {
                    Log(rpex, "connect to daemon", this);

                    await Dispatcher.DispatchAsync(async () =>
                    {
                        await DisplayAlertAsync(Localized._Error, Localized.DraftPage_SessionUnconnected_Daemon(rpex.Message), Localized._OK);
                    });
                    return;
                }
                catch (RenderPipeException rpex)
                {
                    Log(rpex, "connect to server", this);

                    await Dispatcher.DispatchAsync(async () =>
                    {
                        await DisplayAlertAsync(Localized._Error, Localized.DraftPage_SessionUnconnected(session?.Connection?.Addresses?.ToString() ?? "<unknown>", rpex.Message), Localized._OK);
                    });
                    return;
                }
                catch (Exception ex)
                {
                    Log(ex, "Monitor remote project changes", this);
                    continue;
                }

                if (Volatile.Read(ref _activeEditingMutations) > 0) continue;
                if (!_clipLocksLoaded || (latest.LockRevision > 0 && latest.LockRevision != _knownLockRevision))
                {
                    await RefreshClipLocksAsync(latest.LockRevision, cancellationToken).ConfigureAwait(false);
                }
                EditingRevision? current = GetEditingVersion();
                if (!EditingRevision.HasExternalContentChange(current, latest))
                {
                    if (current is not null && current.SessionId == latest.SessionId
                        && (latest.Revision > current.Revision || current.SnapshotId != latest.SnapshotId || current.IsDirty != latest.IsDirty))
                    {
                        await Dispatcher.DispatchAsync(() => AdoptPersistedEditingVersion(session, latest));
                    }
                    continue;
                }
                await Dispatcher.DispatchAsync(() => HandleRemoteProjectChangeAsync(session, latest));
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            Log(ex, "Monitor remote project changes", this);
        }
    }

    private void AdoptPersistedEditingVersion(
        RemoteProjectSession session,
        EditingRevision latest)
    {
        if (AlreadyDisappeared || !ReferenceEquals(_remoteProjectSession, session)) return;
        if (Volatile.Read(ref _activeEditingMutations) > 0) return;
        EditingRevision? current = GetEditingVersion();
        if (current is null || EditingRevision.HasExternalContentChange(current, latest)) return;
        if (latest.Revision < current.Revision) return;
        bool snapshotChanged = CurrentSnapshotID != latest.SnapshotId || current.IsDirty != latest.IsDirty;
        InitializeEditingVersion(latest);
        if (!latest.IsDirty && !latest.Resumed && current.IsDirty && saveLocker.CurrentCount > 0 && _remoteSaveCancellation is null)
            _workspace.GetModule<ProjectModule>().MarkClean();
        if (snapshotChanged) MarkHistoryPanelDirty();
    }

    private async Task HandleRemoteProjectChangeAsync(
        RemoteProjectSession session,
        EditingRevision latest)
    {
        if (AlreadyDisappeared || !ReferenceEquals(_remoteProjectSession, session)) return;
        if (Volatile.Read(ref _activeEditingMutations) > 0 || saveLocker.CurrentCount == 0) return;
        EditingRevision? current = GetEditingVersion();
        if (!EditingRevision.HasExternalContentChange(current, latest)) return;

        bool workspaceDirty = _workspace.GetModule<ProjectModule>().IsDirty;
        if (IsSessionSlave || !workspaceDirty)
        {
            await MergeRemoteChangesInPlaceAsync(session, latest);
            return;
        }
        // In local-daemon multi-client mode, let Owner/Master auto-merge when they have no dirty
        // self-locked edits (so Slave commits never trigger a false conflict modal or block RPC).
        if (session.IsLocalDaemon && !HasDirtySelfClipLock())
        {
            await MergeRemoteChangesInPlaceAsync(session, latest);
            return;
        }
        Log($"Remote project content changed on server: local=(session={current?.SessionId}, rev={current?.Revision}, contentRev={current?.ContentRevision}, snap={current?.SnapshotId}, dirty={current?.IsDirty}, resumed={current?.Resumed}), server=(session={latest.SessionId}, rev={latest.Revision}, contentRev={latest.ContentRevision}, snap={latest.SnapshotId}, dirty={latest.IsDirty}, resumed={latest.Resumed}), workspaceDirty={workspaceDirty}.", "warning");

        if (workspaceDirty)
        {
            long promptRevision = latest.ContentRevision > 0 ? latest.ContentRevision : latest.Revision;
            string hash = latest.ContentRevision > 0 ? string.Empty : latest.SnapshotId.ToString("N");
            if (_remoteChangePromptedRevision == promptRevision &&
                string.Equals(_remoteChangePromptedHash, hash, StringComparison.Ordinal)) return;

            _remoteChangePromptedRevision = promptRevision;
            _remoteChangePromptedHash = hash;
            bool sync = await DisplayAlertAsync(
                Localized._Info,
                Localized.DraftPage_RemoteProject_ModifiedOnServer,
                Localized.DraftPage_RemoteProject_SyncFromServer,
                Localized._Cancel);
            if (!sync) return;
        }

        await SyncRemoteProjectFromServerAsync();
    }

    /// <summary>
    /// Discards the local unsaved edits and reloads the editor from the latest
    /// server-side snapshot, keeping the same remote session alive. The current
    /// page is replaced in the navigation stack by a freshly built one.
    /// </summary>
    private async Task SyncRemoteProjectFromServerAsync()
    {
        var session = _remoteProjectSession;
        if (session is null) return;
        var window = Window;
        string? title = window?.Title;
        SetStateBusy();
        DraftPage? replacement = null;
        try
        {
            await session.ReloadAsync();
            replacement = await CreateFromRemoteSessionAsync(session);
            await replacement.PostInit();
            await replacement.PrepareRenderBackendAsync(CancellationToken.None);

            Shell.SetTabBarIsVisible(replacement, false);
            Shell.SetNavBarIsVisible(replacement, !replacement.HasMobileTitleBar);
            Navigation.InsertPageBefore(replacement, this);
            await CloseRemoteRenderSessionAsync();
            // Hand the session over to the replacement page: while leaving the
            // navigation stack, this page must neither save nor close anything.
            DetachRemoteSessionForReplacement();

            Navigation.RemovePage(this);
            replacement = null;
            if (title is not null && window is not null) window.Title = title;
        }
        catch (Exception ex)
        {
            if (replacement is not null) await replacement.DisposeRemoteStartupAsync();
            Log(ex, "Sync remote project from server", this);
            SetStateFail(Localized.DraftPage_RemoteProject_SyncFailed);
        }
    }
    [DebuggerNonUserCode()]
    public double FrameToPixel(uint f) => f / (FramePerPixel * tracksZoomOffest);

    private void OnClipEditorKeyframeCandidateCaptured(string clipId, uint frame, ClipPositionTuple position, InteractableEditor.InteractableEditor.ResizeHandle handle)
    {
        if (ClipEditor is null || !ClipEditor.EnableKeyframeRecording)
        {
            return;
        }

        if (!Guid.TryParse(clipId, out var parsedId) || !Clips.TryGetValue(parsedId, out var clip))
        {
            LogDiagnostic($"Skip keyframe candidate: clip '{clipId}' not found in DraftPage.Clips.");
            return;
        }

        if (clip.ClipType is ClipMode.AudioClip or ClipMode.MarkingClip)
        {
            return;
        }

        clip.EffectProviders ??= new Dictionary<Guid, IEffectProvider>();

        ProgressPlacerProvider? provider = null;
        foreach (var eb in clip.EffectProviders.Values)
        {
            if (string.Equals(eb.TypeName, "ProgressPlacer", StringComparison.Ordinal)
                && eb is ProgressPlacerProvider kfp)
            {
                provider = kfp;
                break;
            }
        }

        if (provider is null)
        {
            var newProvider = new ProgressPlacerProvider();
            newProvider.SetMainInputSource(IEffectProvider.InputAnchorGUID);
            EffectBindingHelper.SetFinalOutput(clip.EffectProviders, null);
            newProvider.SetFinalOutputSource(true);
            clip.EffectProviders[newProvider.Id] = newProvider;
            provider = newProvider;
            ClipInfoBuilder.RebuildAllEffects(clip);
        }

        var progress = ComputeClipProgressForFrame(clip, frame);
        var safePosition = new ClipPositionTuple(
            position.TargetX,
            position.TargetY,
            Math.Max(1, position.TargetWidth),
            Math.Max(1, position.TargetHeight),
            false, position.Rotation, position.Opacity);

        provider.UpsertStep(progress, safePosition);
        ClipInfoBuilder.RebuildAllEffects(clip);
    }

    private double ComputeClipProgressForFrame(ClipElementUI clip, uint frame)
    {
        var range = GetClipFrameRange(clip);
        uint startFrame = range.Start;
        uint duration = range.Duration;

        if (duration == 0)
        {
            return 1d;
        }

        if (frame <= startFrame)
        {
            return 0d;
        }

        ulong endExclusive = (ulong)startFrame + duration;
        if ((ulong)frame >= endExclusive)
        {
            return 1d;
        }

        var progress = (double)(frame - startFrame) / duration;
        return Math.Clamp(progress, 0d, 1d);
    }

    private void SyncClipEditorCurrentFrame()
    {
        if (ClipEditor is null)
        {
            return;
        }

        var frame = _currentFrame;
        if (double.IsNaN(frame) || double.IsInfinity(frame) || frame < 0)
        {
            frame = 0;
        }

        PreparePreviewFrameLayout((uint)frame);
    }

    private Point GetAbsolutePosition(VisualElement element, VisualElement ancestor)
    {
        double x = element.X + element.TranslationX;
        double y = element.Y + element.TranslationY;

        VisualElement? parent = element.Parent as VisualElement;
        while (parent != null && parent != ancestor)
        {
            if (parent is ScrollView sv)
            {
                x -= sv.ScrollX;
                y -= sv.ScrollY;
            }
            x += parent.X + parent.TranslationX;
            y += parent.Y + parent.TranslationY;
            parent = parent.Parent as VisualElement;
        }

        return new Point(x, y);
    }

    private double SnapPixels(double x, Guid? selfId = null, double width = 0, ISet<Guid>? excluded = null)
    {
        x = Math.Max(0, x);
        if (!SnapEnabled) return FrameToPixel(EditPixelToFrame(x));
        double best = Math.Round(x / SnapGridPixels) * SnapGridPixels;
        double bestDist = Math.Abs(best - x);
        bool edgeSnap = false;
        if (bestDist > SnapThresholdPixels)
        {
            best = x;
            bestDist = SnapThresholdPixels;
        }
        foreach (var c in Clips.Values)
        {
            if (!ShouldParticipateInTimelineLayout(c) || c.Id == selfId || excluded?.Contains(c.Id) == true) continue;
            var range = GetClipFrameRange(c);
            foreach (double edge in new[] { FrameToPixel(range.Start), ((double)range.Start + range.Duration) / (FramePerPixel * tracksZoomOffest) })
            {
                foreach (double candidate in new[] { edge, edge - width })
                {
                    double distance = Math.Abs(candidate - x);
                    if (candidate >= 0 && (distance < bestDist || distance == bestDist && (!edgeSnap || candidate > best)))
                    {
                        best = candidate;
                        bestDist = distance;
                        edgeSnap = true;
                    }
                }
            }
        }
        return FrameToPixel(EditPixelToFrame(Math.Max(0, best)));
    }

    private bool ShouldParticipateInTimelineLayout(ClipElementUI? clip)
    {
        if (clip is null) return false;
        if (!clip.ShouldDisplayInUI) return false;
        if (clip.IsGhost || clip.IsShadow) return false;
        return true;
    }

    private double ResolveOverlapStartPixels(int trackIndex, Guid? selfId, double startX, double width, int? subLayerIndex = null)
    {
        uint duration = Math.Max(1u, EditPixelToFrame(Math.Max(0, width)));
        int subLayer = subLayerIndex ?? (selfId is Guid id && Clips.TryGetValue(id, out var self) ? self.SubLayerIndex : 0);
        var neighbors = Clips.Values.Where(c => c.Id != selfId && c.origTrack == trackIndex && c.SubLayerIndex == subLayer
                && ShouldParticipateInTimelineLayout(c)).Select(GetClipFrameRange);
        uint start = TimelineTiming.ResolveStart(EditPixelToFrame(Math.Max(0, startX)), duration, neighbors);
        return FrameToPixel(start);
    }

    public (ClipElementUI? left, ClipElementUI? right) FindNeighbors(ClipElementUI? clip)
    {
        if (clip is null) return (null, null);
        if (clip.origTrack is null) return (null, null);
        int track = clip.origTrack.Value;

        var own = GetClipFrameRange(clip);
        uint start = own.Start;
        ulong end = (ulong)start + own.Duration;
        ClipElementUI? leftNeighbor = null;
        ClipElementUI? rightNeighbor = null;
        if (!Tracks.TryGetValue(track, out var layout)) return (null, null);
        foreach (var c in layout.Children.OfType<Border>().Select(b => b.BindingContext).OfType<ClipElementUI>())
        {
            if (c.Id == clip.Id || c.origTrack != track || c.SubLayerIndex != clip.SubLayerIndex || !ShouldParticipateInTimelineLayout(c)) continue;
            var range = GetClipFrameRange(c);
            uint cStart = range.Start;
            ulong cEnd = (ulong)cStart + range.Duration;
            if (range.Duration == 0) continue;
            if (cEnd == start && (leftNeighbor is null || c.Id.CompareTo(leftNeighbor.Id) < 0)) leftNeighbor = c;
            if (cStart == end && (rightNeighbor is null || c.Id.CompareTo(rightNeighbor.Id) < 0)) rightNeighbor = c;
        }

        return (leftNeighbor, rightNeighbor);
    }

    #endregion

    #region misc
    private void SetPlayPauseIconToPlay()
    {
        PlayPauseButton.FontFamily = MaterialIconFontFamily;
        PlayPauseButton.Text = MaterialIconPlay;
        PreviewFormPlayPauseButton.FontFamily = MaterialIconFontFamily;
        PreviewFormPlayPauseButton.Text = MaterialIconPlay;
    }

    private void SetPlayPauseIconToPause()
    {
        PlayPauseButton.FontFamily = MaterialIconFontFamily;
        PlayPauseButton.Text = MaterialIconPause;
        PreviewFormPlayPauseButton.FontFamily = MaterialIconFontFamily;
        PreviewFormPlayPauseButton.Text = MaterialIconPause;
    }

    private void SetPlayPauseIconToClose()
    {
        PlayPauseButton.FontFamily = MaterialIconFontFamily;
        PlayPauseButton.Text = MaterialIconClose;
    }
    private async Task CleanRenderCache()
    {
        SetStateBusy();
        try
        {
            isPlaying = false;
            CancelDynamicPreview();
            try { _playbackCts?.Cancel(); } catch { }
            await previewer.StopDynamicPreviewAsync(clearCache: true);
            foreach (var cts in _perClipThumbCts.Values)
            {
                try { cts.Cancel(); } catch { }
            }

            await Dispatcher.DispatchAsync(() =>
            {
                try
                {
                    LivePreviewPlayer.Stop();
                    RemotePreviewAudioPlayer.Stop();
                    LivePreviewPlayer.Source = null;
                    RemotePreviewAudioPlayer.Source = null;
                    ActivePreviewEditor.ApplyPreparedPreviews([]);
                }
                catch (Exception ex)
                {
                    Log(ex, "detach previews before cache cleanup", this);
                }
            });

            var thumbsRoot = ProjectCachePaths.ResolvePath(previewer.ProjectRoot, "thumbs");
            if (Directory.Exists(thumbsRoot))
            {
                foreach (var item in Directory.EnumerateFiles(thumbsRoot, "*", SearchOption.AllDirectories).ToArray())
                {
                    if (ProjectCachePaths.IsProjectCover(item)) continue;
                    try { File.Delete(item); } catch (FileNotFoundException) { }
                }
            }

            // Re-seed timeline thumbnail generation after the cleanup. Previously only
            // top-level thumbs were deleted, and no producer was restarted for new Clips.
            foreach (var clip in Clips.Values)
            {
                StartPerClipThumbGeneration(clip);
            }
        }
        catch (Exception ex)
        {
            Log(ex, "clean render cache", this);
            await DisplayAlertAsync(Localized._Error, $"Failed to cleanup preview.({Localized._ExceptionTemplate(ex)})", Localized._OK);
        }

        SetStateOK(Localized.DraftPage_CleanRenderCache_Done);
    }

    public async void OnRefreshButtonClicked(object sender, EventArgs e)
    {
        SetStateBusy();
        await HidePopup(true);
        await Save(true);
        UnSelectTapGesture_Tapped(sender, null!);
        UpdateTimelineWidth();
        if (LockScrollViewAfterSelection) SetTimelineScrollEnabled(true);
        await ReRenderUI();
        await RefreshDynamicPreviewOverlay();
        await DraftChangedAsync(sender, new() { NoSave = true });
#if WINDOWS
        var origMode = GCSettings.LargeObjectHeapCompactionMode;
        GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
        GCSettings.LargeObjectHeapCompactionMode = origMode;
#else
        GC.Collect();
        GC.WaitForPendingFinalizers();
#endif
        try
        {
            if (RenderRpcBootstrap.TryGetEditorWorker(out var client, out _) && client is not null)
            {
                await client.ForceCollectAsync();
            }
        }
        catch { }
        foreach (var item in new string[] { nameof(SelectedAnyClip), nameof(_ShouldShowClipMoveControlInCenterInfoBar), nameof(_ShouldShowCenterCompactControlGrid), nameof(UseCompactLayout), nameof(UnNullUseCompactLayout), nameof(MultiSelectEnabled), nameof(UseDynamicPreview) })
        {
            OnPropertyChanged(item);
        }
        SetStateOK();
        SetStatusText(Localized.DraftPage_EverythingFine);
    }

    private void SetTimelineScrollEnabled(bool enabled)
    {
        IsTimelineScrollEnabled = enabled;
#if WINDOWS
        if (TimelineScrollView.Handler?.PlatformView is Microsoft.UI.Xaml.Controls.ScrollViewer sv)
        {
            sv.HorizontalScrollMode = enabled ? Microsoft.UI.Xaml.Controls.ScrollMode.Enabled : Microsoft.UI.Xaml.Controls.ScrollMode.Disabled;
        }
#else
        double savedScrollX = TimelineScrollView.ScrollX;
        TimelineScrollView.Orientation = enabled ? ScrollOrientation.Horizontal : ScrollOrientation.Neither;
        _ = TimelineScrollView.ScrollToAsync(savedScrollX, 0, false);
#endif

    }

    private async Task ScrollTimelineToPlayhead()
    {
        double timeX = FrameToPixel((uint)_currentFrame);
        double viewportWidth = TimelineScrollView.Width;
        if (viewportWidth <= 0) return;

        double targetScrollX = Math.Max(0, timeX - viewportWidth / 2);

        await TimelineScrollView.ScrollToAsync(targetScrollX, 0, true);
        UpdatePlayheadPosition(TimelineScrollView.ScrollX);
    }


    bool ExitNoSave = false;

    private async Task Exit(bool save = true)
    {
        if (!save && await DisplayAlertAsync(Localized._Warn, Localized.DraftPage_ExitWithoutSave_Warn, Localized._Confirm, Localized._Cancel))
        {
            ExitNoSave = true;
        }
        if (ProjectPageOnlyMode) Environment.Exit(0);
        else await Navigation.PopToRootAsync();
    }


    private async Task GotoButtonClicked()
    {
        var input = await DisplayPromptAsync(Localized._Info, Localized.DraftPage_GotoFrame, Localized._OK, Localized._Cancel, null, 0, null, "");
        if (string.IsNullOrEmpty(input)) return;
        try
        {
            double result = _currentFrame;
            if (input.StartsWith('-') || input.StartsWith('+'))
            {
                var length = input.Substring(1);
                if (length.StartsWith('#'))
                {
                    var delta = int.Parse(length.Substring(1));
                    result += input switch
                    {
                        var v when v.StartsWith('-') => -delta,
                        _ => delta
                    };
                }
                else
                {
                    var delta = int.Parse(length);
                    result += input switch
                    {
                        var v when v.StartsWith('-') => -delta,
                        _ => delta
                    } * (1 / SecondsPerFrame);
                }
            }
            else
            {
                if (input.StartsWith('#'))
                {
                    result = int.Parse(input.Substring(1));
                }
                else
                {
                    var ts = TimeSpan.Parse(input);
                    result = ts.TotalSeconds * (1 / SecondsPerFrame);
                }
            }

            _currentFrame = result;
            SyncClipEditorCurrentFrame();
            UnSelectTapGesture_Tapped(null!, null!);
            if (LockScrollViewAfterSelection) SetTimelineScrollEnabled(true);
            UpdatePlayheadPosition();
        }
        catch (Exception ex)
        {
            Log(ex, $"Go to specific position {input}", this);
        }
        var t = TimeSpan.FromSeconds(_currentFrame * SecondsPerFrame).ToString("mm\\:ss\\.ff");
        await DisplayAlertAsync(Localized._Info, Localized.DraftPage_GotoFrame_Success(t), Localized._OK);

    }

    ToolbarItem RunningTaskToolbarItem = new();
    private Dictionary<string, ICommand> GetDebugCommands() => new()
    {
        {
            "Debug_SwitchForm", new Command(async () => await SelectFormAsync())
        },
        {
            "Debug_ToggleCustomTitleBar", new Command(() =>
            {
                _forceCustomTitleBar = !_forceCustomTitleBar;
                OnPropertyChanged(nameof(HasMobileTitleBar));
                Shell.SetNavBarIsVisible(this, !HasMobileTitleBar);
                NavigationPage.SetHasNavigationBar(this, !HasMobileTitleBar);
                LogDiagnostic($"Custom draft title bar debug override: {_forceCustomTitleBar}.");
            })
        },
        {
            "Debug_ToggleDebugViewForInteractableEditor", new Command(async () =>
            {
                ClipEditor.ShowPreviewDebugOverlay = !ClipEditor.ShowPreviewDebugOverlay;
            })
        },
        {
            "Debug_ReRenderLivePreview", new Command(async () =>
            {
                var token = ResetDynamicPreviewToken();
                var frame = (uint)_currentFrame;
                var editor = ActivePreviewEditor;
                PreparePreviewFrameLayout(frame);
                var preparedPreviews = await DynamicPreviewProvider.PrepareFrameAsync(frame, previewWidth, previewHeight, token);
                token.ThrowIfCancellationRequested();
                if (frame == (uint)_currentFrame && ReferenceEquals(editor, ActivePreviewEditor))
                    ApplyPreparedPreviewFrame(editor, preparedPreviews, frame);
            })
        },
        {
            "Debug_CreatePopup", new Command(async () =>
            {
                string[] type = ["bottom", "dialog"];
                var select = await DisplayActionSheetAsync("info", "select", null, type);
                await ShowAPopup(content: _selected is null ? null : await BuildPropertyPanelOrLockPlaceholderAsync(_selected), border: _selected?.Clip, clip: _selected, mode: select);
            })
        },
        {
            "Debug_DumpProcessStack", new Command(async () =>
            {
                var f = previewer.GetFrame((uint)_currentFrame, previewWidth, previewHeight);
                var text = PictureProcessStack.FormatProcessStackForLog(f.ProcessStack);
                await Microsoft.Maui.ApplicationModel.DataTransfer.Clipboard.Default.SetTextAsync(text);
            })
        },
        {
            "Debug_OpenAWindow", new Command(async () =>
            {
                var page = new TestPage();
                var wd = new MultiWindowItem
                {
                    Content = page.Content,
                    Title = "Test Window"
                };
                await Dispatcher.DispatchAsync(async () =>
                {
                    MainMultiWindowView.AddWindow(wd);
                });
            })
        },
        {
            "Debug_Crash", new Command(async () =>
            {
                var type = await DisplayActionSheetAsync("Choose a favor you'd like", "Cancel", null, "Environment.FailFast", "Native(null pointer)", "Managed(NullReferenceException)");
                switch (type)
                {
                    case "Native(null pointer)":
#if ANDROID
                        throw new Java.Lang.NullPointerException("test crash from native code");
#elif WINDOWS
                        IntPtr ptr = IntPtr.Zero;
                        Marshal.WriteInt32(ptr, 42);
#endif
                        break;
                    case "Managed(NullReferenceException)":
                        throw new NullReferenceException("test crash");
                    case "Environment.FailFast":
                        Environment.FailFast("test crash");
                        break;
                }
            })
        },
        {
            "Debug_BackendCrash", new Command(async () =>
            {
                if (IsRemoteProject || !RenderRpcBootstrap.TryGetEditorWorker(out var client, out var exited) || client is null || exited is null)
                {
                    SetStateFail("TestingBackendCrash requires a local out-of-process editor backend.");
                    return;
                }
                if (exited.IsCompleted) return;
                try
                {
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                    await client.TestingBackendCrashAsync(timeout.Token);
                    if (!AlreadyDisappeared) SetStateFail("TestingBackendCrash did not terminate the backend.");
                }
                catch (Exception ex)
                {
                    if (ex is IOException or OperationCanceledException or ObjectDisposedException)
                    {
                        await Task.WhenAny(exited, Task.Delay(2000));
                        if (exited.IsCompletedSuccessfully) return;
                    }
                    Log(ex, "Test render RPC backend crash", this);
                    if (!AlreadyDisappeared) SetStateFail(Localized._ExceptionTemplate(ex));
                }
            })
        },
    };

    private async void ShowMoreOptionsMenu(object? sender, EventArgs e)
    {
        RefreshQuickCommands();
        Dictionary<string, (ICommand? command, object? argument)> actionsPair = MenuBarItems
            .SelectMany(menuBarItem =>
                menuBarItem.OfType<MenuFlyoutItem>()
                    .Where(item => item.Command != null)
                    .Select(item => (
                        Key: $"{menuBarItem.Text} -> {item.Text}",
                        Value: ((ICommand?)item.Command, (object?)item.CommandParameter)
                    ))
            )
            .ToDictionary(x => x.Key, x => x.Value);
        var debugActionsPair = GetDebugCommands();

        var option = await DisplayActionSheetAsync(Localized._Info, Localized._Cancel, null, actionsPair.Keys
            .Concat(SettingsManager.IsBoolSettingTrue("DeveloperMode") ? debugActionsPair.Keys : new List<string>())
            .ToArray());

        if (string.IsNullOrWhiteSpace(option)) return;

        if (actionsPair.TryGetValue(option, out var cmd))
        {
            cmd.command?.Execute(cmd.argument);
        }
        if (debugActionsPair.TryGetValue(option, out var dbgCmd))
        {
            dbgCmd.Execute(null!);
        }
    }


    private async void OnExportedClick(object sender, EventArgs e)
    {
        DraftStructureJSON draft;
        List<AssetItem> assets;
        try
        {
            await PrepareRemotePreviewAssetsAsync(CancellationToken.None);
            if (!IsReadonly) await Save(noSlot: true, throwOnFailure: true);
            var editing = ProjectEditing ?? throw new InvalidOperationException("Editing RPC is unavailable.");
            var state = await editing.GetProjectStateAsync();
            draft = JsonSerializer.Deserialize<DraftStructureJSON>(state.TimelineJson, savingOpts)!;
            assets = JsonSerializer.Deserialize<List<AssetItem>>(state.AssetsJson, savingOpts)!;
        }
        catch (Exception ex)
        {
            Log(ex, "Load saved timeline for rendering", this);
            await DisplayAlertAsync(Localized._Error, Localized.RenderPage_Fail(ex), Localized._OK);
            return;
        }
        var page = new RenderPage(WorkingPath, Math.Max(draft.Duration, draft.AudioDuration), ProjectInfo, draft,
            IsRemoteProject ? null : await HomePage.TryGetActiveRenderJobAsync(WorkingPath), assets, IsRemoteProject)
        {
            RemoteSession = _remoteProjectSession
        };
        // The export page belongs to the same project: mark the navigation so
        // OnNavigatingFrom does not tear down this project's render backend.
        _navigatingToRenderPage = true;
        try
        {
            await Dispatcher.DispatchAsync(async () =>
            {
                Shell.SetTabBarIsVisible(page, false);
                Shell.SetNavBarIsVisible(page, true);
                await Navigation.PushAsync(page);
            });
        }
        finally
        {
            // OnNavigatingFrom captured the flag synchronously before any await,
            // so clearing it here cannot race the project-close decision.
            _navigatingToRenderPage = false;
        }

    }

    // Default preview resolution should match InteractableEditor defaults (1920x1080)
    public int previewWidth = 1920;
    public int previewHeight = 1080;

    private async void SettingsClick(object sender, EventArgs e)
    {
        await ShowAPopup(new DraftSettingPage(this).Content, mode: "dialog", disableScrollWrapping: true);
    }

    private async Task OnDynamicPreviewTargetResolutionChangedAsync()
    {
        DynamicPreviewProvider.CancelClipWarmups();
        if (isPlaying || previewer.HasDynamicPreview)
            await PauseLivePreview();
        else
            await RefreshPreviewFromCurrentProviderAsync();
    }

    private async Task OnPreviewResolutionChangedAsync(string picked)
    {
        var requireCustomResolution = false;
        if (picked == Localized.DraftPage_DynamicPreview)
        {
            UseDynamicPreview = true;
            PreviewSubwindow.Title = $"{Localized.AssetPage_ShowPreview} - {Localized.DraftPage_DynamicPreview}";
        }
        else
        {
            UseDynamicPreview = false;
            PreviewSubwindow.Title = Localized.AssetPage_ShowPreview;
            var parts = picked.Split('x');
            if (parts.Length == 2 &&
               int.TryParse(parts[0].Trim(), out int w1) &&
               int.TryParse(parts[1].Trim(), out int h1))
            {
                SetStatusText(Localized.DraftPage_PrevResultion_Seted(w1, h1));
                previewWidth = w1;
                previewHeight = h1;
            }
            else
            {
                requireCustomResolution = true;
            }
        }

        if (requireCustomResolution)
        {
            var widthInput = await DisplayPromptAsync(Localized._Info, Localized.DraftPage_PrevResultion_Custom_InputWidth, initialValue: "1920");
            var heightInput = await DisplayPromptAsync(Localized._Info, Localized.DraftPage_PrevResultion_Custom_InputHeight, initialValue: "1080");
            if (int.TryParse(widthInput, out int w) && int.TryParse(heightInput, out int h))
            {
                SetStatusText(Localized.DraftPage_PrevResultion_Seted(w, h));
                previewWidth = w;
                previewHeight = h;
            }
        }

        // Clip overlay coordinates are always stored in project resolution.
        ClipEditor.UpdateVideoResolution(ProjectInfo.RelativeWidth, ProjectInfo.RelativeHeight, true);
        FastPreviewEditor.SetVideoSize(ProjectInfo.RelativeWidth, ProjectInfo.RelativeHeight);
        PreviewFormEditor.SetVideoSize(ProjectInfo.RelativeWidth, ProjectInfo.RelativeHeight);

        await Dispatcher.DispatchAsync(() =>
        {
            ClipEditor.SetRealtimePreviewContent(EnsureRealtimePreviewHost());
            LivePreviewPlayer.IsVisible = false;
            if (!UseDynamicPreview)
            {
                ClipEditor.SetStaticPreviewVisible(true);
            }
        });

        ApplyClipEditorPreviewOverlayMode();

        await RefreshPreviewFromCurrentProviderAsync();
        OnPropertyChanged(nameof(UseDynamicPreview));

    }

    private void ZoomOutButton_Clicked(object sender, EventArgs e)
    {
        PerformZoom(1.2);
    }

    private void ZoomResetButton_Clicked(object sender, EventArgs e)
    {
        if (Math.Abs(tracksZoomOffest - 1.0) > 0.0001)
        {
            PerformZoom(1.0 / tracksZoomOffest);
        }
    }

    private void ZoomInButton_Clicked(object sender, EventArgs e)
    {
        PerformZoom(1.0 / 1.2);
    }

    private void InitializeTimelinePinchGesture()
    {
#if !WINDOWS
        var pinch = new PinchGestureRecognizer();
        pinch.PinchUpdated += TimelinePinchUpdated;
        TimelineContentLayout.GestureRecognizers.Add(pinch);
#endif
    }

    private void TimelinePinchUpdated(object? sender, PinchGestureUpdatedEventArgs e)
    {
        if (AlreadyDisappeared) return;
        if (e.Status == GestureStatus.Started)
        {
            BeginTimelinePinch();
        }
        else if (e.Status == GestureStatus.Running)
            PerformZoom(1.0 / e.Scale);
        else if (e.Status is GestureStatus.Completed or GestureStatus.Canceled)
        {
            _timelinePinching = false;
            ScheduleClipPreviewsAfterZoom();
            LogDiagnostic($"[TimelineZoom] Pinch completed at {1.0 / tracksZoomOffest:F2}x.");
        }
    }

    private void BeginTimelinePinch()
    {
        _timelinePinching = true;
        CancelActiveClipInteractionForPinch();
        SuspendClipPreviewsForZoom();
    }

    private void CancelActiveClipInteractionForPinch()
    {
#if WINDOWS
        _panAuthorizedClipId = null;
#endif
        foreach (var clip in Clips.Values.ToArray())
        {
            if (clip.IsGhost || clip.IsShadow) continue;
            if (clip.MovingStatus == ClipMovingStatus.Move)
            {
                HandlePanCanceled(clip.Clip, clip);
            }
            else if (clip.MovingStatus == ClipMovingStatus.Resize && _resizeTiming.Remove(clip.Id, out var before))
            {
                RestoreResizeTiming(clip, before);
                clip.ProjectTiming();
                clip.Clip.BatchCommit();
                clip.MovingStatus = ClipMovingStatus.Free;
                ApplyClipPreview(clip);
                _ = UpdateAdjacencyForTrack();
                UpdateTimelineWidth();
                SetStateOK();
            }
        }
    }

    /// <returns>A meaningless value. This allow to put this method in ... switch { ... => ..., } expression</returns>
    private int PerformZoom(double delta)
    {
        if (AlreadyDisappeared || !double.IsFinite(delta) || delta <= 0) return -1;
        double oldZoom = tracksZoomOffest;
        double newZoom = tracksZoomOffest * delta;

        // Clamp zoom
        if (newZoom < 0.01) newZoom = 0.01;
        if (newZoom > 100) newZoom = 100;

        if (newZoom == oldZoom) return -1;

#if DIAGHUB_ENABLE_TRACE_SYSTEM
        using var zoomMark = new UserMarkRange("Timeline.Zoom", $"zoom={oldZoom}->{newZoom}, clips={Clips.Count}");
#endif
        SuspendClipPreviewsForZoom();
        tracksZoomOffest = newZoom;
        foreach (var clip in Clips.Values)
        {
            if (clip.IsGhost || clip.IsShadow) continue;
            clip.AttachTiming(this);
            clip.ProjectTiming();
        }

        UpdatePlayheadPosition();
        UpdateTimelineWidth();
        _ = UpdateAdjacencyForTrack();
        ScheduleClipPreviewsAfterZoom();
        return -1; //allow to put this method in <var> switch { <case> } expression
    }

    private Size GetScreenSizeInDp()
    {
        var info = DeviceDisplay.MainDisplayInfo;
        double widthDp = info.Width / info.Density;
        double heightDp = info.Height / info.Density;
        return new Size(widthDp, heightDp);
    }


    private CancellationTokenSource? _frameExportCts;
    private Func<Task<IPicture?>>? _imageColorPickerExtension;
    private Func<IPicture, Action<Color>, View?>? _imageColorPickerViewProvider;

    private void RegisterImageColorPickerExtension()
    {
        _imageColorPickerExtension = RenderCurrentFrameForColorPickerAsync;
        _imageColorPickerViewProvider = CreateImageColorPickerView;
        ApplicationAPIBase.Views.Pickers.ColorPicker.ImageColorPickerExtension = _imageColorPickerExtension;
        ApplicationAPIBase.Views.Pickers.ColorPicker.ImageColorPickerViewProvider = _imageColorPickerViewProvider;
    }

    private void UnregisterImageColorPickerExtension()
    {
        if (_imageColorPickerExtension is not null
            && ApplicationAPIBase.Views.Pickers.ColorPicker.ImageColorPickerExtension == _imageColorPickerExtension)
        {
            ApplicationAPIBase.Views.Pickers.ColorPicker.ImageColorPickerExtension = null;
        }
        if (_imageColorPickerViewProvider is not null
            && ApplicationAPIBase.Views.Pickers.ColorPicker.ImageColorPickerViewProvider == _imageColorPickerViewProvider)
        {
            ApplicationAPIBase.Views.Pickers.ColorPicker.ImageColorPickerViewProvider = null;
        }
        _imageColorPickerExtension = null;
        _imageColorPickerViewProvider = null;
    }

    private View? CreateImageColorPickerView(IPicture picture, Action<Color> applyColor)
    {
        IPicture? converted = null;
        var bytePicture = picture;
        if (picture.BitPerPixel != IPicture.PicturePixelMode.BytePicture)
        {
            converted = picture.ToBitPerPixel(IPicture.PicturePixelMode.BytePicture);
            bytePicture = converted;
        }

        int width, height;
        byte[] red, green, blue;
        Half[]? alpha;
        byte[] pngBytes;
        try
        {
            width = bytePicture.Width;
            height = bytePicture.Height;
            if (width <= 0 || height <= 0) return null;

            red = bytePicture.GetSpecificChannel(IPicture.ChannelId.Red) as byte[]
                ?? throw new InvalidDataException("The image does not provide a red channel.");
            green = bytePicture.GetSpecificChannel(IPicture.ChannelId.Green) as byte[]
                ?? throw new InvalidDataException("The image does not provide a green channel.");
            blue = bytePicture.GetSpecificChannel(IPicture.ChannelId.Blue) as byte[]
                ?? throw new InvalidDataException("The image does not provide a blue channel.");
            alpha = bytePicture.HasAlphaChannel
                ? bytePicture.GetSpecificChannel(IPicture.ChannelId.Alpha) as Half[]
                : null;

            using var pngStream = new MemoryStream();
            bytePicture.SaveToPng(pngStream);
            pngBytes = pngStream.ToArray();
        }
        finally
        {
            converted?.Dispose();
        }

        var imageSource = ImageSource.FromStream(() => new MemoryStream(pngBytes, writable: false));
        var editor = new InteractableEditor.InteractableEditor
        {
            HorizontalOptions = LayoutOptions.Fill,
            VerticalOptions = LayoutOptions.Fill,
            BackgroundColor = Colors.Transparent,
            ShowBottomControls = false,
            ShowReferenceLines = false,
            ShowRenderRectOverlay = false,
            AllowClipOutOfBounds = true,
            UseCheckerboardBackground = false,
            EditorCanvasBackground = Color.FromArgb("#FF202020")
        };
        editor.Init(() => Task.CompletedTask, width, height);
        editor.UpdateVideoResolution(width, height);
        editor.SetStaticPreviewFrame(new PreviewFrameSource("", width, height, PreviewPixelFormat.EncodedImage, false), imageSource);
        editor.SetStaticPreviewVisible(true);
        editor.ConfigureOverviewImageSource(() => Task.FromResult<ImageSource?>(imageSource));

        var pickElementId = Guid.NewGuid();
        const string eyedropperHandleId = "Eyedropper";
        double pickX = 0.5d, pickY = 0.5d;
        double dragStartX = 0d, dragStartY = 0d;

        void PickAt(double normalizedX, double normalizedY)
        {
            var px = Math.Clamp((int)(normalizedX * width), 0, width - 1);
            var py = Math.Clamp((int)(normalizedY * height), 0, height - 1);
            var index = (py * width) + px;
            if (index < 0 || index >= red.Length || index >= green.Length || index >= blue.Length) return;
            var pixelAlpha = alpha is not null && index < alpha.Length && Half.IsFinite(alpha[index])
                ? Math.Clamp((double)alpha[index], 0d, 1d)
                : 1d;
            applyColor(Color.FromRgba(red[index] / 255d, green[index] / 255d, blue[index] / 255d, pixelAlpha));
        }

        var pickElement = new ColorPickerPickElement
        {
            Id = pickElementId,
            DisplayName = "Color Picker",
            LogicalRect = new InteractiveRect(0, 0, width, height),
            Capabilities = new InteractiveElementCapabilities(
                CanMove: false,
                CanResizeHorizontally: false,
                CanResizeVertically: false,
                AllowFreeScale: false,
                CanSnapWhileMoving: false,
                CanSnapWhileResizing: false,
                AllowOutOfBounds: false),
            IsVisible = true,
            Layer = 0
        };

        var editorInterface = (IInteractableEditor)editor;
        editorInterface.ConfigureElementClicked((elementId, position) =>
        {
            if (elementId == pickElementId)
            {
                pickX = Math.Clamp(position.NormalizedX, 0d, 1d);
                pickY = Math.Clamp(position.NormalizedY, 0d, 1d);
                PickAt(pickX, pickY);
                editor.RefreshCustomHandleVisuals(pickElementId);
            }
            return Task.CompletedTask;
        });
        editorInterface.ConfigureCustomHandles(
            elementId =>
            {
                if (elementId != pickElementId) return [];
                return [new CustomHandleDescriptor(eyedropperHandleId, (float)pickX, (float)pickY, Colors.White, 26, CreateEyedropperHandleView)];
            },
            (elementId, handleId, args, context) =>
            {
                if (elementId != pickElementId || handleId != eyedropperHandleId) return;
                switch (args.StatusType)
                {
                    case GestureStatus.Started:
                        dragStartX = pickX;
                        dragStartY = pickY;
                        break;
                    case GestureStatus.Running:
                        if (!double.IsFinite(args.TotalX) || !double.IsFinite(args.TotalY)) return;
                        pickX = Math.Clamp(dragStartX + context.DeltaXToNormalized(args.TotalX), 0d, 1d);
                        pickY = Math.Clamp(dragStartY + context.DeltaYToNormalized(args.TotalY), 0d, 1d);
                        // 拖动过程中只移动滴管位置，松手后再提交取色结果，避免高频刷新颜色导致卡顿。
                        break;
                    case GestureStatus.Completed:
                    case GestureStatus.Canceled:
                        PickAt(pickX, pickY);
                        break;
                }
            });
        editorInterface.SetInteractiveElements([pickElement]);
        editorInterface.SetSelectedElement(pickElementId);
        return editor;
    }

    private static View CreateEyedropperHandleView() => new Grid
    {
        Children =
        {
            new Border
            {
                Stroke = Colors.White,
                StrokeThickness = 2,
                BackgroundColor = Color.FromArgb("#66000000"),
                StrokeShape = new RoundRectangle { CornerRadius = 13 }
            },
            new Border
            {
                WidthRequest = 6,
                HeightRequest = 6,
                StrokeThickness = 0,
                BackgroundColor = Colors.White,
                StrokeShape = new RoundRectangle { CornerRadius = 3 },
                HorizontalOptions = LayoutOptions.Center,
                VerticalOptions = LayoutOptions.Center,
                InputTransparent = true
            }
        }
    };

    private sealed class ColorPickerPickElement : IInteractableElement
    {
        public Guid Id { get; init; }
        public string DisplayName { get; init; } = string.Empty;
        public InteractiveRect LogicalRect { get; set; }
        public InteractiveElementCapabilities Capabilities { get; init; }
        public bool IsVisible { get; init; } = true;
        public int Layer { get; init; }
        public bool IsSelected { get; set; }
    }

    private async Task<IPicture?> RenderCurrentFrameForColorPickerAsync()
    {
        if (AlreadyDisappeared) return null;

        uint frame = (uint)Math.Max(0, _currentFrame);
        if (ProjectDuration > 0 && frame >= ProjectDuration) frame = ProjectDuration - 1;

        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        if (isPlaying || previewer.HasDynamicPreview) await PauseLivePreview();
        if (AlreadyDisappeared) return null;
        await PrepareRemotePreviewAssetsAsync(CancellationToken.None);
        if (AlreadyDisappeared) return null;

        using (new PreviewBusyScope(this))
        {
            var (_, path) = await previewer.RenderPngPreviewAsync(frame, ProjectInfo.RelativeWidth,
                ProjectInfo.RelativeHeight, null, cts.Token);
            using var stream = File.OpenRead(path);
            if (!PictureExtensions.SharedPngPictureDecoder.TryLoad(stream, out IPicture? picture) || picture is null)
            {
                throw new InvalidDataException("The rendered frame is not a valid PNG picture.");
            }
            return picture;
        }
    }

    private async Task ExportCurrentFrameAsync(bool selectedClipOnly)
    {
        if (AlreadyDisappeared || _frameExportCts is not null) return;
        uint frame = (uint)Math.Max(0, _currentFrame);
        Guid? clipId = null;
        if (selectedClipOnly)
        {
            if (_selectedClipIds.Count != 1 || _selected is null)
            {
                SetStateWarn(Localized.DraftPage_SelectExactlyOneToContinue);
                return;
            }
            if (_selected.ClipType is ClipMode.AudioClip or ClipMode.MarkingClip)
            {
                SetStateWarn(Localized.DraftPage_ExportFrame_NoVisual);
                return;
            }
            if (!_selected.IsClipFallInRange(frame, this))
            {
                SetStateWarn(Localized.DraftPage_ExportFrame_OutsideClip);
                return;
            }
            clipId = _selected.Id;
        }
        else if (frame >= ProjectDuration)
        {
            SetStateWarn(Localized.DraftPage_ExportFrame_OutsideProject);
            return;
        }

        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        _frameExportCts = cts;
        try
        {
            if (isPlaying || previewer.HasDynamicPreview) await PauseLivePreview();
            if (AlreadyDisappeared) return;
            SetStateBusy(Localized.DraftPage_RenderOneFrame((int)frame, TimeSpan.FromSeconds(frame * SecondsPerFrame)));
            await PrepareRemotePreviewAssetsAsync(CancellationToken.None);
            RenderArtifact artifact;
            string path;
            using (new PreviewBusyScope(this))
            {
                var result = await previewer.RenderPngPreviewAsync(frame, ProjectInfo.RelativeWidth,
                    ProjectInfo.RelativeHeight, clipId, cts.Token);
                artifact = result.Artifact;
                var directory = Path.Combine(FileSystem.CacheDirectory, "sharing-root", "FrameExports", Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(directory);
                path = Path.Combine(directory, clipId is { } id ? $"clip-{id:N}-frame-{frame}.png" : $"frame-{frame}.png");
                using var source = File.OpenRead(result.Path);
                using var destination = File.Create(path);
                await source.CopyToAsync(destination, cts.Token);
            }
            if (AlreadyDisappeared) return;
            Log($"Exported frame {frame}, clip={clipId}, size={artifact.Width}x{artifact.Height}, cacheHit={artifact.CacheHit}.");
            SetStateOK(Localized._Done);
            await ShowExportedFramePopupAsync(path, frame, artifact, selectedClipOnly);
        }
        catch (OperationCanceledException) when (AlreadyDisappeared) { }
        catch (Exception ex)
        {
            Log(ex, $"Export frame {frame}, clip={clipId}", this);
            if (!AlreadyDisappeared)
            {
                SetStateFail(Localized.DraftPage_RenderFail(frame, ex));
                await DisplayAlertAsync(Localized._Error, Localized.DraftPage_RenderFail(frame, ex), Localized._OK);
            }
        }
        finally
        {
            _frameExportCts = null;
        }
    }

    private async Task ShowExportedFramePopupAsync(string path, uint frame, RenderArtifact artifact, bool selectedClipOnly)
    {
        var title = selectedClipOnly ? Localized.DraftPage_MenuBar_Clip_ExportSelectedClipFrame
            : Localized.DraftPage_MenuBar_Clip_ExportCurrentFrame;
        var feedback = new Label { HorizontalTextAlignment = TextAlignment.Center, IsVisible = false };
        var actions = new FlexLayout { JustifyContent = FlexJustify.Center, Wrap = FlexWrap.Wrap };
        void AddAction(string text, Func<Task> action)
        {
            var button = new Button { Text = text, Margin = new Thickness(4) };
            button.Clicked += async (_, _) =>
            {
                actions.IsEnabled = false;
                feedback.IsVisible = false;
                try { await action(); }
                catch (OperationCanceledException) { }
                catch (Exception ex)
                {
                    Log(ex, $"Frame export action: {text}", this);
                    feedback.Text = Localized.DraftPage_ExportFrame_ActionFailed(ex);
                    feedback.IsVisible = true;
                }
                finally { actions.IsEnabled = true; }
            };
            actions.Add(button);
        }

        AddAction(Localized._Save, async () =>
        {
            using var stream = File.OpenRead(path);
            var result = await FileSaver.Default.SaveAsync(Path.GetFileName(path), stream);
            if (result.IsCancelled) return;
            result.EnsureSuccess();
            feedback.Text = Localized._Done;
            feedback.IsVisible = true;
        });
        AddAction(Localized.DraftPage_ExportFrame_Share, async () =>
            await Share.RequestAsync(new ShareFileRequest
            {
                Title = title,
                File = new ShareFile(path, "image/png"),
                PresentationSourceBounds = new Rect(Width / 2, Height / 2, 1, 1)
            }));
        AddAction(Localized.DraftPage_ExportFrame_CopyToClipboard, async () =>
        {
            await CopyExportedFrameToClipboardAsync(path);
            feedback.Text = Localized._Done;
            feedback.IsVisible = true;
        });

        var close = new Button { Text = "×", Padding = 0, WidthRequest = 36, HeightRequest = 36 };
        SemanticProperties.SetDescription(close, Localized.DraftPage_MenuBar_Edit_ClosePopup);
        close.Clicked += async (_, _) => await HidePopup(true);
        var header = new Grid { ColumnDefinitions = { new(GridLength.Star), new(GridLength.Auto) }, ColumnSpacing = 8 };
        header.Add(new Label { Text = title, FontAttributes = FontAttributes.Bold, VerticalOptions = LayoutOptions.Center });
        header.Add(close, 1);
        var content = new Grid
        {
            RowDefinitions = { new(GridLength.Auto), new(GridLength.Star), new(GridLength.Auto), new(GridLength.Auto), new(GridLength.Auto) },
            RowSpacing = 8,
            Padding = 4
        };
        content.Add(header);
        content.Add(new Image { Source = ImageSource.FromFile(path), Aspect = Aspect.AspectFit }, 0, 1);
        content.Add(new Label
        {
            Text = Localized.DraftPage_ExportFrame_Info(frame, artifact.Width, artifact.Height),
            HorizontalTextAlignment = TextAlignment.Center
        }, 0, 2);
        content.Add(actions, 0, 3);
        content.Add(feedback, 0, 4);
        await ShowAPopup(content, mode: "dialog", disableScrollWrapping: true);
    }

    private static async Task CopyExportedFrameToClipboardAsync(string path)
    {
#if WINDOWS
        var data = new Windows.ApplicationModel.DataTransfer.DataPackage();
        data.SetBitmap(Windows.Storage.Streams.RandomAccessStreamReference.CreateFromFile(
            await Windows.Storage.StorageFile.GetFileFromPathAsync(path)));
        Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(data);
        Windows.ApplicationModel.DataTransfer.Clipboard.Flush();
#elif ANDROID
        var context = Android.App.Application.Context;
        using var file = new Java.IO.File(path);
        using var uri = AndroidX.Core.Content.FileProvider.GetUriForFile(context, context.PackageName + ".fileProvider", file);
        var clipboard = (Android.Content.ClipboardManager?)context.GetSystemService(Android.Content.Context.ClipboardService)
            ?? throw new InvalidOperationException("The clipboard is unavailable.");
        clipboard.PrimaryClip = Android.Content.ClipData.NewUri(context.ContentResolver, Path.GetFileName(path), uri);
#elif iDevices
        using var data = Foundation.NSData.FromFile(path);
        UIKit.UIPasteboard.General.SetData(data, "public.png");
#elif LINUX
        using var texture = Gdk.Texture.NewFromFilename(path);
        var display = Gdk.Display.GetDefault() ?? throw new InvalidOperationException("The display is unavailable.");
        display.GetClipboard().SetTexture(texture);
#else
        throw new PlatformNotSupportedException("Image clipboard is unavailable on this platform.");
#endif
    }


    #endregion

    #region events
    protected override async void OnNavigatedTo(NavigatedToEventArgs e)
    {
#if ANDROID
        if (e.PreviousPage is Platforms.Android.AndroidWorkerLaunchPage) return;
#endif
#if WINDOWS
        if (e.PreviousPage is SubtitleRecognitionPage) return;
#endif
        if (e.WasPreviousPageACommunityToolkitPopupPage() || e.PreviousPage is GuiBatchPage) return;
        base.OnNavigatedTo(e);
        UpdateExternalRpcUi(ExternalRpcPipeSettings.Load(MauiProgram.BasicDataPath).AllowExternalRPC);
        if (AlreadyDisappeared)
        {
            Log($"FATAL: DraftPage has been appeared again since disappeared. \r\nStackTrace:{Environment.StackTrace}", "fatal");
            await Task.Delay(500);
            await Navigation.PopAsync();
            Content = new Label
            {
                Text = "You shouldn't see this page because of AlreadyDisappeared is true. Summit a issue about this in our repo.",
                HorizontalOptions = LayoutOptions.Center,
                VerticalOptions = LayoutOptions.Center
            };

            return;
        }

        await PostInit();

        var size = GetScreenSizeInDp();
        LogDiagnostic($"Window size on appearing: {size.Width:F0} x {size.Height:F0} (DIP)");
        await Task.Delay(50);

        var w = this.Window?.Width ?? 0;
        var h = this.Window?.Height ?? 0;
        WindowSize = new Size(w, h);

        OverlayLayer.InputTransparent = popupShowingDirection == "none";
        RightContentBorder.Content = CreatePropertiesPlaceholder(Localized.DraftPage_PropertyPanel_SelectToContinue);
        CurrentPlayheadLabel.Text = $"00:00.00 / {TimeSpan.FromSeconds(ProjectDuration * SecondsPerFrame):mm\\:ss\\.ff}";

    }

    protected override async void OnNavigatingFrom(NavigatingFromEventArgs e)
    {
#if ANDROID
        if (e.DestinationPage is Platforms.Android.AndroidWorkerLaunchPage)
        {
            base.OnNavigatingFrom(e);
            return;
        }
#endif
#if WINDOWS
        if (_subtitleRecognitionPage is not null && e.DestinationPage == _subtitleRecognitionPage)
        {
            base.OnNavigatingFrom(e);
            return;
        }
#endif
        if (e.IsDestinationPageACommunityToolkitPopupPage() || e.DestinationPage is GuiBatchPage or AssetTransferPage)
        {
            base.OnNavigatingFrom(e);
            return;
        }
#if WINDOWS
        _subtitleRecognitionPage?.CancelRecognition();
#endif
        // Capture before any await: the flag is only meaningful at the moment the
        // navigation begins. True when leaving for the export page (same project);
        // false when the project is actually being closed (back to HomePage/exit).
        bool leavingProject = !_navigatingToRenderPage;
        if (_previewFormFullScreen) SetPreviewFormFullScreen(false);
#if WINDOWS
        DisableExternalRpcCloseConfirmation();
#endif
        try
        {
            _workspaceWindowHost.SaveLayout(freeze: true);
        }
        catch (Exception ex)
        {
            Log(ex, "Save window layout", this);
        }

        try
        {
            Content = new VerticalStackLayout
            {
                HorizontalOptions = LayoutOptions.Center,
                VerticalOptions = LayoutOptions.Center,
                Children =
                {
                    new ActivityIndicator
                    {
                        IsRunning = true
                    },
                    new Label
                    {
                        Text = ExitNoSave ? Localized.DraftPage_Processing : Localized.DraftPage_SavingChanges,
                        HorizontalTextAlignment = TextAlignment.Center,
                        Margin = new Thickness(0,10,0,0)
                    }
                }
            };
            MenuBarItems.Clear();
            App.Current?.Windows?[0]?.Title = Localized.AppBrand;

            await Task.Delay(120);


        }
        catch
        {
            //the window maybe closed; just ignore any exception here
        }
        AlreadyDisappeared = true;
        await CloseAllMobileWindowModalsAsync();
        UnsubscribeMobileModalPopped();
        UnregisterImageColorPickerExtension();
        if (_localEditingMonitorCts is not null)
        {
            try { _localEditingMonitorCts.Cancel(); } catch (ObjectDisposedException) { }
            _localEditingMonitorCts.Dispose();
            _localEditingMonitorCts = null;
        }
        if (_remoteHttpRpcServer is not null)
        {
            try { await _remoteHttpRpcServer.DisposeAsync(); } catch (Exception ex) { Log(ex, "Stop remote HTTP RPC server", this); }
            _remoteHttpRpcServer = null;
        }
        if (_remoteHttpRpcEditingState is not null)
        {
            try { await _remoteHttpRpcEditingState.DisposeAsync(); } catch (Exception ex) { Log(ex, "Stop remote HTTP RPC editing state", this); }
            _remoteHttpRpcEditingState = null;
        }
        _remoteSaveCancellation?.Cancel();
        ScriptTemplateRunner.Cancel(this);
        if (PendingScriptTemplate is { } pendingScript) await pendingScript.DisposeAsync();
        StopAdaptiveFormMonitoring();
        await CloseGuiBatchAsync();
        StopRenderBackendWatchdog();
        _previewFormSeekCts?.Cancel();
        CancelDynamicPreview();
        try { _renderOneFrameCts?.Cancel(); } catch (ObjectDisposedException) { }
        await _renderBackendRestartLock.WaitAsync();
        _renderBackendRestartLock.Release();
        if (isPlaying || previewer.HasDynamicPreview) await PauseLivePreview(refreshPreview: false);
        if (leavingProject && IsSessionSlave && ProjectEditing is { } slaveEditing)
        {
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await slaveEditing.ReleaseClipLocksAsync(new() { Rollback = ExitNoSave }, timeout.Token);
            }
            catch (Exception ex) { Log(ex, "Release slave clip locks on exit", this); }
        }
        else if (leavingProject && ExitNoSave && ProjectEditing is { } editing)
        {
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await editing.CancelPendingSaveAsync(timeout.Token);
            }
            catch (Exception ex) { Log(ex, "Cancel pending editing project saves", this); }
        }
        _frameExportCts?.Cancel();
        CancelVectorHandleDrags();
        StopRemoteProjectMonitor();
        CancelPendingClipPlacement();
        foreach (var (_, cts) in _perClipThumbCts)
        {
            try { cts.Cancel(); } catch { }
        }
        _perClipThumbCts.Clear();
        ClearClipPreviews();
        await HidePopup();

        try
        {
            // MultiWindowItems can be detached from MainMultiWindowView and hosted
            // by native OS windows. Close them before replacing this page's visual
            // tree so their content cannot call back into a disposed DraftPage.
            MainMultiWindowView.CloseStandaloneWindows();
        }
        catch (Exception ex)
        {
            Log(ex, "Close standalone draft windows", this);
        }


        if (this.Window is not null)
        {
            this.Window.SizeChanged -= Window_SizeChanged;
        }
        OverlayLayer.SizeChanged -= OverlayLayer_SizeChanged;
        ((VisualElement)PreviewFormEditor).SizeChanged -= PreviewSurface_SizeChanged;
        MainMultiWindowView.SizeChanged -= MainMultiWindowView_SizeChanged;
        MyLoggerExtensions.OnExceptionLog -= MyLoggerExtensions_OnExceptionLog;

        foreach (var item in PluginManager.LoadedPlugins)
        {
            try
            {
                ProjectInfo = item.Value.OnProjectClose(ProjectInfo) ?? ProjectInfo;
            }
            catch (Exception ex)
            {
                Log(ex, $"plugin {item.Value.Name} OnProjectClose", this);
            }
        }

        try
        {
            if (leavingProject && !ExitNoSave && !IsSessionSlave) await Save(true);
            if (_remoteProjectSession is not null)
            {
                await CloseRemoteRenderSessionAsync();
                previewer.CleanupMaterializedPreviews();
                if (leavingProject) await _remoteProjectSession.CloseAsync();
            }
            else if (leavingProject && !_remoteSessionDetached)
            {
                try
                {
                    await RenderRpcBootstrap.Client.CloseProjectAsync(previewer.RenderSessionId);
                }
                catch (Exception ex)
                {
                    Log(ex, "Close render RPC project session", this);
                }
            }
            if (leavingProject)
            {
                DynamicPreviewProvider.CancelClipWarmups();
                if (!IsRemoteProject)
                {
                    previewer.CleanupMaterializedPreviews();
                    if (!_remoteSessionDetached)
                    {
                        try { await RenderRpcBootstrap.DisposeAsync(); }
                        catch (Exception ex) { Log(ex, "Dispose render RPC backend", this); }
                    }
                }
                ProjectCachePaths.Forget(previewer.ProjectRoot);
                try
                {
                    if (_embeddedResourcesPage is not null) await _embeddedResourcesPage.DisposeEmbeddedAsync();
                    await _workspaceWindowHost.DisposeAsync();
                    await _workspace.DisposeAsync();
                }
                catch (Exception ex) { Log(ex, "Dispose workspace", this); }
            }
            App.Current?.Windows?[0]?.Title = Localized.AppBrand;
            TouchProjectFolder();
            base.OnNavigatingFrom(e);

        }
        catch (Exception ex)
        {
            Log(ex, "Save on exit", this);
            try
            {
                await (App.Current?.Windows?[0].Page?.DisplayAlertAsync(Localized._Error, Localized.DraftPage_CannotSave_Exception(ex), Localized._OK) ?? Task.CompletedTask);
            }
            catch { }
        }
        finally
        {
            if (leavingProject)
            {
                if (_remoteProjectSession is { } remote)
                {
#if WINDOWS || LINUX
                    LocalDaemon.SetCrashRestartTargetActive(false);
#endif
                    try { await remote.CloseAsync(); }
                    catch (Exception ex) { Log(ex, "Close remote project", this); }
#if WINDOWS || LINUX
                    if (!remote.IsLocalDaemon && LocalDaemon.IsEnabled)
                    {
                        var crashRestartEnabled = !(MauiProgram.NoCrashHandler || SettingsManager.IsBoolSettingTrue("General_NoRebootAfterCrash") || Debugger.IsAttached);
                        try { await LocalDaemon.EnsureStartedAsync(hostProcessId: Environment.ProcessId, projectIdentifier: "", crashRestartEnabled: crashRestartEnabled); }
                        catch (Exception ex) { Log(ex, "Clear remote crash restart target", this); }
                    }
#endif
                }
                else if (!_remoteSessionDetached)
                {
                    try { await EditingRpcBootstrap.DisposeAsync(WorkingPath); }
                    catch (Exception ex) { Log(ex, "Close local project", this); }
                    await ProjectExternalSourceService.CloseAsync(WorkingPath);
                }
                if (!_remoteSessionDetached)
                {
#if WINDOWS
                    projectFrameCut.Helper.CrashHandler.StopHandler();
#endif
                    await ProjectPluginService.UnloadProjectPluginsAsync();
#if WINDOWS
                    try { Platforms.Windows.WindowsPluginIsolationPlatform.ClearCurrentProjectLink(WorkingPath); }
                    catch (Exception ex) { Log(ex, "remove current project directory link", this); }
#endif
                }
            }
        }

    }

    internal void SaveProjectThumbnailBeforeExit()
    {
        try
        {
            if (IsRemoteProject || _remoteSessionDetached || string.IsNullOrWhiteSpace(WorkingPath)) return;

            var projectThumbPath = ProjectInfo.ThumbPath;
            var destPath = Path.Combine(WorkingPath, "cover.png");
            var tempPath = $"{destPath}.{Guid.NewGuid():N}.tmp";
            try
            {
                if (!string.IsNullOrWhiteSpace(projectThumbPath) && File.Exists(projectThumbPath))
                    File.Copy(projectThumbPath, tempPath, true);
                else
                {
                    var framePath = previewer.TryRenderFrame(0U, 1280, 720);
                    if (framePath is null) return;
                    File.Copy(framePath, tempPath, true);
                }
                File.Move(tempPath, destPath, true);
                LogDiagnostic($"Project thumbnail saved before exit: {destPath}");
            }
            finally
            {
                try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
            }
        }
        catch (Exception ex)
        {
            Log(ex, "Save project thumbnail before exit", this);
        }
    }

    private void TouchProjectFolder()
    {
        if (IsRemoteProject || _remoteSessionDetached) return;
        try
        {
            if (!string.IsNullOrWhiteSpace(WorkingPath) && Directory.Exists(WorkingPath))
                Directory.SetLastWriteTimeUtc(WorkingPath, DateTime.UtcNow);
        }
        catch { }
    }

    public async void Window_SizeChanged(object? sender, EventArgs e)
    {
#if ANDROID
        ApplyAndroidNavigationBarInset();
#endif
        if (IsPreviewForm) UpdatePreviewFormFullScreenButton();
        double w = this.Window?.Width ?? 0;
        double h = this.Window?.Height ?? 0;
        WindowSize = new(w, h);
        LogDiagnostic($"Window size changed: {w:F0} x {h:F0} (DIP)");
        ReAdjustPopupForWindowSize();
        SyncPreviewSurfaceSize();
        UpdateTrackHeaderLayoutForViewport();
        UpdateTimelineWidth();
        UpdatePlayheadPosition();
        ApplyDefaultMainMultiWindowLayout();
    }

    private void OverlayLayer_SizeChanged(object? sender, EventArgs e)
    {
        UpdateQuickAddLayout();
        UpdateDraftContextMenuLayout();
        ReAdjustPopupForWindowSize();
    }

    protected override void OnAppearing()
    {
        base.OnAppearing();
#if ANDROID
        // 项目页面沉浸：隐藏底部导航栏，内容占满整屏（上滑可临时呼出）
        Platforms.Android.MainActivity.SetNavigationBarHidden(true);
        ApplyAndroidNavigationBarInset();
#endif
    }

    protected override void OnDisappearing()
    {
#if ANDROID
        // 离开项目页面（回到带底部 TabBar 的页面）时恢复系统导航栏
        Platforms.Android.MainActivity.SetNavigationBarHidden(false);
#endif
        base.OnDisappearing();
    }

#if ANDROID
    // 安卓上内容会画到屏幕底部，底部状态栏需要自己让开系统手势条，避免文字被小白条压住
    private void ApplyAndroidNavigationBarInset()
    {
        var inset = Platforms.Android.MainActivity.GetNavigationBarInset();
        var rowHeight = 25 + inset;
        if (Math.Abs(BottomStatusBarRow.Height.Value - rowHeight) > 0.1)
            BottomStatusBarRow.Height = new GridLength(rowHeight);
        var padding = BottomStatusBarHost.Padding;
        if (Math.Abs(padding.Bottom - inset) < 0.1) return;
        BottomStatusBarHost.Padding = new Thickness(padding.Left, padding.Top, padding.Right, inset);
    }
#endif

    private void MainMultiWindowView_SizeChanged(object? sender, EventArgs e)
    {
        if (!AlreadyDisappeared) ApplyDefaultMainMultiWindowLayout();
    }

    private bool ignoreRunningTasks = false;

    protected override bool OnBackButtonPressed()
    {
        if (IsGuiBatchOverlayVisible) return true;
        if (!AllowExit) return true;
        if (!ignoreRunningTasks && RunningTasks.Any(c => !c.Value.InnerTask.IsCompleted))
        {
            Dispatcher.Dispatch(async () =>
            {
                await Task.Delay(250);
                ignoreRunningTasks = await DisplayAlertAsync(Localized._Warn, Localized.DraftPage_EverythingFine, Localized._Confirm, Localized._Cancel);
            });
            return false;
        }
        if (Window is not null) Window?.SizeChanged -= Window_SizeChanged;
        if (ProjectPageOnlyMode) Environment.Exit(0);
        else Navigation.PopToRootAsync();
        return true;
    }

    private void MyLoggerExtensions_OnExceptionLog(Exception obj)
    {
        //Log($"MyLoggerExtensions_OnExceptionLog Received an exception:{obj}", "error");
        SetStateFail(Localized._ExceptionTemplate(obj));
    }


    private void TimelineScrollView_HandlerChanging(object? sender, HandlerChangingEventArgs e)
    {
#if WINDOWS
        if (e.OldHandler?.PlatformView is Microsoft.UI.Xaml.Controls.ScrollViewer sv)
        {
            sv.ViewChanging -= OnTimelineScrollViewChanging;
            sv.Loaded -= OnTimelineScrollViewerLoaded;
            if (_timelineWheelSurfaces.Remove(sv, out var content))
                content.PointerWheelChanged -= OnTimelineScrollViewPointerWheelChanged;
            sv.RemoveHandler(Microsoft.UI.Xaml.UIElement.PointerWheelChangedEvent,
                new Microsoft.UI.Xaml.Input.PointerEventHandler(OnTimelineScrollViewPointerWheelChanged));
            if (ReferenceEquals(_timelineTouchViewer, sv)) DetachTimelineTouchInput();
        }
#endif
    }

    private void TimelineScrollView_HandlerChanged(object? sender, EventArgs e)
    {
#if WINDOWS
        if (sender is not ScrollView view || view.Handler?.PlatformView is not Microsoft.UI.Xaml.Controls.ScrollViewer sv) return;
        sv.ViewChanging -= OnTimelineScrollViewChanging;
        sv.ViewChanging += OnTimelineScrollViewChanging;
        sv.Loaded -= OnTimelineScrollViewerLoaded;
        sv.Loaded += OnTimelineScrollViewerLoaded;
        AttachTimelineWheelSurface(sv);
        if (view.Orientation != ScrollOrientation.Horizontal) return;
        AttachTimelineTouchInput(sv);
        sv.VerticalScrollMode = Microsoft.UI.Xaml.Controls.ScrollMode.Disabled;
        sv.VerticalScrollBarVisibility = Microsoft.UI.Xaml.Controls.ScrollBarVisibility.Disabled;
        sv.IsVerticalScrollChainingEnabled = true;
        sv.RemoveHandler(Microsoft.UI.Xaml.UIElement.PointerWheelChangedEvent,
            new Microsoft.UI.Xaml.Input.PointerEventHandler(OnTimelineScrollViewPointerWheelChanged));
#endif
    }

#if WINDOWS
    private readonly Dictionary<Microsoft.UI.Xaml.Controls.ScrollViewer, Microsoft.UI.Xaml.UIElement> _timelineWheelSurfaces = [];
    private double _pendingTimelineWheelX;
    private double _pendingTimelineWheelY;
    private double _pendingTimelineWheelZoom;
    private bool _timelineWheelUpdateQueued;
    private long _lastTimelineWheelLog;
    private long _lastTimelineInertiaLog;

    private void OnTimelineScrollViewerLoaded(object sender, Microsoft.UI.Xaml.RoutedEventArgs e)
    {
        if (sender is Microsoft.UI.Xaml.Controls.ScrollViewer sv) AttachTimelineWheelSurface(sv);
    }

    private void AttachTimelineTouchInput(Microsoft.UI.Xaml.Controls.ScrollViewer sv)
    {
        if (ReferenceEquals(_timelineTouchViewer, sv)) return;
        DetachTimelineTouchInput();
        _timelineTouchViewer = sv;
        sv.AddHandler(Microsoft.UI.Xaml.UIElement.PointerPressedEvent,
            new Microsoft.UI.Xaml.Input.PointerEventHandler(OnTimelineTouchPointerPressed), true);
        sv.AddHandler(Microsoft.UI.Xaml.UIElement.PointerMovedEvent,
            new Microsoft.UI.Xaml.Input.PointerEventHandler(OnTimelineTouchPointerMoved), true);
        sv.AddHandler(Microsoft.UI.Xaml.UIElement.PointerReleasedEvent,
            new Microsoft.UI.Xaml.Input.PointerEventHandler(OnTimelineTouchPointerEnded), true);
        sv.AddHandler(Microsoft.UI.Xaml.UIElement.PointerCanceledEvent,
            new Microsoft.UI.Xaml.Input.PointerEventHandler(OnTimelineTouchPointerEnded), true);
    }

    private void DetachTimelineTouchInput()
    {
        var sv = _timelineTouchViewer;
        if (sv is null) return;
        sv.RemoveHandler(Microsoft.UI.Xaml.UIElement.PointerPressedEvent,
            new Microsoft.UI.Xaml.Input.PointerEventHandler(OnTimelineTouchPointerPressed));
        sv.RemoveHandler(Microsoft.UI.Xaml.UIElement.PointerMovedEvent,
            new Microsoft.UI.Xaml.Input.PointerEventHandler(OnTimelineTouchPointerMoved));
        sv.RemoveHandler(Microsoft.UI.Xaml.UIElement.PointerReleasedEvent,
            new Microsoft.UI.Xaml.Input.PointerEventHandler(OnTimelineTouchPointerEnded));
        sv.RemoveHandler(Microsoft.UI.Xaml.UIElement.PointerCanceledEvent,
            new Microsoft.UI.Xaml.Input.PointerEventHandler(OnTimelineTouchPointerEnded));
        ResetTimelineTouchInput(false);
        _timelineTouchViewer = null;
    }

    private void OnTimelineTouchPointerPressed(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        if (AlreadyDisappeared || e.Pointer.PointerDeviceType != Microsoft.UI.Input.PointerDeviceType.Touch) return;
        var sv = _timelineTouchViewer;
        if (sv is null) return;

        uint id = e.Pointer.PointerId;
        _timelineTouchPoints[id] = e.GetCurrentPoint(sv).Position;
        _timelineTouchPointers[id] = e.Pointer;
        if (_timelinePinching)
        {
            sv.CapturePointer(e.Pointer);
            if (!_timelineTouchZoomActive && _timelineTouchPoints.Count >= 2)
            {
                _timelineTouchZoomActive = true;
                BeginTimelineTouchZoom();
            }
            e.Handled = true;
            return;
        }

        if (_timelineTouchPoints.Count < 2) return;
        _panAuthorizedClipId = null;
        BeginTimelinePinch();
        DisableTimelineTouchScrolling(sv);
        foreach (var pointer in _timelineTouchPointers.Values) sv.CapturePointer(pointer);
        _timelineTouchZoomActive = true;
        BeginTimelineTouchZoom();
        e.Handled = true;
        LogDiagnostic($"[TimelineZoom] Touch pinch started, touches={_timelineTouchPoints.Count}.");
    }

    private void OnTimelineTouchPointerMoved(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        if (_timelineTouchPoints.Count == 0) return;
        var sv = _timelineTouchViewer;
        if (sv is null || !_timelineTouchPoints.ContainsKey(e.Pointer.PointerId)) return;
        _timelineTouchPoints[e.Pointer.PointerId] = e.GetCurrentPoint(sv).Position;
        if (!_timelineTouchZoomActive
            || !_timelineTouchPoints.TryGetValue(_timelinePinchPointerA, out var a)
            || !_timelineTouchPoints.TryGetValue(_timelinePinchPointerB, out var b)) return;

        double distance = GetTouchDistance(a, b);
        if (distance < 1d || _timelinePinchStartDistance < 1d) return;
        double targetZoom = Math.Clamp(_timelinePinchStartZoom * _timelinePinchStartDistance / distance, 0.01d, 100d);
        if (Math.Abs(targetZoom - tracksZoomOffest) > 1e-6)
            PerformZoom(targetZoom / tracksZoomOffest);
        e.Handled = true;
    }

    private void OnTimelineTouchPointerEnded(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        uint id = e.Pointer.PointerId;
        if (!_timelineTouchPoints.Remove(id)) return;
        _timelineTouchPointers.Remove(id);
        if (!_timelinePinching) return;

        if (_timelineTouchPoints.Count == 0)
        {
            e.Handled = true;
            ResetTimelineTouchInput(true);
            LogDiagnostic($"[TimelineZoom] Touch pinch completed at {1.0 / tracksZoomOffest:F2}x.");
            return;
        }
        if (_timelineTouchZoomActive && (id == _timelinePinchPointerA || id == _timelinePinchPointerB))
        {
            if (_timelineTouchPoints.Count >= 2) BeginTimelineTouchZoom();
            else _timelineTouchZoomActive = false;
        }
        e.Handled = true;
    }

    private void BeginTimelineTouchZoom()
    {
        var pair = _timelineTouchPoints.Take(2).ToArray();
        if (pair.Length < 2)
        {
            _timelineTouchZoomActive = false;
            return;
        }
        _timelinePinchPointerA = pair[0].Key;
        _timelinePinchPointerB = pair[1].Key;
        _timelinePinchStartDistance = GetTouchDistance(pair[0].Value, pair[1].Value);
        _timelinePinchStartZoom = tracksZoomOffest;
    }

    private static double GetTouchDistance(Windows.Foundation.Point a, Windows.Foundation.Point b)
    {
        double dx = a.X - b.X;
        double dy = a.Y - b.Y;
        return Math.Sqrt(dx * dx + dy * dy);
    }

    private void DisableTimelineTouchScrolling(Microsoft.UI.Xaml.Controls.ScrollViewer sv)
    {
        if (!_timelineTouchScrollDisabled)
        {
            _timelineSavedHorizontalScrollMode = sv.HorizontalScrollMode;
            _timelineTouchTracksViewer = TracksAndClipsLayout.Handler?.PlatformView as Microsoft.UI.Xaml.Controls.ScrollViewer;
            _tracksSavedVerticalScrollMode = _timelineTouchTracksViewer?.VerticalScrollMode
                ?? Microsoft.UI.Xaml.Controls.ScrollMode.Auto;
            _timelineTouchScrollDisabled = true;
        }
        sv.HorizontalScrollMode = Microsoft.UI.Xaml.Controls.ScrollMode.Disabled;
        sv.CancelDirectManipulations();
        if (_timelineTouchTracksViewer is null) return;
        _timelineTouchTracksViewer.VerticalScrollMode = Microsoft.UI.Xaml.Controls.ScrollMode.Disabled;
        _timelineTouchTracksViewer.CancelDirectManipulations();
    }

    private void RestoreTimelineTouchScrollModes()
    {
        if (!_timelineTouchScrollDisabled) return;
        if (_timelineTouchViewer is not null) _timelineTouchViewer.HorizontalScrollMode = _timelineSavedHorizontalScrollMode;
        if (_timelineTouchTracksViewer is not null) _timelineTouchTracksViewer.VerticalScrollMode = _tracksSavedVerticalScrollMode;
        _timelineTouchScrollDisabled = false;
        _timelineTouchTracksViewer = null;
    }

    private void ResetTimelineTouchInput(bool resumePreviews)
    {
        bool wasPinching = _timelinePinching;
        _timelinePinching = false;
        _timelineTouchZoomActive = false;
        _timelineTouchPoints.Clear();
        _timelineTouchPointers.Clear();
        RestoreTimelineTouchScrollModes();
        if (wasPinching && resumePreviews) ScheduleClipPreviewsAfterZoom();
    }

    private void AttachTimelineWheelSurface(Microsoft.UI.Xaml.Controls.ScrollViewer sv)
    {
        if (sv.Content is not Microsoft.UI.Xaml.UIElement content) return;
        if (_timelineWheelSurfaces.TryGetValue(sv, out var old))
        {
            if (ReferenceEquals(old, content)) return;
            old.PointerWheelChanged -= OnTimelineScrollViewPointerWheelChanged;
        }
        _timelineWheelSurfaces[sv] = content;
        // Handle wheel input before ScrollViewer can remap its axis or synthesize inertia.
        content.PointerWheelChanged += OnTimelineScrollViewPointerWheelChanged;
    }

    private void OnTimelineScrollViewChanging(object? sender, Microsoft.UI.Xaml.Controls.ScrollViewerViewChangingEventArgs e)
    {
        if (AlreadyDisappeared || !e.IsInertial || sender is not Microsoft.UI.Xaml.Controls.ScrollViewer sv
            || Stopwatch.GetElapsedTime(_lastTimelineInertiaLog).TotalSeconds < 5) return;
        var scroll = ReferenceEquals(sv, TimelineScrollView.Handler?.PlatformView) ? TimelineScrollView : TracksAndClipsLayout;
        var final = e.FinalView;
        if (Math.Abs(final.HorizontalOffset - scroll.ScrollX) < Math.Max(4096, sv.ViewportWidth * 4)
            && Math.Abs(final.VerticalOffset - scroll.ScrollY) < Math.Max(1024, sv.ViewportHeight * 4)) return;
        _lastTimelineInertiaLog = Stopwatch.GetTimestamp();
        string name = scroll == TimelineScrollView ? "timeline" : "tracks";
        LogDiagnostic($"[TimelineScroll] Large inertia on {name}: ui=({scroll.ScrollX:F1},{scroll.ScrollY:F1}), native=({sv.HorizontalOffset:F1},{sv.VerticalOffset:F1}), final=({final.HorizontalOffset:F1},{final.VerticalOffset:F1}), viewport={sv.ViewportWidth:F1}x{sv.ViewportHeight:F1}.");
    }

    private void OnTimelineScrollViewPointerWheelChanged(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        if (AlreadyDisappeared || e.Handled || sender is not Microsoft.UI.Xaml.UIElement content) return;
        var properties = e.GetCurrentPoint(content).Properties;
        if (properties.MouseWheelDelta == 0) return;
        bool ctrl = (e.KeyModifiers & Windows.System.VirtualKeyModifiers.Control) != 0
            || (Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(Windows.System.VirtualKey.Control)
                & Windows.UI.Core.CoreVirtualKeyStates.Down) != 0;
        if (ctrl)
        {
            if (properties.IsHorizontalMouseWheel) return;
            _pendingTimelineWheelZoom += properties.MouseWheelDelta / 120d;
        }
        else
        {
            if (e.KeyModifiers != Windows.System.VirtualKeyModifiers.None && e.KeyModifiers != Windows.System.VirtualKeyModifiers.Shift) return;
            double delta = properties.MouseWheelDelta / 120d * 48d;
            bool horizontal = properties.IsHorizontalMouseWheel || e.KeyModifiers == Windows.System.VirtualKeyModifiers.Shift;
            if (horizontal)
            {
                if (TimelineScrollView.Handler?.PlatformView is not Microsoft.UI.Xaml.Controls.ScrollViewer sv) return;
                if (sv.HorizontalScrollMode != Microsoft.UI.Xaml.Controls.ScrollMode.Disabled)
                    _pendingTimelineWheelX += properties.IsHorizontalMouseWheel ? delta : -delta;
            }
            else
            {
                _pendingTimelineWheelY -= delta;
            }
            if (Stopwatch.GetElapsedTime(_lastTimelineWheelLog).TotalSeconds >= 5)
            {
                _lastTimelineWheelLog = Stopwatch.GetTimestamp();
                LogDiagnostic($"[TimelineScroll] Content wheel: rawAxis={(properties.IsHorizontalMouseWheel ? "x" : "y")}, modifiers={e.KeyModifiers}, target={(horizontal ? "timeline" : "tracks")}, raw={properties.MouseWheelDelta}, delta={delta:F3}.");
            }
        }
        e.Handled = true;
        if (_timelineWheelUpdateQueued) return;
        _timelineWheelUpdateQueued = true;
        Dispatcher.DispatchDelayed(TimeSpan.FromMilliseconds(16), ApplyPendingTimelineWheelScroll);
    }

    private void ApplyPendingTimelineWheelScroll()
    {
        double x = _pendingTimelineWheelX;
        double y = _pendingTimelineWheelY;
        double zoom = _pendingTimelineWheelZoom;
        _pendingTimelineWheelX = _pendingTimelineWheelY = _pendingTimelineWheelZoom = 0;
        _timelineWheelUpdateQueued = false;
        if (AlreadyDisappeared) return;
        try
        {
            if (zoom != 0) PerformZoom(Math.Pow(1.2, -zoom));
            if (x != 0 && TimelineScrollView.Handler?.PlatformView is Microsoft.UI.Xaml.Controls.ScrollViewer timeline
                && timeline.HorizontalScrollMode != Microsoft.UI.Xaml.Controls.ScrollMode.Disabled)
                timeline.ChangeView(Math.Clamp(timeline.HorizontalOffset + x, 0, timeline.ScrollableWidth), null, null, true);
            if (y != 0 && TracksAndClipsLayout.Handler?.PlatformView is Microsoft.UI.Xaml.Controls.ScrollViewer tracks)
                tracks.ChangeView(null, Math.Clamp(tracks.VerticalOffset + y, 0, tracks.ScrollableHeight), null, true);
        }
        catch (Exception ex) { Log(ex, "Apply timeline wheel input", this); }
    }
#endif

    #endregion

    #region status
    public void SetStateBusy()
    {
        if (StateIndicator is null) return;
        Dispatcher.Dispatch(() =>
        {
            StateIndicator.Children.Clear();
            StateIndicator.Children.Add(new ActivityIndicator
            {
                Color = Colors.Orange,
                IsRunning = true,
                WidthRequest = 16,
                HeightRequest = 16,
                Margin = new(6, 3, 0, 0)
            });
        });
    }

    public void SetStateBusy(string text)
    {
        SetStateBusy();
        SetStatusText(text);

    }

    public void SetStateOK()
    {
        if (StateIndicator is null) return;
        Dispatcher.Dispatch(() =>
        {
            StateIndicator.Children.Clear();
            StateIndicator.Children.Add(new Microsoft.Maui.Controls.Shapes.Path
            {
                Stroke = Colors.Green,
                StrokeThickness = 3,
                Data = (Geometry)new PathGeometryConverter().ConvertFromInvariantString("M 4,12 L 9,17 L 20,6"),
                WidthRequest = 20,
                HeightRequest = 20,
                Margin = new Thickness(2, -1, 0, 0)
            });
            StatusLabel.TextColor = Colors.White;

        });

    }

    public void SetStateOK(string text)
    {
        SetStateOK();
        SetStatusText(text);
    }

    public void SetStateFail()
    {
        if (StateIndicator is null) return;
        try
        {
            Dispatcher.Dispatch(() =>
            {
                try
                {
                    StateIndicator.Children.Clear();
                    StateIndicator.Children.Add(new Microsoft.Maui.Controls.Shapes.Path
                    {
                        Stroke = Colors.Red,
                        StrokeThickness = 3,
                        Data = (Geometry)new PathGeometryConverter().ConvertFromInvariantString("M 4,4 L 20,20 M 20,4 L 4,20"),
                        WidthRequest = 20,
                        HeightRequest = 20,
                        Margin = new Thickness(0, -3, 0, 0)
                    });
                }
                catch { }
            });
        }
        catch { }
    }

    public void SetStateWarn()
    {
        if (StateIndicator is null) return;
        try
        {
            Dispatcher.Dispatch(() =>
            {
                try
                {
                    StateIndicator.Children.Clear();
                    StateIndicator.Children.Add(new Microsoft.Maui.Controls.Shapes.Path
                    {
                        Stroke = Colors.Yellow,
                        StrokeThickness = 3,
                        Data = (Geometry)new PathGeometryConverter().ConvertFromInvariantString("M 4,4 L 20,20 M 20,4 L 4,20"),
                        WidthRequest = 20,
                        HeightRequest = 20,
                        Margin = new Thickness(0, -3, 0, 0)
                    });
                }
                catch { }
            });
        }
        catch { }

    }

    public void SetStateWarn(string text)
    {
        SetStateFail();
        try
        {
            Dispatcher.Dispatch(() =>
            {
                try
                {
                    StatusLabel.TextColor = Colors.Yellow;
                    StatusLabel.Text = text;
                }
                catch { }
            });
        }
        catch { }
        if (LogUIMessageToLogger) Log(text, "UI warn");
        HistoryLogs.AddOrUpdate(DateTime.Now.Ticks, (_) => new DraftPageLogItem { Message = text, Level = "Warning" }, (d, old) =>
        {
            if (DateTime.Now - new DateTime(d) > TimeSpan.FromSeconds(1))
            {
                return new DraftPageLogItem { Message = text, Level = "Warning" };
            }
            else
            {
                old.Message += "\n" + text;
                return old;
            }
        });
    }

    public void SetStateFail(string text)
    {
        SetStateFail();
        try
        {
            Dispatcher.Dispatch(() =>
            {
                try
                {
                    StatusLabel.TextColor = Colors.Red;
                    StatusLabel.Text = text;
                }
                catch { }
            });
        }
        catch { }
        if (LogUIMessageToLogger) Log(text, "UI err");
        HistoryLogs.AddOrUpdate(DateTime.Now.Ticks, (_) => new DraftPageLogItem { Message = text, Level = "Error" }, (d, old) =>
        {
            if (DateTime.Now - new DateTime(d) > TimeSpan.FromSeconds(1))
            {
                return new DraftPageLogItem { Message = text, Level = "Error" };
            }
            else
            {
                old.Message += "\n" + text;
                return old;
            }
        });
    }

    public void SetStatusText(string text)
    {
        try
        {
            Dispatcher.Dispatch(() =>
            {
                try
                {
                    StatusLabel.TextColor = Colors.White;
                    StatusLabel.Text = text;
                }
                catch { }
            });
        }
        catch { }
        if (LogUIMessageToLogger) Log(text, "UI msg");
        HistoryLogs.AddOrUpdate(DateTime.Now.Ticks, (_) => new DraftPageLogItem { Message = text, Level = "Info" }, (d, old) =>
        {
            if (DateTime.Now - new DateTime(d) > TimeSpan.FromSeconds(1))
            {
                return new DraftPageLogItem { Message = text, Level = "Info" };
            }
            else
            {
                old.Message += "\n" + text;
                return old;
            }
        });
    }


    #endregion

    #region IDraftPage adapters
    MultiWindowView IDraftPage.MainMultiWindowView => MainMultiWindowView;
    IClipElementUI? IDraftPage.SelectedClip => SelectedClip;
    IReadOnlyDictionary<Guid, IClipElementUI> IDraftPage.AllClips => Clips.ToDictionary(C => C.Key, v => (IClipElementUI)v.Value);
    ConcurrentDictionary<string, DraftTasks> IDraftPage.RunningTasks => RunningTasks;

    private ClipElementUI RequireConcreteClip(IClipElementUI clip, string paramName)
    {
        if (clip is ClipElementUI concrete)
        {
            return concrete;
        }

        if (Clips.TryGetValue(clip.Id, out ClipElementUI? concreteClip))
        {
            return concreteClip;
        }

        throw new ArgumentException($"Cannot find the provided IClipElementUI {clip.Id} which have a same ID within the page's ClipElementUI.", paramName);
    }

    void IDraftPage.AddAClip(IClipElementUI c) => AddAClip(RequireConcreteClip(c, nameof(c)));

    bool IDraftPage.AddTransformBetweenSelected(Func<IEffectProvider> transformFactory, IClipElementUI center, bool left, bool right, Action<IClipElementUI>? elementSetter)
    {
        Action<ClipElementUI>? concreteSetter = null;
        if (elementSetter is not null)
        {
            concreteSetter = clip => elementSetter(clip);
        }

        return AddTransformBetweenSelected(transformFactory, RequireConcreteClip(center, nameof(center)), left, right, concreteSetter);
    }

    void IDraftPage.BeginClipPlacement(Func<int, double, IClipElementUI> clipFactory, Predicate<int>? trackFilter, string? name)
    {
        BeginClipPlacement(
            (track, start) => RequireConcreteClip(clipFactory(track, start), nameof(clipFactory)),
            trackFilter,
            name);
    }

    IClipElementUI IDraftPage.CreateAndAddClip(double startX, double width, int trackIndex, Guid? id, string? labelText, Brush? background, Border? prototype, bool resolveOverlap, uint relativeStart, uint maxFrames, IClipElementUI? sourceElement)
    {
        return CreateAndAddClip(
            startX,
            width,
            trackIndex,
            id,
            labelText,
            background,
            prototype,
            resolveOverlap,
            relativeStart,
            maxFrames,
            sourceElement is null ? null : RequireConcreteClip(sourceElement, nameof(sourceElement)));
    }

    IClipElementUI IDraftPage.CreateFromAsset(AssetItem asset, int trackIndex, string fromPlugin, string? path)
        => CreateFromAsset(asset, trackIndex, fromPlugin, path);

    IClipElementUI IDraftPage.CreateFromAsset(AssetItem asset, int trackIndex, double startX, string fromPlugin, string? path)
        => CreateFromAsset(asset, trackIndex, startX, fromPlugin, path);

    (IClipElementUI? left, IClipElementUI? right) IDraftPage.FindNeighbors(IClipElementUI? clip)
    {
        var concrete = clip is null ? null : RequireConcreteClip(clip, nameof(clip));
        var (left, right) = FindNeighbors(concrete);
        return (left, right);
    }

    void IDraftPage.RefreshPropertyPanel(IClipElementUI clip) => RefreshPropertyPanel(RequireConcreteClip(clip, nameof(clip)));

    void IDraftPage.RegisterClip(IClipElementUI element, bool resolveOverlap) => RegisterClip(RequireConcreteClip(element, nameof(element)), resolveOverlap);

    Task IDraftPage.ShowAPopup(View? content, View? border, IClipElementUI? clip, string mode)
    {
        var concrete = clip is null ? null : RequireConcreteClip(clip, nameof(clip));
        return ShowAPopup(content, border, concrete, mode);
    }
    #endregion

    #region subclasses
    class RoundRectangleRadiusType
    {
        public double tl { get; set; }
        public double tr { get; set; }
        public double bl { get; set; }
        public double br { get; set; }
    }

    private sealed class TimelineClipboardItem
    {
        public required ClipDraftDTO Dto { get; init; }
        public required int TrackIndex { get; init; }
    }

    public class DraftPageLogItem
    {
        public string Message { get; set; }
        public string Level { get; set; } = "Info";
        public bool AlreadyRead { get; set; } = false;
    }

    public sealed class QuickCommandItem : BindableObject
    {
        public QuickCommandItem(string key, string title, ICommand command, string iconGlyph, object? parameter = null, Func<bool>? toggleState = null)
        {
            Key = key;
            Title = title;
            Command = command;
            IconGlyph = iconGlyph;
            Parameter = parameter;
            ToggleState = toggleState;
            Command.CanExecuteChanged += OnCanExecuteChanged;
        }

        public string Key { get; }
        public string Title { get; }
        public ICommand Command { get; }
        public string IconGlyph { get; }
        public string FontFamily => "Icons";
        public object? Parameter { get; }
        public bool IsToggle => ToggleState is not null;
        public bool IsToggled => ToggleState?.Invoke() ?? false;
        private Func<bool>? ToggleState { get; }
        public bool IsEnabled => Command.CanExecute(Parameter);

        public void RefreshToggleState() => OnPropertyChanged(nameof(IsToggled));
        private void OnCanExecuteChanged(object? sender, EventArgs e) => OnPropertyChanged(nameof(IsEnabled));
    }

    public sealed class QuickCommandSlot : BindableObject
    {
        private readonly DraftPage _page;
        private QuickCommandItem? _item;

        public QuickCommandSlot(DraftPage page, int index)
        {
            _page = page;
            Index = index;
        }

        public int Index { get; }
        public string AutomationId => $"Draft_QuickCommand_{Index}";
        public string Key => Item?.Key ?? string.Empty;
        public QuickCommandItem? Item
        {
            get => _item;
            set
            {
                if (ReferenceEquals(_item, value)) return;
                if (_item is not null) _item.PropertyChanged -= ItemPropertyChanged;
                _item = value;
                if (_item is not null) _item.PropertyChanged += ItemPropertyChanged;
                OnPropertyChanged(nameof(Item));
                OnPropertyChanged(nameof(Key));
                OnPropertyChanged(nameof(Text));
                OnPropertyChanged(nameof(FontFamily));
                OnPropertyChanged(nameof(Command));
                OnPropertyChanged(nameof(CommandParameter));
                OnPropertyChanged(nameof(IsToggled));
                OnPropertyChanged(nameof(IsEnabled));
                OnPropertyChanged(nameof(Description));
            }
        }

        public string Text => Item?.IconGlyph ?? "+";
        public string? FontFamily => Item?.FontFamily;
        public ICommand Command => Item?.Command ?? _page.ConfigureQuickCommandSlotCommand;
        public object CommandParameter => Item?.Parameter ?? Index;
        public bool IsToggled => Item?.IsToggled ?? false;
        public bool IsEnabled => Item?.IsEnabled ?? true;
        public string Description => Item?.Title ?? "Unknown command";

        private void ItemPropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName is nameof(QuickCommandItem.IsToggled) or null)
            {
                OnPropertyChanged(nameof(IsToggled));
            }

            if (e.PropertyName is nameof(QuickCommandItem.IsEnabled) or null)
            {
                OnPropertyChanged(nameof(IsEnabled));
            }
        }
    }
#if WINDOWS || LINUX
    static DraftPage()
    {
        projectFrameCut.Render.HwAccelEngine.AcceleratorsManager.UseExternalBackend =
            RenderRpcBootstrap.SupportsCliRenderProcess;
    }
#endif

    internal sealed record DraftLaunchEnvironment
    {
        public bool UseDaemon { get; init; } = true;
        public bool UseIndependentEditingService { get; init; } = true;
        public bool UseExternalBackend { get; init; } = true;
        public bool LoadProjectPlugins { get; init; } = true;
        public bool ShowBackendConsole { get; init; }
        public bool UseDynamicPreview { get; init; } = true;
        public bool UseLightweightDynamicPreviewHost { get; init; } = true;
        public bool AllowUnauthorizedRpcStaticIdPipe { get; init; } = MauiProgram.AllowUnauthorizedRpcStaticIdPipe;
        public bool BetterAccessibilityMode { get; set; } = false;
        public bool ShowShadow { get; set; } = true;
        public bool LogUIMessageToLogger { get; set; } = false;
        public bool DraggingDenoise { get; set; } = false;
        public double SnapGridPixels = 10.0;
        public double SnapThresholdPixels = 8.0;
        public bool SnapEnabled = true;
        public TimeSpan SyncCooldown { get; set; } = TimeSpan.FromMilliseconds(500);
        public int LiveVideoPreviewBufferLength { get; set; } = 50;
        public int LivePreviewResolutionFactor { get; set; } = 15;
        public int DefaultPreviewWidth { get; set; } = 1280;
        public int DefaultPreviewHeight { get; set; } = 720;
        public bool? UseCompactLayout { get; set; } = null;
        public projectFrameCut.ApplicationAPIBase.Project.DraftPageForm? InitialForm { get; set; }
        public bool IsFixedLayout { get; set; }
        public int QuickCommandSlotCount { get; set; } = DeviceInfo.Idiom switch
        {
            var t when t == DeviceIdiom.Desktop => 8,
            var t when t == DeviceIdiom.Tablet => 6,
            var t when t == DeviceIdiom.Phone => 3,
            _ => 8
        };
        public bool LockScrollViewAfterSelection { get; set; }
        public bool EnableClipInfoPopup { get; set; }
        public bool UseCommunityToolkitPopupInsteadOfOverlayLayer { get { return (OperatingSystem.IsMacCatalyst() || OperatingSystem.IsIOS()) || field; } set; }
        public bool IsPopupClosableByTapBackground { get; set; } = true;
        public int DynamicPreviewTimeout { get; set; } = 4096;
        public bool ReverseScrollLockKeyBehavior { get; set; } = false;
        public int RemoteProjectSyncIntervalMs = 2000;
        public int RenderBackendHealthCheckIntervalMs = 5000;
        public TimeSpan RenderBackendReconnectTimeout = TimeSpan.FromSeconds(30);
        public double DraftContextMenuWidth = 300;
        public double DraftContextMenuMaxHeight = 420;
        public bool PushToNavStackRoot { get; set; } = false;
    }

    #endregion

}
