using Microsoft.Maui.Controls.Shapes;
using projectFrameCut.ApplicationAPIBase.Helpers;
using projectFrameCut.ApplicationAPIBase.Interaction;
using projectFrameCut.Drawing.Vector;
using projectFrameCut.Render.ClipsAndTracks;
using projectFrameCut.Render.RenderAPIBase.ClipAndTrack;
using projectFrameCut.Render.RenderAPIBase.VectorContent;
using projectFrameCut.Render.VectorContent;

namespace projectFrameCut.Controls;

internal sealed class VectorCanvasComponentElement : IInteractableElement
{
    public VectorCanvasComponentElement(IVectorComponent component, int canvasWidth, int canvasHeight)
    {
        Component = component;
        Wrapper = new VectorComponentWrapperClip(component, canvasWidth, canvasHeight);
    }

    public IVectorComponent Component { get; }
    public VectorComponentWrapperClip Wrapper { get; }
    public Guid Id => Component.Id;
    public string DisplayName => string.IsNullOrWhiteSpace(Component.Name) ? Component.TypeName : Component.Name;
    public InteractiveRect LogicalRect
    {
        get => new(Wrapper.TargetX, Wrapper.TargetY, Wrapper.TargetWidth, Wrapper.TargetHeight);
        set
        {
            Wrapper.TargetX = (int)Math.Round(value.X);
            Wrapper.TargetY = (int)Math.Round(value.Y);
            Wrapper.TargetWidth = Math.Max(1, (int)Math.Round(value.Width));
            Wrapper.TargetHeight = Math.Max(1, (int)Math.Round(value.Height));
        }
    }
    public InteractiveElementCapabilities Capabilities => new(
        CanMove: true,
        CanResizeHorizontally: Wrapper.CanResize,
        CanResizeVertically: Wrapper.CanResize,
        AllowFreeScale: Wrapper.CanFreeScale,
        CanSnapWhileMoving: true,
        CanSnapWhileResizing: true,
        AllowOutOfBounds: true);
    public bool IsVisible => true;
    public int Layer => Component.Index;
    public bool IsSelected { get; set; }
    public void CommitGeometry() => Wrapper.SyncToDefinition();
}

public sealed class VectorCanvasComponentEditor : ContentView
{
    private readonly List<VectorCanvasComponentElement> _items;
    private readonly Dictionary<Guid, Border> _rows = new();
    private readonly VerticalStackLayout _listHost = new() { Spacing = 6 };
    private readonly Image _previewImage = new()
    {
        Aspect = Aspect.AspectFit,
        InputTransparent = true,
        HorizontalOptions = LayoutOptions.Fill,
        VerticalOptions = LayoutOptions.Fill
    };
    private readonly Label _message = new() { FontSize = 12, TextColor = Colors.IndianRed, LineBreakMode = LineBreakMode.WordWrap };
    private readonly Button _applyButton;
    private readonly Button _cancelButton;
    private readonly projectFrameCut.InteractableEditor.InteractableEditor _editor;
    private readonly Func<IReadOnlyList<IVectorComponent>, Task<bool>> _apply;
    private readonly Func<Task> _cancel;
    private readonly int _canvasWidth;
    private readonly int _canvasHeight;
    private Guid? _selectedId;
    private CancellationTokenSource? _previewCts;
    private bool _renderFailureLogged;

    public VectorCanvasComponentEditor(
        IReadOnlyList<IVectorComponent> components,
        int canvasWidth,
        int canvasHeight,
        Func<IReadOnlyList<IVectorComponent>, Task<bool>> apply,
        Func<Task> cancel)
    {
        _apply = apply;
        _cancel = cancel;
        _canvasWidth = Math.Max(1, canvasWidth);
        _canvasHeight = Math.Max(1, canvasHeight);
        _items = components.Select(c => new VectorCanvasComponentElement(VectorComponentSerializer.Clone(c), _canvasWidth, _canvasHeight)).ToList();
        _editor = new projectFrameCut.InteractableEditor.InteractableEditor
        {
            HorizontalOptions = LayoutOptions.Fill,
            VerticalOptions = LayoutOptions.Fill,
            BackgroundColor = Colors.Transparent,
            ShowBottomControls = false,
            ShowReferenceLines = false,
            AllowClipOutOfBounds = true,
            UseCheckerboardBackground = true,
            EditorCanvasBackground = Color.FromArgb("#FF202020")
        };
        _editor.ConfigureOverlayClipTap(id =>
        {
            Select(id);
            return Task.CompletedTask;
        });
        _editor.ConfigureBlankAreaTap(() =>
        {
            Select(null);
            return Task.CompletedTask;
        });
        ((IInteractableEditor)_editor).ConfigureElementChanged(change =>
        {
            if (Find(change.ElementId) is { } item)
            {
                item.CommitGeometry();
                SchedulePreview();
            }
            return Task.CompletedTask;
        });
        _editor.UpdateVideoResolution(_canvasWidth, _canvasHeight);
        _editor.SetRealtimePreviewContent(_previewImage);

        _applyButton = new Button { Text = Localized.VectorCanvasLayout_Apply, MinimumWidthRequest = 88 };
        _cancelButton = new Button { Text = Localized.VectorCanvasLayout_Cancel, MinimumWidthRequest = 88 };
        _applyButton.Clicked += ApplyButton_Clicked;
        _cancelButton.Clicked += CancelButton_Clicked;

        var sideGrid = new Grid
        {
            RowDefinitions =
            {
                new RowDefinition(GridLength.Auto),
                new RowDefinition(GridLength.Star)
            },
            RowSpacing = 8
        };
        sideGrid.Children.Add(new Label
        {
            Text = Localized.VectorCanvasLayout_Components,
            FontAttributes = FontAttributes.Bold,
            FontSize = 15
        });
        var list = new ScrollView { Content = _listHost, VerticalOptions = LayoutOptions.Fill };
        Grid.SetRow(list, 1);
        sideGrid.Children.Add(list);
        var side = new Border
        {
            Stroke = Color.FromArgb("#66777777"),
            StrokeThickness = 1,
            StrokeShape = new RoundRectangle { CornerRadius = 6 },
            Padding = 10,
            Content = sideGrid
        };

        var body = new Grid
        {
            ColumnDefinitions =
            {
                new ColumnDefinition(GridLength.Star),
                new ColumnDefinition(new GridLength(280))
            },
            ColumnSpacing = 12,
            Children = { _editor, side }
        };
        Grid.SetColumn(side, 1);

        var footer = new Grid
        {
            ColumnDefinitions =
            {
                new ColumnDefinition(GridLength.Star),
                new ColumnDefinition(GridLength.Auto)
            },
            ColumnSpacing = 12
        };
        footer.Children.Add(_message);
        var buttons = new HorizontalStackLayout { Spacing = 8, HorizontalOptions = LayoutOptions.End, Children = { _cancelButton, _applyButton } };
        Grid.SetColumn(buttons, 1);
        footer.Children.Add(buttons);

        Content = new Grid
        {
            RowDefinitions =
            {
                new RowDefinition(GridLength.Star),
                new RowDefinition(GridLength.Auto)
            },
            RowSpacing = 10,
            Children = { body, footer }
        };
        Grid.SetRow(footer, 1);
        Loaded += (_, _) => SchedulePreview(0);
        Unloaded += (_, _) =>
        {
            _previewCts?.Cancel();
            _previewImage.Source = null;
        };
        BuildList();
        ApplySelection();
    }

    private VectorCanvasComponentElement? Find(Guid id) => _items.FirstOrDefault(i => i.Id == id);

    private void BuildList()
    {
        _listHost.Children.Clear();
        _rows.Clear();
        foreach (var item in _items)
        {
            var name = new Label
            {
                Text = string.IsNullOrWhiteSpace(item.DisplayName) ? Localized.VectorCanvasLayout_Unnamed : item.DisplayName,
                VerticalOptions = LayoutOptions.Center,
                LineBreakMode = LineBreakMode.TailTruncation
            };
            var delete = new Button
            {
                Text = Localized.VectorCanvasLayout_Delete,
                FontSize = 12,
                Padding = new Thickness(8, 2),
                MinimumHeightRequest = 32,
                IsEnabled = _items.Count > 1
            };
            delete.Clicked += (_, _) => Delete(item.Id);
            var row = new Border
            {
                Padding = new Thickness(8, 4),
                Stroke = Color.FromArgb("#55777777"),
                StrokeThickness = 1,
                StrokeShape = new RoundRectangle { CornerRadius = 6 },
                Content = new Grid
                {
                    ColumnDefinitions =
                    {
                        new ColumnDefinition(GridLength.Star),
                        new ColumnDefinition(GridLength.Auto)
                    },
                    ColumnSpacing = 8,
                    Children = { name, delete }
                }
            };
            Grid.SetColumn(delete, 1);
            var tap = new TapGestureRecognizer();
            tap.Tapped += (_, _) => Select(item.Id);
            row.GestureRecognizers.Add(tap);
            _rows[item.Id] = row;
            _listHost.Children.Add(row);
        }
        RefreshRows();
    }

    private void RefreshRows()
    {
        foreach (var (id, row) in _rows)
        {
            bool selected = id == _selectedId;
            row.Stroke = selected ? Colors.DodgerBlue : Color.FromArgb("#55777777");
            row.StrokeThickness = selected ? 2 : 1;
            row.BackgroundColor = selected ? Color.FromArgb("#223B82F6") : Colors.Transparent;
        }
    }

    private void Select(Guid? id)
    {
        if (id is { } value && Find(value) is null) return;
        _selectedId = id;
        foreach (var item in _items) item.IsSelected = item.Id == id;
        _editor.SelectClip(id);
        RefreshRows();
    }

    private void ApplySelection()
    {
        ((IInteractableEditor)_editor).SetInteractiveElements(_items.Cast<IInteractableElement>().ToArray());
        Select(_selectedId);
    }

    private void Delete(Guid id)
    {
        if (_items.Count <= 1) return;
        int index = _items.FindIndex(i => i.Id == id);
        if (index < 0) return;
        _items.RemoveAt(index);
        if (_selectedId == id) _selectedId = _items[Math.Min(index, _items.Count - 1)].Id;
        BuildList();
        ApplySelection();
        SchedulePreview(0);
    }

    private async void ApplyButton_Clicked(object? sender, EventArgs e)
    {
        _applyButton.IsEnabled = _cancelButton.IsEnabled = false;
        _message.Text = string.Empty;
        try
        {
            if (!await _apply(_items.Select(i => i.Component).ToArray()))
                _message.Text = Localized.VectorCanvasLayout_ApplyFailed;
        }
        catch (Exception ex)
        {
            Log(ex, "Apply vector canvas component layout", this);
            _message.Text = Localized.VectorCanvasLayout_ApplyFailed;
        }
        finally
        {
            _applyButton.IsEnabled = _cancelButton.IsEnabled = true;
        }
    }

    private async void CancelButton_Clicked(object? sender, EventArgs e)
    {
        _applyButton.IsEnabled = _cancelButton.IsEnabled = false;
        try { await _cancel(); }
        catch (Exception ex)
        {
            Log(ex, "Close vector canvas component layout", this);
            _message.Text = Localized.VectorCanvasLayout_ApplyFailed;
        }
        finally { _applyButton.IsEnabled = _cancelButton.IsEnabled = true; }
    }

    private void SchedulePreview(int delayMs = 80)
    {
        _previewCts?.Cancel();
        _previewCts?.Dispose();
        var cts = _previewCts = new CancellationTokenSource();
        string snapshot = VectorComponentSerializer.Serialize(_items.Select(i => i.Component));
        _ = RefreshPreviewAsync(snapshot, delayMs, cts);
    }

    private async Task RefreshPreviewAsync(string snapshot, int delayMs, CancellationTokenSource cts)
    {
        try
        {
            if (delayMs > 0) await Task.Delay(delayMs, cts.Token);
            var source = await Task.Run(() => RenderPreview(snapshot, _canvasWidth, _canvasHeight), cts.Token);
            if (cts.IsCancellationRequested || !ReferenceEquals(_previewCts, cts)) return;
            _previewImage.Source = source;
            _renderFailureLogged = false;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (cts.IsCancellationRequested || _renderFailureLogged) return;
            _renderFailureLogged = true;
            Log(ex, "Render vector canvas component layout preview", this);
        }
    }

    private static ImageSource? RenderPreview(string snapshot, int width, int height)
    {
        var components = VectorComponentSerializer.Read(new() { [VectorComponentSerializer.ComponentsKey] = snapshot });
        var picture = new VectorPicture { Elements = components.SelectMany(c => c.ComputeAll()).ToList() };
        if (picture.Elements.Count == 0) return null;
        var raster = IVectorContentClip.GlobalDefaultRasterizer.Convert(
            picture, width, height,
            transparentBackground: true,
            aaMode: IVectorContentClip.GlobalDefaultAntiAliasMode);
        if (raster is null || raster.Disposed) return null;
        using (raster) return raster.ToImageSource();
    }
}
