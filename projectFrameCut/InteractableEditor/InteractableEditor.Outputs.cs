using projectFrameCut.Controls;
using projectFrameCut.LivePreview;
using projectFrameCut.Render.Contracts;

namespace projectFrameCut.InteractableEditor;

public partial class InteractableEditor
{
    private List<(Guid? Id, string Name)> _renderOutputs = [];
    private bool _updatingRenderOutputs;
    private Func<Task>? _renderOutputChanged;
    private bool _autoHideOutputPicker;
    private bool _isPointerOverOutputPicker;
    private Microsoft.Maui.Dispatching.IDispatcherTimer? _hideOutputPickerTimer;
    public Guid? SelectedRenderOutputId { get; private set; }

    private void InitializeOutputPickerAutoHide()
    {
        var pointer = new PointerGestureRecognizer();
        pointer.PointerEntered += (_, _) =>
        {
            _isPointerOverOutputPicker = true;
            _hideOutputPickerTimer?.Stop();
            OutputPicker.Opacity = 1;
        };
        pointer.PointerExited += (_, _) =>
        {
            _isPointerOverOutputPicker = false;
            ScheduleOutputPickerHide();
        };
        OutputPicker.GestureRecognizers.Add(pointer);
        OutputPicker.Focused += (_, _) =>
        {
            _hideOutputPickerTimer?.Stop();
            OutputPicker.Opacity = 1;
        };
        OutputPicker.Unfocused += (_, _) => ScheduleOutputPickerHide();
        Unloaded += (_, _) =>
        {
            _hideOutputPickerTimer?.Stop();
            _isPointerOverOutputPicker = false;
        };
    }

    private void UpdateOutputPickerVisibility(Rect renderRect)
    {
        _autoHideOutputPicker = renderRect.Y < OutputPicker.Height + OutputPicker.Margin.Top
            && renderRect.X < OutputPicker.Width + OutputPicker.Margin.Left;
        if (!_autoHideOutputPicker)
        {
            _hideOutputPickerTimer?.Stop();
            OutputPicker.Opacity = 1;
        }
        else if (!_isPointerOverOutputPicker && !OutputPicker.IsFocused)
        {
            OutputPicker.Opacity = 0;
        }
    }

    private void ScheduleOutputPickerHide()
    {
        if (!_autoHideOutputPicker) return;
        if (_hideOutputPickerTimer is null)
        {
            _hideOutputPickerTimer = Dispatcher.CreateTimer();
            _hideOutputPickerTimer.Interval = TimeSpan.FromMilliseconds(250);
            _hideOutputPickerTimer.IsRepeating = false;
            _hideOutputPickerTimer.Tick += (_, _) =>
            {
                if (_autoHideOutputPicker && !_isPointerOverOutputPicker && !OutputPicker.IsFocused)
                    OutputPicker.Opacity = 0;
            };
        }
        _hideOutputPickerTimer.Stop();
        _hideOutputPickerTimer.Start();
    }

    public void ConfigureRenderOutputs(IEnumerable<(Guid? Id, string Name)> outputs, Func<Task> changed)
    {
        _renderOutputChanged = changed;
        var items = outputs.ToList();
        if (_renderOutputs.SequenceEqual(items)) return;
        _updatingRenderOutputs = true;
        try
        {
            _renderOutputs = items;
            if (!items.Any(o => o.Id == SelectedRenderOutputId)) SelectedRenderOutputId = null;
            OutputPicker.ItemsSource = items.Select(o => o.Name).ToList();
            OutputPicker.SelectedIndex = items.FindIndex(o => o.Id == SelectedRenderOutputId);
            OutputPicker.IsVisible = items.Count > 1;
        }
        finally
        {
            _updatingRenderOutputs = false;
        }
    }

    private async void OutputPicker_SelectedIndexChanged(object? sender, EventArgs e)
    {
        if (_updatingRenderOutputs || OutputPicker.SelectedIndex < 0) return;
        SelectedRenderOutputId = _renderOutputs[OutputPicker.SelectedIndex].Id;
        SetOutputPlaceholder(true);
        try
        {
            if (_renderOutputChanged is not null) await _renderOutputChanged();
        }
        catch (Exception ex)
        {
            projectFrameCut.Shared.Logger.Log(ex, "Change preview output");
        }
    }

    public void SetOutputPlaceholder(bool visible)
    {
        if (visible) AbsoluteLayout.SetLayoutBounds(OutputPlaceholder, GetRenderRect());
        OutputPlaceholder.IsVisible = visible;
        ClipStatesHost.IsVisible = !visible && SelectedRenderOutputId is null;
        LivePreviewerHost.IsVisible = !visible && SelectedRenderOutputId is null;
        StaticPreviewHost.IsVisible = !visible;
    }

    public void SetRenderOutputFrame(PreviewFrameSource? frame)
    {
        SetOutputPlaceholder(frame is null);
        StaticPreviewHost.IsVisible = false;
        if (frame is null) return;

        UpdateVideoResolution(frame.Width, frame.Height);
        if (frame.TargetPixelFormat == PreviewPixelFormat.Rgba16FloatScRgb)
        {
            if (LivePreviewerHost.Content is HdrPreviewView hdr)
                hdr.Frame = frame;
            else
                SetRealtimePreviewContent(new HdrPreviewView
                {
                    Frame = frame,
                    HorizontalOptions = LayoutOptions.Fill,
                    VerticalOptions = LayoutOptions.Fill,
                    InputTransparent = true,
                });
        }
        else
        {
            var source = PreviewFrameMaterializer.CreateImageSource(frame.VfdPath);
            if (LivePreviewerHost.Content is Image image)
                image.Source = source;
            else
                SetRealtimePreviewContent(new PreviewImage { Source = source, Aspect = Aspect.AspectFit, InputTransparent = true });
        }
        LivePreviewerHost.IsVisible = true;
    }
}
