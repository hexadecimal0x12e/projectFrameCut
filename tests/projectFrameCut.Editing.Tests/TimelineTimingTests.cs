using projectFrameCut.Editing;
using projectFrameCut.Render.RenderAPIBase.ClipAndTrack;
using projectFrameCut.Render.RenderAPIBase.EffectAndMixture;

namespace projectFrameCut.Editing.Tests;

[TestClass]
public sealed class TimelineTimingTests
{
    [TestMethod]
    public void ResolveStartAvoidsNeighborsAndIgnoresZeroDuration()
    {
        var neighbors = new (uint Start, uint Duration)[]
        {
            (10, 20),
            (40, 0),
            (50, 10),
        };

        Assert.AreEqual(0u, TimelineTiming.ResolveStart(0, 10, neighbors));
        Assert.AreEqual(30u, TimelineTiming.ResolveStart(20, 10, neighbors));
        Assert.AreEqual(40u, TimelineTiming.ResolveStart(40, 10, neighbors));
        Assert.AreEqual(35u, TimelineTiming.ResolveStart(35, 15, neighbors));
        Assert.AreEqual(35u, TimelineTiming.ResolveStart(36, 15, neighbors));
    }

    [TestMethod]
    public void ResolveStartClampsToValidRange()
    {
        Assert.AreEqual(uint.MaxValue - 10, TimelineTiming.ResolveStart(uint.MaxValue, 10, []));
    }

    [TestMethod]
    public void ResolveMoveAvoidsObstaclesAcrossMovingClips()
    {
        var moving = new TimelinePosition[]
        {
            new(Track: 0, SubLayer: 0, Start: 10, Duration: 10),
            new(Track: 1, SubLayer: 0, Start: 50, Duration: 10),
        };
        var occupied = new TimelinePosition[]
        {
            new(Track: 0, SubLayer: 0, Start: 15, Duration: 10),
            new(Track: 1, SubLayer: 0, Start: 55, Duration: 0), // zero duration ignored
            new(Track: 0, SubLayer: 1, Start: 10, Duration: 20), // different sublayer ignored
        };

        var delta = TimelineTiming.ResolveMove(moving, occupied);
        Assert.AreEqual(-5L, delta);
    }

    [TestMethod]
    public void ResolveMoveClampsToNonNegativeStart()
    {
        var moving = new TimelinePosition[] { new(0, 0, Start: 5, Duration: 10) };
        var occupied = new TimelinePosition[] { new(0, 0, Start: 0, Duration: 20) };

        var delta = TimelineTiming.ResolveMove(moving, occupied);
        Assert.AreEqual(15L, delta);
    }

    [TestMethod]
    public void SplitNormalClipProducesAdjacentParts()
    {
        var clip = new ClipPlacement(Start: 10, Length: 100, SourceStart: 20);
        var (left, right) = TimelineTiming.Split(clip, frame: 40, speed: null, available: null);

        Assert.AreEqual(new ClipPlacement(10, 30, 20), left);
        Assert.AreEqual(new ClipPlacement(40, 70, 50), right);
    }

    [TestMethod]
    public void SplitReverseSpeedSwapsSourceSegments()
    {
        var clip = new ClipPlacement(Start: 10, Length: 100, SourceStart: 20);
        var speed = new ReverseSpeedVarianceProvider();

        var (left, right) = TimelineTiming.Split(clip, frame: 40, speed: speed, available: null);

        Assert.AreEqual(new ClipPlacement(10, 30, 90), left);
        Assert.AreEqual(new ClipPlacement(40, 70, 20), right);
    }

    [TestMethod]
    public void SplitRejectsBoundaryAndTooShortClips()
    {
        var clip = new ClipPlacement(Start: 10, Length: 10, SourceStart: 0);
        Assert.ThrowsExactly<ArgumentException>(() => TimelineTiming.Split(clip, 10, null, null));
        Assert.ThrowsExactly<ArgumentException>(() => TimelineTiming.Split(clip, 20, null, null));
        Assert.ThrowsExactly<ArgumentException>(() => TimelineTiming.Split(new(0, 1, 0), 0, null, null));
    }

    [TestMethod]
    public void TrimClampsToLeftAndRightNeighborsAndSourceLength()
    {
        var clip = new ClipPlacement(Start: 20, Length: 30, SourceStart: 10);
        var neighbors = new (uint Start, uint Duration)[]
        {
            (0, 15),   // left limit = 15
            (60, 20),  // right limit = 60
        };

        var trimmedLeft = TimelineTiming.Trim(clip, boundary: 5, left: true, canExtendRight: false,
            sourceLength: 100, speed: null, availableSourceLength: s => 100u - s, neighbors: neighbors);
        Assert.AreEqual(new ClipPlacement(Start: 15, Length: 35, SourceStart: 5), trimmedLeft);

        var trimmedRight = TimelineTiming.Trim(clip, boundary: 100, left: false, canExtendRight: false,
            sourceLength: 100, speed: null, availableSourceLength: s => 100u - s, neighbors: neighbors);
        Assert.AreEqual(new ClipPlacement(Start: 20, Length: 40, SourceStart: 10), trimmedRight);
    }

    [TestMethod]
    public void TrimRespectsSourceLengthWhenNotExtendable()
    {
        var clip = new ClipPlacement(Start: 0, Length: 20, SourceStart: 40);
        var trimmed = TimelineTiming.Trim(clip, boundary: 100, left: false, canExtendRight: false,
            sourceLength: 50, speed: null, availableSourceLength: s => s < 50 ? 50u - s : 0u, neighbors: []);

        Assert.AreEqual(new ClipPlacement(Start: 0, Length: 10, SourceStart: 40), trimmed);
    }

    [TestMethod]
    public void TrimReturnsUnchangedWhenBoundaryMatchesCurrentEdge()
    {
        var clip = new ClipPlacement(Start: 10, Length: 20, SourceStart: 5);
        Assert.AreEqual(clip, TimelineTiming.Trim(clip, 10, true, false, 100, null, _ => 100, []));
        Assert.AreEqual(clip, TimelineTiming.Trim(clip, 30, false, false, 100, null, _ => 100, []));
    }

    [TestMethod]
    public void TrackIndicesReindexesMainAndSubTracksSeparately()
    {
        var sub = ClipLayerOrder.SubTrackOffset;
        var map = TimelineTiming.TrackIndices([5, 2, 5, sub + 10, sub + 3]);

        Assert.AreEqual(0, map[2]);
        Assert.AreEqual(1, map[5]);
        Assert.AreEqual(sub, map[sub + 3]);
        Assert.AreEqual(sub + 1, map[sub + 10]);
    }
}
