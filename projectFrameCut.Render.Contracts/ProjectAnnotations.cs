using System.Text.Json;

namespace projectFrameCut.Render.Contracts;

/// <summary>A user-defined marker placed at a timeline frame.</summary>
public sealed class ProjectAnnotation
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public int TrackId { get; set; }
    public uint Frame { get; set; }
    public string Text { get; set; } = "";
    public string Color { get; set; } = "#FFFF6B6B";
}

public static class ProjectAnnotations
{
    public const string PropertyKey = "Annotations";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = false,
    };

    private static readonly string[] Palette =
    [
        "#FFE53935", "#FFD81B60", "#FF8E24AA", "#FF3949AB",
        "#FF1E88E5", "#FF00897B", "#FF43A047", "#FFFB8C00",
        "#FF6D4C41", "#FF546E7A", "#FFF4511E", "#FF00ACC1",
    ];

    public static List<ProjectAnnotation> ReadJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try
        {
            var list = JsonSerializer.Deserialize<List<ProjectAnnotation>>(json, JsonOptions) ?? [];
            return list.Where(annotation => annotation is not null).ToList();
        }
        catch (JsonException)
        {
            return [];
        }
    }

    public static string Serialize(IEnumerable<ProjectAnnotation> annotations)
        => JsonSerializer.Serialize(annotations, JsonOptions);

    /// <summary>Remaps annotation track IDs and drops annotations whose track no longer exists.</summary>
    public static bool RemapTracks(IDictionary<string, string> properties, IReadOnlyDictionary<int, int> map)
    {
        if (!properties.TryGetValue(PropertyKey, out var json) || string.IsNullOrWhiteSpace(json)) return false;
        var annotations = ReadJson(json);
        bool changed = false;
        for (int i = annotations.Count - 1; i >= 0; i--)
        {
            if (map.ContainsKey(annotations[i].TrackId)) continue;
            annotations.RemoveAt(i);
            changed = true;
        }
        foreach (var annotation in annotations)
        {
            int mapped = map[annotation.TrackId];
            if (mapped == annotation.TrackId) continue;
            annotation.TrackId = mapped;
            changed = true;
        }
        if (changed) properties[PropertyKey] = Serialize(annotations);
        return changed;
    }

    /// <summary>Normalizes a hex color to <c>#AARRGGBB</c>.</summary>
    public static bool TryNormalizeColor(string? value, out string normalized)
    {
        normalized = "";
        if (string.IsNullOrWhiteSpace(value)) return false;
        var text = value.Trim();
        if (text.StartsWith('#')) text = text[1..];
        if (text.Length == 3) text = string.Concat(text.Select(c => new string(c, 2)));
        if (text.Length == 6) text = "FF" + text;
        if (text.Length != 8 || !text.All(Uri.IsHexDigit)) return false;
        normalized = "#" + text.ToUpperInvariant();
        return true;
    }

    /// <summary>Picks a random annotation color that is not one of the colors to avoid.</summary>
    public static string PickColor(IEnumerable<string?> avoidColors, Random? random = null)
    {
        random ??= Random.Shared;
        var avoid = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var color in avoidColors)
            if (TryNormalizeColor(color, out var normalized)) avoid.Add(normalized);

        var available = Palette.Where(color => !avoid.Contains(color)).ToArray();
        if (available.Length > 0) return available[random.Next(available.Length)];

        while (true)
        {
            var color = $"#FF{random.Next(256):X2}{random.Next(256):X2}{random.Next(256):X2}";
            if (!avoid.Contains(color)) return color;
        }
    }
}
