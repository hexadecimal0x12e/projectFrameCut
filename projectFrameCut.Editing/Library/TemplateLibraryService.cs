using System.Security.Cryptography;
using System.Text.Json;
using projectFrameCut.Shared;

namespace projectFrameCut.Editing;

/// <summary>
/// Serves the template library stored under <c>{userDataRoot}/My Templates</c>.
/// Listing JSON and raw <c>.pjfcTemplate</c> packages are returned to the client unchanged.
/// </summary>
internal sealed class TemplateLibraryService(string? userDataRoot)
{
    internal string? UserDataRoot { get; } = string.IsNullOrWhiteSpace(userDataRoot)
        ? null : Path.TrimEndingDirectorySeparator(Path.GetFullPath(userDataRoot));

    internal string? TemplatesRoot => UserDataRoot is null ? null : Path.Combine(UserDataRoot, "My Templates");

    internal Task<List<string>> ListAsync()
    {
        var items = new List<string>();
        if (TemplatesRoot is not { } root || !Directory.Exists(root)) return Task.FromResult(items);
        foreach (var path in Directory.EnumerateFiles(root, "*.json", SearchOption.TopDirectoryOnly))
        {
            try
            {
                var json = File.ReadAllText(path);
                using var document = JsonDocument.Parse(json);
                if (!document.RootElement.TryGetProperty("TemplateId", out _)) continue;
                items.Add(json);
            }
            catch (Exception ex) { Logger.Log(ex, $"Load template listing {path}"); }
        }
        return Task.FromResult(items);
    }

    internal async Task<TemplatePackageResponse> GetPackageAsync(GetTemplateRequest request, CancellationToken ct)
    {
        var templateId = request.TemplateId;
        if (templateId == Guid.Empty) throw new ArgumentException("TemplateId is required.");
        var root = TemplatesRoot ?? throw new InvalidOperationException("The editing server does not have a template library root.");
        var path = Path.Combine(root, $"{templateId:N}.pjfcTemplate");
        if (!File.Exists(path)) return new() { Error = $"Template package not found: {templateId}" };
        var content = await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false);
        var etag = Convert.ToHexString(SHA256.HashData(content));
        if (request.ETag == etag) return new() { NotModified = true };
        return new()
        {
            PackageContent = content,
            FileName = Path.GetFileName(path),
            ETag = etag
        };
    }
}
