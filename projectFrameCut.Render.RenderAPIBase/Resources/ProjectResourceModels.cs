using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace projectFrameCut.Render.RenderAPIBase.Resources;

public static class ProjectResourceKinds
{
    public const string Template = "projectFrameCut.template";
    public const string VectorComposition = "projectFrameCut.vectorComposition";
    public const string EffectGroup = "projectFrameCut.effectGroup";
    public const string TextStyle = "projectFrameCut.textStyle";
    public const string AssemblySource = "projectFrameCut.assemblySource";
    public const string TemplatePayload = "template.pjfct";
    public const string TemplateListing = "template.json";
    public const string TemplateArchiveDirectory = "template.pjfct";
    public const string TextStylePayload = "text-style.json";
    public const string VectorCompositionPayload = "vector.json";
    public const string EffectGroupPayload = "effect-group.pjfcEBG";

    /// <summary>Fixed library layout: every kind owns one category folder at the library root.</summary>
    public static readonly (string Kind, string Directory)[] Categories =
    [
        (Template, "My Templates"),
        (TextStyle, "My TextStyles"),
        (EffectGroup, "My EffectGroups"),
        (VectorComposition, "My VectorCompositions"),
        (AssemblySource, "My AssemblySource")
    ];

    /// <summary>Category folders used before the <c>My </c> prefix was introduced.</summary>
    public static readonly (string Legacy, string Current)[] CategoryRenames =
    [
        ("Templates", "My Templates"),
        ("TextStyles", "My TextStyles"),
        ("EffectGroups", "My EffectGroups"),
        ("VectorCompositions", "My VectorCompositions"),
        ("AssemblySource", "My AssemblySource")
    ];

    public static bool IsBuiltIn(string kind)
    {
        if (string.IsNullOrWhiteSpace(kind)) return false;
        foreach (var (candidate, _) in Categories)
            if (string.Equals(candidate, kind, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    public static bool IsTemplateArchivePayload(string path)
    {
        if (string.Equals(path, TemplatePayload, StringComparison.OrdinalIgnoreCase)) return true;
        return Path.GetExtension(path).Equals(".pjfcTemplate", StringComparison.OrdinalIgnoreCase);
    }

    public static string DefaultCategoryFor(string kind)
    {
        var segment = kind.Split('.', StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? "";
        var sanitized = new string(segment.Where(char.IsLetterOrDigit).ToArray());
        return sanitized.Length == 0 ? "Other" : sanitized;
    }

    public static string CategoryFor(string kind)
    {
        foreach (var (candidate, directory) in Categories)
            if (string.Equals(candidate, kind, StringComparison.OrdinalIgnoreCase)) return directory;
        if (ProjectResourceKindRegistry.Shared.TryGet(kind, out var descriptor) && descriptor is not null)
            return descriptor.ResolveCategoryDirectory();
        return DefaultCategoryFor(kind);
    }
}

public sealed class ProjectResourcePackageContent
{
    public ProjectResourcePackageManifest Manifest { get; init; } = new();
    public Dictionary<string, byte[]> Files { get; init; } = new(StringComparer.Ordinal);
}

public sealed class ProjectResourceRecord
{
    public Guid Id { get; set; }
    public string Kind { get; set; } = "";
    public int PayloadSchema { get; set; } = 1;
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    public string ContentHash { get; set; } = "";
    public long Size { get; set; }
    public DateTimeOffset CreatedAtUtc { get; set; }
    public DateTimeOffset ModifiedAtUtc { get; set; }
    public string Origin { get; set; } = "";
    public bool HasPreview { get; set; }
}

public sealed class ProjectResourceLibraryInfo
{
    public string Scope { get; set; } = "global";
    public string Name { get; set; } = "";
    public long Revision { get; set; }
    public bool CanWrite { get; set; }
    public string ReadOnlyReason { get; set; } = "";
    public Guid? ProjectId { get; set; }
    public string ProjectName { get; set; } = "";
}

public sealed class ProjectResourceQuery
{
    public string Scope { get; set; } = "global";
    public string Search { get; set; } = "";
    public string Kind { get; set; } = "";
    public string Sort { get; set; } = "name";
    public bool Descending { get; set; }
    public int Offset { get; set; }
    public int Limit { get; set; } = 100;
}

public sealed class ProjectResourcePage
{
    public List<ProjectResourceRecord> Items { get; set; } = [];
    public int Total { get; set; }
    public int Offset { get; set; }
    public bool HasMore { get; set; }
    public long Revision { get; set; }
}

public sealed class ProjectResourceMutation
{
    public string Action { get; set; } = "";
    public long ExpectedRevision { get; set; }
    public Guid? Id { get; set; }
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
}

public sealed class ProjectResourceUpload
{
    public string Scope { get; set; } = "global";
    public string Kind { get; set; } = "";
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    public Guid? ReplaceId { get; set; }
    public long ExpectedRevision { get; set; }
    public string ContentHash { get; set; } = "";
    public long Length { get; set; }
    public string Origin { get; set; } = "import";
}

public sealed class ProjectResourceScanResult
{
    public long Revision { get; set; }
    public int Added { get; set; }
    public int Updated { get; set; }
    public int Removed { get; set; }
    public List<string> Errors { get; set; } = [];
}

public sealed class ProjectResourceDirectoryImport
{
    /// <summary>Absolute or relative path of the directory that holds one or more resource folders.</summary>
    public string Path { get; set; } = "";
    /// <summary><c>copy</c> copies the content into the library, <c>link</c> only registers the external path.</summary>
    public string Mode { get; set; } = "copy";
    public bool Recursive { get; set; } = true;
}

/// <summary>The on-disk manifest that describes one resource folder.</summary>
public sealed class ProjectResourceManifest
{
    public const string FileName = "resource.pjfc";
    public const string FormatVersion = "projectFrameCut.resource.v1";

    public string Format { get; set; } = FormatVersion;
    public Guid Id { get; set; }
    public string Kind { get; set; } = "";
    public int PayloadSchema { get; set; } = 1;
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    public string Origin { get; set; } = "";
    public DateTimeOffset CreatedAtUtc { get; set; }
    public DateTimeOffset ModifiedAtUtc { get; set; }
    public List<ProjectResourcePackageFile> Files { get; set; } = [];
    /// <summary>Payloads that are rebuilt from an extracted directory when the resource is packaged.</summary>
    public List<ProjectResourceArchive> Archives { get; set; } = [];
}

public sealed class ProjectResourceArchive
{
    /// <summary>Payload path inside the package, for example <c>template.pjfct</c>.</summary>
    public string Path { get; set; } = "";
    /// <summary>Directory inside the resource folder that holds the extracted payload.</summary>
    public string Directory { get; set; } = "";
}

public static class ProjectResourceContentHash
{
    public static string Compute(string kind, int payloadSchema, IEnumerable<ProjectResourcePackageFile> files)
    {
        var builder = new StringBuilder();
        builder.Append("projectFrameCut.resourceContent.v1\n").Append(kind).Append('\n').Append(payloadSchema).Append('\n');
        foreach (var file in files.OrderBy(item => item.Path, StringComparer.Ordinal))
            builder.Append(file.Path).Append('\n').Append(file.Length).Append('\n')
                .Append(file.Sha256.ToLowerInvariant()).Append('\n');
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString()))).ToLowerInvariant();
    }

    public static string Compute(string kind, int payloadSchema, IReadOnlyDictionary<string, byte[]> files)
        => Compute(kind, payloadSchema, files.Select(item => new ProjectResourcePackageFile
        {
            Path = item.Key, Length = item.Value.Length,
            Sha256 = Convert.ToHexString(SHA256.HashData(item.Value)).ToLowerInvariant()
        }));
}

public sealed class ProjectResourcePackageManifest
{
    public const string FileName = "resource.json";
    public const string FormatVersion = "projectFrameCut.projectResource.v1";

    public string Format { get; set; } = FormatVersion;
    public string Kind { get; set; } = "";
    public int PayloadSchema { get; set; } = 1;
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    public List<ProjectResourcePackageFile> Files { get; set; } = [];
}

public sealed class ProjectResourcePackageFile
{
    public string Path { get; set; } = "";
    public long Length { get; set; }
    public string Sha256 { get; set; } = "";
}

internal static class ProjectResourceJson
{
    internal static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    internal static string Encode<T>(T value) => JsonSerializer.Serialize(value, Options);
    internal static T Decode<T>(string json) => JsonSerializer.Deserialize<T>(json, Options)
        ?? throw new InvalidDataException($"Invalid {typeof(T).Name}.");
}
