using System.Text.Json.Nodes;
using projectFrameCut.Editing;
using projectFrameCut.Render.Contracts;

namespace projectFrameCut.PowerShell;

internal sealed partial class ProjectSession
{
    private List<ProjectAnnotation> ReadAnnotations()
    {
        var properties = ProjectDocument.GetObject(Document.Project, "Properties");
        return ProjectAnnotations.ReadJson(ProjectDocument.GetString(properties, ProjectAnnotations.PropertyKey));
    }

    private void WriteAnnotations(List<ProjectAnnotation> annotations)
    {
        var json = ProjectAnnotations.Serialize(annotations);
        if (_connection.Batch is not null)
        {
            var properties = ProjectDocument.GetObject(Document.Project, "Properties")
                ?? (JsonObject)(Document.Project["Properties"] = new JsonObject());
            properties[ProjectAnnotations.PropertyKey] = json;
            UpdateProjectSettingsSnapshot();
            Commit();
            return;
        }
        TryServerEdit(ProjectEditKind.SetSettings, new JsonObject { [ProjectAnnotations.PropertyKey] = json });
    }

    private IEnumerable<string?> ClipColors()
    {
        foreach (var clip in Document.AllClips())
        {
            yield return ProjectDocument.GetString(clip, "ClipColor");
            yield return ProjectDocument.GetString(ProjectDocument.GetObject(clip, "MetaData"), "ClipColor");
        }
    }

    private void RemapAnnotations(IReadOnlyDictionary<int, int> map)
    {
        var annotations = ReadAnnotations();
        bool changed = false;
        for (int i = annotations.Count - 1; i >= 0; i--)
        {
            if (map.ContainsKey(annotations[i].TrackId)) continue;
            annotations.RemoveAt(i);
            changed = true;
        }
        foreach (var annotation in annotations)
        {
            if (map[annotation.TrackId] == annotation.TrackId) continue;
            annotation.TrackId = map[annotation.TrackId];
            changed = true;
        }
        if (!changed) return;
        var properties = ProjectDocument.GetObject(Document.Project, "Properties")
            ?? (JsonObject)(Document.Project["Properties"] = new JsonObject());
        properties[ProjectAnnotations.PropertyKey] = ProjectAnnotations.Serialize(annotations);
        UpdateProjectSettingsSnapshot();
    }

    private object GetAnnotations()
    {
        IEnumerable<ProjectAnnotation> annotations = ReadAnnotations();
        if (GNull("Id") is Guid id) annotations = annotations.Where(annotation => annotation.Id == id);
        if (Has("Frame"))
        {
            uint frame = U("Frame");
            annotations = annotations.Where(annotation => annotation.Frame == frame);
        }
        if (Has("TrackId"))
        {
            int trackId = I("TrackId");
            annotations = annotations.Where(annotation => annotation.TrackId == trackId);
        }
        return annotations.Select(AnnotationSnapshot).ToArray();
    }

    private object AddAnnotation()
    {
        var text = ReqS("Text").Trim();
        if (text.Length == 0) throw new ArgumentException("Text cannot be empty.");
        string color;
        if (Has("Color"))
        {
            if (!ProjectAnnotations.TryNormalizeColor(S("Color"), out color))
                throw new ArgumentException("Color must be a hex color such as #FFCC3300.");
        }
        else
        {
            var existing = ReadAnnotations();
            color = ProjectAnnotations.PickColor(existing.Select(annotation => annotation.Color).Concat(ClipColors()));
        }

        var annotations = ReadAnnotations();
        int trackId = I("TrackId");
        RequireTrack(trackId);
        var annotation = new ProjectAnnotation
        {
            Id = Guid.NewGuid(),
            TrackId = trackId,
            Frame = U("Frame"),
            Text = text,
            Color = color,
        };
        annotations.Add(annotation);
        WriteAnnotations(annotations);
        return AnnotationSnapshot(annotation);
    }

    private object SetAnnotation()
    {
        var annotations = ReadAnnotations();
        var annotation = annotations.FirstOrDefault(item => item.Id == G("Id"))
            ?? throw new KeyNotFoundException("Annotation not found.");
        if (Has("Text"))
        {
            var text = S("Text")?.Trim() ?? "";
            if (text.Length == 0) throw new ArgumentException("Text cannot be empty.");
            annotation.Text = text;
        }
        if (Has("Frame")) annotation.Frame = U("Frame");
        if (Has("TrackId"))
        {
            int trackId = I("TrackId");
            RequireTrack(trackId);
            annotation.TrackId = trackId;
        }
        if (Has("Color"))
        {
            if (!ProjectAnnotations.TryNormalizeColor(S("Color"), out var color))
                throw new ArgumentException("Color must be a hex color such as #FFCC3300.");
            annotation.Color = color;
        }
        WriteAnnotations(annotations);
        return AnnotationSnapshot(annotation);
    }

    private object? RemoveAnnotation()
    {
        var annotations = ReadAnnotations();
        if (annotations.RemoveAll(annotation => annotation.Id == G("Id")) == 0)
            throw new KeyNotFoundException("Annotation not found.");
        WriteAnnotations(annotations);
        return null;
    }

    private static object AnnotationSnapshot(ProjectAnnotation annotation)
        => new { annotation.Id, annotation.TrackId, annotation.Frame, annotation.Text, annotation.Color };
}
