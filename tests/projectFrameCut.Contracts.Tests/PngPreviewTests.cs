using projectFrameCut.Render.Contracts;
using projectFrameCut.Render.RPCProtocol;

namespace projectFrameCut.Render.Contracts.Tests;

[TestClass]
public sealed class PngPreviewTests
{
    [TestMethod]
    public async Task ServerConvertsCachedVfdToReusableProjectPng()
    {
        using var files = new ProjectExternalSourceTests.SourceFiles();
        var root = files.Directory("project");
        await using var service = new RenderBackendService();
        await using var client = new RenderClient(new DirectRenderTransport(service), "png-preview-test");
        var session = await client.OpenProjectAsync(new()
        {
            ProjectRoot = root, ProjectWidth = 3, ProjectHeight = 2,
            TimelineJson = "{\"Clips\":[],\"SoundTracks\":[],\"Duration\":1}",
        });
        var request = new TimelineFrameRequest { SessionId = session.SessionId, Width = 3, Height = 2 };
        var vfd = await client.RenderTimelineFrameAsync(request);
        request.PreferredPixelFormat = PreviewPixelFormat.PngImage;
        var png = await client.RenderTimelineFrameAsync(request);
        Assert.IsTrue(png.CacheHit);
        Assert.AreEqual("image/png", png.MediaType);
        Assert.AreEqual(PreviewPixelFormat.EncodedImage, png.PixelFormat);
        Assert.AreEqual(3, png.Width);
        Assert.AreEqual(2, png.Height);
        Assert.AreEqual(Path.ChangeExtension(vfd.ProjectRelativePath, ".png"), png.ProjectRelativePath);
        var path = Path.Combine(root, png.ProjectRelativePath);
        CollectionAssert.AreEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }, File.ReadAllBytes(path)[..8]);
        var timestamp = File.GetLastWriteTimeUtc(path);
        await client.ReleaseArtifactAsync(new() { SessionId = session.SessionId, ArtifactId = png.ArtifactId });
        var repeated = await client.RenderTimelineFrameAsync(request);
        Assert.IsTrue(repeated.CacheHit);
        Assert.AreEqual(png.ProjectRelativePath, repeated.ProjectRelativePath);
        Assert.AreEqual(timestamp, File.GetLastWriteTimeUtc(path));
        await client.CloseProjectAsync(session.SessionId);
        Assert.IsTrue(File.Exists(path));
    }

    [TestMethod]
    public async Task FrameSequenceExportsToProjectCacheDirectoryOutsideProjectRoot()
    {
        using var files = new ProjectExternalSourceTests.SourceFiles();
        var root = files.Directory("project");
        await using var service = new RenderBackendService();
        await using var client = new RenderClient(new DirectRenderTransport(service), "frame-sequence-cache-test");
        var session = await client.OpenProjectAsync(new()
        {
            ProjectRoot = root, ProjectWidth = 4, ProjectHeight = 2, FrameRate = 30,
            TimelineJson = "{\"Clips\":[],\"SoundTracks\":[],\"Duration\":2}",
        });
        try
        {
            var job = await client.RenderProjectAsync(new()
            {
                SessionId = session.SessionId,
                ExportFrameSequence = true,
                StartFrame = 0,
                FrameCount = 2,
                Width = 4,
                Height = 2,
                FrameRate = 30,
                FrameSequenceOptions = new FrameSequenceRenderOptions(),
            });
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
            while (job.State is RenderJobState.Queued or RenderJobState.Running)
            {
                Assert.IsTrue(DateTime.UtcNow < deadline, "Frame sequence export timed out.");
                await Task.Delay(50);
                job = await client.GetJobStatusAsync(job.JobId);
            }
            Assert.AreEqual(RenderJobState.Completed, job.State, job.Error?.Message);
            Assert.AreEqual(2, job.FrameArtifacts.Count);

            var cacheRoot = projectFrameCut.Shared.ProjectCachePaths.GetRoot(root);
            Assert.IsFalse(projectFrameCut.Shared.ProjectCachePaths.IsUnder(cacheRoot, root));
            Assert.IsFalse(Directory.Exists(Path.Combine(root, "Temp")));

            for (int i = 0; i < job.FrameArtifacts.Count; i++)
            {
                var artifact = job.FrameArtifacts[i];
                Assert.IsTrue(artifact.ProjectRelativePath.StartsWith($"cache/FrameSequences/{job.JobId:N}/", StringComparison.Ordinal));
                Assert.IsTrue(projectFrameCut.Shared.ProjectCachePaths.IsUnder(artifact.FullPath, cacheRoot));
                Assert.IsFalse(projectFrameCut.Shared.ProjectCachePaths.IsUnder(artifact.FullPath, root));
                Assert.IsTrue(File.Exists(artifact.FullPath));
                CollectionAssert.AreEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }, File.ReadAllBytes(artifact.FullPath)[..8]);
            }
        }
        finally
        {
            await client.CloseProjectAsync(session.SessionId);
            var cacheRoot = projectFrameCut.Shared.ProjectCachePaths.GetRoot(root);
            projectFrameCut.Shared.ProjectCachePaths.Forget(root, releasePinned: true);
            if (Directory.Exists(cacheRoot)) Directory.Delete(cacheRoot, recursive: true);
        }
    }
}
