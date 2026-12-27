using System.Collections.ObjectModel;
using Microsoft.Maui.Controls.Shapes;
using projectFrameCut.ApplicationAPIBase.Localize;
using projectFrameCut.ApplicationAPIBase.Views.TabbedView;
using projectFrameCut.Drawing.Base;

namespace projectFrameCut.ApplicationAPIBase.Views.Pickers;

public partial class ColorPicker : ContentView
{
    /// <summary>
    /// 图片选色器扩展。配置后，选色器会新增一个图片标签页，可从回调返回的图片中取色。
    /// 回调返回的 <see cref="IPicture"/> 由选色器负责释放。
    /// </summary>
    public static Func<Task<IPicture?>>? ImageColorPickerExtension { get; set; }

    /// <summary>
    /// 图片选色器视图提供器。配置后，图片标签页会使用该回调返回的视图展示图片并接管取色交互。
    /// 回调接收的 <see cref="IPicture"/> 仅在回调执行期间有效；用户取色时需调用传入的 applyColor 应用颜色。
    /// </summary>
    public static Func<IPicture, Action<Color>, View?>? ImageColorPickerViewProvider { get; set; }

    private static bool _lastUsedImageTab;

    private Func<Task<IPicture?>>? _imageColorPickerExtension;
    private ScrollView? _popupViewportScrollView;

    public static readonly BindableProperty SelectedColorProperty = BindableProperty.Create(
        propertyName: nameof(SelectedColor),
        returnType: typeof(Color),
        declaringType: typeof(ColorPicker),
        defaultValue: Colors.White,
        defaultBindingMode: BindingMode.TwoWay,
        propertyChanged: OnSelectedColorChanged);

    public Color SelectedColor
    {
        get => (Color)GetValue(SelectedColorProperty);
        set => SetValue(SelectedColorProperty, value);
    }

    public event EventHandler<Color>? SelectedColorChanged;

    private bool _isUpdatingUi;
    private double _hue;
    private double _saturation;
    private double _value = 1.0;
    private double _alpha = 1.0;
    private Color _lastPublishedColor = Colors.Transparent;
    // fields for pan (drag) handling
    private double _panStartX;
    private double _panStartY;
    private bool _isPanning;
    private int _colorModeIndex = 0; // 0=RGB,1=HSV,2=HSL

    public ColorPicker()
    {
        InitializeComponent();
        ColorWheelHost.SizeChanged += (_, _) => UpdateWheelThumbPosition();
        var pan = new PanGestureRecognizer();
        pan.PanUpdated += OnWheelPanUpdated;
        ColorWheelHost.GestureRecognizers.Add(pan);
        // hook picker change if available
        try
        {
            ColorModePicker.SelectedIndexChanged += (s, e) => OnColorModeChanged(s, e);
        }
        catch
        {
            // ignore if XAML hooking already wired
        }
        SyncFromColor(Colors.White);
        ApplyColorToUi();

        _imageColorPickerExtension = ImageColorPickerExtension;
        if (_imageColorPickerExtension is not null)
        {
            WrapContentInTabs();
        }
    }

    private void WrapContentInTabs()
    {
        var body = Content;
        if (body is null)
        {
            return;
        }

        Content = null;
        var tabs = new CompactTabView
        {
            TabItems = new ObservableCollection<TabbedViewItem>
            {
                new() { Header = APIBaseLocalizedResources.Localized.ColorPicker_Tab_Wheel, Tag = "Wheel", Content = body },
                new() { Header = APIBaseLocalizedResources.Localized.ColorPicker_Tab_Image, Tag = "Image", LazyAsyncContentFactory = BuildImagePickerTabAsync }
            }
        };
        tabs.OnTabSwitched += (_, item) => _lastUsedImageTab = item?.Tag == "Image";
        tabs.SelectedIndex = _lastUsedImageTab ? 1 : 0;
        Content = tabs;
    }

    private Action<Color> CreateApplyColorAction() => color =>
    {
        SyncFromColor(color);
        ApplyColorToUi();
    };

    private async Task<View> BuildImagePickerTabAsync()
    {
        var extension = _imageColorPickerExtension
            ?? throw new InvalidOperationException("Image color picker extension is not configured.");
        using var picture = await extension();
        if (picture is null)
        {
            throw new InvalidOperationException(APIBaseLocalizedResources.Localized.ColorPicker_Image_Unavailable);
        }

        FitImageTabToPopupViewport();

        var commitColor = CreateApplyColorAction();
        var pendingColor = SelectedColor;

        var swatch = new Border
        {
            WidthRequest = 32,
            HeightRequest = 32,
            Stroke = Color.FromArgb("#3A3B41"),
            StrokeThickness = 2,
            StrokeShape = new RoundRectangle { CornerRadius = 6 },
            BackgroundColor = pendingColor,
            VerticalOptions = LayoutOptions.Center
        };

        var hexEntry = new Entry
        {
            Text = FormatHexColor(pendingColor),
            IsReadOnly = true,
            TextColor = Color.FromArgb("#F2F2F2"),
            BackgroundColor = Colors.Transparent,
            FontSize = 13,
            Margin = new Thickness(10, 0),
            ClearButtonVisibility = ClearButtonVisibility.Never,
            VerticalTextAlignment = TextAlignment.Center,
            HeightRequest = 34
        };
        var hexBox = new Border
        {
            BackgroundColor = Color.FromArgb("#2A2B2F"),
            Stroke = Color.FromArgb("#3A3B41"),
            StrokeThickness = 2,
            StrokeShape = new RoundRectangle { CornerRadius = 8 },
            Content = hexEntry,
            VerticalOptions = LayoutOptions.Center
        };

        void SetPendingColor(Color color)
        {
            pendingColor = color;
            swatch.BackgroundColor = color;
            hexEntry.Text = FormatHexColor(color);
        }

        var submitButton = new Button
        {
            Text = APIBaseLocalizedResources.Localized.ColorPicker_Image_Submit,
            FontSize = 13,
            Padding = new Thickness(12, 6),
            CornerRadius = 8,
            BackgroundColor = Color.FromArgb("#3A3A40"),
            TextColor = Colors.White,
            HeightRequest = 34,
            VerticalOptions = LayoutOptions.Center
        };
        submitButton.Clicked += (_, _) => commitColor(pendingColor);

        var bottomBar = new Grid
        {
            ColumnDefinitions =
            {
                new ColumnDefinition(GridLength.Auto),
                new ColumnDefinition(GridLength.Star),
                new ColumnDefinition(GridLength.Auto)
            },
            ColumnSpacing = 8
        };
        bottomBar.Add(swatch, 0, 0);
        bottomBar.Add(hexBox, 1, 0);
        bottomBar.Add(submitButton, 2, 0);

        var host = new Grid
        {
            MinimumHeightRequest = 210,
            HorizontalOptions = LayoutOptions.Fill,
            VerticalOptions = LayoutOptions.Fill,
            IsClippedToBounds = true
        };

        View? content = null;
        if (ImageColorPickerViewProvider is { } viewProvider)
        {
            content = viewProvider(picture, SetPendingColor);
        }
        content ??= BuildDefaultImagePickerView(picture, SetPendingColor);
        host.Add(content);

        var hint = new Label
        {
            Text = APIBaseLocalizedResources.Localized.ColorPicker_Image_PickHint,
            TextColor = Color.FromArgb("#C8C8C8"),
            FontSize = 12,
            HorizontalTextAlignment = TextAlignment.Center
        };

        var layout = new Grid
        {
            RowDefinitions =
            {
                new RowDefinition(GridLength.Star),
                new RowDefinition(GridLength.Auto),
                new RowDefinition(GridLength.Auto)
            },
            RowSpacing = 8,
            HorizontalOptions = LayoutOptions.Fill,
            VerticalOptions = LayoutOptions.Fill
        };
        layout.Add(host, 0, 0);
        layout.Add(hint, 0, 1);
        layout.Add(bottomBar, 0, 2);
        return layout;
    }

    private void FitImageTabToPopupViewport()
    {
        if (Parent is not VerticalStackLayout stack || stack.Parent is not ScrollView scrollView)
        {
            return;
        }

        foreach (var child in stack.Children)
        {
            if (ReferenceEquals(child, this) || child is Button)
            {
                continue;
            }
            return;
        }

        if (!ReferenceEquals(_popupViewportScrollView, scrollView))
        {
            if (_popupViewportScrollView is not null)
            {
                _popupViewportScrollView.SizeChanged -= OnPopupViewportSizeChanged;
            }
            _popupViewportScrollView = scrollView;
            scrollView.SizeChanged += OnPopupViewportSizeChanged;
        }
        ApplyPopupViewportHeight(scrollView);
    }

    private void OnPopupViewportSizeChanged(object? sender, EventArgs e)
    {
        if (_popupViewportScrollView is not null)
        {
            ApplyPopupViewportHeight(_popupViewportScrollView);
        }
    }

    private void ApplyPopupViewportHeight(ScrollView scrollView)
    {
        if (scrollView.Height <= 0)
        {
            return;
        }

        var offsetY = 0d;
        Element? current = this;
        while (current is not null && !ReferenceEquals(current, scrollView))
        {
            if (current is VisualElement visual)
            {
                offsetY += visual.Y;
            }
            current = current.Parent;
        }

        var available = scrollView.Height - offsetY - 8d;
        if (available <= 0)
        {
            return;
        }

        available = Math.Max(available, 210d);
        if (Math.Abs(HeightRequest - available) > 1d)
        {
            HeightRequest = available;
        }
    }

    private View BuildDefaultImagePickerView(IPicture picture, Action<Color> applyColor)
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
            if (width <= 0 || height <= 0)
            {
                throw new InvalidDataException("The image has an invalid size.");
            }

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

        var sampler = new ImageSampleSource(width, height, red, green, blue, alpha);

        var image = new Image
        {
            Source = ImageSource.FromStream(() => new MemoryStream(pngBytes, writable: false)),
            Aspect = Aspect.AspectFit,
            HorizontalOptions = LayoutOptions.Fill,
            VerticalOptions = LayoutOptions.Fill
        };

        var marker = new Border
        {
            WidthRequest = 16,
            HeightRequest = 16,
            Stroke = Colors.White,
            StrokeThickness = 2,
            BackgroundColor = Colors.Transparent,
            StrokeShape = new RoundRectangle { CornerRadius = 8 },
            HorizontalOptions = LayoutOptions.Center,
            VerticalOptions = LayoutOptions.Center,
            InputTransparent = true,
            IsVisible = false
        };

        var host = new Grid();
        host.Add(image);
        host.Add(marker);

        Point? lastPick = null;
        bool PickAt(Point position)
        {
            var hostWidth = host.Width;
            var hostHeight = host.Height;
            if (hostWidth <= 0 || hostHeight <= 0)
            {
                return false;
            }

            var scale = Math.Min(hostWidth / width, hostHeight / height);
            if (!double.IsFinite(scale) || scale <= 0)
            {
                return false;
            }

            var displayWidth = width * scale;
            var displayHeight = height * scale;
            var x = position.X - ((hostWidth - displayWidth) / 2.0);
            var y = position.Y - ((hostHeight - displayHeight) / 2.0);
            if (x < 0 || y < 0 || x > displayWidth || y > displayHeight)
            {
                return false;
            }

            var pixelX = Math.Clamp((int)(x / displayWidth * width), 0, width - 1);
            var pixelY = Math.Clamp((int)(y / displayHeight * height), 0, height - 1);
            if (sampler.Sample(pixelX, pixelY) is not { } color)
            {
                return false;
            }

            applyColor(color);

            lastPick = position;
            marker.TranslationX = position.X - (hostWidth / 2.0);
            marker.TranslationY = position.Y - (hostHeight / 2.0);
            marker.IsVisible = true;
            return true;
        }

        var tap = new TapGestureRecognizer();
        tap.Tapped += (_, e) =>
        {
            if (e.GetPosition(host) is { } position)
            {
                PickAt(position);
            }
        };
        host.GestureRecognizers.Add(tap);

        var panStart = default(Point);
        var pan = new PanGestureRecognizer();
        pan.PanUpdated += (_, e) =>
        {
            switch (e.StatusType)
            {
                case GestureStatus.Started:
                    panStart = lastPick ?? default;
                    break;

                case GestureStatus.Running:
                    if (lastPick is null)
                    {
                        break;
                    }
                    PickAt(new Point(panStart.X + e.TotalX, panStart.Y + e.TotalY));
                    break;
            }
        };
        host.GestureRecognizers.Add(pan);

        return host;
    }

    private sealed class ImageSampleSource
    {
        private readonly byte[] _red;
        private readonly byte[] _green;
        private readonly byte[] _blue;
        private readonly Half[]? _alpha;

        public int Width { get; }
        public int Height { get; }

        public ImageSampleSource(int width, int height, byte[] red, byte[] green, byte[] blue, Half[]? alpha)
        {
            Width = width;
            Height = height;
            _red = red;
            _green = green;
            _blue = blue;
            _alpha = alpha;
        }

        public Color? Sample(int x, int y)
        {
            if (x < 0 || y < 0 || x >= Width || y >= Height)
            {
                return null;
            }

            var index = (y * Width) + x;
            if (index < 0 || index >= _red.Length || index >= _green.Length || index >= _blue.Length)
            {
                return null;
            }

            var alpha = _alpha is not null && index < _alpha.Length && Half.IsFinite(_alpha[index])
                ? Clamp01((double)_alpha[index])
                : 1.0;
            return Color.FromRgba(_red[index] / 255.0, _green[index] / 255.0, _blue[index] / 255.0, alpha);
        }
    }

    private void OnExpandToggleTapped(object? sender, EventArgs e)
    {
        if (DetailsPanel == null)
        {
            return;
        }

        DetailsPanel.IsVisible = !DetailsPanel.IsVisible;
        if (ExpandIconLabel != null)
        {
            ExpandIconLabel.Text = DetailsPanel.IsVisible ? "^" : "v";
        }

        if (ExpandTextLabel != null)
        {
            ExpandTextLabel.Text = DetailsPanel.IsVisible ? "Less" : "More";
        }
    }

    private void OnColorModeChanged(object? sender, EventArgs e)
    {
        if (ColorModePicker == null)
        {
            return;
        }

        _colorModeIndex = ColorModePicker.SelectedIndex;
        UpdateChannelLabels();
        ApplyColorToUi();
    }

    private void OnWheelPanUpdated(object? sender, PanUpdatedEventArgs e)
    {
        if (_isUpdatingUi)
        {
            return;
        }

        if (ColorWheelHost.Width <= 0 || ColorWheelHost.Height <= 0)
        {
            return;
        }

        switch (e.StatusType)
        {
            case GestureStatus.Started:
                _panStartX = WheelThumb.TranslationX;
                _panStartY = WheelThumb.TranslationY;
                _isPanning = true;
                break;

            case GestureStatus.Running:
                var newX = _panStartX + e.TotalX;
                var newY = _panStartY + e.TotalY;
                var radius = Math.Min(ColorWheelHost.Width, ColorWheelHost.Height) / 2.0;
                var distance = Math.Sqrt((newX * newX) + (newY * newY));
                if (distance > radius)
                {
                    newX = newX / distance * radius;
                    newY = newY / distance * radius;
                    distance = radius;
                }

                _hue = (Math.Atan2(newY, newX) * (180.0 / Math.PI) + 360.0) % 360.0;
                _saturation = Clamp01(distance / radius);
                ApplyColorToUi();
                break;

            case GestureStatus.Completed:
            case GestureStatus.Canceled:
                _isPanning = false;
                break;
        }
    }

    private static void OnSelectedColorChanged(BindableObject bindable, object oldValue, object newValue)
    {
        if (bindable is not ColorPicker picker || picker._isUpdatingUi)
        {
            return;
        }

        if (newValue is Color color)
        {
            picker.SyncFromColor(color);
            picker.ApplyColorToUi();
            picker.SelectedColorChanged?.Invoke(picker, color);
        }
    }

    private void OnWheelTapped(object? sender, TappedEventArgs e)
    {
        var position = e.GetPosition(ColorWheelHost);
        if (!position.HasValue)
        {
            return;
        }

        var centerX = ColorWheelHost.Width / 2.0;
        var centerY = ColorWheelHost.Height / 2.0;
        if (centerX <= 0 || centerY <= 0)
        {
            return;
        }

        var dx = position.Value.X - centerX;
        var dy = position.Value.Y - centerY;
        var radius = Math.Min(centerX, centerY);
        var distance = Math.Sqrt((dx * dx) + (dy * dy));
        if (distance > radius)
        {
            dx = dx / distance * radius;
            dy = dy / distance * radius;
            distance = radius;
        }

        _hue = (Math.Atan2(dy, dx) * (180.0 / Math.PI) + 360.0) % 360.0;
        _saturation = Clamp01(distance / radius);

        ApplyColorToUi();
    }

    private void OnValueSliderChanged(object? sender, ValueChangedEventArgs e)
    {
        if (_isUpdatingUi)
        {
            return;
        }

        _value = Clamp01(e.NewValue);
        ApplyColorToUi();
    }

    private void OnAlphaSliderChanged(object? sender, ValueChangedEventArgs e)
    {
        if (_isUpdatingUi)
        {
            return;
        }

        _alpha = Clamp01(e.NewValue);
        ApplyColorToUi();
    }

    private void OnHexEntryCompleted(object? sender, EventArgs e)
    {
        ApplyHexInput();
    }

    private void OnHexEntryUnfocused(object? sender, FocusEventArgs e)
    {
        ApplyHexInput();
    }

    private void OnRgbEntryCompleted(object? sender, EventArgs e)
    {
        ApplyRgbInput();
    }

    private void OnRgbEntryUnfocused(object? sender, FocusEventArgs e)
    {
        ApplyRgbInput();
    }

    private void OnOpacityEntryCompleted(object? sender, EventArgs e)
    {
        ApplyOpacityInput();
    }

    private void OnOpacityEntryUnfocused(object? sender, FocusEventArgs e)
    {
        ApplyOpacityInput();
    }

    private void ApplyHexInput()
    {
        if (_isUpdatingUi)
        {
            return;
        }

        if (!TryParseHexColor(HexEntry.Text, out var parsed))
        {
            ApplyColorToUi();
            return;
        }

        SyncFromColor(parsed);
        ApplyColorToUi();
    }

    private void ApplyRgbInput()
    {
        if (_isUpdatingUi)
        {
            return;
        }

        // Interpret entries based on current color mode
        try
        {
            if (_colorModeIndex == 0)
            {
                if (!TryParseByte(RedEntry.Text, out var r) || !TryParseByte(GreenEntry.Text, out var g) || !TryParseByte(BlueEntry.Text, out var b))
                {
                    ApplyColorToUi();
                    return;
                }

                var color = Color.FromRgba(r / 255.0, g / 255.0, b / 255.0, _alpha);
                SyncFromColor(color);
                ApplyColorToUi();
                return;
            }

            if (_colorModeIndex == 1)
            {
                // HSV: RedEntry=H (0-360), GreenEntry=S (0-100%), BlueEntry=V (0-100%)
                if (!double.TryParse(RedEntry.Text?.Trim(), out var h))
                {
                    ApplyColorToUi();
                    return;
                }

                if (!double.TryParse(GreenEntry.Text?.Trim().Replace("%", string.Empty), out var s))
                {
                    ApplyColorToUi();
                    return;
                }

                if (!double.TryParse(BlueEntry.Text?.Trim().Replace("%", string.Empty), out var v))
                {
                    ApplyColorToUi();
                    return;
                }

                var color = HsvToColor(h, Clamp01(s / 100.0), Clamp01(v / 100.0), _alpha);
                SyncFromColor(color);
                ApplyColorToUi();
                return;
            }

            // HSL
            if (_colorModeIndex == 2)
            {
                if (!double.TryParse(RedEntry.Text?.Trim(), out var h))
                {
                    ApplyColorToUi();
                    return;
                }

                if (!double.TryParse(GreenEntry.Text?.Trim().Replace("%", string.Empty), out var s))
                {
                    ApplyColorToUi();
                    return;
                }

                if (!double.TryParse(BlueEntry.Text?.Trim().Replace("%", string.Empty), out var l))
                {
                    ApplyColorToUi();
                    return;
                }

                var color = HslToColor(h, Clamp01(s / 100.0), Clamp01(l / 100.0), _alpha);
                SyncFromColor(color);
                ApplyColorToUi();
                return;
            }
        }
        catch
        {
            ApplyColorToUi();
        }
    }

    private void ApplyOpacityInput()
    {
        if (_isUpdatingUi)
        {
            return;
        }

        if (!TryParseOpacity(OpacityEntry.Text, out var opacity))
        {
            ApplyColorToUi();
            return;
        }

        _alpha = Clamp01(opacity);
        ApplyColorToUi();
    }

    private void SyncFromColor(Color color)
    {
        RgbToHsv(color.Red, color.Green, color.Blue, out _hue, out _saturation, out _value);
        _alpha = Clamp01(color.Alpha);
    }

    private void ApplyColorToUi()
    {
        Color? publishedColor = null;

        _isUpdatingUi = true;
        try
        {
            var rgbColor = HsvToColor(_hue, _saturation, _value, 1.0);
            var finalColor = Color.FromRgba(rgbColor.Red, rgbColor.Green, rgbColor.Blue, _alpha);
            publishedColor = finalColor;
            SelectedColor = finalColor;
            OnPropertyChanged(nameof(SelectedColor));

            ValueSlider.Value = _value;
            AlphaSlider.Value = _alpha;

            var r8 = ToByte(finalColor.Red);
            var g8 = ToByte(finalColor.Green);
            var b8 = ToByte(finalColor.Blue);
            var a8 = ToByte(finalColor.Alpha);
            // Display channel values according to selected mode
            if (_colorModeIndex == 0)
            {
                RedEntry.Text = r8.ToString();
                GreenEntry.Text = g8.ToString();
                BlueEntry.Text = b8.ToString();
            }
            else if (_colorModeIndex == 1)
            {
                RgbToHsv(finalColor.Red, finalColor.Green, finalColor.Blue, out var hh, out var ss, out var vv);
                RedEntry.Text = Math.Round(hh, 1).ToString();
                GreenEntry.Text = Math.Round(ss * 100).ToString() + "%";
                BlueEntry.Text = Math.Round(vv * 100).ToString() + "%";
            }
            else
            {
                RgbToHsl(finalColor.Red, finalColor.Green, finalColor.Blue, out var hh2, out var ss2, out var ll2);
                RedEntry.Text = Math.Round(hh2, 1).ToString();
                GreenEntry.Text = Math.Round(ss2 * 100).ToString() + "%";
                BlueEntry.Text = Math.Round(ll2 * 100).ToString() + "%";
            }
            OpacityEntry.Text = $"{Math.Round(_alpha * 100)}%";
            HexEntry.Text = $"#{a8:X2}{r8:X2}{g8:X2}{b8:X2}";

            UpdateWheelThumbPosition();
            UpdatePreviewStrip(finalColor, rgbColor);
        }
        finally
        {
            _isUpdatingUi = false;
        }

        if (publishedColor is Color c && !AreColorsClose(_lastPublishedColor, c))
        {
            _lastPublishedColor = c;
            SelectedColorChanged?.Invoke(this, c);
        }
    }

    private void UpdatePreviewStrip(Color finalColor, Color opaqueColor)
    {
        PreviewStrip.Background = new LinearGradientBrush(
            new GradientStopCollection
            {
                new GradientStop(finalColor, 0),
                new GradientStop(opaqueColor, 1),
            },
            new Point(0.5, 0),
            new Point(0.5, 1));
    }

    private void UpdateWheelThumbPosition()
    {
        if (ColorWheelHost.Width <= 0 || ColorWheelHost.Height <= 0)
        {
            return;
        }

        var angle = _hue * Math.PI / 180.0;
        var radius = Math.Min(ColorWheelHost.Width, ColorWheelHost.Height) / 2.0;
        var trackRadius = radius * _saturation;
        var x = Math.Cos(angle) * trackRadius;
        var y = Math.Sin(angle) * trackRadius;

        WheelThumb.TranslationX = x;
        WheelThumb.TranslationY = y;
    }

    private void UpdateChannelLabels()
    {
        // 0=RGB,1=HSV,2=HSL
        switch (_colorModeIndex)
        {
            case 0:
                RedLabel.Text = "Red";
                GreenLabel.Text = "Green";
                BlueLabel.Text = "Blue";
                break;
            case 1:
                RedLabel.Text = "H";
                GreenLabel.Text = "S";
                BlueLabel.Text = "V";
                break;
            default:
                RedLabel.Text = "H";
                GreenLabel.Text = "S";
                BlueLabel.Text = "L";
                break;
        }
    }

    private static Color HslToColor(double h, double s, double l, double a)
    {
        h = (h % 360.0 + 360.0) % 360.0;
        s = Clamp01(s);
        l = Clamp01(l);

        if (s == 0)
        {
            return Color.FromRgba(l, l, l, Clamp01(a));
        }

        double q = l < 0.5 ? l * (1 + s) : l + s - l * s;
        double p = 2 * l - q;
        double hk = h / 360.0;

        static double Hue2Rgb(double p, double q, double t)
        {
            if (t < 0) t += 1;
            if (t > 1) t -= 1;
            if (t < 1.0 / 6.0) return p + (q - p) * 6.0 * t;
            if (t < 1.0 / 2.0) return q;
            if (t < 2.0 / 3.0) return p + (q - p) * (2.0 / 3.0 - t) * 6.0;
            return p;
        }

        var r = Hue2Rgb(p, q, hk + 1.0 / 3.0);
        var g = Hue2Rgb(p, q, hk);
        var b = Hue2Rgb(p, q, hk - 1.0 / 3.0);
        return Color.FromRgba(r, g, b, Clamp01(a));
    }

    private static void RgbToHsl(double r, double g, double b, out double h, out double s, out double l)
    {
        var max = Math.Max(r, Math.Max(g, b));
        var min = Math.Min(r, Math.Min(g, b));
        l = (max + min) / 2.0;

        if (Math.Abs(max - min) < double.Epsilon)
        {
            h = 0;
            s = 0;
            return;
        }

        var d = max - min;
        s = l > 0.5 ? d / (2.0 - max - min) : d / (max + min);

        if (max == r)
        {
            h = 60.0 * (((g - b) / d) % 6.0);
        }
        else if (max == g)
        {
            h = 60.0 * (((b - r) / d) + 2.0);
        }
        else
        {
            h = 60.0 * (((r - g) / d) + 4.0);
        }

        if (h < 0) h += 360.0;
    }

    private static Color HsvToColor(double h, double s, double v, double a)
    {
        h = (h % 360.0 + 360.0) % 360.0;
        s = Clamp01(s);
        v = Clamp01(v);

        if (s <= 0.0)
        {
            return Color.FromRgba(v, v, v, Clamp01(a));
        }

        var sector = h / 60.0;
        var i = (int)Math.Floor(sector);
        var f = sector - i;
        var p = v * (1.0 - s);
        var q = v * (1.0 - (s * f));
        var t = v * (1.0 - (s * (1.0 - f)));

        return i switch
        {
            0 => Color.FromRgba(v, t, p, Clamp01(a)),
            1 => Color.FromRgba(q, v, p, Clamp01(a)),
            2 => Color.FromRgba(p, v, t, Clamp01(a)),
            3 => Color.FromRgba(p, q, v, Clamp01(a)),
            4 => Color.FromRgba(t, p, v, Clamp01(a)),
            _ => Color.FromRgba(v, p, q, Clamp01(a)),
        };
    }

    private static void RgbToHsv(double r, double g, double b, out double h, out double s, out double v)
    {
        var max = Math.Max(r, Math.Max(g, b));
        var min = Math.Min(r, Math.Min(g, b));
        var delta = max - min;

        v = max;
        s = max <= 0 ? 0 : delta / max;

        if (delta <= 0)
        {
            h = 0;
            return;
        }

        if (max == r)
        {
            h = 60.0 * (((g - b) / delta) % 6.0);
        }
        else if (max == g)
        {
            h = 60.0 * (((b - r) / delta) + 2.0);
        }
        else
        {
            h = 60.0 * (((r - g) / delta) + 4.0);
        }

        if (h < 0)
        {
            h += 360.0;
        }
    }

    private static string FormatHexColor(Color color)
    {
        var a8 = ToByte(color.Alpha);
        var r8 = ToByte(color.Red);
        var g8 = ToByte(color.Green);
        var b8 = ToByte(color.Blue);
        return $"#{a8:X2}{r8:X2}{g8:X2}{b8:X2}";
    }

    private static bool TryParseHexColor(string? text, out Color color)
    {
        color = Colors.White;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var normalized = text.Trim();
        if (!normalized.StartsWith("#", StringComparison.Ordinal))
        {
            normalized = "#" + normalized;
        }

        try
        {
            color = Color.FromArgb(normalized);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool TryParseByte(string? text, out int value)
    {
        value = 0;
        if (!int.TryParse(text?.Trim(), out var parsed))
        {
            return false;
        }

        value = Math.Clamp(parsed, 0, 255);
        return true;
    }

    private static bool TryParseOpacity(string? text, out double value)
    {
        value = 1.0;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var normalized = text.Trim().Replace("%", string.Empty, StringComparison.Ordinal);
        if (!double.TryParse(normalized, out var parsed))
        {
            return false;
        }

        if (parsed > 1.0)
        {
            value = parsed / 100.0;
        }
        else
        {
            value = parsed;
        }

        value = Clamp01(value);
        return true;
    }

    private static int ToByte(double unit)
    {
        return (int)Math.Round(Clamp01(unit) * 255.0);
    }

    private static double Clamp01(double value)
    {
        if (value < 0)
        {
            return 0;
        }

        if (value > 1)
        {
            return 1;
        }

        return value;
    }

    private static bool AreColorsClose(Color a, Color b)
    {
        const double eps = 1.0 / 255.0;
        return Math.Abs(a.Red - b.Red) < eps
            && Math.Abs(a.Green - b.Green) < eps
            && Math.Abs(a.Blue - b.Blue) < eps
            && Math.Abs(a.Alpha - b.Alpha) < eps;
    }
}