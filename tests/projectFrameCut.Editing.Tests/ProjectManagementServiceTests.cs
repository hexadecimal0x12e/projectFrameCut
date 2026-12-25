using projectFrameCut.Editing;
using projectFrameCut.Render.Contracts;
using projectFrameCut.Render.RenderAPIBase.Project;

namespace projectFrameCut.Editing.Tests;

[TestClass]
public sealed class ProjectManagementServiceTests
{
    [TestMethod]
    public async Task CreateListResolveRenameCloneDeleteAndExportImportRoundTrip()
    {
        using var dir = new TempDir();
        var projectsRoot = Path.Combine(dir.Path, "projects");
        var exportZip = Path.Combine(dir.Path, "export.zip");
        Directory.CreateDirectory(projectsRoot);
        var service = new ProjectManagementService(projectsRoot);
        var uniqueId = Guid.CreateVersion7();

        var created = await SendAsync<ProjectCatalogEntry>(service, ProjectManagementOperation.CreateProject, new ProjectManagementRequest
        {
            Name = "Alpha",
            ProjectJson = ProjectPersistenceService.Encode(new ProjectJSONStructure { ProjectUniqueId = uniqueId, ProjectName = "Alpha" }),
            TimelineJson = ProjectPersistenceService.Encode(new DraftStructureJSON()),
            AssetsJson = "[]",
        });

        Assert.AreEqual("Alpha", created.Name);
        Assert.AreEqual(64, created.Id.Length);

        var listed = service.List(local: true);
        Assert.HasCount(1, listed.Projects);
        Assert.AreEqual(created.LocalPath, service.Resolve(created.Id));
        Assert.AreEqual(created.LocalPath, service.Resolve(uniqueId.ToString()));

        var renamed = await SendAsync<ProjectCatalogEntry>(service, ProjectManagementOperation.RenameProject, new ProjectManagementRequest
        {
            ProjectId = created.Id,
            Name = "Beta",
        });
        Assert.AreEqual("Beta", renamed.Name);
        Assert.AreNotEqual(created.Id, renamed.Id);

        var cloned = service.List(local: true).Projects.Single();
        Assert.AreEqual(renamed.Id, cloned.Id);

        var cloneResp = await SendAsync<ProjectCatalogEntry>(service, ProjectManagementOperation.CloneProject, new ProjectManagementRequest
        {
            ProjectId = renamed.Id,
            Name = "Gamma",
        });
        Assert.AreEqual("Gamma", cloneResp.Name);
        Assert.HasCount(2, service.List(local: true).Projects);

        await SendAsync<EmptyResponse>(service, ProjectManagementOperation.ExportProject, new ProjectManagementRequest
        {
            ProjectId = renamed.Id,
            LocalPath = exportZip,
        });
        Assert.IsTrue(File.Exists(exportZip));

        var imported = await SendAsync<ProjectCatalogEntry>(service, ProjectManagementOperation.ImportProject, new ProjectManagementRequest
        {
            LocalPath = exportZip,
        });
        Assert.AreEqual("Beta", imported.Name);
        Assert.HasCount(3, service.List(local: true).Projects);

        await SendAsync<EmptyResponse>(service, ProjectManagementOperation.DeleteProject, new ProjectManagementRequest
        {
            ProjectId = cloneResp.Id,
        });
        Assert.HasCount(2, service.List(local: true).Projects);
    }

    [TestMethod]
    public async Task DispatchMapsErrorsAndRejectsUnsupportedOperations()
    {
        using var dir = new TempDir();
        var service = new ProjectManagementService(dir.Path);

        var invalidId = await service.DispatchAsync(Envelope(ProjectManagementOperation.RenameProject, new ProjectManagementRequest
        {
            ProjectId = "not-valid",
            Name = "NewName",
        }));
        Assert.AreEqual(RenderErrorCode.InvalidRequest, invalidId.Error?.Code);

        var missing = await service.DispatchAsync(Envelope(ProjectManagementOperation.DeleteProject, new ProjectManagementRequest
        {
            ProjectId = Guid.NewGuid().ToString(),
        }));
        Assert.AreEqual(RenderErrorCode.ProjectNotFound, missing.Error?.Code);

        var unsupported = await service.DispatchAsync(Envelope(ProjectManagementOperation.OpenProjectSession, new ProjectManagementRequest()));
        Assert.AreEqual(RenderErrorCode.Unsupported, unsupported.Error?.Code);
    }

    private static RenderRequestEnvelope Envelope(ProjectManagementOperation op, ProjectManagementRequest payload) => new()
    {
        RequestId = Guid.NewGuid(),
        OperationCode = (int)op,
        Payload = RenderRpcSerializer.Serialize(payload),
    };

    private static async Task<T> SendAsync<T>(ProjectManagementService service, ProjectManagementOperation op, ProjectManagementRequest payload)
    {
        var response = await service.DispatchAsync(Envelope(op, payload));
        Assert.IsNull(response.Error, response.Error?.Message);
        return RenderRpcSerializer.Deserialize<T>(response.Payload);
    }

    private sealed class TempDir : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "pjfc-pm-" + Guid.NewGuid().ToString("N"));
        public TempDir() => Directory.CreateDirectory(Path);
        public void Dispose() { if (Directory.Exists(Path)) Directory.Delete(Path, recursive: true); }
    }
}
