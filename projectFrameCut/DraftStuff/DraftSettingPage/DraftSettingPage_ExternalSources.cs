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
}
