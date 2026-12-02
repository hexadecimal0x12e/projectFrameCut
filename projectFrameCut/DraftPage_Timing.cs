using projectFrameCut.Editing;
using projectFrameCut.DraftStuff;
using projectFrameCut.ApplicationAPIBase.Views.TabbedView;
using projectFrameCut.Render.RenderAPIBase.ClipAndTrack;
using projectFrameCut.Render.RenderAPIBase.EffectAndMixture;
using System.Collections.Concurrent;
using projectFrameCut.ApplicationAPIBase.Project;
using projectFrameCut.Render.ClipsAndTracks;
using projectFrameCut.Shared;

namespace projectFrameCut;

public partial class DraftPage
{
    private readonly ConcurrentDictionary<int, long> _timelineTimingVersions = new();
    internal event Action? TimelineTimingChanged;
    private readonly Dictionary<Guid, (uint Start, uint Length, uint SourceStart)> _resizeTiming = new();

    internal uint EditPixelToFrame(double px) => ClipTiming.RoundFrame(px * FramePerPixel * tracksZoomOffest);

    internal void InvalidateTimelineTiming(ClipElementUI clip)
    {
        if (clip.origTrack is int track) _timelineTimingVersions.AddOrUpdate(track, 1, (_, version) => version + 1);
    }

    internal (uint Start, uint Duration) GetClipFrameRange(ClipElementUI clip)
    {
        clip.AttachTiming(this);
        return clip.IsExtraDataOptionIsTrue("ExtendToWholeDraft")
            ? (0, GetTimelineDuration()) : (clip.TimelineStartFrame!.Value, clip.TimelineDuration);
    }

    private uint GetTimelineDuration()
    {
        ulong end = 0;
        foreach (var c in Clips.Values)
        {
            if (c.IsGhost || c.IsShadow || c.IsExtraDataOptionIsTrue("ExtendToWholeDraft")) continue;
            c.AttachTiming(this);
            end = Math.Max(end, c.TimelineEnd);
        }
        return (uint)Math.Min(uint.MaxValue, end);
    }

    private double ResolveGroupMove(IReadOnlyList<(ClipElementUI Clip, int Track, uint Start)> plans)
    {
        var ids = plans.Select(p => p.Clip.Id).ToHashSet();
        var moving = plans.Select(p => new TimelinePosition(p.Track, (uint)p.Clip.SubLayerIndex, p.Start, GetClipFrameRange(p.Clip).Duration)).ToArray();
        var occupied = Clips.Values.Where(c => ShouldParticipateInTimelineLayout(c) && c.origTrack.HasValue && !ids.Contains(c.Id))
            .Select(c =>
            {
                var range = GetClipFrameRange(c);
                return new TimelinePosition(c.origTrack!.Value, (uint)c.SubLayerIndex, range.Start, range.Duration);
            }).ToArray();
        return TimelineTiming.ResolveMove(moving, occupied) / (FramePerPixel * tracksZoomOffest);
    }

    private void BeginHandleResize(ClipElementUI clip)
    {
        if (clip.SpeedProvider is IDirectSpeedVarianceProvider and not ReverseSpeedVarianceProvider) return;
        clip.AttachTiming(this);
        _resizeTiming[clip.Id] = (clip.TimelineStartFrame!.Value, clip.lengthInFrame, clip.relativeStartFrame);
        clip.MovingStatus = ClipMovingStatus.Resize;
        clip.Clip.BatchBegin();
    }

    private void PreviewHandleResize(ClipElementUI clip, double delta, bool left)
    {
        if (!_resizeTiming.TryGetValue(clip.Id, out var before)) return;
        uint oldDuration = ClipTiming.EffectiveDuration(before.Length, clip.SpeedProvider, clip.GetAvailableSourceLength(before.SourceStart));
        long end = (long)before.Start + oldDuration;
        double proposed = FrameToPixel(left ? before.Start : (uint)Math.Min(uint.MaxValue, end)) + delta;
        uint boundary = EditPixelToFrame(Math.Max(0, clip.CanSnapWhileResizing ? SnapPixels(proposed, clip.Id) : proposed));
        var neighbors = Clips.Values.Where(c => c.Id != clip.Id && c.origTrack == clip.origTrack && c.SubLayerIndex == clip.SubLayerIndex
            && ShouldParticipateInTimelineLayout(c)).Select(GetClipFrameRange).ToArray();
        var placement = TimelineTiming.Trim(new(before.Start, before.Length, before.SourceStart), boundary, left,
            clip.isInfiniteLength || clip.ClipType == ClipMode.ProjectReferenceClip, clip.isInfiniteLength ? 0 : clip.maxFrameCount,
            clip.SpeedProvider, clip.GetAvailableSourceLength, neighbors);
        RestoreResizeTiming(clip, (placement.Start, placement.Length, placement.SourceStart));
        SetStatusText(Localized.DraftPage_WaitForUser);
    }

    private void RestoreResizeTiming(ClipElementUI clip, (uint Start, uint Length, uint SourceStart) before)
    {
        clip.relativeStartFrame = before.SourceStart;
        clip.lengthInFrame = before.Length;
        clip.SetTimelineStart(before.Start);
    }

    internal async Task RefreshRestoredSelectionAsync(bool refreshPreview = true)
    {
        string? tab = (RightContentBorder.Content as TabbedView)?.SelectedItem?.Tag;
        var ids = _selectedClipIds.ToArray();
        Guid? selected = _selected?.Id;
        _selectedClipIds.Clear();
        _selectedOrigColorByClipId.Clear();
        _selected = null;
        foreach (var id in ids)
            if (Clips.TryGetValue(id, out var c)) AddClipToSelection(c);
        if (selected is Guid active && Clips.TryGetValue(active, out var clip) && _selectedClipIds.Contains(active))
            _selected = clip;
        OnPropertyChanged(nameof(SelectedAnyClip));
        OnPropertyChanged(nameof(_ShouldShowClipMoveControlInCenterInfoBar));
        OnPropertyChanged(nameof(_ShouldShowCenterCompactControlGrid));
        await RefreshSelectionUiAsync(refreshPreview, tab);
        if (tab is not null && RightContentBorder.Content is TabbedView panel) panel.SelectByTag(tab);
        if (_selected is not null && Popup.IsVisible && popupShowingDirection != "none") await RefreshPropertyPanelAsync(_selected);
    }

    internal async Task JumpToSubtitleAsync(ClipElementUI clip, SubtitleCue cue)
    {
        var range = GetClipFrameRange(clip);
        IClip timing = new SubtitleClip
        {
            Id = clip.Id,
            Name = clip.DisplayName,
            StartFrame = clip.TimelineStartFrame!.Value,
            Duration = clip.lengthInFrame,
            RelativeStartFrame = clip.relativeStartFrame,
            ExtendToWholeDraft = clip.IsExtraDataOptionIsTrue("ExtendToWholeDraft"),
            SpeedVarianceProviderInstance = clip.SpeedProvider
        };
        uint source = SubtitleData.FrameAt(cue.StartMilliseconds, ProjectInfo.TargetFrameRate);
        uint end = SubtitleData.FrameAt(cue.EndMilliseconds, ProjectInfo.TargetFrameRate);
        ulong left = range.Start, right = (ulong)range.Start + range.Duration;
        ulong endFrame = right;
        while (left < right)
        {
            uint middle = (uint)(left + (right - left) / 2);
            if (timing.TryGetRelativeFrameIndex(middle, null) is uint frame && frame < source) left = (ulong)middle + 1;
            else right = middle;
        }
        if (left >= endFrame || timing.TryGetRelativeFrameIndex((uint)left, null) is not uint found || found >= end)
            throw new InvalidOperationException(Localized.Subtitle_OutsideClip);
        _currentFrame = left;
        SyncClipEditorCurrentFrame();
        UpdatePlayheadPosition();
        CurrentPlayheadLabel.Text = $"{TimeSpan.FromSeconds(_currentFrame * SecondsPerFrame):mm\\:ss\\.ff} / {TimeSpan.FromSeconds(ProjectDuration * SecondsPerFrame):mm\\:ss\\.ff}";
        await TimelineScrollView.ScrollToAsync(Math.Max(0, FrameToPixel((uint)left) - 50), 0, false);
        await RenderOneFrame((uint)left);
    }
}
