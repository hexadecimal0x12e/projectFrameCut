using projectFrameCut.Render.RenderAPIBase.ClipAndTrack;
using projectFrameCut.Render.RenderAPIBase.EffectAndMixture;

namespace projectFrameCut.Editing;

public readonly record struct TimelinePosition(int Track, uint SubLayer, uint Start, uint Duration);
public readonly record struct ClipPlacement(uint Start, uint Length, uint SourceStart);

public static class TimelineTiming
{
    public static uint ResolveStart(uint start, uint duration, IEnumerable<(uint Start, uint Duration)> neighbors)
        => (uint)ClipTiming.NearestPosition(start, 0, (long)uint.MaxValue - duration,
            neighbors.Where(r => r.Duration > 0).Select(r => ((long)r.Start - duration + 1, (long)r.Start + r.Duration - 1)));

    public static long ResolveMove(IReadOnlyList<TimelinePosition> moving, IReadOnlyList<TimelinePosition> occupied)
    {
        var forbidden = new List<(long Start, long End)>();
        long minimum = long.MinValue, maximum = long.MaxValue;
        foreach (var clip in moving)
        {
            minimum = Math.Max(minimum, -(long)clip.Start);
            maximum = Math.Min(maximum, (long)uint.MaxValue - clip.Start - clip.Duration);
            foreach (var other in occupied)
            {
                if (other.Track != clip.Track || other.SubLayer != clip.SubLayer || other.Duration == 0) continue;
                forbidden.Add(((long)other.Start - clip.Start - clip.Duration + 1,
                    (long)other.Start + other.Duration - clip.Start - 1));
            }
        }
        return ClipTiming.NearestPosition(0, minimum, maximum, forbidden);
    }

    public static (ClipPlacement Left, ClipPlacement Right) Split(ClipPlacement clip, uint frame,
        ISpeedVarianceProvider? speed, uint? available)
    {
        if (speed is IDirectSpeedVarianceProvider and not ReverseSpeedVarianceProvider)
            throw new NotSupportedException("Custom speed curves cannot be split by source position. Edit the clip length or its Duration binding instead.");
        uint duration = ClipTiming.EffectiveDuration(clip.Length, speed, available);
        if (frame <= clip.Start || (ulong)frame >= (ulong)clip.Start + duration || clip.Length < 2)
            throw new ArgumentException("Split frame must be inside a non-group clip with at least two source frames.");
        bool reverse = speed is ReverseSpeedVarianceProvider;
        uint consumed = reverse ? frame - clip.Start
            : Math.Clamp(ClipTiming.SourceOffset(frame - clip.Start, clip.Length, speed, duration, available), 1u, clip.Length - 1);
        return (new(clip.Start, consumed, reverse ? checked(clip.SourceStart + clip.Length - consumed) : clip.SourceStart),
            new(checked(clip.Start + ClipTiming.EffectiveDuration(consumed, speed, available)), clip.Length - consumed,
                reverse ? clip.SourceStart : checked(clip.SourceStart + consumed)));
    }

    public static ClipPlacement Trim(ClipPlacement clip, uint boundary, bool left, bool canExtendRight,
        uint sourceLength, ISpeedVarianceProvider? speed, Func<uint, uint?> availableSourceLength,
        IReadOnlyList<(uint Start, uint Duration)> neighbors)
    {
        if (speed is IDirectSpeedVarianceProvider and not ReverseSpeedVarianceProvider) return clip;
        uint? available = availableSourceLength(clip.SourceStart);
        uint duration = ClipTiming.EffectiveDuration(clip.Length, speed, available);
        long end = (long)clip.Start + duration;
        if (boundary == (left ? clip.Start : end)) return clip;

        var result = clip;
        bool reverse = speed is ReverseSpeedVarianceProvider;
        if (left)
        {
            uint limit = (uint)neighbors.Where(r => (ulong)r.Start + r.Duration <= clip.Start)
                .Select(r => (ulong)r.Start + r.Duration).DefaultIfEmpty(0ul).Max();
            boundary = Math.Max(boundary, limit);
            if (reverse)
                result = result with { Length = (uint)Math.Clamp(end - boundary, 1L, Math.Max(1u, available ?? uint.MaxValue - clip.SourceStart)) };
            else if (sourceLength == 0)
                result = result with { Length = ClipTiming.SourceDuration((uint)Math.Clamp(end - boundary, 1, uint.MaxValue),
                    uint.MaxValue - clip.SourceStart, speed, available) };
            else
            {
                long offset = (long)boundary - clip.Start;
                long sourceOffset = offset == 0 ? 0 : offset > 0
                    ? ClipTiming.SourceOffset((uint)Math.Min(duration, offset), clip.Length, speed, duration, available)
                    : -(long)ClipTiming.SourceDuration((uint)Math.Min(uint.MaxValue, -offset), clip.SourceStart, speed, available);
                uint sourceStart = (uint)Math.Clamp((long)clip.SourceStart + sourceOffset, 0, (long)clip.SourceStart + clip.Length - 1);
                result = result with { SourceStart = sourceStart, Length = clip.SourceStart + clip.Length - sourceStart };
            }
            uint adjustedDuration = ClipTiming.EffectiveDuration(result.Length, speed, availableSourceLength(result.SourceStart));
            result = result with { Start = (uint)Math.Max(0, end - adjustedDuration) };
            if (result.Start < limit) return clip;
        }
        else
        {
            uint limit = neighbors.Where(r => r.Start >= end).Select(r => r.Start).DefaultIfEmpty(uint.MaxValue).Min();
            boundary = Math.Min(boundary, limit);
            uint maximum = canExtendRight || sourceLength == 0
                ? uint.MaxValue - clip.SourceStart : Math.Max(1u, sourceLength - Math.Min(sourceLength, clip.SourceStart));
            if (reverse) maximum = checked(clip.SourceStart + clip.Length);
            uint length = ClipTiming.SourceDuration(boundary > clip.Start ? boundary - clip.Start : 1, maximum, speed, available);
            result = result with { Length = length, SourceStart = reverse ? clip.SourceStart + clip.Length - length : clip.SourceStart };
            if ((ulong)result.Start + ClipTiming.EffectiveDuration(result.Length, speed, availableSourceLength(result.SourceStart)) > limit)
                return clip;
        }
        return (ulong)result.Start + ClipTiming.EffectiveDuration(result.Length, speed, availableSourceLength(result.SourceStart)) > uint.MaxValue
            ? clip : result;
    }

    public static Dictionary<int, int> TrackIndices(IEnumerable<int> tracks)
    {
        var map = new Dictionary<int, int>();
        int main = 0, sub = ClipLayerOrder.SubTrackOffset;
        foreach (int track in tracks.Distinct().Order())
            map.Add(track, track >= ClipLayerOrder.SubTrackOffset ? sub++ : main++);
        return map;
    }
}
