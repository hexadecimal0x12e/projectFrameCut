using Microsoft.Maui.Graphics;
using projectFrameCut.Render.Diagnostics;

namespace projectFrameCut.Controls;

internal static class RenderDiagChartPalette
{
    public static readonly Color[] Slices =
    [
        Color.FromArgb("#3B82F6"),
        Color.FromArgb("#10B981"),
        Color.FromArgb("#F59E0B"),
        Color.FromArgb("#EF4444"),
        Color.FromArgb("#8B5CF6"),
        Color.FromArgb("#06B6D4"),
        Color.FromArgb("#EC4899"),
        Color.FromArgb("#6B7280"),
    ];

    public static readonly Color RenderLine = Color.FromArgb("#3B82F6");
    public static readonly Color PrepareLine = Color.FromArgb("#F59E0B");
    public static readonly Color AverageLine = Color.FromArgb("#EF4444");
    public static readonly Color FpsLine = Color.FromArgb("#10B981");
    public static readonly Color WorkingSetLine = Color.FromArgb("#3B82F6");
    public static readonly Color GcHeapLine = Color.FromArgb("#F59E0B");
    public static readonly Color BufferedLine = Color.FromArgb("#8B5CF6");

    public static bool IsDark => Application.Current?.RequestedTheme == AppTheme.Dark;
    public static Color GridColor => IsDark ? Color.FromArgb("#3A3A3A") : Color.FromArgb("#E2E8F0");
    public static Color AxisColor => IsDark ? Color.FromArgb("#707070") : Color.FromArgb("#94A3B8");
    public static Color TextColor => IsDark ? Color.FromArgb("#E5E7EB") : Color.FromArgb("#334155");
    public static Color MutedTextColor => IsDark ? Color.FromArgb("#9CA3AF") : Color.FromArgb("#64748B");
}

internal sealed record ChartLineSeries(string Name, Color Color, IReadOnlyList<double> Values, bool Dashed = false);

internal sealed class FrameTimingChartDrawable : IDrawable
{
    private const int MaxBuckets = 1200;

    public IReadOnlyList<RenderDiagnosticFrame> Frames { get; set; } = [];
    public double AverageRenderMs { get; set; }
    public string EmptyText { get; set; } = string.Empty;

    public void Draw(ICanvas canvas, RectF dirtyRect)
    {
        float w = dirtyRect.Width;
        float h = dirtyRect.Height;
        if (w <= 40 || h <= 40) return;

        canvas.Antialias = true;
        if (Frames.Count == 0)
        {
            DrawEmpty(canvas, dirtyRect, EmptyText);
            return;
        }

        const float padLeft = 56f;
        const float padRight = 14f;
        const float padTop = 14f;
        const float padBottom = 26f;
        float plotW = w - padLeft - padRight;
        float plotH = h - padTop - padBottom;
        if (plotW <= 10 || plotH <= 10) return;

        int bucketCount = Math.Min(Frames.Count, Math.Min(MaxBuckets, Math.Max(60, (int)plotW)));
        var renderBuckets = BucketMax(Frames, f => f.RenderMs ?? 0, bucketCount);
        var prepareBuckets = BucketMax(Frames, f => f.PrepareMs ?? 0, bucketCount);

        double maxVal = Math.Max(AverageRenderMs, 1);
        for (int i = 0; i < bucketCount; i++)
        {
            if (renderBuckets[i] > maxVal) maxVal = renderBuckets[i];
            if (prepareBuckets[i] > maxVal) maxVal = prepareBuckets[i];
        }
        maxVal *= 1.1;

        DrawGridAndAxes(canvas, padLeft, padTop, plotW, plotH, maxVal,
            Frames[0].FrameIndex.ToString(), Frames[^1].FrameIndex.ToString(), "ms");

        DrawPolyline(canvas, prepareBuckets, padLeft, padTop, plotW, plotH, maxVal, RenderDiagChartPalette.PrepareLine, 1.5f);
        DrawPolyline(canvas, renderBuckets, padLeft, padTop, plotW, plotH, maxVal, RenderDiagChartPalette.RenderLine, 2f);

        if (AverageRenderMs > 0)
        {
            float avgY = (float)(padTop + plotH - (AverageRenderMs / maxVal) * plotH);
            canvas.SaveState();
            canvas.StrokeColor = RenderDiagChartPalette.AverageLine;
            canvas.StrokeSize = 1.5f;
            canvas.StrokeDashPattern = [6f, 4f];
            canvas.DrawLine(padLeft, avgY, padLeft + plotW, avgY);
            canvas.RestoreState();
        }
    }

    private static double[] BucketMax(IReadOnlyList<RenderDiagnosticFrame> frames, Func<RenderDiagnosticFrame, double> selector, int buckets)
    {
        var result = new double[buckets];
        int n = frames.Count;
        for (int b = 0; b < buckets; b++)
        {
            int start = (int)((long)b * n / buckets);
            int end = (int)((long)(b + 1) * n / buckets);
            if (end <= start) end = start + 1;
            double max = 0;
            for (int i = start; i < end && i < n; i++)
            {
                double v = selector(frames[i]);
                if (double.IsFinite(v) && v > max) max = v;
            }
            result[b] = max;
        }
        return result;
    }

    internal static void DrawGridAndAxes(ICanvas canvas, float left, float top, float width, float height, double maxVal,
        string xStartLabel, string xEndLabel, string unit)
    {
        canvas.FontSize = 10;
        const int yTicks = 4;
        for (int i = 0; i <= yTicks; i++)
        {
            float ratio = (float)i / yTicks;
            float y = top + height - ratio * height;
            canvas.StrokeColor = RenderDiagChartPalette.GridColor;
            canvas.StrokeSize = 1;
            canvas.DrawLine(left, y, left + width, y);

            double val = maxVal * ratio;
            string label = FormatAxisValue(val);
            canvas.FontColor = RenderDiagChartPalette.MutedTextColor;
            canvas.DrawString(label, 2, y - 7, left - 6, 14, HorizontalAlignment.Right, VerticalAlignment.Center);
        }

        canvas.StrokeColor = RenderDiagChartPalette.AxisColor;
        canvas.StrokeSize = 1.2f;
        canvas.DrawLine(left, top, left, top + height);
        canvas.DrawLine(left, top + height, left + width, top + height);

        canvas.FontColor = RenderDiagChartPalette.MutedTextColor;
        canvas.DrawString(unit, 2, top - 12, left - 6, 12, HorizontalAlignment.Right, VerticalAlignment.Center);
        canvas.DrawString(xStartLabel, left, top + height + 4, 80, 16, HorizontalAlignment.Left, VerticalAlignment.Center);
        canvas.DrawString(xEndLabel, left + width - 80, top + height + 4, 80, 16, HorizontalAlignment.Right, VerticalAlignment.Center);
    }

    internal static void DrawPolyline(ICanvas canvas, IReadOnlyList<double> values, float left, float top, float width, float height,
        double maxVal, Color color, float strokeSize, bool dashed = false)
    {
        if (values.Count == 0 || maxVal <= 0) return;
        var path = new PathF();
        float stepX = values.Count > 1 ? width / (values.Count - 1) : 0;
        for (int i = 0; i < values.Count; i++)
        {
            double v = double.IsFinite(values[i]) ? Math.Clamp(values[i], 0, maxVal) : 0;
            float x = left + (values.Count == 1 ? width / 2f : i * stepX);
            float y = (float)(top + height - (v / maxVal) * height);
            if (i == 0) path.MoveTo(x, y);
            else path.LineTo(x, y);
        }

        canvas.SaveState();
        canvas.StrokeColor = color;
        canvas.StrokeSize = strokeSize;
        canvas.StrokeLineJoin = LineJoin.Round;
        if (dashed) canvas.StrokeDashPattern = [5f, 3f];
        if (values.Count == 1)
        {
            canvas.FillColor = color;
            float y = (float)(top + height - (Math.Clamp(values[0], 0, maxVal) / maxVal) * height);
            canvas.FillCircle(left + width / 2f, y, 3f);
        }
        else
        {
            canvas.DrawPath(path);
        }
        canvas.RestoreState();
    }

    internal static void DrawEmpty(ICanvas canvas, RectF rect, string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        canvas.FontColor = RenderDiagChartPalette.MutedTextColor;
        canvas.FontSize = 12;
        canvas.DrawString(text, rect.X, rect.Y, rect.Width, rect.Height, HorizontalAlignment.Center, VerticalAlignment.Center);
    }

    private static string FormatAxisValue(double value)
    {
        if (value >= 1000) return $"{value:F0}";
        if (value >= 100) return $"{value:F0}";
        if (value >= 10) return $"{value:F1}";
        return $"{value:F2}";
    }
}

internal sealed class StageShareDrawable : IDrawable
{
    public IReadOnlyList<RenderDiagnosticStageCategory> Categories { get; set; } = [];
    public string EmptyText { get; set; } = string.Empty;

    public void Draw(ICanvas canvas, RectF dirtyRect)
    {
        canvas.Antialias = true;
        var positive = Categories.Where(c => c.TotalSelfMs > 0).OrderByDescending(c => c.TotalSelfMs).ToList();
        double total = positive.Sum(c => c.TotalSelfMs);
        if (positive.Count == 0 || total <= 0)
        {
            FrameTimingChartDrawable.DrawEmpty(canvas, dirtyRect, EmptyText);
            return;
        }

        var slices = new List<(double Value, Color Color)>();
        const int topN = 5;
        for (int i = 0; i < Math.Min(topN, positive.Count); i++)
            slices.Add((positive[i].TotalSelfMs, RenderDiagChartPalette.Slices[i % RenderDiagChartPalette.Slices.Length]));
        if (positive.Count > topN)
        {
            double other = positive.Skip(topN).Sum(c => c.TotalSelfMs);
            if (other > 0) slices.Add((other, RenderDiagChartPalette.Slices[^1]));
        }

        float size = Math.Max(40f, Math.Min(dirtyRect.Width, dirtyRect.Height) - 24f);
        float cx = dirtyRect.X + dirtyRect.Width / 2f;
        float cy = dirtyRect.Y + dirtyRect.Height / 2f;
        float stroke = Math.Clamp(size * 0.22f, 12f, 34f);
        float radius = (size - stroke) / 2f;
        float left = cx - radius;
        float top = cy - radius;
        float diameter = radius * 2f;

        canvas.StrokeSize = stroke;
        canvas.StrokeLineCap = LineCap.Butt;

        if (slices.Count == 1)
        {
            canvas.StrokeColor = slices[0].Color;
            canvas.DrawEllipse(left, top, diameter, diameter);
        }
        else
        {
            float startAngle = -90f;
            foreach (var (value, color) in slices)
            {
                float sweep = (float)(360.0 * value / total);
                if (sweep <= 0.1f) continue;
                canvas.StrokeColor = color;
                canvas.DrawArc(left, top, diameter, diameter, startAngle, startAngle + sweep, clockwise: false, closed: false);
                startAngle += sweep;
            }
        }

        string centerText = total >= 1000 ? $"{total / 1000.0:F2}s" : $"{total:F0}ms";
        canvas.FontColor = RenderDiagChartPalette.TextColor;
        canvas.FontSize = 14;
        canvas.DrawString(centerText, cx - radius, cy - 12, diameter, 24, HorizontalAlignment.Center, VerticalAlignment.Center);
    }
}

internal sealed class StageRankingDrawable : IDrawable
{
    public IReadOnlyList<RenderDiagnosticStageCategory> Categories { get; set; } = [];
    public string EmptyText { get; set; } = string.Empty;

    public void Draw(ICanvas canvas, RectF dirtyRect)
    {
        canvas.Antialias = true;
        var top = Categories.Where(c => c.TotalSelfMs > 0).OrderByDescending(c => c.TotalSelfMs).Take(8).ToList();
        if (top.Count == 0)
        {
            FrameTimingChartDrawable.DrawEmpty(canvas, dirtyRect, EmptyText);
            return;
        }

        double maxVal = Math.Max(top[0].TotalSelfMs, 0.001);
        float w = dirtyRect.Width;
        float h = dirtyRect.Height;
        float labelW = Math.Min(150f, w * 0.36f);
        float valueW = 90f;
        float barAreaW = Math.Max(40f, w - labelW - valueW - 18f);
        float rowH = Math.Min(30f, (h - 12f) / top.Count);
        float topOffset = (h - rowH * top.Count) / 2f;

        canvas.FontSize = 11;
        for (int i = 0; i < top.Count; i++)
        {
            var cat = top[i];
            float y = topOffset + i * rowH;
            float barH = Math.Max(8f, rowH * 0.56f);
            float barY = y + (rowH - barH) / 2f;
            float barW = (float)Math.Max(2, (cat.TotalSelfMs / maxVal) * barAreaW);

            canvas.FontColor = RenderDiagChartPalette.TextColor;
            canvas.DrawString(Truncate(cat.Category, 20), 4, y, labelW - 8, rowH, HorizontalAlignment.Right, VerticalAlignment.Center);

            canvas.FillColor = RenderDiagChartPalette.GridColor;
            canvas.FillRoundedRectangle(labelW, barY, barAreaW, barH, 3f);

            canvas.FillColor = RenderDiagChartPalette.Slices[i % RenderDiagChartPalette.Slices.Length];
            canvas.FillRoundedRectangle(labelW, barY, barW, barH, 3f);

            string valueText = cat.TotalSelfMs >= 1000
                ? $"{cat.TotalSelfMs / 1000.0:F2}s"
                : $"{cat.TotalSelfMs:F1}ms";
            canvas.FontColor = RenderDiagChartPalette.MutedTextColor;
            canvas.DrawString(valueText, labelW + barAreaW + 6, y, valueW, rowH, HorizontalAlignment.Left, VerticalAlignment.Center);
        }
    }

    private static string Truncate(string s, int max)
        => string.IsNullOrEmpty(s) || s.Length <= max ? s : s[..(max - 1)] + "…";
}

internal sealed class LineSeriesChartDrawable : IDrawable
{
    private const int MaxBuckets = 1200;

    public IReadOnlyList<ChartLineSeries> Series { get; set; } = [];
    public string XStartLabel { get; set; } = "0s";
    public string XEndLabel { get; set; } = "";
    public string Unit { get; set; } = "";
    public string EmptyText { get; set; } = string.Empty;

    public void Draw(ICanvas canvas, RectF dirtyRect)
    {
        float w = dirtyRect.Width;
        float h = dirtyRect.Height;
        if (w <= 40 || h <= 40) return;

        canvas.Antialias = true;
        int maxLen = Series.Count == 0 ? 0 : Series.Max(s => s.Values.Count);
        if (maxLen == 0)
        {
            FrameTimingChartDrawable.DrawEmpty(canvas, dirtyRect, EmptyText);
            return;
        }

        const float padLeft = 56f;
        const float padRight = 14f;
        const float padTop = 14f;
        const float padBottom = 26f;
        float plotW = w - padLeft - padRight;
        float plotH = h - padTop - padBottom;
        if (plotW <= 10 || plotH <= 10) return;

        double maxVal = 1;
        foreach (var s in Series)
        {
            foreach (var v in s.Values)
            {
                if (double.IsFinite(v) && v > maxVal) maxVal = v;
            }
        }
        maxVal *= 1.1;

        FrameTimingChartDrawable.DrawGridAndAxes(canvas, padLeft, padTop, plotW, plotH, maxVal, XStartLabel, XEndLabel, Unit);

        int bucketLimit = Math.Min(MaxBuckets, Math.Max(60, (int)plotW));
        foreach (var s in Series)
        {
            if (s.Values.Count == 0) continue;
            var pts = s.Values.Count > bucketLimit ? DownsampleMax(s.Values, bucketLimit) : s.Values;
            FrameTimingChartDrawable.DrawPolyline(canvas, pts, padLeft, padTop, plotW, plotH, maxVal, s.Color, 2f, s.Dashed);
        }
    }

    private static double[] DownsampleMax(IReadOnlyList<double> values, int buckets)
    {
        var result = new double[buckets];
        int n = values.Count;
        for (int b = 0; b < buckets; b++)
        {
            int start = (int)((long)b * n / buckets);
            int end = (int)((long)(b + 1) * n / buckets);
            if (end <= start) end = start + 1;
            double max = 0;
            for (int i = start; i < end && i < n; i++)
            {
                double v = values[i];
                if (double.IsFinite(v) && v > max) max = v;
            }
            result[b] = max;
        }
        return result;
    }
}
