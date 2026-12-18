using projectFrameCut.Controls;
using projectFrameCut.ApplicationAPIBase.Project;
using projectFrameCut.DraftStuff;
using projectFrameCut.Render.ClipsAndTracks;
using projectFrameCut.Render.RenderAPIBase.ClipAndTrack;
using projectFrameCut.Render.RenderAPIBase.VectorContent;
using projectFrameCut.Render.VectorContent;
using projectFrameCut.Services;
using System.Text.Json;

namespace projectFrameCut;

public partial class DraftPage
{
    internal async Task ShowVectorCanvasComponentEditorAsync(ClipElementUI clip)
    {
        if (IsReadonly || !Clips.ContainsKey(clip.Id)) return;
        List<IVectorComponent> components;
        int canvasWidth, canvasHeight;
        try
        {
            components = VectorComponentSerializer.Read(clip.ExtraData);
            canvasWidth = Math.Max(1, (int)Math.Round(VectorComponentClip.ReadNumber(clip.ExtraData, VectorComponentClip.CanvasWidthKey, ProjectInfo.RelativeWidth)));
            canvasHeight = Math.Max(1, (int)Math.Round(VectorComponentClip.ReadNumber(clip.ExtraData, VectorComponentClip.CanvasHeightKey, ProjectInfo.RelativeHeight)));
            if (components.Count == 0 || components.Any(c => c.Id == Guid.Empty) || components.Select(c => c.Id).Distinct().Count() != components.Count)
                throw new InvalidDataException("The vector components have missing or duplicate identifiers.");
        }
        catch (Exception ex)
        {
            Log(ex, $"Open vector component layout for clip {clip.Id}", this);
            SetStateFail(Localized.VectorCanvasLayout_InvalidData);
            return;
        }

        var editor = new VectorCanvasComponentEditor(components, canvasWidth, canvasHeight,
            async next =>
            {
                if (IsReadonly || !Clips.ContainsKey(clip.Id)) return false;
                if (VectorComponentSerializer.Serialize(components) == VectorComponentSerializer.Serialize(next))
                {
                    await HidePopup(true);
                    return true;
                }
                var previousData = JsonSerializer.Deserialize<Dictionary<string, object>>(JsonSerializer.Serialize(clip.ExtraData)) ?? new();
                int previousX = clip.TargetX, previousY = clip.TargetY, previousWidth = clip.TargetWidth, previousHeight = clip.TargetHeight;
                try
                {
                    VectorClipServices.SetDefinition(this, clip, next, false);
                }
                catch
                {
                    clip.ExtraData = previousData;
                    clip.TargetX = previousX;
                    clip.TargetY = previousY;
                    clip.TargetWidth = previousWidth;
                    clip.TargetHeight = previousHeight;
                    throw;
                }
                OnClipChanged?.Invoke(this, new ClipUpdateEventArgs
                {
                    Reason = ClipUpdateReason.PropertyChanged,
                    ChangedClipID = clip.Id,
                    DetailInfo = Localized.VectorCanvasLayout_History
                });
                if (SelectedClip?.Id == clip.Id) RefreshPropertyPanel(clip);
                await HidePopup(true);
                return true;
            },
            async () =>
            {
                await HidePopup(true);
            });
        await ShowAPopup(editor, mode: "dialog", disableScrollWrapping: true);
    }
}
