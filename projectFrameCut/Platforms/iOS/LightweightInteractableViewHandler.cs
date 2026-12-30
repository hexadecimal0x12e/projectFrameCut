#if IOS
using CoreAnimation;
using CoreGraphics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Maui;
using Microsoft.Maui.Controls;
using Microsoft.Maui.Graphics;
using Microsoft.Maui.Handlers;
using Microsoft.Maui.Platform;
using projectFrameCut.Controls;
using UIKit;

namespace projectFrameCut.Platforms.iOS;

internal sealed class LightweightInteractableViewHandler : ViewHandler<LightweightInteractableView, UIView>
{
    public static readonly IPropertyMapper<LightweightInteractableView, LightweightInteractableViewHandler> Mapper =
        new PropertyMapper<LightweightInteractableView, LightweightInteractableViewHandler>(ViewMapper);

    private readonly Dictionary<Guid, IOSPreviewHost> _hosts = new();
    private UIView? _blackBackground;
    private UIView? _checkerboardBackground;
    private CAShapeLayer? _clipMask;
    private IImageSourceServiceProvider? _imageSourceServiceProvider;

    public LightweightInteractableViewHandler() : base(Mapper)
    {
    }

    protected override UIView CreatePlatformView()
    {
        var root = new UIView
        {
            UserInteractionEnabled = false,
            BackgroundColor = UIColor.Clear,
            ClipsToBounds = false,
        };

        _blackBackground = new UIView
        {
            UserInteractionEnabled = false,
            BackgroundColor = UIColor.Black,
            Hidden = true,
        };
        _blackBackground.Layer.ZPosition = float.MinValue;

        _checkerboardBackground = new UIView
        {
            UserInteractionEnabled = false,
            BackgroundColor = CreateCheckerboardColor(12),
            Hidden = true,
        };
        _checkerboardBackground.Layer.ZPosition = float.MinValue + 1;

        root.AddSubview(_blackBackground);
        root.AddSubview(_checkerboardBackground);
        return root;
    }

    protected override void ConnectHandler(UIView platformView)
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

    protected override void DisconnectHandler(UIView platformView)
    {
        VirtualView.BackgroundChanged -= OnBackgroundChanged;
        VirtualView.LayoutChanged -= OnLayoutChanged;
        VirtualView.ItemUpdated -= OnItemUpdated;
        VirtualView.ItemRemoved -= OnItemRemoved;
        VirtualView.ItemsCleared -= OnItemsCleared;

        OnItemsCleared();
        platformView.Layer.Mask = null;
        _clipMask = null;
        _imageSourceServiceProvider = null;
        base.DisconnectHandler(platformView);
    }

    private void OnBackgroundChanged()
    {
        if (_checkerboardBackground is null) return;
        _checkerboardBackground.Hidden = !VirtualView.UseCheckerboardBackground;
    }

    private void OnLayoutChanged()
    {
        if (_blackBackground is null || _checkerboardBackground is null) return;

        var renderRect = VirtualView.RenderRect;
        if (renderRect.Width > 0 && renderRect.Height > 0)
        {
            var frame = new CGRect(renderRect.X, renderRect.Y, renderRect.Width, renderRect.Height);
            _blackBackground.Frame = frame;
            _blackBackground.Hidden = false;
            _checkerboardBackground.Frame = frame;
            _checkerboardBackground.Hidden = !VirtualView.UseCheckerboardBackground;
        }
        else
        {
            _blackBackground.Hidden = true;
            _checkerboardBackground.Hidden = true;
        }

        if (VirtualView.ClipBounds is Rect clip)
        {
            _clipMask ??= new CAShapeLayer();
            using var path = UIBezierPath.FromRect(new CGRect(clip.X, clip.Y, clip.Width, clip.Height));
            _clipMask.Path = path.CGPath;
            PlatformView.Layer.Mask = _clipMask;
        }
        else
        {
            PlatformView.Layer.Mask = null;
        }
    }

    private void OnItemUpdated(NativePreviewItem item) => ApplyItem(item);

    private void OnItemRemoved(Guid id)
    {
        if (_hosts.Remove(id, out var host))
        {
            host.Dispose();
        }
    }

    private void OnItemsCleared()
    {
        foreach (var host in _hosts.Values)
            host.Dispose();
        _hosts.Clear();
    }

    private void ApplyItem(NativePreviewItem item)
    {
        if (MauiContext is null) return;

        if (!_hosts.TryGetValue(item.Id, out var host))
        {
            host = new IOSPreviewHost();
            _hosts[item.Id] = host;
            PlatformView.AddSubview(host.Container);
        }

        host.Container.Layer.ZPosition = item.ZIndex;
        host.Container.Hidden = !(item.IsVisible && item.HasContent);

        if (item.Bounds.Width >= 0 && item.Bounds.Height >= 0
            && !double.IsNaN(item.Bounds.X) && !double.IsNaN(item.Bounds.Y))
        {
            host.UpdateBounds(new CGRect(item.Bounds.X, item.Bounds.Y, item.Bounds.Width, item.Bounds.Height));
        }

        if (item.IsImageBuffer && item.ImageSource is not null)
        {
            host.SetImage(item.ImageSource, item.ImageAspect, item.ImageRotation, item.ContentVersion, _imageSourceServiceProvider);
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

    private static UIColor CreateCheckerboardColor(nfloat cellSize)
    {
        var size = cellSize * 2;
        var renderer = new UIGraphicsImageRenderer(new CGSize(size, size));
        var image = renderer.CreateImage(ctx =>
        {
            UIColor.FromRGB(0xE0, 0xE0, 0xE0).SetFill();
            ctx.FillRect(new CGRect(0, 0, size, size));
            UIColor.FromRGB(0xB8, 0xB8, 0xB8).SetFill();
            ctx.FillRect(new CGRect(0, 0, cellSize, cellSize));
            ctx.FillRect(new CGRect(cellSize, cellSize, cellSize, cellSize));
        });
        return UIColor.FromPatternImage(image);
    }

    private sealed class IOSPreviewHost : IDisposable
    {
        public UIView Container { get; } = new()
        {
            UserInteractionEnabled = false,
            Hidden = true,
            BackgroundColor = UIColor.Clear,
        };

        private UIImageView? _imageA;
        private UIImageView? _imageB;
        private UIImageView? _activeImage;
        private View? _currentMauiView;
        private UIView? _currentNativeView;
        private int _lastImageVersion = -1;
        private int _pendingLoadVersion;
        private CGRect _bounds = CGRect.Empty;

        public void UpdateBounds(CGRect bounds)
        {
            if (_bounds == bounds) return;
            _bounds = bounds;
            Container.Frame = bounds;
            var childFrame = new CGRect(0, 0, bounds.Width, bounds.Height);
            if (_currentNativeView is not null) _currentNativeView.Frame = childFrame;
            if (_imageA is not null) _imageA.Frame = childFrame;
            if (_imageB is not null) _imageB.Frame = childFrame;
        }

        public void SetContent(View incoming, IMauiContext mauiContext)
        {
            ClearImages();
            if (ReferenceEquals(_currentMauiView, incoming) && _currentNativeView is not null)
                return;

            _currentNativeView?.RemoveFromSuperview();
            _currentMauiView = incoming;
            _currentNativeView = incoming.ToPlatform(mauiContext);
            _currentNativeView.Frame = new CGRect(0, 0, _bounds.Width, _bounds.Height);
            _currentNativeView.AutoresizingMask = UIViewAutoresizing.FlexibleWidth | UIViewAutoresizing.FlexibleHeight;
            Container.AddSubview(_currentNativeView);
        }

        public async void SetImage(
            ImageSource source,
            Aspect aspect,
            double rotation,
            int contentVersion,
            IImageSourceServiceProvider? serviceProvider)
        {
            if (_lastImageVersion == contentVersion && _activeImage is not null)
            {
                _activeImage.ContentMode = ToContentMode(aspect);
                _activeImage.Transform = CGAffineTransform.MakeRotation((nfloat)(rotation * Math.PI / 180.0));
                return;
            }

            _lastImageVersion = contentVersion;
            var loadVersion = Interlocked.Increment(ref _pendingLoadVersion);

            if (_currentNativeView is not null)
            {
                _currentNativeView.RemoveFromSuperview();
                _currentNativeView = null;
                _currentMauiView = null;
            }

            if (_imageA is null || _imageB is null)
            {
                var frame = new CGRect(0, 0, _bounds.Width, _bounds.Height);
                _imageA = CreateImageView(frame);
                _imageB = CreateImageView(frame);
                _activeImage = _imageA;
                Container.AddSubview(_imageA);
                Container.AddSubview(_imageB);
            }

            if (serviceProvider is null) return;
            var service = serviceProvider.GetImageSourceService(source);
            if (service is null) return;

            var result = await service.GetImageAsync(source);
            if (loadVersion != Volatile.Read(ref _pendingLoadVersion) || result is null)
                return;

            var next = ReferenceEquals(_activeImage, _imageA) ? _imageB! : _imageA!;
            next.ContentMode = ToContentMode(aspect);
            next.Transform = CGAffineTransform.MakeRotation((nfloat)(rotation * Math.PI / 180.0));
            next.Image = result.Value;
            next.Hidden = false;
            if (_activeImage is not null && !ReferenceEquals(_activeImage, next))
                _activeImage.Hidden = true;
            _activeImage = next;
        }

        public void ClearContent()
        {
            ClearImages();
            if (_currentNativeView is not null)
            {
                _currentNativeView.RemoveFromSuperview();
                _currentNativeView = null;
                _currentMauiView = null;
            }
        }

        private void ClearImages()
        {
            Interlocked.Increment(ref _pendingLoadVersion);
            _lastImageVersion = -1;
            _imageA?.RemoveFromSuperview();
            _imageA?.Dispose();
            _imageA = null;
            _imageB?.RemoveFromSuperview();
            _imageB?.Dispose();
            _imageB = null;
            _activeImage = null;
        }

        private static UIImageView CreateImageView(CGRect frame) => new(frame)
        {
            UserInteractionEnabled = false,
            Hidden = true,
            ClipsToBounds = true,
            AutoresizingMask = UIViewAutoresizing.FlexibleWidth | UIViewAutoresizing.FlexibleHeight,
        };

        private static UIViewContentMode ToContentMode(Aspect aspect) => aspect switch
        {
            Aspect.AspectFit => UIViewContentMode.ScaleAspectFit,
            Aspect.AspectFill => UIViewContentMode.ScaleAspectFill,
            Aspect.Center => UIViewContentMode.Center,
            _ => UIViewContentMode.ScaleToFill,
        };

        public void Dispose()
        {
            ClearContent();
            Container.RemoveFromSuperview();
            Container.Dispose();
        }
    }
}
#endif
