using projectFrameCut.ApplicationAPIBase.Interaction;
using projectFrameCut.Controls;
using projectFrameCut.Render.ClipsAndTracks;
using projectFrameCut.Render.RenderAPIBase.ClipAndTrack;
using projectFrameCut.Shared;

namespace projectFrameCut.InteractableEditor;

/// <summary>
/// Standalone lightweight preview editor backed directly by platform-native controls
/// via <see cref="LightweightInteractableView"/> handlers on every platform, with no
/// MAUI layout wrapper hierarchy and zero mode-switching branches during playback.
/// </summary>
public sealed class NativeLightweightInteractableEditor : LightweightInteractableView, ILightweightInteractableEditor
{
    public static readonly BindableProperty AllowClipOutOfBoundsProperty = BindableProperty.Create(
        nameof(AllowClipOutOfBounds),
        typeof(bool),
        typeof(NativeLightweightInteractableEditor),
        false,
        propertyChanged: static (bindable, _, _) => ((NativeLightweightInteractableEditor)bindable).LayoutPreviews());

    private readonly Dictionary<Guid, NativeItemState> _states = new();
    private readonly Dictionary<Guid, IInteractableElement> _elements = new();
    private double _canvasWidth;
    private double _canvasHeight;
    private double _videoWidth = 1920;
    private double _videoHeight = 1080;
    private uint _currentFrame;
    private int _generation;
    private uint _pendingFrame;
    private Dictionary<Guid, Rect>? _pendingFrameLayouts;

    public NativeLightweightInteractableEditor()
    {
        InputTransparent = true;
        HorizontalOptions = LayoutOptions.Fill;
        VerticalOptions = LayoutOptions.Fill;
        SizeChanged += (_, _) =>
        {
            if (Width > 0 && Height > 0)
            {
                SetCanvasSize(Width, Height);
            }
        };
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
        LayoutPreviews();
    }

    public void SetVideoSize(double width, double height)
    {
        if (width <= 0 || height <= 0 || (_videoWidth == width && _videoHeight == height)) return;
        _videoWidth = width;
        _videoHeight = height;
        _pendingFrameLayouts = null;
        LayoutPreviews();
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
        using var dispatchMark = new UserMarkRange("Preview.DispatchApply", $"previews={previews.Count}, host=lightweight-native");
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
        using var applyMark = new UserMarkRange("Preview.Apply", $"previews={previews.Count}, host=lightweight-native");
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
            foreach (var existing in _states.Values)
            {
                existing.Item.Clear();
                existing.Source = null;
                NotifyItemUpdated(existing.Item);
            }

            if (!_states.TryGetValue(Guid.Empty, out var state))
            {
                state = new NativeItemState(GetOrCreateItem(Guid.Empty)) { IsCanvasPreview = true };
                _states[Guid.Empty] = state;
            }
            state.Item.Generation = _generation;
            state.Item.IsCanvasPreview = true;
            if (views[canvasIndex] is { } canvasView) SetNativeItemView(state.Item, canvasView);
            state.Item.IsVisible = state.Item.HasContent;
            LayoutPreview(state);
            NotifyItemUpdated(state.Item);
            return state.Item.HasContent;
        }

        for (var i = 0; i < previews.Count; i++)
        {
            var preview = previews[i];
            if (preview.ClipId == Guid.Empty || preview.Source?.ClipType is ClipMode.AudioClip or ClipMode.MarkingClip) continue;

            if (!_states.TryGetValue(preview.ClipId, out var state))
            {
                state = new NativeItemState(GetOrCreateItem(preview.ClipId));
                _states.Add(preview.ClipId, state);
            }

            state.Item.Generation = _generation;
            state.Source = preview.Source;
            state.IsCanvasPreview = preview.IsCanvasPreview || preview.IsPositionedClipPreview;
            state.Item.IsCanvasPreview = state.IsCanvasPreview;
            if (preview.Source is not null)
            {
                state.Item.ZIndex = ClipLayerOrder.GetPreviewZIndex(preview.Source.LayerIndex, preview.Source.SubLayerIndex);
            }
            if (views[i] is { } previewView)
            {
                SetNativeItemView(state.Item, previewView);
            }

            state.Item.IsVisible = state.Item.HasContent;
            LayoutPreview(state, layouts is not null && layouts.TryGetValue(preview.ClipId, out var rect) ? rect : null);
            NotifyItemUpdated(state.Item);
            hasPreview |= state.Item.HasContent;
        }

        foreach (var state in _states.Values)
        {
            if (state.Item.Generation == _generation) continue;
            if (!state.Item.IsVisible && !state.Item.HasContent) continue;
            state.Item.Clear();
            state.Source = null;
            NotifyItemUpdated(state.Item);
        }

        return hasPreview;
    }

    private static void SetNativeItemView(NativePreviewItem item, View incoming)
    {
        if (incoming is Image image && image.Source is not null)
        {
            var sameSource = item.IsImageBuffer && ReferenceEquals(item.ImageSource, image.Source);
            item.Content = null;
            item.IsImageBuffer = true;
            item.ImageAspect = image.Aspect;
            item.ImageRotation = image.Rotation;
            if (!sameSource)
            {
                item.ImageSource = image.Source;
                item.ContentVersion++;
            }
            return;
        }

        item.IsImageBuffer = false;
        item.ImageSource = null;
        if (item.Content is HdrPreviewView currentHdr && incoming is HdrPreviewView incomingHdr)
        {
            currentHdr.Frame = incomingHdr.Frame;
            currentHdr.Rotation = incomingHdr.Rotation;
            return;
        }

        if (!ReferenceEquals(item.Content, incoming))
        {
            item.Content = incoming;
            item.ContentVersion++;
        }
    }

    private void LayoutPreviews()
    {
        if (_canvasWidth > 0 && _canvasHeight > 0 && _videoWidth > 0 && _videoHeight > 0)
        {
            var rect = LightweightPreviewLayoutHelper.GetRenderRect(_canvasWidth, _canvasHeight, _videoWidth, _videoHeight);
            SetRenderAndClip(rect, AllowClipOutOfBounds ? null : rect);
        }

        foreach (var state in _states.Values)
        {
            if (state.Item.HasContent)
            {
                var previousBounds = state.Item.Bounds;
                LayoutPreview(state);
                if (state.Item.Bounds != previousBounds)
                {
                    NotifyItemBoundsUpdated(state.Item);
                }
            }
        }
    }

    private void LayoutPreview(NativeItemState state, Rect? preparedRect = null)
    {
        if (_canvasWidth <= 0 || _canvasHeight <= 0 || _videoWidth <= 0 || _videoHeight <= 0) return;

        var renderRect = LightweightPreviewLayoutHelper.GetRenderRect(_canvasWidth, _canvasHeight, _videoWidth, _videoHeight);
        if (state.IsCanvasPreview)
        {
            state.Item.Bounds = renderRect;
            return;
        }

        state.Item.Bounds = LightweightPreviewLayoutHelper.ComputeItemBounds(
            state.Item.Id, state.Source, renderRect, _videoWidth, _videoHeight, _currentFrame, _elements, preparedRect);
    }

    public void AddReferenceLine(ReferenceLineOrientation? orientation) { }
    public void RemoveReferenceLine(string id) { }
    public void ClearReferenceLines() { }
    public string SerializeReferenceLines() => "[]";
    public void RestoreReferenceLines(string? json) { }
    public IInteractableEditor ConfigurePreviewRefresh(Func<Task>? callback) => this;
    public IInteractableEditor ConfigureOverviewImageSource(Func<Task<ImageSource?>>? provider) => this;
    public IInteractableEditor ConfigureInfoIndicator(bool isVisible, string? message) => this;
    public IInteractableEditor ConfigureElementClicked(InteractiveElementClickedHandler? callback) => this;
    public IInteractableEditor ConfigureBlankAreaClicked(Func<Task>? callback) => this;
    public IInteractableEditor ConfigureElementChanged(InteractiveElementChangedHandler? callback) => this;
    public IInteractableEditor ConfigureCustomHandles(CustomHandleProvider? provider, CustomHandleDragHandler? dragHandler) => this;

    // Explicit IContentView / IPadding members required by IInteractableEditor.
    // Content is managed natively by LightweightInteractableViewHandler rather than a MAUI wrapper view.
    object? IContentView.Content => null;
    IView? IContentView.PresentedContent => null;
    Thickness IPadding.Padding => Thickness.Zero;

    Size IContentView.CrossPlatformMeasure(double widthConstraint, double heightConstraint)
        => Measure(widthConstraint, heightConstraint);

    Size IContentView.CrossPlatformArrange(Rect bounds)
    {
        Arrange(bounds);
        return bounds.Size;
    }

    Size ICrossPlatformLayout.CrossPlatformMeasure(double widthConstraint, double heightConstraint)
        => Measure(widthConstraint, heightConstraint);

    Size ICrossPlatformLayout.CrossPlatformArrange(Rect bounds)
    {
        Arrange(bounds);
        return bounds.Size;
    }

    private sealed class NativeItemState(NativePreviewItem item)
    {
        public NativePreviewItem Item { get; } = item;
        public IClip? Source { get; set; }
        public bool IsCanvasPreview { get; set; }
    }
}
