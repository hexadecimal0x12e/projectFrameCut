using projectFrameCut.Render.Contracts;
using projectFrameCut.Render.RPCProtocol;

namespace projectFrameCut.Render.Contracts.Tests;

[TestClass]
public sealed class RenderBackendCatalogAndPreviewTests
{
    [TestMethod]
    public async Task DispatchReturnsCapabilitiesAndHandlesMissingSessionAndUnsupportedOperation()
    {
        await using var service = new RenderBackendService();

        var capsResp = await service.DispatchAsync(Request(RenderOperation.GetCapabilities, new EmptyRequest()));
        Assert.IsNull(capsResp.Error);
        Assert.IsNotNull(RenderRpcSerializer.Deserialize<RenderCapabilities>(capsResp.Payload));

        var missingTimeline = await service.DispatchAsync(Request(RenderOperation.GetTimeline, new SessionRequest
        {
            SessionId = Guid.NewGuid(),
        }));
        Assert.AreEqual(RenderErrorCode.SessionNotFound, missingTimeline.Error?.Code);

        var releaseResp = await service.DispatchAsync(Request(RenderOperation.ReleaseArtifact, new ArtifactRequest
        {
            SessionId = Guid.NewGuid(),
            ArtifactId = Guid.NewGuid(),
        }));
        Assert.AreEqual(RenderErrorCode.SessionNotFound, releaseResp.Error?.Code);

        var badProtocol = await service.DispatchAsync(new RenderRequestEnvelope
        {
            RequestId = Guid.NewGuid(),
            ProtocolVersion = RenderProtocol.CurrentVersion + 100,
            Operation = RenderOperation.GetCapabilities,
            Payload = RenderRpcSerializer.Serialize(new EmptyRequest()),
        });
        Assert.AreEqual(RenderErrorCode.ProtocolMismatch, badProtocol.Error?.Code);

        var unsupported = await service.DispatchAsync(new RenderRequestEnvelope
        {
            RequestId = Guid.NewGuid(),
            Operation = (RenderOperation)99999,
            Payload = [],
        });
        Assert.AreEqual(RenderErrorCode.Unsupported, unsupported.Error?.Code);
    }

    [TestMethod]
    public async Task OpenProjectExposesTimelineSnapshot()
    {
        using var dir = new TempDir();
        await using var service = new RenderBackendService();
        var sessionId = Guid.NewGuid();

        var openResp = await service.DispatchAsync(Request(RenderOperation.OpenProject, new OpenProjectRequest
        {
            SessionId = sessionId,
            ProjectRoot = dir.Path,
            TimelineJson = "{\"Clips\":[],\"SoundTracks\":[],\"Duration\":42}",
        }));
        Assert.IsNull(openResp.Error);

        var timelineResp = await service.DispatchAsync(Request(RenderOperation.GetTimeline, new SessionRequest
        {
            SessionId = sessionId,
        }));
        Assert.IsNull(timelineResp.Error);
        Assert.AreEqual(42u, RenderRpcSerializer.Deserialize<TimelineSnapshot>(timelineResp.Payload).Duration);
    }

    private static RenderRequestEnvelope Request<T>(RenderOperation operation, T payload) => new()
    {
        RequestId = Guid.NewGuid(),
        Operation = operation,
        Payload = RenderRpcSerializer.Serialize(payload),
    };

    private sealed class TempDir : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "pjfc-rb-" + Guid.NewGuid().ToString("N"));
        public TempDir() => Directory.CreateDirectory(Path);
        public void Dispose() { if (Directory.Exists(Path)) Directory.Delete(Path, recursive: true); }
    }
}
