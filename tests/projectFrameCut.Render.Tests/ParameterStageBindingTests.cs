using projectFrameCut.Drawing.Base;
using projectFrameCut.Render.ClipsAndTracks;
using projectFrameCut.Render.Effect;
using projectFrameCut.Render.RenderAPIBase.ClipAndTrack;
using projectFrameCut.Render.RenderAPIBase.EffectAndMixture;
using projectFrameCut.Render.Rendering;
using projectFrameCut.Shared;

namespace projectFrameCut.Render.Contracts.Tests;

[TestClass]
public sealed class ParameterStageBindingTests
{
    private const uint Duration = 10;

    private static SolidColorClip CreateClip()
        => new()
        {
            Id = Guid.NewGuid(),
            Name = "clip",
            StartFrame = 0,
            Duration = Duration,
            LayerIndex = 0,
            ExtraData = [],
            R = ushort.MaxValue,
            G = 0,
            B = 0,
            A = 1,
            UseFixedOutputSize = true,
            OutputWidth = 8,
            OutputHeight = 8,
            targetWidth = 8,
            targetHeight = 8,
        };

    private static ClipArgumentProvider Resolve(SolidColorClip clip)
    {
        var arguments = new ClipArgumentProvider();
        arguments.Attach(clip);
        Dictionary<Guid, IEffectProvider> providers = new() { [arguments.Id] = arguments };
        clip.EffectProvidersInstances = providers.Values.ToArray();
        var effects = EffectBindingHelper.RebuildAllEffects(providers, null, clip)
            ?? throw new InvalidOperationException("The clip effects were not rebuilt.");
        clip.EffectsInstances = effects.Values.Where(e => e.Enabled).ToArray();
        return arguments;
    }

    [TestMethod]
    public void OpacityParameterBindingReachesTheFrameCopy()
    {
        using var clip = CreateClip();
        var arguments = Resolve(clip);

        arguments.SetFieldBinding(nameof(IClip.Opacity), ValueProviderFrameContext.BuiltInProgressProviderId);

        var frame = ClipArgumentBinding.InitializeFrame(clip, 5);
        Assert.AreEqual(0.5f, frame.Opacity, 0.001f);
        Assert.AreEqual(1f, clip.Opacity, 0.001f);
    }

    [TestMethod]
    public void OpacityParameterBindingIsPartOfTheClipAndTimelineHashes()
    {
        using var clip = CreateClip();
        var arguments = Resolve(clip);

        var clipBefore = FrameHashHelper.GetClipHash([clip], clip, 5);
        var timelineBefore = FrameHashHelper.GetFrameHash([clip], 5);
        arguments.SetFieldBinding(nameof(IClip.Opacity), ValueProviderFrameContext.BuiltInProgressProviderId);
        var clipAfter = FrameHashHelper.GetClipHash([clip], clip, 5);
        var timelineAfter = FrameHashHelper.GetFrameHash([clip], 5);

        Assert.IsTrue(clipBefore.CanReuse, $"{nameof(clipBefore)}: {clipBefore}");
        Assert.IsTrue(timelineBefore.CanReuse, $"{nameof(timelineBefore)}: {timelineBefore}");
        Assert.AreNotEqual(clipBefore.Hash, clipAfter.Hash);
        Assert.AreNotEqual(timelineBefore.Hash, timelineAfter.Hash);
    }

    [TestMethod]
    public void OpacityParameterBindingAffectsComposedTimelinePictures()
    {
        using var clip = CreateClip();
        var arguments = Resolve(clip);
        arguments.SetFieldBinding(nameof(IClip.Opacity), ValueProviderFrameContext.BuiltInProgressProviderId);

        var frames = Timeline.GetFramesInOneFrame([clip], 5, 8, 8, IPicture.PicturePixelMode.BytePicture, 8, 8).ToArray();
        Assert.AreEqual(1, frames.Length);
        Assert.AreEqual(0.5f, frames[0].ParentClip.Opacity, 0.001f);
        using var picture = Timeline.MixtureLayers(frames, 5, 8, 8, (int)IPicture.PicturePixelMode.BytePicture,
            transparentBackground: true, disposeIntermediateFrames: true);
        byte red = ((IPicture<byte>)picture).r[4];
        Assert.IsTrue(red is > 100 and < 160, $"Expected the frame to be about half opacity but red was {red}.");
    }
}
