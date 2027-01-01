using System.Text;
using projectFrameCut.Editing;
using projectFrameCut.Render.RenderAPIBase.Resources;

namespace projectFrameCut.Editing.Tests;

[TestClass]
public sealed class ProjectResourceLinkingTests
{
    [TestMethod]
    public async Task LinkFromGlobalCreatesExternalEntryWithoutCopyingFiles()
    {
        using var dir = new TempDir();
        var userDataRoot = Path.Combine(dir.Path, "userdata");
        var projectRoot = Path.Combine(dir.Path, "project");
        Directory.CreateDirectory(userDataRoot);
        Directory.CreateDirectory(projectRoot);

        await using var host = new EditingServerHost(projectRoot, userDataRoot);
        await using var editing = host.ConnectGui("resource-link-test");
        var client = new ProjectResourceClient(editing);

        var styleJson = Encoding.UTF8.GetBytes("{\"Name\":\"TitleStyle\",\"FontSize\":42}");
        var package = ProjectResourceClient.BuildPackage(
            ProjectResourceKinds.TextStyle,
            1,
            "TitleStyle",
            "Sample text style",
            new Dictionary<string, byte[]> { [ProjectResourceKinds.TextStylePayload] = styleJson });

        var uploaded = await client.UploadAsync(new()
        {
            Scope = "global",
            Kind = ProjectResourceKinds.TextStyle,
            Name = "TitleStyle",
            Description = "Sample text style",
            Origin = "test"
        }, package);

        var updatedProject = await client.LinkFromGlobalAsync(uploaded.Id);
        Assert.AreEqual("project", updatedProject.Scope);

        var projectPage = await client.QueryAsync(new() { Scope = "project", Kind = ProjectResourceKinds.TextStyle });
        Assert.AreEqual(1, projectPage.Total);
        Assert.AreEqual(uploaded.Id, projectPage.Items[0].Id);
        Assert.AreEqual("TitleStyle", projectPage.Items[0].Name);

        // Linked resource should not copy payload files into the project category folder.
        var projectResourcesRoot = ProjectResourceService.GetProjectResourcesRoot(projectRoot);
        var projectCategoryDir = Path.Combine(projectResourcesRoot, ProjectResourceKinds.CategoryFor(ProjectResourceKinds.TextStyle));
        Assert.IsFalse(Directory.Exists(projectCategoryDir), "Linking from global should not duplicate files into the project directory.");
        Assert.IsTrue(File.Exists(Path.Combine(projectResourcesRoot, "ResourceDatabase", "index.json")));
        Assert.IsFalse(Directory.Exists(Path.Combine(projectRoot, "ResourceDatabase")));

        // Downloading the linked resource from project scope should return the exact payload.
        var downloaded = ProjectResourceClient.ReadPackage(await client.DownloadPackageAsync("project", uploaded.Id));
        CollectionAssert.AreEqual(styleJson, downloaded.Files[ProjectResourceKinds.TextStylePayload]);

        // Deleting the linked entry from project scope must leave the global source intact.
        await client.MutateAsync("project", new()
        {
            Action = "deleteResource",
            Id = uploaded.Id,
            ExpectedRevision = updatedProject.Revision
        });
        var globalPage = await client.QueryAsync(new() { Scope = "global", Kind = ProjectResourceKinds.TextStyle });
        Assert.AreEqual(1, globalPage.Total);
        Assert.AreEqual(uploaded.Id, globalPage.Items[0].Id);
    }

    [TestMethod]
    public async Task ReadOnlyProjectReportsCannotWriteAndRejectsLinkFromGlobal()
    {
        using var dir = new TempDir();
        var userDataRoot = Path.Combine(dir.Path, "userdata");
        var projectRoot = Path.Combine(dir.Path, "project");
        Directory.CreateDirectory(userDataRoot);
        Directory.CreateDirectory(projectRoot);

        var service = new ProjectResourceService(userDataRoot, projectRoot);
        service.BindProject(projectRoot, readOnly: true, flushPendingAsync: null, onHistoryCommittedAsync: null);

        var listResponse = await service.HandleAsync(new() { Operation = ProjectResourceOperation.ListLibraries }, CancellationToken.None);
        var libraries = ProjectResourceJson.Decode<List<ProjectResourceLibraryInfo>>(listResponse.Json);
        var projectLib = libraries.Single(lib => lib.Scope == "project");
        Assert.IsFalse(projectLib.CanWrite);
        Assert.IsFalse(string.IsNullOrWhiteSpace(projectLib.ReadOnlyReason));

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => service.HandleAsync(new()
        {
            Operation = ProjectResourceOperation.Mutate,
            Scope = "project",
            Json = ProjectResourceJson.Encode(new ProjectResourceMutation
            {
                Action = "linkFromGlobal",
                Id = Guid.NewGuid()
            })
        }, CancellationToken.None));
    }

    [TestMethod]
    public async Task ProjectScopeStoresCategoriesAndDatabaseUnderResourcesSubdirectory()
    {
        using var dir = new TempDir();
        var userDataRoot = Path.Combine(dir.Path, "userdata");
        var projectRoot = Path.Combine(dir.Path, "project");
        Directory.CreateDirectory(userDataRoot);
        Directory.CreateDirectory(projectRoot);

        var projectId = Guid.NewGuid();
        await File.WriteAllTextAsync(
            Path.Combine(projectRoot, "project.pjfc"),
            $$"""{"ProjectUniqueId":"{{projectId:D}}","ProjectName":"DemoProject"}""");

        await using var host = new EditingServerHost(projectRoot, userDataRoot);
        await using var editing = host.ConnectGui("resource-layout-test");
        var client = new ProjectResourceClient(editing);

        var styleJson = Encoding.UTF8.GetBytes("{\"Name\":\"ProjectStyle\",\"FontSize\":32}");
        var package = ProjectResourceClient.BuildPackage(
            ProjectResourceKinds.TextStyle,
            1,
            "ProjectStyle",
            "Project text style",
            new Dictionary<string, byte[]> { [ProjectResourceKinds.TextStylePayload] = styleJson });

        var uploaded = await client.UploadAsync(new()
        {
            Scope = "project",
            Kind = ProjectResourceKinds.TextStyle,
            Name = "ProjectStyle",
            Description = "Project text style",
            Origin = "test"
        }, package);

        var category = ProjectResourceKinds.CategoryFor(ProjectResourceKinds.TextStyle);
        var projectResourcesRoot = Path.Combine(projectRoot, ProjectResourceService.ProjectResourcesDirectory);
        Assert.IsTrue(Directory.Exists(Path.Combine(projectResourcesRoot, category)));
        Assert.IsTrue(File.Exists(Path.Combine(projectResourcesRoot, "ResourceDatabase", "index.json")));
        Assert.IsFalse(Directory.Exists(Path.Combine(projectRoot, category)));
        Assert.IsFalse(Directory.Exists(Path.Combine(projectRoot, "ResourceDatabase")));

        // ListLibraries should still read project identity from <projectRoot>/project.pjfc.
        var libraries = await client.ListLibrariesAsync();
        var projectLib = libraries.Single(lib => lib.Scope == "project");
        Assert.AreEqual(projectId, projectLib.ProjectId);
        Assert.AreEqual("DemoProject", projectLib.ProjectName);

        // Global scope remains directly under userDataRoot.
        _ = await client.UploadAsync(new()
        {
            Scope = "global",
            Kind = ProjectResourceKinds.TextStyle,
            Name = "GlobalStyle",
            Description = "Global text style",
            Origin = "test"
        }, package);
        Assert.IsTrue(Directory.Exists(Path.Combine(userDataRoot, category)));
        Assert.IsTrue(File.Exists(Path.Combine(userDataRoot, "ResourceDatabase", "index.json")));
        Assert.IsFalse(Directory.Exists(Path.Combine(userDataRoot, ProjectResourceService.ProjectResourcesDirectory)));

        // Re-scan project scope picks up the resource under <projectRoot>/resources.
        var scan = await client.ScanAsync("project");
        Assert.IsEmpty(scan.Errors);
        var fetched = await client.GetAsync("project", uploaded.Id);
        Assert.AreEqual("ProjectStyle", fetched.Name);
    }

    private sealed class TempDir : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "pjfc-reslink-" + Guid.NewGuid().ToString("N"));
        public TempDir() => Directory.CreateDirectory(Path);
        public void Dispose() { if (Directory.Exists(Path)) Directory.Delete(Path, recursive: true); }
    }
}
