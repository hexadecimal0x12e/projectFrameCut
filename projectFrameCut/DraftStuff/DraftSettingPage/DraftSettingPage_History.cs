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

    public View BuildHistoryGraphTab(bool listOnly = false, bool showPreferToWindowOption = true)
    {
        var provider = IsStandaloneJsonMode ? null : new DraftHistoryGraphProvider(parent);
        var historyView = provider is null ? new HistoryGraphView() : new HistoryGraphView(provider);
        historyView.ShowPreferToWindowOption = showPreferToWindowOption && !IsStandaloneJsonMode;
        if (IsStandaloneJsonMode && !string.IsNullOrWhiteSpace(standaloneProjectPath))
        {
            var projectRoot = standaloneProjectPath;
            historyView.NodeDetailLoader = node => Task.Run(() => ProjectHistoryReader.ReadNodeDetail(projectRoot, node.SnapshotID));
        }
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
            if (kv.Key == currentSnapshotId || kv.Key == Guid.Empty)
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
                parent.SetStateFail("Deleting history nodes via Editing RPC is disabled.");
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

        if (currentSnapshotId == Guid.Empty
            || !mapping.TryGetValue(currentSnapshotId, out var currentEntry)
            || currentEntry.Previous == Guid.Empty)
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
                parent.SetStateFail("Deleting history nodes via Editing RPC is disabled.");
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
}
