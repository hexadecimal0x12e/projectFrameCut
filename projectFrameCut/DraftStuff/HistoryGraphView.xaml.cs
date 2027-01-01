using LocalizedResources;
using Microsoft.Maui.Controls.Shapes;
using Microsoft.Maui.Layouts;
using projectFrameCut.Editing;
using projectFrameCut.Services;
using projectFrameCut.Setting.SettingManager;
using projectFrameCut.Shared;
using Color = Microsoft.Maui.Graphics.Color;
using Point = Microsoft.Maui.Graphics.Point;
using Rect = Microsoft.Maui.Graphics.Rect;

namespace projectFrameCut.DraftStuff;

public partial class HistoryGraphView : ContentView
{
    #region Node ViewModel & Drawables

    public sealed class HistoryGraphNodeViewModel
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
        public string NodeKind { get; init; } = "snapshot";
        public string RpcDomain { get; init; } = string.Empty;
        public string RpcOperation { get; init; } = string.Empty;
        public string SnapshotReason { get; init; } = string.Empty;
        public int ResourceCount { get; init; }
        public Guid ResourceHistoryNodeId { get; init; }
        public Guid MappedProjectNodeId { get; init; }

        // Layout
        public double X { get; set; }
        public double Y { get; set; }
        public int Depth { get; set; }
        public View? View { get; set; }

        public double NodeWidth => 260;
        public double NodeHeight => 76;

        public string DisplayLabel => IsCurrentSnapshot ? $"* {ChangeReason}" : ChangeReason;

        public string TimeDisplay
        {
            get
            {
                if (SavedAt == DateTime.MinValue) return "?";
                var local = SavedAt.Kind == DateTimeKind.Utc ? SavedAt.ToLocalTime() : SavedAt;
                return local.ToString("MM-dd HH:mm");
            }
        }
    }

    public sealed class HistoryGraphConnectionsDrawable : IDrawable
    {
        public List<(HistoryGraphNodeViewModel From, HistoryGraphNodeViewModel To)> Connections = new();
        public double PanX, PanY, Scale = 1.0;

        static readonly Color BranchColor = Color.FromArgb("#666666");
        static readonly Color CurrentPathColor = Color.FromArgb("#66BB6A");

        public void Draw(ICanvas canvas, RectF dirtyRect)
        {
            canvas.SaveState();
            canvas.StrokeLineCap = LineCap.Round;
            canvas.Antialias = true;

            foreach (var (from, to) in Connections)
            {
                var start = new Point(
                    (from.X + from.NodeWidth) * Scale + PanX,
                    (from.Y + from.NodeHeight / 2) * Scale + PanY);
                var end = new Point(
                    (to.X) * Scale + PanX,
                    (to.Y + to.NodeHeight / 2) * Scale + PanY);

                if (Math.Max(start.X, end.X) + 60 < dirtyRect.Left || Math.Min(start.X, end.X) - 60 > dirtyRect.Right
                    || Math.Max(start.Y, end.Y) + 4 < dirtyRect.Top || Math.Min(start.Y, end.Y) - 4 > dirtyRect.Bottom)
                    continue;

                bool isCurrentPath = from.Depth == 0 && to.Depth == 0;
                canvas.StrokeColor = isCurrentPath ? CurrentPathColor : BranchColor;
                canvas.StrokeSize = (float)(isCurrentPath ? 3 * Scale : 2 * Scale);
                DrawCurve(canvas, start, end);
            }

            canvas.RestoreState();
        }

        private static void DrawCurve(ICanvas canvas, Point start, Point end)
        {
            var path = new PathF();
            path.MoveTo((float)start.X, (float)start.Y);
            float cpOffset = Math.Min(60, (float)Math.Abs(end.X - start.X) * 0.4f);
            if (cpOffset < 10) cpOffset = 10;
            path.CurveTo(
                (float)(start.X + cpOffset), (float)start.Y,
                (float)(end.X - cpOffset), (float)end.Y,
                (float)end.X, (float)end.Y);
            canvas.DrawPath(path);
        }
    }

    #endregion

    #region Fields

    private IHistoryGraphProvider? _provider;
    private readonly List<HistoryGraphNodeViewModel> _nodeViewModels = new();
    private HistoryGraphConnectionsDrawable _connectionsDrawable = null!;
    private HistoryGraphNodeViewModel? _selectedNode;
    private HistoryGraphNode? _selectedHistoryNode;
    private Guid? _selectedSnapshotId;
    private Guid _currentSnapshotId = Guid.Empty;
    private string? _activeDetailFilePath;
    private int _detailLoadVersion;

    // List view state
    private List<HistoryGraphNode> _currentNodes = new();
    private readonly Dictionary<int, (Grid View, Label Reason, HistoryGraphRowDrawable Drawable, GraphicsView Graphic)> _listRows = new();
    private HashSet<(Guid From, Guid To)> _listEdges = new();
    private const double ListRowHeight = 56;
    private HistoryViewMode _viewMode = HistoryViewMode.Graph;
    private bool _graphBuilt;

    // Canvas state
    private double _panStartX, _panStartY;
    private double _startScale = 1.0;
    private bool _pendingInitialFocus;
    private const double MinScale = 0.04;
    private const double MaxScale = 5.0;

    #endregion

    #region Constructor

    public HistoryGraphView()
    {
        InitializeComponent();
        _connectionsDrawable = new HistoryGraphConnectionsDrawable();
        ConnectionsLayer.Drawable = _connectionsDrawable;
        ToolTipProperties.SetText(DetailsChangeReasonLabel, Localized.DraftSettingPage_Tab_History_DoubleClickForDetails);
        DetailedInfoTitleLabel.Text = Localized.DraftSettingPage_Tab_History_Detail_Title;
        DetailedInfoCloseButton.Text = Localized._Back;
        PreferToWindowCheckbox.IsChecked = PreferToWindow;
        PreferToWindowCheckbox.CheckedChanged += OnPreferToWindowCheckedChanged;
    }

    public HistoryGraphView(IHistoryGraphProvider provider) : this()
    {
        _provider = provider ?? throw new ArgumentNullException(nameof(provider));
        _provider.CurrentSnapshotChanged += OnProviderCurrentSnapshotChanged;
    }

    [Obsolete("Use HistoryGraphView(IHistoryGraphProvider) instead")]
    public HistoryGraphView(DraftPage page) : this(new DraftHistoryGraphProvider(page))
    {
    }

    protected override void OnHandlerChanged()
    {
        base.OnHandlerChanged();
#if WINDOWS
        if (Handler?.PlatformView is Microsoft.UI.Xaml.UIElement platformView)
        {
            platformView.PointerWheelChanged -= OnWindowsPointerWheelChanged;
            platformView.PointerWheelChanged += OnWindowsPointerWheelChanged;
        }
#endif
    }

    #endregion

    #region Public API

    public const string PreferToWindowSettingKey = "Edit_HistoryPreferToWindow";

    public static bool PreferToWindow
    {
        get => SettingsManager.Settings is not null && SettingsManager.IsBoolSettingTrue(PreferToWindowSettingKey);
        set
        {
            if (SettingsManager.Settings is not null)
                SettingsManager.WriteSetting(PreferToWindowSettingKey, value.ToString());
        }
    }

    public bool ShowPreferToWindowOption
    {
        get => PreferToWindowView.IsVisible;
        set => PreferToWindowView.IsVisible = value;
    }

    private void OnPreferToWindowCheckedChanged(object? sender, CheckedChangedEventArgs e)
    {
        PreferToWindow = e.Value;
    }

    private void OnPreferToWindowLabelTapped(object? sender, TappedEventArgs e)
    {
        PreferToWindowCheckbox.IsChecked = !PreferToWindowCheckbox.IsChecked;
    }

    public HistoryViewMode ViewMode
    {
        get => _viewMode;
        set
        {
            if (_viewMode == value) return;
            _viewMode = value;
            UpdateViewMode();
        }
    }

    public Func<HistoryGraphNode, Task<ProjectHistoryNodeDetail?>>? NodeDetailLoader { get; set; }

    public void LoadHistoryWhenVisible(Func<Task<(List<HistoryGraphNode> Nodes, List<HistoryGraphEdge> Edges)>> loadHistory)
    {
        bool loading = false;
        Loaded += OnLoaded;
        if (IsLoaded) OnLoaded(this, EventArgs.Empty);

        async void OnLoaded(object? sender, EventArgs e)
        {
            if (loading) return;
            loading = true;
            LoadingIndicator.IsVisible = LoadingIndicator.IsRunning = true;
            try
            {
                var (nodes, edges) = await loadHistory();
                if (!IsLoaded) return;
                LoadHistory(nodes, edges, _provider?.CurrentSnapshotID
                    ?? nodes.FirstOrDefault(n => n.IsCurrentSnapshot)?.SnapshotID ?? Guid.Empty);
                Loaded -= OnLoaded;
            }
            catch (Exception ex)
            {
                Logger.Log(ex, "Load project history", this);
                EmptyHint.Text = ex.Message;
                EmptyHint.IsVisible = true;
            }
            finally
            {
                LoadingIndicator.IsVisible = LoadingIndicator.IsRunning = false;
                loading = false;
            }
        }
    }

    public void LoadHistory(
        List<HistoryGraphNode> nodes,
        List<HistoryGraphEdge> edges,
        Guid currentSnapshotId)
    {
        _currentSnapshotId = currentSnapshotId;
        foreach (var node in nodes)
            node.IsCurrentSnapshot = node.SnapshotID == currentSnapshotId;
        _selectedNode = null;
        _selectedHistoryNode = null;
        _selectedSnapshotId = null;
        _activeDetailFilePath = null;
        DetailsPanel.IsVisible = false;
        DetailedInfoOverlay.IsVisible = false;
        EmptyHint.Text = "No history available";

        // Clear existing
        NodesContainer.Children.Clear();
        _nodeViewModels.Clear();
        _connectionsDrawable.Connections.Clear();
        ListContent.Children.Clear();
        _currentNodes = nodes;
        _listRows.Clear();
        _listEdges = edges.Select(e => (e.FromSnapshotID, e.ToSnapshotID)).ToHashSet();
        ListContent.HeightRequest = nodes.Count * ListRowHeight;
        _graphBuilt = false;
        _pendingInitialFocus = false;

        if (nodes.Count == 0)
        {
            EmptyHint.IsVisible = true;
            InfoLabel.Text = "";
            GraphViewContainer.IsVisible = _viewMode == HistoryViewMode.Graph;
            ListViewContainer.IsVisible = _viewMode == HistoryViewMode.List;
            ConnectionsLayer.Invalidate();
            return;
        }

        EmptyHint.IsVisible = false;

        InfoLabel.Text = Localized.DraftSettingPage_Tab_History_SnapshotCounts(nodes.Count);

        UpdateViewMode();

        Dispatcher.Dispatch(TryApplyInitialView);
    }

    public void RefreshSelection()
    {
        if (_provider is null) return;
        _currentSnapshotId = _provider.CurrentSnapshotID;
        foreach (var node in _currentNodes)
            node.IsCurrentSnapshot = node.SnapshotID == _currentSnapshotId;

        // Update graph view selection
        foreach (var vm in _nodeViewModels)
        {
            vm.IsCurrentSnapshot = vm.SnapshotID == _currentSnapshotId;
            if (vm.View is Border border)
            {
                UpdateNodeBorderStyle(border, vm);
            }
        }
        ConnectionsLayer.Invalidate();

        RefreshListRows();
    }

    #endregion

    #region Graph View Building

    private void BuildGraphView(
        List<HistoryGraphNode> nodes,
        Guid currentSnapshotId)
    {
        // Convert to viewmodels
        var nodeDict = new Dictionary<Guid, HistoryGraphNodeViewModel>();
        foreach (var node in nodes)
        {
            var vm = new HistoryGraphNodeViewModel
            {
                SnapshotID = node.SnapshotID,
                PreviousSnapshotID = node.PreviousSnapshotID,
                NextSnapshotIDs = node.NextSnapshotIDs,
                SavedAt = node.SavedAt,
                ChangeReason = node.ChangeReason,
                DetailedChangeReason = node.DetailedChangeReason,
                ChangedByUserDisplayName = node.ChangedByUserDisplayName,
                ChangedByUser = node.ChangedByUser,
                IsCurrentSnapshot = node.SnapshotID == currentSnapshotId,
                IsHead = node.IsHead,
                NodeKind = node.NodeKind,
                RpcDomain = node.RpcDomain,
                RpcOperation = node.RpcOperation,
                SnapshotReason = node.SnapshotReason,
                ResourceCount = node.ResourceCount,
                ResourceHistoryNodeId = node.ResourceHistoryNodeId,
                MappedProjectNodeId = node.MappedProjectNodeId,
            };
            _nodeViewModels.Add(vm);
            nodeDict[vm.SnapshotID] = vm;
        }

        var parentByNode = BuildParentMap(_nodeViewModels, nodeDict);
        ComputeLayout(_nodeViewModels, nodeDict, parentByNode, currentSnapshotId);

        // Draw the same validated parent links used by the layout. Snapshot Previous links
        // are authoritative; stale or differently ordered Next lists must not move edges.
        foreach (var (childId, parentId) in parentByNode)
        {
            _connectionsDrawable.Connections.Add((nodeDict[parentId], nodeDict[childId]));
        }

        ConnectionsLayer.Invalidate();
    }

    private void UpdateVisibleGraphNodes()
    {
        if (!_graphBuilt || _viewMode != HistoryViewMode.Graph
            || GraphViewContainer.Width <= 0 || GraphViewContainer.Height <= 0)
            return;

        double scale = NodesContainer.Scale;
        double left = -NodesContainer.TranslationX / scale - 80;
        double top = -NodesContainer.TranslationY / scale - 80;
        double right = left + GraphViewContainer.Width / scale + 160;
        double bottom = top + GraphViewContainer.Height / scale + 160;
        foreach (var vm in _nodeViewModels)
        {
            bool visible = vm.X + vm.NodeWidth >= left && vm.X <= right
                && vm.Y + vm.NodeHeight >= top && vm.Y <= bottom;
            if (visible && vm.View is null)
            {
                vm.View = CreateNodeView(vm);
                AbsoluteLayout.SetLayoutBounds(vm.View, new Rect(vm.X, vm.Y, vm.NodeWidth, vm.NodeHeight));
                NodesContainer.Children.Add(vm.View);
            }
            else if (!visible && vm.View is not null)
            {
                NodesContainer.Children.Remove(vm.View);
                vm.View = null;
            }
        }
    }

    #endregion

    #region List View Building

    private void OnListViewScrolled(object? sender, ScrolledEventArgs e) => UpdateVisibleListRows();

    private void OnListViewSizeChanged(object? sender, EventArgs e) => UpdateVisibleListRows();

    private void UpdateVisibleListRows()
    {
        if (_viewMode != HistoryViewMode.List || _currentNodes.Count == 0 || ListViewContainer.Height <= 0)
            return;

        int first = Math.Clamp((int)(ListViewContainer.ScrollY / ListRowHeight) - 3, 0, _currentNodes.Count - 1);
        int last = Math.Min(_currentNodes.Count - 1,
            (int)((ListViewContainer.ScrollY + ListViewContainer.Height) / ListRowHeight) + 3);
        foreach (var kv in _listRows.Where(kv => kv.Key < first || kv.Key > last).ToArray())
        {
            ListContent.Children.Remove(kv.Value.View);
            _listRows.Remove(kv.Key);
        }
        for (int i = first; i <= last; i++)
        {
            if (_listRows.ContainsKey(i)) continue;
            var node = _currentNodes[i];
            var row = BuildListRow(node,
                _listEdges.Contains((node.PreviousSnapshotID, node.SnapshotID)) || node.PreviousSnapshotID != Guid.Empty || i > 0,
                _listEdges.Contains((node.SnapshotID, node.NextSnapshotID)) || node.NextSnapshotID != Guid.Empty || i < _currentNodes.Count - 1);

            var tapGesture = new TapGestureRecognizer();
            tapGesture.Tapped += (_, _) => OnListItemTapped(node);
            row.View.GestureRecognizers.Add(tapGesture);
            AbsoluteLayout.SetLayoutFlags(row.View, AbsoluteLayoutFlags.WidthProportional);
            AbsoluteLayout.SetLayoutBounds(row.View, new Rect(0, i * ListRowHeight, 1, ListRowHeight));
            _listRows[i] = row;
            ListContent.Children.Add(row.View);
        }
    }

    private void RefreshListRows()
    {
        foreach (var (index, row) in _listRows)
        {
            var node = _currentNodes[index];
            bool isCurrent = node.SnapshotID == _currentSnapshotId;
            row.Drawable.IsCurrentSnapshot = isCurrent;
            row.Drawable.IsSelected = node.SnapshotID == _selectedSnapshotId;
            row.View.BackgroundColor = isCurrent ? Color.FromArgb("#1A4A9EFF") : Colors.Transparent;
            row.Reason.Text = (isCurrent ? "* " : "")
                + (string.IsNullOrWhiteSpace(node.ChangeReason) ? "(no description)" : node.ChangeReason.Trim());
            row.Reason.TextColor = isCurrent ? Colors.White : Color.FromArgb("#ccc");
            row.Reason.FontAttributes = isCurrent ? FontAttributes.Bold : FontAttributes.None;
            row.Graphic.Invalidate();
        }
    }

    private (Grid View, Label Reason, HistoryGraphRowDrawable Drawable, GraphicsView Graphic) BuildListRow(
        HistoryGraphNode node, bool hasPredecessor, bool hasSuccessor)
    {
        var drawable = new HistoryGraphRowDrawable
        {
            HasPredecessor = hasPredecessor,
            HasSuccessor = hasSuccessor,
            IsCurrentSnapshot = node.SnapshotID == _currentSnapshotId,
            IsSelected = node.SnapshotID == _selectedSnapshotId
        };

        var graphView = new GraphicsView
        {
            WidthRequest = 50,
            HeightRequest = ListRowHeight,
            Drawable = drawable,
            BackgroundColor = Colors.Transparent
        };

        string reasonText = string.IsNullOrWhiteSpace(node.ChangeReason)
            ? "(no description)"
            : node.ChangeReason.Trim();
        if (node.IsCurrentSnapshot) reasonText = "* " + reasonText;

        bool isCurrent = node.IsCurrentSnapshot;

        var reasonLabel = new Label
        {
            Text = reasonText,
            TextColor = isCurrent ? Colors.White : Color.FromArgb("#ccc"),
            FontSize = 13,
            FontAttributes = isCurrent ? FontAttributes.Bold : FontAttributes.None,
            LineBreakMode = LineBreakMode.TailTruncation,
            VerticalOptions = LayoutOptions.Center
        };

        var timeLabel = new Label
        {
            Text = node.RelativeTimeDisplay,
            TextColor = Color.FromArgb("#999"),
            FontSize = 11,
            VerticalOptions = LayoutOptions.Center
        };

        var textStack = new VerticalStackLayout
        {
            Spacing = 2,
            VerticalOptions = LayoutOptions.Center,
            Children = { reasonLabel, timeLabel }
        };

        var row = new Grid
        {
            ColumnDefinitions =
            {
                new ColumnDefinition { Width = 50 },
                new ColumnDefinition { Width = GridLength.Star }
            },
            Padding = new Thickness(0, 0),
            HeightRequest = ListRowHeight,
            BackgroundColor = isCurrent ? Color.FromArgb("#1A4A9EFF") : Colors.Transparent
        };

        row.Add(graphView, 0);
        row.Add(textStack, 1);

        return (row, reasonLabel, drawable, graphView);
    }

    private void OnListItemTapped(HistoryGraphNode node)
    {
        _selectedSnapshotId = node.SnapshotID;
        if (_selectedNode?.View is Border previous)
            UpdateNodeBorderStyle(previous, _selectedNode);
        _selectedNode = _nodeViewModels.FirstOrDefault(n => n.SnapshotID == node.SnapshotID);
        if (_selectedNode?.View is Border selected)
            UpdateNodeBorderStyle(selected, _selectedNode);

        RefreshListRows();

        _provider?.OnNodeSelected(node);

        // Update details panel (same shared panel)
        ShowDetailsPanel(node);
    }

    #endregion

    #region Layout Algorithm

    private void ComputeLayout(
        List<HistoryGraphNodeViewModel> nodes,
        Dictionary<Guid, HistoryGraphNodeViewModel> nodeDict,
        Dictionary<Guid, Guid> parentByNode,
        Guid currentSnapshotId)
    {
        if (nodes.Count == 0) return;

        const double xPadding = 80;
        const double yPadding = 40;
        const double columnSpacing = 340;
        const double rowSpacing = 124;

        var currentPath = new HashSet<Guid>();
        for (var id = currentSnapshotId; currentPath.Add(id)
             && parentByNode.TryGetValue(id, out var parentId); id = parentId) { }

        var children = nodes.ToDictionary(n => n.SnapshotID, _ => new List<HistoryGraphNodeViewModel>());
        foreach (var (childId, parentId) in parentByNode)
            children[parentId].Add(nodeDict[childId]);

        static int CompareNodes(HistoryGraphNodeViewModel a, HistoryGraphNodeViewModel b)
        {
            int byTime = a.SavedAt.CompareTo(b.SavedAt);
            return byTime != 0 ? byTime : a.SnapshotID.CompareTo(b.SnapshotID);
        }

        foreach (var list in children.Values)
            list.Sort((a, b) =>
            {
                int byPath = currentPath.Contains(b.SnapshotID).CompareTo(currentPath.Contains(a.SnapshotID));
                return byPath != 0 ? byPath : CompareNodes(a, b);
            });

        var roots = nodes.Where(n => !parentByNode.ContainsKey(n.SnapshotID)).ToList();
        roots.Sort((a, b) =>
        {
            int byPath = currentPath.Contains(b.SnapshotID).CompareTo(currentPath.Contains(a.SnapshotID));
            return byPath != 0 ? byPath : CompareNodes(a, b);
        });

        int lane = 0;
        var positioned = new HashSet<Guid>();

        void LayoutNode(HistoryGraphNodeViewModel root)
        {
            var stack = new Stack<(HistoryGraphNodeViewModel Node, int Column)>();
            stack.Push((root, 0));
            while (stack.TryPop(out var item))
            {
                var node = item.Node;
                if (!positioned.Add(node.SnapshotID)) continue;
                node.X = xPadding + item.Column * columnSpacing;
                node.Y = yPadding + lane * rowSpacing;
                node.Depth = currentPath.Contains(node.SnapshotID) ? 0 : 1;

                var childList = children[node.SnapshotID];
                if (childList.Count == 0)
                    lane++;
                else
                    for (int i = childList.Count - 1; i >= 0; i--)
                        stack.Push((childList[i], item.Column + 1));
            }
        }

        foreach (var root in roots)
            LayoutNode(root);

        // Corrupt cyclic data has no root. Keep those records visible without drawing
        // misleading cyclic links.
        foreach (var node in nodes.OrderBy(n => n.SavedAt).ThenBy(n => n.SnapshotID))
            if (!positioned.Contains(node.SnapshotID))
                LayoutNode(node);
    }

    private static Dictionary<Guid, Guid> BuildParentMap(
        List<HistoryGraphNodeViewModel> nodes,
        Dictionary<Guid, HistoryGraphNodeViewModel> nodeDict)
    {
        var result = nodes
            .Where(n => n.SnapshotID != Guid.Empty
                        && n.PreviousSnapshotID != n.SnapshotID
                        && nodeDict.ContainsKey(n.PreviousSnapshotID))
            .ToDictionary(n => n.SnapshotID, n => n.PreviousSnapshotID);

        var cyclic = new HashSet<Guid>();
        var visited = new HashSet<Guid>();
        foreach (var node in nodes)
        {
            if (visited.Contains(node.SnapshotID)) continue;
            var path = new List<Guid>();
            var indices = new Dictionary<Guid, int>();
            var id = node.SnapshotID;
            while (!visited.Contains(id) && result.TryGetValue(id, out var parentId))
            {
                if (indices.TryGetValue(id, out int cycleStart))
                {
                    for (int i = cycleStart; i < path.Count; i++)
                        cyclic.Add(path[i]);
                    break;
                }
                indices[id] = path.Count;
                path.Add(id);
                id = parentId;
            }
            visited.UnionWith(path);
        }

        foreach (var id in cyclic)
            result.Remove(id);

        foreach (var node in nodes)
        {
            node.NextSnapshotIDs = [];
            node.IsHead = true;
        }
        foreach (var (childId, parentId) in result)
        {
            nodeDict[parentId].NextSnapshotIDs.Add(childId);
            nodeDict[parentId].IsHead = false;
        }

        return result;
    }

    #endregion

    #region Node View Creation

    private View CreateNodeView(HistoryGraphNodeViewModel vm)
    {
        var frame = new Border
        {
            Stroke = Colors.Gray,
            StrokeThickness = 2,
            StrokeShape = new Microsoft.Maui.Controls.Shapes.RoundRectangle { CornerRadius = 8 },
            BackgroundColor = Color.FromArgb("#2d2d2d"),
            Padding = new Thickness(12, 8),
            HeightRequest = vm.NodeHeight,
            WidthRequest = vm.NodeWidth,
            ZIndex = 2
        };

        var titleLabel = new Label
        {
            Text = vm.DisplayLabel,
            TextColor = Colors.White,
            FontSize = 13,
            LineBreakMode = LineBreakMode.TailTruncation,
            MaxLines = 1,
            VerticalOptions = LayoutOptions.Center
        };

        var timeLabel = new Label
        {
            Text = vm.TimeDisplay,
            TextColor = Color.FromArgb("#999"),
            FontSize = 11,
            HorizontalOptions = LayoutOptions.End,
            VerticalOptions = LayoutOptions.Center
        };

        var bodyGrid = new Grid
        {
            ColumnDefinitions =
            {
                new ColumnDefinition { Width = GridLength.Star },
                new ColumnDefinition { Width = GridLength.Auto }
            }
        };
        bodyGrid.Add(titleLabel, 0, 0);
        bodyGrid.Add(timeLabel, 1, 0);

        frame.Content = bodyGrid;
        UpdateNodeBorderStyle(frame, vm);

        var tapGesture = new TapGestureRecognizer();
        var capturedVm = vm;
        tapGesture.Tapped += (_, _) => OnGraphNodeTapped(capturedVm);
        frame.GestureRecognizers.Add(tapGesture);

        ToolTipProperties.SetText(frame, $"{vm.DisplayLabel}\n{vm.TimeDisplay}");

        return frame;
    }

    private void UpdateNodeBorderStyle(Border border, HistoryGraphNodeViewModel vm)
    {
        if (border.Content is Grid grid && grid.Children.FirstOrDefault() is Label title)
            title.Text = vm.DisplayLabel;
        if (vm.IsCurrentSnapshot)
        {
            border.Stroke = Color.FromArgb("#4A9EFF");
            border.StrokeThickness = 3;
            border.BackgroundColor = Color.FromArgb("#1A304050");
        }
        else if (vm.IsHead)
        {
            border.Stroke = Color.FromArgb("#66BB6A");
            border.StrokeThickness = 2;
            border.BackgroundColor = Color.FromArgb("#2d2d2d");
        }
        else if (vm.Depth > 0)
        {
            border.Stroke = Color.FromArgb("#FF8C00");
            border.StrokeThickness = 1.5;
            border.BackgroundColor = Color.FromArgb("#2d2d2d");
        }
        else
        {
            border.Stroke = Color.FromArgb("#555555");
            border.StrokeThickness = 1.5;
            border.BackgroundColor = Color.FromArgb("#2d2d2d");
        }
        if (vm.SnapshotID == _selectedSnapshotId)
        {
            border.Stroke = Color.FromArgb("#FFB74D");
            border.StrokeThickness = 3;
        }
    }

    #endregion

    #region Node Interaction

    private void OnGraphNodeTapped(HistoryGraphNodeViewModel vm)
    {
        _selectedSnapshotId = vm.SnapshotID;

        // Deselect previous graph node
        if (_selectedNode != null && _selectedNode.View is Border prevBorder)
        {
            prevBorder.StrokeThickness = _selectedNode.IsCurrentSnapshot ? 3 : 2;
            UpdateNodeBorderStyle(prevBorder, _selectedNode);
        }

        // Select new graph node
        _selectedNode = vm;
        if (vm.View is Border border)
        {
            border.Stroke = Color.FromArgb("#FFB74D");
            border.StrokeThickness = 3;
        }

        RefreshListRows();

        var selectedNode = ToHistoryGraphNode(vm);
        _provider?.OnNodeSelected(selectedNode);

        ShowDetailsPanel(selectedNode);
    }

    private static HistoryGraphNode ToHistoryGraphNode(HistoryGraphNodeViewModel vm) => new()
    {
        SnapshotID = vm.SnapshotID,
        PreviousSnapshotID = vm.PreviousSnapshotID,
        NextSnapshotIDs = vm.NextSnapshotIDs,
        SavedAt = vm.SavedAt,
        ChangeReason = vm.ChangeReason,
        DetailedChangeReason = vm.DetailedChangeReason,
        ChangedByUserDisplayName = vm.ChangedByUserDisplayName,
        ChangedByUser = vm.ChangedByUser,
        IsCurrentSnapshot = vm.IsCurrentSnapshot,
        IsHead = vm.IsHead,
        NodeKind = vm.NodeKind,
        RpcDomain = vm.RpcDomain,
        RpcOperation = vm.RpcOperation,
        SnapshotReason = vm.SnapshotReason,
        ResourceCount = vm.ResourceCount,
    };

    private void ShowDetailsPanel(HistoryGraphNode node)
    {
        _selectedHistoryNode = node;
        DetailsPanel.IsVisible = true;
        DetailsSavedAtLabel.Text = node.SavedAt == DateTime.MinValue
            ? "Unknown time"
            : node.SavedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
        DetailsAuthorLabel.Text = $"By: {node.ChangedByUserDisplayName}";
        DetailsChangeReasonLabel.Text = node.ChangeReason?.Trim() ?? string.Empty;
        DetailsRestoreButton.IsEnabled = !node.IsCurrentSnapshot;
        DetailsRestoreButton.Text = node.IsCurrentSnapshot ? "(Current)" : Localized._Apply;

        ClearDetailsPanelExtension();
        var extension = _provider?.GetDetailsPanelExtension(node);
        if (extension is not null)
        {
            DetailsExtensionContainer.Children.Add(extension);
        }
    }

    private void ClearDetailsPanelExtension()
    {
        DetailsExtensionContainer.Children.Clear();
    }

    private async void OnChangeReasonDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (_selectedHistoryNode is not { } node) return;
        await ShowDetailedInfoOverlayAsync(node);
    }

    private async Task ShowDetailedInfoOverlayAsync(HistoryGraphNode node)
    {
        int loadVersion = ++_detailLoadVersion;
        _activeDetailFilePath = null;

        DetailedInfoOverlay.IsVisible = true;
        DetailedInfoContentStack.Children.Clear();
        DetailedInfoLoadingIndicator.IsVisible = DetailedInfoLoadingIndicator.IsRunning = true;
        DetailedInfoOpenFileButton.IsEnabled = false;
        DetailedInfoOpenFileHintLabel.IsVisible = false;

        bool isPatch = string.Equals(node.NodeKind, "patch", StringComparison.OrdinalIgnoreCase);
        UpdateDetailedInfoHeader(isPatch);

        ProjectHistoryNodeDetail? detail = null;
        try
        {
            if (NodeDetailLoader is not null)
                detail = await NodeDetailLoader(node);
            else if (_provider is not null)
                detail = await _provider.GetNodeDetailAsync(node);
        }
        catch (Exception ex)
        {
            Logger.Log(ex, "Load history node detail", this);
            detail = BuildFallbackDetail(node, ex.Message);
        }

        if (loadVersion != _detailLoadVersion || !DetailedInfoOverlay.IsVisible)
            return;

        detail ??= BuildFallbackDetail(node, null);
        DetailedInfoLoadingIndicator.IsVisible = DetailedInfoLoadingIndicator.IsRunning = false;
        RenderDetailedInfo(detail);
    }

    private void UpdateDetailedInfoHeader(bool isPatch)
    {
        DetailedInfoTitleLabel.Text = Localized.DraftSettingPage_Tab_History_Detail_Title;
        DetailedInfoKindLabel.Text = isPatch
            ? Localized.DraftSettingPage_Tab_History_Kind_Patch
            : Localized.DraftSettingPage_Tab_History_Kind_Snapshot;
        DetailedInfoKindBadge.BackgroundColor = isPatch
            ? Color.FromArgb("#2563EB")
            : Color.FromArgb("#059669");
        DetailedInfoOpenFileButton.Text = isPatch
            ? Localized.DraftSettingPage_Tab_History_Detail_OpenPatchFile
            : Localized.DraftSettingPage_Tab_History_Detail_OpenSnapshotFile;
    }

    private static ProjectHistoryNodeDetail BuildFallbackDetail(HistoryGraphNode node, string? error) => new()
    {
        SnapshotId = node.SnapshotID,
        ParentId = node.PreviousSnapshotID,
        NodeKind = node.NodeKind,
        SavedAtLocal = node.SavedAt,
        SavedAtUtc = node.SavedAt == default ? default : node.SavedAt.ToUniversalTime(),
        ChangeReason = node.ChangeReason,
        DetailedChangeReason = node.DetailedChangeReason,
        ChangedBy = node.ChangedByUserDisplayName,
        ChangedByUserId = node.ChangedByUser,
        RpcDomain = node.RpcDomain,
        RpcOperation = node.RpcOperation,
        SnapshotReason = node.SnapshotReason,
        ResourceCount = node.ResourceCount,
        FileExists = false,
        ReadError = error
    };

    private void RenderDetailedInfo(ProjectHistoryNodeDetail detail)
    {
        DetailedInfoContentStack.Children.Clear();
        bool isPatch = string.Equals(detail.NodeKind, "patch", StringComparison.OrdinalIgnoreCase);
        UpdateDetailedInfoHeader(isPatch);

        // 1. Change message & detailed change description
        var messageCard = CreateSectionCard();
        var messageStack = new VerticalStackLayout { Spacing = 6 };
        messageStack.Children.Add(new Label
        {
            Text = string.IsNullOrWhiteSpace(detail.ChangeReason)
                ? Localized.DraftSettingPage_Tab_History_UnknownOperation
                : detail.ChangeReason.Trim(),
            FontSize = 15,
            FontAttributes = FontAttributes.Bold,
            TextColor = Colors.White,
            LineBreakMode = LineBreakMode.WordWrap
        });

        if (!string.IsNullOrWhiteSpace(detail.DetailedChangeReason))
        {
            messageStack.Children.Add(new Label
            {
                Text = Localized.DraftSettingPage_Tab_History_Detail_DetailedMessage,
                FontSize = 11,
                TextColor = Color.FromArgb("#9CA3AF")
            });
            messageStack.Children.Add(new Label
            {
                Text = detail.DetailedChangeReason.Trim(),
                FontSize = 13,
                TextColor = Color.FromArgb("#E5E7EB"),
                LineBreakMode = LineBreakMode.WordWrap
            });
        }
        messageCard.Content = messageStack;
        DetailedInfoContentStack.Children.Add(messageCard);

        // 2. Patch operations OR Snapshot reason
        if (isPatch)
        {
            var patchCard = CreateSectionCard();
            var patchStack = new VerticalStackLayout { Spacing = 6 };
            string headerText = detail.HasBeforeValues
                ? $"{Localized.DraftSettingPage_Tab_History_Detail_PatchOps} ({detail.PatchOperations.Count}) · Undo ops: {detail.BeforeValuesCount}"
                : $"{Localized.DraftSettingPage_Tab_History_Detail_PatchOps} ({detail.PatchOperations.Count})";
            patchStack.Children.Add(new Label
            {
                Text = headerText,
                FontSize = 13,
                FontAttributes = FontAttributes.Bold,
                TextColor = Color.FromArgb("#93C5FD")
            });

            if (!string.IsNullOrWhiteSpace(detail.RpcParametersSummary))
            {
                patchStack.Children.Add(new Label
                {
                    Text = detail.RpcParametersSummary,
                    FontSize = 12,
                    TextColor = Color.FromArgb("#D1D5DB"),
                    LineBreakMode = LineBreakMode.WordWrap
                });
            }

            if (detail.PatchOperations.Count == 0)
            {
                patchStack.Children.Add(new Label
                {
                    Text = string.IsNullOrWhiteSpace(detail.ReadError)
                        ? Localized.DraftSettingPage_Tab_History_Detail_PatchOps_Empty
                        : $"{Localized.DraftSettingPage_Tab_History_Detail_PatchOps_Empty}: {detail.ReadError}",
                    FontSize = 12,
                    TextColor = Color.FromArgb("#9CA3AF"),
                    LineBreakMode = LineBreakMode.WordWrap
                });
            }
            else
            {
                for (int i = 0; i < detail.PatchOperations.Count; i++)
                {
                    var op = detail.PatchOperations[i];
                    var opBorder = new Border
                    {
                        BackgroundColor = Color.FromArgb("#1E1E1E"),
                        Stroke = Color.FromArgb("#3F3F46"),
                        StrokeThickness = 1,
                        StrokeShape = new RoundRectangle { CornerRadius = 6 },
                        Padding = new Thickness(8, 6)
                    };

                    var opStack = new VerticalStackLayout { Spacing = 2 };
                    var opHeader = new HorizontalStackLayout { Spacing = 6 };
                    opHeader.Children.Add(new Label
                    {
                        Text = $"#{i + 1}",
                        FontSize = 11,
                        TextColor = Color.FromArgb("#9CA3AF"),
                        VerticalOptions = LayoutOptions.Center
                    });
                    opHeader.Children.Add(new Border
                    {
                        BackgroundColor = Color.FromArgb("#1E3A5F"),
                        StrokeThickness = 0,
                        StrokeShape = new RoundRectangle { CornerRadius = 4 },
                        Padding = new Thickness(6, 2),
                        Content = new Label
                        {
                            Text = op.Op,
                            FontSize = 11,
                            FontAttributes = FontAttributes.Bold,
                            TextColor = Color.FromArgb("#93C5FD")
                        }
                    });
                    if (!string.IsNullOrWhiteSpace(op.Target))
                    {
                        opHeader.Children.Add(new Label
                        {
                            Text = op.Target,
                            FontSize = 11,
                            TextColor = Color.FromArgb("#D1D5DB"),
                            VerticalOptions = LayoutOptions.Center,
                            LineBreakMode = LineBreakMode.TailTruncation
                        });
                    }
                    opStack.Children.Add(opHeader);

                    if (!string.IsNullOrWhiteSpace(op.Summary))
                    {
                        opStack.Children.Add(new Label
                        {
                            Text = op.Summary,
                            FontSize = 12,
                            TextColor = Colors.White,
                            LineBreakMode = LineBreakMode.WordWrap
                        });
                    }

                    opBorder.Content = opStack;
                    patchStack.Children.Add(opBorder);
                }
            }

            patchCard.Content = patchStack;
            DetailedInfoContentStack.Children.Add(patchCard);
        }
        else
        {
            var reasonCard = CreateSectionCard();
            var reasonStack = new VerticalStackLayout { Spacing = 6 };
            reasonStack.Children.Add(new Label
            {
                Text = Localized.DraftSettingPage_Tab_History_Detail_SnapshotReason,
                FontSize = 13,
                FontAttributes = FontAttributes.Bold,
                TextColor = Color.FromArgb("#6EE7B7")
            });
            reasonStack.Children.Add(new Label
            {
                Text = FormatSnapshotReason(detail.SnapshotReason),
                FontSize = 13,
                TextColor = Colors.White,
                LineBreakMode = LineBreakMode.WordWrap
            });
            if (!string.IsNullOrWhiteSpace(detail.ReadError))
            {
                reasonStack.Children.Add(new Label
                {
                    Text = detail.ReadError,
                    FontSize = 12,
                    TextColor = Colors.OrangeRed,
                    LineBreakMode = LineBreakMode.WordWrap
                });
            }
            reasonCard.Content = reasonStack;
            DetailedInfoContentStack.Children.Add(reasonCard);
        }

        // 3. Metadata details
        var metaCard = CreateSectionCard();
        var metaStack = new VerticalStackLayout { Spacing = 4 };
        AddMetaRow(metaStack, "Snapshot ID", detail.SnapshotId == Guid.Empty ? "Origin (00000000-0000-0000-0000-000000000000)" : detail.SnapshotId.ToString("D"));
        if (detail.ParentId != Guid.Empty)
            AddMetaRow(metaStack, "Parent ID", detail.ParentId.ToString("D"));
        if (isPatch && detail.BaseSnapshotId != Guid.Empty)
            AddMetaRow(metaStack, "Base Snapshot", detail.BaseSnapshotId.ToString("D"));

        string savedTime = detail.SavedAtLocal != default
            ? detail.SavedAtLocal.ToString("yyyy-MM-dd HH:mm:ss.fff")
            : (detail.SavedAtUtc != default ? detail.SavedAtUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss.fff") : "-");
        AddMetaRow(metaStack, "Saved At", savedTime);

        string authorText = detail.ChangedByUserId != Guid.Empty
            ? $"{detail.ChangedBy} ({detail.ChangedByUserId:D})"
            : detail.ChangedBy;
        if (!string.IsNullOrWhiteSpace(authorText))
            AddMetaRow(metaStack, "Changed By", authorText);

        string operatorText = string.IsNullOrWhiteSpace(detail.OperatorDetailName)
            ? detail.Operator.ToString()
            : $"{detail.Operator} ({detail.OperatorDetailName})";
        AddMetaRow(metaStack, "Operator", operatorText);

        if (!string.IsNullOrWhiteSpace(detail.RpcDomain) || !string.IsNullOrWhiteSpace(detail.RpcOperation))
        {
            string rpcText = !string.IsNullOrWhiteSpace(detail.RpcDomain) && !string.IsNullOrWhiteSpace(detail.RpcOperation)
                ? $"{detail.RpcDomain} / {detail.RpcOperation}"
                : (!string.IsNullOrWhiteSpace(detail.RpcOperation) ? detail.RpcOperation : detail.RpcDomain);
            AddMetaRow(metaStack, Localized.DraftSettingPage_Tab_History_RpcOperation, rpcText);
        }

        if (detail.ClipCount > 0 || detail.SoundtrackCount > 0 || detail.AssetCount > 0 || detail.ResourceCount > 0 || detail.Duration > 0 || detail.AudioDuration > 0)
        {
            AddMetaRow(metaStack, "Stats",
                $"Clips: {detail.ClipCount} · Tracks: {detail.SoundtrackCount} · Assets: {detail.AssetCount} · Resources: {detail.ResourceCount} · Duration: {detail.Duration}f (Audio: {detail.AudioDuration}f)");
        }

        if (!string.IsNullOrWhiteSpace(detail.RelativePath))
            AddMetaRow(metaStack, "Relative Path", detail.RelativePath);
        if (!string.IsNullOrWhiteSpace(detail.FilePath))
            AddMetaRow(metaStack, "File Path", detail.FilePath);
        if (detail.FileSizeBytes > 0)
            AddMetaRow(metaStack, "File Size", FormatByteSize(detail.FileSizeBytes));

        metaCard.Content = metaStack;
        DetailedInfoContentStack.Children.Add(metaCard);

        // 4. Open file button state
        if (detail.FileExists && !string.IsNullOrWhiteSpace(detail.FilePath))
        {
            _activeDetailFilePath = detail.FilePath;
            DetailedInfoOpenFileButton.IsEnabled = true;
            DetailedInfoOpenFileHintLabel.IsVisible = false;
        }
        else
        {
            _activeDetailFilePath = null;
            DetailedInfoOpenFileButton.IsEnabled = false;
            DetailedInfoOpenFileHintLabel.Text = Localized.DraftSettingPage_Tab_History_Detail_FileUnavailable;
            DetailedInfoOpenFileHintLabel.IsVisible = true;
        }
    }

    private static Border CreateSectionCard() => new()
    {
        BackgroundColor = Color.FromArgb("#2D2D30"),
        Stroke = Color.FromArgb("#454545"),
        StrokeThickness = 1,
        StrokeShape = new RoundRectangle { CornerRadius = 8 },
        Padding = new Thickness(10, 8)
    };

    private static void AddMetaRow(VerticalStackLayout container, string label, string value)
    {
        var row = new Grid
        {
            ColumnDefinitions =
            {
                new ColumnDefinition { Width = new GridLength(110) },
                new ColumnDefinition { Width = GridLength.Star }
            },
            ColumnSpacing = 8
        };
        row.Add(new Label
        {
            Text = label,
            FontSize = 12,
            TextColor = Color.FromArgb("#9CA3AF"),
            VerticalOptions = LayoutOptions.Start
        }, 0);
        row.Add(new Label
        {
            Text = value,
            FontSize = 12,
            TextColor = Color.FromArgb("#E5E7EB"),
            LineBreakMode = LineBreakMode.WordWrap
        }, 1);
        container.Children.Add(row);
    }

    private static string FormatSnapshotReason(string? reason)
    {
        var normalized = reason?.Trim().ToLowerInvariant() ?? string.Empty;
        string? localized = normalized switch
        {
            "origin" => Localized.DraftSettingPage_Tab_History_Reason_Origin,
            "initial" => Localized.DraftSettingPage_Tab_History_Reason_Initial,
            "periodic_count" => Localized.DraftSettingPage_Tab_History_Reason_Count,
            "periodic_time" => Localized.DraftSettingPage_Tab_History_Reason_Time,
            "branch_divergence" => Localized.DraftSettingPage_Tab_History_Reason_Branch,
            "explicit" => Localized.DraftSettingPage_Tab_History_Reason_Explicit,
            "batch" => Localized.DraftSettingPage_Tab_History_Reason_Batch,
            "migration" => Localized.DraftSettingPage_Tab_History_Reason_Migration,
            "rebase" => Localized.DraftSettingPage_Tab_History_Reason_Rebase,
            "non_patchable" => Localized.DraftSettingPage_Tab_History_Reason_NonPatchable,
            _ => null
        };

        if (localized is not null)
            return $"{localized} ({normalized})";
        return string.IsNullOrWhiteSpace(reason) ? Localized.DraftSettingPage_Tab_History_UnknownOperation : reason.Trim();
    }

    private static string FormatByteSize(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:0.##} KB ({bytes:N0} B)";
        return $"{bytes / (1024.0 * 1024.0):0.##} MB ({bytes:N0} B)";
    }

    private async void OnOpenHistoryFileClicked(object? sender, EventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_activeDetailFilePath))
            return;

        DetailedInfoOpenFileButton.IsEnabled = false;
        try
        {
            bool opened = await FileSystemService.OpenFileAsync(_activeDetailFilePath);
            if (!opened)
            {
                DetailedInfoOpenFileHintLabel.Text = Localized.DraftSettingPage_Tab_History_Detail_FileUnavailable;
                DetailedInfoOpenFileHintLabel.IsVisible = true;
            }
        }
        catch (Exception ex)
        {
            Logger.Log(ex, $"Open history file {_activeDetailFilePath}", this);
            DetailedInfoOpenFileHintLabel.Text = ex.Message;
            DetailedInfoOpenFileHintLabel.IsVisible = true;
        }
        finally
        {
            DetailedInfoOpenFileButton.IsEnabled = !string.IsNullOrWhiteSpace(_activeDetailFilePath) && File.Exists(_activeDetailFilePath);
        }
    }

    private void OnDetailedInfoCloseClicked(object? sender, EventArgs e)
    {
        _detailLoadVersion++;
        DetailedInfoOverlay.IsVisible = false;
    }

    private async void OnRestoreClicked(object? sender, EventArgs e)
    {
        if (_selectedSnapshotId is not { } selectedId || _provider is null) return;

        bool success = await _provider.ApplySnapshotAsync(selectedId);
        if (success)
        {
            RefreshSelection();
        }
    }

    #endregion

    #region View Mode Toggle

    private void OnToggleViewClicked(object? sender, EventArgs e)
    {
        _viewMode = _viewMode == HistoryViewMode.Graph
            ? HistoryViewMode.List
            : HistoryViewMode.Graph;
        UpdateViewMode();
    }

    private void UpdateViewMode()
    {
        bool isEmpty = _nodeViewModels.Count == 0 && _currentNodes.Count == 0;
        bool isGraph = _viewMode == HistoryViewMode.Graph;

        GraphViewContainer.IsVisible = isGraph && !isEmpty;
        ListViewContainer.IsVisible = !isGraph && !isEmpty;

        ToggleViewButton.Text = isGraph ? "☰" : "⬡";

        if (isGraph && !isEmpty)
        {
            if (!_graphBuilt)
            {
                BuildGraphView(_currentNodes, _currentSnapshotId);
                _graphBuilt = true;
                _pendingInitialFocus = true;
            }
            TryApplyInitialView();
            UpdateVisibleGraphNodes();
            ConnectionsLayer.Invalidate();
        }
        else if (!isEmpty)
        {
            UpdateVisibleListRows();
        }
    }

    private void OnProviderCurrentSnapshotChanged(object? sender, EventArgs e)
    {
        MainThread.BeginInvokeOnMainThread(() => RefreshSelection());
    }

    #endregion

    #region Pan and Zoom

    private void OnCanvasPanUpdated(object? sender, PanUpdatedEventArgs e)
    {
        switch (e.StatusType)
        {
            case GestureStatus.Started:
                _panStartX = NodesContainer.TranslationX;
                _panStartY = NodesContainer.TranslationY;
                break;
            case GestureStatus.Running:
                NodesContainer.TranslationX = _panStartX + e.TotalX;
                NodesContainer.TranslationY = _panStartY + e.TotalY;
                SyncDrawableTransform();
                ConnectionsLayer.Invalidate();
                break;
            case GestureStatus.Completed:
            case GestureStatus.Canceled:
                break;
        }
    }

    private void OnCanvasPinchUpdated(object? sender, PinchGestureUpdatedEventArgs e)
    {
        if (e.Status == GestureStatus.Started)
        {
            _startScale = NodesContainer.Scale;
        }
        else if (e.Status == GestureStatus.Running)
        {
            double targetScale = Math.Clamp(_startScale * e.Scale, MinScale, MaxScale);

            if (sender is View v)
            {
                double focalX = e.ScaleOrigin.X * v.Width;
                double focalY = e.ScaleOrigin.Y * v.Height;
                ApplyZoom(targetScale, focalX, focalY);
            }
        }
    }

    private void ApplyZoom(double targetScale, double focalX, double focalY)
    {
        double oldScale = NodesContainer.Scale;
        double oldTransX = NodesContainer.TranslationX;
        double oldTransY = NodesContainer.TranslationY;

        if (oldScale <= 0) oldScale = 0.1;

        double contentX = (focalX - oldTransX) / oldScale;
        double contentY = (focalY - oldTransY) / oldScale;

        double newTransX = focalX - (contentX * targetScale);
        double newTransY = focalY - (contentY * targetScale);

        NodesContainer.Scale = targetScale;
        NodesContainer.TranslationX = newTransX;
        NodesContainer.TranslationY = newTransY;

        SyncDrawableTransform();
        ConnectionsLayer.Invalidate();
    }

    private void SyncDrawableTransform()
    {
        _connectionsDrawable.PanX = NodesContainer.TranslationX;
        _connectionsDrawable.PanY = NodesContainer.TranslationY;
        _connectionsDrawable.Scale = NodesContainer.Scale;
        UpdateVisibleGraphNodes();
    }

#if WINDOWS
    private void OnWindowsPointerWheelChanged(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        var ctrlState = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(
            Windows.System.VirtualKey.Control);
        bool ctrlPressed = (ctrlState & Windows.UI.Core.CoreVirtualKeyStates.Down)
                          == Windows.UI.Core.CoreVirtualKeyStates.Down;

        if (!ctrlPressed) return;

        var properties = e.GetCurrentPoint(null).Properties;
        int delta = properties.MouseWheelDelta;

        double scaleFactor = delta > 0 ? 1.15 : 1.0 / 1.15;
        double targetScale = Math.Clamp(NodesContainer.Scale * scaleFactor, MinScale, MaxScale);

        // Use center of canvas as focal point for Ctrl+Scroll zoom
        double focalX = GraphViewContainer.Width / 2;
        double focalY = GraphViewContainer.Height / 2;

        ApplyZoom(targetScale, focalX, focalY);

        e.Handled = true;
    }
#endif

    #endregion

    #region Zoom Controls

    private void OnZoomIn(object? sender, EventArgs e)
    {
        double targetScale = Math.Clamp(NodesContainer.Scale * 1.25, MinScale, MaxScale);
        ApplyZoom(targetScale, GraphViewContainer.Width / 2, GraphViewContainer.Height / 2);
    }

    private void OnZoomOut(object? sender, EventArgs e)
    {
        double targetScale = Math.Clamp(NodesContainer.Scale / 1.25, MinScale, MaxScale);
        ApplyZoom(targetScale, GraphViewContainer.Width / 2, GraphViewContainer.Height / 2);
    }

    private void OnResetView(object? sender, EventArgs e)
    {
        FocusSnapshot(_nodeViewModels.FirstOrDefault(n => n.IsCurrentSnapshot) ?? _nodeViewModels.FirstOrDefault());
    }

    private void OnFitAll(object? sender, EventArgs e)
    {
        if (_nodeViewModels.Count == 0) return;

        double minX = _nodeViewModels.Min(n => n.X) - 50;
        double minY = _nodeViewModels.Min(n => n.Y) - 30;
        double maxX = _nodeViewModels.Max(n => n.X + n.NodeWidth) + 50;
        double maxY = _nodeViewModels.Max(n => n.Y + n.NodeHeight) + 30;

        double contentW = maxX - minX;
        double contentH = maxY - minY;

        if (contentW <= 0 || contentH <= 0) return;

        double viewW = GraphViewContainer.Width > 0 ? GraphViewContainer.Width : 800;
        double viewH = GraphViewContainer.Height > 0 ? GraphViewContainer.Height : 400;

        double scaleX = viewW / contentW;
        double scaleY = viewH / contentH;
        double scale = Math.Min(scaleX, scaleY) * 0.9;
        scale = Math.Clamp(scale, MinScale, MaxScale);

        double transX = -minX * scale + (viewW - contentW * scale) / 2;
        double transY = -minY * scale + (viewH - contentH * scale) / 2;

        NodesContainer.Scale = scale;
        NodesContainer.TranslationX = transX;
        NodesContainer.TranslationY = transY;
        NodesContainer.AnchorX = 0;
        NodesContainer.AnchorY = 0;

        SyncDrawableTransform();
        ConnectionsLayer.Invalidate();
    }

    private void OnGraphViewSizeChanged(object? sender, EventArgs e)
    {
        if (_pendingInitialFocus)
            TryApplyInitialView();
        UpdateVisibleGraphNodes();
    }

    private void TryApplyInitialView()
    {
        if (!_pendingInitialFocus || _viewMode != HistoryViewMode.Graph
            || GraphViewContainer.Width <= 0 || GraphViewContainer.Height <= 0)
            return;

        _pendingInitialFocus = false;
        FocusSnapshot(_nodeViewModels.FirstOrDefault(n => n.IsCurrentSnapshot) ?? _nodeViewModels.FirstOrDefault());
    }

    private void FocusSnapshot(HistoryGraphNodeViewModel? node)
    {
        if (node is null) return;

        const double scale = 1.0;
        double viewW = GraphViewContainer.Width > 0 ? GraphViewContainer.Width : 800;
        double viewH = GraphViewContainer.Height > 0 ? GraphViewContainer.Height : 400;
        NodesContainer.Scale = scale;
        NodesContainer.TranslationX = viewW / 2 - (node.X + node.NodeWidth / 2) * scale;
        NodesContainer.TranslationY = viewH / 2 - (node.Y + node.NodeHeight / 2) * scale;
        SyncDrawableTransform();
        ConnectionsLayer.Invalidate();
    }

    #endregion
}

/// <summary>View mode for the history panel.</summary>
public enum HistoryViewMode
{
    /// <summary>DAG-style graph view with nodes and curved connections.</summary>
    Graph,
    /// <summary>Compact vertical list view with timeline-style dots.</summary>
    List
}
