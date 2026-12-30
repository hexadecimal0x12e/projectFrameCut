#if LINUX
using Microsoft.Maui;
using Microsoft.Maui.Controls;
using Microsoft.Maui.Graphics;
using Microsoft.Maui.Handlers;
using Microsoft.Maui.Platform;
using projectFrameCut.Controls;

namespace projectFrameCut.Platforms.Linux;

internal sealed class LightweightInteractableViewHandler : ViewHandler<LightweightInteractableView, Gtk.Fixed>
{
    public static readonly IPropertyMapper<LightweightInteractableView, LightweightInteractableViewHandler> Mapper =
        new PropertyMapper<LightweightInteractableView, LightweightInteractableViewHandler>(ViewMapper);

    private readonly Dictionary<Guid, GtkPreviewHost> _hosts = new();
    private Gtk.DrawingArea? _backgroundArea;
    private Gtk.Fixed? _root;
    private bool _useCheckerboard;
    private Rect _renderRect;

    public LightweightInteractableViewHandler() : base(Mapper)
    {
    }

    protected override Gtk.Fixed CreatePlatformView()
    {
        var root = Gtk.Fixed.New();
        root.CanTarget = false;
        root.Overflow = Gtk.Overflow.Hidden;

        _backgroundArea = Gtk.DrawingArea.New();
        _backgroundArea.CanTarget = false;
        _backgroundArea.Visible = false;
        _backgroundArea.SetDrawFunc(DrawBackground);
        root.Put(_backgroundArea, 0, 0);

        _root = root;
        return root;
    }

    protected override void ConnectHandler(Gtk.Fixed platformView)
    {
        base.ConnectHandler(platformView);
        VirtualView.BackgroundChanged += OnBackgroundChanged;
        VirtualView.LayoutChanged += OnLayoutChanged;
        VirtualView.ItemUpdated += OnItemUpdated;
        VirtualView.ItemRemoved += OnItemRemoved;
        VirtualView.ItemsCleared += OnItemsCleared;

        OnBackgroundChanged();
        OnLayoutChanged();
        foreach (var id in VirtualView.ItemOrder)
        {
            if (VirtualView.TryGetItem(id, out var item) && item is not null)
                ApplyItem(item);
        }
    }

    protected override void DisconnectHandler(Gtk.Fixed platformView)
    {
        VirtualView.BackgroundChanged -= OnBackgroundChanged;
        VirtualView.LayoutChanged -= OnLayoutChanged;
        VirtualView.ItemUpdated -= OnItemUpdated;
        VirtualView.ItemRemoved -= OnItemRemoved;
        VirtualView.ItemsCleared -= OnItemsCleared;

        OnItemsCleared();
        _backgroundArea = null;
        _root = null;
        base.DisconnectHandler(platformView);
    }

    private void OnBackgroundChanged()
    {
        _useCheckerboard = VirtualView.UseCheckerboardBackground;
        _backgroundArea?.QueueDraw();
    }

    private void OnLayoutChanged()
    {
        if (_root is null || _backgroundArea is null) return;

        _renderRect = VirtualView.RenderRect;
        _root.Overflow = VirtualView.ClipBounds is not null ? Gtk.Overflow.Hidden : Gtk.Overflow.Visible;

        if (_renderRect.Width > 0 && _renderRect.Height > 0)
        {
            _backgroundArea.SetContentWidth(Math.Max(0, (int)Math.Round(_renderRect.Width)));
            _backgroundArea.SetContentHeight(Math.Max(0, (int)Math.Round(_renderRect.Height)));
            _root.Move(_backgroundArea, _renderRect.X, _renderRect.Y);
            _backgroundArea.Visible = true;
            _backgroundArea.QueueDraw();
        }
        else
        {
            _backgroundArea.Visible = false;
        }
    }

    private void DrawBackground(Gtk.DrawingArea area, Cairo.Context cr, int width, int height)
    {
        if (!_useCheckerboard)
        {
            cr.SetSourceRgb(0, 0, 0);
            cr.Rectangle(0, 0, width, height);
            cr.Fill();
            return;
        }

        const int cell = 12;
        cr.SetSourceRgb(0xE0 / 255.0, 0xE0 / 255.0, 0xE0 / 255.0);
        cr.Rectangle(0, 0, width, height);
        cr.Fill();

        cr.SetSourceRgb(0xB8 / 255.0, 0xB8 / 255.0, 0xB8 / 255.0);
        for (var y = 0; y < height; y += cell)
        {
            for (var x = 0; x < width; x += cell)
            {
                if (((x / cell) + (y / cell)) % 2 == 0)
                    cr.Rectangle(x, y, cell, cell);
            }
        }
        cr.Fill();
    }

    private void OnItemUpdated(NativePreviewItem item)
    {
        ApplyItem(item);
        ReorderChildrenByZIndex();
    }

    private void OnItemRemoved(Guid id)
    {
        if (_hosts.Remove(id, out var host))
        {
            host.ClearContent();
            _root?.Remove(host.Container);
        }
    }

    private void OnItemsCleared()
    {
        foreach (var host in _hosts.Values)
        {
            host.ClearContent();
            _root?.Remove(host.Container);
        }
        _hosts.Clear();
    }

    private void ApplyItem(NativePreviewItem item)
    {
        if (_root is null || MauiContext is null) return;

        if (!_hosts.TryGetValue(item.Id, out var host))
        {
            host = new GtkPreviewHost();
            _hosts[item.Id] = host;
            _root.Put(host.Container, 0, 0);
        }

        host.ZIndex = item.ZIndex;
        host.Container.Visible = item.IsVisible && item.HasContent;

        if (item.Bounds.Width >= 0 && item.Bounds.Height >= 0
            && !double.IsNaN(item.Bounds.X) && !double.IsNaN(item.Bounds.Y))
        {
            host.UpdateBounds(_root, item.Bounds.X, item.Bounds.Y, item.Bounds.Width, item.Bounds.Height);
        }

        if (item.IsImageBuffer && item.ImageSource is not null)
        {
            host.SetImage(item.ImageSource, item.ImageAspect, item.ImageRotation, item.ContentVersion, MauiContext);
        }
        else if (item.Content is not null)
        {
            host.SetContent(item.Content, MauiContext);
        }
        else
        {
            host.ClearContent();
        }
    }

    private void ReorderChildrenByZIndex()
    {
        if (_root is null || _hosts.Count <= 1) return;

        Gtk.Widget? previous = _backgroundArea;
        foreach (var host in _hosts.Values.OrderBy(h => h.ZIndex))
        {
            if (previous is not null)
                host.Container.InsertAfter(_root, previous);
            previous = host.Container;
        }
    }

    private sealed class GtkPreviewHost
    {
        public Gtk.Overlay Container { get; } = Gtk.Overlay.New();
        public int ZIndex { get; set; }

        private PreviewImage? _imageA;
        private PreviewImage? _imageB;
        private Gtk.Widget? _nativeImageA;
        private Gtk.Widget? _nativeImageB;
        private int _activeSlot = -1;
        private int _lastImageVersion = -1;
        private View? _currentMauiView;
        private Gtk.Widget? _currentNativeView;
        private double _x = double.NaN, _y = double.NaN, _w = -1, _h = -1;

        public GtkPreviewHost()
        {
            Container.CanTarget = false;
            Container.Visible = false;
        }

        public void UpdateBounds(Gtk.Fixed root, double x, double y, double w, double h)
        {
            if (_x == x && _y == y && _w == w && _h == h) return;
            _x = x; _y = y; _w = w; _h = h;
            root.Move(Container, x, y);
            Container.SetSizeRequest(Math.Max(0, (int)Math.Round(w)), Math.Max(0, (int)Math.Round(h)));
        }

        public void SetContent(View incoming, IMauiContext mauiContext)
        {
            ClearImages();
            if (ReferenceEquals(_currentMauiView, incoming) && _currentNativeView is not null)
                return;

            if (_currentNativeView is not null)
            {
                Container.RemoveOverlay(_currentNativeView);
                _currentNativeView = null;
            }

            _currentMauiView = incoming;
            _currentNativeView = incoming.ToPlatform(mauiContext);
            Container.AddOverlay(_currentNativeView);
        }

        public void SetImage(ImageSource source, Aspect aspect, double rotation, int contentVersion, IMauiContext mauiContext)
        {
            if (_currentNativeView is not null)
            {
                Container.RemoveOverlay(_currentNativeView);
                _currentNativeView = null;
                _currentMauiView = null;
            }

            if (_imageA is null || _imageB is null)
            {
                _imageA = CreateImage();
                _imageB = CreateImage();
                _nativeImageA = _imageA.ToPlatform(mauiContext);
                _nativeImageB = _imageB.ToPlatform(mauiContext);
                Container.AddOverlay(_nativeImageA);
                Container.AddOverlay(_nativeImageB);
                _activeSlot = 0;
            }

            if (_lastImageVersion == contentVersion)
            {
                var current = _activeSlot == 0 ? _imageA : _imageB;
                current.Aspect = aspect;
                current.Rotation = rotation;
                return;
            }

            _lastImageVersion = contentVersion;
            var nextSlot = _activeSlot == 0 ? 1 : 0;
            var next = nextSlot == 0 ? _imageA : _imageB;
            var nextNative = nextSlot == 0 ? _nativeImageA : _nativeImageB;
            var prevNative = _activeSlot == 0 ? _nativeImageA : _nativeImageB;

            next.Aspect = aspect;
            next.Rotation = rotation;
            next.Source = source;
            if (nextNative is not null) nextNative.Visible = true;
            if (prevNative is not null && !ReferenceEquals(prevNative, nextNative)) prevNative.Visible = false;
            _activeSlot = nextSlot;
        }

        public void ClearContent()
        {
            ClearImages();
            if (_currentNativeView is not null)
            {
                Container.RemoveOverlay(_currentNativeView);
                _currentNativeView = null;
                _currentMauiView = null;
            }
        }

        private void ClearImages()
        {
            _lastImageVersion = -1;
            if (_nativeImageA is not null) Container.RemoveOverlay(_nativeImageA);
            if (_nativeImageB is not null) Container.RemoveOverlay(_nativeImageB);
            _nativeImageA = null;
            _nativeImageB = null;
            _imageA = null;
            _imageB = null;
            _activeSlot = -1;
        }

        private static PreviewImage CreateImage() => new()
        {
            Aspect = Aspect.Fill,
            InputTransparent = true,
            HorizontalOptions = LayoutOptions.Fill,
            VerticalOptions = LayoutOptions.Fill,
        };
    }
}
#endif
