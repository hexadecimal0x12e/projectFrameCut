using projectFrameCut.Drawing.Vector;

namespace projectFrameCut.Render.VectorContent;

internal static class VectorComponentOpacity
{
    public static void Apply(VectorCanvasElement element, float opacity)
    {
        if (Math.Abs(opacity - 1f) < 0.0001f) return;

        if (element is ShapeCanvasElement shape)
            shape.TransformSegments(s => Scale(s, opacity));
        else if (element is VectorViewportElement viewport)
            viewport.TransformSegments(s => Scale(s, opacity));
    }

    private static VectorSegment Scale(VectorSegment segment, float opacity)
    {
        opacity = Math.Clamp(opacity, 0f, 1f);
        return segment switch
        {
            GradientPolygonVectorSegment gradient => gradient with
            {
                StrokeA = (float16)((float)gradient.StrokeA * opacity),
                FillA = (float16)((float)gradient.FillA * opacity),
                Opacity = (float16)((float)gradient.Opacity * opacity)
            },
            _ => segment with
            {
                StrokeA = (float16)((float)segment.StrokeA * opacity),
                FillA = (float16)((float)segment.FillA * opacity)
            }
        };
    }
}
