using System.Text.Json;
using projectFrameCut.Render.RenderAPIBase.Project;
using projectFrameCut.Render.RenderAPIBase.VectorContent;

namespace projectFrameCut.Editing;

public readonly record struct VectorBounds(int X, int Y, int Width, int Height);

public interface IVectorEditingRuntime
{
    string SerializeComponents(IReadOnlyList<IVectorComponent> components);
    VectorBounds MeasureBounds(ClipDraftDTO clip, IReadOnlyList<IVectorComponent> components, int canvasWidth, int canvasHeight);
    IVectorComponent CreateVectorComponent(string pluginId, JsonElement element);
}

public static class VectorClipEditing
{
    public const string ComponentsKey = "VectorCanvas.Components";
    public const string ViewportKey = "VectorClip.Viewport";
    public const string CanvasWidthKey = "VectorClip.CanvasWidth";
    public const string CanvasHeightKey = "VectorClip.CanvasHeight";
    private const string RotationKey = "VectorClip.Rotation";

    public static void SetDefinition(ProjectJSONStructure project, ClipDraftDTO clip,
        IReadOnlyList<IVectorComponent> components, bool updateBounds, IVectorEditingRuntime runtime)
    {
        var data = clip.MetaData ??= new();
        data[ComponentsKey] = runtime.SerializeComponents(components);
        if (!updateBounds || components.Count == 0) return;

        int canvasWidth = Math.Max(1, (int)ReadNumber(CanvasWidthKey, project.RelativeWidth));
        int canvasHeight = Math.Max(1, (int)ReadNumber(CanvasHeightKey, project.RelativeHeight));
        int[]? viewport = ReadViewport(data.GetValueOrDefault(ViewportKey), clip.TargetWidth, clip.TargetHeight);
        float scaleX = viewport is null ? 1 : clip.TargetWidth / (float)Math.Max(1, viewport[2]);
        float scaleY = viewport is null ? 1 : clip.TargetHeight / (float)Math.Max(1, viewport[3]);
        var (x, y, width, height) = runtime.MeasureBounds(clip, components, canvasWidth, canvasHeight);
        float rotation = ReadNumber(RotationKey, 0);
        if (viewport is null)
        {
            clip.TargetX = x;
            clip.TargetY = y;
        }
        else
        {
            float dx = x + width / 2f - viewport[0] - viewport[2] / 2f;
            float dy = y + height / 2f - viewport[1] - viewport[3] / 2f;
            clip.TargetX += (int)Math.Round((dx * MathF.Cos(rotation) - dy * MathF.Sin(rotation) + (viewport[2] - width) / 2f) * scaleX);
            clip.TargetY += (int)Math.Round((dx * MathF.Sin(rotation) + dy * MathF.Cos(rotation) + (viewport[3] - height) / 2f) * scaleY);
        }
        clip.TargetWidth = Math.Max(1, (int)Math.Round(width * scaleX));
        clip.TargetHeight = Math.Max(1, (int)Math.Round(height * scaleY));
        data[ViewportKey] = new[] { x, y, width, height };
        data[CanvasWidthKey] = canvasWidth;
        data[CanvasHeightKey] = canvasHeight;

        float ReadNumber(string key, float fallback) =>
            float.TryParse(data.GetValueOrDefault(key)?.ToString(), System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out float result) && float.IsFinite(result) ? result : fallback;
    }

    private static int[]? ReadViewport(object? value, int width, int height)
    {
        if (value is null) return null;
        if (System.Text.Json.JsonSerializer.Deserialize<int[]>(System.Text.Json.JsonSerializer.Serialize(value)) is { Length: 4 } bounds)
            return [bounds[0], bounds[1], Math.Max(1, bounds[2]), Math.Max(1, bounds[3])];
        return [0, 0, Math.Max(1, width), Math.Max(1, height)];
    }
}
