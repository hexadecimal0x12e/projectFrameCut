using System.Security.Cryptography;
using System.Text.Json;
using projectFrameCut.Render.RenderAPIBase.Resources;
using projectFrameCut.Shared;

namespace projectFrameCut.Editing;

/// <summary>
/// Serves the template library stored under <c>{userDataRoot}/My Templates</c>. Templates are
/// resource folders with an extracted <c>template.pjfct/</c> directory; the archive is rebuilt on demand.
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
        foreach (var path in Directory.EnumerateFiles(root, "*.json", SearchOption.AllDirectories))
        {
            try
            {
                var json = File.ReadAllText(path);
                if (!json.Contains("template-meta-v2", StringComparison.Ordinal)) continue;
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
        var resourceDirectory = Path.Combine(root, templateId.ToString("N"));
        var extracted = Path.Combine(resourceDirectory, ProjectResourceKinds.TemplateArchiveDirectory);
        byte[] content;
        string fileName;
        if (Directory.Exists(extracted))
        {
            content = await Task.Run(() => ProjectResourceTemplateLayout.BuildArchiveBytes(extracted), ct).ConfigureAwait(false);
            fileName = $"{templateId:N}.pjfcTemplate";
        }
        else
        {
            var path = Path.Combine(root, $"{templateId:N}.pjfcTemplate");
            if (!File.Exists(path)) return new() { Error = $"Template package not found: {templateId}" };
            content = await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false);
            fileName = Path.GetFileName(path);
        }
        var etag = Convert.ToHexString(SHA256.HashData(content));
        if (request.ETag == etag) return new() { NotModified = true };
        return new()
        {
            PackageContent = content,
            FileName = fileName,
            ETag = etag
        };
    }
}
