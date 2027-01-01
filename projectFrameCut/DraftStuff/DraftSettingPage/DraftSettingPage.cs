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
        if (historyOnly) HistoryTabContent = BuildHistoryGraphTab(showPreferToWindowOption: false);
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
                            Content = BuildHistoryGraphTab(showPreferToWindowOption: false),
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

    #region shared helpers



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





    private string ResolveJsonProjectRoot()
        => IsStandaloneJsonMode ? standaloneProjectPath ?? string.Empty : parent.WorkingPath;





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
