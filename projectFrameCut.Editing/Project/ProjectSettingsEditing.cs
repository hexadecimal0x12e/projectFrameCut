using System.Globalization;
using System.Text.Json;
using projectFrameCut.Render.Contracts;
using projectFrameCut.Render.RenderAPIBase.Project;

namespace projectFrameCut.Editing;

public static class ProjectSettingsEditing
{
    public static object Describe(ProjectJSONStructure project)
    {
        uint Number(string key, uint fallback) => uint.TryParse(project.Properties.GetValueOrDefault(key),
            NumberStyles.Integer, CultureInfo.InvariantCulture, out uint n) ? n : fallback;
        bool Flag(string key) => bool.TryParse(project.Properties.GetValueOrDefault(key), out bool b) && b;
        return new
        {
            FrameRate = project.TargetFrameRate, WidthPixels = project.RelativeWidth, HeightPixels = project.RelativeHeight,
            EnableHDR = Flag("EnableHDR"), HdrMaximumBrightness = Number("HdrMaximumBrightness", 1000),
            SdrClipBrightness = Number("SdrClipBrightness", Number("sdrClipBrightness", 203)),
            CoverFilePath = project.ThumbPath, WriteCoverAsFirstFrame = Flag("WriteCoverAsFirstFrame"), project.UserDefinedProperties,
        };
    }

    public static void Apply(ProjectJSONStructure project, string root, JsonElement patch,
        Action<uint>? validateFrameRate = null, IDictionary<string, string>? pendingFiles = null)
    {
        var settings = ProjectSettingsSnapshot.Capture(project);
        var properties = new Dictionary<string, string>(project.Properties);
        var userDefinedProperties = new Dictionary<string, string>(project.UserDefinedProperties);
        if (patch.TryGetProperty("FrameRate", out var value))
        {
            settings.FrameRate = value.GetUInt32();
            if (settings.FrameRate == 0 || settings.FrameRate > int.MaxValue) throw new ArgumentException("Invalid project frame rate.");
            validateFrameRate?.Invoke(settings.FrameRate);
        }
        if (patch.TryGetProperty("WidthPixels", out value)) settings.Width = value.GetInt32();
        if (patch.TryGetProperty("HeightPixels", out value)) settings.Height = value.GetInt32();
        if (settings.Width <= 0 || settings.Height <= 0) throw new ArgumentException("Invalid project resolution.");

        bool clearCover = patch.TryGetProperty("ClearCover", out value) && value.GetBoolean();
        bool copyCover = patch.TryGetProperty("CoverFilePath", out value);
        if (clearCover && copyCover) throw new ArgumentException("Choose CoverFilePath or ClearCover.");
        if (copyCover) settings.CoverPath = value.GetString();
        if (clearCover) settings.CoverPath = null;
        string? coverSource = settings.CoverPath;
        if (coverSource is not null && pendingFiles?.TryGetValue(coverSource, out var pendingSource) == true)
            coverSource = pendingSource;
        if (copyCover && !File.Exists(coverSource)) throw new FileNotFoundException("Project cover not found.", coverSource);

        foreach (string key in new[] { "EnableHDR", "WriteCoverAsFirstFrame" })
            if (patch.TryGetProperty(key, out value)) properties[key] = value.GetBoolean().ToString();
        foreach (string key in new[] { "HdrMaximumBrightness", "SdrClipBrightness" })
        {
            if (!patch.TryGetProperty(key, out value)) continue;
            uint brightness = value.GetUInt32();
            if (brightness > int.MaxValue || key == "HdrMaximumBrightness" && brightness == 0)
                throw new ArgumentException($"Invalid {key}.");
            properties[key] = brightness.ToString(CultureInfo.InvariantCulture);
        }
        if (patch.TryGetProperty("WriteCoverAsFirstFrame", out value) && value.GetBoolean() && !File.Exists(coverSource))
            throw new ArgumentException("Writing a cover as the first frame requires a cover file.");
        if (clearCover) properties["WriteCoverAsFirstFrame"] = bool.FalseString;
        if (patch.TryGetProperty(ProjectAnnotations.PropertyKey, out value))
        {
            if (value.ValueKind == JsonValueKind.Null) properties.Remove(ProjectAnnotations.PropertyKey);
            else if (value.ValueKind == JsonValueKind.String)
            {
                var json = value.GetString();
                if (string.IsNullOrWhiteSpace(json)) properties.Remove(ProjectAnnotations.PropertyKey);
                else properties[ProjectAnnotations.PropertyKey] = ProjectAnnotations.Serialize(ProjectAnnotations.ReadJson(json));
            }
            else throw new ArgumentException("Annotations must be a JSON string.");
        }
        if (patch.TryGetProperty("UserDefinedProperties", out value))
            foreach (var item in value.EnumerateObject())
            {
                ArgumentException.ThrowIfNullOrWhiteSpace(item.Name);
                if (item.Value.ValueKind == JsonValueKind.Null) userDefinedProperties.Remove(item.Name);
                else userDefinedProperties[item.Name] = item.Value.ToString();
            }
        if (copyCover)
        {
            string directory = Path.Combine(root, "assets", "covers");
            string destination = Path.Combine(directory, Guid.NewGuid().ToString("N") + Path.GetExtension(coverSource));
            if (pendingFiles is null)
            {
                Directory.CreateDirectory(directory);
                File.Copy(coverSource!, destination);
            }
            else pendingFiles.Add(destination, coverSource!);
            settings.CoverPath = destination;
        }
        settings.ApplyTo(project);
        project.Properties = properties;
        project.UserDefinedProperties = userDefinedProperties;
    }
}
