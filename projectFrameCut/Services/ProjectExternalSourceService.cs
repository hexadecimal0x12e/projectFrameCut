#if !HEADLESS
using CommunityToolkit.Maui.Extensions;
#endif

using projectFrameCut.Render.Contracts;
using projectFrameCut.Render.PluginIsolation;
using projectFrameCut.Render.RPCProtocol;
using projectFrameCut.Editing;
using projectFrameCut.Render.RenderAPIBase.Resources;
using System.Text.Json;

namespace projectFrameCut.Services;

public static class ProjectExternalSourceService
{
    private static readonly JsonSerializerOptions ExternalSourceJsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly Dictionary<string, List<ProjectExternalSourceApproval>> Selections = new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    private static readonly SemaphoreSlim SelectionGate = new(1, 1);

    public static bool AllowRpcSources => ExternalSourceSettings.Load(MauiProgram.BasicDataPath).AllowRpcSources;
    public static bool AllowAssemblySources => ExternalSourceSettings.Load(MauiProgram.BasicDataPath).AllowAssemblySources;

    public static List<ProjectExternalSourceApproval> GetApprovals(string root)
    {
        if (!AllowAssemblySources) return [];
        lock (Selections) return Selections.GetValueOrDefault(Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)))?.Select(x => RenderRpcSerializer.Clone(x)).ToList() ?? [];
    }

    public static bool HasSelection(string root)
    {
        lock (Selections) return Selections.ContainsKey(Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)));
    }

    public static void InitializeRuntime(string? dataRoot = null)
    {
#if HEADLESS
        if (AppContext.TryGetSwitch("projectFrameCut.AndroidBuiltInWorker", out var builtIn) && builtIn)
        {
            ProjectExternalSourceRuntime.IsAllowed = static () => false;
            return;
        }
#endif
        ProjectExternalSourceRuntime.IsAllowed = () => ExternalSourceSettings.Load(dataRoot ?? MauiProgram.BasicDataPath).AllowAssemblySources;
        ProjectExternalSourceRuntime.StartWorker = StartWorkerAsync;
    }

    private static async ValueTask<IPluginIsolationSession> StartWorkerAsync(string projectRoot, ProjectExternalSourceAsset asset, CancellationToken cancellationToken)
    {
        ProjectExternalSourceRuntime.EnsureAllowed();
        var sourceRoot = ProjectExternalSourceDatabase.ResolveAssetDirectory(projectRoot, asset);
#if WINDOWS
        var stageRoot = Path.Combine(Platforms.Windows.WindowsPluginIsolationPlatform.ExternalSourceDirectory, Guid.NewGuid().ToString("N"));
        var stage = Path.Combine(stageRoot, asset.ImportId.ToString("N"));
        try
        {
            await ProjectExternalSourceDatabase.CopyAsync(sourceRoot, stage, cancellationToken);
            Platforms.Windows.WindowsPluginIsolationPlatform.PrepareExternalSourceAccess(stage);
            var context = ProjectExternalSourceRuntime.CreateContext(asset, stage,
                Path.Combine(Platforms.Windows.WindowsPluginIsolationPlatform.SessionDirectory, Guid.NewGuid().ToString("N")), Platforms.Windows.WindowsPluginIsolationPlatform.PackageFamilyName);
            var session = await new Platforms.Windows.WindowsPluginIsolationPlatform().StartAsync(context, cancellationToken);
            return new StagedSession(session, stageRoot);
        }
        catch
        {
            if (Directory.Exists(stageRoot)) Directory.Delete(stageRoot, true);
            throw;
        }
#elif MACOS || LINUX || HEADLESS
        return await new ProjectExternalSourceProcessPlatform(CliProcessLauncher.GetExecutableCandidates()).StartAsync(
            ProjectExternalSourceRuntime.CreateContext(asset, sourceRoot, Path.Combine(MauiProgram.CachePath, "external-source-sessions", Guid.NewGuid().ToString("N")), $"desktop-{Environment.ProcessId}"), cancellationToken);
#else
        throw new PlatformNotSupportedException("Project external source workers require a desktop platform.");
#endif
    }

#if !HEADLESS
    public static async Task SelectAsync(Page page, string root)
    {
        await SelectionGate.WaitAsync();
        try { await SelectCoreAsync(page, root); }
        finally { SelectionGate.Release(); }
    }

    private static async Task SelectCoreAsync(Page page, string root)
    {
        if (!AllowAssemblySources)
        {
            await ApplyAsync(root);
            return;
        }
        if (HasSelection(root)) return;
        InitializeRuntime();
        var assets = ProjectExternalSourceDatabase.Read(root).Assets;
        var selected = await ShowSelectionPopupAsync(page, assets);
        if (selected is null) return;
        Log($"Selected {selected.Count}/{assets.Count} project external sources for {root}.");
        lock (Selections) Selections[Path.TrimEndingDirectorySeparator(Path.GetFullPath(root))] = selected;
        await ApplyAsync(root);
    }

    internal static async Task<bool> SelectRemoteAsync(Page page, RemoteProjectSession session, string root, CancellationToken cancellationToken = default)
    {
        await SelectionGate.WaitAsync(cancellationToken);
        try { return await SelectRemoteCoreAsync(page, session, root, cancellationToken); }
        finally { SelectionGate.Release(); }
    }

    private static async Task<bool> SelectRemoteCoreAsync(Page page, RemoteProjectSession session, string root, CancellationToken cancellationToken)
    {
        if (session.HasExternalSourceSelection) return false;
        var response = await session.Editing.MaintainProjectAsync(new()
        {
            Operation = ProjectMaintenanceOperation.ListExternalSources
        }, cancellationToken);
        var index = JsonSerializer.Deserialize<ProjectExternalSourceIndex>(response.Json, DraftPage.DraftJSONOption) ?? new();
        var assets = index.Assets;
        if (assets.Count == 0)
        {
            session.SetExternalSourceApprovals([]);
            session.SetExternalSourceSelectionInitialized(true);
            return false;
        }
        var selected = await ShowSelectionPopupAsync(page, assets);
        if (selected is null) return false;
        var previous = session.GetExternalSourceApprovals();
        var renderRoot = session.LocalRenderRoot ?? session.ProjectRoot;
        try
        {
            session.SetExternalSourceApprovals(selected);
            session.SetExternalSourceSelectionInitialized(true);
            var catalog = await session.Client.SetProjectExternalSourcesAsync(new()
            {
                ProjectRoot = renderRoot,
                AllowedSources = selected,
            }, cancellationToken);
            foreach (var status in catalog.Sources.Where(status =>
                         selected.Any(source => source.ImportId == status.ImportId) && !status.Loaded))
                Log($"Remote project external source '{status.Name}' did not load: {(string.IsNullOrWhiteSpace(status.Error) ? "unknown error" : status.Error)}", "warning");
            Log($"Selected {selected.Count}/{assets.Count} remote project external sources for {root}.");
            return selected.Count > 0;
        }
        catch (Exception ex)
        {
            session.SetExternalSourceApprovals(previous);
            session.SetExternalSourceSelectionInitialized(false);
            if (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                try
                {
                    await session.Client.SetProjectExternalSourcesAsync(new()
                    {
                        ProjectRoot = renderRoot,
                        AllowedSources = previous,
                    }, CancellationToken.None);
                }
                catch (Exception restoreError) { Log(restoreError, "Restore remote project external source approvals"); }
            }
            throw;
        }
    }

    private static async Task<List<ProjectExternalSourceApproval>?> ShowSelectionPopupAsync(Page page, IReadOnlyList<ProjectExternalSourceAsset> assets)
    {
        if (assets.Count == 0) return [];
        var selected = new List<ProjectExternalSourceApproval>();
        var list = new VerticalStackLayout { Spacing = 8 };
        var boxes = new List<(ProjectExternalSourceAsset Asset, CheckBox Box)>();
        foreach (var asset in assets)
        {
            var box = new CheckBox { IsChecked = false, VerticalOptions = LayoutOptions.Start };
            boxes.Add((asset, box));
            var row = new Grid { ColumnSpacing = 8, ColumnDefinitions = [new ColumnDefinition { Width = GridLength.Auto }, new ColumnDefinition { Width = GridLength.Star }] };
            row.Add(box);
            var info = new VerticalStackLayout { Children = { new Label { Text = asset.Manifest.Name, FontAttributes = FontAttributes.Bold },
                new Label { Text = $"{asset.Manifest.Author} · {asset.Manifest.Version}" }, new Label { Text = asset.Manifest.Description, FontSize = 12 } } };
            row.Add(info, 1);
            list.Add(row);
        }
        var all = new Button { Text = Localized.ProjectExternalSource_SelectAll };
        all.Clicked += (_, _) => { foreach (var item in boxes) item.Box.IsChecked = true; };
        var load = new Button { Text = Localized.ProjectExternalSource_LoadSelected };
        var skip = new Button { Text = Localized.ProjectExternalSource_SkipAll };
        var content = new Grid
        {
            RowSpacing = 12,
            RowDefinitions = [new RowDefinition { Height = GridLength.Auto }, new RowDefinition { Height = GridLength.Star }, new RowDefinition { Height = GridLength.Auto }]
        };
        content.Add(new VerticalStackLayout
        {
            Children =
            {
                new Label { Text = Localized.ProjectExternalSource_SelectTitle, FontSize = 20, FontAttributes = FontAttributes.Bold },
                new Label { Text = Localized.ProjectExternalSource_LoadWarn, FontSize = 25, FontAttributes = FontAttributes.Bold, TextColor = Colors.Yellow }
            }
        }, 0, 0);
        content.Add(new ScrollView { Content = list }, 0, 1);
        var buttons = new Grid { ColumnSpacing = 8, ColumnDefinitions =
            [new ColumnDefinition { Width = GridLength.Star }, new ColumnDefinition { Width = GridLength.Star }, new ColumnDefinition { Width = GridLength.Star }] };
        buttons.Add(all, 0);
        buttons.Add(load, 1);
        buttons.Add(skip, 2);
        content.Add(buttons, 0, 2);

        // ShowAPopup 的遮罩模式只等待显示动画，需要另行等待选择。
        var choice = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        load.Clicked += (_, _) => choice.TrySetResult(true);
        skip.Clicked += (_, _) => choice.TrySetResult(false);
        void NavigatingFrom(object? sender, NavigatingFromEventArgs e)
        {
            if (!e.IsDestinationPageACommunityToolkitPopupPage()) choice.TrySetCanceled();
        }
        page.NavigatingFrom += NavigatingFrom;
        var draft = page as DraftPage;
        var closable = draft?.IsPopupClosableByTapBackground ?? true;
        draft?.IsPopupClosableByTapBackground = false;
        Task? showing = null;
        try
        {
            showing = page switch
            {
                DraftPage d => d.ShowAPopup(content, mode: "dialog", disableScrollWrapping: true),
                RenderPage r => r.ShowAPopup(content),
                _ => throw new NotSupportedException("This page does not provide ShowAPopup.")
            };
            await Task.WhenAny(showing, choice.Task);
            if (showing.IsCompleted) await showing;
            if (await choice.Task)
                selected.AddRange(boxes.Where(x => x.Box.IsChecked).Select(x => new ProjectExternalSourceApproval { ImportId = x.Asset.ImportId, ManifestSha256 = x.Asset.ManifestSha256 }));
            all.IsEnabled = load.IsEnabled = skip.IsEnabled = false;
            return selected;
        }
        catch (OperationCanceledException) when (choice.Task.IsCanceled) { return null; }
        finally
        {
            page.NavigatingFrom -= NavigatingFrom;
            try
            {
                if (draft is not null) await draft.HidePopup(true);
                else if (page is RenderPage render) await render.HidePopup();
                if (showing is not null) await showing;
            }
            finally
            {
                if (draft is not null) draft.IsPopupClosableByTapBackground = closable;
            }
        }
    }

#endif

    public static async Task ApplyAsync(string root)
    {
        InitializeRuntime();
        await ProjectExternalSourceRuntime.SetAsync(new() { ProjectRoot = root, AllowedSources = GetApprovals(root) });
#if !HEADLESS
        if (RenderRpcBootstrap.TryGetClient(out var client) && client is not null)
            await client.SetProjectExternalSourcesAsync(new() { ProjectRoot = root, AllowedSources = GetApprovals(root) });
#endif
    }

    public static async Task SetLoadedAsync(string root, Guid importId, bool loaded, string? manifestHash = null)
    {
        if (loaded) ExternalSourceSettings.EnsureAssemblySourcesAllowed(MauiProgram.BasicDataPath);
        if (loaded && manifestHash is null)
            manifestHash = ProjectExternalSourceDatabase.Read(root).Assets.Single(x => x.ImportId == importId).ManifestSha256;
        var previous = GetApprovals(root);
        var selected = previous.Where(x => x.ImportId != importId).ToList();
        if (loaded) selected.Add(new() { ImportId = importId, ManifestSha256 = manifestHash! });
        lock (Selections) Selections[Path.TrimEndingDirectorySeparator(Path.GetFullPath(root))] = selected;
        try { await ApplyAsync(root); }
        catch
        {
            lock (Selections) Selections[Path.TrimEndingDirectorySeparator(Path.GetFullPath(root))] = previous;
            try { await ApplyAsync(root); }
            catch (Exception ex) { Log(ex, "Restore external source loading selection."); }
            throw;
        }
        Log($"Project external source {importId}: {(loaded ? "load" : "unload")}.");
    }

#if !HEADLESS
    public static async Task RemoveAsync(DraftPage page, Guid importId, bool save = true)
    {
        if (page.IsReadonly) throw new InvalidOperationException("Project is read-only.");
        var previous = GetApprovals(page.WorkingPath);
        await SetLoadedAsync(page.WorkingPath, importId, false);
        try
        {
            var editing = page.EditingClient ?? throw new InvalidOperationException("Editing RPC is unavailable.");
            await editing.MaintainProjectAsync(new()
            { Operation = projectFrameCut.Editing.ProjectMaintenanceOperation.RemoveExternalSource, Id = importId });
        }
        catch
        {
            lock (Selections) Selections[Path.TrimEndingDirectorySeparator(Path.GetFullPath(page.WorkingPath))] = previous;
            try { await ApplyAsync(page.WorkingPath); }
            catch (Exception ex) { Log(ex, "Restore external source after removal failure."); }
            throw;
        }
        await ApplyAsync(page.WorkingPath);
        if (save) await page.Save(true);
    }

    public static async Task ManageRpcClientAsync(Guid clientId, ExternalVideoSourceClientAction action)
    {
        if (action == ExternalVideoSourceClientAction.Load) ExternalSourceSettings.EnsureRpcSourcesAllowed(MauiProgram.BasicDataPath);
        await RenderRpcBootstrap.Client.ManageExternalVideoSourceClientAsync(new() { ClientId = clientId, Action = action });
    }

    public static async Task AddAsync(DraftPage page)
    {
        if (page.IsReadonly) return;
        if (!page.IsRemoteProject) ExternalSourceSettings.EnsureAssemblySourcesAllowed(MauiProgram.BasicDataPath);
        var directory = await FileSystemService.PickFolderAsync();
        if (string.IsNullOrWhiteSpace(directory)) return;
        await AddAsync(page, directory, page.IsRemoteProject ? true : null);
    }

    public static async Task AddAsync(DraftPage page, string directory, bool? copyToProject = null)
    {
        if (page.IsReadonly) throw new InvalidOperationException("Project is read-only.");
        if (File.Exists(directory))
        {
            if (!string.Equals(Path.GetFileName(directory), ProjectExternalSourceDatabase.ManifestFileName, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Drop an external source folder or '{ProjectExternalSourceDatabase.ManifestFileName}'.");
            directory = Path.GetDirectoryName(directory)!;
        }
        if (page.IsRemoteProject)
        {
            await ImportRemoteDirectoryAsync(page, directory);
            return;
        }
        ExternalSourceSettings.EnsureAssemblySourcesAllowed(MauiProgram.BasicDataPath);
        copyToProject ??= await Asset.AssetImportUi.PickImportModeAsync(page);
        if (copyToProject is null) return;
        var validated = await ProjectExternalSourceDatabase.ValidateAsync(directory);
        var duplicate = ProjectExternalSourceDatabase.Read(page.WorkingPath).Assets.FirstOrDefault(x => x.Manifest.Id == validated.Manifest.Id);
        Guid? replace = null;
        if (duplicate is not null)
        {
            var choice = await UIServices.DisplayActionSheetAsync(page, Localized.ProjectExternalSource_Duplicate, Localized._Cancel, null,
                Localized.DraftPage_DuplicatedAsset_Relpace, Localized.DraftPage_DuplicatedAsset_Skip, Localized.DraftPage_DuplicatedAsset_Together);
            if (choice is null || choice == Localized._Cancel || choice == Localized.DraftPage_DuplicatedAsset_Skip) return;
            if (choice == Localized.DraftPage_DuplicatedAsset_Relpace) replace = duplicate.ImportId;
        }
        await ImportAsync(page, directory, replace, copyToProject: copyToProject.Value);
        await page.Save(true);
    }

    /// <summary>Downloads an Assembly source from a resource library and imports it into the project.</summary>
    public static async Task<ProjectExternalSourceAsset?> ImportLibrarySourceAsync(DraftPage page, ProjectResourceClient client,
        string scope, ProjectResourceRecord record, bool loaded = false, CancellationToken cancellationToken = default)
    {
        if (page.IsReadonly) throw new InvalidOperationException("Project is read-only.");
        var packageBytes = await client.DownloadPackageAsync(scope, record.Id, record.ContentHash, cancellationToken);
        return await ImportLibraryPackageAsync(page, packageBytes, loaded, cancellationToken);
    }

    private static async Task<ProjectExternalSourceAsset?> ImportLibraryPackageAsync(DraftPage page, byte[] packageBytes,
        bool loaded, CancellationToken cancellationToken)
    {
        var package = ProjectResourceClient.ReadPackage(packageBytes);
        if (package.Manifest.Kind != ProjectResourceKinds.AssemblySource
            || !package.Files.TryGetValue(ProjectExternalSourceDatabase.ManifestFileName, out _))
            throw new InvalidDataException("The resource is not a valid Assembly source package.");
        if (page.IsRemoteProject)
            return await ImportRemotePackageAsync(page, packageBytes, loaded, cancellationToken);
        var root = Path.Combine(MauiProgram.CachePath, "ExternalSourceLibrary", Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(root);
            foreach (var (relative, content) in package.Files)
            {
                var path = relative.Replace('\\', '/');
                if (path.StartsWith('/') || path.Split('/').Any(x => x is "" or "." or ".."))
                    throw new InvalidDataException($"资源包包含无效路径：{relative}");
                var full = Path.GetFullPath(Path.Combine(root, path.Replace('/', Path.DirectorySeparatorChar)));
                var prefix = Path.TrimEndingDirectorySeparator(root) + Path.DirectorySeparatorChar;
                if (!full.StartsWith(prefix, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                    throw new InvalidDataException($"资源包包含无效路径：{relative}");
                Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                await File.WriteAllBytesAsync(full, content, cancellationToken);
            }
            var validated = await ProjectExternalSourceDatabase.ValidateAsync(root, cancellationToken: cancellationToken);
            if (ProjectExternalSourceDatabase.Read(page.WorkingPath).Assets.Any(x => x.Manifest.Id == validated.Manifest.Id))
                throw new InvalidOperationException(Localized.ProjectExternalSource_Duplicate);
            var asset = await ImportAsync(page, root, loaded: loaded, cancellationToken: cancellationToken);
            await page.Save(true);
            return asset;
        }
        finally
        {
            try { if (Directory.Exists(root)) Directory.Delete(root, true); }
            catch (Exception ex) { Log(ex, $"Clean library assembly source staging directory {root}."); }
        }
    }

    public static async Task<ProjectExternalSourceAsset?> ImportRemotePackageAsync(
        DraftPage page, byte[] packageBytes, bool loaded = true, CancellationToken cancellationToken = default)
    {
        if (!page.IsRemoteProject) throw new InvalidOperationException("A remote project is required.");
        if (page.IsReadonly) throw new InvalidOperationException("Project is read-only.");
        var package = ProjectResourceClient.ReadPackage(packageBytes);
        if (package.Manifest.Kind != ProjectResourceKinds.AssemblySource
            || !package.Files.TryGetValue(ProjectExternalSourceDatabase.ManifestFileName, out var manifestBytes))
            throw new InvalidDataException("The resource is not a valid Assembly source package.");
        var manifest = JsonSerializer.Deserialize<ProjectExternalSourceManifest>(manifestBytes, ExternalSourceJsonOptions)
            ?? throw new InvalidDataException("The Assembly source manifest is empty.");
        var render = page.RenderClient ?? throw new InvalidOperationException("The remote rendering service is unavailable.");
        var editing = page.EditingClient ?? throw new InvalidOperationException("The remote editing service is unavailable.");

        var indexResponse = await editing.MaintainProjectAsync(new()
        {
            Operation = ProjectMaintenanceOperation.ListExternalSources
        }, cancellationToken);
        var index = JsonSerializer.Deserialize<ProjectExternalSourceIndex>(indexResponse.Json, DraftPage.DraftJSONOption);
        if (index?.Assets.Any(x => x.Manifest.Id == manifest.Id) == true)
            throw new InvalidOperationException(Localized.ProjectExternalSource_Duplicate);
        if (loaded && !await page.DisplayAlertAsync(Localized._Warn,
                $"{manifest.Name} · {manifest.Author} · {manifest.Version}\n\n{Localized.ProjectExternalSource_LoadWarn}",
                Localized._OK, Localized._Cancel))
            return null;

        var current = await render.ListProjectExternalSourcesAsync(new() { ProjectRoot = page.WorkingPath }, cancellationToken);
        var approvals = current.Sources.Where(x => x.Loaded)
            .Select(x => new ProjectExternalSourceApproval { ImportId = x.ImportId, ManifestSha256 = x.ManifestSha256 }).ToList();
        ProjectExternalSourceAsset? imported = null;
        using (var stream = new MemoryStream(packageBytes, writable: false))
        {
            await editing.ApplyUploadedProjectFileAsync(stream, "external-source.pjfcr", async (uploadId, ct) =>
            {
                var importResponse = await editing.MaintainProjectAsync(new()
                {
                    Operation = ProjectMaintenanceOperation.ImportExternalSource,
                    Id = uploadId
                }, ct).ConfigureAwait(false);
                imported = JsonSerializer.Deserialize<ProjectExternalSourceAsset>(importResponse.Json, DraftPage.DraftJSONOption)
                    ?? throw new InvalidDataException("The server returned an empty Assembly source.");
            }, cancellationToken);
        }

        var asset = imported ?? throw new InvalidDataException("The server did not import the Assembly source.");
        if (!loaded) return asset;
        try
        {
            var selection = approvals.Append(new ProjectExternalSourceApproval
            {
                ImportId = asset.ImportId,
                ManifestSha256 = asset.ManifestSha256,
            }).ToList();
            var catalog = await render.SetProjectExternalSourcesAsync(new()
            {
                ProjectRoot = page.WorkingPath,
                AllowedSources = selection
            }, cancellationToken);
            var status = catalog.Sources.SingleOrDefault(x => x.ImportId == asset.ImportId);
            if (status?.Loaded != true)
                throw new InvalidOperationException(string.IsNullOrWhiteSpace(status?.Error)
                    ? "The server refused or could not isolate this Assembly source. Check its external-source security setting and isolation-engine availability."
                    : status.Error);
            page.SetRemoteExternalSourceApprovals(selection);
            return asset;
        }
        catch (Exception ex)
        {
            try
            {
                await render.SetProjectExternalSourcesAsync(new() { ProjectRoot = page.WorkingPath, AllowedSources = approvals });
            }
            catch (Exception restoreError) { Log(restoreError, "Restore remote Assembly source approvals", page); }
            try
            {
                await editing.MaintainProjectAsync(new()
                {
                    Operation = ProjectMaintenanceOperation.RemoveExternalSource,
                    Id = asset.ImportId
                });
            }
            catch (Exception cleanupError) { Log(cleanupError, "Remove failed remote Assembly source import", page); }
            throw new InvalidOperationException($"The server could not load Assembly source '{manifest.Name}': {ex.Message}", ex);
        }
    }

    private static async Task ImportRemoteDirectoryAsync(DraftPage page, string directory)
    {
        var (package, manifest) = await BuildExternalSourcePackageAsync(directory);
        await ImportRemotePackageAsync(page, package);
    }

    private static async Task<(byte[] Package, ProjectExternalSourceManifest Manifest)> BuildExternalSourcePackageAsync(
        string directory, CancellationToken cancellationToken = default)
    {
        var (manifest, _) = await ProjectExternalSourceDatabase.ValidateAsync(directory, cancellationToken: cancellationToken);
        var files = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var path in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
            files.Add(Path.GetRelativePath(directory, path).Replace('\\', '/'),
                await File.ReadAllBytesAsync(path, cancellationToken));
        return (ProjectResourceClient.BuildPackage(ProjectResourceKinds.AssemblySource, 1,
            manifest.Name, manifest.Description ?? string.Empty, files), manifest);
    }

    public static async Task<ProjectExternalSourceAsset> ImportAsync(DraftPage page, string directory, Guid? replace = null,
        bool loaded = true, CancellationToken cancellationToken = default, bool copyToProject = true)
    {
        if (page.IsReadonly) throw new InvalidOperationException("Project is read-only.");
        if (page.IsRemoteProject)
        {
            if (replace.HasValue) throw new NotSupportedException("Replacing an Assembly source in a remote project is not supported.");
            if (File.Exists(directory)) directory = Path.GetDirectoryName(directory)!;
            var (package, manifest) = await BuildExternalSourcePackageAsync(directory, cancellationToken);
            return await ImportRemotePackageAsync(page, package, cancellationToken: cancellationToken)
                ?? throw new OperationCanceledException("Assembly source authorization was declined.");
        }
        ExternalSourceSettings.EnsureAssemblySourcesAllowed(MauiProgram.BasicDataPath);
        if (File.Exists(directory))
        {
            if (!string.Equals(Path.GetFileName(directory), ProjectExternalSourceDatabase.ManifestFileName, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Expected an external source folder or '{ProjectExternalSourceDatabase.ManifestFileName}'.");
            directory = Path.GetDirectoryName(directory)!;
        }
        await ProjectExternalSourceDatabase.ValidateAsync(directory, cancellationToken: cancellationToken);
        var previous = GetApprovals(page.WorkingPath);
        if (replace.HasValue)
        {
            lock (Selections) Selections[Path.TrimEndingDirectorySeparator(Path.GetFullPath(page.WorkingPath))] = GetApprovals(page.WorkingPath).Where(x => x.ImportId != replace.Value).ToList();
            await ApplyAsync(page.WorkingPath);
        }
        ProjectExternalSourceAsset asset;
        try { asset = await ProjectExternalSourceDatabase.ImportAsync(page.WorkingPath, directory, replace, cancellationToken, copyToProject); }
        catch
        {
            lock (Selections) Selections[Path.TrimEndingDirectorySeparator(Path.GetFullPath(page.WorkingPath))] = previous;
            await ApplyAsync(page.WorkingPath);
            throw;
        }
        lock (Selections)
        {
            var approved = GetApprovals(page.WorkingPath).Where(x => x.ImportId != asset.ImportId).ToList();
            if (loaded) approved.Add(new() { ImportId = asset.ImportId, ManifestSha256 = asset.ManifestSha256 });
            Selections[Path.TrimEndingDirectorySeparator(Path.GetFullPath(page.WorkingPath))] = approved;
        }
        await ApplyAsync(page.WorkingPath);
        Log($"Imported project external source {asset.ImportId}, loaded={loaded}.");
        return asset;
    }

#endif

    public static async Task CloseAsync(string root)
    {
        lock (Selections) Selections.Remove(Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)));
        await ProjectExternalSourceRuntime.CloseAsync().ConfigureAwait(false);
    }

    private sealed class StagedSession(IPluginIsolationSession session, string root) : IPluginIsolationSession
    {
        public string PluginId => session.PluginId;
        public IIsolationControlChannel Control => session.Control;
        public IIsolationPayloadExchange Payloads => session.Payloads;
        public IIsolationResourceBroker Resources => session.Resources;
        public IsolationChannelCapabilities Capabilities => session.Capabilities;
        public IsolationPayloadKind PreferredPayloadKind => session.PreferredPayloadKind;
        public ValueTask<TResponse> InvokeAsync<TRequest, TResponse>(RenderOperation operation, TRequest request, CancellationToken cancellationToken = default) => session.InvokeAsync<TRequest, TResponse>(operation, request, cancellationToken);
        public ValueTask TerminateAsync(string reason) => session.TerminateAsync(reason);
        public async ValueTask DisposeAsync()
        {
            try { await session.DisposeAsync().ConfigureAwait(false); }
            finally
            {
                try { if (Directory.Exists(root)) Directory.Delete(root, true); }
                catch (Exception ex) { Log(ex, "Clean external source runtime directory."); }
            }
        }
    }
}
