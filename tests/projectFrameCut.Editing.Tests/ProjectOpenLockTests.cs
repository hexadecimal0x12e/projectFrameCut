using projectFrameCut.Editing;

namespace projectFrameCut.Editing.Tests;

[TestClass]
public sealed class ProjectOpenLockTests
{
    [TestMethod]
    public void AcquireIsExclusiveUntilDisposed()
    {
        using var dir = new TempDir();
        using (var first = ProjectOpenLock.Acquire(dir.Path))
        {
            Assert.IsTrue(first.Protects(dir.Path));
            Assert.ThrowsExactly<ProjectInUseException>(() => ProjectOpenLock.Acquire(dir.Path));
        }

        // After disposal the lock can be acquired again.
        using var second = ProjectOpenLock.Acquire(dir.Path);
        Assert.IsTrue(second.Protects(dir.Path));
    }

    [TestMethod]
    public void CanonicalizeNormalizesTrailingSeparatorsAndRelativeSegments()
    {
        using var dir = new TempDir();
        var sub = Path.Combine(dir.Path, "sub");
        Directory.CreateDirectory(sub);

        var messy = sub + Path.DirectorySeparatorChar + ".." + Path.DirectorySeparatorChar + "sub" + Path.DirectorySeparatorChar;
        Assert.AreEqual(ProjectOpenLock.Canonicalize(sub), ProjectOpenLock.Canonicalize(messy));
    }

    private sealed class TempDir : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "pjfc-lock-" + Guid.NewGuid().ToString("N"));
        public TempDir() => Directory.CreateDirectory(Path);
        public void Dispose() { if (Directory.Exists(Path)) Directory.Delete(Path, recursive: true); }
    }
}
