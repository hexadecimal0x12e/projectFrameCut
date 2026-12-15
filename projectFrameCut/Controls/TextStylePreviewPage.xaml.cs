using projectFrameCut.Render.RenderAPIBase.Text;
using projectFrameCut.Services;

namespace projectFrameCut;

/// <summary>
/// 文本样式资源的交互式预览页：编辑预览文本后自动重新渲染样式预览。
/// </summary>
public partial class TextStylePreviewPage : ContentPage
{
    private readonly TextClipPreset preset;
    private readonly string sampleText;
    private readonly SemaphoreSlim renderGate = new(1, 1);
    private CancellationTokenSource? pendingRender;
    private int renderVersion;
    private bool suppressTextChanged;

    public TextStylePreviewPage(TextClipPreset preset, string name, string? description, string meta)
    {
        InitializeComponent();
        this.preset = preset;
        sampleText = string.IsNullOrWhiteSpace(preset.SampleText) ? preset.Name : preset.SampleText;
        Title = $"文本样式 · {name}";
        ResourceNameLabel.Text = name;
        ResourceDescriptionLabel.Text = description ?? "";
        ResourceDescriptionLabel.IsVisible = !string.IsNullOrWhiteSpace(description);
        ResourceMetaLabel.Text = meta;
        SampleButton.IsEnabled = !string.IsNullOrWhiteSpace(sampleText);
        suppressTextChanged = true;
        PreviewTextEditor.Text = sampleText;
        suppressTextChanged = false;
    }

    protected override void OnAppearing()
    {
        base.OnAppearing();
        ScheduleRender();
    }

    protected override void OnDisappearing()
    {
        base.OnDisappearing();
        pendingRender?.Cancel();
    }

    private void OnPreviewTextChanged(object? sender, TextChangedEventArgs e)
    {
        if (suppressTextChanged) return;
        ScheduleRender();
    }

    private void OnUseSampleClicked(object? sender, EventArgs e) => PreviewTextEditor.Text = sampleText;

    private void OnClearClicked(object? sender, EventArgs e) => PreviewTextEditor.Text = "";

    private void ScheduleRender()
    {
        pendingRender?.Cancel();
        pendingRender?.Dispose();
        var cts = new CancellationTokenSource();
        pendingRender = cts;
        _ = RenderAfterDelayAsync(cts.Token);
    }

    private async Task RenderAfterDelayAsync(CancellationToken token)
    {
        try
        {
            // 输入过程中不立即渲染，避免每次按键都触发一次完整渲染。
            await Task.Delay(350, token);
            await RenderPreviewAsync(token);
        }
        catch (OperationCanceledException) { }
    }

    private async Task RenderPreviewAsync(CancellationToken token)
    {
        var text = PreviewTextEditor.Text ?? "";
        if (string.IsNullOrWhiteSpace(text))
        {
            PreviewImage.IsVisible = false;
            PreviewBusy.IsRunning = false;
            PreviewBusy.IsVisible = false;
            PreviewHint.Text = "输入要预览的文本后会自动生成预览。";
            PreviewHint.IsVisible = true;
            ErrorLabel.IsVisible = false;
            return;
        }

        int version = ++renderVersion;
        PreviewBusy.IsVisible = PreviewBusy.IsRunning = true;
        PreviewHint.IsVisible = false;
        try
        {
            ImageSource? image;
            await renderGate.WaitAsync(token);
            try
            {
                token.ThrowIfCancellationRequested();
                image = await Task.Run(() => TextStyleServices.RenderPreview(preset, text), token);
            }
            finally { renderGate.Release(); }

            if (version != renderVersion || token.IsCancellationRequested) return;
            if (image is null)
            {
                PreviewImage.IsVisible = false;
                PreviewHint.Text = "无法渲染这个文本样式的预览。";
                PreviewHint.IsVisible = true;
            }
            else
            {
                PreviewImage.Source = image;
                PreviewImage.IsVisible = true;
            }
            ErrorLabel.IsVisible = false;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (version != renderVersion) return;
            Shared.Logger.Log(ex, "Preview text style resource");
            ErrorLabel.Text = ex.Message;
            ErrorLabel.IsVisible = true;
        }
        finally
        {
            if (version == renderVersion)
            {
                PreviewBusy.IsRunning = false;
                PreviewBusy.IsVisible = false;
            }
        }
    }
}
