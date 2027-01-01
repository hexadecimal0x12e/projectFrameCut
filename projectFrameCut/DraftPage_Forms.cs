using Microsoft.Maui.ApplicationModel;
using Microsoft.Maui.Devices;
using projectFrameCut.ViewModels;
using projectFrameCut.ApplicationAPIBase.Project;
using projectFrameCut.ApplicationAPIBase.Views.MultiWindowView;
using static LocalizedResources.SimpleLocalizerBaseGeneratedHelper_PropertyPanel;
using static projectFrameCut.Shared.Logger;

#if WINDOWS
using Microsoft.UI.Windowing;
#endif

namespace projectFrameCut;

public partial class DraftPage
{
    #region multiform
    private readonly SemaphoreSlim _formSwitchLock = new(1, 1);
    private readonly List<MenuFlyoutItem> _workspaceWindowMenuItems = [];
    private readonly List<MobileWindowModalEntry> _mobileWindowModals = [];
    private bool _mobileModalPoppedSubscribed;
    private DraftPageForm? _currentForm;
    private bool _formInitialized;

    private sealed class MobileWindowModalEntry(MobileWindowModalPage page, MultiWindowItem window, View content)
    {
        public MobileWindowModalPage Page { get; } = page;
        public MultiWindowItem Window { get; } = window;
        public View Content { get; } = content;
        public bool Restored { get; set; }
    }

    private sealed class MobileWindowModalPage : ContentPage
    {
        private readonly ContentView _host;
        private readonly Func<Task> _closeAsync;

        public MobileWindowModalPage(string title, View content, Func<Task> closeAsync, Style? buttonStyle)
        {
            _closeAsync = closeAsync;
            Title = title;
            NavigationPage.SetHasNavigationBar(this, false);
            Shell.SetNavBarIsVisible(this, false);
            SetDynamicResource(BackgroundColorProperty, "MultiWindowViewBackgroundColor");

            var backButton = new Button
            {
                AutomationId = "Draft_MobileWindowModalCloseButton",
                FontFamily = MaterialIconFontFamily,
                Text = "\ue5c4",
                FontSize = 20,
                Padding = new Thickness(10, 0),
                MinimumWidthRequest = 44,
                MinimumHeightRequest = 44,
                BackgroundColor = Colors.Transparent,
                VerticalOptions = LayoutOptions.Center
            };
            if (buttonStyle is not null) backButton.Style = buttonStyle;
            SemanticProperties.SetDescription(backButton, Localized._Back);
            ToolTipProperties.SetText(backButton, Localized._Back);
            backButton.Clicked += async (_, _) => await _closeAsync();

            var titleLabel = new Label
            {
                Text = title,
                FontAttributes = FontAttributes.Bold,
                FontSize = 16,
                VerticalOptions = LayoutOptions.Center,
                LineBreakMode = LineBreakMode.TailTruncation
            };

            var header = new Grid
            {
                ColumnDefinitions =
                {
                    new ColumnDefinition(GridLength.Auto),
                    new ColumnDefinition(GridLength.Star)
                },
                ColumnSpacing = 8,
                Padding = new Thickness(8, 6),
                MinimumHeightRequest = 48
            };
            header.Add(backButton, 0, 0);
            header.Add(titleLabel, 1, 0);

            var divider = new BoxView
            {
                HeightRequest = 1,
                Opacity = 0.15,
                BackgroundColor = Application.Current?.RequestedTheme == AppTheme.Dark ? Colors.White : Colors.Black
            };

            _host = new ContentView
            {
                Content = content,
                HorizontalOptions = LayoutOptions.Fill,
                VerticalOptions = LayoutOptions.Fill
            };

            var root = new Grid
            {
                RowDefinitions =
                {
                    new RowDefinition(GridLength.Auto),
                    new RowDefinition(GridLength.Auto),
                    new RowDefinition(GridLength.Star)
                }
            };
            root.Add(header, 0, 0);
            root.Add(divider, 0, 1);
            root.Add(_host, 0, 2);

            Content = root;
        }

        public void DetachHostedContent()
        {
            _host.Content = null;
        }

        protected override bool OnBackButtonPressed()
        {
            Dispatcher.Dispatch(async () => await _closeAsync());
            return true;
        }
    }

    public static DraftPageForm DefaultForm => DeviceInfo.Idiom == DeviceIdiom.Phone
        ? DraftPageForm.Mobile : DraftPageForm.Workspace;

    public DraftPageForm? InitialForm { get; set; }

    public DraftPageForm CurrentForm => _currentForm ?? (UseCompactLayout switch
    {
        true => DraftPageForm.Mobile,
        false => DraftPageForm.Workspace,
        _ => InitialForm ?? DefaultForm
    });

    public bool IsWorkspaceForm => CurrentForm == DraftPageForm.Workspace;
    public bool IsMobileForm => CurrentForm == DraftPageForm.Mobile;
    public bool IsPreviewForm => CurrentForm == DraftPageForm.Preview;
    public event EventHandler? FormChanged;

    public Task SwitchFormAsync(DraftPageForm form)
    {
        if (!Enum.IsDefined(form)) throw new ArgumentOutOfRangeException(nameof(form), form, null);
        return MainThread.InvokeOnMainThreadAsync(async () =>
        {
            await _formSwitchLock.WaitAsync();
            try
            {
                if (AlreadyDisappeared) throw new InvalidOperationException("The draft page has already been closed.");
                if (form != DraftPageForm.Preview && IsPreviewForm) form = GetAdaptiveForm();
#if !ANDROID && !IOS
                if (form != DraftPageForm.Preview) form = DraftPageForm.Workspace;
#endif
                if (_formInitialized && CurrentForm == form) return;
                await ApplyFormAsync(form);
            }
            catch (Exception ex)
            {
                Log(ex, $"Switch draft page form to {form}", this);
                throw;
            }
            finally
            {
                _formSwitchLock.Release();
            }
        });
    }

    private async Task ApplyFormAsync(DraftPageForm form)
    {
        var previous = CurrentForm;
        if (IsPreviewForm && form != DraftPageForm.Preview && _previewFormFullScreen)
            SetPreviewFormFullScreen(false);
        if (IsPreviewForm || form == DraftPageForm.Preview)
        {
            _previewFormSeekCts?.Cancel();
            _movePlayheadDebounceCts?.Cancel();
            _previewFormDragging = false;
            _resumePreviewFormPlayback = false;
            lock (_renderCtsLock) _renderOneFrameCts?.Cancel();
            CancelDynamicPreview();
            await _previewFormSeekLock.WaitAsync();
            _previewFormSeekLock.Release();
            if (isPlaying || previewer.HasDynamicPreview) await PauseLivePreview(refreshPreview: false);
        }
        if (_workspaceWindowHost is not null)
        {
            await HidePopup(true);
            if (_pendingClipPlacementFactory is not null || IsClipMoving) CancelPendingClipPlacement();
            if (form != DraftPageForm.Workspace)
            {
                foreach (var window in MainMultiWindowView.StandaloneWindows) window.Dock();
                if (_formInitialized && IsWorkspaceForm) _workspaceWindowHost.SaveLayout();
            }
        }

        Interlocked.Increment(ref _selectionUiVersion);
        _fixedClipInfoVersion++;
        _currentForm = form;
        IsFixedLayout = IsMobileForm;
        UseCompactLayout = IsMobileForm;
        if (_workspaceWindowHost is not null)
        {
            DetachViewFromParent(AddClipView);
            if (IsMobileForm)
            {
                PreviewSubwindow.Content = null;
                TimelineSubwindow.Content = null;
                DetachViewFromParent(ClipEditorHost);
                DetachViewFromParent(LowerContent);
                FixedPreviewHost.Content = ClipEditorHost;
                FixedTimelineHost.Content = LowerContent;
                if (!ToolbarItems.Contains(CommandPanelToolbarItem)) ToolbarItems.Add(CommandPanelToolbarItem);
            }
            else
            {
                FixedPreviewHost.Content = null;
                FixedTimelineHost.Content = null;
                FixedClipInfoHost.Content = null;
                FixedClipInfoHost.IsVisible = false;
                _fixedClipInfoTabs = null;
                _fixedClipInfoPopupTabs = null;
                if (IsWorkspaceForm)
                {
                    PreviewSubwindow.Content = ClipEditorHost;
                    TimelineSubwindow.Content = LowerContent;
                    AddClipHost.Content = AddClipView;
                    AddClipView.IsVisible = true;
                }
                else
                {
                    PreviewSubwindow.Content = null;
                    TimelineSubwindow.Content = null;
                }
                ToolbarItems.Remove(CommandPanelToolbarItem);
            }
            PlayingControlLayout.HorizontalOptions = LayoutOptions.Fill;
            PlayingControlLayout.Margin = new(4, 2, 0, 3);
            MainMultiWindowView.IsVisible = IsWorkspaceForm;
            _formInitialized = true;
        }

        SwitchPreviewEditorHost();
        ApplyClipEditorPreviewOverlayMode();
        UpdatePreviewFormPlaybackControls();
        if (IsPreviewForm) UpdatePreviewFormFullScreenButton();
        foreach (var property in new[] { nameof(CurrentForm), nameof(IsWorkspaceForm), nameof(IsMobileForm), nameof(IsPreviewForm), nameof(IsFixedLayout),
            nameof(UseCompactLayout), nameof(UnNullUseCompactLayout), nameof(_ShouldShowClipMoveControlInCenterInfoBar), nameof(_ShouldShowCenterCompactControlGrid) })
            OnPropertyChanged(property);

        if (_formInitialized)
        {
            RefreshQuickCommands();
            UpdateTrackHeaderLayoutForViewport();
            ApplyDefaultMainMultiWindowLayout();
            await RefreshSelectionUiAsync(refreshPreview: false);
            await Dispatcher.DispatchAsync(() =>
            {
                SyncPreviewSurfaceSize();
                UpdateTimelineWidth();
                UpdatePlayheadPosition();
            });
            if (IsPreviewForm || previous == DraftPageForm.Preview)
                await RefreshPreviewFromCurrentProviderAsync();
        }
        LogDiagnostic($"Applied draft page form: {form}.");
        if (previous != form) FormChanged?.Invoke(this, EventArgs.Empty);
    }

    private async Task TogglePreviewFormAsync()
    {
        if (AlreadyDisappeared || IsGuiBatchOverlayVisible) return;
        try
        {
            await SwitchFormAsync(IsPreviewForm ? GetAdaptiveForm() : DraftPageForm.Preview);
        }
        catch (Exception ex)
        {
            Log(ex, "Toggle preview form", this);
        }
    }

    public sealed record WorkspaceWindowEntry(
        string WindowKey,
        string Title,
        string IconGlyph,
        System.Windows.Input.ICommand Command,
        string CommandParameter,
        string AutomationId);

    public System.Collections.ObjectModel.ObservableCollection<WorkspaceWindowEntry> WorkspaceWindowEntries { get; } = [];

    private void PopulateWorkspaceWindowMenu()
    {
        if (_workspaceWindowHost is null) return;
        foreach (var item in _workspaceWindowMenuItems) WindowMenuBarItem.Remove(item);
        _workspaceWindowMenuItems.Clear();
        WorkspaceWindowEntries.Clear();

        var insertIndex = 0;
        foreach (var (windowKey, window) in _workspaceWindowHost.Windows)
        {
            var glyph = GetWorkspaceWindowIconGlyph(windowKey);
            var commandParameter = $"window:{windowKey}";
            var item = new MenuFlyoutItem
            {
                Text = window.Title,
                IconImageSource = new FontImageSource { FontFamily = MaterialIconFontFamily, Glyph = glyph },
                Command = ManageWindowCommand,
                CommandParameter = commandParameter
            };
            _workspaceWindowMenuItems.Add(item);
            WindowMenuBarItem.Insert(insertIndex++, item);
            WorkspaceWindowEntries.Add(new WorkspaceWindowEntry(
                windowKey,
                window.Title ?? windowKey,
                glyph,
                ManageWindowCommand,
                commandParameter,
                $"Draft_EmptyWorkspaceWindow_{windowKey.Replace('.', '_')}"));
        }
        RefreshQuickCommands();
    }

    private static string GetWorkspaceWindowIconGlyph(string windowKey) => windowKey switch
    {
        "preview.main" => "\ue417",
        "timeline.main" => "\ueb85",
        "properties.main" => "\ue8b8",
        "clips.add" => "\ue145",
        "assets.browser" => "\ue413",
        "resources.browser" => "\ue2c7",
        "history.main" => "\ue889",
        _ => "\uf71b"
    };

    private async Task OpenWorkspaceWindowAsync(string windowKey)
    {
        if (AlreadyDisappeared || _workspaceWindowHost is null || !_workspaceWindowHost.Windows.TryGetValue(windowKey, out var window))
            return;

        if (IsPreviewForm)
        {
            await SwitchFormAsync(GetAdaptiveForm());
        }

        switch (windowKey)
        {
            case "clips.add":
                await (AddClipView.MainTabView.BindingContext as ProjectAddClipViewModel)?.Refresh();
                if (!ReferenceEquals(AddClipHost.Content, AddClipView))
                {
                    DetachViewFromParent(AddClipView);
                    AddClipHost.Content = AddClipView;
                }
                AddClipView.IsVisible = true;
                break;
            case "assets.browser":
                if (!IsWorkspaceForm || (!MainMultiWindowView.Children.Contains(AssetSubwindow) && !AssetSubwindow.IsInStandaloneWindowMode))
                {
                    AssetSubwindow.Content = CreateWorkspaceAssetView();
                }
                break;
            case "resources.browser":
                if (_embeddedResourcesPage is null)
                {
                    ResourcesSubwindow.Content = CreateWorkspaceResourcesView();
                }
                break;
            case "history.main":
                if (_historyPanelDirty || HistorySubWindow.Content is null)
                {
                    RefreshHistorySubWindowContent();
                }
                break;
        }

        await OpenFormWindowAsync(window);

        if (windowKey == "resources.browser" && _embeddedResourcesPage is not null)
        {
            await _embeddedResourcesPage.EnsureEmbeddedInitializedAsync();
        }
    }

    private async Task OpenFormWindowAsync(MultiWindowItem window)
    {
        if (IsPreviewForm)
        {
            await SwitchFormAsync(GetAdaptiveForm());
        }

        if (IsWorkspaceForm)
        {
            ActivateMultiWindowItem(window);
            return;
        }

        if (window == PreviewSubwindow || window == TimelineSubwindow) return;
        if (_mobileWindowModals.Any(entry => ReferenceEquals(entry.Window, window))) return;

        await HideOverlayPopupAsync(true);
        if (window.Content is not View content) return;

        window.Content = null;
        DetachViewFromParent(content);

        MobileWindowModalEntry? entry = null;
        var buttonStyle = Resources.TryGetValue("DraftTitleBarButtonStyle", out var styleObj) ? styleObj as Style : null;
        var modalPage = new MobileWindowModalPage(
            window.Title ?? string.Empty,
            content,
            () => entry is null ? Task.CompletedTask : CloseMobileWindowModalAsync(entry),
            buttonStyle);
        entry = new MobileWindowModalEntry(modalPage, window, content);
        _mobileWindowModals.Add(entry);
        SubscribeMobileModalPopped();

        try
        {
            await Navigation.PushModalAsync(modalPage);
        }
        catch (Exception ex)
        {
            Log(ex, $"Open mobile window modal '{window.Title}'", this);
            RestoreMobileWindowModalEntry(entry);
            throw;
        }
    }

    private void SubscribeMobileModalPopped()
    {
        if (_mobileModalPoppedSubscribed || Application.Current is null) return;
        Application.Current.ModalPopped += OnApplicationModalPopped;
        _mobileModalPoppedSubscribed = true;
    }

    private void UnsubscribeMobileModalPopped()
    {
        if (!_mobileModalPoppedSubscribed) return;
        if (Application.Current is not null) Application.Current.ModalPopped -= OnApplicationModalPopped;
        _mobileModalPoppedSubscribed = false;
    }

    private void OnApplicationModalPopped(object? sender, ModalPoppedEventArgs e)
    {
        var entry = _mobileWindowModals.FirstOrDefault(x => ReferenceEquals(x.Page, e.Modal));
        if (entry is not null)
        {
            RestoreMobileWindowModalEntry(entry);
        }
    }

    private async Task CloseMobileWindowModalAsync(MobileWindowModalEntry entry)
    {
        try
        {
            if (Navigation.ModalStack.Contains(entry.Page))
            {
                if (ReferenceEquals(Navigation.ModalStack.LastOrDefault(), entry.Page))
                {
                    await Navigation.PopModalAsync();
                }
            }
        }
        catch (Exception ex)
        {
            Log(ex, $"Close mobile window modal '{entry.Window.Title}'", this);
        }
        finally
        {
            RestoreMobileWindowModalEntry(entry);
        }
    }

    private async Task CloseTopMobileWindowModalAsync()
    {
        if (_mobileWindowModals.Count == 0) return;
        var top = _mobileWindowModals[^1];
        await CloseMobileWindowModalAsync(top);
    }

    private async Task CloseAllMobileWindowModalsAsync()
    {
        foreach (var entry in _mobileWindowModals.ToArray().Reverse())
        {
            await CloseMobileWindowModalAsync(entry);
        }
    }

    private void RestoreMobileWindowModalEntry(MobileWindowModalEntry entry)
    {
        if (entry.Restored) return;
        entry.Restored = true;
        _mobileWindowModals.Remove(entry);
        entry.Page.DetachHostedContent();
        DetachViewFromParent(entry.Content);
        if (entry.Window.Content is null)
        {
            entry.Window.Content = entry.Content;
        }
    }

    private async Task SelectFormAsync()
    {
        var selected = await DisplayActionSheetAsync($"Form: {CurrentForm}", Localized._Cancel, null, Enum.GetNames<DraftPageForm>());
        if (Enum.TryParse<DraftPageForm>(selected, out var form)) await SwitchFormAsync(form);
    }
    #endregion

    #region preview form
    private readonly SemaphoreSlim _previewFormSeekLock = new(1, 1);
    private CancellationTokenSource? _previewFormSeekCts;
    private bool _updatingPreviewFormProgress;
    private bool _previewFormDragging;
    private bool _resumePreviewFormPlayback;
    private bool _previewFormFullScreen;
#if WINDOWS
    private AppWindowPresenter? _previewFormWindowPresenter;
#elif LINUX
    private Gtk.EventControllerKey? _previewFormFullScreenKeys;
#endif

    public bool SupportsPreviewFullScreen => OperatingSystem.IsWindows() || OperatingSystem.IsLinux();
    public string PreviewVolumeLabel => PPLocalizedResources.General_Audio_Volume;

    private bool UseDynamicPreviewForCurrentForm => IsPreviewForm || UseDynamicPreview;

    private async void PreviewFormVolume_ValueChanged(object? sender, ValueChangedEventArgs e)
    {
        if (!IsPreviewForm) return;
        await ApplyPreviewVolumeAsync((float)e.NewValue);
    }

    private async Task ApplyPreviewVolumeAsync(float volume)
    {
        if (volume == previewer.PreviewVolume) return;
        previewer.PreviewVolume = volume;
        try
        {
            if (!UsesLocalRenderBackend) RemotePreviewAudioPlayer.Volume = volume;
            else if (isPlaying && previewer.HasAudioSources()) await previewer.SyncPreviewAudioVolumeAsync();
        }
        catch (Exception ex)
        {
            Log(ex, "Set preview volume", this);
        }
    }

    private async void PreviewFormExitButton_Clicked(object? sender, EventArgs e)
    {
        if (!IsPreviewForm) return;
        try
        {
            await SwitchFormAsync(GetAdaptiveForm());
        }
        catch (Exception ex)
        {
            Log(ex, "Exit preview form", this);
        }
    }

    private void PreviewFormFullScreenButton_Clicked(object? sender, EventArgs e)
    {
        if (IsPreviewForm) SetPreviewFormFullScreen(!_previewFormFullScreen);
    }

    private void SetPreviewFormFullScreen(bool fullScreen)
    {
#if WINDOWS || LINUX
        try
        {
#if WINDOWS
            if (Window?.Handler?.PlatformView is not Microsoft.UI.Xaml.Window window) return;
            if (fullScreen)
            {
                _previewFormWindowPresenter = window.AppWindow.Presenter;
                window.AppWindow.SetPresenter(AppWindowPresenterKind.FullScreen);
            }
            else if (_previewFormWindowPresenter is { } presenter)
            {
                window.AppWindow.SetPresenter(presenter);
                _previewFormWindowPresenter = null;
            }
            else
            {
                window.AppWindow.SetPresenter(AppWindowPresenterKind.Default);
            }
#elif LINUX
            if (Window?.Handler?.PlatformView is not Gtk.Window window) return;
            if (fullScreen && _previewFormFullScreenKeys is null)
            {
                _previewFormFullScreenKeys = Gtk.EventControllerKey.New();
                _previewFormFullScreenKeys.SetPropagationPhase(Gtk.PropagationPhase.Capture);
                _previewFormFullScreenKeys.OnKeyPressed += PreviewFormFullScreenKeyPressed;
                window.AddController(_previewFormFullScreenKeys);
            }
            if (fullScreen) window.Fullscreen();
            else window.Unfullscreen();
#endif
            UpdatePreviewFormFullScreenButton(fullScreen);
            LogDiagnostic($"Preview window full screen: {fullScreen}.");
        }
        catch (Exception ex)
        {
            Log(ex, "Set preview window full screen", this);
        }
#endif
    }

    private void UpdatePreviewFormFullScreenButton(bool? fullScreen = null)
    {
#if WINDOWS
        _previewFormFullScreen = fullScreen ?? (Window?.Handler?.PlatformView is Microsoft.UI.Xaml.Window window
            && window.AppWindow.Presenter.Kind == AppWindowPresenterKind.FullScreen);
#elif LINUX
        _previewFormFullScreen = fullScreen ?? (Window?.Handler?.PlatformView is Gtk.Window window && window.IsFullscreen());
#else
        _previewFormFullScreen = false;
#endif
        PreviewFormFullScreenButton.Text = _previewFormFullScreen ? "\ue5d1" : "\ue5d0";
        PreviewFormFullScreenButton.FontFamily = "Icons";
        ToolTipProperties.SetText(PreviewFormFullScreenButton, _previewFormFullScreen ? Localized.DraftPage_Preview_ExitFullScreen : Localized.DraftPage_Preview_FullScreen);

#if LINUX
        if (!_previewFormFullScreen && _previewFormFullScreenKeys is { } keys)
        {
            _previewFormFullScreenKeys = null;
            keys.OnKeyPressed -= PreviewFormFullScreenKeyPressed;
            keys.GetWidget()?.RemoveController(keys);
            keys.Dispose();
        }
#endif
    }

#if LINUX
    private bool PreviewFormFullScreenKeyPressed(Gtk.EventControllerKey sender, Gtk.EventControllerKey.KeyPressedSignalArgs e)
    {
        if (e.Keyval != Gdk.Constants.KEY_Escape || !IsPreviewForm || !_previewFormFullScreen) return false;
        SetPreviewFormFullScreen(false);
        return true;
    }
#endif

    private void UpdatePreviewFormPlaybackControls()
    {
        if (!IsPreviewForm) return;
        PreviewFormPlayPauseButton.IsEnabled = ProjectDuration > 0;
        if (_previewFormDragging) return;
        _updatingPreviewFormProgress = true;
        try
        {
            PreviewFormProgress.Maximum = Math.Max(1, ProjectDuration - 1d);
            PreviewFormProgress.IsEnabled = ProjectDuration > 1;
            PreviewFormProgress.Value = Math.Clamp(_currentFrame, 0, Math.Max(0, ProjectDuration - 1d));
            UpdatePreviewFormTimeLabel(PreviewFormProgress.Value);
        }
        finally
        {
            _updatingPreviewFormProgress = false;
        }
    }

    private void UpdatePreviewFormTimeLabel(double frame)
        => PreviewFormTimeLabel.Text = $"{TimeSpan.FromSeconds(frame * SecondsPerFrame):mm\\:ss\\.ff} / {TimeSpan.FromSeconds(ProjectDuration * SecondsPerFrame):mm\\:ss\\.ff}";

    private void PreviewFormProgress_DragStarted(object? sender, EventArgs e)
    {
        _previewFormDragging = true;
        _resumePreviewFormPlayback |= isPlaying;
    }

    private async void PreviewFormProgress_DragCompleted(object? sender, EventArgs e)
    {
        _previewFormDragging = false;
        if (IsPreviewForm) await SeekPreviewFormAsync(PreviewFormProgress.Value, debounce: false);
    }

    private async void PreviewFormProgress_ValueChanged(object? sender, ValueChangedEventArgs e)
    {
        if (_updatingPreviewFormProgress || !IsPreviewForm) return;
        UpdatePreviewFormTimeLabel(e.NewValue);
        await SeekPreviewFormAsync(e.NewValue);
    }

    private async Task SeekPreviewFormAsync(double frame, bool debounce = true)
    {
        _resumePreviewFormPlayback |= isPlaying;
        _previewFormSeekCts?.Cancel();
        CancelDynamicPreview();
        using var cts = new CancellationTokenSource();
        _previewFormSeekCts = cts;
        try
        {
            if (debounce) await Task.Delay(120, cts.Token);
            await _previewFormSeekLock.WaitAsync(cts.Token);
            try
            {
                cts.Token.ThrowIfCancellationRequested();
                if (!IsPreviewForm || AlreadyDisappeared) return;
                if (isPlaying || previewer.HasDynamicPreview) await PauseLivePreview(refreshPreview: false);
                cts.Token.ThrowIfCancellationRequested();
                _currentFrame = Math.Clamp(Math.Round(frame), 0, Math.Max(0, ProjectDuration - 1d));
                SyncClipEditorCurrentFrame();
                UpdatePlayheadPosition();
                await RefreshPreviewFromCurrentProviderAsync();
                cts.Token.ThrowIfCancellationRequested();
                if (_resumePreviewFormPlayback && !_previewFormDragging && IsPreviewForm && !AlreadyDisappeared)
                {
                    _resumePreviewFormPlayback = false;
                    if (_currentFrame < ProjectDuration - 1d) PlayPauseButton_Clicked(this, EventArgs.Empty);
                }
            }
            finally
            {
                _previewFormSeekLock.Release();
            }
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
        catch (Exception ex)
        {
            _resumePreviewFormPlayback = false;
            Log(ex, "Seek preview form", this);
        }
        finally
        {
            if (ReferenceEquals(_previewFormSeekCts, cts)) _previewFormSeekCts = null;
        }
    }
    #endregion

    #region device adapt
    private Window? _adaptiveFormWindow;
    private bool _adaptiveFormUpdateQueued;
    private int _adaptiveFormGeneration;
#if ANDROID || IOS
    private Services.DraftFormMonitor? _draftFormMonitor;
#endif

    private DraftPageForm GetAdaptiveForm()
    {
#if ANDROID || IOS
        double width = Width > 0 ? Width : Window?.Width ?? 0;
        if (_draftFormMonitor is not null) return _draftFormMonitor.GetForm(width);
        if (DeviceInfo.Idiom == DeviceIdiom.Tablet)
            return width > 0 && width < 840 ? DraftPageForm.Mobile : DraftPageForm.Workspace;
        return DeviceDisplay.MainDisplayInfo.Orientation == DisplayOrientation.Landscape
            ? DraftPageForm.Workspace : DraftPageForm.Mobile;
#else
        return DraftPageForm.Workspace;
#endif
    }

    private DraftPageForm GetInitialForm() => UseCompactLayout switch
    {
        true => DraftPageForm.Mobile,
        false => DraftPageForm.Workspace,
        _ => InitialForm ?? GetAdaptiveForm()
    };

    private void StartAdaptiveFormMonitoring()
    {
        if (_adaptiveFormWindow is not null || Window is null) return;
        _adaptiveFormWindow = Window;
        SizeChanged += AdaptiveFormEnvironmentChanged;
        HandlerChanged += AdaptiveFormHandlerChanged;
        _adaptiveFormWindow.HandlerChanged += AdaptiveFormHandlerChanged;
        _adaptiveFormWindow.SizeChanged += AdaptiveFormEnvironmentChanged;
        _adaptiveFormWindow.Activated += AdaptiveFormEnvironmentChanged;
        _adaptiveFormWindow.Resumed += AdaptiveFormEnvironmentChanged;
        RecreateAdaptiveFormMonitor();
    }

    private void AdaptiveFormHandlerChanged(object? sender, EventArgs e)
    {
        RecreateAdaptiveFormMonitor();
        AdaptiveFormEnvironmentChanged(sender, e);
    }

    private void RecreateAdaptiveFormMonitor()
    {
#if ANDROID || IOS
        var monitor = _draftFormMonitor;
        _draftFormMonitor = null;
        try
        {
            monitor?.Dispose();
            if (Window?.Handler?.PlatformView is null || Handler?.PlatformView is null) return;
            _draftFormMonitor = new Services.DraftFormMonitor(this);
            _draftFormMonitor.Changed += AdaptiveFormEnvironmentChanged;
        }
        catch (Exception ex)
        {
            Log(ex, "Observe draft device form", this);
        }
#endif
    }

    private void AdaptiveFormEnvironmentChanged(object? sender, EventArgs e)
    {
        MainThread.BeginInvokeOnMainThread(() =>
        {
            if (_adaptiveFormWindow is null || AlreadyDisappeared || _adaptiveFormUpdateQueued) return;
            _adaptiveFormUpdateQueued = true;
            int generation = _adaptiveFormGeneration;
            Dispatcher.DispatchDelayed(TimeSpan.FromMilliseconds(100), async () =>
            {
                if (generation != _adaptiveFormGeneration) return;
                _adaptiveFormUpdateQueued = false;
                await _formSwitchLock.WaitAsync();
                try
                {
                    if (generation != _adaptiveFormGeneration || AlreadyDisappeared || IsPreviewForm) return;
                    var form = GetAdaptiveForm();
                    if (!_formInitialized || CurrentForm != form) await ApplyFormAsync(form);
                }
                catch (Exception ex)
                {
                    Log(ex, "Apply draft device form", this);
                }
                finally
                {
                    _formSwitchLock.Release();
                }
            });
        });
    }

    private void StopAdaptiveFormMonitoring()
    {
        _adaptiveFormGeneration++;
        _adaptiveFormUpdateQueued = false;
        SizeChanged -= AdaptiveFormEnvironmentChanged;
        HandlerChanged -= AdaptiveFormHandlerChanged;
        if (_adaptiveFormWindow is not null)
        {
            _adaptiveFormWindow.HandlerChanged -= AdaptiveFormHandlerChanged;
            _adaptiveFormWindow.SizeChanged -= AdaptiveFormEnvironmentChanged;
            _adaptiveFormWindow.Activated -= AdaptiveFormEnvironmentChanged;
            _adaptiveFormWindow.Resumed -= AdaptiveFormEnvironmentChanged;
            _adaptiveFormWindow = null;
        }
#if ANDROID || IOS
        try
        {
            _draftFormMonitor?.Dispose();
        }
        catch (Exception ex)
        {
            Log(ex, "Stop observing draft device form", this);
        }
        _draftFormMonitor = null;
#endif
    }
    #endregion
}
