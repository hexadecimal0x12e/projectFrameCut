using projectFrameCut.ApplicationAPIBase.Helpers;
using projectFrameCut.Drawing.Vector;
using projectFrameCut.Render.ClipsAndTracks;
using projectFrameCut.Render.Plugin;
using projectFrameCut.Render.RenderAPIBase.ClipAndTrack;
using projectFrameCut.Render.RenderAPIBase.EffectAndMixture;
using projectFrameCut.Render.RenderAPIBase.Project;
using projectFrameCut.Render.RenderAPIBase.VectorContent;
using projectFrameCut.Render.VectorContent;
using projectFrameCut.Shared;
using System.Text.Json;

namespace projectFrameCut;

/// <summary>
/// 矢量组合资源的预览页：按资源内容渲染矢量画面，并支持切换预览背景。
/// </summary>
public partial class VectorCompositionPreviewPage : ContentPage
{
    private const int PreviewMaxEdge = 640;
    private readonly string json;
    private readonly SemaphoreSlim renderGate = new(1, 1);
    private CancellationTokenSource? pendingRender;
    private int renderVersion;

    public VectorCompositionPreviewPage(string json, string name, string? description, string meta)
    {
        InitializeComponent();
        this.json = json;
        Title = $"矢量组合 · {name}";
        ResourceNameLabel.Text = name;
        ResourceDescriptionLabel.Text = description ?? "";
        ResourceDescriptionLabel.IsVisible = !string.IsNullOrWhiteSpace(description);
        ResourceMetaLabel.Text = meta;
        BackgroundPicker.SelectedIndex = 0;
        ApplyBackground(BackgroundPicker.SelectedIndex);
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

    private void OnRefreshClicked(object? sender, EventArgs e) => ScheduleRender();

    private void OnBackgroundChanged(object? sender, EventArgs e) => ApplyBackground(BackgroundPicker.SelectedIndex);

    private void ApplyBackground(int index)
    {
        PreviewHost.BackgroundColor = index switch
        {
            1 => Color.FromArgb("#F5F6F8"),
            2 => Color.FromArgb("#808080"),
            _ => Color.FromArgb("#101216")
        };
        var foreground = index == 1 ? Color.FromArgb("#595959") : Colors.White;
        PreviewHint.TextColor = foreground;
        PreviewBusy.Color = foreground;
    }

    private void ScheduleRender()
    {
        pendingRender?.Cancel();
        pendingRender?.Dispose();
        var cts = new CancellationTokenSource();
        pendingRender = cts;
        _ = RenderPreviewAsync(cts.Token);
    }

    private async Task RenderPreviewAsync(CancellationToken token)
    {
        int version = ++renderVersion;
        PreviewBusy.IsVisible = PreviewBusy.IsRunning = true;
        PreviewHint.IsVisible = false;
        ErrorLabel.IsVisible = false;
        try
        {
            ImageSource? image;
            await renderGate.WaitAsync(token);
            try
            {
                token.ThrowIfCancellationRequested();
                image = await Task.Run(() => RenderPreview(json), token);
            }
            finally { renderGate.Release(); }

            if (version != renderVersion || token.IsCancellationRequested) return;
            if (image is null)
            {
                PreviewImage.IsVisible = false;
                PreviewHint.Text = "无法渲染这个矢量组合的预览。";
                PreviewHint.IsVisible = true;
            }
            else
            {
                PreviewImage.Source = image;
                PreviewImage.IsVisible = true;
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (version != renderVersion) return;
            Shared.Logger.Log(ex, "Preview vector composition resource");
            ErrorLabel.Text = ex.Message;
            ErrorLabel.IsVisible = true;
            PreviewImage.IsVisible = false;
            PreviewHint.Text = "无法渲染这个矢量组合的预览。";
            PreviewHint.IsVisible = true;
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

    private static ImageSource? RenderPreview(string content)
    {
        using var document = JsonDocument.Parse(content);
        var root = document.RootElement;
        if (root.ValueKind == JsonValueKind.Array)
            return RenderComponents(root.EnumerateArray().Select(VectorComponentSerializer.Restore).ToList());
        if (root.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("无法识别的矢量组合内容。");
        if (!TryReadClip(root, out var clip))
            return RenderComponents(new[] { VectorComponentSerializer.Restore(root) });
        return RenderClip(clip!);
    }

    private static bool TryReadClip(JsonElement root, out ClipDraftDTO? clip)
    {
        clip = null;
        if (!root.TryGetProperty("ClipType", out _)) return false;
        if (!root.TryGetProperty(VectorComponentSerializer.ComponentsKey, out _)
            && !root.TryGetProperty(VectorComponentClip.ChildrenKey, out _)) return false;
        clip = JsonSerializer.Deserialize<ClipDraftDTO>(root.GetRawText());
        return clip is not null;
    }

    private static ImageSource? RenderClip(ClipDraftDTO dto)
    {
        if (string.IsNullOrWhiteSpace(dto.FromPlugin)) dto.FromPlugin = InternalPluginBase.InternalPluginBaseID;
        if (string.IsNullOrWhiteSpace(dto.Name)) dto.Name = "Vector";
        if (dto.ClipType is not (ClipMode.VectorCanvasClip or ClipMode.VectorComponentClip))
            dto.ClipType = dto.MetaData?.ContainsKey(VectorComponentClip.ChildrenKey) == true
                ? ClipMode.VectorComponentClip : ClipMode.VectorCanvasClip;
        if (string.IsNullOrWhiteSpace(dto.TypeName))
            dto.TypeName = dto.ClipType == ClipMode.VectorComponentClip ? nameof(VectorComponentClip) : nameof(VectorCanvasClip);

        var data = dto.MetaData ?? new Dictionary<string, object>();
        int sourceWidth, sourceHeight;
        if (dto.ClipType == ClipMode.VectorComponentClip)
        {
            var viewport = VectorComponentClip.ReadViewport(data, dto.TargetWidth, dto.TargetHeight);
            sourceWidth = viewport[2];
            sourceHeight = viewport[3];
        }
        else
        {
            sourceWidth = dto.TargetWidth > 0 ? dto.TargetWidth : (int)VectorComponentClip.ReadNumber(data, VectorComponentClip.CanvasWidthKey, 1280);
            sourceHeight = dto.TargetHeight > 0 ? dto.TargetHeight : (int)VectorComponentClip.ReadNumber(data, VectorComponentClip.CanvasHeightKey, 720);
        }
        if (sourceWidth <= 0 || sourceHeight <= 0) (sourceWidth, sourceHeight) = (1280, 720);
        var (width, height) = FitPreviewSize(sourceWidth, sourceHeight);

        using var instance = PluginManager.CreateClip(JsonSerializer.SerializeToElement(dto));
        instance.ReInit(IPicture.PicturePixelMode.Float16Picture);
        if (instance is not IVectorContentClip vector) return null;
        uint frame = dto.Duration > 1 ? dto.Duration / 2 : 0;
        var picture = vector.GetVectorPictureRelativeToStartPointOfSource(frame, width, height);
        if (picture.Elements.Count == 0 && instance is VectorComponentClip componentClip && componentClip.Children.Count > 0)
        {
            foreach (var child in componentClip.Children.OrderBy(c => c.StartFrame))
            {
                uint candidate = child.StartFrame + child.Duration / 2;
                if (candidate == frame) continue;
                picture = vector.GetVectorPictureRelativeToStartPointOfSource(candidate, width, height);
                if (picture.Elements.Count > 0) break;
            }
        }
        if (picture.Elements.Count == 0) return null;
        float strokeScale = Math.Min((float)width / sourceWidth, (float)height / sourceHeight);
        if (MathF.Abs(strokeScale - 1f) > 0.001f)
            picture = VectorPictureRasterization.ScaleStrokes(picture, strokeScale);
        using var raster = IVectorContentClip.GlobalDefaultRasterizer.Convert(
            picture, width, height, transparentBackground: true, aaMode: IVectorContentClip.GlobalDefaultAntiAliasMode);
        if (raster is null || raster.Disposed) return null;
        return raster.ToImageSource();
    }

    private static ImageSource? RenderComponents(IReadOnlyList<IVectorComponent> components)
    {
        if (components.Count == 0) return null;
        const int nominalWidth = 1920, nominalHeight = 1080;
        var (width, height) = FitPreviewSize(nominalWidth, nominalHeight);
        VectorPicture picture;
        using (ValueProviderFrameContext.PushFrame(0, 0))
            picture = new VectorPicture { Elements = components.SelectMany(c => c.ComputeAll()).ToList() };
        if (picture.Elements.Count == 0) return null;
        float strokeScale = (float)width / nominalWidth;
        if (MathF.Abs(strokeScale - 1f) > 0.001f)
            picture = VectorPictureRasterization.ScaleStrokes(picture, strokeScale);
        using var raster = IVectorContentClip.GlobalDefaultRasterizer.Convert(
            picture, width, height, transparentBackground: true, aaMode: IVectorContentClip.GlobalDefaultAntiAliasMode);
        if (raster is null || raster.Disposed) return null;
        return raster.ToImageSource();
    }

    private static (int Width, int Height) FitPreviewSize(int sourceWidth, int sourceHeight)
    {
        double scale = (double)PreviewMaxEdge / Math.Max(sourceWidth, sourceHeight);
        return (Math.Max(1, (int)Math.Round(sourceWidth * scale)),
                Math.Max(1, (int)Math.Round(sourceHeight * scale)));
    }
}
