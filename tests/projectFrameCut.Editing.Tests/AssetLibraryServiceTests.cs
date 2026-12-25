using projectFrameCut.Editing;
using projectFrameCut.Render.RenderAPIBase.Project;
using projectFrameCut.Shared;

namespace projectFrameCut.Editing.Tests;

[TestClass]
public sealed class AssetLibraryServiceTests
{
    [TestMethod]
    public void ReadGlobalReturnsEmptyWhenDatabaseMissing()
    {
        using var dir = new TempDir();
        var service = new AssetLibraryService(dir.Path);

        Assert.AreEqual("{}", service.ReadGlobalJson());
        Assert.HasCount(0, service.ReadGlobalAssets());
    }

    [TestMethod]
    public async Task ImportAndDeleteGlobalPersistDatabaseAndCleanUpFiles()
    {
        using var dir = new TempDir();
        var service = new AssetLibraryService(dir.Path);

        var imported = await service.ImportGlobalAsync(new ImportGlobalAssetRequest
        {
            Name = "sample.bin",
            AssetType = nameof(AssetType.Other),
            Content = [10, 20, 30, 40],
        }, CancellationToken.None);

        Assert.IsFalse(string.IsNullOrWhiteSpace(imported.AssetId));
        Assert.IsTrue(File.Exists(imported.Path));

        var loaded = service.ReadGlobalAssets();
        Assert.HasCount(1, loaded);
        Assert.AreEqual(imported.AssetId, loaded[0].AssetId);

        await service.DeleteGlobalAsync(new DeleteGlobalAssetRequest
        {
            AssetId = imported.AssetId!,
            DeleteFile = true,
        }, CancellationToken.None);

        Assert.HasCount(0, service.ReadGlobalAssets());
        Assert.IsFalse(File.Exists(imported.Path));
    }

    [TestMethod]
    public async Task InstallPackagedAssetsInstallsFilesAndRejectsPathTraversal()
    {
        using var dir = new TempDir();
        var sourceFile = Path.Combine(dir.Path, "clip.bin");
        File.WriteAllBytes(sourceFile, [1, 2, 3]);
        var service = new AssetLibraryService(Path.Combine(dir.Path, "userdata"));

        var count = await service.InstallPackagedAssetsAsync(
            [("asset-1", new AssetItem { Name = "Packaged" }, sourceFile)],
            CancellationToken.None);
        Assert.AreEqual(1, count);

        var assets = service.ReadGlobalAssets();
        Assert.HasCount(1, assets);
        Assert.AreEqual("asset-1", assets[0].AssetId);
        Assert.IsTrue(File.Exists(assets[0].Path));

        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => service.InstallPackagedAssetsAsync(
            [("../escape", new AssetItem { Name = "Evil" }, sourceFile)],
            CancellationToken.None));
    }

    private sealed class TempDir : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "pjfc-assets-" + Guid.NewGuid().ToString("N"));
        public TempDir() => Directory.CreateDirectory(Path);
        public void Dispose() { if (Directory.Exists(Path)) Directory.Delete(Path, recursive: true); }
    }
}
