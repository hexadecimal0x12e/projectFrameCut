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

    internal async Task<TemplatePackageResponse> GetPackageAsync(Guid templateId)
    {
        if (templateId == Guid.Empty) throw new ArgumentException("TemplateId is required.");
        var root = TemplatesRoot ?? throw new InvalidOperationException("The editing server does not have a template library root.");
        var path = Path.Combine(root, $"{templateId:N}.pjfcTemplate");
        if (!File.Exists(path)) return new() { Error = $"Template package not found: {templateId}" };
        return new()
        {
            PackageContent = await File.ReadAllBytesAsync(path).ConfigureAwait(false),
            FileName = Path.GetFileName(path)
        };
    }
}
