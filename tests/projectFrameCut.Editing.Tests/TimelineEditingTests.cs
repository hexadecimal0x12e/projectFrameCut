using System.Text.Json;
using projectFrameCut.Editing;
using projectFrameCut.Render.RenderAPIBase.Project;
using projectFrameCut.Shared;

namespace projectFrameCut.Editing.Tests;

[TestClass]
public sealed class TimelineEditingTests
{
    private static ClipDraftDTO MakeClip(Guid id, ClipMode type = ClipMode.VideoClip, uint start = 10, uint duration = 30) => new()
    {
        Id = id,
        Name = "Clip",
        ClipType = type,
        LayerIndex = 0,
        StartFrame = start,
        Duration = duration,
        RelativeStartFrame = 5,
        TargetWidth = 1920,
        TargetHeight = 1080,
        FrameTime = 1f / 60f,
        SourceDuration = 120,
    };

    [TestMethod]
    public void PatchUpdatesAllowedFieldsAndValidatesConstraints()
    {
        var clip = MakeClip(Guid.NewGuid());
        var tracks = new HashSet<int> { 0, 1 };
        using var doc = JsonDocument.Parse("""
        {
          "Name": "Renamed",
          "TrackId": 1,
          "StartFrame": 25,
          "DurationFrames": 40,
          "SourceStartFrame": 2,
          "WidthPixels": 1280,
          "HeightPixels": 720,
          "XPixels": 10,
          "YPixels": 20,
          "SubLayerIndex": 3
        }
        """);

        var patched = TimelineEditing.Patch(clip, doc.RootElement, tracks);

        Assert.AreEqual("Renamed", patched.Name);
        Assert.AreEqual(1u, patched.LayerIndex);
        Assert.AreEqual(25u, patched.StartFrame);
        Assert.AreEqual(40u, patched.Duration);
        Assert.AreEqual(2u, patched.RelativeStartFrame);
        Assert.AreEqual(1280, patched.TargetWidth);
        Assert.AreEqual(720, patched.TargetHeight);
        Assert.AreEqual(10, patched.TargetX);
        Assert.AreEqual(20, patched.TargetY);
        Assert.AreEqual(3u, patched.SubLayerIndex);
    }

    [TestMethod]
    public void PatchRejectsInvalidTrackTimingAndDimensions()
    {
        var clip = MakeClip(Guid.NewGuid());
        var tracks = new HashSet<int> { 0 };

        using var badTrack = JsonDocument.Parse("""{"TrackId": 2}""");
        Assert.ThrowsExactly<ArgumentException>(() => TimelineEditing.Patch(clip, badTrack.RootElement, tracks));

        using var zeroDuration = JsonDocument.Parse("""{"DurationFrames": 0}""");
        Assert.ThrowsExactly<ArgumentException>(() => TimelineEditing.Patch(clip, zeroDuration.RootElement, tracks));

        using var overflow = JsonDocument.Parse($$"""{"StartFrame": {{uint.MaxValue - 1}}, "DurationFrames": 10}""");
        Assert.ThrowsExactly<ArgumentException>(() => TimelineEditing.Patch(clip, overflow.RootElement, tracks));

        using var badWidth = JsonDocument.Parse("""{"WidthPixels": 0}""");
        Assert.ThrowsExactly<ArgumentException>(() => TimelineEditing.Patch(clip, badWidth.RootElement, tracks));

        using var badHeight = JsonDocument.Parse("""{"HeightPixels": -5}""");
        Assert.ThrowsExactly<ArgumentException>(() => TimelineEditing.Patch(clip, badHeight.RootElement, tracks));
    }

    [TestMethod]
    public void NormalizeFrameSemanticsScalesVideoClipOnceAndIsIdempotent()
    {
        var clip = MakeClip(Guid.NewGuid());
        clip.FrameTime = 1f / 60f;
        clip.SourceDuration = 120;
        clip.RelativeStartFrame = 10;
        clip.Duration = 60;

        TimelineEditing.NormalizeFrameSemantics(clip, fps: 30);

        Assert.AreEqual(60L, clip.SourceDuration);
        Assert.AreEqual(10u, clip.RelativeStartFrame);
        Assert.AreEqual(30u, clip.Duration);
        Assert.AreEqual(ClipDraftDTO.CurrentFrameSemanticVersion, clip.MetaData![ClipDraftDTO.FrameSemanticVersionMetaKey]);

        // Second call must be a no-op because FrameSemanticVersion is already current.
        TimelineEditing.NormalizeFrameSemantics(clip, fps: 15);
        Assert.AreEqual(60L, clip.SourceDuration);
        Assert.AreEqual(30u, clip.Duration);
    }

    [TestMethod]
    public void NormalizeFrameSemanticsIgnoresNonVideoClips()
    {
        var clip = MakeClip(Guid.NewGuid(), ClipMode.TextClip);
        clip.SourceDuration = 120;
        clip.Duration = 60;

        TimelineEditing.NormalizeFrameSemantics(clip, fps: 30);

        Assert.AreEqual(120L, clip.SourceDuration);
        Assert.AreEqual(60u, clip.Duration);
    }

    [TestMethod]
    public void GroupMembersParsesDeduplicatesAndFiltersInvalidGuids()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();

        using var jsonDoc = JsonDocument.Parse($$"""["{{a}}","{{a}}","not-a-guid","{{b}}",123]""");
        CollectionAssert.AreEqual(new[] { a, b }, TimelineEditing.GroupMembers(jsonDoc.RootElement).ToArray());
        CollectionAssert.AreEqual(new[] { a, b }, TimelineEditing.GroupMembers(new[] { a, a, b }).ToArray());
        CollectionAssert.AreEqual(new[] { a }, TimelineEditing.GroupMembers(a.ToString()).ToArray());
        Assert.HasCount(0, TimelineEditing.GroupMembers(null));
    }

    [TestMethod]
    public void ReadPlacementFindsClipsSoundTracksAndReturnsNullWhenMissing()
    {
        var clipId = Guid.NewGuid();
        var audioId = Guid.NewGuid();
        var draft = new DraftStructureJSON
        {
            Clips = [MakeClip(clipId, start: 12, duration: 24)],
            SoundTracks =
            [
                new SoundtrackDTO
                {
                    Id = audioId.ToString(),
                    LayerIndex = 2,
                    SubLayerIndex = 1,
                    StartFrame = 5,
                    Duration = 15,
                    RelativeStartFrame = 3,
                }
            ],
        };

        var clipPlacement = JsonSerializer.SerializeToElement(TimelineEditing.ReadPlacement(draft, clipId));
        Assert.AreEqual(12u, clipPlacement.GetProperty("StartFrame").GetUInt32());
        Assert.AreEqual(24u, clipPlacement.GetProperty("DurationFrames").GetUInt32());

        var audioPlacement = JsonSerializer.SerializeToElement(TimelineEditing.ReadPlacement(draft, audioId));
        Assert.AreEqual(2u, audioPlacement.GetProperty("TrackId").GetUInt32());
        Assert.AreEqual(5u, audioPlacement.GetProperty("StartFrame").GetUInt32());
        Assert.AreEqual(15u, audioPlacement.GetProperty("DurationFrames").GetUInt32());

        Assert.IsNull(TimelineEditing.ReadPlacement(draft, Guid.NewGuid()));
    }
}
