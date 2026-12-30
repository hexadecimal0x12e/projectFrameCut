using projectFrameCut.ApplicationAPIBase.Interaction;
using projectFrameCut.Controls;
using projectFrameCut.Render.ClipsAndTracks;
using projectFrameCut.Render.RenderAPIBase.ClipAndTrack;
using projectFrameCut.Shared;

namespace projectFrameCut.InteractableEditor;

public partial class LightweightInteractableEditor : ContentView, ILightweightInteractableEditor, IAndroidViewportGestureTarget
{
    public static readonly BindableProperty AllowClipOutOfBoundsProperty = BindableProperty.Create(
        nameof(AllowClipOutOfBounds), typeof(bool), typeof(LightweightInteractableEditor), false,
        propertyChanged: static (bindable, _, _) => ((LightweightInteractableEditor)bindable).LayoutPreviews());

    public static readonly BindableProperty UseCheckerboardBackgroundProperty = BindableProperty.Create(
        nameof(UseCheckerboardBackground),
        typeof(bool),
        typeof(LightweightInteractableEditor),
        false,
        propertyChanged: static (bindable, _, _) =>
            ((LightweightInteractableEditor)bindable).CheckerboardBackgroundView.Invalidate());

    private const double MinZoomScale = 1d;
    private const double MaxZoomScale = 8d;

    private readonly Dictionary<Guid, PreviewState> _states = new();
    private readonly Dictionary<Guid, IInteractableElement> _elements = new();
    private double _canvasWidth;
    private double _canvasHeight;
    private double _videoWidth = 1920;
    private double _videoHeight = 1080;
    private uint _currentFrame;
    private int _generation;
    private uint _pendingFrame;
    private Dictionary<Guid, Rect>? _pendingFrameLayouts;

    private double _zoomScale = 1d;
    private double _pinchStartScale = 1d;
    private bool _isViewportPinching;
    private bool _isViewportPanning;
    private double _androidViewportStartTranslationX;
    private double _androidViewportStartTranslationY;
    private Point _androidViewportStartFocalPoint;
    private double _viewportPanLastX;
    private double _viewportPanLastY;
    private double _overviewPanStartX;
    private double _overviewPanStartY;
    private bool _overviewDismissedByDoubleTap;
    private bool _isPointerOverOverview;
    private Func<Task<ImageSource?>>? _overviewImageSourceProvider;
    private bool _overviewImageSourceRequested;
    private int _overviewImageSourceVersion;
    private bool _autoHideZoomControls;
    private bool _isPointerOverZoomControls;
    private CancellationTokenSource? _hideZoomControlsCts;
#if WINDOWS
    private Microsoft.UI.Xaml.UIElement? _windowsZoomTarget;
#endif
#if LINUX
    private Gtk.Widget? _linuxZoomTarget;
    private Gtk.EventControllerScroll? _linuxScrollController;
#endif

    private double ZoomScale => Math.Max(MinZoomScale, _zoomScale);

    public LightweightInteractableEditor()
    {
        InitializeComponent();
        CheckerboardBackgroundView.Drawable = new CheckerboardDrawable();
        CanvasBackground.ZIndex = int.MinValue;
        SizeChanged += (_, _) =>
        {
            if (Width > 0 && Height > 0)
            {
                SetCanvasSize(Width, Height);
            }
        };

#if !ANDROID
        var viewportPinch = new PinchGestureRecognizer();
        viewportPinch.PinchUpdated += OnViewportPinchUpdated;
        ViewportRoot.GestureRecognizers.Add(viewportPinch);

        var viewportPan = new PanGestureRecognizer { TouchPoints = 2 };
        viewportPan.PanUpdated += OnViewportPanUpdated;
        ViewportRoot.GestureRecognizers.Add(viewportPan);
#endif

        var zoomHoverPointer = new PointerGestureRecognizer();
        zoomHoverPointer.PointerEntered += OnZoomControlsHostEntered;
        zoomHoverPointer.PointerExited += OnZoomControlsHostExited;
        ZoomControlsHost.GestureRecognizers.Add(zoomHoverPointer);

        UpdateZoomControls();
    }

    protected override void OnHandlerChanged()
    {
        base.OnHandlerChanged();
#if WINDOWS
        if (_windowsZoomTarget is not null)
        {
            _windowsZoomTarget.PointerWheelChanged -= OnWindowsPointerWheelChanged;
        }

        _windowsZoomTarget = Handler?.PlatformView as Microsoft.UI.Xaml.UIElement;
        if (_windowsZoomTarget is not null)
        {
            _windowsZoomTarget.PointerWheelChanged += OnWindowsPointerWheelChanged;
        }
#endif
#if LINUX
        if (_linuxZoomTarget is not null && _linuxScrollController is not null)
        {
            _linuxZoomTarget.RemoveController(_linuxScrollController);
            _linuxScrollController.Dispose();
        }

        _linuxZoomTarget = Handler?.PlatformView as Gtk.Widget;
        _linuxScrollController = null;
        if (_linuxZoomTarget is not null)
        {
            _linuxScrollController = Gtk.EventControllerScroll.New(
                Gtk.EventControllerScrollFlags.Vertical | Gtk.EventControllerScrollFlags.Discrete);
            _linuxScrollController.OnScroll += OnLinuxPointerWheelChanged;
            _linuxZoomTarget.AddController(_linuxScrollController);
        }
#endif
    }

    public bool UseCheckerboardBackground
    {
        get => (bool)GetValue(UseCheckerboardBackgroundProperty);
        set => SetValue(UseCheckerboardBackgroundProperty, value);
    }

    public bool AllowClipOutOfBounds
    {
        get => (bool)GetValue(AllowClipOutOfBoundsProperty);
        set => SetValue(AllowClipOutOfBoundsProperty, value);
    }

    public void SetInteractiveElements(IReadOnlyCollection<IInteractableElement> elements)
    {
        _elements.Clear();
        foreach (var element in elements)
        {
            _elements[element.Id] = element;
        }
    }

    public void SetSelectedElement(Guid? elementId)
    {
        foreach (var element in _elements.Values)
        {
            element.IsSelected = element.Id == elementId;
        }
    }

    public void SetCanvasSize(double width, double height)
    {
        if (width <= 0 || height <= 0 || (_canvasWidth == width && _canvasHeight == height)) return;
        _canvasWidth = width;
        _canvasHeight = height;
        ClampViewportTranslation();
        LayoutPreviews();
        UpdateOverviewVisibility();
        UpdateOverviewViewport();
        UpdateZoomControlsVisibility();
    }

    public void SetVideoSize(double width, double height)
    {
        if (width <= 0 || height <= 0 || (_videoWidth == width && _videoHeight == height)) return;
        _videoWidth = width;
        _videoHeight = height;
        _pendingFrameLayouts = null;
        LayoutPreviews();
        UpdateOverviewViewport();
        UpdateZoomControlsVisibility();
    }

    public void SetCurrentFrame(uint frame)
    {
        _pendingFrameLayouts = null;
        if (_currentFrame == frame) return;
        _currentFrame = frame;
        LayoutPreviews();
    }

    public void PrepareFrameLayout(uint frame, IReadOnlyList<IClip>? clips, bool reusePrepared = false)
    {
        if (reusePrepared && _pendingFrame == frame && _pendingFrameLayouts is not null) return;
        _pendingFrame = frame;
        _pendingFrameLayouts = LightweightPreviewLayoutHelper.BuildFrameLayouts(frame, clips, _videoWidth, _videoHeight);
    }

    public async Task<bool> ApplyPreparedPreviewsAsync(IReadOnlyList<PreparedPreview> previews)
    {
#if DIAGHUB_ENABLE_TRACE_SYSTEM
        using var dispatchMark = new UserMarkRange("Preview.DispatchApply", $"previews={previews.Count}, host=lightweight");
#endif
        if (Dispatcher.IsDispatchRequired)
        {
            return await Dispatcher.DispatchAsync(() => ApplyPreviews(previews));
        }

        return ApplyPreviews(previews);
    }

    public void ApplyPreparedPreviews(IReadOnlyList<PreparedPreview> previews) => ApplyPreviews(previews);

    public bool ApplyPreparedPreviews(IReadOnlyList<PreparedPreview> previews, uint frame)
        => ApplyPreviews(previews, frame);

    private bool ApplyPreviews(IReadOnlyList<PreparedPreview> previews, uint? frame = null)
    {
#if DIAGHUB_ENABLE_TRACE_SYSTEM
        using var applyMark = new UserMarkRange("Preview.Apply", $"previews={previews.Count}, host=lightweight");
#endif
        _generation++;
        var hasPreview = false;
        var views = new View?[previews.Count];
        var canvasIndex = -1;
        for (var i = 0; i < previews.Count; i++)
        {
            views[i] = PreviewErrorView.GetView(previews[i]);
            if (canvasIndex < 0 && previews[i].IsCanvasPreview) canvasIndex = i;
        }
        var layouts = frame.HasValue && _pendingFrame == frame.Value ? _pendingFrameLayouts : null;
        if (frame.HasValue)
        {
            _pendingFrameLayouts = null;
            _currentFrame = frame.Value;
        }

        if (canvasIndex >= 0)
        {
            foreach (var existing in _states.Values) existing.Clear();
            if (!_states.TryGetValue(Guid.Empty, out var state))
            {
                state = new PreviewState(Guid.Empty) { IsCanvasPreview = true };
                _states[Guid.Empty] = state;
                PreviewCanvas.Children.Add(state.Host);
            }
            if (views[canvasIndex] is { } canvasView) state.SetView(canvasView);
            state.Host.IsVisible = state.HasView;
            LayoutPreview(state);
            return state.HasView;
        }

        for (var i = 0; i < previews.Count; i++)
        {
            var preview = previews[i];
            if (preview.ClipId == Guid.Empty || preview.Source?.ClipType is ClipMode.AudioClip or ClipMode.MarkingClip) continue;

            if (!_states.TryGetValue(preview.ClipId, out var state))
            {
                state = new PreviewState(preview.ClipId);
                _states.Add(preview.ClipId, state);
                PreviewCanvas.Children.Add(state.Host);
            }

            state.Generation = _generation;
            state.Source = preview.Source;
            state.IsCanvasPreview = preview.IsCanvasPreview || preview.IsPositionedClipPreview;
            if (preview.Source is not null)
            {
                state.Host.ZIndex = ClipLayerOrder.GetPreviewZIndex(preview.Source.LayerIndex, preview.Source.SubLayerIndex);
            }
            if (views[i] is { } previewView)
            {
                state.SetView(previewView);
            }

            state.Host.IsVisible = state.HasView;
            LayoutPreview(state, layouts is not null && layouts.TryGetValue(preview.ClipId, out var rect) ? rect : null);
            hasPreview |= state.HasView;
        }

        foreach (var state in _states.Values)
        {
            if (state.Generation == _generation) continue;
            state.Clear();
        }

        return hasPreview;
    }

    private void LayoutPreviews()
    {
        if (_canvasWidth > 0 && _canvasHeight > 0 && _videoWidth > 0 && _videoHeight > 0)
        {
            var rect = LightweightPreviewLayoutHelper.GetRenderRect(_canvasWidth, _canvasHeight, _videoWidth, _videoHeight);
            AbsoluteLayout.SetLayoutBounds(CanvasBackground, rect);
            PreviewCanvas.ClipBounds = AllowClipOutOfBounds ? null : rect;
        }

        foreach (var state in _states.Values)
        {
            if (state.HasView) LayoutPreview(state);
        }
    }

    private void LayoutPreview(PreviewState state, Rect? preparedRect = null)
    {
        if (_canvasWidth <= 0 || _canvasHeight <= 0 || _videoWidth <= 0 || _videoHeight <= 0) return;

        var renderRect = LightweightPreviewLayoutHelper.GetRenderRect(_canvasWidth, _canvasHeight, _videoWidth, _videoHeight);
        if (state.IsCanvasPreview)
        {
            state.SetBounds(renderRect);
            return;
        }

        state.SetBounds(LightweightPreviewLayoutHelper.ComputeItemBounds(
            state.Id, state.Source, renderRect, _videoWidth, _videoHeight, _currentFrame, _elements, preparedRect));
    }

    #region Zoom / Pan / Overview

    internal EditorViewportState GetViewportState() => new(
        ZoomScale,
        ZoomContent.TranslationX,
        ZoomContent.TranslationY,
        _overviewDismissedByDoubleTap,
        OverviewImage.Source);

    internal void ApplyViewportState(EditorViewportState state)
    {
        var targetScale = Math.Clamp(state.Scale, MinZoomScale, MaxZoomScale);
        _zoomScale = targetScale;
        ZoomContent.Scale = targetScale;
        ZoomContent.TranslationX = state.TranslationX;
        ZoomContent.TranslationY = state.TranslationY;
        _overviewDismissedByDoubleTap = state.OverviewDismissed;
        if (_canvasWidth > 0d && _canvasHeight > 0d)
        {
            ClampViewportTranslation();
        }

        if (targetScale > MinZoomScale)
        {
            OverviewHost.Opacity = _isPointerOverOverview ? 1d : 0.5d;
            if (state.OverviewImageSource is not null)
            {
                Interlocked.Increment(ref _overviewImageSourceVersion);
                _overviewImageSourceRequested = true;
                OverviewImage.Source = state.OverviewImageSource;
            }
            else
            {
                EnsureOverviewImageSource();
            }
        }
        else
        {
            ReleaseOverviewImageSource();
        }

        UpdateOverviewVisibility();
        UpdateZoomControls();
        UpdateOverviewViewport();
        UpdateZoomControlsVisibility();
    }

    void IAndroidViewportGestureTarget.BeginAndroidViewportGesture(Point focalPoint)
    {
        _isViewportPinching = true;
        _pinchStartScale = ZoomScale;
        _androidViewportStartTranslationX = ZoomContent.TranslationX;
        _androidViewportStartTranslationY = ZoomContent.TranslationY;
        _androidViewportStartFocalPoint = focalPoint;
    }

    void IAndroidViewportGestureTarget.UpdateAndroidViewportGesture(double scale, Point focalPoint)
    {
        if (!_isViewportPinching) return;

        var oldScale = ZoomScale;
        var targetScale = Math.Clamp(_pinchStartScale * scale, MinZoomScale, MaxZoomScale);
        if (targetScale != oldScale)
        {
            _overviewDismissedByDoubleTap = false;
            OverviewHost.Opacity = _isPointerOverOverview ? 1d : 0.5d;
        }
        var contentX = (_androidViewportStartFocalPoint.X - _androidViewportStartTranslationX) / _pinchStartScale;
        var contentY = (_androidViewportStartFocalPoint.Y - _androidViewportStartTranslationY) / _pinchStartScale;
        _zoomScale = targetScale;
        ZoomContent.Scale = targetScale;
        ZoomContent.TranslationX = focalPoint.X - contentX * targetScale;
        ZoomContent.TranslationY = focalPoint.Y - contentY * targetScale;
        ClampViewportTranslation();
        if (ZoomScale > MinZoomScale)
        {
            EnsureOverviewImageSource();
        }
        else
        {
            ReleaseOverviewImageSource();
        }
        UpdateOverviewVisibility();
        UpdateZoomControls();
        UpdateOverviewViewport();
    }

    void IAndroidViewportGestureTarget.EndAndroidViewportGesture()
    {
        if (!_isViewportPinching) return;
        _isViewportPinching = false;
    }

    private void OnViewportPinchUpdated(object? sender, PinchGestureUpdatedEventArgs e)
    {
        switch (e.Status)
        {
            case GestureStatus.Started:
                _isViewportPinching = true;
                _pinchStartScale = ZoomScale;
                break;
            case GestureStatus.Running:
                ApplyZoom(
                    Math.Clamp(_pinchStartScale * e.Scale, MinZoomScale, MaxZoomScale),
                    e.ScaleOrigin.X * _canvasWidth,
                    e.ScaleOrigin.Y * _canvasHeight);
                break;
            case GestureStatus.Completed:
            case GestureStatus.Canceled:
                _isViewportPinching = false;
                break;
        }
    }

    private void OnViewportPanUpdated(object? sender, PanUpdatedEventArgs e)
    {
        switch (e.StatusType)
        {
            case GestureStatus.Started:
                _isViewportPanning = true;
                _viewportPanLastX = 0d;
                _viewportPanLastY = 0d;
                break;
            case GestureStatus.Running:
                if (!_isViewportPanning) return;
                PanViewportBy(e.TotalX - _viewportPanLastX, e.TotalY - _viewportPanLastY);
                _viewportPanLastX = e.TotalX;
                _viewportPanLastY = e.TotalY;
                break;
            case GestureStatus.Completed:
            case GestureStatus.Canceled:
                if (!_isViewportPanning) return;
                _isViewportPanning = false;
                ClampViewportTranslation();
                UpdateOverviewViewport();
                break;
        }
    }

#if WINDOWS
    private void OnWindowsPointerWheelChanged(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        var ctrlState = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(
            Windows.System.VirtualKey.Control);
        var point = e.GetCurrentPoint(_windowsZoomTarget);
        if ((ctrlState & Windows.UI.Core.CoreVirtualKeyStates.Down) == 0)
        {
            if (ZoomScale <= MinZoomScale || point.Properties.MouseWheelDelta == 0) return;

            var delta = point.Properties.MouseWheelDelta / 120d * 48d;
            if (point.Properties.IsHorizontalMouseWheel)
            {
                PanViewportBy(delta, 0d);
            }
            else
            {
                PanViewportBy(0d, -delta);
            }
            e.Handled = true;
            return;
        }

        if (point.Properties.IsHorizontalMouseWheel) return;

        ApplyZoom(
            Math.Clamp(ZoomScale * Math.Pow(1.15d, point.Properties.MouseWheelDelta / 120d), MinZoomScale, MaxZoomScale),
            point.Position.X,
            point.Position.Y);
        e.Handled = true;
    }
#endif

#if LINUX
    private bool OnLinuxPointerWheelChanged(Gtk.EventControllerScroll sender, Gtk.EventControllerScroll.ScrollSignalArgs e)
    {
        if (!sender.GetCurrentEventState().HasFlag(Gdk.ModifierType.ControlMask)) return false;

        var currentEvent = sender.GetCurrentEvent();
        if (!currentEvent.GetPosition(out var x, out var y))
        {
            x = _canvasWidth / 2d;
            y = _canvasHeight / 2d;
        }
        else if (_linuxZoomTarget?.Root is Gtk.Widget root
            && root.TranslateCoordinates(_linuxZoomTarget, x, y, out var localX, out var localY))
        {
            x = localX;
            y = localY;
        }
        else
        {
            x = _canvasWidth / 2d;
            y = _canvasHeight / 2d;
        }

        ApplyZoom(
            Math.Clamp(ZoomScale * Math.Pow(1.15d, -e.Dy), MinZoomScale, MaxZoomScale),
            x,
            y);
        return true;
    }
#endif

    private void ApplyZoom(double targetScale, double focalX, double focalY)
    {
        var oldScale = ZoomScale;
        targetScale = Math.Clamp(targetScale, MinZoomScale, MaxZoomScale);
        if (targetScale != oldScale)
        {
            _overviewDismissedByDoubleTap = false;
            OverviewHost.Opacity = _isPointerOverOverview ? 1d : 0.5d;
        }
        var contentX = (focalX - ZoomContent.TranslationX) / oldScale;
        var contentY = (focalY - ZoomContent.TranslationY) / oldScale;

        _zoomScale = targetScale;
        ZoomContent.Scale = _zoomScale;
        ZoomContent.TranslationX = focalX - contentX * _zoomScale;
        ZoomContent.TranslationY = focalY - contentY * _zoomScale;
        ClampViewportTranslation();
        if (ZoomScale > MinZoomScale)
        {
            EnsureOverviewImageSource();
        }
        else
        {
            ReleaseOverviewImageSource();
        }
        UpdateOverviewVisibility();
        UpdateZoomControls();
        UpdateOverviewViewport();
    }

    private void UpdateZoomControls()
    {
        ZoomOutButton.IsEnabled = ZoomScale > MinZoomScale;
        ZoomInButton.IsEnabled = ZoomScale < MaxZoomScale;
    }

    private void ZoomOutButton_Clicked(object? sender, EventArgs e)
    {
        ApplyZoom(
            Math.Max(MinZoomScale, ZoomScale / 1.25d),
            _canvasWidth / 2d,
            _canvasHeight / 2d);
    }

    private void ZoomInButton_Clicked(object? sender, EventArgs e)
    {
        ApplyZoom(
            Math.Min(MaxZoomScale, ZoomScale * 1.25d),
            _canvasWidth / 2d,
            _canvasHeight / 2d);
    }

    private void EnsureOverviewImageSource()
    {
        if (_overviewImageSourceRequested || _overviewImageSourceProvider is null) return;
        _overviewImageSourceRequested = true;
        _ = LoadOverviewImageSourceAsync(_overviewImageSourceProvider, _overviewImageSourceVersion);
    }

    private async Task LoadOverviewImageSourceAsync(Func<Task<ImageSource?>> provider, int version)
    {
        try
        {
            var source = await provider();
            if (version != Volatile.Read(ref _overviewImageSourceVersion)
                || ZoomScale <= MinZoomScale
                || !ReferenceEquals(provider, _overviewImageSourceProvider)) return;

            await Dispatcher.DispatchAsync(() =>
            {
                OverviewImage.Source = source;
                UpdateOverviewVisibility();
                UpdateOverviewViewport();
                UpdateZoomControlsVisibility();
            });
        }
        catch (Exception ex)
        {
            Log(ex, "Get overview image source", this);
        }
    }

    private void ReleaseOverviewImageSource()
    {
        if (!_overviewImageSourceRequested && !OverviewHost.IsVisible) return;
        Interlocked.Increment(ref _overviewImageSourceVersion);
        _overviewImageSourceRequested = false;
        OverviewImage.Source = null;
        UpdateOverviewVisibility();
        UpdateZoomControlsVisibility();
    }

    private void UpdateOverviewVisibility()
    {
        var viewportWidth = ViewportRoot.Width > 0d ? ViewportRoot.Width : _canvasWidth;
        var overviewWidth = OverviewHost.Width > 0d ? OverviewHost.Width : OverviewHost.WidthRequest;
        OverviewHost.IsVisible = OverviewImage.Source is not null
            && ZoomScale > MinZoomScale
            && !_overviewDismissedByDoubleTap
            && (viewportWidth <= 0d || overviewWidth <= viewportWidth * 0.5d);
    }

    private void ClampViewportTranslation()
    {
        ZoomContent.TranslationX = Math.Clamp(
            ZoomContent.TranslationX,
            _canvasWidth * (1d - ZoomScale),
            0d);
        ZoomContent.TranslationY = Math.Clamp(
            ZoomContent.TranslationY,
            _canvasHeight * (1d - ZoomScale),
            0d);
    }

    private void PanViewportBy(double deltaX, double deltaY)
    {
        if (ZoomScale <= MinZoomScale) return;
        ZoomContent.TranslationX += deltaX;
        ZoomContent.TranslationY += deltaY;
        ClampViewportTranslation();
        UpdateOverviewViewport();
    }

    private Point GetViewportCenterNormalized()
    {
        if (_canvasWidth <= 0d || _canvasHeight <= 0d) return new Point(0.5d, 0.5d);
        return new Point(
            Math.Clamp((-ZoomContent.TranslationX + _canvasWidth / 2d) / (_canvasWidth * ZoomScale), 0d, 1d),
            Math.Clamp((-ZoomContent.TranslationY + _canvasHeight / 2d) / (_canvasHeight * ZoomScale), 0d, 1d));
    }

    private void SetViewportCenter(double normalizedX, double normalizedY)
    {
        ZoomContent.TranslationX = _canvasWidth / 2d - Math.Clamp(normalizedX, 0d, 1d) * _canvasWidth * ZoomScale;
        ZoomContent.TranslationY = _canvasHeight / 2d - Math.Clamp(normalizedY, 0d, 1d) * _canvasHeight * ZoomScale;
        ClampViewportTranslation();
        UpdateOverviewViewport();
    }

    private Rect GetOverviewImageRect()
    {
        var width = OverviewCanvas.Width;
        var height = OverviewCanvas.Height;
        if (width <= 0d || height <= 0d || _videoWidth <= 0d || _videoHeight <= 0d)
            return Rect.Zero;

        var scale = Math.Min(width / _videoWidth, height / _videoHeight);
        var imageWidth = _videoWidth * scale;
        var imageHeight = _videoHeight * scale;
        return new Rect((width - imageWidth) / 2d, (height - imageHeight) / 2d, imageWidth, imageHeight);
    }

    private void UpdateOverviewViewport()
    {
        var imageRect = GetOverviewImageRect();
        if (imageRect.Width <= 0d || imageRect.Height <= 0d || _canvasWidth <= 0d || _canvasHeight <= 0d) return;

        var viewportWidth = imageRect.Width / ZoomScale;
        var viewportHeight = imageRect.Height / ZoomScale;
        var x = imageRect.X - ZoomContent.TranslationX / (_canvasWidth * ZoomScale) * imageRect.Width;
        var y = imageRect.Y - ZoomContent.TranslationY / (_canvasHeight * ZoomScale) * imageRect.Height;
        AbsoluteLayout.SetLayoutBounds(OverviewViewportIndicator, new Rect(x, y, viewportWidth, viewportHeight));
    }

    private void OnOverviewCanvasSizeChanged(object? sender, EventArgs e) => UpdateOverviewViewport();

    private void OnOverviewTapped(object? sender, TappedEventArgs e)
    {
        if (e.GetPosition(OverviewCanvas) is not Point point) return;
        var imageRect = GetOverviewImageRect();
        if (imageRect.Width <= 0d || imageRect.Height <= 0d) return;
        SetViewportCenter(
            (point.X - imageRect.X) / imageRect.Width,
            (point.Y - imageRect.Y) / imageRect.Height);
    }

    private void OnOverviewDoubleTapped(object? sender, TappedEventArgs e)
    {
        _overviewDismissedByDoubleTap = true;
        _isPointerOverOverview = false;
        OverviewHost.Opacity = 0.5d;
        UpdateOverviewVisibility();
        UpdateZoomControlsVisibility();
    }

    private void OnOverviewPointerEntered(object? sender, PointerEventArgs e)
    {
        _isPointerOverOverview = true;
        OverviewHost.Opacity = 1d;
    }

    private void OnOverviewPointerExited(object? sender, PointerEventArgs e)
    {
        _isPointerOverOverview = false;
        OverviewHost.Opacity = 0.5d;
    }

    private void OnOverviewPanUpdated(object? sender, PanUpdatedEventArgs e)
    {
        var imageRect = GetOverviewImageRect();
        if (imageRect.Width <= 0d || imageRect.Height <= 0d) return;

        switch (e.StatusType)
        {
            case GestureStatus.Started:
                var center = GetViewportCenterNormalized();
                _overviewPanStartX = center.X;
                _overviewPanStartY = center.Y;
                break;
            case GestureStatus.Running:
                SetViewportCenter(
                    _overviewPanStartX + e.TotalX / imageRect.Width,
                    _overviewPanStartY + e.TotalY / imageRect.Height);
                break;
        }
    }

    private void UpdateZoomControlsVisibility()
    {
        if (_canvasWidth <= 0d || _canvasHeight <= 0d || _videoWidth <= 0d || _videoHeight <= 0d)
            return;

        var renderRect = LightweightPreviewLayoutHelper.GetRenderRect(_canvasWidth, _canvasHeight, _videoWidth, _videoHeight);
        var bottomGap = _canvasHeight - (renderRect.Y + renderRect.Height);
        var leftGap = renderRect.X;
        var zoomControlsWidth = Math.Max(
            ZoomControlsHost.Width,
            OverviewHost.IsVisible ? OverviewHost.WidthRequest : 0d);
        var zoomControlsHeight = ZoomControlsHost.Height;
        var zoomStackHeight = zoomControlsHeight
            + (OverviewHost.IsVisible ? OverviewHost.HeightRequest + 8d : 0d);
        var hasZoomHorizontalRoom = zoomControlsWidth > 0d
            && leftGap >= zoomControlsWidth + LeftControlsHost.Margin.Left;
        var hasZoomVerticalRoom = zoomControlsHeight > 0d
            && bottomGap >= zoomStackHeight + LeftControlsHost.Margin.Bottom;

        _autoHideZoomControls = !hasZoomVerticalRoom && !hasZoomHorizontalRoom;

        Dispatcher.Dispatch(() =>
        {
            if (!_autoHideZoomControls)
            {
                CancelHideZoomControlsDebounce();
                ZoomControlsHost.Opacity = 1d;
            }
            else if (!_isPointerOverZoomControls)
            {
                ZoomControlsHost.Opacity = 0d;
            }
        });
    }

    private void OnZoomControlsHostSizeChanged(object? sender, EventArgs e) => UpdateZoomControlsVisibility();

    private void OnZoomControlsHostEntered(object? sender, PointerEventArgs e)
    {
        _isPointerOverZoomControls = true;
        CancelHideZoomControlsDebounce();
        ZoomControlsHost.Opacity = 1d;
    }

    private void OnZoomControlsHostExited(object? sender, PointerEventArgs e)
    {
        _isPointerOverZoomControls = false;
        if (_autoHideZoomControls)
        {
            ScheduleZoomControlsHide(250);
        }
    }

    private void ScheduleZoomControlsHide(int delayMs)
    {
        CancelHideZoomControlsDebounce();
        var cts = new CancellationTokenSource();
        _hideZoomControlsCts = cts;
        _ = HideZoomControlsAfterDelayAsync(delayMs, cts);
    }

    private async Task HideZoomControlsAfterDelayAsync(int delayMs, CancellationTokenSource cts)
    {
        try
        {
            await Task.Delay(delayMs, cts.Token);
            if (!_isPointerOverZoomControls && _autoHideZoomControls)
            {
                Dispatcher.Dispatch(() => ZoomControlsHost.Opacity = 0d);
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            if (ReferenceEquals(Interlocked.CompareExchange(ref _hideZoomControlsCts, null, cts), cts))
            {
                cts.Dispose();
            }
        }
    }

    private void CancelHideZoomControlsDebounce()
    {
        var cts = Interlocked.Exchange(ref _hideZoomControlsCts, null);
        if (cts is null) return;
        cts.Cancel();
        cts.Dispose();
    }

    #endregion

    public void AddReferenceLine(ReferenceLineOrientation? orientation) { }
    public void RemoveReferenceLine(string id) { }
    public void ClearReferenceLines() { }
    public string SerializeReferenceLines() => "[]";
    public void RestoreReferenceLines(string? json) { }
    public IInteractableEditor ConfigurePreviewRefresh(Func<Task>? callback) => this;
    public IInteractableEditor ConfigureOverviewImageSource(Func<Task<ImageSource?>>? provider)
    {
        Interlocked.Increment(ref _overviewImageSourceVersion);
        _overviewImageSourceProvider = provider;
        _overviewImageSourceRequested = false;
        OverviewImage.Source = null;
        UpdateOverviewVisibility();
        if (provider is not null && ZoomScale > MinZoomScale)
        {
            EnsureOverviewImageSource();
        }
        UpdateZoomControlsVisibility();
        return this;
    }
    public IInteractableEditor ConfigureInfoIndicator(bool isVisible, string? message) => this;
    public IInteractableEditor ConfigureElementClicked(InteractiveElementClickedHandler? callback) => this;
    public IInteractableEditor ConfigureBlankAreaClicked(Func<Task>? callback) => this;
    public IInteractableEditor ConfigureElementChanged(InteractiveElementChangedHandler? callback) => this;
    public IInteractableEditor ConfigureCustomHandles(CustomHandleProvider? provider, CustomHandleDragHandler? dragHandler) => this;

    private sealed class CheckerboardDrawable : IDrawable
    {
        private const float CellSize = 12;

        public void Draw(ICanvas canvas, RectF dirtyRect)
        {
            canvas.FillColor = Color.FromArgb("#E0E0E0");
            canvas.FillRectangle(dirtyRect);
            canvas.FillColor = Color.FromArgb("#B8B8B8");

            for (float y = 0; y < dirtyRect.Bottom; y += CellSize)
            {
                for (float x = 0; x < dirtyRect.Right; x += CellSize)
                {
                    if (((int)(x / CellSize) + (int)(y / CellSize)) % 2 == 0)
                    {
                        canvas.FillRectangle(x, y, CellSize, CellSize);
                    }
                }
            }
        }
    }

    private sealed class PreviewState(Guid id)
    {
        private Rect _bounds = new(double.NaN, double.NaN, double.NaN, double.NaN);
        private Grid? _imageBuffers;
        private Image? _imageA;
        private Image? _imageB;
        private Image? _activeImage;

        public Guid Id { get; } = id;
        public ContentView Host { get; } = new()
        {
            InputTransparent = true,
            HorizontalOptions = LayoutOptions.Fill,
            VerticalOptions = LayoutOptions.Fill
        };
        public IClip? Source { get; set; }
        public bool IsCanvasPreview { get; set; }
        public int Generation { get; set; }
        public bool HasView => Host.Content is not null;

        public void SetView(View incoming)
        {
            if (incoming is Image image && image.Source is not null)
            {
                SetImage(image);
                return;
            }

            _imageBuffers = null;
            _imageA = null;
            _imageB = null;
            _activeImage = null;
            if (Host.Content is HdrPreviewView currentHdr && incoming is HdrPreviewView incomingHdr)
            {
                currentHdr.Frame = incomingHdr.Frame;
                currentHdr.Rotation = incomingHdr.Rotation;
                return;
            }

            if (!ReferenceEquals(Host.Content, incoming)) Host.Content = incoming;
        }

        private void SetImage(Image incoming)
        {
            if (_imageBuffers is null)
            {
                _imageA = CreateImage();
                _imageB = CreateImage();
                _imageBuffers = new Grid { InputTransparent = true };
                _imageBuffers.Children.Add(_imageA);
                _imageBuffers.Children.Add(_imageB);
                _activeImage = _imageA;
                Host.Content = _imageBuffers;
            }

            var next = ReferenceEquals(_activeImage, _imageA) ? _imageB! : _imageA!;
            next.Aspect = incoming.Aspect;
            next.Rotation = incoming.Rotation;
            next.Source = incoming.Source;
            next.IsVisible = true;
            _activeImage!.IsVisible = false;
            _activeImage = next;
        }

        private static Image CreateImage() => new PreviewImage()
        {
            Aspect = Aspect.Fill,
            InputTransparent = true,
            HorizontalOptions = LayoutOptions.Fill,
            VerticalOptions = LayoutOptions.Fill,
            IsVisible = false
        };

        public void SetBounds(Rect bounds)
        {
            if (_bounds == bounds) return;
            _bounds = bounds;
            AbsoluteLayout.SetLayoutBounds(Host, bounds);
        }

        public void Clear()
        {
            Host.IsVisible = false;
            Source = null;
        }
    }
}
