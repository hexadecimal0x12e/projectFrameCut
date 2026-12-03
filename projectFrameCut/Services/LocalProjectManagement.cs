using System.Text.Json;
using projectFrameCut.Editing;
using projectFrameCut.DraftStuff;
using projectFrameCut.Render.Contracts;
using projectFrameCut.Render.RenderAPIBase.Project;

namespace projectFrameCut.Services;

internal static class LocalProjectManagement
{
    internal static ProjectManagementClient Connect(string? root = null) =>
        new(new DirectRenderTransport(new ProjectManagementService(
            root ?? Path.Combine(MauiProgram.DataPath, "My Drafts"), EditingRpcBootstrap.OpenAsync)));

    internal static async Task<string> CreateAsync(ProjectJSONStructure project, DraftStructureJSON draft, List<AssetItem> assets,
        Dictionary<string, string>? packagedFiles = null, CancellationToken ct = default, string? directoryName = null)
    {
        await using var client = Connect();
        var entry = await client.SendAsync<ProjectCatalogEntry>(ProjectManagementOperation.CreateProject, new()
        {
            Name = project.ProjectName ?? "",
            LocalPath = directoryName ?? "",
            ProjectJson = JsonSerializer.Serialize(project, DraftPage.DraftJSONOption),
            TimelineJson = JsonSerializer.Serialize(draft, DraftPage.DraftJSONOption),
            AssetsJson = JsonSerializer.Serialize(assets, DraftPage.DraftJSONOption),
            PackagedFiles = packagedFiles ?? []
        }, ct);
        DraftImportAndExportHelper.EnsureProjectDirectoryShellIntegration(entry.LocalPath);
        return entry.LocalPath;
    }
}
