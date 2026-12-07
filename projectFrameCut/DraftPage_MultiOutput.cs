using Microsoft.Maui.Controls.Shapes;
using Microsoft.Maui.Graphics;
using projectFrameCut.ApplicationAPIBase.Project;
using projectFrameCut.DraftStuff;
using projectFrameCut.Editing;
using projectFrameCut.Render.ClipsAndTracks;
using projectFrameCut.Render.Plugin;
using projectFrameCut.Render.RenderAPIBase.ClipAndTrack;
using projectFrameCut.Render.RenderAPIBase.EffectAndMixture;
using projectFrameCut.Shared;

namespace projectFrameCut;

public partial class DraftPage
{
    private void ConfigurePreviewOutputs()
    {
        var outputs = new List<(Guid? Id, string Name)> { (null, Localized.InteractableEditor_MainOutput) };
        outputs.AddRange(Clips.Values.Where(IsRenderOutputMarker)
            .GroupBy(c => RenderOutputClip.GetOutputId(c.ExtraData, c.Id))
            .Select(g => ((Guid?)g.Key, g.First().DisplayName)));
        var previousOutput = ClipEditor.SelectedRenderOutputId;
        ClipEditor.ConfigureRenderOutputs(outputs, async () =>
        {
            lock (_renderCtsLock) _renderOneFrameCts?.Cancel();
            CancelDynamicPreview();
            if (isPlaying) await PauseLivePreview(refreshPreview: false);
            ClipEditor.UpdateVideoResolution(ProjectInfo.RelativeWidth, ProjectInfo.RelativeHeight);
            ClipEditor.SetOutputPlaceholder(false);
            await RefreshPreviewFromCurrentProviderAsync();
        });
        if (previousOutput is not null && ClipEditor.SelectedRenderOutputId is null)
        {
            ClipEditor.UpdateVideoResolution(ProjectInfo.RelativeWidth, ProjectInfo.RelativeHeight);
            ClipEditor.SetOutputPlaceholder(false);
        }
    }

    public bool IsRenderOutputMarker(ClipElementUI clip) =>
        clip.ClipType == ClipMode.MarkingClip && RenderOutputClip.IsRenderOutputMarker(clip.TypeName);

    public IReadOnlyList<ClipElementUI> GetRenderOutputMarkers(Guid outputId) => Clips.Values
        .Where(c => IsRenderOutputMarker(c) && RenderOutputClip.GetOutputId(c.ExtraData, c.Id) == outputId)
        .OrderBy(c => c.origTrack)
        .ThenBy(c => c.TimelineStartFrame ?? 0)
        .ToArray();

    public ClipElementUI CreateRenderOutputMarker(Guid outputId, string outputName, string outputPath,
        bool followMainOutput, int width, int height, bool includeAudio = true)
    {
        if (Tracks.Count == 0) throw new InvalidOperationException("No timeline track is available.");
        int track = SelectedClip?.origTrack
            ?? Clips.Values.Where(c => c.origTrack.HasValue).Select(c => c.origTrack!.Value).DefaultIfEmpty(Tracks.Keys.Order().First()).Min();
        if (!Tracks.ContainsKey(track)) track = Tracks.Keys.Order().First();
        uint startFrame = (uint)Math.Max(0, CurrentFrame);
        uint duration = (uint)Math.Max(1, Math.Round(ProjectInfo.TargetFrameRate * 3d));

        var marker = CreateAndAddClip(
            startX: FrameToPixel(startFrame),
            width: FrameToPixel(duration),
            trackIndex: track,
            id: Guid.NewGuid(),
            labelText: outputName,
            background: new SolidColorBrush(Color.FromArgb("#FF8A2A")),
            resolveOverlap: false,
            relativeStart: 0,
            maxFrames: 0);

        marker.ClipType = ClipMode.MarkingClip;
        marker.FromPlugin = InternalPluginBase.InternalPluginBaseID;
        marker.TypeName = RenderOutputClip.MarkerTypeName;
        marker.isInfiniteLength = true;
        marker.maxFrameCount = 0;
        marker.AllowFreeScaleResize = false;
        marker.SubLayerIndex = 0;
        marker.ExtraData = new Dictionary<string, object>();
        var settings = new RenderOutputSettings
        {
            OutputId = outputId,
            Name = outputName,
            OutputPath = outputPath,
            FollowMainOutput = followMainOutput,
            Width = width,
            Height = height,
            Enabled = true,
            IncludeAudio = includeAudio,
        };
        settings.WriteTo(marker.ExtraData);
        marker.EffectProviders = new Dictionary<Guid, IEffectProvider>();
        RenderOutputProvider.EnsureComposition(marker.EffectProviders);
        ClipInfoBuilder.RebuildAllEffects(marker);
        marker.UpdateContent(null);
        marker.ApplyInitializationFailureIndicator();

        OnClipChanged?.Invoke(marker.Id, new ClipUpdateEventArgs
        {
            Reason = ClipUpdateReason.PropertyChanged,
            SourceId = marker.Id,
            SourceName = marker.DisplayName,
            DetailInfo = "Created render output marker",
        });
        _ = ReRenderUI(marker);
        return marker;
    }

    public async Task UpdateRenderOutputAsync(Guid outputId, string outputName, string outputPath,
        bool followMainOutput, int width, int height, bool enabled, bool includeAudio)
    {
        var markers = GetRenderOutputMarkers(outputId);
        if (markers.Count == 0) return;
        foreach (var marker in markers)
        {
            var settings = RenderOutputSettings.FromExtraData(marker.ExtraData) with
            {
                OutputId = outputId,
                Name = outputName,
                OutputPath = outputPath,
                FollowMainOutput = followMainOutput,
                Width = width,
                Height = height,
                Enabled = enabled,
                IncludeAudio = includeAudio,
            };
            marker.ExtraData ??= new();
            settings.WriteTo(marker.ExtraData);
            marker.DisplayName = outputName;
            marker.UpdateContent(null);
        }
        OnClipChanged?.Invoke(markers[0].Id, new ClipUpdateEventArgs
        {
            Reason = ClipUpdateReason.PropertyChanged,
            SourceId = markers[0].Id,
            SourceName = outputName,
            DetailInfo = "Updated render output settings",
        });
        await ReRenderUI(markers[0]);
    }

    public Task RemoveRenderOutputMarkerAsync(Guid markerId) => ExecuteRenderOutputMarkerRemovalAsync(markerId);

    public async Task RemoveRenderOutputAsync(Guid outputId)
    {
        foreach (var marker in GetRenderOutputMarkers(outputId).ToArray())
            await ExecuteRenderOutputMarkerRemovalAsync(marker.Id);
    }

    private async Task ExecuteRenderOutputMarkerRemovalAsync(Guid markerId)
    {
        if (!Clips.TryGetValue(markerId, out var marker)) return;
        await ExecuteUserEditAsync(ProjectEditKind.RemoveClip, new { ClipId = markerId }, new ClipUpdateEventArgs
        {
            Reason = ClipUpdateReason.PropertyChanged,
            SourceId = markerId,
            SourceName = marker.DisplayName,
            DetailInfo = "Removed render output marker",
        });
        await ReRenderUI();
    }
}
