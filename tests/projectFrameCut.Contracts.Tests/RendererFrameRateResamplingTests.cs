using System.Collections.Concurrent;
using projectFrameCut.Drawing.Base;
using projectFrameCut.Drawing.Base.Picture;
using projectFrameCut.Render.Benchmark;
using projectFrameCut.Render.ClipsAndTracks;
using projectFrameCut.Render.RenderAPIBase.Context;
using projectFrameCut.Render.RenderAPIBase.Sources;
using projectFrameCut.Render.Rendering;

namespace projectFrameCut.Render.Contracts.Tests;

[TestClass]
[DoNotParallelize]
public sealed class RendererFrameRateResamplingTests
{
    [TestMethod]
    public async Task LowerOutputFpsSkipsRenderingUnneededSourceFramesByDefault()
    {
        var rendered = new ConcurrentQueue<uint>();
        var written = new List<int>();
        using var clip = CreateClip(frame =>
        {
            rendered.Enqueue(frame);
            return PictureFP16.GenerateSolidColor(2, 1, (Half)(frame / 10.0), Half.Zero, Half.Zero, Half.One);
        }, duration: 6);
        var writer = CreateWriter(fps: 30);
        writer.OnFrameWrite += (_, picture) => written.Add((int)Math.Round((double)((IPicture<Half>)picture).r[0] * 10.0));
        using var builder = new VideoBuilder(writer) { StartFrame = 0, Duration = uint.MaxValue, BlockWrite = true };
        var renderer = new Renderer
        {
            Clips = [clip],
            builder = builder,
            StartFrame = 0,
            Duration = 6,
            SourceFrameRate = 60,
            OutputFrameRate = 30,
            RenderSkippedFrames = false,
            Use16Bit = false,
            MaxThreads = 1,
        };

        try
        {
            renderer.PrepareRender(default);
            Assert.AreEqual(3u, renderer.OutputDuration);
            await renderer.GoRender(default);

            CollectionAssert.AreEqual(new uint[] { 0, 2, 4 }, rendered.ToArray());
            CollectionAssert.AreEqual(new[] { 0, 2, 4 }, written);
            Assert.AreEqual(3, renderer.CurrentFinished);
            Assert.AreEqual(1d, renderer.Progress, 1e-6);
        }
        finally { IRenderContext.Current = null; }
    }

    [TestMethod]
    [DataRow(1)]
    [DataRow(2)]
    public async Task LowerOutputFpsCanKeepRenderingSkippedFramesWithoutWritingThem(int maxThreads)
    {
        var rendered = new ConcurrentQueue<uint>();
        var written = new List<int>();
        using var clip = CreateClip(frame =>
        {
            rendered.Enqueue(frame);
            return PictureFP16.GenerateSolidColor(2, 1, (Half)(frame / 10.0), Half.Zero, Half.Zero, Half.One);
        }, duration: 6);
        var writer = CreateWriter(fps: 30);
        writer.OnFrameWrite += (_, picture) => written.Add((int)Math.Round((double)((IPicture<Half>)picture).r[0] * 10.0));
        using var builder = new VideoBuilder(writer) { StartFrame = 0, Duration = uint.MaxValue, BlockWrite = true };
        var renderer = new Renderer
        {
            Clips = [clip],
            builder = builder,
            StartFrame = 0,
            Duration = 6,
            SourceFrameRate = 60,
            OutputFrameRate = 30,
            RenderSkippedFrames = true,
            Use16Bit = false,
            MaxThreads = maxThreads,
        };

        try
        {
            renderer.PrepareRender(default);
            Assert.AreEqual(3u, renderer.OutputDuration);
            await renderer.GoRender(default);

            CollectionAssert.AreEqual(new uint[] { 0, 1, 2, 3, 4, 5 }, rendered.OrderBy(x => x).ToArray());
            CollectionAssert.AreEqual(new[] { 0, 2, 4 }, written);
            Assert.AreEqual(3, renderer.CurrentFinished);
            Assert.AreEqual(1d, renderer.Progress, 1e-6);
        }
        finally { IRenderContext.Current = null; }
    }

    [TestMethod]
    [DataRow(1)]
    [DataRow(2)]
    public async Task HigherOutputFpsDuplicatesFramesToPreserveDuration(int maxThreads)
    {
        var rendered = new ConcurrentQueue<uint>();
        var written = new List<int>();
        using var clip = CreateClip(frame =>
        {
            rendered.Enqueue(frame);
            return PictureFP16.GenerateSolidColor(2, 1, (Half)(frame / 10.0), Half.Zero, Half.Zero, Half.One);
        }, duration: 3);
        var writer = CreateWriter(fps: 60);
        writer.OnFrameWrite += (_, picture) => written.Add((int)Math.Round((double)((IPicture<Half>)picture).r[0] * 10.0));
        using var builder = new VideoBuilder(writer) { StartFrame = 0, Duration = uint.MaxValue, BlockWrite = true };
        var renderer = new Renderer
        {
            Clips = [clip],
            builder = builder,
            StartFrame = 0,
            Duration = 3,
            SourceFrameRate = 30,
            OutputFrameRate = 60,
            Use16Bit = false,
            MaxThreads = maxThreads,
        };

        try
        {
            renderer.PrepareRender(default);
            Assert.AreEqual(6u, renderer.OutputDuration);
            await renderer.GoRender(default);

            CollectionAssert.AreEqual(new[] { 0, 0, 1, 1, 2, 2 }, written);
            Assert.AreEqual(6, renderer.CurrentFinished);
            Assert.AreEqual(1d, renderer.Progress, 1e-6);
        }
        finally { IRenderContext.Current = null; }
    }

    [TestMethod]
    public async Task MatchingFpsKeepsOneToOneFrameMapping()
    {
        var rendered = new ConcurrentQueue<uint>();
        var written = new List<int>();
        using var clip = CreateClip(frame =>
        {
            rendered.Enqueue(frame);
            return PictureFP16.GenerateSolidColor(2, 1, (Half)(frame / 10.0), Half.Zero, Half.Zero, Half.One);
        }, duration: 4);
        var writer = CreateWriter(fps: 60);
        writer.OnFrameWrite += (_, picture) => written.Add((int)Math.Round((double)((IPicture<Half>)picture).r[0] * 10.0));
        using var builder = new VideoBuilder(writer) { StartFrame = 0, Duration = uint.MaxValue, BlockWrite = true };
        var renderer = new Renderer
        {
            Clips = [clip],
            builder = builder,
            StartFrame = 0,
            Duration = 4,
            SourceFrameRate = 60,
            OutputFrameRate = 60,
            Use16Bit = false,
            MaxThreads = 1,
        };

        try
        {
            renderer.PrepareRender(default);
            Assert.AreEqual(4u, renderer.OutputDuration);
            await renderer.GoRender(default);

            CollectionAssert.AreEqual(new uint[] { 0, 1, 2, 3 }, rendered.ToArray());
            CollectionAssert.AreEqual(new[] { 0, 1, 2, 3 }, written);
        }
        finally { IRenderContext.Current = null; }
    }

    private static BlackholeVideoWriter CreateWriter(int fps) => new()
    {
        Width = 2,
        Height = 1,
        FramePerSecond = fps,
        PixelFormat = "AV_PIX_FMT_RGB24",
        OutputPath = "unused",
    };

    private static VirtualSourceVideoClip CreateClip(Func<uint, IPicture> generate, uint duration) => new()
    {
        Id = Guid.NewGuid(),
        Name = "clip",
        StartFrame = 0,
        Duration = duration,
        FrameTime = 1f / 30,
        TargetWidth = 2,
        TargetHeight = 1,
        VirtualSource = new DelegateVideoSource(generate),
    };

    private sealed class DelegateVideoSource(Func<uint, IPicture> generate) : IVirtualVideoSource
    {
        public bool IsDeterministic => false;
        public string TypeName => nameof(DelegateVideoSource);
        public void Init(int width, int height, int fps, uint duration, IPicture.PicturePixelMode mode) { }
        public IPicture Generate(uint frame, bool hasAlpha) => generate(frame);
        public void Dispose() { }
    }
}
