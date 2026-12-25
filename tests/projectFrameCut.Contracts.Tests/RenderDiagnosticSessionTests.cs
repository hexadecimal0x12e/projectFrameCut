using projectFrameCut.Render.Diagnostics;

namespace projectFrameCut.Render.Contracts.Tests;

[TestClass]
public sealed class RenderDiagnosticSessionTests
{
    [TestMethod]
    public async Task StoreWritesListsAndReadsManifestAndSortedFrames()
    {
        using var dir = new TempDir();
        var root = RenderDiagnosticStore.GetDefaultRoot(dir.Path);
        var logFile = Path.Combine(dir.Path, "temp.log");
        File.WriteAllText(logFile, "sample diagnostic log\n");

        var manifest = new RenderDiagnosticManifest
        {
            SessionId = "20261225-000000_abcd1234",
            StartedAtUtc = new DateTime(2026, 12, 25, 0, 0, 0, DateTimeKind.Utc),
            Status = RenderDiagnosticStatus.Completed,
            ProjectName = "DiagProject",
            Summary = new RenderDiagnosticSummary { TotalMs = 1234.5, TotalFrames = 2, AverageFps = 60, AverageFrameMs = 16.6 },
            RenderOptions = new RenderDiagnosticRenderOptions { TargetWidth = 1920, TargetHeight = 1080 },
        };
        var frames = new RenderDiagnosticFrame[]
        {
            new() { FrameIndex = 5, Succeeded = true, RenderMs = 10 },
            new() { FrameIndex = 2, Succeeded = false, RenderMs = 20 },
        };

        var sessionDir = await RenderDiagnosticStore.WriteSessionAsync(root, manifest, frames, lifecycleCsvPath: null, logPath: logFile, CancellationToken.None);

        var sessions = await RenderDiagnosticStore.ListSessionsAsync(root);
        Assert.HasCount(1, sessions);
        Assert.AreEqual(manifest.SessionId, sessions[0].SessionId);
        Assert.AreEqual("DiagProject", sessions[0].ProjectName);
        Assert.AreEqual(2, sessions[0].FrameCount);

        var readManifest = await RenderDiagnosticStore.ReadManifestAsync(sessionDir);
        Assert.IsNotNull(readManifest);
        Assert.AreEqual(2, readManifest.FrameCount);
        Assert.AreEqual(1, readManifest.SucceededFrameCount);
        Assert.IsTrue(readManifest.Artifacts.Any(a => a.Kind == "frames"));
        Assert.IsTrue(readManifest.Artifacts.Any(a => a.Kind == "log"));

        var readFrames = await RenderDiagnosticStore.ReadFramesAsync(sessionDir);
        Assert.HasCount(2, readFrames);
        Assert.AreEqual(2u, readFrames[0].FrameIndex);
        Assert.AreEqual(5u, readFrames[1].FrameIndex);
    }

    [TestMethod]
    public async Task StoreReturnsEmptyForMissingDirectoryAndRejectsUnknownSchema()
    {
        using var dir = new TempDir();
        Assert.HasCount(0, await RenderDiagnosticStore.ListSessionsAsync(Path.Combine(dir.Path, "missing")));

        var sessionDir = Path.Combine(dir.Path, "bad-schema");
        Directory.CreateDirectory(sessionDir);
        File.WriteAllText(Path.Combine(sessionDir, RenderDiagnosticStore.ManifestFileName), """{"SchemaVersion":999,"SessionId":"bad"}""");

        Assert.IsNull(await RenderDiagnosticStore.ReadManifestAsync(sessionDir));
    }

    private sealed class TempDir : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "pjfc-diag-" + Guid.NewGuid().ToString("N"));
        public TempDir() => Directory.CreateDirectory(Path);
        public void Dispose() { if (Directory.Exists(Path)) Directory.Delete(Path, recursive: true); }
    }
}
