using System.Text.Json;
using LocalizedResources;
using projectFrameCut.Asset;
using projectFrameCut.Editing;
using projectFrameCut.Render.RenderAPIBase.Project;

namespace projectFrameCut.Template;

internal static class TemplatePackageIO
{
    private static TemplatePackageService Service => new(MauiProgram.DataPath, MauiProgram.CachePath,
        Localized.ScriptTemplateCreatePage_NoScript, Localized.TemplateExtractPage_FileNotFound);

    public static Task<string> BuildTemplatePackageAsync(ITemplateStructure template,
        IReadOnlyCollection<AssetItem> assetsToPackage, TemplateMetadataStructure? metadata, string projectRootPath,
        JsonSerializerOptions jsonOptions, string? scriptContent = null, CancellationToken ct = default)
        => Service.BuildTemplatePackageAsync(template, assetsToPackage, metadata, projectRootPath, jsonOptions, scriptContent, ct);

    public static async Task<TemplateLoadResult> LoadTemplateAsync(string filePath, JsonSerializerOptions jsonOptions,
        bool installPackagedAssets, CancellationToken ct = default)
    {
        var service = Service;
        var result = await service.LoadTemplateAsync(filePath, jsonOptions, installPackagedAssets, ct);
        if (result.ImportedAssetCount > 0) AssetDatabase.Initialize(service.ReadAssetLibraryJson());
        return result;
    }

    public static Task<ITemplateStructure> ImportPjfcTemplateAsync(string filePath, JsonSerializerOptions jsonOptions,
        CancellationToken ct = default) => Service.ImportPjfcTemplateAsync(filePath, jsonOptions, ct);

    public static Task<(ITemplateStructure Template, string TempDir)> ExtractStoredTemplateAsync(Guid templateId,
        JsonSerializerOptions jsonOptions, CancellationToken ct = default) => Service.ExtractStoredTemplateAsync(templateId, jsonOptions, ct);

    public static Task<(ITemplateStructure Template, string TempDir)> ExtractTemplatePackageAsync(byte[] content,
        JsonSerializerOptions jsonOptions, CancellationToken ct = default) => Service.ExtractTemplatePackageAsync(content, jsonOptions, ct);

    public static void TryCleanupExtractDir(string? tempDir) => TemplatePackageService.TryCleanupExtractDir(tempDir);

    public static ITemplateStructure LoadListingTemplate(string metadataJson) => TemplatePackageService.LoadListingTemplate(metadataJson);
}
