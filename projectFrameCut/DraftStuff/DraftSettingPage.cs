using projectFrameCut.Editing;
using projectFrameCut.Render.RenderAPIBase.Resources;
using LocalizedResources;
using Microsoft.Maui.Controls.Shapes;
using projectFrameCut.ApplicationAPIBase.Project;
using Path = System.IO.Path;
using Switch = Microsoft.Maui.Controls.Switch;
using projectFrameCut.ApplicationAPIBase.Effect;
using projectFrameCut.ApplicationAPIBase.Views.PropertyPanelBuilders;
using projectFrameCut.ApplicationAPIBase.Views.TabbedView;
using projectFrameCut.Asset;
using projectFrameCut.Controls;
using projectFrameCut.Render;
using projectFrameCut.Render.ClipsAndTracks;
using projectFrameCut.Render.Contracts;
using projectFrameCut.Render.Effect;
using projectFrameCut.Render.Plugin;
using projectFrameCut.Render.PluginIsolation;
using projectFrameCut.Render.RenderAPIBase.EffectAndMixture;
using projectFrameCut.Render.RenderAPIBase.Plugins;
using projectFrameCut.Render.RenderAPIBase.Project;
using projectFrameCut.Render.RPCProtocol;
using projectFrameCut.Services;
using projectFrameCut.Shared;
using System.Diagnostics;
using System.Reflection;
using System.Text.Json;


namespace projectFrameCut.DraftStuff;

public partial class DraftSettingPage
{
    #region init

    private const string WriteCoverAsFirstFrameProperty = "WriteCoverAsFirstFrame";
    private readonly string? standaloneProjectPath;
    private readonly EditingClient? _maintenanceClient;
    private CancellationTokenSource? _uploadCancellation;
    private long _workspaceRevision;
    private EditingClient MaintenanceClient => _maintenanceClient ?? parent.EditingClient
        ?? throw new InvalidOperationException("Editing RPC is unavailable.");
    private Task<View>? statisticsTabTask;

    private bool IsStandaloneJsonMode => !string.IsNullOrWhiteSpace(standaloneProjectPath);

    public View? HistoryTabContent { get; private set; }

    public TabbedView tabView;
    public DraftPage parent;

    public DraftSettingPage(DraftPage parent) : this(parent, false) { }

    internal DraftSettingPage(DraftPage parent, bool historyOnly)
    {
        tabView = new() { AutomationId = "DraftSettings_TabView" };
        tabView.HeadersPanel.BackgroundColor = Colors.Transparent;
        this.parent = parent;
        if (historyOnly) HistoryTabContent = BuildHistoryGraphTab();
        else Build();
    }

    internal DraftSettingPage(string projectPath, EditingClient client)
    {
        tabView = new() { AutomationId = "DraftSettings_TabView" };
        tabView.HeadersPanel.BackgroundColor = Colors.Transparent;
        parent = null!;
        standaloneProjectPath = projectPath;
        _maintenanceClient = client;
        Build();
    }

    public void Build()
    {
        if (IsStandaloneJsonMode)
        {
            tabView.TabItems.Clear();
            tabView.TabItems.Add(new TabbedViewItem
            {
                Header = Localized.MainSettingsPage_Tab_Misc,
                Tag = "advanced",
                Content = BuildAdvancedTab()
            });
            tabView.TabItems.Add(new TabbedViewItem
            {
                Header = Localized.DraftSettingPage_Tab_ClipMgnt,
                Tag = "clipMgnt",
                LazyContentFactory = BuildClipAndAssetManageTab
            });
            tabView.TabItems.Add(new TabbedViewItem
            {
                Header = Localized.DraftSettingPage_AssetFiles_Title,
                Tag = "assetFiles",
                LazyAsyncContentFactory = () => Task.FromResult(BuildAssetFilesTab())
            });
            tabView.TabItems.Add(new TabbedViewItem
            {
                Header = Localized.DraftSettingPage_Tab_ExternalSources,
                Tag = "externalSources",
                LazyAsyncContentFactory = BuildExternalSourcesTabAsync
            });
            tabView.TabItems.Add(new TabbedViewItem
            {
                Header = Localized.DraftSettingPage_Tab_MultiOutput,
                Tag = "multiOutput",
                LazyContentFactory = BuildMultiOutputTab
            });
            tabView.TabItems.Add(new TabbedViewItem
            {
                Header = Localized.DraftSettingPage_Tab_History,
                Tag = "history",
                LazyContentFactory = () => BuildHistoryGraphTab(true)
            });
            tabView.TabItems.Add(new TabbedViewItem
            {
                Header = Localized.DraftSettingPage_Tab_Statistics,
                Tag = "statistics",
                LazyAsyncContentFactory = BuildStatisticsTabAsync
            });
            return;
        }

        tabView.TabItems.Add(new TabbedViewItem
        {
            Header = Localized.MainSettingsPage_Tab_General,
            Tag = "general",
            Content = BuildGeneralTab()
        });
        var historyTabContent = BuildHistoryGraphTab();
        HistoryTabContent = historyTabContent;
        tabView.TabItems.Add(new TabbedViewItem
        {
            Header = Localized.DraftSettingPage_Tab_History,
            Tag = "history",
            Content = historyTabContent
        });
        tabView.TabItems.Add(new TabbedViewItem
        {
            Header = Localized.DraftSettingPage_Tab_Statistics,
            Tag = "statistics",
            LazyAsyncContentFactory = BuildStatisticsTabAsync
        });
        tabView.TabItems.Add(new TabbedViewItem
        {
            Header = Localized.DraftSettingPage_Tab_Messages,
            Tag = "messages",
            Content = BuildHistoryLogsTab()
        });
        tabView.TabItems.Add(new TabbedViewItem
        {
            Header = Localized.DraftSettingPage_AssetFiles_Title,
            Tag = "assetFiles",
            LazyAsyncContentFactory = () => Task.FromResult(BuildAssetFilesTab())
        });
        tabView.TabItems.Add(new TabbedViewItem
        {
            Header = Localized.DraftSettingPage_Tab_ExternalSources,
            Tag = "externalSources",
            LazyAsyncContentFactory = BuildExternalSourcesTabAsync
        });
        tabView.TabItems.Add(new TabbedViewItem
        {
            Header = Localized.DraftSettingPage_Tab_MultiOutput,
            Tag = "multiOutput",
            LazyContentFactory = BuildMultiOutputTab
        });
        if (parent.IsRemoteProject)
        {
            tabView.TabItems.Add(new TabbedViewItem
            {
                Header = Localized.DraftSettingPage_Tab_Remote,
                Tag = "remote",
                LazyContentFactory = BuildRemoteTab
            });
        }
        if (parent.IsSessionOwner)
        {
            tabView.TabItems.Add(new TabbedViewItem
            {
                Header = Localized.DraftSettingPage_Tab_Sessions,
                Tag = "sessions",
                LazyContentFactory = BuildSessionsTab
            });
        }

        tabView.OnTabSwitched += (s, e) =>
        {
            if (tabView.SelectedItem.Tag == "history")
            {
                var clearHistoryButtonsLayout = new HorizontalStackLayout
                {
                    Spacing = 8,
                    HorizontalOptions = LayoutOptions.Start
                };

                var popOutButton = new Button
                {
                    AutomationId = "DraftSettings_HistoryPopOutButton",
                    Text = "↗",
                    Command = new Command(async () =>
                    {
                        var w = new ApplicationAPIBase.Views.MultiWindowView.MultiWindowItem
                        {
                            Title = Localized.DraftSettingPage_Tab_History,
                            Content = BuildHistoryGraphTab(),
                            IsNavigationVisible = false,
                            IsPopOutVisible = true,
                            WidthRequest = 880,
                            HeightRequest = 620,
                            MinimumWindowWidth = 560,
                            MinimumWindowHeight = 400
                        };
                        parent.MainMultiWindowView.AddWindow(w);
                        await Task.Delay(50);
                        parent.MainMultiWindowView.BringToFront(w);
                        await parent.HidePopup();
                    })
                };

                ToolTipProperties.SetText(popOutButton, ApplicationAPIBase.Localize.APIBaseLocalizedResources.Localized?.MultiWindowView_PopOut ?? "As a standalone window");
                clearHistoryButtonsLayout.Add(popOutButton);
                tabView.HeaderRightContent = clearHistoryButtonsLayout;
            }
            else
            {
                tabView.HeaderRightContent = new Border { StrokeThickness = 0, WidthRequest = 1, HeightRequest = 1 };
            }
        };

    }

    #endregion

    #region remote

    private View BuildRemoteTab()
    {
        var session = parent.RemoteSession;
        if (session is null)
            return new Label { Text = Localized.DraftSettingPage_Remote_Status_Disconnected, Margin = 10 };

        var connection = session.Connection;
        var serverName = session.ServerName ?? connection?.Name ?? Localized.DraftPage_RemoteHttpRpc_RemoteProject;
        var status = new Label
        {
            Text = Localized.DraftSettingPage_Remote_Status_Checking,
            FontSize = 16,
            FontAttributes = FontAttributes.Bold,
            TextColor = Colors.Gray
        };
        var address = new Label { FontSize = 12, LineBreakMode = LineBreakMode.WordWrap };
        var serverId = new Label { FontSize = 12, LineBreakMode = LineBreakMode.WordWrap };
        var sessionRole = new Label { FontSize = 12, LineBreakMode = LineBreakMode.WordWrap };
        var lastChecked = new Label { FontSize = 12, TextColor = Colors.Gray };
        var error = new Label
        {
            FontSize = 12,
            TextColor = Colors.OrangeRed,
            LineBreakMode = LineBreakMode.WordWrap,
            IsVisible = false
        };
        var refresh = new Button
        {
            Text = Localized.DraftSettingPage_Remote_Refresh,
            HorizontalOptions = LayoutOptions.Start
        };
        var card = new Border
        {
            Padding = 14,
            Stroke = Colors.Gray,
            StrokeThickness = 1,
            StrokeShape = new RoundRectangle { CornerRadius = 10 },
            Content = new VerticalStackLayout
            {
                Spacing = 6,
                Children =
                {
                    new Label
                    {
                        Text = serverName,
                        FontSize = 20,
                        FontAttributes = FontAttributes.Bold,
                        LineBreakMode = LineBreakMode.WordWrap
                    },
                    new Label
                    {
                        Text = session.IsLocalDaemon
                            ? Localized.DraftSettingPage_Remote_LocalDaemon
                            : Localized.DraftSettingPage_Remote_RemoteServer,
                        TextColor = Colors.Gray
                    },
                    new BoxView { HeightRequest = 1, Color = Colors.Gray, Opacity = 0.35, Margin = new Thickness(0, 4) },
                    status,
                    address,
                    serverId,
                    sessionRole,
                    lastChecked,
                    error
                }
            }
        };
        var root = new ScrollView
        {
            Content = new VerticalStackLayout { Padding = 10, Spacing = 12, Children = { card, refresh } }
        };
        int checking = 0;
        bool? connected = null;
        CancellationTokenSource? monitor = null;

        UpdateConnectionInfo();
        refresh.Clicked += async (_, _) =>
        {
            refresh.IsEnabled = false;
            try { await CheckAsync(CancellationToken.None, true); }
            finally { refresh.IsEnabled = true; }
        };
        root.Loaded += (_, _) => UpdateMonitor();
        root.Unloaded += (_, _) => StopMonitor();
        root.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(VisualElement.IsVisible)) UpdateMonitor();
        };
        return root;

        void UpdateMonitor()
        {
            if (!root.IsVisible)
            {
                StopMonitor();
                return;
            }
            if (monitor is not null) return;
            monitor = new();
            _ = MonitorAsync(monitor.Token);
        }

        void StopMonitor()
        {
            monitor?.Cancel();
            monitor?.Dispose();
            monitor = null;
        }

        void UpdateConnectionInfo()
        {
            var current = session.Connection;
            if (current is RemoteServerConnection http)
            {
                address.Text = Localized.DraftSettingPage_Remote_Address(
                    (http.ActiveAddress ?? http.Addresses.FirstOrDefault())?.AbsoluteUri ?? "-");
            }
            else if (current is DaemonServerConnection daemon)
            {
                address.Text = $"Daemon PID {daemon.Descriptor.ProcessId} | {(daemon.Descriptor.IsUnixSocket ? $"Socket {daemon.Descriptor.SocketPath}" : @$"Named pipe \\.\pipe\{daemon.Descriptor.PipeName}")}";
            }
            var id = session.ServerId ?? current?.Manifest?.ServerId;
            serverId.Text = Localized.DraftSettingPage_Remote_ServerId(id?.ToString("D") ?? "-");
            var roleText = FormatSessionRole(session.SessionRole);
            var sessionIdText = session.SessionInfo is { SessionId: var sid } && sid != Guid.Empty ? sid.ToString("D") : "-";
            sessionRole.Text = $"{roleText} · Session {sessionIdText}";
        }

        async Task CheckAsync(CancellationToken ct, bool showChecking)
        {
            if (Interlocked.Exchange(ref checking, 1) != 0) return;
            try
            {
                if (showChecking)
                {
                    status.Text = Localized.DraftSettingPage_Remote_Status_Checking;
                    status.TextColor = Colors.Gray;
                    error.IsVisible = false;
                }
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(8));
                Stopwatch latency = Stopwatch.StartNew();
                await session.Editing.GetRevisionAsync(timeout.Token);
                latency.Stop();
                connected = true;
                status.Text = Localized.DraftSettingPage_Remote_Status_Connected;
                status.TextColor = Colors.Green;
                error.IsVisible = false;
                lastChecked.Text = Localized.DraftSettingPage_Remote_LastChecked(DateTime.Now.ToString("T"), latency.Elapsed.TotalMilliseconds);
                UpdateConnectionInfo();
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            catch (Exception ex)
            {
                if (connected != false) Logger.Log(ex, "Check remote server connection", this);
                connected = false;
                status.Text = Localized.DraftSettingPage_Remote_Status_Disconnected;
                status.TextColor = Colors.OrangeRed;
                error.Text = ex.Message;
                error.IsVisible = true;
                lastChecked.Text = Localized.DraftSettingPage_Remote_LastChecked(DateTime.Now.ToString("T"), 0);
                UpdateConnectionInfo();
            }
            finally
            {
                Interlocked.Exchange(ref checking, 0);
            }
        }

        async Task MonitorAsync(CancellationToken ct)
        {
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    await CheckAsync(ct, connected is null);
                    await Task.Delay(TimeSpan.FromSeconds(5), ct);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        }
    }

    #endregion

    #region sessions

    private static string FormatSessionRole(EditingSessionRole role) => role switch
    {
        EditingSessionRole.Owner => Localized.DraftSettingPage_Sessions_Role_Owner,
        EditingSessionRole.Master => Localized.DraftSettingPage_Sessions_Role_Master,
        EditingSessionRole.Slave => Localized.DraftSettingPage_Sessions_Role_Slave,
        _ => role.ToString()
    };

    private static Color GetSessionRoleColor(EditingSessionRole role) => role switch
    {
        EditingSessionRole.Owner => Color.FromArgb("#D97706"),
        EditingSessionRole.Master => Color.FromArgb("#2563EB"),
        EditingSessionRole.Slave => Color.FromArgb("#059669"),
        _ => Colors.Gray
    };

    private View BuildSessionsTab()
    {
        var summaryLabel = new Label
        {
            AutomationId = "DraftSettings_Sessions_SummaryLabel",
            FontSize = 14,
            FontAttributes = FontAttributes.Bold,
            Text = Localized.DraftSettingPage_Sessions_Summary(0, 0)
        };
        var ownerLabel = new Label { FontSize = 12, TextColor = Colors.Gray, LineBreakMode = LineBreakMode.WordWrap };
        var lastRefreshedLabel = new Label { FontSize = 12, TextColor = Colors.Gray };
        var errorLabel = new Label
        {
            FontSize = 12,
            TextColor = Colors.OrangeRed,
            LineBreakMode = LineBreakMode.WordWrap,
            IsVisible = false
        };

        var summaryCard = new Border
        {
            Padding = 12,
            Stroke = Colors.Gray,
            StrokeThickness = 1,
            StrokeShape = new RoundRectangle { CornerRadius = 10 },
            Content = new VerticalStackLayout
            {
                Spacing = 4,
                Children = { summaryLabel, ownerLabel, lastRefreshedLabel, errorLabel }
            }
        };

        var refreshButton = new Button
        {
            AutomationId = "DraftSettings_Sessions_RefreshButton",
            Text = Localized.DraftSettingPage_Sessions_Refresh,
            HorizontalOptions = LayoutOptions.Start
        };
        var showRevokedSwitch = new Switch { AutomationId = "DraftSettings_Sessions_ShowRevokedSwitch", IsToggled = false };
        var controlsRow = new HorizontalStackLayout
        {
            Spacing = 12,
            VerticalOptions = LayoutOptions.Center,
            Children =
            {
                refreshButton,
                new HorizontalStackLayout
                {
                    Spacing = 6,
                    VerticalOptions = LayoutOptions.Center,
                    Children =
                    {
                        new Label { Text = Localized.DraftSettingPage_Sessions_ShowRevoked, VerticalOptions = LayoutOptions.Center },
                        showRevokedSwitch
                    }
                }
            }
        };

        var listLayout = new VerticalStackLayout { Spacing = 10 };
        var root = new ScrollView
        {
            Content = new VerticalStackLayout
            {
                Padding = 10,
                Spacing = 12,
                Children = { summaryCard, controlsRow, listLayout }
            }
        };

        int refreshing = 0;
        bool actionInProgress = false;
        List<EditingSessionInfo> lastSessions = [];
        CancellationTokenSource? monitor = null;

        refreshButton.Clicked += async (_, _) =>
        {
            refreshButton.IsEnabled = false;
            try { await RefreshAsync(CancellationToken.None); }
            finally { refreshButton.IsEnabled = true; }
        };
        showRevokedSwitch.Toggled += (_, _) => RenderSessions(lastSessions);

        root.Loaded += (_, _) => UpdateMonitor();
        root.Unloaded += (_, _) => StopMonitor();
        root.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(VisualElement.IsVisible)) UpdateMonitor();
        };
        return root;

        void UpdateMonitor()
        {
            if (!root.IsVisible)
            {
                StopMonitor();
                return;
            }
            if (monitor is not null) return;
            monitor = new();
            _ = MonitorAsync(monitor.Token);
        }

        void StopMonitor()
        {
            monitor?.Cancel();
            monitor?.Dispose();
            monitor = null;
        }

        async Task MonitorAsync(CancellationToken ct)
        {
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    if (!actionInProgress)
                        await RefreshAsync(ct);
                    await Task.Delay(TimeSpan.FromSeconds(5), ct);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        }

        async Task RefreshAsync(CancellationToken ct)
        {
            if (Interlocked.Exchange(ref refreshing, 1) != 0) return;
            try
            {
                var client = parent.EditingClient;
                if (client is null)
                {
                    errorLabel.Text = "Editing RPC is unavailable.";
                    errorLabel.IsVisible = true;
                    return;
                }
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(8));
                var response = await client.ListEditingSessionsAsync(timeout.Token);
                var sessions = response.Sessions;
                lastSessions = sessions;
                errorLabel.IsVisible = false;
                lastRefreshedLabel.Text = DateTime.Now.ToString("T");
                RenderSessions(sessions);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            catch (Exception ex)
            {
                Logger.Log(ex, "List editing sessions", this);
                errorLabel.Text = ex.Message;
                errorLabel.IsVisible = true;
            }
            finally
            {
                Interlocked.Exchange(ref refreshing, 0);
            }
        }

        void RenderSessions(List<EditingSessionInfo> sessions)
        {
            var activeSessions = sessions.Where(s => !s.Revoked).ToList();
            var totalLocks = activeSessions.Sum(s => s.HeldClipIds.Count);
            summaryLabel.Text = Localized.DraftSettingPage_Sessions_Summary(activeSessions.Count, totalLocks);
            var owner = activeSessions.FirstOrDefault(s => s.Role == EditingSessionRole.Owner);
            ownerLabel.Text = owner is null
                ? "-"
                : $"{Localized.DraftSettingPage_Sessions_CurrentOwner}: {owner.DisplayName} ({owner.SessionId:D})";

            var visible = (showRevokedSwitch.IsToggled ? sessions : activeSessions)
                .OrderBy(s => s.Revoked ? 1 : 0)
                .ThenBy(s => s.Role == EditingSessionRole.Owner ? 0 : s.Role == EditingSessionRole.Master ? 1 : 2)
                .ThenBy(s => s.CreatedAtUtc)
                .ToList();

            listLayout.Clear();
            if (visible.Count == 0)
            {
                listLayout.Add(new Label { Text = Localized.DraftSettingPage_Sessions_Empty, TextColor = Colors.Gray });
                return;
            }
            foreach (var session in visible)
                listLayout.Add(BuildSessionCard(session));
        }

        View BuildSessionCard(EditingSessionInfo info)
        {
            var roleBadge = new Border
            {
                Padding = new Thickness(8, 2),
                BackgroundColor = GetSessionRoleColor(info.Role),
                StrokeThickness = 0,
                StrokeShape = new RoundRectangle { CornerRadius = 6 },
                VerticalOptions = LayoutOptions.Center,
                Content = new Label
                {
                    Text = FormatSessionRole(info.Role),
                    FontSize = 11,
                    FontAttributes = FontAttributes.Bold,
                    TextColor = Colors.White
                }
            };

            string statusText;
            Color statusColor;
            if (info.Revoked)
            {
                statusText = Localized.DraftSettingPage_Sessions_Status_Revoked;
                statusColor = Colors.Gray;
            }
            else if (info.Connected)
            {
                statusText = Localized.DraftSettingPage_Sessions_Status_Connected(Math.Max(1, info.ActiveConnectionCount));
                statusColor = Colors.Green;
            }
            else
            {
                statusText = Localized.DraftSettingPage_Sessions_Status_Disconnected;
                statusColor = Colors.Orange;
            }

            var header = new HorizontalStackLayout
            {
                Spacing = 8,
                VerticalOptions = LayoutOptions.Center,
                Children =
                {
                    new Label
                    {
                        Text = string.IsNullOrWhiteSpace(info.DisplayName) ? info.SessionId.ToString("D") : info.DisplayName,
                        FontSize = 16,
                        FontAttributes = FontAttributes.Bold,
                        VerticalOptions = LayoutOptions.Center
                    },
                    roleBadge,
                    new Label
                    {
                        Text = statusText,
                        FontSize = 12,
                        TextColor = statusColor,
                        VerticalOptions = LayoutOptions.Center
                    }
                }
            };

            var details = new VerticalStackLayout { Spacing = 3 };
            details.Add(header);
            var idLine = string.IsNullOrWhiteSpace(info.ClientId) || string.Equals(info.ClientId, info.DisplayName, StringComparison.Ordinal)
                ? $"Session ID: {info.SessionId:D}"
                : $"Session ID: {info.SessionId:D} · Client: {info.ClientId}";
            details.Add(new Label { Text = idLine, FontSize = 11, TextColor = Colors.Gray, LineBreakMode = LineBreakMode.WordWrap });

            var transportText = string.IsNullOrWhiteSpace(info.TransportKind) ? "-" : info.TransportKind;
            if (!string.IsNullOrEmpty(info.PipeToken))
                transportText += $" ({info.PipeToken[..Math.Min(8, info.PipeToken.Length)]}...)";
            details.Add(new Label { Text = Localized.DraftSettingPage_Sessions_Transport(transportText), FontSize = 12 });

            var timeText = info.LastActivityUtc is { } lastAct
                ? $"{info.CreatedAtUtc.ToLocalTime():g} · {lastAct.ToLocalTime():T}"
                : $"{info.CreatedAtUtc.ToLocalTime():g}";
            details.Add(new Label { Text = timeText, FontSize = 11, TextColor = Colors.Gray });

            if (info.HeldClipIds.Count > 0)
            {
                var clipNames = info.HeldClipIds.Take(5)
                    .Select(id => parent.Clips.TryGetValue(id, out var clip) && !string.IsNullOrWhiteSpace(clip.DisplayName)
                        ? clip.DisplayName
                        : id.ToString("N")[..8]);
                var suffix = info.HeldClipIds.Count > 5 ? $" (+{info.HeldClipIds.Count - 5})" : string.Empty;
                details.Add(new Label
                {
                    Text = $"{Localized.DraftSettingPage_Sessions_HeldLocks(info.HeldClipIds.Count)}: {string.Join(", ", clipNames)}{suffix}",
                    FontSize = 12,
                    LineBreakMode = LineBreakMode.WordWrap
                });
                if (info.HasDirtyLocks)
                {
                    details.Add(new Label
                    {
                        Text = Localized.DraftSettingPage_Sessions_HasDirtyLocks,
                        FontSize = 12,
                        TextColor = Colors.OrangeRed
                    });
                }
            }

            if (info.Role == EditingSessionRole.Owner)
            {
                details.Add(new Label
                {
                    Text = Localized.DraftSettingPage_Sessions_CurrentOwner,
                    FontSize = 12,
                    TextColor = Color.FromArgb("#D97706"),
                    Margin = new Thickness(0, 4, 0, 0)
                });
            }
            else if (!info.Revoked)
            {
                var buttons = new HorizontalStackLayout { Spacing = 8, Margin = new Thickness(0, 6, 0, 0) };
                if (info.HeldClipIds.Count > 0)
                {
                    var unlockButton = new Button { Text = Localized.DraftSettingPage_Sessions_ForceUnlock };
                    unlockButton.Clicked += async (_, _) => await RunSessionActionAsync(() => ForceUnlockAsync(info));
                    buttons.Add(unlockButton);
                }
                var terminateButton = new Button
                {
                    Text = Localized.DraftSettingPage_Sessions_Terminate,
                    BackgroundColor = Colors.IndianRed,
                    TextColor = Colors.White
                };
                terminateButton.Clicked += async (_, _) => await RunSessionActionAsync(() => TerminateAsync(info));
                buttons.Add(terminateButton);
                details.Add(buttons);
            }

            return new Border
            {
                Padding = 12,
                Stroke = Colors.Gray,
                StrokeThickness = 1,
                StrokeShape = new RoundRectangle { CornerRadius = 10 },
                Opacity = info.Revoked ? 0.65 : 1.0,
                Content = details
            };
        }

        async Task RunSessionActionAsync(Func<Task> action)
        {
            if (actionInProgress) return;
            actionInProgress = true;
            try
            {
                await action();
                await RefreshAsync(CancellationToken.None);
            }
            catch (Exception ex)
            {
                Logger.Log(ex, "Manage editing session", this);
                await ShowInfoAsync(ex.Message);
            }
            finally
            {
                actionInProgress = false;
            }
        }

        async Task ForceUnlockAsync(EditingSessionInfo info)
        {
            var client = parent.EditingClient ?? throw new InvalidOperationException("Editing RPC is unavailable.");
            bool rollback = true;
            if (info.HasDirtyLocks)
            {
                var commitChoice = Localized.DraftSettingPage_Sessions_CommitAndUnlock;
                var rollbackChoice = Localized.DraftSettingPage_Sessions_RollbackAndUnlock;
                var choice = await parent.DisplayActionSheetAsync(
                    Localized.DraftSettingPage_Sessions_ForceUnlockConfirm(info.DisplayName, info.HeldClipIds.Count),
                    Localized._Cancel, null, commitChoice, rollbackChoice);
                if (choice == commitChoice) rollback = false;
                else if (choice == rollbackChoice) rollback = true;
                else return;
            }
            else if (!await ConfirmAsync(Localized._Warn, Localized.DraftSettingPage_Sessions_ForceUnlockConfirm(info.DisplayName, info.HeldClipIds.Count)))
            {
                return;
            }

            await client.ReleaseClipLocksAsync(new()
            {
                ClipIds = [.. info.HeldClipIds],
                Force = true,
                Rollback = rollback,
            });
        }

        async Task TerminateAsync(EditingSessionInfo info)
        {
            var client = parent.EditingClient ?? throw new InvalidOperationException("Editing RPC is unavailable.");
            bool commitDirty = false;
            if (info.HasDirtyLocks)
            {
                var commitChoice = Localized.DraftSettingPage_Sessions_CommitAndTerminate;
                var rollbackChoice = Localized.DraftSettingPage_Sessions_RollbackAndTerminate;
                var choice = await parent.DisplayActionSheetAsync(
                    Localized.DraftSettingPage_Sessions_TerminateDirtyPrompt(info.DisplayName),
                    Localized._Cancel, null, commitChoice, rollbackChoice);
                if (choice == commitChoice) commitDirty = true;
                else if (choice == rollbackChoice) commitDirty = false;
                else return;
            }
            else if (!await ConfirmAsync(Localized._Warn, Localized.DraftSettingPage_Sessions_TerminateConfirm(info.DisplayName)))
            {
                return;
            }

            await client.RevokeEditingSessionAsync(new()
            {
                SessionId = info.SessionId,
                CommitDirty = commitDirty,
            });
        }
    }

    #endregion

    #region external sources

    private async Task<View> BuildExternalSourcesTabAsync()
    {
        var rows = new VerticalStackLayout { Spacing = 12, Padding = 10 };
        var search = new SearchBar { AutomationId = "DraftSettings_ExternalSources_SearchBar", Placeholder = Localized.DraftPage_AddClipView_Search };
        var refresh = new Button { AutomationId = "DraftSettings_ExternalSources_RefreshButton", Text = Localized.DraftSettingPage_ExternalSources_Refresh };
        var panel = new Grid { RowSpacing = 8, RowDefinitions = [new RowDefinition { Height = GridLength.Auto }, new RowDefinition { Height = GridLength.Auto }, new RowDefinition { Height = GridLength.Star }] };
        panel.Add(search, 0, 0);
        panel.Add(refresh, 0, 1);
        panel.Add(new ScrollView { Content = rows }, 0, 2);
        var searchableRows = new List<(View View, string Text, Label? Section)>();
        var sections = new List<Label>();
        var emptyMessages = new List<View>();
        var refreshing = false;

        void Filter(string? query)
        {
            var hasQuery = !string.IsNullOrWhiteSpace(query);
            var visibleSections = new HashSet<Label>();
            foreach (var row in searchableRows)
            {
                row.View.IsVisible = !hasQuery || row.Text.Contains(query!.Trim(), StringComparison.CurrentCultureIgnoreCase);
                if (row.View.IsVisible && row.Section is not null) visibleSections.Add(row.Section);
            }
            foreach (var section in sections) section.IsVisible = !hasQuery || visibleSections.Contains(section);
            foreach (var message in emptyMessages) message.IsVisible = !hasQuery;
        }

        Label AddSection(string text)
        {
            var section = new Label { Text = text, FontSize = 18, FontAttributes = FontAttributes.Bold };
            sections.Add(section);
            rows.Add(section);
            return section;
        }

        void AddEmptyMessage(string text)
        {
            var message = new Label { Text = text };
            emptyMessages.Add(message);
            rows.Add(message);
        }

        void AddSearchableRow(View view, string text, Label? section)
        {
            searchableRows.Add((view, text, section));
            rows.Add(view);
        }

        async Task RefreshAsync()
        {
            if (refreshing) return;
            refreshing = true;
            refresh.IsEnabled = false;
            rows.Clear();
            searchableRows.Clear();
            sections.Clear();
            emptyMessages.Clear();
            try
            {
                if (IsStandaloneJsonMode) rows.Add(new Label { Text = Localized.DraftSettingPage_ExternalSources_OpenProject });
                var installedManifestIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                if (!IsStandaloneJsonMode && parent.IsRemoteProject || ProjectExternalSourceService.AllowAssemblySources)
                {
                    var section = AddSection(Localized.DraftSettingPage_ExternalSources_Assembly);
                    try
                    {
                        var index = ReadResult<ProjectExternalSourceIndex>((await MaintainAsync(ProjectMaintenanceOperation.ListExternalSources)).Json);
                        installedManifestIds.UnionWith(index.Assets.Select(x => x.Manifest.Id));
                        var client = IsStandaloneJsonMode ? null : parent.RenderClient;
                        if (!IsStandaloneJsonMode && !parent.IsRemoteProject && client is null) RenderRpcBootstrap.TryGetClient(out client);
                        var sources = client is null ? new ProjectExternalSourceCatalog() : await client.ListProjectExternalSourcesAsync(new() { ProjectRoot = parent.WorkingPath });
                        foreach (var entry in index.Assets.Where(a => !sources.Sources.Any(x => x.ImportId == a.ImportId)))
                            sources.Sources.Add(new()
                            {
                                ImportId = entry.ImportId,
                                ManifestSha256 = entry.ManifestSha256,
                                ManifestId = entry.Manifest.Id,
                                Name = entry.Manifest.Name,
                                Author = entry.Manifest.Author,
                                Version = entry.Manifest.Version,
                                Description = entry.Manifest.Description ?? "",
                                Sources = entry.Sources,
                                AudioSources = entry.AudioSources,
                                MaskSources = entry.MaskSources,
                            });
                        if (sources.Sources.Count == 0) AddEmptyMessage(Localized.DraftSettingPage_ExternalSources_Empty);
                        foreach (var source in sources.Sources.OrderBy(x => x.Name))
                        {
                            AddCard(source.Name, $"{source.Author} · {source.Version}\n{source.ManifestId}\n{source.Description}",
                                source.Sources.Select(x => x.Name).Concat(source.AudioSources.Select(x => x.Name)).Concat(source.MaskSources.Select(x => x.Name)),
                                source.Loaded, source.Error, !IsStandaloneJsonMode, IsStandaloneJsonMode || !parent.IsReadonly,
                                () => SetSourceLoadedAsync(source, true),
                                () => SetSourceLoadedAsync(source, false),
                                () => RemoveSourceAsync(source),
                                Localized.DraftSettingPage_ExternalSources_RemoveAssembly, section);
                        }
                    }
                    catch (Exception ex)
                    {
                        Logger.Log(ex, "List project external sources", this);
                        rows.Add(new Label { Text = ex.Message });
                    }
                }

                if (!IsStandaloneJsonMode && parent.EditingClient is { } resourceEditing
                    && (parent.IsRemoteProject || ProjectExternalSourceService.AllowAssemblySources))
                {
                    var section = AddSection($"{Localized.AppShell_ResourcesTab} · Assembly");
                    try
                    {
                        await ProjectResourceMigration.EnsureAsync(parent);
                        var resourceClient = new ProjectResourceClient(resourceEditing);
                        var librarySources = new List<(string Scope, ProjectResourceRecord Record)>();
                        foreach (var library in await resourceClient.ListLibrariesAsync())
                        {
                            var offset = 0;
                            while (true)
                            {
                                var page = await resourceClient.QueryAsync(new()
                                {
                                    Scope = library.Scope,
                                    Kind = ProjectResourceKinds.AssemblySource,
                                    Offset = offset,
                                    Limit = 200
                                });
                                librarySources.AddRange(page.Items.Select(record => (library.Scope, record)));
                                if (!page.HasMore) break;
                                offset += page.Items.Count;
                            }
                        }
                        var availableSources = new List<(string Scope, ProjectResourceRecord Record)>();
                        foreach (var (scope, record) in librarySources)
                        {
                            var package = ProjectResourceClient.ReadPackage(
                                await resourceClient.DownloadPackageAsync(scope, record.Id, record.ContentHash));
                            if (!package.Files.TryGetValue(ProjectExternalSourceDatabase.ManifestFileName, out var manifestBytes))
                                throw new InvalidDataException($"Assembly source '{record.Name}' has no manifest.");
                            var manifest = JsonSerializer.Deserialize<ProjectExternalSourceManifest>(
                                manifestBytes, new JsonSerializerOptions(JsonSerializerDefaults.Web))
                                ?? throw new InvalidDataException($"Assembly source '{record.Name}' has an empty manifest.");
                            if (!installedManifestIds.Contains(manifest.Id)) availableSources.Add((scope, record));
                        }
                        if (availableSources.Count == 0) AddEmptyMessage(Localized.DraftSettingPage_ExternalSources_Empty);
                        foreach (var (scope, record) in availableSources.OrderBy(x => x.Record.Name, StringComparer.CurrentCultureIgnoreCase))
                        {
                            var info = new VerticalStackLayout { Spacing = 6 };
                            info.Add(new Label { Text = record.Name, FontSize = 16, FontAttributes = FontAttributes.Bold });
                            info.Add(new Label
                            {
                                Text = $"{(scope == "project" ? "项目资源库" : "全局资源库")} · {record.Kind}\n{record.Description}",
                                FontSize = 12
                            });
                            var add = new Button { Text = Localized.ProjectExternalSource_Add, IsEnabled = !parent.IsReadonly };
                            add.Clicked += async (_, _) => await RunAsync(async () =>
                                await ProjectExternalSourceService.ImportLibrarySourceAsync(parent, resourceClient, scope, record));
                            info.Add(add);
                            AddSearchableRow(new Border { Padding = 12, StrokeShape = new RoundRectangle { CornerRadius = 8 }, Content = info },
                                $"{record.Name}\n{scope}\n{record.Kind}\n{record.Description}", section);
                        }
                    }
                    catch (Exception ex)
                    {
                        Logger.Log(ex, "List library external sources", this);
                        rows.Add(new Label { Text = ex.Message });
                    }
                }

                if (!IsStandaloneJsonMode && parent.IsRemoteProject || ProjectExternalSourceService.AllowRpcSources)
                {
                    var section = AddSection(Localized.DraftSettingPage_ExternalSources_Rpc);
                    var client = IsStandaloneJsonMode ? null : parent.RenderClient;
                    if (!IsStandaloneJsonMode && !parent.IsRemoteProject && client is null) RenderRpcBootstrap.TryGetClient(out client);
                    if (client is not null)
                    {
                        try
                        {
                            var clients = await client.ListExternalVideoSourceClientsAsync();
                            if (clients.Clients.Count == 0) AddEmptyMessage(Localized.DraftSettingPage_ExternalSources_Empty);
                            foreach (var rpc in clients.Clients.OrderBy(x => x.ClientName))
                                AddCard(rpc.ClientName, rpc.ClientId.ToString(),
                                    rpc.Sources.Select(x => x.Name).Concat(rpc.AudioSources.Select(x => x.Name)).Concat(rpc.MaskSources.Select(x => x.Name)),
                                    rpc.Loaded, string.Empty, true, true,
                                    () => ManageRpcClientAsync(client, rpc.ClientId, ExternalVideoSourceClientAction.Load),
                                    () => ManageRpcClientAsync(client, rpc.ClientId, ExternalVideoSourceClientAction.Unload),
                                    () => ManageRpcClientAsync(client, rpc.ClientId, ExternalVideoSourceClientAction.Remove),
                                    Localized.DraftSettingPage_ExternalSources_RemoveRpc, section);
                        }
                        catch (Exception ex)
                        {
                            Logger.Log(ex, "List RPC external source clients", this);
                            rows.Add(new Label { Text = ex.Message });
                        }
                    }
                    else AddEmptyMessage(Localized.DraftSettingPage_ExternalSources_Empty);
                }
                Filter(search.Text);
            }
            finally
            {
                refresh.IsEnabled = true;
                refreshing = false;
            }
        }

        async Task RunAsync(Func<Task> action)
        {
            if (!panel.IsEnabled) return;
            panel.IsEnabled = false;
            try
            {
                await action();
                if (!IsStandaloneJsonMode)
                {
                    await parent.AddClipView.RefreshExternalSourcesAsync();
                    await parent.RefreshPreviewFromCurrentProviderAsync();
                }
            }
            catch (Exception ex)
            {
                Logger.Log(ex, "Manage external source", this);
                await ShowInfoAsync(ex.Message);
            }
            finally
            {
                await RefreshAsync();
                panel.IsEnabled = true;
            }
        }

        async Task SetSourceLoadedAsync(ProjectExternalSourceStatus source, bool loaded)
        {
            if (!parent.IsRemoteProject)
            {
                await ProjectExternalSourceService.SetLoadedAsync(parent.WorkingPath, source.ImportId, loaded, source.ManifestSha256);
                return;
            }
            var client = parent.RenderClient ?? throw new InvalidOperationException("Rendering RPC is unavailable.");
            var catalog = await client.ListProjectExternalSourcesAsync(new() { ProjectRoot = parent.WorkingPath });
            var selection = catalog.Sources.Where(s => s.Loaded && s.ImportId != source.ImportId)
                .Select(s => new ProjectExternalSourceApproval { ImportId = s.ImportId, ManifestSha256 = s.ManifestSha256 }).ToList();
            if (loaded) selection.Add(new() { ImportId = source.ImportId, ManifestSha256 = source.ManifestSha256 });
            var updated = await client.SetProjectExternalSourcesAsync(new() { ProjectRoot = parent.WorkingPath, AllowedSources = selection });
            parent.SetRemoteExternalSourceApprovals(updated.Sources.Where(s => s.Loaded)
                .Select(s => new ProjectExternalSourceApproval { ImportId = s.ImportId, ManifestSha256 = s.ManifestSha256 }));
        }

        async Task RemoveSourceAsync(ProjectExternalSourceStatus source)
        {
            if (!IsStandaloneJsonMode && !parent.IsRemoteProject)
            {
                await ProjectExternalSourceService.RemoveAsync(parent, source.ImportId);
                return;
            }
            if (!IsStandaloneJsonMode && source.Loaded) await SetSourceLoadedAsync(source, false);
            try
            {
                await MaintenanceClient.MaintainProjectAsync(new() { Operation = ProjectMaintenanceOperation.RemoveExternalSource, Id = source.ImportId });
            }
            catch
            {
                if (!IsStandaloneJsonMode && source.Loaded) await SetSourceLoadedAsync(source, true);
                throw;
            }
        }

        async Task ManageRpcClientAsync(IRenderClient client, Guid id, ExternalVideoSourceClientAction action)
        {
            if (!parent.IsRemoteProject && action == ExternalVideoSourceClientAction.Load)
                ExternalSourceSettings.EnsureRpcSourcesAllowed(MauiProgram.BasicDataPath);
            await client.ManageExternalVideoSourceClientAsync(new() { ClientId = id, Action = action });
        }

        void AddCard(string name, string description, IEnumerable<string> sources, bool loaded, string error,
            bool canLoad, bool canRemove, Func<Task> load, Func<Task> unload, Func<Task> remove, string removePrompt, Label section)
        {
            var sourceNames = sources.ToArray();
            var info = new VerticalStackLayout { Spacing = 6 };
            info.Add(new Label { Text = name, FontSize = 16, FontAttributes = FontAttributes.Bold });
            info.Add(new Label { Text = description, FontSize = 12 });
            info.Add(new Label
            {
                Text = string.IsNullOrWhiteSpace(error)
                ? loaded ? Localized.ProjectExternalSource_Loaded : Localized.ProjectExternalSource_NotLoaded
                : $"{Localized.ProjectExternalSource_Failed}: {error}"
            });
            if (sourceNames.Length > 0) info.Add(new Label { Text = string.Join("\n", sourceNames), FontSize = 12 });
            var buttons = new HorizontalStackLayout { Spacing = 8 };
            var loadButton = new Button { Text = Localized.DraftSettingPage_ExternalSources_Load, IsEnabled = canLoad && (!loaded || !string.IsNullOrWhiteSpace(error)) };
            var unloadButton = new Button { Text = Localized.DraftSettingPage_ExternalSources_Unload, IsEnabled = canLoad && (loaded || !string.IsNullOrWhiteSpace(error)) };
            var removeButton = new Button { Text = Localized._Remove, IsEnabled = canRemove };
            loadButton.Clicked += async (_, _) => await RunAsync(load);
            unloadButton.Clicked += async (_, _) => await RunAsync(unload);
            removeButton.Clicked += async (_, _) =>
            {
                if (await ConfirmAsync(Localized._Warn, removePrompt)) await RunAsync(remove);
            };
            buttons.Add(loadButton);
            buttons.Add(unloadButton);
            buttons.Add(removeButton);
            info.Add(buttons);
            AddSearchableRow(new Border { Padding = 12, StrokeShape = new RoundRectangle { CornerRadius = 8 }, Content = info },
                $"{name}\n{description}\n{error}\n{string.Join("\n", sourceNames)}", section);
        }

        search.TextChanged += (_, e) => Filter(e.NewTextValue);
        refresh.Clicked += async (_, _) => await RefreshAsync();
        await RefreshAsync();
        return panel;
    }

    #endregion

    #region multi output

    private View BuildMultiOutputTab()
    {
        if (IsStandaloneJsonMode) return BuildStandaloneMultiOutputTab();

        var root = new VerticalStackLayout { Spacing = 12, Padding = new Thickness(10) };
        root.Children.Add(new Label
        {
            Text = "多输出：每个输出一个独立视频；同一输出可以用多个标记片段，片段可以重叠，重叠区以合成顺序中第一个实际渲染的标记为准。",
            FontSize = 12,
            TextColor = Colors.Gray,
            LineBreakMode = LineBreakMode.WordWrap,
        });

        var groups = parent.Clips.Values
            .Where(parent.IsRenderOutputMarker)
            .GroupBy(clip => RenderOutputClip.GetOutputId(clip.ExtraData, clip.Id))
            .OrderBy(group => group.Key)
            .ToArray();

        if (groups.Length == 0)
            root.Children.Add(new Label { Text = "还没有多输出。点击下方按钮添加。", Opacity = 0.75 });

        foreach (var group in groups)
        {
            var markers = group.OrderBy(c => c.origTrack).ThenBy(c => c.TimelineStartFrame ?? 0).ToArray();
            var settings = RenderOutputSettings.FromExtraData(markers[0].ExtraData) with { OutputId = group.Key };
            root.Children.Add(BuildMultiOutputCard(group.Key, settings, markers));
        }

        var addButton = new Button { AutomationId = "DraftSettings_MultiOutput_AddButton", Text = "＋ 添加多输出", HorizontalOptions = LayoutOptions.Start };
        addButton.IsEnabled = !parent.IsReadonly;
        addButton.Clicked += async (_, _) =>
        {
            try
            {
                int index = groups.Length + 1;
                string name = $"Output {index}";
                string path = Path.Combine("cache", "render", "multiOutput", RenderOutputSettings.SafeFileName(name) + ".mp4");
                parent.CreateRenderOutputMarker(Guid.NewGuid(), name, path, followMainOutput: true, 0, 0);
                tabView.SelectedItem.Content = BuildMultiOutputTab();
            }
            catch (Exception ex)
            {
                Logger.Log(ex, "Add render output", this);
                await ShowInfoAsync(ex.Message);
            }
        };
        root.Children.Add(addButton);
        return new ScrollView { Content = root };
    }

    private View BuildMultiOutputCard(Guid outputId, RenderOutputSettings settings, IReadOnlyList<ClipElementUI> markers)
    {
        var nameEntry = new Entry { AutomationId = "DraftSettings_MultiOutput_NameEntry", Text = settings.Name, Placeholder = "输出名称", HorizontalOptions = LayoutOptions.Fill };
        var pathEntry = new Entry { AutomationId = "DraftSettings_MultiOutput_PathEntry", Text = settings.OutputPath, Placeholder = "输出路径（相对工程根目录或绝对路径）", HorizontalOptions = LayoutOptions.Fill };
        var followSwitch = new Switch { AutomationId = "DraftSettings_MultiOutput_FollowSwitch", IsToggled = settings.FollowMainOutput };
        var widthEntry = new Entry { AutomationId = "DraftSettings_MultiOutput_WidthEntry", Text = settings.Width.ToString(), Placeholder = "宽度", Keyboard = Keyboard.Numeric, HorizontalOptions = LayoutOptions.Fill };
        var heightEntry = new Entry { AutomationId = "DraftSettings_MultiOutput_HeightEntry", Text = settings.Height.ToString(), Placeholder = "高度", Keyboard = Keyboard.Numeric, HorizontalOptions = LayoutOptions.Fill };
        var enabledSwitch = new Switch { IsToggled = settings.Enabled };
        var audioSwitch = new Switch { IsToggled = settings.IncludeAudio };
        widthEntry.IsEnabled = heightEntry.IsEnabled = !settings.FollowMainOutput;
        followSwitch.Toggled += (_, e) => widthEntry.IsEnabled = heightEntry.IsEnabled = !e.Value;

        var markerInfo = new VerticalStackLayout { Spacing = 4 };
        foreach (var marker in markers)
        {
            var start = marker.TimelineStartFrame ?? 0;
            markerInfo.Children.Add(new Label
            {
                Text = $"• {marker.DisplayName} · 轨道 {marker.origTrack ?? 0} · 帧 {start}..{start + marker.lengthInFrame}",
                FontSize = 12,
                LineBreakMode = LineBreakMode.WordWrap,
            });
        }

        var saveButton = new Button { AutomationId = "DraftSettings_MultiOutput_SaveButton", Text = Localized._Save, HorizontalOptions = LayoutOptions.Start };
        var addSegmentButton = new Button { AutomationId = "DraftSettings_MultiOutput_AddSegmentButton", Text = "＋ 添加片段", HorizontalOptions = LayoutOptions.Start };
        var deleteButton = new Button { AutomationId = "DraftSettings_MultiOutput_DeleteButton", Text = "删除输出", BackgroundColor = Colors.IndianRed, HorizontalOptions = LayoutOptions.Start };
        var readOnly = parent.IsReadonly;
        saveButton.IsEnabled = addSegmentButton.IsEnabled = deleteButton.IsEnabled = !readOnly;

        saveButton.Clicked += async (_, _) =>
        {
            try
            {
                if (!TryReadEntryInt(widthEntry.Text, out int width) || !TryReadEntryInt(heightEntry.Text, out int height))
                {
                    await ShowInfoAsync("输出宽高必须是整数。");
                    return;
                }
                await parent.UpdateRenderOutputAsync(outputId, nameEntry.Text?.Trim() ?? string.Empty,
                    pathEntry.Text?.Trim() ?? string.Empty, followSwitch.IsToggled, width, height,
                    enabledSwitch.IsToggled, audioSwitch.IsToggled);
                tabView.SelectedItem.Content = BuildMultiOutputTab();
            }
            catch (Exception ex)
            {
                Logger.Log(ex, "Update render output", this);
                await ShowInfoAsync(ex.Message);
            }
        };

        addSegmentButton.Clicked += async (_, _) =>
        {
            try
            {
                parent.CreateRenderOutputMarker(outputId, nameEntry.Text?.Trim() ?? settings.Name,
                    pathEntry.Text?.Trim() ?? settings.OutputPath, followSwitch.IsToggled,
                    settings.Width, settings.Height, audioSwitch.IsToggled);
                tabView.SelectedItem.Content = BuildMultiOutputTab();
            }
            catch (Exception ex)
            {
                Logger.Log(ex, "Add render output segment", this);
                await ShowInfoAsync(ex.Message);
            }
        };

        deleteButton.Clicked += async (_, _) =>
        {
            if (!await ConfirmAsync(Localized._Warn, $"删除输出 '{nameEntry.Text}' 的全部标记片段？")) return;
            try
            {
                await parent.RemoveRenderOutputAsync(outputId);
                tabView.SelectedItem.Content = BuildMultiOutputTab();
            }
            catch (Exception ex)
            {
                Logger.Log(ex, "Remove render output", this);
                await ShowInfoAsync(ex.Message);
            }
        };

        var layout = new VerticalStackLayout { Spacing = 6, Padding = new Thickness(8) };
        layout.Children.Add(new Label { Text = $"输出 {outputId.ToString("N")[..8]}", FontAttributes = FontAttributes.Bold });
        layout.Children.Add(new Label { Text = "名称" });
        layout.Children.Add(nameEntry);
        layout.Children.Add(new Label { Text = "输出路径" });
        layout.Children.Add(pathEntry);
        layout.Children.Add(new HorizontalStackLayout { Spacing = 8, Children = { new Label { Text = "跟随主输出", VerticalOptions = LayoutOptions.Center }, followSwitch } });
        layout.Children.Add(new Label { Text = "宽度" });
        layout.Children.Add(widthEntry);
        layout.Children.Add(new Label { Text = "高度" });
        layout.Children.Add(heightEntry);
        layout.Children.Add(new HorizontalStackLayout { Spacing = 8, Children = { new Label { Text = "启用", VerticalOptions = LayoutOptions.Center }, enabledSwitch } });
        layout.Children.Add(new HorizontalStackLayout { Spacing = 8, Children = { new Label { Text = "包含音频", VerticalOptions = LayoutOptions.Center }, audioSwitch } });
        layout.Children.Add(new Label { Text = "标记片段", FontAttributes = FontAttributes.Bold, Margin = new Thickness(0, 6, 0, 0) });
        layout.Children.Add(markerInfo);
        layout.Children.Add(new HorizontalStackLayout { Spacing = 8, Children = { saveButton, addSegmentButton, deleteButton } });
        return new Border
        {
            Padding = 12,
            StrokeShape = new RoundRectangle { CornerRadius = 8 },
            Stroke = Colors.Gray,
            StrokeThickness = 1,
            Content = layout,
        };
    }

    private View BuildStandaloneMultiOutputTab()
    {
        var root = new VerticalStackLayout { Spacing = 12, Padding = new Thickness(10) };
        if (!TryLoadJsonProjectData(out _, out var draft, out var assets, out _, out var error))
            return new ScrollView { Content = new Label { Text = error, TextColor = Colors.IndianRed } };

        var groups = GetEditableClipDtos(draft)
            .Where(RenderOutputClip.IsRenderOutput)
            .GroupBy(clip => RenderOutputClip.GetOutputId(clip))
            .OrderBy(group => group.Key)
            .ToArray();
        root.Children.Add(new Label
        {
            Text = "编辑独立输出。标记片段在时间线中创建、移动和调整长度。",
            FontSize = 12,
            TextColor = Colors.Gray,
        });
        if (groups.Length == 0)
            root.Children.Add(new Label { Text = "当前草稿没有多输出标记。", Opacity = 0.75 });

        foreach (var group in groups)
        {
            var markers = group.ToArray();
            var settings = RenderOutputSettings.FromExtraData(markers[0].MetaData) with { OutputId = group.Key };
            var nameEntry = new Entry { Text = settings.Name, Placeholder = "输出名称" };
            var pathEntry = new Entry { Text = settings.OutputPath, Placeholder = "输出路径" };
            var followSwitch = new Switch { IsToggled = settings.FollowMainOutput };
            var widthEntry = new Entry { Text = settings.Width.ToString(), Keyboard = Keyboard.Numeric };
            var heightEntry = new Entry { Text = settings.Height.ToString(), Keyboard = Keyboard.Numeric };
            var enabledSwitch = new Switch { IsToggled = settings.Enabled };
            var audioSwitch = new Switch { IsToggled = settings.IncludeAudio };
            widthEntry.IsEnabled = heightEntry.IsEnabled = !settings.FollowMainOutput;
            followSwitch.Toggled += (_, e) => widthEntry.IsEnabled = heightEntry.IsEnabled = !e.Value;
            var save = new Button { Text = Localized._Save };
            save.Clicked += async (_, _) =>
            {
                try
                {
                    if (!TryReadEntryInt(widthEntry.Text, out int width) || !TryReadEntryInt(heightEntry.Text, out int height))
                    {
                        await ShowInfoAsync("输出宽高必须是整数。");
                        return;
                    }
                    var updated = settings with
                    {
                        Name = nameEntry.Text?.Trim() ?? string.Empty,
                        OutputPath = pathEntry.Text?.Trim() ?? string.Empty,
                        FollowMainOutput = followSwitch.IsToggled,
                        Width = width,
                        Height = height,
                        Enabled = enabledSwitch.IsToggled,
                        IncludeAudio = audioSwitch.IsToggled,
                    };
                    foreach (var marker in markers)
                    {
                        marker.MetaData ??= new();
                        updated.WriteTo(marker.MetaData);
                    }
                    SetEditableClipDtos(draft, GetEditableClipDtos(draft));
                    await SaveJsonProjectDataAsync(draft, assets, $"Updated render output {updated.Name}");
                    tabView.SelectedItem.Content = BuildMultiOutputTab();
                }
                catch (Exception ex)
                {
                    Logger.Log(ex, "Update standalone render output", this);
                    await ShowInfoAsync(ex.Message);
                }
            };
            var layout = new VerticalStackLayout { Spacing = 6, Padding = new Thickness(8) };
            layout.Children.Add(new Label { Text = $"输出 {group.Key.ToString("N")[..8]}", FontAttributes = FontAttributes.Bold });
            layout.Children.Add(nameEntry);
            layout.Children.Add(pathEntry);
            layout.Children.Add(new HorizontalStackLayout { Spacing = 8, Children = { new Label { Text = "跟随主输出", VerticalOptions = LayoutOptions.Center }, followSwitch } });
            layout.Children.Add(widthEntry);
            layout.Children.Add(heightEntry);
            layout.Children.Add(new HorizontalStackLayout { Spacing = 8, Children = { new Label { Text = "启用", VerticalOptions = LayoutOptions.Center }, enabledSwitch } });
            layout.Children.Add(new HorizontalStackLayout { Spacing = 8, Children = { new Label { Text = "包含音频", VerticalOptions = LayoutOptions.Center }, audioSwitch } });
            layout.Children.Add(new Label { Text = $"片段数：{markers.Length}", FontSize = 12 });
            layout.Children.Add(save);
            root.Children.Add(new Border { Padding = 12, StrokeShape = new RoundRectangle { CornerRadius = 8 }, Content = layout });
        }
        return new ScrollView { Content = root };
    }

    #endregion

    #region general
    public ScrollView BuildGeneralTab()
    {
        var enableHDR = parent.ProjectInfo.Properties.TryGetValue("EnableHDR", out var eh) && bool.TryParse(eh, out var result) ? result : false;
        var hasCover = !string.IsNullOrWhiteSpace(parent.ProjectInfo.ThumbPath);
        var writeCoverAsFirstFrame = parent.ProjectInfo.Properties.TryGetValue(WriteCoverAsFirstFrameProperty, out var wcaff) && bool.TryParse(wcaff, out var writeCover) && writeCover;
        PropertyPanelBuilder ppb = new();
        ppb.AddText(new TitleAndDescriptionLineLabel(Localized.DraftSettingPage_General_TargetSize, Localized.DraftSettingPage_General_TargetSize_Description));
        ppb.AddEntry("targetFrameRate", Localized.DraftSettingPage_General_TargetFramerate, parent.ProjectInfo.TargetFrameRate.ToString(), "n/a", s => s.IsEnabled = false);
        ppb.AddPicker("relativeResolution", Localized.DraftSettingPage_General_RelativeResultion, [$"{parent.ProjectInfo.RelativeWidth}x{parent.ProjectInfo.RelativeHeight}"], $"{parent.ProjectInfo.RelativeWidth}x{parent.ProjectInfo.RelativeHeight}", s => s.IsEnabled = false);
        ppb.AddCustomChild(new Label { Text = Localized.DraftSettingPage_General_TargetSize_ReadonlyAtProjectMode, TextColor = Colors.Gray, FontSize = 12 });
        ppb.AddCheckbox("enableHDR", Localized.DraftSettingPage_General_EnableHDR, enableHDR, null);
        ppb.AppendWhen(enableHDR, c => c.AddEntry("HdrMaximumBrightness", Localized.DraftSettingPage_General_HDRLimit, parent.ProjectInfo.Properties.TryGetValue("HdrMaximumBrightness", out var hdrMaxiumBrightness) ? hdrMaxiumBrightness : "1000", null, null));
        ppb.AppendWhen(enableHDR, c => c.AddEntry("sdrClipBrightness", Localized.DraftSettingPage_General_SDRBrightness,
            parent.ProjectInfo.Properties.TryGetValue("SdrClipBrightness", out var sdrClipBrightness)
                ? sdrClipBrightness
                : (parent.ProjectInfo.Properties.TryGetValue("sdrClipBrightness", out var legacySdrClipBrightness)
                    ? legacySdrClipBrightness
                    : "203"),
            null, null));
        ppb.AddSeparator();
        ppb.AddText(new TitleAndDescriptionLineLabel(Localized.DraftSettingPage_General_Cover, Localized.DraftSettingPage_General_Cover_Description));
        ppb.AddText(new PropertyPanelItemLabel(BuildCoverPicker()));
        ppb.AddCheckbox("writeCoverAsFirstFrame", Localized.DraftSettingPage_General_Cover_WriteAsFirstFrame, writeCoverAsFirstFrame, c => c.IsEnabled = hasCover);
        ppb.AppendWhen(!string.IsNullOrWhiteSpace(parent.ProjectInfo.ThumbPath), c =>
            c.AddButton(Localized.DraftSettingPage_General_Cover_Clear, async (_, _) =>
            {
                try
                {
                    await parent.ApplyProjectSettingsAsync(JsonSerializer.SerializeToElement(new { ClearCover = true }));
                    tabView.SelectedItem.Content = BuildGeneralTab();
                }
                catch (Exception ex)
                {
                    Logger.Log(ex, "Clear project cover", this);
                    await ShowInfoAsync(ex.Message);
                }
            }));
        return ppb.ListenToChanges(OnPropertiesChanged).BuildWithScrollView(null);
    }

    private View BuildCoverPicker()
    {
        var placeholder = new Button
        {
            Text = $"＋\n{Localized.DraftSettingPage_General_Cover_Select}",
            HeightRequest = 180,
            HorizontalOptions = LayoutOptions.Fill,
            AutomationId = "ProjectCoverPlaceholder"
        };
        placeholder.IsEnabled = !parent.IsReadonly;
        var panel = new ContentView { Content = placeholder };
        var cancel = new Button { Text = Localized._Cancel, IsVisible = false };
        placeholder.Clicked += async (_, _) => await PickAsync();
        cancel.Clicked += (_, _) => _uploadCancellation?.Cancel();
        View container = parent.IsRemoteProject ? new VerticalStackLayout { Children = { panel, cancel } } : panel;
        if (!string.IsNullOrWhiteSpace(parent.ProjectInfo.ThumbPath)) panel.Loaded += LoadCover;
        return container;

        async void LoadCover(object? sender, EventArgs e)
        {
            panel.Loaded -= LoadCover;
            try
            {
                var cover = await MaintainAsync(ProjectMaintenanceOperation.ReadCover);
                if (cover.Content.Length == 0) return;
                var image = new ImageButton
                {
                    Source = ImageSource.FromStream(() => new MemoryStream(cover.Content, writable: false)),
                    Aspect = Aspect.AspectFit,
                    HeightRequest = 240,
                    Padding = 0,
                    AutomationId = "ProjectCover",
                    IsEnabled = !parent.IsReadonly
                };
                image.Clicked += async (_, _) => await PickAsync();
                panel.Content = image;
            }
            catch (Exception ex) { Logger.Log(ex, "Load project cover", this); }
        }

        async Task PickAsync()
        {
            cancel.IsVisible = parent.IsRemoteProject;
            try { await SelectCoverAsync(); }
            finally { cancel.IsVisible = false; }
        }
    }

    private async Task SelectCoverAsync()
    {
        try
        {
            var file = await FilePicker.Default.PickAsync(new PickOptions
            {
                PickerTitle = Localized.DraftSettingPage_General_Cover_PickerTitle,
                FileTypes = new FilePickerFileType(new Dictionary<DevicePlatform, IEnumerable<string>>
                {
                    { DevicePlatform.WinUI, [".jpg", ".jpeg", ".png", ".gif", ".webp", ".bmp"] },
                    { DevicePlatform.Android, ["image/*"] },
                    { DevicePlatform.iOS, ["public.image"] },
                    { DevicePlatform.MacCatalyst, ["public.image"] }
                })
            });
            if (file is null) return;
            if (parent.IsRemoteProject)
                await ApplyUploadedFileAsync(file, (id, ct) => parent.ApplyProjectSettingsAsync(JsonSerializer.SerializeToElement(new { }), id, ct));
            else
                await parent.ApplyProjectSettingsAsync(JsonSerializer.SerializeToElement(new { CoverFilePath = file.FullPath }));
            tabView.SelectedItem.Content = BuildGeneralTab();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Logger.Log(ex, "Select project cover", this);
            await parent.DisplayAlertAsync(Localized._Error, ex.Message, Localized._OK);
        }
    }

    public ScrollView BuildAdvancedTab()
    {
        if (IsStandaloneJsonMode)
        {
            return BuildStandaloneAdvancedTab();
        }

        PropertyPanelBuilder ppb = new();
        ppb.AddText(new TitleAndDescriptionLineLabel(Localized.DraftSettingPage_Advanced_UserDefinedProperties, Localized.DraftSettingPage_Advanced_UserDefinedProperties_Subtitle));
        foreach (var item in parent.ProjectInfo.UserDefinedProperties)
        {
            ppb.AddEntry($"CustomOption,{item.Key}", item.Key, item.Value, Localized.DraftSettingPage_Advanced_UserDefinedProperties_KeepBlankToRemove, null, default);
        }
        ppb.AddButton(Localized.DraftSettingPage_Advanced_UserDefinedProperties_Add, async (s, e) =>
        {
            var key = await parent.DisplayPromptAsync(Localized._Info, Localized.DraftSettingPage_Advanced_UserDefinedProperties_Add_InputKey, Localized._Confirm, Localized._Cancel);
            if (string.IsNullOrWhiteSpace(key) || parent.ProjectInfo.UserDefinedProperties.ContainsKey(key)) return;
            await parent.ApplyProjectSettingsAsync(JsonSerializer.SerializeToElement(new
            { UserDefinedProperties = new Dictionary<string, string> { [key] = "" } }));
            tabView.SelectedItem.Content = BuildAdvancedTab();
        });
        ppb.AddButton("SaveCustomOption", Localized._Save);
        return ppb.ListenToChanges(OnPropertiesChanged).BuildWithScrollView(null);
    }

    private ScrollView BuildStandaloneAdvancedTab()
    {
        if (!TryLoadStandaloneProjectInfo(out var info, out var error))
        {
            var errorLayout = new VerticalStackLayout
            {
                Padding = new Thickness(10),
                Spacing = 10,
                Children =
                {
                    new Label
                    {
                        Text = error,
                        TextColor = Colors.IndianRed,
                        LineBreakMode = LineBreakMode.CharacterWrap
                    }
                }
            };
            return new ScrollView { Content = errorLayout };
        }

        var ppb = new PropertyPanelBuilder()
        .AddText(new TitleAndDescriptionLineLabel(Localized.DraftSettingPage_General_TargetSize, Localized.DraftSettingPage_General_TargetSize_Description))
        .AddEntry("targetFrameRate", Localized.DraftSettingPage_General_TargetFramerate, info.TargetFrameRate.ToString(), "60", null, default)
        .AddPicker("relativeResolution", Localized.DraftSettingPage_General_RelativeResultion, resolutions, $"{info.RelativeWidth}x{info.RelativeHeight}", null)
        .AddSeparator();
        AddProjectMetadata(ppb, info);
        return ppb
        .AddSeparator()
        .AddText(new SingleLineLabel(SettingsManager.SettingLocalizedResources.Misc_DiagOptions, 25))
        .AddButton(Localized.DraftSettingPage_Advanced_ForceUpgrade, async (s, e) =>
        {
            if ((await (GetHostPage()?.DisplayPromptAsync(Localized._Warn, Localized.DraftSettingPage_Advanced_Warn, Localized._OK, Localized._Cancel) ?? Task.FromResult("")))?.Trim() == "yes")
            {
                info.LastOpenAPIBaseVersion = IPluginBase.CurrentPluginAPIVersion;
                info.LastOpenAppVersion = Assembly.GetExecutingAssembly()?.GetName()?.Version?.ToString() ?? "Unknown";
                info.LastOpenAppName = MauiProgram.AssemblyName;
                info.LastOpenAppIdentifier = MauiProgram.AppIdentifier;
                await MaintainAsync(ProjectMaintenanceOperation.UpdateVersionMetadata, JsonSerializer.Serialize(info, DraftPage.DraftJSONOption));
            }
        })
        .AddButton(Localized.DraftSettingPage_Advanced_ReloadHistory, async (s, e) =>
        {
            try
            {
                await MaintainAsync(ProjectMaintenanceOperation.RebuildHistory);
                tabView.SelectedItem.Content = BuildAdvancedTab();
                await ShowInfoAsync(Localized._Done);
            }
            catch (Exception ex)
            {
                Log(ex, "rebuild history map");
                await ShowInfoAsync($"Failed to rebuild SnapshotIDMapping: {ex.Message}");
            }
        })
        .AddButton(Localized.DraftSettingPage_Advanced_DiscardSaveSlots, async (s, e) =>
        {
            if (await ConfirmAsync(Localized._Warn, Localized.DraftSettingPage_Tab_History_CleanupAll_Warn) && (await (GetHostPage()?.DisplayPromptAsync(Localized._Warn, Localized.DraftSettingPage_Advanced_Warn, Localized._OK, Localized._Cancel) ?? Task.FromResult("")))?.Trim() == "yes")
            {
                try
                {
                    await MaintainAsync(ProjectMaintenanceOperation.ClearHistory);
                    await ShowInfoAsync(Localized._Done);
                }
                catch (Exception ex) { await ShowInfoAsync(ex.Message); }
            }
        })
        .AddButton(Localized.DraftSettingPage_Advanced_DiscardSystemOptions, async (s, e) =>
        {
            if ((await (GetHostPage()?.DisplayPromptAsync(Localized._Warn, Localized.DraftSettingPage_Advanced_Warn, Localized._OK, Localized._Cancel) ?? Task.FromResult("")))?.Trim() == "yes")
            {
                await MaintainAsync(ProjectMaintenanceOperation.ResetProperties);
                tabView.SelectedItem.Content = BuildAdvancedTab();
                await ShowInfoAsync(Localized._Done);
            }
        })
        .AddSeparator()
        .AddText(new TitleAndDescriptionLineLabel(Localized.DraftSettingPage_Advanced_UserDefinedProperties, Localized.DraftSettingPage_Advanced_UserDefinedProperties_Subtitle))
        .Foreach(info.UserDefinedProperties, (p, item) => p.AddEntry($"CustomOption,{item.Key}", item.Key, item.Value, Localized.DraftSettingPage_Advanced_UserDefinedProperties_KeepBlankToRemove, null, default))
        .AddButton(Localized.DraftSettingPage_Advanced_UserDefinedProperties_Add, async (s, e) =>
        {
            var key = await PromptAsync(Localized._Info, Localized.DraftSettingPage_Advanced_UserDefinedProperties_Add_InputKey, string.Empty);
            if (string.IsNullOrWhiteSpace(key)) return;

            if (!info.UserDefinedProperties.ContainsKey(key))
            {
                info.UserDefinedProperties[key] = string.Empty;
                await MaintainAsync(ProjectMaintenanceOperation.ApplySettings, JsonSerializer.Serialize(new { UserDefinedProperties = new Dictionary<string, string> { [key] = "" } }));
            }

            tabView.SelectedItem.Content = BuildAdvancedTab();
        })
        .AddButton("SaveCustomOption", Localized._Save)
        .ListenToChanges(OnStandaloneAdvancedPropertiesChanged)
        .BuildWithScrollView(null);


    }

    private static void AddProjectMetadata(PropertyPanelBuilder ppb, ProjectJSONStructure info)
    {
        ppb.AddText(new TitleAndDescriptionLineLabel(Localized.DraftSettingPage_Advanced_ProjectInfo, Localized.DraftSettingPage_Advanced_ProjectInfo_Subtitle));
        AddReadOnlyMetadata(ppb, "ProjectInfo.Name", Localized.DraftSettingPage_Advanced_ProjectName, info.ProjectName);
        AddReadOnlyMetadata(ppb, "ProjectInfo.Id", Localized.DraftSettingPage_Advanced_ProjectId,
            info.ProjectUniqueId == Guid.Empty ? Localized.DraftSettingPage_Advanced_None : info.ProjectUniqueId.ToString("D"));
        AddReadOnlyMetadata(ppb, "ProjectInfo.OwnerUserID", Localized.DraftSettingPage_Advanced_ProjectInfo_OwnerUserID,
            info.Properties.TryGetValue("OwnerUserID", out var ownerUserId) && Guid.TryParse(ownerUserId, out var ownerGuid) ? ownerGuid.ToString("D") : Localized.DraftSettingPage_Advanced_None);
        AddReadOnlyMetadata(ppb, "ProjectInfo.DraftSettingPage_Advanced_ProjectInfo_Encrypted", Localized.DraftSettingPage_Advanced_ProjectInfo_Encrypted,
            info.Properties.TryGetValue("DraftSettingPage_Advanced_ProjectInfo_Encrypted", out var enc) && bool.TryParse(enc, out var isEncrypted) && isEncrypted ? Localized.DraftSettingPage_Advanced_Enabled : Localized.DraftSettingPage_Advanced_Disabled);
        AddReadOnlyMetadata(ppb, "ProjectInfo.LastChanged", Localized.DraftSettingPage_Advanced_LastChanged,
            info.LastChanged?.ToString("G") ?? Localized.DraftSettingPage_Advanced_None);
        AddReadOnlyMetadata(ppb, "ProjectInfo.LastClient", Localized.DraftSettingPage_Advanced_LastClient,
            $"{info.LastOpenAppName} {info.LastOpenAppVersion}{Environment.NewLine}{info.LastOpenAppIdentifier}{Environment.NewLine}API Base {info.LastOpenAPIBaseVersion}");

        AddReadOnlyMetadata(ppb, "ProjectInfo.PluginsUsed", Localized.DraftSettingPage_Advanced_PluginsUsed,
            JoinMetadata(info.PluginUsed?.Where(c => !string.IsNullOrWhiteSpace(c))));
        AddReadOnlyMetadata(ppb, "ProjectInfo.ProjectPlugins", Localized.DraftSettingPage_Advanced_ProjectPlugins,
            JoinMetadata(info.ProjectPlugins?.Where(c => !string.IsNullOrWhiteSpace(c.PluginId)).Select(c =>
                $"{c.PluginId} · {(c.Enabled ? Localized.DraftSettingPage_Advanced_Enabled : Localized.DraftSettingPage_Advanced_Disabled)} · {c.Capabilities}")));

        ppb.AddSeparator();

        foreach (var kv in info.Properties)
        {
            AddReadOnlyMetadata(ppb, $"DictProp_{kv.Key}", kv.Key, kv.Value);
        }

    }

    private static void AddReadOnlyMetadata(PropertyPanelBuilder ppb, string id, string title, string? value) =>
        ppb.AddText(new SingleLineLabel(title), new Label
        {
            Text = string.IsNullOrWhiteSpace(value) ? Localized.DraftSettingPage_Advanced_None : value,
            LineBreakMode = LineBreakMode.WordWrap,
            HorizontalOptions = LayoutOptions.Fill,
            StyleId = "SelectableLabel"
        }, id);

    private static string JoinMetadata(IEnumerable<string>? values)
    {
        var items = values?.Distinct(StringComparer.Ordinal).ToArray() ?? [];
        return items.Length == 0 ? Localized.DraftSettingPage_Advanced_None : string.Join(Environment.NewLine, items);
    }
    #endregion

    #region history

    private Task<View> BuildStatisticsTabAsync() => statisticsTabTask ??= LoadStatisticsTabAsync();

    private async Task<View> LoadStatisticsTabAsync()
    {
        string projectPath = IsStandaloneJsonMode ? standaloneProjectPath! : parent.WorkingPath;
        Guid currentSnapshotId = IsStandaloneJsonMode ? Guid.Empty : parent.CurrentSnapshotID;
        double frameRate = IsStandaloneJsonMode ? 30 : parent.ProjectInfo.TargetFrameRate;

        if (IsStandaloneJsonMode)
        {
            var info = await Task.Run(() => TryLoadStandaloneProjectInfo(out var projectInfo, out _) ? projectInfo : null);
            if (info is not null)
            {
                currentSnapshotId = info.LastSnapshotID;
                frameRate = info.TargetFrameRate;
            }
        }

        var view = new DraftStatisticsView(projectPath, currentSnapshotId, frameRate,
            async () => ReadResult<ProjectStatisticsInput>((await MaintainAsync(ProjectMaintenanceOperation.ReadStatistics)).Json));
        await view.LoadAsync();
        return view;
    }

    public View BuildClassicHistoryTab()
    {
        var history = ReadSaveSlotHistory();

        var root = new VerticalStackLayout
        {
            Spacing = 10,
            Padding = new Thickness(10)
        };

        root.Children.Add(new Label
        {
            Text = Localized.DraftSettingPage_Tab_History,
            FontSize = 24,
            FontAttributes = FontAttributes.Bold
        });

        if (history.Count == 0)
        {
            root.Children.Add(new Label
            {
                Text = Localized.DraftSettingPage_Tab_History_NotAvailable,
                FontSize = 25,
                HorizontalOptions = LayoutOptions.Center,
                VerticalOptions = LayoutOptions.Center
            });
            root.Children.Add(new Label
            {
                Text = Localized.DraftSettingPage_Tab_History_NotAvailable_Sub,
                FontSize = 13,
                Opacity = 0.75,
                HorizontalOptions = LayoutOptions.Center,
                VerticalOptions = LayoutOptions.Center
            });

            root.HorizontalOptions = LayoutOptions.Center;
            root.VerticalOptions = LayoutOptions.Center;
            return root;
        }

        foreach (var item in history.OrderByDescending(c => c.SavedAt))
        {
            bool isCurrent = item.SnapshotID == parent.CurrentSnapshotID;
            string reason = string.IsNullOrWhiteSpace(item.ChangeReason) ? Localized.DraftSettingPage_Tab_History_UnknownOperation : item.ChangeReason.Trim();

            var slotLabel = new Label
            {
                Text = (isCurrent ? "*" : "") + reason,
                FontSize = 16,
                FontAttributes = isCurrent ? FontAttributes.Bold : FontAttributes.None,
                VerticalOptions = LayoutOptions.Center
            };

            ToolTipProperties.SetText(slotLabel, $"forked from {item.PreviousSnapshot}");

            var lastChangeLabel = new Label
            {
                VerticalOptions = LayoutOptions.Center,
                TextColor = Colors.White,
                FontSize = 12,
                Margin = new(0, 0, 8, 0),
                Text = item.ChangedBy + " - " +
                       (DateTime.Now.Ticks - item.SavedAt.Ticks >= 0 ?
                       TimeSpan.FromTicks(DateTime.Now.Ticks - item.SavedAt.Ticks) switch
                       {
                           var t when t.TotalMinutes < 1 => Localized.DraftSettingPage_Tab_History_Now,
                           var t when t.TotalHours < 2 => Localized.DraftSettingPage_Tab_History_MinutesAgo(t.Minutes),
                           var t when t.TotalHours < 48 => Localized.DraftSettingPage_Tab_History_HoursAgo((int)t.TotalHours),
                           var t when t.TotalDays < 14 => Localized.DraftSettingPage_Tab_History_DaysAgo((int)t.TotalDays),
                           _ => Localized.DraftSettingPage_Tab_History_VeryLongAgo
                       }
                       : Localized.HomePage_LastChangedOnFuture)
            };

            ToolTipProperties.SetText(lastChangeLabel, $"{item.SavedAt} - {item.ChangedBy}({item.ChangedByUserID})");

            var applyButton = new Button
            {
                Text = Localized._Apply,
                IsEnabled = !isCurrent,
                HorizontalOptions = LayoutOptions.End,
                VerticalOptions = LayoutOptions.Center
            };

            Guid targetSlot = item.SnapshotID;
            applyButton.Clicked += async (_, _) => await ApplyHistorySlot(targetSlot);

            var titleRow = new Grid
            {
                ColumnDefinitions =
                [
                    new ColumnDefinition { Width = GridLength.Star },
                    new ColumnDefinition { Width = GridLength.Auto },
                    new ColumnDefinition { Width = GridLength.Auto }
                ]
            };
            titleRow.Children.Add(slotLabel);
            titleRow.Children.Add(lastChangeLabel);
            titleRow.Children.Add(applyButton);
            Grid.SetColumn(lastChangeLabel, 1);
            Grid.SetColumn(applyButton, 2);
            root.Add(titleRow);

        }

        return new ScrollView { Content = root };
    }

    private async Task ApplyHistorySlot(Guid snapshotId)
    {
        try
        {
            parent.SetStateBusy(Localized.DraftPage_ApplyingChanges);
            await parent.ApplySlot(snapshotId);
            tabView.SelectedItem.Content = BuildHistoryGraphTab();
        }
        catch (Exception ex)
        {
            parent.SetStateFail();
            parent.SetStatusText(Localized._ExceptionTemplate(ex));
        }
    }

    public View BuildHistoryGraphTab(bool listOnly = false)
    {
        var provider = IsStandaloneJsonMode ? null : new DraftHistoryGraphProvider(parent);
        var historyView = provider is null ? new HistoryGraphView() : new HistoryGraphView(provider);
        if (listOnly || IsStandaloneJsonMode)
            historyView.ViewMode = HistoryViewMode.List;
        if (provider is not null)
            parent.RegisterHistoryProvider(provider);
        historyView.LoadHistoryWhenVisible(provider is null
            ? () => Task.Run(() => HistoryGraphDataBuilder.BuildStandalone(standaloneProjectPath!))
            : provider.BuildGraphDataAsync);

        HistoryTabContent = historyView;
        return historyView;
    }

    private View BuildHistoryLogsTab()
    {
        var root = new VerticalStackLayout
        {
            Spacing = 10,
            Padding = new Thickness(10)
        };

        var refreshButton = new Button
        {
            AutomationId = "DraftSettings_Messages_RefreshButton",
            Text = Localized.DraftSettingPage_Advanced_ReloadHistory,
            HorizontalOptions = LayoutOptions.Start
        };
        refreshButton.Clicked += (_, _) =>
        {
            tabView.SelectedItem.Content = BuildHistoryLogsTab();
        };
        root.Children.Add(refreshButton);

        if (parent.HistoryLogs.Count == 0)
        {
            root.Children.Add(new Label
            {
                Text = Localized.DraftSettingPage_Tab_History_NotAvailable,
                FontSize = 25,
                HorizontalOptions = LayoutOptions.Center,
                VerticalOptions = LayoutOptions.Center
            });
            root.Children.Add(new Label
            {
                Text = Localized.DraftSettingPage_Tab_History_NotAvailable_Sub,
                FontSize = 13,
                Opacity = 0.75,
                HorizontalOptions = LayoutOptions.Center,
                VerticalOptions = LayoutOptions.Center
            });
            return root;
        }

        var logs = parent.HistoryLogs
            .OrderByDescending(x => x.Key)
            .Take(500);

        foreach (var item in logs)
        {
            var level = item.Value.Level ?? "Info";
            var message = string.IsNullOrWhiteSpace(item.Value.Message) ? "(empty)" : item.Value.Message;
            var levelColor = level switch
            {
                "Error" => Colors.IndianRed,
                "Warning" => Colors.Goldenrod,
                _ => Colors.LightSkyBlue
            };

            var entry = new Border
            {
                Stroke = Color.FromArgb("#2AFFFFFF"),
                StrokeThickness = 1,
                StrokeShape = new Microsoft.Maui.Controls.Shapes.RoundRectangle { CornerRadius = 8 },
                Padding = new Thickness(10, 8),
                Content = new VerticalStackLayout
                {
                    Spacing = 4,
                    Children =
                    {
                        new Label
                        {
                            Text = $"{new DateTime(item.Key):yyyy-MM-dd HH:mm:ss.fff} · {level}",
                            TextColor = levelColor,
                            FontSize = 12,
                            FontAttributes = FontAttributes.Bold
                        },
                        new Label
                        {
                            Text = message,
                            FontSize = 13,
                            LineBreakMode = LineBreakMode.WordWrap
                        }
                    }
                }
            };
            root.Children.Add(entry);
        }

        return new ScrollView { Content = root };
    }

    private async Task ShowCleanupOptionsAsync()
    {
        if (GetHostPage() is not Page hostPage)
        {
            return;
        }

        string result = await hostPage.DisplayActionSheetAsync(
            Localized.DraftSettingPage_Tab_History_CleanupAll_Title,
            Localized._Cancel,
            Localized.DraftSettingPage_Tab_History_CleanupAll,
            Localized.DraftSettingPage_Tab_History_HoursAgo(1),
            Localized.DraftSettingPage_Tab_History_HoursAgo(24),
            Localized.DraftSettingPage_Tab_History_HoursAgo(48),
            Localized.DraftSettingPage_Tab_History_HoursAgo(72),
            Localized.DraftSettingPage_Tab_History_DaysAgo(7),
            Localized.DraftSettingPage_Tab_History_DaysAgo(14)
        );

        if (string.IsNullOrWhiteSpace(result) || result == Localized._Cancel)
        {
            return;
        }

        var cutoffTime = result switch
        {
            _ when result == Localized.DraftSettingPage_Tab_History_HoursAgo(1) => DateTime.Now.AddHours(-1),
            _ when result == Localized.DraftSettingPage_Tab_History_HoursAgo(24) => DateTime.Now.AddHours(-24),
            _ when result == Localized.DraftSettingPage_Tab_History_HoursAgo(48) => DateTime.Now.AddHours(-48),
            _ when result == Localized.DraftSettingPage_Tab_History_HoursAgo(72) => DateTime.Now.AddHours(-72),
            _ when result == Localized.DraftSettingPage_Tab_History_DaysAgo(7) => DateTime.Now.AddDays(-7),
            _ when result == Localized.DraftSettingPage_Tab_History_DaysAgo(14) => DateTime.Now.AddDays(-14),
            _ => DateTime.Now.AddDays(1)
        };

        if (cutoffTime > DateTime.Now)
        {
            await ClearPastHistoryAsync();
        }
        else
        {
            await ClearHistoryBeforeDateAsync(cutoffTime, result);
        }

    }

    private async Task ClearHistoryBeforeDateAsync(DateTime cutoffDateTime, string cutoffLabel)
    {
        Guid currentSnapshotId;
        Dictionary<Guid, ProjectJSONStructure.SnapshotIDMappingStructure> mapping;
        List<SaveSlotHistoryItem> historyItems;

        if (IsStandaloneJsonMode)
        {
            if (!TryLoadStandaloneProjectInfo(out var info, out var loadError))
            {
                await ShowInfoAsync(loadError);
                return;
            }

            mapping = info.SnapshotIDMapping ?? [];
            currentSnapshotId = info.LastSnapshotID;
        }
        else
        {
            var history = (await parent.GetEditingHistoryGraphAsync()).History;
            mapping = history.Nodes.ToDictionary(n => n.SnapshotId,
                n => new ProjectJSONStructure.SnapshotIDMappingStructure { Previous = n.PreviousSnapshotId, Next = n.NextSnapshotIds });
            currentSnapshotId = history.State.CurrentSnapshotId;
        }

        if (currentSnapshotId == Guid.Empty)
        {
            await ShowInfoAsync("Current snapshot is unavailable.");
            return;
        }

        historyItems = ReadSaveSlotHistory();
        var historyById = historyItems.ToDictionary(h => h.SnapshotID);

        var snapshotIdsToDelete = new List<Guid>();
        foreach (var kv in mapping)
        {
            if (kv.Key == currentSnapshotId)
            {
                continue;
            }

            if (historyById.TryGetValue(kv.Key, out var item) && item.SavedAt < cutoffDateTime)
            {
                snapshotIdsToDelete.Add(kv.Key);
            }
        }

        if (snapshotIdsToDelete.Count == 0)
        {
            if (IsStandaloneJsonMode)
            {
                await ShowInfoAsync(Localized.DraftSettingPage_Tab_History_CleanupAll_None);
            }
            else
            {
                parent.SetStateOK(Localized.DraftSettingPage_Tab_History_CleanupAll_None);
            }
            return;
        }

        bool confirm = await ConfirmAsync(
            Localized._Warn,
            Localized.DraftSettingPage_Tab_History_CleanupAll_WarnRange(cutoffLabel, snapshotIdsToDelete.Count)
        );
        if (!confirm)
        {
            return;
        }

        try
        {
            if (!IsStandaloneJsonMode)
            {
                await parent.DeleteEditingSnapshotsAsync(snapshotIdsToDelete);
                parent.SetStateOK(Localized._Done);
                tabView.SelectedItem.Content = BuildHistoryGraphTab();
                return;
            }
            await MaintenanceClient.MaintainProjectAsync(new()
            {
                Operation = ProjectMaintenanceOperation.DeleteSnapshots,
                SnapshotIds = snapshotIdsToDelete
            });
            await ShowInfoAsync(Localized._Done);
            tabView.SelectedItem.Content = BuildHistoryGraphTab();
        }
        catch (Exception ex)
        {
            if (IsStandaloneJsonMode)
            {
                await ShowInfoAsync($"Failed to clear history: {ex.Message}");
            }
            else
            {
                parent.SetStateFail();
                parent.SetStatusText(Localized._ExceptionTemplate(ex));
            }
        }
    }

    private async Task ClearPastHistoryAsync()
    {
        Guid currentSnapshotId;
        Dictionary<Guid, ProjectJSONStructure.SnapshotIDMappingStructure> mapping;

        if (IsStandaloneJsonMode)
        {
            if (!TryLoadStandaloneProjectInfo(out var info, out var loadError))
            {
                await ShowInfoAsync(loadError);
                return;
            }

            mapping = info.SnapshotIDMapping ?? [];
            currentSnapshotId = info.LastSnapshotID;
        }
        else
        {
            var history = (await parent.GetEditingHistoryGraphAsync()).History;
            mapping = history.Nodes.ToDictionary(n => n.SnapshotId,
                n => new ProjectJSONStructure.SnapshotIDMappingStructure { Previous = n.PreviousSnapshotId, Next = n.NextSnapshotIds });
            currentSnapshotId = history.State.CurrentSnapshotId;
        }

        if (currentSnapshotId == Guid.Empty)
        {
            await ShowInfoAsync("Current snapshot is unavailable.");
            return;
        }

        if (!mapping.TryGetValue(currentSnapshotId, out var currentEntry) || currentEntry.Previous == Guid.Empty)
        {
            if (IsStandaloneJsonMode)
            {
                await ShowInfoAsync(Localized.DraftSettingPage_Tab_History_CleanupAll_None);
            }
            else
            {
                parent.SetStateOK(Localized.DraftSettingPage_Tab_History_CleanupAll_None);
            }
            return;
        }

        bool confirm = await ConfirmAsync(Localized._Warn, Localized.DraftSettingPage_Tab_History_CleanupAll_Warn);
        if (!confirm)
        {
            return;
        }

        try
        {
            var pastSnapshotIds = CollectPastSnapshotIds(currentSnapshotId, mapping);
            if (!IsStandaloneJsonMode)
            {
                await parent.DeleteEditingSnapshotsAsync(pastSnapshotIds);
                parent.SetStateOK(Localized._Done);
                tabView.SelectedItem.Content = BuildHistoryGraphTab();
                return;
            }
            await MaintenanceClient.MaintainProjectAsync(new()
            {
                Operation = ProjectMaintenanceOperation.DeleteSnapshots,
                SnapshotIds = pastSnapshotIds
            });
            await ShowInfoAsync(Localized._Done);
            tabView.SelectedItem.Content = BuildHistoryGraphTab();
        }
        catch (Exception ex)
        {
            if (IsStandaloneJsonMode)
            {
                await ShowInfoAsync($"Failed to clear past history: {ex.Message}");
            }
            else
            {
                parent.SetStateFail();
                parent.SetStatusText(Localized._ExceptionTemplate(ex));
            }
        }
    }

    private static List<Guid> CollectPastSnapshotIds(
        Guid currentSnapshotId,
        Dictionary<Guid, ProjectJSONStructure.SnapshotIDMappingStructure> mapping)
    {
        var result = new List<Guid>();
        var visited = new HashSet<Guid>();
        var cursor = currentSnapshotId;

        while (cursor != Guid.Empty
            && visited.Add(cursor)
            && mapping.TryGetValue(cursor, out var currentEntry)
            && currentEntry.Previous != Guid.Empty)
        {
            Guid previousId = currentEntry.Previous;
            result.Add(previousId);
            cursor = previousId;
        }

        return result;
    }

    private async Task RestoreSlotStandalone(Guid snapshotId, string date)
    {
        if (!await ConfirmAsync(Localized._Warn, Localized.DraftSettingPage_Tab_History_ApplyWarn(date))) return;
        try
        {
            await MaintenanceClient.MaintainProjectAsync(new()
            {
                Operation = ProjectMaintenanceOperation.RestoreSnapshot,
                Id = snapshotId,
                Reason = Localized.DraftSettingPage_Tab_History,
            });
            await ShowInfoAsync(Localized._Done);
            tabView.SelectedItem.Content = BuildHistoryGraphTab();
        }
        catch (Exception ex) { await ShowInfoAsync(ex.Message); }
    }

    internal List<SaveSlotHistoryItem> ReadSaveSlotHistory()
    {
        try
        {
            return HistoryGraphDataBuilder.SlotHistory(IsStandaloneJsonMode
                ? MaintainAsync(ProjectMaintenanceOperation.ReadHistory).AsTask().GetAwaiter().GetResult().History!
                : parent.GetEditingHistoryGraphAsync().GetAwaiter().GetResult());
        }
        catch (Exception ex)
        {
            Log(ex, "Read project history", this);
            return [];
        }
    }

    #endregion

    #region mgnt
    private View BuildCompatibilityTab()
    {
        PropertyPanelBuilder ppb = new();
        ppb.AddButton(Localized.DraftSettingPage_Tab_Compatibility_UpgradePlaceResize, UpgradePlaceResizeButton_Clicked);
        return ppb.BuildWithScrollView();
    }

    public View BuildClipAndAssetManageTab()
    {
        if (!TryLoadJsonProjectData(out var project, out var draft, out var assets, out var projectRoot, out var error))
        {
            var errorLayout = new VerticalStackLayout
            {
                Spacing = 10,
                Padding = new Thickness(10),
                Children =
                {
                    new Label
                    {
                        Text = error,
                        TextColor = Colors.IndianRed,
                        LineBreakMode = LineBreakMode.CharacterWrap
                    }
                }
            };

            return new ScrollView { Content = errorLayout };
        }

        var missingFiles = ReadAssetFilesAsync(CancellationToken.None).ConfigureAwait(false).GetAwaiter().GetResult().Where(f => f.IsMissing).ToArray();
        var clips = GetEditableClipDtos(draft)
            .Where(c => IsRealClipId(c.Id) && !RenderOutputClip.IsRenderOutput(c))
            .OrderByDescending(c => missingFiles.Any(f => f.Matches(c.FilePath
                ?? c.MetaData?.GetValueOrDefault("FilePath")?.ToString(), projectRoot)))
            .ThenBy(c => c.LayerIndex)
            .ThenBy(c => c.StartFrame)
            .ToList();

        var root = new VerticalStackLayout
        {
            Spacing = 10,
            Padding = new Thickness(10)
        };

        root.Children.Add(new Label
        {
            Text = Localized.DraftSettingPage_Tab_ClipMgnt_Warn,
            FontSize = 18,
            LineBreakMode = LineBreakMode.CharacterWrap,
            TextColor = Colors.Yellow,
            Background = Colors.Black
        });

        root.Children.Add(new Label
        {
            Text = Localized.DraftSettingPage_Tab_ClipMgnt_ProjInfo(project?.ProjectName ?? "?", clips.Count),
            FontSize = 12,
            LineBreakMode = LineBreakMode.CharacterWrap
        });

        if (clips.Count == 0)
        {
            root.Children.Add(new Label
            {
                Text = Localized.DraftSettingPage_Tab_ClipMgnt_NoData,
                Opacity = 0.75
            });
        }

        foreach (var clip in clips)
        {
            root.Children.Add(BuildStandaloneClipEditorCard(clip, draft, clips, assets, projectRoot));
        }

        root.Children.Add(new BoxView
        {
            HeightRequest = 1,
            Color = Colors.Gray,
            Opacity = 0.35,
            Margin = new Thickness(0, 6)
        });

        root.Children.Add(new Label
        {
            Text = Localized.DraftSettingPage_Tab_ClipMgnt_ProjAssetInfo(assets.Count),
            FontSize = 18,
            FontAttributes = FontAttributes.Bold
        });

        if (assets.Count == 0)
        {
            root.Children.Add(new Label
            {
                Text = Localized.DraftSettingPage_Tab_ClipMgnt_NoData,
                Opacity = 0.75
            });
        }

        foreach (var asset in assets.OrderByDescending(a => missingFiles.Any(f => f.AssetIds.Contains(a.AssetId ?? string.Empty)
            || f.Matches(a.Path, projectRoot))).ThenBy(a => a.Name))
        {
            root.Children.Add(BuildStandaloneAssetEditorCard(asset, draft, clips, assets, projectRoot));
        }

        return new ScrollView { Content = root };
    }

    private View BuildStandaloneClipEditorCard(ClipDraftDTO clip, DraftStructureJSON draft, List<ClipDraftDTO> clips, List<AssetItem> assets, string projectRoot)
    {

        var frame = new Border
        {
            Padding = new Thickness(10),
            Margin = new Thickness(0, 4),
            Stroke = Colors.Gray,
            StrokeThickness = 1,
            StrokeShape = new RoundRectangle { CornerRadius = 10 },
            Background = new SolidColorBrush(Colors.Transparent)
        };

        var nameEntry = new Entry { Text = clip.Name, Placeholder = "Name", HorizontalOptions = LayoutOptions.Fill };
        var trackEntry = new Entry { Text = clip.LayerIndex.ToString(), Placeholder = "Track", Keyboard = Keyboard.Numeric, HorizontalOptions = LayoutOptions.Fill };
        var startFrameEntry = new Entry { Text = clip.StartFrame.ToString(), Placeholder = "Start frame", Keyboard = Keyboard.Numeric, HorizontalOptions = LayoutOptions.Fill };
        var lengthEntry = new Entry { Text = clip.Duration.ToString(), Placeholder = "Length", Keyboard = Keyboard.Numeric, HorizontalOptions = LayoutOptions.Fill };
        var relStartEntry = new Entry { Text = clip.RelativeStartFrame.ToString(), Placeholder = "Relative start(frame)", Keyboard = Keyboard.Numeric, HorizontalOptions = LayoutOptions.Fill };
        var targetXEntry = new Entry { Text = clip.TargetX.ToString(), Placeholder = "TargetX", Keyboard = Keyboard.Numeric, HorizontalOptions = LayoutOptions.Fill };
        var targetYEntry = new Entry { Text = clip.TargetY.ToString(), Placeholder = "TargetY", Keyboard = Keyboard.Numeric, HorizontalOptions = LayoutOptions.Fill };
        var targetWEntry = new Entry { Text = clip.TargetWidth.ToString(), Placeholder = "TargetWidth", Keyboard = Keyboard.Numeric, HorizontalOptions = LayoutOptions.Fill };
        var targetHEntry = new Entry { Text = clip.TargetHeight.ToString(), Placeholder = "TargetHeight", Keyboard = Keyboard.Numeric, HorizontalOptions = LayoutOptions.Fill };

        var infoLabel = new Label
        {
            Text = $"{clip.Name} | {clip.Id} | {Localized.DraftPage_Track((int)clip.LayerIndex)}",
            FontAttributes = FontAttributes.Bold,
            FontSize = 13
        };

        var sourceLabel = new Label
        {
            Text = clip.FilePath,
            FontSize = 11,
            Opacity = 0.75,
            LineBreakMode = LineBreakMode.CharacterWrap
        };

        var saveButton = new Button
        {
            Text = Localized._Save,
            HorizontalOptions = LayoutOptions.Fill,
            VerticalOptions = LayoutOptions.Center
        };

        var deleteButton = new Button
        {
            Text = Localized.HomePage_ProjectContextMenu_Delete,
            BackgroundColor = Colors.IndianRed,
            HorizontalOptions = LayoutOptions.Fill,
            VerticalOptions = LayoutOptions.Center
        };


        var layout = new VerticalStackLayout { Spacing = 6 };
        layout.Children.Add(infoLabel);
        layout.Children.Add(sourceLabel);
        layout.Children.Add(new HorizontalStackLayout { Children = { new Label { Text = "Name", VerticalOptions = LayoutOptions.Center }, nameEntry }, Spacing = 8 });
        layout.Children.Add(new HorizontalStackLayout { Children = { new Label { Text = "Track", VerticalOptions = LayoutOptions.Center }, trackEntry }, Spacing = 8 });
        layout.Children.Add(new HorizontalStackLayout { Children = { new Label { Text = "StartFrame", VerticalOptions = LayoutOptions.Center }, startFrameEntry }, Spacing = 8 });
        layout.Children.Add(new HorizontalStackLayout { Children = { new Label { Text = "Duration", VerticalOptions = LayoutOptions.Center }, lengthEntry }, Spacing = 8 });
        layout.Children.Add(new HorizontalStackLayout { Children = { new Label { Text = "RelativeStartPoint", VerticalOptions = LayoutOptions.Center }, relStartEntry }, Spacing = 8 });
        layout.Children.Add(new HorizontalStackLayout { Children = { new Label { Text = "TargetX", VerticalOptions = LayoutOptions.Center }, targetXEntry }, Spacing = 8 });
        layout.Children.Add(new HorizontalStackLayout { Children = { new Label { Text = "TargetY", VerticalOptions = LayoutOptions.Center }, targetYEntry }, Spacing = 8 });
        layout.Children.Add(new HorizontalStackLayout { Children = { new Label { Text = "TargetWidth", VerticalOptions = LayoutOptions.Center }, targetWEntry }, Spacing = 8 });
        layout.Children.Add(new HorizontalStackLayout { Children = { new Label { Text = "TargetHeight" }, targetHEntry }, Spacing = 8 });

        // Effect management now runs on the IEffectProvider system.
        // EffectProviders is the preferred shape; legacy EffectBundles is still auto-migrated
        // when no provider data exists (keep-for-compatibility read). If plugins are not loaded
        // or migration fails, the effect section shows a fallback message instead of crashing.
        var effectProviders = new List<(IEffectProvider Provider, bool MigratedFromBundle)>();
        string? providerLoadError = null;
        try
        {
            if (clip.EffectProviders is { Length: > 0 } || clip.EffectBundles is { Length: > 0 })
            {
                var factories = EffectServices.GetAvailableEffectProviders();
                if (factories.Count == 0)
                {
                    providerLoadError = "Effect providers are unavailable: the plugin system has not been initialized.";
                }
                else if (clip.EffectProviders is { Length: > 0 })
                {
                    var restored = EffectBindingHelper.MigrateToEffectProviders(clip.EffectProviders, null);
                    effectProviders.AddRange(restored.Values.Select(p => (p, false)));
                }
                else
                {
                    var restored = EffectBindingHelper.MigrateToEffectProviders(null, clip.EffectBundles);
                    effectProviders.AddRange(restored.Values.Select(p => (p, true)));
                }
            }
        }
        catch (Exception ex)
        {
            providerLoadError = $"Failed to load effect providers: {ex.Message}";
        }

        var sortedProviders = effectProviders
            .OrderBy(x => x.Provider.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(x => x.Provider.TypeName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(x => x.Provider.Id)
            .ToList();

        layout.Children.Add(new Label
        {
            Text = SimpleLocalizerBaseGeneratedHelper_PropertyPanel.PPLocalizedResources?.Tabs_Effect ?? "Effect",
            FontSize = 13,
            FontAttributes = FontAttributes.Bold,
            Margin = new Thickness(0, 8, 0, 0)
        });

        if (providerLoadError is not null)
        {
            layout.Children.Add(new Label
            {
                Text = providerLoadError,
                FontSize = 11,
                TextColor = Colors.IndianRed,
                LineBreakMode = LineBreakMode.CharacterWrap
            });
        }
        else if (sortedProviders.Count == 0)
        {
            layout.Children.Add(new Label
            {
                Text = Localized.DraftSettingPage_Tab_ClipMgnt_NoData,
                FontSize = 11,
                Opacity = 0.75
            });
        }
        else
        {
            foreach (var item in sortedProviders)
            {
                var provider = item.Provider;
                var providerInfo = new Label
                {
                    Text = BuildStandaloneEffectProviderSummary(provider, item.MigratedFromBundle),
                    FontSize = 11,
                    LineBreakMode = LineBreakMode.CharacterWrap,
                    Opacity = 0.9
                };

                var deleteProviderButton = new Button
                {
                    Text = Localized.DraftPage_ContextMenu_Delete,
                    BackgroundColor = Colors.OrangeRed,
                    FontSize = 11,
                    Padding = new Thickness(8, 4),
                    HorizontalOptions = LayoutOptions.Start
                };

                deleteProviderButton.Clicked += async (_, _) =>
                {
                    bool confirmProviderDelete = await ConfirmAsync(
                        Localized._Warn,
                        Localized.HomePage_ProjectContextMenu_Delete_Confirm0($"'{provider.Name}' ({provider.TypeName}@'{clip.Name}')"));
                    if (!confirmProviderDelete)
                    {
                        return;
                    }

                    if (!RemoveStandaloneEffectProvider(clip, provider.Id))
                    {
                        await ShowInfoAsync("Effect provider not found.");
                        return;
                    }

                    SetEditableClipDtos(draft, clips);
                    await SaveJsonProjectDataAsync(draft, assets, Localized._Done);
                    tabView.SelectedItem.Content = BuildClipAndAssetManageTab();
                };

                var providerCard = new VerticalStackLayout
                {
                    Spacing = 4,
                    Padding = new Thickness(8, 6),
                    BackgroundColor = new Color(1f, 1f, 1f, 0.03f),
                    Children = { providerInfo, deleteProviderButton }
                };
                layout.Children.Add(providerCard);
            }
        }

        var providerIdSet = new HashSet<Guid>(effectProviders.Select(x => x.Provider.Id));
        var standaloneEffects = (clip.Effects ?? [])
            .Select((effect, idx) => new { Effect = effect, Index = idx })
            .Where(x => !IsEffectBoundToExistingProvider(x.Effect, providerIdSet))
            .OrderBy(x => x.Effect.Index)
            .ThenBy(x => x.Effect.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(x => x.Index)
            .ToList();

        layout.Children.Add(new Label
        {
            Text = SimpleLocalizerBaseGeneratedHelper_PropertyPanel.PPLocalizedResources?.Tabs_Effect_Classic ?? "Classic effect",
            FontSize = 13,
            FontAttributes = FontAttributes.Bold,
            Margin = new Thickness(0, 8, 0, 0)
        });

        if (standaloneEffects.Count == 0)
        {
            layout.Children.Add(new Label
            {
                Text = Localized.DraftSettingPage_Tab_ClipMgnt_NoData,
                FontSize = 11,
                Opacity = 0.75
            });
        }
        else
        {
            foreach (var item in standaloneEffects)
            {
                int effectArrayIndex = item.Index;
                var effectInfo = new Label
                {
                    Text = BuildStandaloneEffectSummary(item.Effect),
                    FontSize = 11,
                    LineBreakMode = LineBreakMode.CharacterWrap,
                    Opacity = 0.9
                };

                var deleteEffectButton = new Button
                {
                    Text = Localized.DraftPage_ContextMenu_Delete,
                    BackgroundColor = Colors.IndianRed,
                    FontSize = 11,
                    Padding = new Thickness(8, 4),
                    HorizontalOptions = LayoutOptions.Start
                };

                deleteEffectButton.Clicked += async (_, _) =>
                {
                    bool confirmEffectDelete = await ConfirmAsync(
                        Localized._Warn,
                        Localized.HomePage_ProjectContextMenu_Delete_Confirm0($"'{item.Effect.Name}' ({item.Effect.TypeName}@'{clip.Name}')"));
                    if (!confirmEffectDelete)
                    {
                        return;
                    }

                    if (!RemoveStandaloneEffectAt(clip, effectArrayIndex))
                    {
                        await ShowInfoAsync("Standalone effect not found.");
                        return;
                    }

                    SetEditableClipDtos(draft, clips);
                    await SaveJsonProjectDataAsync(draft, assets, Localized._Done);
                    tabView.SelectedItem.Content = BuildClipAndAssetManageTab();
                };

                var effectCard = new VerticalStackLayout
                {
                    Spacing = 4,
                    Padding = new Thickness(8, 6),
                    BackgroundColor = new Color(1f, 1f, 1f, 0.03f),
                    Children = { effectInfo, deleteEffectButton }
                };
                layout.Children.Add(effectCard);
            }
        }

        layout.Children.Add(new Grid
        {
            ColumnDefinitions =
            [
                new ColumnDefinition { Width = GridLength.Star },
                new ColumnDefinition { Width = GridLength.Star }
            ],
            Children =
            {
                saveButton,
                deleteButton
            }
        });
        Grid.SetColumn(deleteButton, 1);

        saveButton.Clicked += async (_, _) =>
        {
            if (!TryReadEntryUInt(trackEntry.Text, out uint newTrack)
                || !TryReadEntryUInt(startFrameEntry.Text, out uint startFrame)
                || !TryReadEntryUInt(lengthEntry.Text, out uint duration)
                || !TryReadEntryInt(targetXEntry.Text, out int newTargetX)
                || !TryReadEntryInt(targetYEntry.Text, out int newTargetY)
                || !TryReadEntryInt(targetWEntry.Text, out int newTargetW)
                || !TryReadEntryInt(targetHEntry.Text, out int newTargetH))
            {
                await ShowInfoAsync("Invalid number in clip fields.");
                return;
            }

            clip.Name = string.IsNullOrWhiteSpace(nameEntry.Text) ? clip.Name : nameEntry.Text.Trim();
            clip.LayerIndex = newTrack;
            clip.SubLayerIndex = newTrack;
            clip.StartFrame = startFrame;
            clip.Duration = Math.Max(1u, duration);
            clip.TargetX = newTargetX;
            clip.TargetY = newTargetY;
            clip.TargetWidth = Math.Max(0, newTargetW);
            clip.TargetHeight = Math.Max(0, newTargetH);

            SetEditableClipDtos(draft, clips);
            await SaveJsonProjectDataAsync(draft, assets, $"Clip updated: {clip.Name}");
            tabView.SelectedItem.Content = BuildClipAndAssetManageTab();
        };



        deleteButton.Clicked += async (_, _) =>
        {
            bool confirm = await ConfirmAsync(Localized._Warn, Localized.HomePage_ProjectContextMenu_Delete_Confirm0(clip.Name));
            bool confirm2 = confirm && (await ConfirmAsync(Localized._Warn, Localized.HomePage_ProjectContextMenu_Delete_Confirm1(clip.Name)));
            bool confirm3 = confirm2 && (await PromptAsync(Localized._Warn, Localized.HomePage_ProjectContextMenu_Delete_Confirm2Input(clip.Name)) == "yes");
            if (!confirm3)
            {
                return;
            }

            int removed = RemoveStandaloneClipWithDependents(draft, clip.Id);
            if (removed <= 0)
            {
                await ShowInfoAsync("Clip not found.");
                return;
            }

            await SaveJsonProjectDataAsync(draft, assets, $"Deleted clip: {clip.Name}");
            tabView.SelectedItem.Content = BuildClipAndAssetManageTab();
        };


        frame.Content = layout;
        return frame;
    }

    private static bool RemoveStandaloneEffectAt(ClipDraftDTO clip, int effectArrayIndex)
    {
        if (clip.Effects is null || effectArrayIndex < 0 || effectArrayIndex >= clip.Effects.Length)
        {
            return false;
        }

        var effects = clip.Effects.ToList();
        effects.RemoveAt(effectArrayIndex);
        clip.Effects = effects.Count == 0 ? null : effects.ToArray();
        return true;
    }

    /// <summary>
    /// Removes an <see cref="IEffectProvider"/> from the clip's provider-native JSON array.
    /// The provider's output binding is cleared as well (a provider being the final output would
    /// otherwise leave a dangling final-output marker in the stored configuration).
    /// </summary>
    private static bool RemoveStandaloneEffectProvider(ClipDraftDTO clip, Guid providerId)
    {
        if (clip.EffectProviders is not { Length: > 0 } || providerId == Guid.Empty)
        {
            return false;
        }

        var providers = clip.EffectProviders.ToList();
        int removeIndex = providers.FindIndex(p => p.Id == providerId);
        if (removeIndex < 0)
        {
            return false;
        }

        providers.RemoveAt(removeIndex);
        if (providers.Count > 0)
        {
            string removedId = providerId.ToString();
            foreach (var provider in providers)
            {
                if (provider.AnchorsBindingState is { } state
                    && state.TryGetValue(EffectProviderAnchorExtensions.OutputKey, out var output)
                    && output == removedId)
                {
                    state[EffectProviderAnchorExtensions.OutputKey] = IEffectProvider.NoConnectionGUID.ToString();
                }
            }
        }
        clip.EffectProviders = providers.Count == 0 ? null : providers.ToArray();
        return true;
    }

    private static bool IsEffectBoundToExistingProvider(EffectAndMixtureJSONStructure effect, HashSet<Guid> providerIds)
    {
        if (effect is null || string.IsNullOrWhiteSpace(effect.BindedEffectGroupID))
        {
            return false;
        }

        return Guid.TryParse(effect.BindedEffectGroupID.Trim(), out var gid) && providerIds.Contains(gid);
    }

    private static string BuildStandaloneEffectSummary(EffectAndMixtureJSONStructure effect)
    {
        int parameterCount = effect.Parameters?.Count ?? 0;
        string bindingId = string.IsNullOrWhiteSpace(effect.BindedEffectGroupID) ? "(none)" : effect.BindedEffectGroupID;
        return $"Name: {effect.Name} | ClipType: {effect.TypeName} | Index: {effect.Index} | Enabled: {effect.Enabled}\n"
             + $"Implement: {effect.ImplementType} | Params: {parameterCount} | BindedEffectProvidingSystemID: {bindingId}";
    }

    /// <summary>
    /// Builds a read-only summary of an <see cref="IEffectProvider"/> instance for the standalone
    /// clip-management card. <paramref name="migratedFromBundle"/> marks providers restored from a
    /// legacy effect data so the UI can hint that they are still on the old format.
    /// </summary>
    private static string BuildStandaloneEffectProviderSummary(IEffectProvider provider, bool migratedFromBundle)
    {
        if (provider is null) return "(null provider)";

        int parameterCount = provider.Fields?.Count ?? 0;
        int bindingCount = provider.AnchorsBindingState?.Count ?? 0;
        string target = provider.Target.ToString();
        string input = provider.GetMainInputSource();
        string inputDisplay = input == IEffectProvider.InputAnchorGUID.ToString()
            ? "Source"
            : input == IEffectProvider.NoConnectionGUID.ToString()
                ? "(none)"
                : input;
        string output = provider.IsFinalOutputSource() ? "Final" : "(none)";
        string legacyHint = migratedFromBundle ? " [from legacy bundle]" : string.Empty;
        return $"Name: {provider.Name} | Type: {provider.TypeName} | Id: {provider.Id} | Enabled: {provider.Enabled}\n"
             + $"Target: {target} | Input: {inputDisplay} | Output: {output} | Fields: {parameterCount} | Bindings: {bindingCount}{legacyHint}";
    }

    private View BuildStandaloneAssetEditorCard(AssetItem asset, DraftStructureJSON draft, List<ClipDraftDTO> clips, List<AssetItem> assets, string projectRoot)
    {
        string assetId = asset.AssetId ?? string.Empty;
        int usedByClipCount = string.IsNullOrWhiteSpace(assetId)
            ? 0
            : clips.Count(c => IsClipReferencingAsset(c, asset, projectRoot));

        var frame = new Border
        {
            Padding = new Thickness(10),
            Margin = new Thickness(0, 4),
            Stroke = Colors.Gray,
            StrokeThickness = 1,
            StrokeShape = new RoundRectangle { CornerRadius = 10 },
            Background = new SolidColorBrush(Colors.Transparent)
        };

        var label = new Label
        {
            Text = $"{asset.Name} | {assetId}",
            FontAttributes = FontAttributes.Bold,
            FontSize = 13
        };

        var pathLabel = new Label
        {
            Text = asset.Path,
            FontSize = 11,
            Opacity = 0.75,
            LineBreakMode = LineBreakMode.CharacterWrap
        };

        var usageLabel = new Label
        {
            Text = Localized.DraftSettingPage_Tab_ClipMgnt_ReferenceBy(usedByClipCount),
            FontSize = 12,
            Opacity = 0.85
        };

        var deleteButton = new Button
        {
            Text = Localized.DraftPage_ContextMenu_Delete,
            BackgroundColor = usedByClipCount > 0 ? Colors.OrangeRed : Colors.IndianRed
        };

        deleteButton.Clicked += async (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(assetId))
            {
                await ShowInfoAsync("AssetId is empty.");
                return;
            }

            var referencedClipIds = clips
                .Where(c => IsClipReferencingAsset(c, asset, projectRoot))
                .Select(c => c.Id)
                .Distinct()
                .ToList();

            bool confirm = await ConfirmAsync(
                Localized._Warn,
                referencedClipIds.Count > 0
                    ? Localized.DraftSettingPage_Tab_ClipMgnt_DeleteAssetReferenced(asset.Name, referencedClipIds.Count)
                    : Localized.HomePage_ProjectContextMenu_Delete_Confirm0(asset.Name));
            if (referencedClipIds.Count < 0)
            {
                if (!confirm) return;
                if ((await PromptAsync(
                       Localized._Warn,
                       Localized.HomePage_ProjectContextMenu_Delete_Confirm2(asset.Name)))?.Trim() != "yes")
                    return;
            }
            else
            {
                if (confirm && (await PromptAsync(
                   Localized._Warn,
                   Localized.DraftSettingPage_Tab_ClipMgnt_DeleteAssetReferenced_Warn2(asset.Name, string.Join(Environment.NewLine, clips.Where(c => IsClipReferencingAsset(c, asset, projectRoot)).Select(c => $"- {c.Name}").ToList()))))?.Trim() == "yes")
                {
                    foreach (var clipId in referencedClipIds)
                    {
                        RemoveStandaloneClipWithDependents(draft, clipId);
                    }
                }
                else
                {
                    if ((await PromptAsync(
                       Localized._Warn,
                       Localized.HomePage_ProjectContextMenu_Delete_Confirm2(asset.Name)))?.Trim() != "yes")
                        return;
                }
            }

            assets.RemoveAll(a => string.Equals(a.AssetId, assetId, StringComparison.OrdinalIgnoreCase));

            await SaveJsonProjectDataAsync(draft, assets, $"Deleted asset: {asset.Name}");
            tabView.SelectedItem.Content = BuildClipAndAssetManageTab();
        };

        var layout = new VerticalStackLayout { Spacing = 5 };
        layout.Children.Add(label);
        layout.Children.Add(pathLabel);
        layout.Children.Add(usageLabel);
        layout.Children.Add(deleteButton);
        frame.Content = layout;
        return frame;
    }

    #endregion

    #region asset
    private View BuildAssetFilesTab()
    {
        var rows = new VerticalStackLayout { Spacing = 10, Padding = 10 };
        var refresh = new Button { AutomationId = "DraftSettings_AssetFiles_RefreshButton", Text = Localized.DraftSettingPage_ExternalSources_Refresh };
        var missingOnly = new CheckBox { AutomationId = "DraftSettings_AssetFiles_MissingOnlyCheckBox" };
        var status = new Label { LineBreakMode = LineBreakMode.WordWrap };
        var panel = new Grid
        {
            RowSpacing = 8,
            RowDefinitions = [new RowDefinition { Height = GridLength.Auto }, new RowDefinition { Height = GridLength.Auto }, new RowDefinition { Height = GridLength.Star }]
        };
        panel.Add(new HorizontalStackLayout
        {
            Spacing = 8,
            Children = { refresh, missingOnly, new Label { Text = Localized.DraftSettingPage_AssetFiles_MissingOnly, VerticalOptions = LayoutOptions.Center } }
        }, 0, 0);
        panel.Add(status, 0, 1);
        panel.Add(new ScrollView { Content = rows }, 0, 2);
        bool busy = false;

        async Task RefreshAsync()
        {
            if (busy) return;
            busy = true;
            panel.IsEnabled = false;
            rows.Clear();
            try
            {
                var files = await ReadAssetFilesAsync(CancellationToken.None);
                status.Text = Localized.DraftSettingPage_AssetFiles_Summary(files.Count, files.Count(f => f.IsMissing));
                foreach (var file in files.Where(f => !missingOnly.IsChecked || f.IsMissing))
                {
                    var relink = new Button
                    {
                        Text = Localized.DraftSettingPage_AssetFiles_Relink,
                        IsEnabled = IsStandaloneJsonMode || !parent.IsReadonly,
                        HorizontalOptions = LayoutOptions.Start
                    };
                    relink.Clicked += async (_, _) => await RelinkAsync(file);
                    rows.Add(new Border
                    {
                        Padding = 10,
                        Stroke = Colors.Gray,
                        StrokeThickness = 1,
                        StrokeShape = new RoundRectangle { CornerRadius = 8 },
                        Content = new VerticalStackLayout
                        {
                            Spacing = 5,
                            Children =
                            {
                                new Label { Text = file.Name, FontAttributes = FontAttributes.Bold },
                                new Label { Text = file.Path, LineBreakMode = LineBreakMode.CharacterWrap, FontSize = 12 },
                                new Label
                                {
                                    Text = file.IsMissing ? Localized.DraftSettingPage_AssetFiles_Missing : Localized.DraftSettingPage_AssetFiles_Available,
                                    TextColor = file.IsMissing ? Colors.OrangeRed : Colors.Green
                                },
                                new Label { Text = Localized.DraftSettingPage_AssetFiles_References(file.ReferenceCount), FontSize = 12 },
                                relink
                            }
                        }
                    });
                }
            }
            catch (Exception ex)
            {
                Log(ex, "List project asset files", this);
                status.Text = Localized._ExceptionTemplate(ex);
            }
            finally
            {
                busy = false;
                panel.IsEnabled = true;
            }
        }

        async Task RelinkAsync(ProjectAssetFile file)
        {
            if (busy || !IsStandaloneJsonMode && parent.IsReadonly) return;
            busy = true;
            rows.IsEnabled = false;
            try
            {
                var selected = await FilePicker.Default.PickAsync(new PickOptions { PickerTitle = Localized.DraftSettingPage_AssetFiles_Relink });
                if (selected is null) return;
                status.Text = Localized.DraftPage_ApplyingChanges;
                if (IsStandaloneJsonMode)
                    await MaintenanceClient.MaintainProjectAsync(new()
                    {
                        Operation = ProjectMaintenanceOperation.RelinkAsset,
                        Path = file.Path,
                        ReplacementPath = selected.FullPath,
                        Reason = Localized.DraftSettingPage_AssetFiles_Relink,
                    });
                else if (parent.IsRemoteProject)
                    await AssetImportUi.UploadReplacementAsync(panel.Window?.Page ?? parent, MaintenanceClient, selected,
                        (id, ct) => parent.RelinkAssetFileAsync(file, "", id, ct));
                else await parent.RelinkAssetFileAsync(file, selected.FullPath);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                Log(ex, "Relink project asset file", this);
                if (GetHostPage() is Page page)
                    await page.DisplayAlertAsync(Localized._Error, Localized._ExceptionTemplate(ex), Localized._OK);
            }
            finally
            {
                rows.IsEnabled = true;
                busy = false;
                panel.IsEnabled = true;
                await RefreshAsync();
            }
        }

        refresh.Clicked += async (_, _) => await RefreshAsync();
        missingOnly.CheckedChanged += async (_, _) => await RefreshAsync();
        _ = RefreshAsync();
        return panel;
    }

    private async Task<List<ProjectAssetFile>> ReadAssetFilesAsync(CancellationToken ct)
        => ReadResult<List<ProjectAssetFile>>((await MaintenanceClient.MaintainProjectAsync(new()
        { Operation = ProjectMaintenanceOperation.ListAssetFiles }, ct).ConfigureAwait(false)).Json);

    private ValueTask<ProjectMaintenanceResponse> MaintainAsync(ProjectMaintenanceOperation operation, string json = "")
        => MaintenanceClient.MaintainProjectAsync(new() { Operation = operation, Json = json });

    private static T ReadResult<T>(string json) => JsonSerializer.Deserialize<T>(json, DraftPage.DraftJSONOption)
        ?? throw new InvalidDataException("Invalid project response.");

    private async Task ApplyUploadedFileAsync(FileResult file, Func<Guid, CancellationToken, Task> apply)
    {
        if (_uploadCancellation is not null) return;
        using var cancellation = new CancellationTokenSource();
        _uploadCancellation = cancellation;
        var ct = cancellation.Token;
        var editing = MaintenanceClient;
        try
        {
            await Task.Run(() => AssetImportUi.ApplyUploadedProjectFileAsync(editing, file, apply, ct), ct);
        }
        finally
        {
            _uploadCancellation = null;
        }
    }

    #endregion

    #region update


    public async void OnPropertiesChanged(object? sender, PropertyPanelPropertyChangedEventArgs e)
    {
        try
        {
            if (await ReadProjectSettingsPatchAsync(sender, e) is not { } patch) return;
            await parent.ApplyProjectSettingsAsync(patch);
            if (e.Id == "SaveCustomOption") tabView.SelectedItem.Content = BuildAdvancedTab();
            parent.SetStateOK(Localized.DraftPage_ChangesApplied);
        }
        catch (Exception ex)
        {
            Logger.Log(ex, "Update project settings", this);
            await ShowInfoAsync(ex.Message);
        }
    }

    private async void OnStandaloneAdvancedPropertiesChanged(object? sender, PropertyPanelPropertyChangedEventArgs e)
    {
        try
        {
            if (await ReadProjectSettingsPatchAsync(sender, e) is not { } patch) return;
            await MaintainAsync(ProjectMaintenanceOperation.ApplySettings, patch.GetRawText());
            if (e.Id == "SaveCustomOption") tabView.SelectedItem.Content = BuildAdvancedTab();
        }
        catch (Exception ex)
        {
            Logger.Log(ex, "Update standalone project settings", this);
            await ShowInfoAsync(ex.Message);
        }
    }

    private async Task<JsonElement?> ReadProjectSettingsPatchAsync(object? sender, PropertyPanelPropertyChangedEventArgs e)
    {
        switch (e.Id)
        {
            case "targetFrameRate" when e.Value is string text && uint.TryParse(text, out uint fps):
                return JsonSerializer.SerializeToElement(new { FrameRate = fps });
            case "enableHDR" when e.Value is bool enable:
                return JsonSerializer.SerializeToElement(new { EnableHDR = enable });
            case "writeCoverAsFirstFrame" when e.Value is bool first:
                return JsonSerializer.SerializeToElement(new { WriteCoverAsFirstFrame = first });
            case "sdrClipBrightness":
            case "HdrMaximumBrightness":
                if (!uint.TryParse(e.Value?.ToString(), out uint brightness)) return null;
                return JsonSerializer.SerializeToElement(new Dictionary<string, uint>
                {
                    [e.Id == "sdrClipBrightness" ? "SdrClipBrightness" : e.Id] = brightness
                });
            case "relativeResolution" when e.Value is string resolution:
                {
                    string?[] parts;
                    if (resolution == Localized.DraftPage_PrevResultion_Custom)
                    {
                        var page = GetHostPage();
                        var width = await page.DisplayPromptAsync(Localized._Info, Localized.DraftPage_PrevResultion_Custom_InputWidth, initialValue: "1920");
                        var height = await page.DisplayPromptAsync(Localized._Info, Localized.DraftPage_PrevResultion_Custom_InputHeight, initialValue: "1080");
                        parts = [width, height];
                    }
                    else parts = resolution.Split('x');
                    if (parts.Length != 2 || !int.TryParse(parts[0], out int w) || !int.TryParse(parts[1], out int h)) return null;
                    return JsonSerializer.SerializeToElement(new { WidthPixels = w, HeightPixels = h });
                }
            case "SaveCustomOption" when sender is PropertyPanelBuilder panel:
                return JsonSerializer.SerializeToElement(new
                {
                    UserDefinedProperties = panel.Properties.Where(p => p.Key.StartsWith("CustomOption,", StringComparison.Ordinal) && p.Value is string)
                        .ToDictionary(p => p.Key["CustomOption,".Length..], p => string.IsNullOrWhiteSpace((string)p.Value) ? null : (string)p.Value)
                });
            default: return null;
        }
    }

    private bool TryLoadJsonProjectData(out ProjectJSONStructure project, out DraftStructureJSON draft, out List<AssetItem> assets, out string projectRoot, out string error)
    {
        projectRoot = ResolveJsonProjectRoot();
        try
        {
            var result = MaintainAsync(ProjectMaintenanceOperation.ReadWorkspace).AsTask().GetAwaiter().GetResult();
            project = ReadResult<ProjectJSONStructure>(result.State!.ProjectJson);
            draft = ReadResult<DraftStructureJSON>(result.State.TimelineJson);
            assets = ReadResult<List<AssetItem>>(result.State.AssetsJson);
            _workspaceRevision = result.Revision;
            error = "";
            return true;
        }
        catch (Exception ex)
        {
            project = null!;
            draft = null!;
            assets = [];
            error = ex.Message;
            return false;
        }
    }

    private async Task SaveJsonProjectDataAsync(DraftStructureJSON draft, List<AssetItem> assets, string changeReason)
    {
        await MaintenanceClient.MaintainProjectAsync(new()
        {
            Operation = ProjectMaintenanceOperation.SaveWorkspace,
            ExpectedRevision = _workspaceRevision,
            Json = JsonSerializer.Serialize(draft, DraftPage.DraftJSONOption),
            AssetsJson = JsonSerializer.Serialize(assets, DraftPage.DraftJSONOption),
            Reason = changeReason
        });
    }

    private static List<ClipDraftDTO> GetEditableClipDtos(DraftStructureJSON draft)
    {
        var result = new List<ClipDraftDTO>();
        foreach (var clipObj in draft.Clips ?? Array.Empty<object>())
        {
            ClipDraftDTO? dto = clipObj switch
            {
                ClipDraftDTO c => c,
                System.Text.Json.JsonElement je => System.Text.Json.JsonSerializer.Deserialize<ClipDraftDTO>(je.GetRawText(), DraftPage.DraftJSONOption),
                _ => null
            };

            if (dto is not null)
            {
                result.Add(dto);
            }
        }

        return result;
    }

    private bool TryLoadStandaloneProjectInfo(out ProjectJSONStructure info, out string error)
    {
        try
        {
            info = ReadResult<ProjectJSONStructure>(MaintainAsync(ProjectMaintenanceOperation.ReadMetadata).AsTask().GetAwaiter().GetResult().Json);
            error = "";
            return true;
        }
        catch (Exception ex) { info = new(); error = ex.Message; return false; }
    }

    #endregion

    #region misc

    private static void SetEditableClipDtos(DraftStructureJSON draft, IEnumerable<ClipDraftDTO> clips)
    {
        draft.Clips = clips.ToArray();
    }

    private string ResolveJsonProjectRoot()
        => IsStandaloneJsonMode ? standaloneProjectPath ?? string.Empty : parent.WorkingPath;

    private static bool IsRealClipId(Guid clipId)
        => clipId != Guid.Empty;

    private static int RemoveStandaloneClipWithDependents(DraftStructureJSON draft, Guid clipId)
    {
        if (clipId == Guid.Empty)
        {
            return 0;
        }

        var clips = GetEditableClipDtos(draft);
        var idsToDelete = new HashSet<Guid>
        {
            clipId,
        };

        foreach (var clip in clips)
        {
            if (clip.ClipType != ClipMode.TransformClip)
            {
                continue;
            }

            bool linkedByPrev = clip.MetaData?.TryGetValue("transformPrevId", out var prev) == true
                && Guid.TryParse(prev?.ToString(), out var prevGuid) && prevGuid == clipId;
            bool linkedByNext = clip.MetaData?.TryGetValue("transformNextId", out var next) == true
                && Guid.TryParse(next?.ToString(), out var nextGuid) && nextGuid == clipId;

            if (linkedByPrev || linkedByNext)
            {
                idsToDelete.Add(clip.Id);
            }
        }

        int before = clips.Count;
        clips.RemoveAll(c => idsToDelete.Contains(c.Id));
        SetEditableClipDtos(draft, clips);
        return before - clips.Count;
    }

    private bool IsClipReferencingAsset(ClipDraftDTO clip, AssetItem asset, string projectRoot)
    {
        if (clip is null || asset is null)
        {
            return false;
        }

        string source = clip.FilePath?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(source))
        {
            return false;
        }

        string assetId = asset.AssetId?.Trim() ?? string.Empty;
        if (!string.IsNullOrWhiteSpace(assetId) && source.StartsWith("$", StringComparison.Ordinal))
        {
            return string.Equals(source[1..], assetId, StringComparison.OrdinalIgnoreCase);
        }

        if (string.IsNullOrWhiteSpace(asset.Path) || string.IsNullOrWhiteSpace(projectRoot))
        {
            return false;
        }

        try
        {
            string clipPath = source;
            if (!System.IO.Path.IsPathRooted(clipPath))
            {
                clipPath = System.IO.Path.GetFullPath(System.IO.Path.Combine(projectRoot, clipPath));
            }

            string assetPath = asset.Path;
            if (!System.IO.Path.IsPathRooted(assetPath))
            {
                assetPath = System.IO.Path.GetFullPath(System.IO.Path.Combine(projectRoot, assetPath));
            }

            return string.Equals(clipPath, assetPath, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private async Task<bool> ConfirmAsync(string title, string message)
    {
        if (!IsStandaloneJsonMode)
        {
            return await parent.DisplayAlertAsync(title, message, Localized._Confirm, Localized._Cancel);
        }

        if (GetHostPage() is Page p)
        {
            return await p.DisplayAlertAsync(title, message, Localized._Confirm, Localized._Cancel);
        }

        return true;
    }

    private async Task ShowInfoAsync(string message)
    {
        if (!IsStandaloneJsonMode)
        {
            parent.SetStateFail();
            parent.SetStatusText(message);
            return;
        }

        if (GetHostPage() is Page p)
        {
            await p.DisplayAlertAsync(Localized._Info, message, Localized._Confirm);
        }
    }

    private static Page? GetHostPage()
        => Application.Current?.Windows.FirstOrDefault()?.Page;

    private static bool TryReadEntryInt(string? text, out int value)
        => int.TryParse((text ?? string.Empty).Trim(), out value);

    private static bool TryReadEntryUInt(string? text, out uint value)
        => uint.TryParse((text ?? string.Empty).Trim(), out value);


    private async void UpgradePlaceResizeButton_Clicked(object? sender, EventArgs e)
    {
        try
        {
            parent.SetStateBusy(Localized.DraftPage_ApplyingChanges);

            var clips = parent.Clips.Values
                .ToList();

            int migratedCount = 0;
            int failedCount = 0;

            foreach (var clip in clips)
            {
                try
                {
                    var dto = DraftImportAndExportHelper.ExportClipElementFromDraftPage(parent, clip, wrapSoundtrackAsClip: false);
                    if (dto == null || !HasLegacyPlaceResizeEffects(dto))
                    {
                        continue;
                    }

                    DraftImportAndExportHelper.MigrateLegacyPlaceResizeToTargetRect(dto, parent.ProjectInfo);

                    clip.TargetWidth = dto.TargetWidth;
                    clip.TargetHeight = dto.TargetHeight;
                    clip.TargetX = dto.TargetX;
                    clip.TargetY = dto.TargetY;
                    clip.ExtraData = dto.MetaData?.ToDictionary(kv => kv.Key, kv => kv.Value) ?? new Dictionary<string, object>();
                    clip.Effects = dto.Effects?.ToDictionary(
                        effect => string.IsNullOrWhiteSpace(effect.Name) ? $"Effect-{Guid.NewGuid()}" : effect.Name,
                        effect => PluginManager.CreateEffect(effect, parent.ProjectInfo.RelativeWidth, parent.ProjectInfo.RelativeHeight))
                        ?? new Dictionary<string, IEffect>();

                    migratedCount++;
                }
                catch
                {
                    failedCount++;
                }
            }

            if (migratedCount > 0)
            {
                var draft = DraftImportAndExportHelper.ExportFromDraftPage(parent, includeUiOnlyClips: false);
                parent.ProjectDuration = Math.Max(draft.Duration, draft.AudioDuration);

                await parent.ClipEditor.UpdateClips(parent.Clips);
                parent.ClipEditor.SetCurrentFrame((uint)Math.Max(0, parent.CurrentFrame));
                await parent.UpdatePreviewDraftAsync(draft);
                parent.DynamicPreviewProvider.SetClips(parent.previewer.Clips);
                await parent.Save();
            }

            if (failedCount > 0)
            {
                parent.SetStateFail();
                parent.SetStatusText(Localized.DraftSettingPage_Tab_Compatibility_UpgradePlaceResize_OK(migratedCount, failedCount));
                return;
            }

            if (migratedCount == 0)
            {
                parent.SetStateOK(Localized.DraftSettingPage_Tab_Compatibility_UpgradePlaceResize_OK(-1, 0));
                return;
            }

            parent.SetStateOK(Localized.DraftSettingPage_Tab_Compatibility_UpgradePlaceResize_OK(migratedCount, 0));
        }
        catch (Exception ex)
        {
            parent.SetStateFail();
            parent.SetStatusText(Localized._ExceptionTemplate(ex));
        }
    }

    private static bool HasLegacyPlaceResizeEffects(ClipDraftDTO dto)
        => dto.Effects?.Any(IsLegacyPlaceOrResizeEffect) == true;

    private static bool IsLegacyPlaceOrResizeEffect(EffectAndMixtureJSONStructure effect)
    {
        if (string.Equals(effect.Name, "__Internal_Place__", StringComparison.Ordinal)
            || string.Equals(effect.Name, "__Internal_Resize__", StringComparison.Ordinal))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(effect.Name))
        {
            return false;
        }

        return string.Equals(effect.TypeName, "Place", StringComparison.OrdinalIgnoreCase)
            || string.Equals(effect.TypeName, "Resize", StringComparison.OrdinalIgnoreCase);
    }

    static string[] resolutions = ["640x480", "1280x720", "1920x1080", "2560x1440", "3840x2160", Localized.DraftPage_PrevResultion_Custom];



    private async Task<string?> PromptAsync(string title, string message, string initialValue = "")
    {
        if (!IsStandaloneJsonMode)
        {
            return await parent.DisplayPromptAsync(title, message, Localized._Confirm, Localized._Cancel, initialValue: initialValue);
        }

        if (GetHostPage() is Page p)
        {
            return await p.DisplayPromptAsync(title, message, Localized._Confirm, Localized._Cancel, initialValue: initialValue);
        }

        return null;
    }

    public View Content => tabView;
    #endregion
}

