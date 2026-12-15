using System.Text.Json;
using LocalizedResources;
using projectFrameCut.Services;
using projectFrameCut.Editing;
using projectFrameCut.Render.RenderAPIBase.Project;

namespace projectFrameCut.Template;

internal static class TemplatePackageIO
{
    private static TemplatePackageService Service => new(MauiProgram.DataPath, MauiProgram.CachePath,
        Localized.ScriptTemplateCreatePage_NoScript, Localized.TemplateExtractPage_FileNotFound);

    public static async Task<string> BuildTemplatePackageAsync(ITemplateStructure template,
        IReadOnlyCollection<AssetItem> assetsToPackage, TemplateMetadataStructure? metadata, string projectRootPath,
        JsonSerializerOptions jsonOptions, string? scriptContent = null, CancellationToken ct = default)
    {
#if !HEADLESS
        var resolved = await RemoteAssetSources.ResolveForAssetsAsync(assetsToPackage, ct);
        if (resolved.Count != 0)
            assetsToPackage = assetsToPackage.Select(asset => asset.RemoteSource is { } source
                ? asset with { Path = resolved[source], RemoteSource = null } : asset).ToList();
#endif
        return await Service.BuildTemplatePackageAsync(template, assetsToPackage, metadata, projectRootPath, jsonOptions, scriptContent, ct);
    }

    public static async Task<TemplateLoadResult> LoadTemplateAsync(string filePath, JsonSerializerOptions jsonOptions,
        bool installPackagedAssets, CancellationToken ct = default)
    {
        var service = Service;
        var result = await service.LoadTemplateAsync(filePath, jsonOptions, installPackagedAssets, ct);
        if (result.ImportedAssetCount > 0) await LocalAssetLibrary.RefreshAsync(ct: ct);
        return result;
    }

    public static Task<ITemplateStructure> ImportPjfcTemplateAsync(string filePath, JsonSerializerOptions jsonOptions,
        CancellationToken ct = default) => Service.ImportPjfcTemplateAsync(filePath, jsonOptions, ct);

    public static bool HasStoredTemplate(Guid templateId) => Service.HasStoredTemplate(templateId);

    public static Task<(ITemplateStructure Template, string TempDir)> ExtractStoredTemplateAsync(Guid templateId,
        JsonSerializerOptions jsonOptions, CancellationToken ct = default) => Service.ExtractStoredTemplateAsync(templateId, jsonOptions, ct);

    public static Task<(ITemplateStructure Template, string TempDir)> ExtractTemplatePackageAsync(byte[] content,
        JsonSerializerOptions jsonOptions, CancellationToken ct = default, bool persistPackagedAssets = true)
        => Service.ExtractTemplatePackageAsync(content, jsonOptions, ct, persistPackagedAssets);

    public static async Task<(ITemplateStructure Template, string TempDir)?> ExtractRemoteTemplateAsync(EditingClient client,
        Guid serverId, Guid templateId, JsonSerializerOptions jsonOptions, CancellationToken ct = default)
    {
        var package = await new RemoteAssetCache(MauiProgram.DataPath).ResolveTemplateAsync(client, serverId, templateId, ct).ConfigureAwait(false);
        if (package is null) return null;
        return await Task.Run(() => Service.ExtractTemplatePackageAsync(package, jsonOptions, ct, persistPackagedAssets: false), ct)
            .ConfigureAwait(false);
    }

    public static void TryCleanupExtractDir(string? tempDir) => TemplatePackageService.TryCleanupExtractDir(tempDir);

    public static ITemplateStructure LoadListingTemplate(string metadataJson) => TemplatePackageService.LoadListingTemplate(metadataJson);
}
