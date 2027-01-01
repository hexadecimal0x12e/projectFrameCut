#if ANDROID
using Android.Content;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.Views;
using Android.Widget;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Maui;
using Microsoft.Maui.Controls;
using Microsoft.Maui.Graphics;
using Microsoft.Maui.Handlers;
using Microsoft.Maui.Platform;
using projectFrameCut.Controls;
using Color = Android.Graphics.Color;
using Paint = Android.Graphics.Paint;
using Rect = Microsoft.Maui.Graphics.Rect;
using View = Microsoft.Maui.Controls.View;

namespace projectFrameCut.Platforms.Android;

internal sealed class LightweightInteractableViewHandler : ViewHandler<LightweightInteractableView, FrameLayout>
{
    public static readonly IPropertyMapper<LightweightInteractableView, LightweightInteractableViewHandler> Mapper =
        new PropertyMapper<LightweightInteractableView, LightweightInteractableViewHandler>(ViewMapper);

    private readonly Dictionary<Guid, AndroidPreviewHost> _hosts = new();
    private AndroidViewportRootLayout? _root;
    private global::Android.Views.View? _blackBackground;
    private global::Android.Views.View? _checkerboardBackground;
    private CheckerboardDrawable? _checkerboardDrawable;
    private IImageSourceServiceProvider? _imageSourceServiceProvider;

    public LightweightInteractableViewHandler() : base(Mapper)
    {
    }

    protected override FrameLayout CreatePlatformView()
    {
        var root = new AndroidViewportRootLayout(Context)
        {
            Clickable = false,
            Focusable = false,
        };
        root.SetClipChildren(false);
        root.SetClipToPadding(false);

        _blackBackground = new global::Android.Views.View(Context)
        {
            Clickable = false,
            Focusable = false,
            Visibility = ViewStates.Gone,
        };
        _blackBackground.SetBackgroundColor(Color.Black);
        _blackBackground.SetZ(float.MinValue);

        _checkerboardDrawable = new CheckerboardDrawable(Context.ToPixels(12));
        _checkerboardBackground = new global::Android.Views.View(Context)
        {
            Clickable = false,
            Focusable = false,
            Visibility = ViewStates.Gone,
            Background = _checkerboardDrawable,
        };
        _checkerboardBackground.SetZ(float.MinValue + 1);

        root.AddView(_blackBackground, new FrameLayout.LayoutParams(0, 0));
        root.AddView(_checkerboardBackground, new FrameLayout.LayoutParams(0, 0));
        _root = root;
        return root;
    }

    protected override void ConnectHandler(FrameLayout platformView)
    {
        base.ConnectHandler(platformView);
        _imageSourceServiceProvider = MauiContext?.Services.GetService<IImageSourceServiceProvider>();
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

    protected override void DisconnectHandler(FrameLayout platformView)
    {
        VirtualView.BackgroundChanged -= OnBackgroundChanged;
        VirtualView.LayoutChanged -= OnLayoutChanged;
        VirtualView.ItemUpdated -= OnItemUpdated;
        VirtualView.ItemRemoved -= OnItemRemoved;
        VirtualView.ItemsCleared -= OnItemsCleared;

        OnItemsCleared();
        _checkerboardDrawable?.Dispose();
        _checkerboardDrawable = null;
        _imageSourceServiceProvider = null;
        _root = null;
        base.DisconnectHandler(platformView);
    }

    private void OnBackgroundChanged()
    {
        if (_checkerboardBackground is null) return;
        _checkerboardBackground.Visibility = VirtualView.UseCheckerboardBackground
            ? ViewStates.Visible
            : ViewStates.Gone;
    }

    private void OnLayoutChanged()
    {
        if (_root is null || _blackBackground is null || _checkerboardBackground is null) return;

        var renderRect = VirtualView.RenderRect;
        if (renderRect.Width > 0 && renderRect.Height > 0)
        {
            var x = (int)Math.Round(Context.ToPixels(renderRect.X));
            var y = (int)Math.Round(Context.ToPixels(renderRect.Y));
            var w = Math.Max(0, (int)Math.Round(Context.ToPixels(renderRect.Width)));
            var h = Math.Max(0, (int)Math.Round(Context.ToPixels(renderRect.Height)));

            var bgParams = new FrameLayout.LayoutParams(w, h) { LeftMargin = x, TopMargin = y };
            _blackBackground.LayoutParameters = bgParams;
            _blackBackground.Visibility = ViewStates.Visible;

            var cbParams = new FrameLayout.LayoutParams(w, h) { LeftMargin = x, TopMargin = y };
            _checkerboardBackground.LayoutParameters = cbParams;
            _checkerboardBackground.Visibility = VirtualView.UseCheckerboardBackground
                ? ViewStates.Visible
                : ViewStates.Gone;
        }
        else
        {
            _blackBackground.Visibility = ViewStates.Gone;
            _checkerboardBackground.Visibility = ViewStates.Gone;
        }

        if (VirtualView.ClipBounds is Rect clip)
        {
            _root.ClipRectPx = new global::Android.Graphics.RectF(
                (float)Context.ToPixels(clip.X),
                (float)Context.ToPixels(clip.Y),
                (float)Context.ToPixels(clip.Right),
                (float)Context.ToPixels(clip.Bottom));
        }
        else
        {
            _root.ClipRectPx = null;
        }

        _root.Invalidate();
    }

    private void OnItemUpdated(NativePreviewItem item) => ApplyItem(item);

    private void OnItemRemoved(Guid id)
    {
        if (_hosts.Remove(id, out var host))
        {
            host.Dispose();
            _root?.RemoveView(host.Container);
        }
    }

    private void OnItemsCleared()
    {
        foreach (var host in _hosts.Values)
        {
            host.Dispose();
            _root?.RemoveView(host.Container);
        }
        _hosts.Clear();
    }

    private void ApplyItem(NativePreviewItem item)
    {
        if (_root is null || MauiContext is null) return;

        if (!_hosts.TryGetValue(item.Id, out var host))
        {
            host = new AndroidPreviewHost(Context);
            _hosts[item.Id] = host;
            _root.AddView(host.Container, new FrameLayout.LayoutParams(0, 0));
        }

        host.Container.SetZ(item.ZIndex);
        host.Container.Visibility = item.IsVisible && item.HasContent
            ? ViewStates.Visible
            : ViewStates.Gone;

        if (item.Bounds.Width >= 0 && item.Bounds.Height >= 0
            && !double.IsNaN(item.Bounds.X) && !double.IsNaN(item.Bounds.Y))
        {
            var x = (int)Math.Round(Context.ToPixels(item.Bounds.X));
            var y = (int)Math.Round(Context.ToPixels(item.Bounds.Y));
            var w = Math.Max(0, (int)Math.Round(Context.ToPixels(item.Bounds.Width)));
            var h = Math.Max(0, (int)Math.Round(Context.ToPixels(item.Bounds.Height)));
            host.UpdateBounds(x, y, w, h);
        }

        if (item.IsImageBuffer && item.ImageSource is not null)
        {
            host.SetImage(item.ImageSource, item.ImageAspect, item.ImageRotation, item.ContentVersion, _imageSourceServiceProvider, Context);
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

    private sealed class AndroidViewportRootLayout : FrameLayout
    {
        public global::Android.Graphics.RectF? ClipRectPx { get; set; }

        public AndroidViewportRootLayout(Context context) : base(context)
        {
        }

        protected override void DispatchDraw(Canvas canvas)
        {
            if (ClipRectPx is { } rect)
            {
                var saveCount = canvas.Save();
                canvas.ClipRect(rect);
                base.DispatchDraw(canvas);
                canvas.RestoreToCount(saveCount);
                return;
            }

            base.DispatchDraw(canvas);
        }
    }

    private sealed class CheckerboardDrawable : Drawable
    {
        private readonly Paint _paint = new();
        private readonly Bitmap _tile;

        public CheckerboardDrawable(double cellSizePx)
        {
            var cell = Math.Max(1, (int)Math.Round(cellSizePx));
            var size = cell * 2;
            _tile = Bitmap.CreateBitmap(size, size, Bitmap.Config.Argb8888!)!;
            using (var canvas = new Canvas(_tile))
            {
                using var light = new Paint { Color = Color.Rgb(0xE0, 0xE0, 0xE0) };
                using var dark = new Paint { Color = Color.Rgb(0xB8, 0xB8, 0xB8) };
                canvas.DrawRect(0, 0, size, size, light);
                canvas.DrawRect(0, 0, cell, cell, dark);
                canvas.DrawRect(cell, cell, size, size, dark);
            }
            _paint.SetShader(new BitmapShader(_tile, Shader.TileMode.Repeat, Shader.TileMode.Repeat));
        }

        public override int Opacity => (int)Format.Opaque;

        public override void Draw(Canvas canvas)
            => canvas.DrawRect(Bounds, _paint);

        public override void SetAlpha(int alpha) => _paint.Alpha = alpha;
        public override void SetColorFilter(ColorFilter? colorFilter) => _paint.SetColorFilter(colorFilter);

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _paint.Dispose();
                _tile.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    private sealed class AndroidPreviewHost : IDisposable
    {
        public FrameLayout Container { get; }
        private ImageView? _imageA;
        private ImageView? _imageB;
        private ImageView? _activeImage;
        private View? _currentMauiView;
        private global::Android.Views.View? _currentNativeView;
        private int _lastImageVersion = -1;
        private int _pendingLoadVersion;
        private int _x = int.MinValue, _y = int.MinValue, _w = -1, _h = -1;

        public AndroidPreviewHost(Context context)
        {
            Container = new FrameLayout(context)
            {
                Clickable = false,
                Focusable = false,
                Visibility = ViewStates.Gone,
            };
        }

        public void UpdateBounds(int x, int y, int w, int h)
        {
            if (_x == x && _y == y && _w == w && _h == h) return;
            _x = x; _y = y; _w = w; _h = h;
            Container.LayoutParameters = new FrameLayout.LayoutParams(w, h)
            {
                LeftMargin = x,
                TopMargin = y,
            };
        }

        public void SetContent(View incoming, IMauiContext mauiContext)
        {
            ClearImages();
            if (ReferenceEquals(_currentMauiView, incoming) && _currentNativeView is not null)
                return;

            if (_currentNativeView is not null)
            {
                Container.RemoveView(_currentNativeView);
                _currentNativeView = null;
            }

            _currentMauiView = incoming;
            _currentNativeView = incoming.ToPlatform(mauiContext);
            Container.AddView(_currentNativeView, new FrameLayout.LayoutParams(
                ViewGroup.LayoutParams.MatchParent,
                ViewGroup.LayoutParams.MatchParent));
        }

        public async void SetImage(
            ImageSource source,
            Aspect aspect,
            double rotation,
            int contentVersion,
            IImageSourceServiceProvider? serviceProvider,
            Context context)
        {
            if (_lastImageVersion == contentVersion && _activeImage is not null)
            {
                _activeImage.SetScaleType(ToScaleType(aspect));
                _activeImage.Rotation = (float)rotation;
                return;
            }

            _lastImageVersion = contentVersion;
            var loadVersion = Interlocked.Increment(ref _pendingLoadVersion);

            if (_currentNativeView is not null)
            {
                Container.RemoveView(_currentNativeView);
                _currentNativeView = null;
                _currentMauiView = null;
            }

            if (_imageA is null || _imageB is null)
            {
                _imageA = CreateImageView(context);
                _imageB = CreateImageView(context);
                _activeImage = _imageA;
                Container.AddView(_imageA, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent));
                Container.AddView(_imageB, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent));
            }

            if (serviceProvider is null) return;
            var service = serviceProvider.GetImageSourceService(source);
            if (service is null) return;

            var result = await service.GetDrawableAsync(source, context);
            if (loadVersion != Volatile.Read(ref _pendingLoadVersion) || result is null)
                return;

            var next = ReferenceEquals(_activeImage, _imageA) ? _imageB! : _imageA!;
            next.SetScaleType(ToScaleType(aspect));
            next.Rotation = (float)rotation;
            next.SetImageDrawable(result.Value);
            next.Visibility = ViewStates.Visible;
            if (_activeImage is not null && !ReferenceEquals(_activeImage, next))
                _activeImage.Visibility = ViewStates.Gone;
            _activeImage = next;
        }

        public void ClearContent()
        {
            ClearImages();
            if (_currentNativeView is not null)
            {
                Container.RemoveView(_currentNativeView);
                _currentNativeView = null;
                _currentMauiView = null;
            }
        }

        private void ClearImages()
        {
            Interlocked.Increment(ref _pendingLoadVersion);
            _lastImageVersion = -1;
            if (_imageA is not null)
            {
                Container.RemoveView(_imageA);
                _imageA.Dispose();
                _imageA = null;
            }
            if (_imageB is not null)
            {
                Container.RemoveView(_imageB);
                _imageB.Dispose();
                _imageB = null;
            }
            _activeImage = null;
        }

        private static ImageView CreateImageView(Context context) => new(context)
        {
            Clickable = false,
            Focusable = false,
            Visibility = ViewStates.Gone,
        };

        private static ImageView.ScaleType ToScaleType(Aspect aspect) => aspect switch
        {
            Aspect.AspectFit => ImageView.ScaleType.FitCenter!,
            Aspect.AspectFill => ImageView.ScaleType.CenterCrop!,
            Aspect.Center => ImageView.ScaleType.Center!,
            _ => ImageView.ScaleType.FitXy!,
        };

        public void Dispose()
        {
            ClearContent();
            Container.Dispose();
        }
    }
}
#endif
