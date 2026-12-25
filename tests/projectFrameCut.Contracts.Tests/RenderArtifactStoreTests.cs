using System.Security.Cryptography;
using projectFrameCut.Render.Contracts;
using projectFrameCut.Render.RPCProtocol;

namespace projectFrameCut.Render.Contracts.Tests;

[TestClass]
public sealed class RenderArtifactStoreTests
{
    [TestMethod]
    public void ResolveProjectPathAllowsValidRelativeAndRejectsTraversal()
    {
        using var dir = new TempDir();
        var store = new RenderArtifactStore();

        var resolvedAsset = store.ResolveProjectPath(dir.Path, "assets/frame.png");
        Assert.IsTrue(resolvedAsset.StartsWith(Path.GetFullPath(dir.Path), StringComparison.OrdinalIgnoreCase));

        var resolvedCache = store.ResolveProjectPath(dir.Path, "cache/preview/frame.png");
        var cacheRoot = projectFrameCut.Shared.ProjectCachePaths.GetRoot(dir.Path);
        Assert.IsTrue(resolvedCache.StartsWith(cacheRoot, StringComparison.OrdinalIgnoreCase));

        Assert.ThrowsExactly<UnauthorizedAccessException>(() =>
            store.ResolveProjectPath(dir.Path, "../../outside.png"));
    }

    [TestMethod]
    public void CreateAndCommitTemporaryFileMovesAtomicallyAndKeepsExistingFinal()
    {
        using var dir = new TempDir();
        var store = new RenderArtifactStore();
        var finalPath = Path.Combine(dir.Path, "cache", "frame.png");
        var temp1 = store.CreateTemporaryPath(finalPath);

        Assert.ThrowsExactly<FileNotFoundException>(() => store.CommitTemporaryFile(temp1, finalPath));

        File.WriteAllBytes(temp1, [1, 2, 3, 4]);
        store.CommitTemporaryFile(temp1, finalPath);
        Assert.IsTrue(File.Exists(finalPath));
        Assert.IsFalse(File.Exists(temp1));
        CollectionAssert.AreEqual(new byte[] { 1, 2, 3, 4 }, File.ReadAllBytes(finalPath));

        // Second commit with same destination preserves the first complete file and deletes loser temp.
        var temp2 = store.CreateTemporaryPath(finalPath);
        File.WriteAllBytes(temp2, [9, 9, 9]);
        store.CommitTemporaryFile(temp2, finalPath);
        Assert.IsFalse(File.Exists(temp2));
        CollectionAssert.AreEqual(new byte[] { 1, 2, 3, 4 }, File.ReadAllBytes(finalPath));
    }

    [TestMethod]
    public void RegisterEnforcesSessionOwnershipAndComputesHash()
    {
        using var dir = new TempDir();
        var store = new RenderArtifactStore();
        var sessionA = Guid.NewGuid();
        var sessionB = Guid.NewGuid();
        var rel = "cache/out.bin";
        var full = store.ResolveProjectPath(dir.Path, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        var content = new byte[] { 10, 20, 30, 40, 50 };
        File.WriteAllBytes(full, content);

        var artifact = store.Register(sessionA, dir.Path, rel, "application/octet-stream", cacheHit: false, isPreview: true, width: 64, height: 32);

        Assert.AreEqual(content.LongLength, artifact.Size);
        Assert.AreEqual(Convert.ToHexString(SHA256.HashData(content)), artifact.ContentHash, ignoreCase: true);

        Assert.IsFalse(store.TryGetPath(sessionB, artifact.ArtifactId, out _));
        Assert.IsTrue(store.TryGetPath(sessionA, artifact.ArtifactId, out var path));
        Assert.AreEqual(full, path);

        Assert.IsFalse(store.Release(sessionB, artifact.ArtifactId));
        Assert.IsTrue(store.Release(sessionA, artifact.ArtifactId));
        Assert.IsFalse(store.TryGetPath(sessionA, artifact.ArtifactId, out _));
    }

    private sealed class TempDir : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "pjfc-artifact-" + Guid.NewGuid().ToString("N"));
        public TempDir() => Directory.CreateDirectory(Path);
        public void Dispose() { if (Directory.Exists(Path)) Directory.Delete(Path, recursive: true); }
    }
}
