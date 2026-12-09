using projectFrameCut.Drawing.Vector;
using projectFrameCut.Drawing.Vector.ImportExport;
using projectFrameCut.Render.RenderAPIBase.VectorContent;
using projectFrameCut.Render.VectorContent.Components;
using projectFrameCut.Shared;
using Point = projectFrameCut.Drawing.Vector.Point;

namespace projectFrameCut.Render.VectorContent;

/// <summary>
/// Converts the SVG importer's evaluated elements into serializable vector components. This is the
/// render-process counterpart of the app's interactive vector importer and deliberately uses the
/// plain component models so it can run in editing/render workers without the MAUI application layer.
/// </summary>
public static class SvgComponentImporter
{
    public static IReadOnlyList<IVectorComponent> Import(string path)
    {
        if (!File.Exists(path)) throw new FileNotFoundException("Vector file not found.", path);
        if (!Path.GetExtension(path).Equals(".svg", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Expected an .svg vector file.", nameof(path));

        var document = SVGToVectorElement.ImportFromFile(path);
        var components = new List<IVectorComponent>();
        foreach (var element in document.Elements)
        {
            foreach (var segment in element.Draw())
            {
                var component = Convert(element, segment, components.Count)
                    ?? new EvaluatedVectorComponent([element]) { Name = Path.GetFileNameWithoutExtension(path) };
                components.Add(component);
            }
        }
        if (components.Count == 0) throw new InvalidDataException("The SVG file contains no drawable elements.");
        RegenerateIds(components);
        if (components.Count == 1) return components;
        var group = new ComponentGroup { Name = Path.GetFileNameWithoutExtension(path), IsImportedGroup = true };
        group.SetChildren(components);
        return [group];
    }

    private static IVectorComponent? Convert(VectorCanvasElement element, VectorSegment segment, int index)
    {
        var parameters = VisualProperties(segment);
        string typeName;
        switch (segment)
        {
            case RoundedRectangleVectorSegment rr:
                typeName = "RoundedRectangle";
                parameters["RelativeX"] = element.RelativeX + rr.X;
                parameters["RelativeY"] = element.RelativeY + rr.Y;
                parameters["Width"] = rr.Width;
                parameters["Height"] = rr.Height;
                parameters["CornerRadius"] = rr.CornerRadius;
                break;
            case RectangleVectorSegment r:
                typeName = "Rectangle";
                parameters["RelativeX"] = element.RelativeX + r.X;
                parameters["RelativeY"] = element.RelativeY + r.Y;
                parameters["Width"] = r.Width;
                parameters["Height"] = r.Height;
                break;
            case EllipseVectorSegment e:
                typeName = "Ellipse";
                parameters["RelativeX"] = element.RelativeX + e.X;
                parameters["RelativeY"] = element.RelativeY + e.Y;
                parameters["RadiusX"] = e.RadiusX;
                parameters["RadiusY"] = e.RadiusY;
                break;
            case StraightLineVectorSegment l:
            {
                typeName = "Line";
                float cx = (l.X1 + l.X2) / 2f, cy = (l.Y1 + l.Y2) / 2f;
                parameters["RelativeX"] = element.RelativeX + cx;
                parameters["RelativeY"] = element.RelativeY + cy;
                parameters["X1"] = l.X1 - cx;
                parameters["Y1"] = l.Y1 - cy;
                parameters["X2"] = l.X2 - cx;
                parameters["Y2"] = l.Y2 - cy;
                break;
            }
            case CubicBezierVectorSegment b:
            {
                typeName = "CubicBezier";
                float cx = (b.X1 + b.X2 + b.X3 + b.X4) / 4f, cy = (b.Y1 + b.Y2 + b.Y3 + b.Y4) / 4f;
                parameters["RelativeX"] = element.RelativeX + cx;
                parameters["RelativeY"] = element.RelativeY + cy;
                parameters["X1"] = b.X1 - cx;
                parameters["Y1"] = b.Y1 - cy;
                parameters["X2"] = b.X2 - cx;
                parameters["Y2"] = b.Y2 - cy;
                parameters["X3"] = b.X3 - cx;
                parameters["Y3"] = b.Y3 - cy;
                parameters["X4"] = b.X4 - cx;
                parameters["Y4"] = b.Y4 - cy;
                break;
            }
            case QuadraticBezierVectorSegment q:
            {
                typeName = "QuadraticBezier";
                float cx = (q.X1 + q.X2 + q.X3) / 3f, cy = (q.Y1 + q.Y2 + q.Y3) / 3f;
                parameters["RelativeX"] = element.RelativeX + cx;
                parameters["RelativeY"] = element.RelativeY + cy;
                parameters["X1"] = q.X1 - cx;
                parameters["Y1"] = q.Y1 - cy;
                parameters["X2"] = q.X2 - cx;
                parameters["Y2"] = q.Y2 - cy;
                parameters["X3"] = q.X3 - cx;
                parameters["Y3"] = q.Y3 - cy;
                break;
            }
            case ArcVectorSegment a:
                typeName = "Arc";
                parameters["RelativeX"] = element.RelativeX + a.X;
                parameters["RelativeY"] = element.RelativeY + a.Y;
                parameters["CenterX"] = 0f;
                parameters["CenterY"] = 0f;
                parameters["RadiusX"] = a.RadiusX;
                parameters["RadiusY"] = a.RadiusY;
                parameters["StartAngle"] = a.StartAngle;
                parameters["SweepAngle"] = a.SweepAngle;
                break;
            case PolygonVectorSegment p:
            {
                typeName = "Polygon";
                var points = p.Points;
                float cx = 0f, cy = 0f;
                if (points is { Length: > 0 })
                {
                    foreach (var point in points) { cx += point.X; cy += point.Y; }
                    cx /= points.Length; cy /= points.Length;
                }
                parameters["RelativeX"] = element.RelativeX + cx;
                parameters["RelativeY"] = element.RelativeY + cy;
                parameters["Points"] = points.Select(point => new Point(point.X - cx, point.Y - cy)).ToList();
                break;
            }
            case PolylineVectorSegment pl:
            {
                typeName = "Polyline";
                var points = pl.Points;
                float cx = 0f, cy = 0f;
                if (points is { Length: > 0 })
                {
                    foreach (var point in points) { cx += point.X; cy += point.Y; }
                    cx /= points.Length; cy /= points.Length;
                }
                parameters["RelativeX"] = element.RelativeX + cx;
                parameters["RelativeY"] = element.RelativeY + cy;
                parameters["Points"] = points.Select(point => new Point(point.X - cx, point.Y - cy)).ToList();
                break;
            }
            default:
                Logger.Log(null, $"Unknown SVG segment type '{segment.GetType().Name}'.");
                return null;
        }
        parameters["Rotation"] = element.Rotation;
        parameters["LayerIndex"] = element.LayerIndex;
        var component = Create(typeName);
        component.Parameters.Clear();
        foreach (var (key, value) in parameters) component.Parameters[key] = value;
        component.Name = $"{typeName} {index + 1}";
        component.Index = index;
        return component;
    }

    private static IVectorComponent Create(string typeName) => typeName switch
    {
        "Rectangle" => new RectangleComponent(),
        "RoundedRectangle" => new RoundedRectangleComponent(),
        "Ellipse" => new EllipseComponent(),
        "Line" => new LineComponent(),
        "CubicBezier" => new CubicBezierComponent(),
        "QuadraticBezier" => new QuadraticBezierComponent(),
        "Arc" => new ArcComponent(),
        "Polygon" => new PolygonComponent(),
        "Polyline" => new PolylineComponent(),
        _ => new EvaluatedVectorComponent([]),
    };

    private static Dictionary<string, object> VisualProperties(VectorSegment segment) => new()
    {
        ["StrokeR"] = (float)segment.StrokeR,
        ["StrokeG"] = (float)segment.StrokeG,
        ["StrokeB"] = (float)segment.StrokeB,
        ["StrokeA"] = (float)segment.StrokeA,
        ["FillR"] = (float)segment.FillR,
        ["FillG"] = (float)segment.FillG,
        ["FillB"] = (float)segment.FillB,
        ["FillA"] = (float)segment.FillA,
        ["Thickness"] = segment.Thickness,
    };

    private static void RegenerateIds(IEnumerable<IVectorComponent> components)
    {
        foreach (var component in components)
        {
            component.Id = Guid.NewGuid();
            if (component is ComponentGroup group)
            {
                RegenerateIds(group.Children);
                group.SetChildren(group.Children);
            }
        }
    }
}
