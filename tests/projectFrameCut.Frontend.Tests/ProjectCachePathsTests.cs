using projectFrameCut.Shared;

namespace projectFrameCut.Frontend.Tests;

[TestClass]
[DoNotParallelize]
public sealed class ProjectCachePathsTests
{
    [TestMethod]
    public void DefaultCacheRootUsesConfiguredUserDataRootAndRejectsMismatch()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "pjfc-cache-tests-" + Guid.NewGuid().ToString("N"));
        var userDataRoot = Path.Combine(tempRoot, "user");
        var basicDataRoot = Path.Combine(tempRoot, "basic");
        var projectRoot = Path.Combine(userDataRoot, "My Drafts", "Sample.pjfc");
        Directory.CreateDirectory(projectRoot);

        try
        {
            ProjectCachePaths.Configure(string.Empty, userDataRoot, overrideRoot: true);

            var expectedCacheRoot = Path.GetFullPath(Path.Combine(userDataRoot, "Caches", "Sample"));
            var configuredCacheRoot = ProjectCachePaths.GetConfiguredRoot(projectRoot, "Sample");
            Assert.AreEqual(expectedCacheRoot, configuredCacheRoot);

            ProjectCachePaths.Bind(projectRoot, expectedCacheRoot, "Sample");
            Assert.AreEqual(expectedCacheRoot, ProjectCachePaths.GetRoot(projectRoot));

            ProjectCachePaths.Forget(projectRoot, releasePinned: true);

            var mismatchedCacheRoot = Path.GetFullPath(Path.Combine(basicDataRoot, "Caches", "Sample"));
            Assert.ThrowsExactly<UnauthorizedAccessException>(() =>
                ProjectCachePaths.Bind(projectRoot, mismatchedCacheRoot, "Sample"));
        }
        finally
        {
            ProjectCachePaths.Forget(projectRoot, releasePinned: true);
            if (Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, recursive: true);
        }
    }
}
