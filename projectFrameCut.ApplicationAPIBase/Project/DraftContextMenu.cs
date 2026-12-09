namespace projectFrameCut.ApplicationAPIBase.Project;

/// <summary>Identifies what the draft context menu was opened on.</summary>
public enum DraftContextMenuTargetKind
{
    Page,
    Track,
    Clip
}

/// <summary>Describes the draft state at the time the context menu was requested.</summary>
public sealed record DraftContextMenuContext(
    DraftContextMenuTargetKind TargetKind,
    IClipElementUI? Clip,
    int? TrackId,
    double TimelinePositionPixels,
    uint Frame,
    bool IsReadOnly,
    IReadOnlyList<IClipElementUI> SelectedClips);

/// <summary>An application plugin action shown in the draft context menu.</summary>
public sealed record DraftContextMenuItem(
    string Text,
    Func<DraftContextMenuContext, Task> ExecuteAsync)
{
    public string Glyph { get; init; } = string.Empty;

    public bool IsEnabled { get; init; } = true;

    public bool IsDestructive { get; init; }

    public bool StartsGroup { get; init; }
}
