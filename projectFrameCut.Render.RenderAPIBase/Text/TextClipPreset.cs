using projectFrameCut.Render.RenderAPIBase.Project;
using projectFrameCut.Shared;

namespace projectFrameCut.Render.RenderAPIBase.Text;

/// <summary>
/// A user-defined text clip style preset. Shared between the GUI, the editing server and the render backend.
/// </summary>
public sealed class TextClipPreset
{
    public int Version { get; set; } = 1;
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    public string SampleText { get; set; } = "";
    public TextClipStyleState Style { get; set; } = new();
    public ClipDraftDTO Clip { get; set; } = new() { ClipType = ClipMode.TextClip, Opacity = 1 };
}
