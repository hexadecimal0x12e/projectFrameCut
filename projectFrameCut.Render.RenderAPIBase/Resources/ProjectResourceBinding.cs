using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace projectFrameCut.Render.RenderAPIBase.Resources;

/// <summary>
/// Serialized reference binding a virtual source instance to a resource record in the editing resource library.
/// </summary>
public sealed class ProjectResourceBinding
{
    public string Scope { get; set; } = "global";
    public Guid ResourceId { get; set; }
    public string Kind { get; set; } = "";
    public string Name { get; set; } = "";
    public string ContentHash { get; set; } = "";

    [JsonIgnore]
    public bool IsValid => ResourceId != Guid.Empty && !string.IsNullOrWhiteSpace(Scope);

    public static ProjectResourceBinding FromRecord(string scope, ProjectResourceRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        return new()
        {
            Scope = scope,
            ResourceId = record.Id,
            Kind = record.Kind,
            Name = record.Name,
            ContentHash = record.ContentHash
        };
    }

    public static bool TryParse(object? raw, [NotNullWhen(true)] out ProjectResourceBinding? binding)
    {
        binding = null;
        if (raw is null) return false;
        try
        {
            var candidate = raw switch
            {
                ProjectResourceBinding direct => direct,
                JsonElement element when element.ValueKind == JsonValueKind.Object =>
                    element.Deserialize<ProjectResourceBinding>(ProjectResourceJson.Options),
                string json when !string.IsNullOrWhiteSpace(json) =>
                    JsonSerializer.Deserialize<ProjectResourceBinding>(json, ProjectResourceJson.Options),
                _ => null
            };
            if (candidate is { IsValid: true })
            {
                binding = candidate;
                return true;
            }
        }
        catch (JsonException)
        {
            return false;
        }
        return false;
    }
}
