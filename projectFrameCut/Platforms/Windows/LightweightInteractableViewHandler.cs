#if WINDOWS
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Maui;
using Microsoft.Maui.Controls;
using Microsoft.Maui.Graphics;
using Microsoft.Maui.Handlers;
using Microsoft.Maui.Platform;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using projectFrameCut.Controls;
using NativeCanvas = Microsoft.UI.Xaml.Controls.Canvas;
using NativeGrid = Microsoft.UI.Xaml.Controls.Grid;
using NativeImage = Microsoft.UI.Xaml.Controls.Image;
using NativeImageSource = Microsoft.UI.Xaml.Media.ImageSource;
using NativeRectangle = Microsoft.UI.Xaml.Shapes.Rectangle;
using NativeRectangleGeometry = Microsoft.UI.Xaml.Media.RectangleGeometry;
using NativeSolidColorBrush = Microsoft.UI.Xaml.Media.SolidColorBrush;
using ImageSource = Microsoft.Maui.Controls.ImageSource;
using Stretch = Microsoft.UI.Xaml.Media.Stretch;
using Rect = Microsoft.Maui.Graphics.Rect;
using View = Microsoft.Maui.Controls.View;
using Visibility = Microsoft.UI.Xaml.Visibility;

namespace projectFrameCut.Platforms.Windows;

internal sealed class LightweightInteractableViewHandler : ViewHandler<LightweightInteractableView, NativeCanvas>
{
    public static readonly IPropertyMapper<LightweightInteractableView, LightweightInteractableViewHandler> Mapper =
        new PropertyMapper<LightweightInteractableView, LightweightInteractableViewHandler>(ViewMapper);

    private readonly Dictionary<Guid, WinUIPreviewHost> _hosts = new();
    private readonly ConditionalWeakTable<ImageSource, CachedNativeImage> _imageCache = new();
    private NativeCanvas? _root;
    private NativeRectangle? _blackBackground;
    private NativeImage? _checkerboardBackground;
    private int _checkerboardWidth;
    private int _checkerboardHeight;
    private IImageSourceServiceProvider? _imageSourceServiceProvider;

    public LightweightInteractableViewHandler() : base(Mapper)
    {
    }

    protected override NativeCanvas CreatePlatformView()
    {
        var root = new NativeCanvas
        {
            IsHitTestVisible = false,
            Background = new NativeSolidColorBrush(global::Windows.UI.Color.FromArgb(0, 0, 0, 0)),
        };

        _blackBackground = new NativeRectangle
        {
            IsHitTestVisible = false,
            Fill = new NativeSolidColorBrush(global::Windows.UI.Color.FromArgb(255, 0, 0, 0)),
            Visibility = Visibility.Collapsed,
        };
        NativeCanvas.SetZIndex(_blackBackground, int.MinValue);

        _checkerboardBackground = new NativeImage
        {
            IsHitTestVisible = false,
            Stretch = Microsoft.UI.Xaml.Media.Stretch.Fill,
            Visibility = Visibility.Collapsed,
        };
        NativeCanvas.SetZIndex(_checkerboardBackground, int.MinValue + 1);

        root.Children.Add(_blackBackground);
        root.Children.Add(_checkerboardBackground);
        _root = root;
        return root;
    }

    protected override void ConnectHandler(NativeCanvas platformView)
    {
        base.ConnectHandler(platformView);
        _imageSourceServiceProvider = MauiContext?.Services.GetService<IImageSourceServiceProvider>();
        VirtualView.BackgroundChanged += OnBackgroundChanged;
        VirtualView.LayoutChanged += OnLayoutChanged;
        VirtualView.ItemUpdated += OnItemUpdated;
        VirtualView.ItemBoundsUpdated += OnItemBoundsUpdated;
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

    protected override void DisconnectHandler(NativeCanvas platformView)
    {
        VirtualView.BackgroundChanged -= OnBackgroundChanged;
        VirtualView.LayoutChanged -= OnLayoutChanged;
        VirtualView.ItemUpdated -= OnItemUpdated;
        VirtualView.ItemBoundsUpdated -= OnItemBoundsUpdated;
        VirtualView.ItemRemoved -= OnItemRemoved;
        VirtualView.ItemsCleared -= OnItemsCleared;

        OnItemsCleared();
        platformView.Clip = null;
        _imageSourceServiceProvider = null;
        _checkerboardBackground = null;
        _blackBackground = null;
        _root = null;
        base.DisconnectHandler(platformView);
    }

    private void OnBackgroundChanged()
    {
        if (_checkerboardBackground is null) return;
        var visible = VirtualView.UseCheckerboardBackground && VirtualView.RenderRect.Width > 0 && VirtualView.RenderRect.Height > 0;
        if (visible)
            EnsureCheckerboardBitmap(VirtualView.RenderRect.Width, VirtualView.RenderRect.Height);
        _checkerboardBackground.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnLayoutChanged()
    {
        if (_root is null || _blackBackground is null || _checkerboardBackground is null) return;

        var renderRect = VirtualView.RenderRect;
        if (renderRect.Width > 0 && renderRect.Height > 0)
        {
            NativeCanvas.SetLeft(_blackBackground, renderRect.X);
            NativeCanvas.SetTop(_blackBackground, renderRect.Y);
            _blackBackground.Width = renderRect.Width;
            _blackBackground.Height = renderRect.Height;
            _blackBackground.Visibility = Visibility.Visible;

            NativeCanvas.SetLeft(_checkerboardBackground, renderRect.X);
            NativeCanvas.SetTop(_checkerboardBackground, renderRect.Y);
            _checkerboardBackground.Width = renderRect.Width;
            _checkerboardBackground.Height = renderRect.Height;
            if (VirtualView.UseCheckerboardBackground)
            {
                EnsureCheckerboardBitmap(renderRect.Width, renderRect.Height);
                _checkerboardBackground.Visibility = Visibility.Visible;
            }
            else
            {
                _checkerboardBackground.Visibility = Visibility.Collapsed;
            }
        }
        else
        {
            _blackBackground.Visibility = Visibility.Collapsed;
            _checkerboardBackground.Visibility = Visibility.Collapsed;
        }

        if (VirtualView.ClipBounds is Rect clip)
        {
            var winRect = new global::Windows.Foundation.Rect(clip.X, clip.Y, clip.Width, clip.Height);
            if (_root.Clip is NativeRectangleGeometry geometry)
            {
                if (geometry.Rect != winRect) geometry.Rect = winRect;
            }
            else
            {
                _root.Clip = new NativeRectangleGeometry { Rect = winRect };
            }
        }
        else
        {
            _root.Clip = null;
        }
    }

    private void EnsureCheckerboardBitmap(double logicalWidth, double logicalHeight)
    {
        if (_checkerboardBackground is null) return;

        var width = Math.Clamp((int)Math.Ceiling(logicalWidth), 2, 2048);
        var height = Math.Clamp((int)Math.Ceiling(logicalHeight), 2, 2048);
        if (_checkerboardBackground.Source is not null && _checkerboardWidth == width && _checkerboardHeight == height)
            return;

        _checkerboardWidth = width;
        _checkerboardHeight = height;

        const int cellSize = 12;
        var bitmap = new WriteableBitmap(width, height);
        var pixels = new byte[width * height * 4];
        var evenRow = new byte[width * 4];
        var oddRow = new byte[width * 4];

        for (var x = 0; x < width; x++)
        {
            var isEvenCell = (x / cellSize) % 2 == 0;
            var offset = x * 4;
            // BGRA32: even cell = #B8B8B8, odd cell = #E0E0E0
            var cEven = isEvenCell ? (byte)0xB8 : (byte)0xE0;
            var cOdd = isEvenCell ? (byte)0xE0 : (byte)0xB8;
            evenRow[offset] = cEven;
            evenRow[offset + 1] = cEven;
            evenRow[offset + 2] = cEven;
            evenRow[offset + 3] = 0xFF;

            oddRow[offset] = cOdd;
            oddRow[offset + 1] = cOdd;
            oddRow[offset + 2] = cOdd;
            oddRow[offset + 3] = 0xFF;
        }

        var rowStride = width * 4;
        for (var y = 0; y < height; y++)
        {
            var src = (y / cellSize) % 2 == 0 ? evenRow : oddRow;
            Buffer.BlockCopy(src, 0, pixels, y * rowStride, rowStride);
        }

        using var stream = bitmap.PixelBuffer.AsStream();
        stream.Write(pixels, 0, pixels.Length);
        bitmap.Invalidate();
        _checkerboardBackground.Source = bitmap;
    }

    private void OnItemUpdated(NativePreviewItem item) => ApplyItem(item);

    private void OnItemBoundsUpdated(NativePreviewItem item)
    {
        if (_hosts.TryGetValue(item.Id, out var host)
            && item.Bounds.Width >= 0 && item.Bounds.Height >= 0
            && !double.IsNaN(item.Bounds.X) && !double.IsNaN(item.Bounds.Y))
        {
            host.UpdateBounds(item.Bounds);
        }
    }

    private void OnItemRemoved(Guid id)
    {
        if (_hosts.Remove(id, out var host))
        {
            host.ClearContent();
            _root?.Children.Remove(host.Container);
        }
    }

    private void OnItemsCleared()
    {
        foreach (var host in _hosts.Values)
        {
            host.ClearContent();
            _root?.Children.Remove(host.Container);
        }
        _hosts.Clear();
    }

    private void ApplyItem(NativePreviewItem item)
    {
        if (_root is null || MauiContext is null) return;

        if (!_hosts.TryGetValue(item.Id, out var host))
        {
            host = new WinUIPreviewHost();
            _hosts[item.Id] = host;
            _root.Children.Add(host.Container);
        }

        host.SetZIndex(item.ZIndex);
        host.SetVisible(item.IsVisible && item.HasContent);

        if (item.Bounds.Width >= 0 && item.Bounds.Height >= 0
            && !double.IsNaN(item.Bounds.X) && !double.IsNaN(item.Bounds.Y))
        {
            host.UpdateBounds(item.Bounds);
        }

        if (item.IsImageBuffer && item.ImageSource is not null)
        {
            host.SetImage(item.ImageSource, item.ImageAspect, item.ImageRotation, item.ContentVersion, _imageSourceServiceProvider, _imageCache);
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

    private sealed class CachedNativeImage
    {
        public bool IsResolved { get; set; }
        public bool IsOpened { get; set; }
        public IImageSourceServiceResult<NativeImageSource>? ServiceResult { get; set; }
        public NativeImageSource? Value { get; set; }
        public Task<NativeImageSource?>? PendingTask { get; set; }

        public bool IsReadyForImmediateSwap
            => IsResolved && Value is not null && (IsOpened || Value is BitmapSource { PixelWidth: > 0, PixelHeight: > 0 });
    }

    private sealed class WinUIPreviewHost
    {
        public NativeGrid Container { get; } = new()
        {
            IsHitTestVisible = false,
            Visibility = Visibility.Collapsed,
        };

        private NativeImage? _imageA;
        private NativeImage? _imageB;
        private NativeImage? _activeImage;
        private NativeImage? _pendingSwapImage;
        private CachedNativeImage? _pendingSwapEntry;
        private View? _currentMauiView;
        private FrameworkElement? _currentNativeView;
        private int _lastImageVersion = -1;
        private int _pendingLoadVersion;
        private int _lastZIndex = int.MinValue;
        private bool _lastVisible;
        private Rect _bounds = new(double.NaN, double.NaN, double.NaN, double.NaN);

        public void SetZIndex(int zIndex)
        {
            if (_lastZIndex == zIndex) return;
            _lastZIndex = zIndex;
            NativeCanvas.SetZIndex(Container, zIndex >= int.MaxValue ? int.MaxValue - 5 : zIndex);
        }

        public void SetVisible(bool visible)
        {
            if (_lastVisible == visible) return;
            _lastVisible = visible;
            Container.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        }

        public void UpdateBounds(Rect bounds)
        {
            if (_bounds == bounds) return;
            _bounds = bounds;
            NativeCanvas.SetLeft(Container, bounds.X);
            NativeCanvas.SetTop(Container, bounds.Y);
            Container.Width = Math.Max(0, bounds.Width);
            Container.Height = Math.Max(0, bounds.Height);
        }

        public void SetContent(View incoming, IMauiContext mauiContext)
        {
            ClearImages();
            if (ReferenceEquals(_currentMauiView, incoming) && _currentNativeView is not null)
                return;

            if (_currentNativeView is not null)
            {
                Container.Children.Remove(_currentNativeView);
                _currentNativeView = null;
            }

            _currentMauiView = incoming;
            _currentNativeView = incoming.ToPlatform(mauiContext);
            Container.Children.Add(_currentNativeView);
        }

        public void SetImage(
            ImageSource source,
            Aspect aspect,
            double rotation,
            int contentVersion,
            IImageSourceServiceProvider? serviceProvider,
            ConditionalWeakTable<ImageSource, CachedNativeImage> imageCache)
        {
            if (_lastImageVersion == contentVersion && _activeImage is not null)
            {
                ApplyImageTransform(_activeImage, aspect, rotation);
                if (_pendingSwapImage is not null)
                {
                    ApplyImageTransform(_pendingSwapImage, aspect, rotation);
                }
                return;
            }

            _lastImageVersion = contentVersion;
            var loadVersion = Interlocked.Increment(ref _pendingLoadVersion);
            DetachPendingSwap();

            if (_currentNativeView is not null)
            {
                Container.Children.Remove(_currentNativeView);
                _currentNativeView = null;
                _currentMauiView = null;
            }

            EnsureImageBuffers();

            var entry = imageCache.GetOrCreateValue(source);
            if (entry.IsResolved)
            {
                if (entry.Value is not null)
                {
                    ApplyResolvedImage(entry, entry.Value, aspect, rotation, loadVersion);
                }
                return;
            }

            if (entry.PendingTask is null)
            {
                if (serviceProvider is null) return;
                var service = serviceProvider.GetImageSourceService(source);
                if (service is null) return;

                entry.PendingTask = ResolveImageAsync(service, source, entry);
            }

            WaitAndApplyImageAsync(entry, entry.PendingTask, aspect, rotation, loadVersion);
        }

        private static async Task<NativeImageSource?> ResolveImageAsync(
            IImageSourceService service,
            ImageSource source,
            CachedNativeImage entry)
        {
            try
            {
                var result = await service.GetImageSourceAsync(source);
                entry.ServiceResult = result;
                entry.Value = result?.Value;
                entry.IsResolved = true;
                return entry.Value;
            }
            finally
            {
                entry.PendingTask = null;
            }
        }

        private async void WaitAndApplyImageAsync(
            CachedNativeImage entry,
            Task<NativeImageSource?> task,
            Aspect aspect,
            double rotation,
            int loadVersion)
        {
            var value = await task;
            if (loadVersion != Volatile.Read(ref _pendingLoadVersion) || value is null || _imageA is null || _imageB is null)
                return;

            ApplyResolvedImage(entry, value, aspect, rotation, loadVersion);
        }

        private void ApplyResolvedImage(
            CachedNativeImage entry,
            NativeImageSource value,
            Aspect aspect,
            double rotation,
            int loadVersion)
        {
            if (_imageA is null || _imageB is null) return;

            var next = ReferenceEquals(_activeImage, _imageA) ? _imageB : _imageA;
            ApplyImageTransform(next, aspect, rotation);

            if (!ReferenceEquals(next.Source, value))
            {
                next.Source = value;
            }

            var hasActiveContent = _activeImage is not null
                && _activeImage.Visibility == Visibility.Visible
                && _activeImage.Source is not null;

            if (entry.IsReadyForImmediateSwap || !hasActiveContent)
            {
                if (!hasActiveContent)
                {
                    _pendingSwapImage = next;
                    _pendingSwapEntry = entry;
                    next.ImageOpened += OnPendingImageOpened;
                    next.ImageFailed += OnPendingImageFailed;
                }
                CompleteSwap(next);
                return;
            }

            _pendingSwapImage = next;
            _pendingSwapEntry = entry;
            next.ImageOpened += OnPendingImageOpened;
            next.ImageFailed += OnPendingImageFailed;
        }

        private void OnPendingImageOpened(object sender, RoutedEventArgs e)
        {
            if (_pendingSwapImage is not { } next || !ReferenceEquals(sender, next))
                return;

            if (_pendingSwapEntry is { } entry)
            {
                entry.IsOpened = true;
            }

            DetachPendingSwap();
            CompleteSwap(next);
        }

        private void OnPendingImageFailed(object sender, ExceptionRoutedEventArgs e)
        {
            if (!ReferenceEquals(sender, _pendingSwapImage))
                return;

            DetachPendingSwap();
        }

        private void CompleteSwap(NativeImage next)
        {
            next.Visibility = Visibility.Visible;
            if (_activeImage is not null && !ReferenceEquals(_activeImage, next))
            {
                _activeImage.Visibility = Visibility.Collapsed;
            }
            _activeImage = next;
        }

        private void DetachPendingSwap()
        {
            if (_pendingSwapImage is not null)
            {
                _pendingSwapImage.ImageOpened -= OnPendingImageOpened;
                _pendingSwapImage.ImageFailed -= OnPendingImageFailed;
                _pendingSwapImage = null;
            }
            _pendingSwapEntry = null;
        }

        private void EnsureImageBuffers()
        {
            if (_imageA is not null && _imageB is not null) return;
            _imageA = CreateImage();
            _imageB = CreateImage();
            _activeImage = _imageA;
            Container.Children.Add(_imageA);
            Container.Children.Add(_imageB);
        }

        public void ClearContent()
        {
            ClearImages();
            if (_currentNativeView is not null)
            {
                Container.Children.Remove(_currentNativeView);
                _currentNativeView = null;
                _currentMauiView = null;
            }
        }

        private void ClearImages()
        {
            Interlocked.Increment(ref _pendingLoadVersion);
            DetachPendingSwap();
            _lastImageVersion = -1;
            if (_imageA is not null)
            {
                Container.Children.Remove(_imageA);
                _imageA = null;
            }
            if (_imageB is not null)
            {
                Container.Children.Remove(_imageB);
                _imageB = null;
            }
            _activeImage = null;
        }

        private static NativeImage CreateImage() => new()
        {
            IsHitTestVisible = false,
            Stretch = Microsoft.UI.Xaml.Media.Stretch.Fill,
            Visibility = Visibility.Collapsed,
            RenderTransformOrigin = new global::Windows.Foundation.Point(0.5, 0.5),
        };

        private static void ApplyImageTransform(NativeImage image, Aspect aspect, double rotation)
        {
            var stretch = aspect switch
            {
                Aspect.AspectFit => Microsoft.UI.Xaml.Media.Stretch.Uniform,
                Aspect.AspectFill => Microsoft.UI.Xaml.Media.Stretch.UniformToFill,
                Aspect.Center => Microsoft.UI.Xaml.Media.Stretch.None,
                _ => Microsoft.UI.Xaml.Media.Stretch.Fill,
            };
            if (image.Stretch != stretch)
            {
                image.Stretch = stretch;
            }

            if (image.RenderTransform is RotateTransform rt)
            {
                if (rt.Angle != rotation)
                {
                    rt.Angle = rotation;
                }
            }
            else if (rotation != 0)
            {
                image.RenderTransform = new RotateTransform { Angle = rotation };
            }
        }
    }
}
#endif
