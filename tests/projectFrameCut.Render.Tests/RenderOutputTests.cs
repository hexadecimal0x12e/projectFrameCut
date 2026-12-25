using Microsoft.VisualStudio.TestTools.UnitTesting;
using projectFrameCut.Drawing.Base;
using projectFrameCut.Drawing.Base.Picture;
using projectFrameCut.Drawing.Base.ReadWriteConvert;
using projectFrameCut.Render.ClipsAndTracks;
using projectFrameCut.Render.Rendering;
using projectFrameCut.Render.RenderAPIBase.ClipAndTrack;
using projectFrameCut.Render.RenderAPIBase.EffectAndMixture;
using projectFrameCut.Shared;

namespace projectFrameCut.Render.Contracts.Tests;

[TestClass]
public sealed class RenderOutputTests
{
    [TestMethod]
    public void MarkerCompositionCapturesTheLowerCompositionWithoutBlendingIt()
    {
        var bottom = SolidClip(100, 10, 10, layer: 0);
        var marker = Marker(Guid.NewGuid(), layer: 1);
        var top = SolidClip(10, 10, 100, layer: 2);
        using var host = new FakeHost();
        using var composer = new RenderComposer(null);
        composer.Initialize(new()
        {
            StartFrame = 0,
            Duration = 1,
            TargetWidth = 2,
            TargetHeight = 1,
            ProjectRelativeWidth = 2,
            ProjectRelativeHeight = 1,
            Clips = [bottom, marker, top],
            RenderOutputs = host,
        }, CancellationToken.None);

        Guid[] ids = [bottom.Id, marker.Id, top.Id];
        using var inputs = new MemoryStream();
        composer.RegisterFrame(new(0, ids, 1, inputs), CancellationToken.None);
        composer.Submit(0, bottom.Id, Content(bottom, 100, 10, 10));
        composer.Submit(0, marker.Id, null);
        composer.Submit(0, top.Id, Content(top, 10, 10, 100));
        composer.CompleteAsync(CancellationToken.None).GetAwaiter().GetResult();

        Assert.AreEqual(1, host.Captures.Count);
        Assert.AreEqual((byte)100, host.Captures[0].Red);
        Assert.AreEqual((byte)10, host.Captures[0].Green);
        Assert.AreEqual((byte)10, host.Captures[0].Blue);
    }

    [TestMethod]
    public void SameOutputOverlappingMarkersUseTheFirstCompositionCandidate()
    {
        Guid outputId = Guid.NewGuid();
        var first = Marker(outputId, layer: 0);
        var second = Marker(outputId, layer: 1);
        var sink = new FakeSink();
        using var coordinator = new RenderOutputCoordinator([first, second], Options(outputId, sink));

        using var firstLower = SolidPicture(200, 0, 0);
        using var secondLower = SolidPicture(0, 200, 0);
        coordinator.Capture(first, 0, firstLower, CancellationToken.None);
        coordinator.Capture(second, 0, secondLower, CancellationToken.None);
        coordinator.FrameComposed(0);
        coordinator.CompleteAsync(CancellationToken.None).GetAwaiter().GetResult();

        Assert.AreEqual(1, sink.Colors.Count);
        Assert.AreEqual((byte)200, sink.Colors[0].Red);
        Assert.AreEqual((byte)0, sink.Colors[0].Green);
    }

    [TestMethod]
    public void MultipleOutputsWriteIndependentSinks()
    {
        Guid outputA = Guid.NewGuid();
        Guid outputB = Guid.NewGuid();
        var markerA = Marker(outputA, layer: 0, "a.mp4");
        var markerB = Marker(outputB, layer: 1, "b.mp4");
        var sinks = new Dictionary<Guid, FakeSink>();
        var options = Options(outputA, null) with
        {
            SinkFactory = target =>
            {
                var sink = new FakeSink();
                sinks[target.OutputId] = sink;
                return sink;
            },
        };
        using var coordinator = new RenderOutputCoordinator([markerA, markerB], options);

        using var red = SolidPicture(180, 0, 0);
        using var blue = SolidPicture(0, 0, 180);
        coordinator.Capture(markerA, 0, red, CancellationToken.None);
        coordinator.Capture(markerB, 0, blue, CancellationToken.None);
        coordinator.FrameComposed(0);
        coordinator.CompleteAsync(CancellationToken.None).GetAwaiter().GetResult();

        Assert.AreEqual(2, sinks.Count);
        Assert.AreEqual((byte)180, sinks[outputA].Colors.Single().Red);
        Assert.AreEqual((byte)180, sinks[outputB].Colors.Single().Blue);
    }

    [TestMethod]
    public void OutputSettingsRoundTripAndFallbackPathAreStable()
    {
        var data = new Dictionary<string, object>();
        var id = Guid.NewGuid();
        var settings = new RenderOutputSettings
        {
            OutputId = id,
            Name = "My Output",
            OutputPath = "cache/render/multiOutput/custom.mp4",
            FollowMainOutput = false,
            Width = 1279,
            Height = 719,
            Enabled = true,
            IncludeAudio = false,
        };
        settings.WriteTo(data);
        var read = RenderOutputSettings.FromExtraData(data);
        Assert.AreEqual(id, read.OutputId);
        Assert.AreEqual("My Output", read.Name);
        Assert.AreEqual("cache/render/multiOutput/custom.mp4", read.OutputPath);
        Assert.IsFalse(read.FollowMainOutput);
        Assert.IsFalse(read.IncludeAudio);
        Assert.AreEqual((1280, 720), read.ResolveSize(1920, 1080));

        var resolved = read.ResolveOutputPath("/tmp/project", "ignored");
        Assert.IsTrue(resolved.EndsWith("custom.mp4", StringComparison.OrdinalIgnoreCase));
    }

    private static RenderOutputClip Marker(Guid outputId, uint layer, string? path = null)
    {
        var marker = new RenderOutputClip
        {
            Id = Guid.NewGuid(),
            Name = "marker",
            StartFrame = 0,
            Duration = 1,
            LayerIndex = layer,
            ExtraData = new(),
        };
        new RenderOutputSettings
        {
            OutputId = outputId,
            Name = "marker",
            OutputPath = path ?? string.Empty,
            FollowMainOutput = true,
            Enabled = true,
        }.WriteTo(marker.ExtraData);
        return marker;
    }

    private static RenderOutputRenderOptions Options(Guid outputId, IRenderOutputSink? sink)
    {
        string root = Path.Combine(Path.GetTempPath(), "projectFrameCut-render-output-tests", Guid.NewGuid().ToString("N"));
        return new RenderOutputRenderOptions(
            0,
            1,
            1,
            2,
            1,
            root,
            Path.Combine(root, "captures"),
            Path.Combine(root, "video"),
            null,
            30,
            "libx264",
            "AV_PIX_FMT_YUV420P",
            false,
            null,
            new VfdV2PictureEncoder(VfdCompression.Zstandard, System.IO.Compression.CompressionLevel.Fastest),
            false,
            false,
            null,
            SinkFactory: sink is null ? null : _ => sink);
    }

    private static SolidColorClip SolidClip(ushort r, ushort g, ushort b, uint layer)
        => new()
        {
            Id = Guid.NewGuid(),
            Name = "solid",
            StartFrame = 0,
            Duration = 1,
            LayerIndex = layer,
            R = r,
            G = g,
            B = b,
            A = 1,
            ExtraData = new(),
        };

    private static RenderClipContent Content(IClip clip, byte r, byte g, byte b)
        => new(clip, PictureFP16.GenerateSolidColor(2, 1, (Half)((float)r / 255f), (Half)((float)g / 255f), (Half)((float)b / 255f), Half.One),
            new ClipPositionTuple(0, 0, 2, 1, false), false);

    private static IPicture SolidPicture(byte r, byte g, byte b)
        => PictureFP16.GenerateSolidColor(2, 1, (Half)((float)r / 255f), (Half)((float)g / 255f), (Half)((float)b / 255f), Half.One);

    private sealed record Captured(byte Red, byte Green, byte Blue);

    private sealed class FakeHost : IRenderOutputHost, IDisposable
    {
        public List<Captured> Captures { get; } = [];
        public bool IsEnabled => true;
        public bool Contains(Guid markerId) => true;
        public void Capture(IClip marker, uint frame, IPicture lower, CancellationToken token)
        {
            using var picture = EffectPictureProcessing.Materialize(EffectPictureProcessing.Copy(lower));
            Captures.Add(Read(picture));
        }
        public void FrameComposed(uint frame) { }
        public void FlushFrame(uint frame, CancellationToken token) { }
        public bool HasAllCapturesForFrame(uint frame) => true;
        public Task CompleteAsync(CancellationToken token) => Task.CompletedTask;
        public void Abort() { }
        public void Dispose() { }
    }

    private sealed class FakeSink : IRenderOutputSink
    {
        public List<Captured> Colors { get; } = [];
        public int WrittenFrames => Colors.Count;
        public void Append(IPicture picture, IAudioSamples<float>? audio, CancellationToken token)
        {
            using (picture) Colors.Add(Read(picture));
        }
        public Task CompleteAsync(CancellationToken token) => Task.CompletedTask;
        public void Abort() { }
    }

    private static Captured Read(IPicture picture)
    {
        var channels = new PictureReadChannels<Half>((IPicture<Half>)picture);
        return new((byte)Math.Clamp((int)((float)channels.Red[0] * 255f + 0.5f), 0, 255),
            (byte)Math.Clamp((int)((float)channels.Green[0] * 255f + 0.5f), 0, 255),
            (byte)Math.Clamp((int)((float)channels.Blue[0] * 255f + 0.5f), 0, 255));
    }
}



