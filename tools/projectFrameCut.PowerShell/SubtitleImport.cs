using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace projectFrameCut.PowerShell;

internal static partial class SubtitleImport
{
    [GeneratedRegex(@"^\s*(?<start>\d{1,2}:\d{2}:\d{2}[,.]\d{1,3})\s*-->\s*(?<end>\d{1,2}:\d{2}:\d{2}[,.]\d{1,3})", RegexOptions.Compiled)]
    private static partial Regex CueTimeRegex();

    [GeneratedRegex(@"^\s*Dialogue:\s*(?<rest>.*)$", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex AssDialogueRegex();

    [GeneratedRegex("<[^>]+>", RegexOptions.Compiled)]
    private static partial Regex AssTagRegex();

    internal static IEnumerable<JsonObject> Parse(string path, string? encodingName)
    {
        if (!File.Exists(path)) throw new FileNotFoundException("Subtitle file not found.", path);
        var encoding = ResolveEncoding(encodingName);
        var text = File.ReadAllText(path, encoding).TrimStart('\uFEFF');
        return Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".ass" or ".ssa" => ParseAss(text),
            _ => ParseSrt(text),
        };
    }

    private static Encoding ResolveEncoding(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return new UTF8Encoding(false);
        try { return Encoding.GetEncoding(name.Trim()); }
        catch (ArgumentException ex) { throw new ArgumentException($"Unsupported subtitle encoding '{name}'.", ex); }
    }

    private static List<JsonObject> ParseSrt(string text)
    {
        var result = new List<JsonObject>();
        text = text.Replace("\r\n", "\n").Replace('\r', '\n');
        foreach (var block in text.Split("\n\n", StringSplitOptions.RemoveEmptyEntries))
        {
            var lines = block.Split('\n').Select(line => line.TrimEnd()).ToArray();
            int timeIndex = Array.FindIndex(lines, line => CueTimeRegex().IsMatch(line));
            if (timeIndex < 0) continue;
            var match = CueTimeRegex().Match(lines[timeIndex]);
            long start = ParseTime(match.Groups["start"].Value);
            long end = ParseTime(match.Groups["end"].Value);
            var content = string.Join("\n", lines.Skip(timeIndex + 1).Select(line => line.Trim())).Trim();
            result.Add(NewCue(start, end, content));
        }
        return result;
    }

    private static List<JsonObject> ParseAss(string text)
    {
        var result = new List<JsonObject>();
        int formatIndex = -1;
        string[] fields = [];
        foreach (var raw in text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith("Format:", StringComparison.OrdinalIgnoreCase) && formatIndex < 0)
            {
                fields = line["Format:".Length..].Split(',').Select(field => field.Trim()).ToArray();
                formatIndex = Array.FindIndex(fields, field => field.Equals("Start", StringComparison.OrdinalIgnoreCase));
                continue;
            }
            var match = AssDialogueRegex().Match(line);
            if (!match.Success || fields.Length == 0) continue;
            var dialogue = match;
            var values = SplitAssFields(dialogue.Groups["rest"].Value, fields.Length);
            if (values.Count < fields.Length || formatIndex < 0) continue;
            var start = ParseAssTime(values[Index("Start")]);
            var end = ParseAssTime(values[Index("End")]);
            var content = AssTagRegex().Replace(values[Index("Text")], "").Replace("\\N", "\n").Replace("\\n", "\n").Trim();
            result.Add(NewCue(start, end, content));

            int Index(string name)
            {
                int index = Array.FindIndex(fields, field => field.Equals(name, StringComparison.OrdinalIgnoreCase));
                return index < 0 ? 0 : index;
            }
        }
        return result;
    }

    private static List<string> SplitAssFields(string value, int count)
    {
        var values = new List<string>();
        int start = 0;
        for (int i = 0; i < value.Length && values.Count < count - 1; i++)
        {
            if (value[i] != ',') continue;
            values.Add(value[start..i]);
            start = i + 1;
        }
        values.Add(value[start..]);
        return values;
    }

    private static JsonObject NewCue(long start, long end, string markdown) => new()
    {
        ["Id"] = Guid.NewGuid().ToString("D"),
        ["StartMilliseconds"] = start,
        ["EndMilliseconds"] = end,
        ["Markdown"] = markdown,
        ["SourceLine"] = 0,
    };

    private static long ParseAssTime(string text)
    {
        var parts = text.Trim().Split(':');
        if (parts.Length != 3) throw new FormatException($"Invalid ASS subtitle time '{text}'.");
        double seconds = double.Parse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture);
        return checked((long)Math.Round((int.Parse(parts[0], CultureInfo.InvariantCulture) * 3600
            + int.Parse(parts[1], CultureInfo.InvariantCulture) * 60 + seconds) * 1000, MidpointRounding.AwayFromZero));
    }

    internal static long ParseTime(string text)
    {
        text = text.Trim().Replace(',', '.');
        var parts = text.Split(':');
        if (parts.Length is < 1 or > 3) throw new FormatException($"Invalid subtitle time: {text}");
        double seconds = double.Parse(parts[^1], NumberStyles.Float, CultureInfo.InvariantCulture);
        if (parts.Length > 1) seconds += int.Parse(parts[^2], CultureInfo.InvariantCulture) * 60d;
        if (parts.Length == 3) seconds += int.Parse(parts[0], CultureInfo.InvariantCulture) * 3600d;
        return checked((long)Math.Round(seconds * 1000, MidpointRounding.AwayFromZero));
    }
}
