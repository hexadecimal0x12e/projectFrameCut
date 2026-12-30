using Microsoft.Maui.Controls;
using Microsoft.Maui.Graphics;

namespace projectFrameCut.Controls;

/// <summary>
/// Lightweight native-backed preview host that wraps preview items using platform-native
/// containers, clipping, background/checkerboard drawing, Z-ordering, and double-buffered
/// image views instead of MAUI cross-platform layout wrappers.
/// </summary>
public class LightweightInteractableView : View
{
    public static readonly BindableProperty UseCheckerboardBackgroundProperty = BindableProperty.Create(
        nameof(UseCheckerboardBackground),
        typeof(bool),
        typeof(LightweightInteractableView),
        false,
        propertyChanged: static (bindable, _, newValue) =>
            ((LightweightInteractableView)bindable).NotifyBackgroundChanged());

    public static readonly BindableProperty ClipBoundsProperty = BindableProperty.Create(
        nameof(ClipBounds),
        typeof(Rect?),
        typeof(LightweightInteractableView),
        null,
        propertyChanged: static (bindable, _, _) =>
            ((LightweightInteractableView)bindable).NotifyLayoutChanged());

    public static readonly BindableProperty RenderRectProperty = BindableProperty.Create(
        nameof(RenderRect),
        typeof(Rect),
        typeof(LightweightInteractableView),
        Rect.Zero,
        propertyChanged: static (bindable, _, _) =>
            ((LightweightInteractableView)bindable).NotifyLayoutChanged());

    private readonly Dictionary<Guid, NativePreviewItem> _items = new();
    private readonly List<Guid> _itemOrder = new();

    public bool UseCheckerboardBackground
    {
        get => (bool)GetValue(UseCheckerboardBackgroundProperty);
        set => SetValue(UseCheckerboardBackgroundProperty, value);
    }

    public Rect? ClipBounds
    {
        get => (Rect?)GetValue(ClipBoundsProperty);
        set => SetValue(ClipBoundsProperty, value);
    }

    public Rect RenderRect
    {
        get => (Rect)GetValue(RenderRectProperty);
        set => SetValue(RenderRectProperty, value);
    }

    internal IReadOnlyDictionary<Guid, NativePreviewItem> Items => _items;
    internal IReadOnlyList<Guid> ItemOrder => _itemOrder;

    internal event Action? BackgroundChanged;
    internal event Action? LayoutChanged;
    internal event Action<NativePreviewItem>? ItemUpdated;
    internal event Action<NativePreviewItem>? ItemBoundsUpdated;
    internal event Action<Guid>? ItemRemoved;
    internal event Action? ItemsCleared;

    internal void SetRenderAndClip(Rect renderRect, Rect? clipBounds)
    {
        var changed = RenderRect != renderRect || ClipBounds != clipBounds;
        if (!changed) return;
        SetValue(RenderRectProperty, renderRect);
        SetValue(ClipBoundsProperty, clipBounds);
        NotifyLayoutChanged();
    }

    internal NativePreviewItem GetOrCreateItem(Guid id)
    {
        if (!_items.TryGetValue(id, out var item))
        {
            item = new NativePreviewItem(id);
            _items[id] = item;
            _itemOrder.Add(id);
        }
        return item;
    }

    internal bool TryGetItem(Guid id, out NativePreviewItem? item)
        => _items.TryGetValue(id, out item);

    internal void NotifyItemUpdated(NativePreviewItem item)
        => ItemUpdated?.Invoke(item);

    internal void NotifyItemBoundsUpdated(NativePreviewItem item)
        => ItemBoundsUpdated?.Invoke(item);

    internal void RemoveItem(Guid id)
    {
        if (_items.Remove(id))
        {
            _itemOrder.Remove(id);
            ItemRemoved?.Invoke(id);
        }
    }

    internal void ClearAll()
    {
        if (_items.Count == 0) return;
        _items.Clear();
        _itemOrder.Clear();
        ItemsCleared?.Invoke();
    }

    internal void HideAllExcept(Func<NativePreviewItem, bool> keep)
    {
        foreach (var item in _items.Values)
        {
            if (keep(item)) continue;
            if (!item.IsVisible) continue;
            item.IsVisible = false;
            ItemUpdated?.Invoke(item);
        }
    }

    private void NotifyBackgroundChanged() => BackgroundChanged?.Invoke();
    private void NotifyLayoutChanged() => LayoutChanged?.Invoke();
}

internal sealed class NativePreviewItem(Guid id)
{
    public Guid Id { get; } = id;
    public Rect Bounds { get; set; } = new(double.NaN, double.NaN, double.NaN, double.NaN);
    public int ZIndex { get; set; }
    public bool IsVisible { get; set; }
    public bool IsCanvasPreview { get; set; }
    public int Generation { get; set; }

    /// <summary>
    /// Arbitrary MAUI view content (e.g. HdrPreviewView, PreviewErrorView, BoxView).
    /// Mutually exclusive with <see cref="IsImageBuffer"/>.
    /// </summary>
    public View? Content { get; set; }

    /// <summary>
    /// When true, the platform handler renders <see cref="ImageSource"/> into two native
    /// image views for flicker-free double-buffered swapping.
    /// </summary>
    public bool IsImageBuffer { get; set; }
    public ImageSource? ImageSource { get; set; }
    public Aspect ImageAspect { get; set; } = Aspect.Fill;
    public double ImageRotation { get; set; }

    /// <summary>
    /// Monotonic token incremented whenever the displayed image source changes, so async
    /// native decoders can discard stale frames.
    /// </summary>
    public int ContentVersion { get; set; }

    public bool HasContent => IsImageBuffer ? ImageSource is not null : Content is not null;

    public void Clear()
    {
        IsVisible = false;
        Content = null;
        IsImageBuffer = false;
        ImageSource = null;
        ContentVersion++;
    }
}
