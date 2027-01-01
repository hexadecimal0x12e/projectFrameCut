using LocalizedResources;
using projectFrameCut.Editing;
using System.Text.Json.Serialization;
using Color = Microsoft.Maui.Graphics.Color;

namespace projectFrameCut.DraftStuff;

#region history graph

public sealed class HistoryGraphNode
{
    public Guid SnapshotID { get; init; }
    public Guid PreviousSnapshotID { get; set; }
    public List<Guid> NextSnapshotIDs { get; set; } = new();
    public DateTime SavedAt { get; init; }
    public string ChangeReason { get; init; } = string.Empty;
    public string DetailedChangeReason { get; init; } = string.Empty;
    public string ChangedByUserDisplayName { get; init; } = string.Empty;
    public Guid ChangedByUser { get; init; }
    public bool IsCurrentSnapshot { get; set; }
    public bool IsHead { get; set; }
    public bool IsBranchNode { get; set; }
    public string NodeKind { get; init; } = "snapshot";
    public string RpcDomain { get; init; } = string.Empty;
    public string RpcOperation { get; init; } = string.Empty;
    public string SnapshotReason { get; init; } = string.Empty;
    public int ResourceCount { get; init; }
    public Guid ResourceHistoryNodeId { get; init; }
    public Guid MappedProjectNodeId { get; init; }

    [JsonIgnore]
    public Guid NextSnapshotID => NextSnapshotIDs?.FirstOrDefault() ?? Guid.Empty;

    public string DisplayLabel => IsCurrentSnapshot ? $"* {ChangeReason}" : ChangeReason;

    public string RelativeTimeDisplay
    {
        get => DateTime.Now.Ticks - SavedAt.Ticks >= 0 ?
               TimeSpan.FromTicks(DateTime.Now.Ticks - SavedAt.Ticks) switch
               {
                   var t when t.TotalMinutes < 1 => Localized.DraftSettingPage_Tab_History_Now,
                   var t when t.TotalHours < 2 => Localized.DraftSettingPage_Tab_History_MinutesAgo(t.Minutes),
                   var t when t.TotalHours < 48 => Localized.DraftSettingPage_Tab_History_HoursAgo((int)t.TotalHours),
                   var t when t.TotalDays < 14 => Localized.DraftSettingPage_Tab_History_DaysAgo((int)t.TotalDays),
                   _ => Localized.DraftSettingPage_Tab_History_VeryLongAgo
               }
               : Localized.HomePage_LastChangedOnFuture;
    }
}

public sealed class HistoryGraphRowDrawable : IDrawable
{
    public bool HasPredecessor { get; set; }
    public bool HasSuccessor { get; set; }
    public bool IsCurrentSnapshot { get; set; }
    public bool IsSelected { get; set; }

    const float NodeRadius = 9f;
    const float SelectedNodeRadius = 12f;
    const float LineWidth = 2.5f;
    static readonly Color LineColor = Color.FromArgb("#555555");
    static readonly Color CurrentLineColor = Color.FromArgb("#4A9EFF");
    static readonly Color NodeFillColor = Color.FromArgb("#666666");
    static readonly Color CurrentNodeFillColor = Color.FromArgb("#4A9EFF");
    static readonly Color SelectedRingColor = Color.FromArgb("#FFB74D");
    static readonly Color CurrentNodeStrokeColor = Color.FromArgb("#1A6DD4");

    public void Draw(ICanvas canvas, RectF dirtyRect)
    {
        canvas.Antialias = true;
        float centerX = dirtyRect.Width / 2f;
        float centerY = dirtyRect.Height / 2f;
        float radius = IsSelected ? SelectedNodeRadius : NodeRadius;

        Color lineClr = IsCurrentSnapshot ? CurrentLineColor : LineColor;

        canvas.StrokeColor = lineClr;
        canvas.StrokeSize = LineWidth;
        canvas.StrokeLineCap = LineCap.Round;

        if (HasSuccessor)
        {
            canvas.DrawLine(centerX, centerY, centerX, dirtyRect.Bottom);
        }

        if (HasPredecessor)
        {
            canvas.DrawLine(centerX, dirtyRect.Top, centerX, centerY);
        }

        if (IsSelected)
        {
            canvas.StrokeColor = SelectedRingColor;
            canvas.StrokeSize = 3;
            canvas.DrawCircle(centerX, centerY, radius + 3);
        }

        Color fillClr = IsCurrentSnapshot ? CurrentNodeFillColor : NodeFillColor;
        canvas.FillColor = fillClr;
        canvas.FillCircle(centerX, centerY, radius);

        if (IsCurrentSnapshot)
        {
            canvas.StrokeColor = CurrentNodeStrokeColor;
            canvas.StrokeSize = 1.5f;
            canvas.DrawCircle(centerX, centerY, radius);
        }
    }
}

public sealed class SaveSlotHistoryItem
{
    public Guid SnapshotID { get; init; }
    public Guid PreviousSnapshot { get; init; }
    public DateTime SavedAt { get; init; }
    public string ChangeReason { get; init; } = string.Empty;
    public string ChangedBy { get; internal set; } = string.Empty;
    public Guid ChangedByUserID { get; internal set; }
}

public sealed class HistoryGraphEdge
{
    public Guid FromSnapshotID { get; init; }
    public Guid ToSnapshotID { get; init; }
    public bool IsCurrentPath { get; set; }
}

#endregion

#region interface 
/// <summary>
/// Provides history graph data and handles snapshot operations for <see cref="HistoryGraphView"/>.
/// Implement this interface to integrate any editor/page with the visual history browser.
/// </summary>
public interface IHistoryGraphProvider
{
    /// <summary>Display name shown in the info label.</summary>
    string ProviderName { get; }

    /// <summary>
    /// Current active snapshot ID. Used to highlight the current node and style
    /// the current-path connections / list rows.
    /// </summary>
    Guid CurrentSnapshotID { get; }

    /// <summary>
    /// Build the current set of graph nodes and edges for display.
    /// Called when the view loads or reloads history data.
    /// </summary>
    (List<HistoryGraphNode> Nodes, List<HistoryGraphEdge> Edges) BuildGraphData();

    /// <summary>
    /// Apply / restore the given snapshot. The provider is responsible for all
    /// UI state management (busy indicators, error handling, status messages).
    /// Returns true if the snapshot was applied successfully.
    /// </summary>
    Task<bool> ApplySnapshotAsync(Guid snapshotId);

    /// <summary>
    /// Raised when the provider's current snapshot changes externally
    /// (e.g. via undo/redo in the page). The view listens to this event
    /// to refresh selection highlighting and connection styling.
    /// </summary>
    event EventHandler<EventArgs>? CurrentSnapshotChanged;

    /// <summary>
    /// Called by the host page (e.g. DraftPage) to notify the provider
    /// that an external snapshot change has occurred, so the provider
    /// can raise <see cref="CurrentSnapshotChanged"/> for any subscribers.
    /// </summary>
    void NotifyExternalSnapshotChanged() { }

    /// <summary>
    /// Optional: provides additional content to append below the default details panel.
    /// Return null for no additional content.
    /// </summary>
    View? GetDetailsPanelExtension(HistoryGraphNode node) => null;

    /// <summary>
    /// Optional: loads detailed metadata, patch operations, snapshot reason, and file path for a history node.
    /// </summary>
    Task<ProjectHistoryNodeDetail?> GetNodeDetailAsync(HistoryGraphNode node) => Task.FromResult<ProjectHistoryNodeDetail?>(null);

    /// <summary>
    /// Called when the user selects a node in the graph or list view.
    /// </summary>
    void OnNodeSelected(HistoryGraphNode node) { }

    /// <summary>
    /// Called when the user deselects a node in the graph or list view.
    /// </summary>
    void OnNodeDeselected(HistoryGraphNode node) { }
}
#endregion

#region data builder
internal static class HistoryGraphDataBuilder
{
    internal static (List<HistoryGraphNode> Nodes, List<HistoryGraphEdge> Edges) FromResponse(HistoryGraphResponse response)
        => (response.History.Nodes.Select(n => new HistoryGraphNode
        {
            SnapshotID = n.SnapshotId, PreviousSnapshotID = n.PreviousSnapshotId, NextSnapshotIDs = n.NextSnapshotIds,
            SavedAt = n.SavedAtUtc == default ? default : n.SavedAtUtc.ToLocalTime(), ChangeReason = n.ChangeReason, DetailedChangeReason = n.DetailedChangeReason, ChangedByUserDisplayName = n.ChangedBy,
            ChangedByUser = n.ChangedByUserId, IsCurrentSnapshot = n.IsCurrentSnapshot, IsHead = n.NextSnapshotIds.Count == 0,
            NodeKind = n.NodeKind, RpcDomain = n.RpcDomain, RpcOperation = n.RpcOperation, SnapshotReason = n.SnapshotReason, ResourceCount = n.ResourceCount,
            ResourceHistoryNodeId = n.ResourceHistoryNodeId, MappedProjectNodeId = n.MappedProjectNodeId
        }).ToList(), response.Edges.Select(e => new HistoryGraphEdge
        {
            FromSnapshotID = e.From, ToSnapshotID = e.To, IsCurrentPath = e.IsCurrentPath
        }).ToList());

    internal static (List<HistoryGraphNode> Nodes, List<HistoryGraphEdge> Edges) BuildStandalone(string root)
        => FromResponse(ProjectHistoryReader.Read(root));

    internal static List<SaveSlotHistoryItem> SlotHistory(HistoryGraphResponse response)
        => response.History.Nodes.Select(n => new SaveSlotHistoryItem
        {
            SnapshotID = n.SnapshotId, PreviousSnapshot = n.PreviousSnapshotId, SavedAt = n.SavedAtUtc == default ? default : n.SavedAtUtc.ToLocalTime(),
            ChangeReason = n.ChangeReason, ChangedBy = n.ChangedBy, ChangedByUserID = n.ChangedByUserId
        }).ToList();
}

#endregion

#region data provider
/// <summary>
/// <see cref="IHistoryGraphProvider"/> implementation that wraps a <see cref="DraftPage"/>.
/// </summary>
public sealed class DraftHistoryGraphProvider : IHistoryGraphProvider
{
    private readonly DraftPage _page;

    public string ProviderName => "DraftPage";

    public DraftHistoryGraphProvider(DraftPage page)
    {
        _page = page ?? throw new ArgumentNullException(nameof(page));
    }

    public Guid CurrentSnapshotID => _page.CurrentSnapshotID;

    public event EventHandler<EventArgs>? CurrentSnapshotChanged;

    public (List<HistoryGraphNode> Nodes, List<HistoryGraphEdge> Edges) BuildGraphData()
        => BuildGraphDataAsync().GetAwaiter().GetResult();

    public async Task<(List<HistoryGraphNode> Nodes, List<HistoryGraphEdge> Edges)> BuildGraphDataAsync()
        => HistoryGraphDataBuilder.FromResponse(await _page.GetEditingHistoryGraphAsync().ConfigureAwait(false));

    public void NotifyExternalSnapshotChanged()
    {
        CurrentSnapshotChanged?.Invoke(this, EventArgs.Empty);
    }

    public Task<ProjectHistoryNodeDetail?> GetNodeDetailAsync(HistoryGraphNode node)
    {
        var projectRoot = _page.WorkingPath;
        if (string.IsNullOrWhiteSpace(projectRoot) || !Directory.Exists(projectRoot))
            return Task.FromResult<ProjectHistoryNodeDetail?>(null);
        return Task.Run(() => ProjectHistoryReader.ReadNodeDetail(projectRoot, node.SnapshotID));
    }

    public async Task<bool> ApplySnapshotAsync(Guid snapshotId)
    {
        try
        {
            _page.SetStateBusy();
            await _page.NavigateHistoryAsync(EditingOperation.RestoreSnapshot, snapshotId, throwOnFailure: true);
            return true;
        }
        catch (Exception ex)
        {
            _page.SetStateFail();
            _page.SetStatusText($"Restore failed: {ex.Message}");
            return false;
        }
    }
}

#endregion
