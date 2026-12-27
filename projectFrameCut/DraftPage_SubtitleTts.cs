using projectFrameCut.ApplicationAPIBase.Project;
using projectFrameCut.DraftStuff;
using projectFrameCut.Render.ClipsAndTracks;
using projectFrameCut.Render.Plugin;
using projectFrameCut.Render.RenderAPIBase.ClipAndTrack;
using projectFrameCut.Shared;

namespace projectFrameCut;

public partial class DraftPage
{
    internal readonly record struct SubtitleTtsClipRequest(SubtitleCue Cue, string Text, uint DurationFrames);

    private sealed class SubtitleTtsTrackLane
    {
        public int TrackId { get; init; }
        public List<(uint Start, ulong End)> Intervals { get; } = [];
    }

    internal IReadOnlyList<ClipElementUI> AddSubtitleTtsClips(
        ClipElementUI subtitleClip,
        IReadOnlyList<SubtitleTtsClipRequest> requests,
        PluginManager.RegisteredTtsTimbre timbre)
    {
        if (IsReadonly) throw new InvalidOperationException("The project is read-only.");
        if (requests.Count == 0) return [];

        subtitleClip.AttachTiming(this);
        var range = GetClipFrameRange(subtitleClip);
        var lanes = new List<SubtitleTtsTrackLane>();
        int nextTrackId = Tracks.Keys.Where(k => k >= SubTrackOffset).DefaultIfEmpty(SubTrackOffset - 1).Max() + 1;
        var created = new List<ClipElementUI>();

        foreach (var request in requests.OrderBy(r => r.Cue.StartMilliseconds))
        {
            uint sourceFrame = SubtitleData.FrameAt(request.Cue.StartMilliseconds, ProjectInfo.TargetFrameRate);
            uint offset = ResolveSubtitleCueTimelineOffset(subtitleClip, sourceFrame, range.Duration);
            if (offset == uint.MaxValue) continue;

            uint startFrame = checked(range.Start + offset);
            uint durationFrames = Math.Max(1u, request.DurationFrames);
            if ((ulong)startFrame + durationFrames > uint.MaxValue)
                throw new InvalidOperationException("The generated TTS clip exceeds the timeline range.");
            ulong endFrame = (ulong)startFrame + durationFrames;

            var lane = lanes.FirstOrDefault(l => l.Intervals.All(i => endFrame <= i.Start || startFrame >= i.End));
            if (lane is null)
            {
                lane = new SubtitleTtsTrackLane { TrackId = nextTrackId++ };
                AddATrack(lane.TrackId);
                lanes.Add(lane);
            }
            lane.Intervals.Add((startFrame, endFrame));

            var clip = CreateAndAddClip(
                startX: FrameToPixel(startFrame),
                width: FrameToPixel(durationFrames),
                trackIndex: lane.TrackId,
                labelText: request.Text,
                background: ClipElementUI.DetermineAssetColor(ClipMode.AudioClip),
                resolveOverlap: true,
                relativeStart: 0,
                maxFrames: 0);
            clip.ClipType = ClipMode.AudioClip;
            clip.TypeName = nameof(TtsClip);
            clip.FromPlugin = InternalPluginBase.InternalPluginBaseID;
            clip.isInfiniteLength = true;
            clip.maxFrameCount = 0;
            clip.ExtraData[TtsClip.SourceKey] = timbre.ProviderTypeName;
            clip.ExtraData[TtsClip.TimbreKey] = timbre.Descriptor.TimbreIdentifier;
            clip.ExtraData[TtsClip.PluginKey] = timbre.PluginId;
            clip.ExtraData[TtsClip.TextKey] = request.Text;
            clip.lengthInFrame = durationFrames;
            clip.SetTimelineStart(startFrame);
            clip.ProjectTiming();
            created.Add(clip);
        }

        foreach (var clip in created)
        {
            OnClipChanged?.Invoke(this, new ClipUpdateEventArgs
            {
                Reason = ClipUpdateReason.ClipAdded,
                SourceId = clip.Id,
                SourceName = clip.DisplayName,
                DetailInfo = ClipUpdateEventArgs.BuildChangeReason(ClipUpdateReason.ClipAdded, clip.DisplayName)
            });
        }
        return created;
    }

    private static uint ResolveSubtitleCueTimelineOffset(ClipElementUI clip, uint sourceFrame, uint timelineDuration)
    {
        if (sourceFrame < clip.relativeStartFrame) return uint.MaxValue;
        uint direct = sourceFrame - clip.relativeStartFrame;
        if (clip.SpeedProvider is null || timelineDuration == 0) return direct;

        uint left = 0, right = timelineDuration - 1, best = uint.MaxValue;
        while (left <= right)
        {
            uint mid = left + (right - left) / 2;
            uint mapped = clip.relativeStartFrame + ClipTiming.SourceOffset(mid, clip.lengthInFrame,
                clip.SpeedProvider, timelineDuration, clip.AvailableSourceLength);
            if (mapped >= sourceFrame)
            {
                best = mid;
                if (mid == 0) break;
                right = mid - 1;
            }
            else
            {
                left = mid + 1;
            }
        }
        return best == uint.MaxValue ? direct : best;
    }
}
