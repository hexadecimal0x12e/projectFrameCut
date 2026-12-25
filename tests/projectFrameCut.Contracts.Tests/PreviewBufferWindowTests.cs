using projectFrameCut.Render.Rendering;

namespace projectFrameCut.Render.Contracts.Tests;

[TestClass]
public sealed class PreviewBufferWindowTests
{
    [TestMethod]
    public void GetFrameBytesMatchesFormulaAndClampsNonPositiveDimensions()
    {
        Assert.AreEqual(9L, PreviewBufferWindow.GetFrameBytes(0, -5));
        // 4 pixels: 4 * 8 + (4 + 7) / 8 = 32 + 1 = 33
        Assert.AreEqual(33L, PreviewBufferWindow.GetFrameBytes(2, 2));
        // 1920*1080 = 2_073_600: *8 = 16_588_800 + 259_200 = 16_848_000
        Assert.AreEqual(16_848_000L, PreviewBufferWindow.GetFrameBytes(1920, 1080));
    }

    [TestMethod]
    public void ObserveShrinksMonotonicallyAndEnforcesMinimumOfOneFrame()
    {
        var window = new PreviewBufferWindow(maxClipBytes: 1000, frameRate: 30);
        Assert.AreEqual(61, window.MaximumFrames);
        Assert.AreEqual(61, window.FrameCount);

        window.Observe(width: 10, height: 10); // 813 bytes/frame -> 1 frame
        Assert.AreEqual(1, window.FrameCount);

        // Smaller subsequent observation must not grow FrameCount back up.
        window.Observe(width: 1, height: 1);
        Assert.AreEqual(1, window.FrameCount);

        // Tiny budget still guarantees at least 1 frame.
        var tiny = new PreviewBufferWindow(maxClipBytes: 1, frameRate: 24);
        tiny.Observe(1920, 1080);
        Assert.AreEqual(1, tiny.FrameCount);
    }

    [TestMethod]
    public void NonPositiveMaxClipBytesFallsBackToDefault64MiB()
    {
        var window = new PreviewBufferWindow(maxClipBytes: 0, frameRate: 30);
        window.Observe(1920, 1080); // ~16.07 MiB/frame -> floor(64 MiB / 16_848_000) = 3
        Assert.AreEqual(3, window.FrameCount);
    }
}
