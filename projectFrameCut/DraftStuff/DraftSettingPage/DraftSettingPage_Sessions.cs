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
        var createSlaveButton = new Button
        {
            AutomationId = "DraftSettings_Sessions_CreateSlaveButton",
            Text = Localized.DraftSettingPage_Sessions_CreateSlave,
            BackgroundColor = Color.FromArgb("#059669"),
            TextColor = Colors.White,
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
                createSlaveButton,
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

        string randomName = "Slave";
        try
        {
            randomName = new RandomNameGenerator(Localized.RandomNameGenerator_Adjectives.Replace("，", ",").Split(',').Select(c => c.TrimStart(' ').TrimEnd(' ').Trim()), Localized.RandomNameGenerator_Nouns.Replace("，", ",").Split(',').Select(c => c.TrimStart(' ').TrimEnd(' ').Trim()), Localized.RandomNameGenerator_Contacter).Generate();

        }
        catch { randomName = "Slave"; }

        var slaveDisplayNameEntry = new Entry
        {
            AutomationId = "DraftSettings_Sessions_SlaveDisplayNameEntry",
            Placeholder = Localized.DraftSettingPage_Sessions_DisplayNamePlaceholder,
            Text = randomName
        };
        var slaveUserIdEntry = new Entry
        {
            AutomationId = "DraftSettings_Sessions_SlaveUserIdEntry",
            Placeholder = Localized.DraftSettingPage_Sessions_UserIdPlaceholder
        };
        var createPipeSwitch = new Switch
        {
            AutomationId = "DraftSettings_Sessions_CreatePipeSwitch",
            IsToggled = true
        };
        var submitCreateSlaveButton = new Button
        {
            AutomationId = "DraftSettings_Sessions_SubmitCreateSlaveButton",
            Text = Localized.DraftSettingPage_Sessions_Create,
            BackgroundColor = Color.FromArgb("#059669"),
            TextColor = Colors.White
        };
        var cancelCreateSlaveButton = new Button
        {
            Text = Localized._Cancel
        };
        var createSlaveCard = new Border
        {
            IsVisible = false,
            Padding = 12,
            Stroke = Color.FromArgb("#059669"),
            StrokeThickness = 1,
            StrokeShape = new RoundRectangle { CornerRadius = 10 },
            Content = new VerticalStackLayout
            {
                Spacing = 8,
                Children =
                {
                    new Label
                    {
                        Text = Localized.DraftSettingPage_Sessions_CreateSlave,
                        FontSize = 14,
                        FontAttributes = FontAttributes.Bold
                    },
                    slaveDisplayNameEntry,
                    slaveUserIdEntry,
                    new HorizontalStackLayout
                    {
                        Spacing = 8,
                        VerticalOptions = LayoutOptions.Center,
                        Children =
                        {
                            new Label { Text = Localized.DraftSettingPage_Sessions_CreateRpcPipe, VerticalOptions = LayoutOptions.Center },
                            createPipeSwitch
                        }
                    },
                    new HorizontalStackLayout
                    {
                        Spacing = 8,
                        Children = { submitCreateSlaveButton, cancelCreateSlaveButton }
                    }
                }
            }
        };

        var pipeInfoTitleLabel = new Label
        {
            Text = Localized.DraftSettingPage_Sessions_PipeCreatedTitle,
            FontSize = 14,
            FontAttributes = FontAttributes.Bold
        };
        var pipeInfoBodyLabel = new Label
        {
            AutomationId = "DraftSettings_Sessions_PipeInfoLabel",
            FontSize = 12,
            LineBreakMode = LineBreakMode.CharacterWrap,
            StyleId = "SelectableLabel"
        };
        var copyPipeInfoButton = new Button
        {
            AutomationId = "DraftSettings_Sessions_CopyPipeInfoButton",
            Text = Localized.DraftSettingPage_Sessions_CopyPipeInfo
        };
        var dismissPipeInfoButton = new Button
        {
            Text = Localized._OK
        };
        var pipeInfoCard = new Border
        {
            IsVisible = false,
            Padding = 12,
            Stroke = Color.FromArgb("#2563EB"),
            StrokeThickness = 1,
            StrokeShape = new RoundRectangle { CornerRadius = 10 },
            Content = new VerticalStackLayout
            {
                Spacing = 6,
                Children =
                {
                    pipeInfoTitleLabel,
                    pipeInfoBodyLabel,
                    new HorizontalStackLayout
                    {
                        Spacing = 8,
                        Children = { copyPipeInfoButton, dismissPipeInfoButton }
                    }
                }
            }
        };
        string lastPipeCopyPayload = string.Empty;

        var listLayout = new VerticalStackLayout { Spacing = 10 };
        var root = new ScrollView
        {
            Content = new VerticalStackLayout
            {
                Padding = 10,
                Spacing = 12,
                Children = { summaryCard, controlsRow, createSlaveCard, pipeInfoCard, listLayout }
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
        createSlaveButton.Clicked += (_, _) => createSlaveCard.IsVisible = !createSlaveCard.IsVisible;
        cancelCreateSlaveButton.Clicked += (_, _) => createSlaveCard.IsVisible = false;
        dismissPipeInfoButton.Clicked += (_, _) => pipeInfoCard.IsVisible = false;
        copyPipeInfoButton.Clicked += async (_, _) =>
        {
            if (string.IsNullOrEmpty(lastPipeCopyPayload)) return;
            await Clipboard.Default.SetTextAsync(lastPipeCopyPayload);
            copyPipeInfoButton.Text = Localized.DraftSettingPage_Sessions_PipeInfoCopied;
            await Task.Delay(1500);
            copyPipeInfoButton.Text = Localized.DraftSettingPage_Sessions_CopyPipeInfo;
        };
        submitCreateSlaveButton.Clicked += async (_, _) => await RunSessionActionAsync(CreateSlaveProfileAsync);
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
            if (info.Role == EditingSessionRole.Slave && info.ShadowEditEnabled)
            {
                header.Add(new Border
                {
                    Padding = new Thickness(8, 2),
                    BackgroundColor = Color.FromArgb("#7C3AED"),
                    StrokeThickness = 0,
                    StrokeShape = new RoundRectangle { CornerRadius = 6 },
                    VerticalOptions = LayoutOptions.Center,
                    Content = new Label
                    {
                        Text = Localized.DraftSettingPage_Sessions_ShadowEditBadge,
                        FontSize = 11,
                        FontAttributes = FontAttributes.Bold,
                        TextColor = Colors.White
                    }
                });
            }

            var details = new VerticalStackLayout { Spacing = 3 };
            details.Add(header);
            var idLine = string.IsNullOrWhiteSpace(info.ClientId) || string.Equals(info.ClientId, info.DisplayName, StringComparison.Ordinal)
                ? $"Session ID: {info.SessionId:D}"
                : $"Session ID: {info.SessionId:D} · Client: {info.ClientId}";
            if (info.UserId != Guid.Empty)
                idLine += $" · User ID: {info.UserId:D}";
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
                var buttons = new FlexLayout
                {
                    Wrap = Microsoft.Maui.Layouts.FlexWrap.Wrap,
                    AlignItems = Microsoft.Maui.Layouts.FlexAlignItems.Center,
                    Margin = new Thickness(0, 6, 0, 0)
                };
                if (info.Role == EditingSessionRole.Slave)
                {
                    var shadowButton = new Button
                    {
                        Text = info.ShadowEditEnabled
                            ? Localized.DraftSettingPage_Sessions_DisableShadowEdit
                            : Localized.DraftSettingPage_Sessions_EnableShadowEdit,
                        Margin = new Thickness(0, 0, 8, 6)
                    };
                    shadowButton.Clicked += async (_, _) => await RunSessionActionAsync(() => ToggleShadowEditAsync(info));
                    buttons.Add(shadowButton);

                    var syncButton = new Button
                    {
                        Text = Localized.DraftSettingPage_Sessions_SyncProfile,
                        Margin = new Thickness(0, 0, 8, 6)
                    };
                    syncButton.Clicked += async (_, _) => await RunSessionActionAsync(() => SyncSlaveProfileAsync(info));
                    buttons.Add(syncButton);

                    var createPipeBtn = new Button
                    {
                        Text = Localized.DraftPage_CreateRpcToken,
                        Margin = new Thickness(0, 0, 8, 6)
                    };
                    createPipeBtn.Clicked += async (_, _) => await RunSessionActionAsync(() => CreatePipeForSessionAsync(info));
                    buttons.Add(createPipeBtn);
                }
                if (info.HeldClipIds.Count > 0)
                {
                    var unlockButton = new Button
                    {
                        Text = Localized.DraftSettingPage_Sessions_ForceUnlock,
                        Margin = new Thickness(0, 0, 8, 6)
                    };
                    unlockButton.Clicked += async (_, _) => await RunSessionActionAsync(() => ForceUnlockAsync(info));
                    buttons.Add(unlockButton);
                }
                var terminateButton = new Button
                {
                    Text = Localized.DraftSettingPage_Sessions_Terminate,
                    BackgroundColor = Colors.IndianRed,
                    TextColor = Colors.White,
                    Margin = new Thickness(0, 0, 8, 6)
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

        void ShowPipeConnectionInfo(Guid sessionId, Guid userId, string pipeName, string token)
        {
            lastPipeCopyPayload = token;
            pipeInfoBodyLabel.Text = $"{Localized.DraftPage_CreateRpcToken_SuccessCopy} {token} {Environment.NewLine}{Localized.DraftSettingPage_Sessions_SessionID} {sessionId:D}";
            copyPipeInfoButton.Text = Localized.DraftPage_MenuBar_Edit_Copy;
            pipeInfoCard.IsVisible = true;
        }

        async Task CreateSlaveProfileAsync()
        {
            var client = parent.EditingClient ?? throw new InvalidOperationException("Editing RPC is unavailable.");
            var rawUserId = slaveUserIdEntry.Text?.Trim();
            Guid userId = Guid.Empty;
            if (!string.IsNullOrEmpty(rawUserId) && !Guid.TryParse(rawUserId, out userId))
            {
                await ShowInfoAsync(Localized.DraftSettingPage_Sessions_InvalidUserId);
                return;
            }
            var response = await client.CreateEditingSessionAsync(new CreateEditingSessionRequest
            {
                Role = EditingSessionRole.Slave,
                DisplayName = slaveDisplayNameEntry.Text?.Trim() ?? string.Empty,
                UserId = userId,
                CreatePipe = createPipeSwitch.IsToggled,
            });
            slaveDisplayNameEntry.Text = string.Empty;
            slaveUserIdEntry.Text = string.Empty;
            createSlaveCard.IsVisible = false;
            if (!string.IsNullOrEmpty(response.PipeName))
                ShowPipeConnectionInfo(response.Session.SessionId, response.Session.UserId, response.PipeName, response.Token);
        }

        async Task ToggleShadowEditAsync(EditingSessionInfo info)
        {
            var client = parent.EditingClient ?? throw new InvalidOperationException("Editing RPC is unavailable.");
            await client.AcquireShadowEditAsync(new AcquireShadowEditRequest
            {
                Enable = !info.ShadowEditEnabled,
                OnBehalfOfSessionId = info.SessionId,
            });
        }

        async Task SyncSlaveProfileAsync(EditingSessionInfo info)
        {
            var client = parent.EditingClient ?? throw new InvalidOperationException("Editing RPC is unavailable.");
            await client.SyncSlaveProfileAsync(new SyncSlaveProfileRequest
            {
                PreserveLockedClips = true,
                OnBehalfOfSessionId = info.SessionId,
            });
        }

        async Task CreatePipeForSessionAsync(EditingSessionInfo info)
        {
            var client = parent.EditingClient ?? throw new InvalidOperationException("Editing RPC is unavailable.");
            var token = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
            await client.CreateSessionPipeAsync(info.SessionId, token);
            var pipeName = RenderProtocol.AdditionalPipePrefix + token + RenderProtocol.EditingPipeSuffix;
            ShowPipeConnectionInfo(info.SessionId, info.UserId, pipeName, token);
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
}
