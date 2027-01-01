using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using projectFrameCut.Editing;
using projectFrameCut.Render.Plugin;
using projectFrameCut.Render.RenderAPIBase.Resources;
using projectFrameCut.Services;

namespace projectFrameCut.ViewModels;

public sealed class ProjectResourceLibraryViewModel
{
    private readonly Func<CancellationToken, Task<ProjectResourceClient>>? _clientFactory;
    private ProjectResourceClient? _client;

    public ProjectResourceLibraryViewModel(
        ProjectResourceLibraryInfo info,
        ProjectResourceClient? client = null,
        Func<CancellationToken, Task<ProjectResourceClient>>? clientFactory = null)
    {
        Info = info;
        _client = client;
        _clientFactory = clientFactory;
    }

    public ProjectResourceLibraryInfo Info { get; }
    public string Scope => Info.Scope;
    public bool IsProjectTarget { get; init; }
    public bool ForceReadOnly { get; init; }
    public string? CustomReadOnlyReason { get; init; }
    public bool CanLinkToProject { get; init; }
    public string SourceTag { get; init; } = "";
    public string? CustomDisplayName { get; init; }
    public ProjectResourceClient? Client => _client;
    public bool EffectiveCanWrite => !ForceReadOnly && Info.CanWrite;
    public string EffectiveReadOnlyReason => EffectiveCanWrite
        ? ""
        : (!string.IsNullOrWhiteSpace(CustomReadOnlyReason) ? CustomReadOnlyReason : Info.ReadOnlyReason);
    public string DisplayName => !string.IsNullOrWhiteSpace(CustomDisplayName)
        ? CustomDisplayName
        : (Info.Scope == "project" && !string.IsNullOrWhiteSpace(Info.ProjectName)
            ? Localized.ResourcesPage_Library_Project(Info.ProjectName)
            : Localized.ResourcesPage_Library_Global);

    public async Task<ProjectResourceClient> EnsureClientAsync(ProjectResourceClient fallback, CancellationToken ct = default)
    {
        if (_client is not null) return _client;
        if (_clientFactory is null) return fallback;
        var created = await _clientFactory(ct);
        _client = created;
        try
        {
            var libraries = await created.ListLibrariesAsync(ct);
            if (libraries.FirstOrDefault(item => string.Equals(item.Scope, Scope, StringComparison.OrdinalIgnoreCase)) is { } remoteInfo)
            {
                Info.Revision = remoteInfo.Revision;
                Info.Name = remoteInfo.Name;
            }
        }
        catch
        {
            // Keep the created client; query will surface any protocol/network error cleanly.
        }
        return created;
    }

    public override string ToString() => DisplayName;
}

internal sealed record EmbeddedResourceSourcesConfig(
    ProjectResourceClient ProjectClient,
    bool IsProjectReadOnly,
    bool IsRemoteProject,
    bool CanReferenceLocalAssets,
    Guid? RemoteServerId,
    Guid? RemoteCacheServerId,
    string? RemoteServerName,
    ProjectResourceClient? LocalGlobalClient,
    IReadOnlyList<RemoteSource> RemoteSources,
    Func<RemoteSource, CancellationToken, Task<(ProjectResourceClient Client, IAsyncDisposable Owner)>> ConnectRemoteAsync);

public sealed class ProjectResourceFolderViewModel : INotifyPropertyChanged
{
    private int count;
    public string Kind { get; init; } = "";
    public string DisplayName { get; init; } = "";
    public string Icon { get; init; } = "";
    public string Description { get; init; } = "";
    public bool IsCustom { get; init; }
    public string SourceBadge { get; init; } = "";
    public int Count
    {
        get => count;
        set
        {
            if (count == value) return;
            count = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(CountDisplay));
        }
    }
    public string CountDisplay => Localized.ResourcesPage_CountDisplay(Count);
    public override string ToString() => DisplayName;

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new(name));
}

public sealed class ProjectResourceItemViewModel : INotifyPropertyChanged
{
    private ImageSource? preview;
    public ProjectResourceRecord Record { get; }
    public ProjectResourceItemViewModel(ProjectResourceRecord record) => Record = record;
    public Guid Id => Record.Id;
    public string Name => Record.Name;
    public string Description => string.IsNullOrWhiteSpace(Record.Description) ? KindName : Record.Description;
    public string Kind => Record.Kind;
    public string KindName => ProjectResourceKindDisplay.DisplayName(Record.Kind);
    public string Icon => ProjectResourceKindDisplay.Icon(Record.Kind);
    public string ActionHint => ProjectResourceKindDisplay.ActionHint(Record.Kind);
    public bool CanOpen => ProjectResourceKindDisplay.CanOpen(Record.Kind);
    public string SizeDisplay => Record.Size switch
    {
        < 1024 => $"{Record.Size} B",
        < 1024 * 1024 => $"{Record.Size / 1024d:f1} KB",
        _ => $"{Record.Size / 1024d / 1024d:f1} MB"
    };
    public string ModifiedDisplay => Record.ModifiedAtUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
    public string ContentHash => Record.ContentHash[..Math.Min(12, Record.ContentHash.Length)];
    public ImageSource? Preview
    {
        get => preview;
        set { preview = value; OnPropertyChanged(); }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new(name));
}

public static class ProjectResourceKindDisplay
{
    public static (string Kind, string Name)[] Names =>
    [
        (ProjectResourceKinds.Template, Localized.ResourcesPage_Kind_Template),
        (ProjectResourceKinds.VectorComposition, Localized.ResourcesPage_Kind_VectorComposition),
        (ProjectResourceKinds.EffectGroup, Localized.ResourcesPage_Kind_EffectGroup),
        (ProjectResourceKinds.TextStyle, Localized.ResourcesPage_Kind_TextStyle),
        (ProjectResourceKinds.AssemblySource, Localized.ResourcesPage_Kind_AssemblySource)
    ];

    public static bool IsKnownKind(string kind) =>
        ProjectResourceKinds.IsBuiltIn(kind) || ProjectResourceKindRegistry.Shared.TryGet(kind, out _);

    public static bool CanOpen(string kind)
    {
        if (string.Equals(kind, ProjectResourceKinds.AssemblySource, StringComparison.OrdinalIgnoreCase)) return false;
        if (ProjectResourceKinds.IsBuiltIn(kind)) return true;
        return ProjectResourceKindRegistry.Shared.TryGet(kind, out var descriptor) && descriptor?.SupportsOpen == true;
    }

    public static string DisplayName(string kind)
    {
        var builtIn = Names.FirstOrDefault(item => string.Equals(item.Kind, kind, StringComparison.OrdinalIgnoreCase)).Name;
        if (builtIn is not null) return builtIn;
        if (ProjectResourceKindRegistry.Shared.TryGet(kind, out var descriptor) && descriptor is not null)
        {
            return string.IsNullOrWhiteSpace(descriptor.DisplayNameKey)
                ? (string.IsNullOrWhiteSpace(descriptor.DisplayName) ? descriptor.Kind : descriptor.DisplayName)
                : PluginManager.GetLocalizationItem(descriptor.DisplayNameKey,
                    string.IsNullOrWhiteSpace(descriptor.DisplayName) ? descriptor.Kind : descriptor.DisplayName);
        }
        return Localized.ResourcesPage_Kind_Unknown;
    }

    public static string Icon(string kind) => kind switch
    {
        ProjectResourceKinds.Template => "▤",
        ProjectResourceKinds.VectorComposition => "◆",
        ProjectResourceKinds.EffectGroup => "ƒ",
        ProjectResourceKinds.TextStyle => "T",
        ProjectResourceKinds.AssemblySource => "⚙",
        _ => ProjectResourceKindRegistry.Shared.TryGet(kind, out var descriptor) && descriptor is not null
            ? (string.IsNullOrWhiteSpace(descriptor.Icon) ? "□" : descriptor.Icon)
            : "?"
    };

    public static string Description(string kind)
    {
        switch (kind)
        {
            case ProjectResourceKinds.Template: return Localized.ResourcesPage_Desc_Template;
            case ProjectResourceKinds.VectorComposition: return Localized.ResourcesPage_Desc_VectorComposition;
            case ProjectResourceKinds.EffectGroup: return Localized.ResourcesPage_Desc_EffectGroup;
            case ProjectResourceKinds.TextStyle: return Localized.ResourcesPage_Desc_TextStyle;
            case ProjectResourceKinds.AssemblySource: return Localized.ResourcesPage_Desc_AssemblySource;
        }
        if (ProjectResourceKindRegistry.Shared.TryGet(kind, out var descriptor) && descriptor is not null)
        {
            return string.IsNullOrWhiteSpace(descriptor.DescriptionKey)
                ? descriptor.Description
                : PluginManager.GetLocalizationItem(descriptor.DescriptionKey, descriptor.Description);
        }
        return Localized.ResourcesPage_Desc_Unknown;
    }

    public static string ActionHint(string kind) =>
        CanOpen(kind) ? Localized.ResourcesPage_Action_Open : string.Empty;
}

public sealed class ProjectResourceBrowserViewModel : INotifyPropertyChanged, IAsyncDisposable
{
    public const string UnknownKindsFilter = "__unknown__";

    private readonly ProjectResourceClient client;
    private readonly List<IAsyncDisposable> ownedDisposables = [];
    private ProjectResourceLibraryViewModel? selectedLibrary;
    private ProjectResourceLibraryViewModel? projectLibrary;
    private ProjectResourceFolderViewModel? currentFolder;
    private ProjectResourceItemViewModel? selectedResource;
    private bool busy;
    private bool tileView = true;
    private string status = Localized.ResourcesPage_Status_Loading;
    private string searchText = "";

    public ObservableCollection<ProjectResourceLibraryViewModel> Libraries { get; } = [];
    public ObservableCollection<ProjectResourceFolderViewModel> Folders { get; } = [];
    public ObservableCollection<ProjectResourceItemViewModel> Items { get; } = [];
    public bool IsEmbedded { get; }
    public ProjectResourceLibraryViewModel? ProjectLibrary => projectLibrary;

    public ProjectResourceBrowserViewModel(ProjectResourceClient client, bool isEmbedded = false)
    {
        this.client = client;
        IsEmbedded = isEmbedded;
        RebuildFolders();
    }

    public void RebuildFolders(bool includeUnknown = false, int unknownCount = 0)
    {
        var previousKind = currentFolder?.Kind;
        Folders.Clear();
        Folders.Add(new()
        {
            Kind = "",
            DisplayName = Localized.ResourcesPage_AllResources,
            Icon = "◈",
            Description = Localized.ResourcesPage_AllResources_Desc
        });
        foreach (var (kind, name) in ProjectResourceKindDisplay.Names)
        {
            Folders.Add(new()
            {
                Kind = kind,
                DisplayName = name,
                Icon = ProjectResourceKindDisplay.Icon(kind),
                Description = ProjectResourceKindDisplay.Description(kind)
            });
        }
        foreach (var descriptor in ProjectResourceKindRegistry.Shared.GetAll())
        {
            var ownerId = ProjectResourceKindRegistry.Shared.GetOwnerPluginId(descriptor.Kind) ?? "";
            var sourceBadge = !string.IsNullOrEmpty(ownerId)
                && PluginManager.LoadedPlugins.TryGetValue(ownerId, out var plugin)
                && !string.IsNullOrWhiteSpace(plugin.Name)
                    ? plugin.Name
                    : (string.IsNullOrEmpty(ownerId) ? Localized.ResourcesPage_Kind_Plugin : ownerId);
            Folders.Add(new()
            {
                Kind = descriptor.Kind,
                DisplayName = ProjectResourceKindDisplay.DisplayName(descriptor.Kind),
                Icon = ProjectResourceKindDisplay.Icon(descriptor.Kind),
                Description = ProjectResourceKindDisplay.Description(descriptor.Kind),
                IsCustom = true,
                SourceBadge = sourceBadge
            });
        }
        if (includeUnknown || unknownCount > 0)
        {
            Folders.Add(new()
            {
                Kind = UnknownKindsFilter,
                DisplayName = Localized.ResourcesPage_Kind_Unknown,
                Icon = "?",
                Description = Localized.ResourcesPage_Desc_Unknown,
                IsCustom = true,
                SourceBadge = Localized._Unknown,
                Count = unknownCount
            });
        }
        if (previousKind is not null)
        {
            currentFolder = Folders.FirstOrDefault(item => string.Equals(item.Kind, previousKind, StringComparison.OrdinalIgnoreCase));
        }
    }

    public int SortIndex { get; set; }
    public bool IsBusy
    {
        get => busy;
        set
        {
            if (busy == value) return;
            busy = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(CanWrite));
            OnPropertyChanged(nameof(CanModifySelectedResource));
            OnPropertyChanged(nameof(CanAddSelectedToProject));
        }
    }
    public string Status { get => status; set { status = value; OnPropertyChanged(); } }
    public string SearchText { get => searchText; set { searchText = value ?? ""; OnPropertyChanged(); } }
    public ProjectResourceLibraryViewModel? SelectedLibrary
    {
        get => selectedLibrary;
        set
        {
            if (selectedLibrary == value) return;
            selectedLibrary = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(CanWrite));
            OnPropertyChanged(nameof(CanModifySelectedResource));
            OnPropertyChanged(nameof(WriteHint));
            OnPropertyChanged(nameof(ShowAddToProjectAction));
            OnPropertyChanged(nameof(CanAddSelectedToProject));
        }
    }
    public ProjectResourceFolderViewModel? CurrentFolder => currentFolder;
    public bool IsRootLevel => currentFolder is null;
    public bool IsFolderLevel => currentFolder is not null;
    public bool IsTileView
    {
        get => tileView;
        set
        {
            if (tileView == value) return;
            tileView = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsDetailView));
        }
    }
    public bool IsDetailView => !tileView;
    public ProjectResourceItemViewModel? SelectedResource
    {
        get => selectedResource;
        set
        {
            if (ReferenceEquals(selectedResource, value)) return;
            selectedResource = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasSelection));
            OnPropertyChanged(nameof(CanOpenSelectedResource));
            OnPropertyChanged(nameof(CanModifySelectedResource));
            OnPropertyChanged(nameof(CanAddSelectedToProject));
        }
    }
    public bool HasSelection => selectedResource is not null;
    public bool CanOpenSelectedResource => selectedResource?.CanOpen == true;
    public bool CanWrite => SelectedLibrary?.EffectiveCanWrite == true && !IsBusy;
    public bool CanModifySelectedResource => HasSelection && CanWrite;
    public bool ShowAddToProjectAction => IsEmbedded && SelectedLibrary is { IsProjectTarget: false };
    public bool CanAddSelectedToProject => ShowAddToProjectAction && HasSelection && ProjectLibrary?.EffectiveCanWrite == true && !IsBusy;
    public string WriteHint => SelectedLibrary is null ? "" : SelectedLibrary.EffectiveReadOnlyReason;
    public string Revision => SelectedLibrary?.Info.Revision.ToString() ?? "";

    public Task<ProjectResourceClient> GetClientAsync(ProjectResourceLibraryViewModel library, CancellationToken ct = default)
        => library.EnsureClientAsync(client, ct);

    public async Task InitializeAsync()
    {
        IsBusy = true;
        try
        {
            var kind = currentFolder?.Kind;
            RebuildFolders();
            var libraries = await client.ListLibrariesAsync();
            Libraries.Clear();
            foreach (var library in libraries)
            {
                Libraries.Add(new(library, client)
                {
                    IsProjectTarget = string.Equals(library.Scope, "project", StringComparison.OrdinalIgnoreCase),
                    SourceTag = library.Scope
                });
            }
            projectLibrary = Libraries.FirstOrDefault(item => item.IsProjectTarget);
            SelectedLibrary = projectLibrary ?? Libraries.FirstOrDefault();
            currentFolder = kind is null ? null : Folders.FirstOrDefault(item => item.Kind == kind);
            SelectedResource = null;
            NotifyNavigationChanged();
        }
        finally { IsBusy = false; }
    }

    internal async Task InitializeEmbeddedAsync(EmbeddedResourceSourcesConfig config, CancellationToken ct = default)
    {
        IsBusy = true;
        try
        {
            var previousTag = SelectedLibrary?.SourceTag;
            var kind = currentFolder?.Kind;
            RebuildFolders();

            var existingByTag = Libraries.ToDictionary(item => item.SourceTag, StringComparer.Ordinal);
            var primaryLibraries = await config.ProjectClient.ListLibrariesAsync(ct);

            Libraries.Clear();
            projectLibrary = null;

            var projectInfo = primaryLibraries.FirstOrDefault(item => string.Equals(item.Scope, "project", StringComparison.OrdinalIgnoreCase));
            if (projectInfo is not null)
            {
                projectLibrary = new(projectInfo, config.ProjectClient)
                {
                    IsProjectTarget = true,
                    ForceReadOnly = config.IsProjectReadOnly,
                    SourceTag = "project"
                };
                Libraries.Add(projectLibrary);
            }

            var sameServerGlobal = primaryLibraries.FirstOrDefault(item => string.Equals(item.Scope, "global", StringComparison.OrdinalIgnoreCase));
            if (sameServerGlobal is not null)
            {
                bool isLocalLibrary = !config.IsRemoteProject || config.CanReferenceLocalAssets;
                var sameServerTag = isLocalLibrary
                    ? "global"
                    : $"remote-self:{config.RemoteServerId?.ToString("N") ?? "server"}";
                var sameServerName = isLocalLibrary
                    ? Localized.ResourcesPage_Library_LocalGlobal
                    : (!string.IsNullOrWhiteSpace(config.RemoteServerName)
                        ? Localized.ResourcesPage_Library_ServerGlobal(config.RemoteServerName)
                        : Localized.ResourcesPage_Library_Global);
                Libraries.Add(new(sameServerGlobal, config.ProjectClient)
                {
                    IsProjectTarget = false,
                    ForceReadOnly = true,
                    CustomReadOnlyReason = Localized.ResourcesPage_ReadOnlyExternalHint,
                    CanLinkToProject = true,
                    SourceTag = sameServerTag,
                    CustomDisplayName = sameServerName
                });
            }

            if (config.IsRemoteProject && !config.CanReferenceLocalAssets && config.LocalGlobalClient is not null)
            {
                try
                {
                    var localLibs = await config.LocalGlobalClient.ListLibrariesAsync(ct);
                    var localGlobal = localLibs.FirstOrDefault(item => string.Equals(item.Scope, "global", StringComparison.OrdinalIgnoreCase));
                    if (localGlobal is not null)
                    {
                        Libraries.Add(new(localGlobal, config.LocalGlobalClient)
                        {
                            IsProjectTarget = false,
                            ForceReadOnly = true,
                            CustomReadOnlyReason = Localized.ResourcesPage_ReadOnlyExternalHint,
                            CanLinkToProject = false,
                            SourceTag = "local-global",
                            CustomDisplayName = Localized.ResourcesPage_Library_LocalGlobal
                        });
                    }
                }
                catch (Exception ex)
                {
                    Shared.Logger.Log(ex, "List local global resource library");
                }
            }

            foreach (var remote in config.RemoteSources)
            {
                if (config.IsRemoteProject
                    && ((config.RemoteServerId is { } serverId && (remote.Id == serverId || remote.ServerId == serverId))
                        || (config.RemoteCacheServerId is { } cacheId && remote.CacheServerId == cacheId)))
                {
                    continue;
                }

                var tag = $"remote:{remote.Id:N}";
                if (existingByTag.TryGetValue(tag, out var existing) && existing.Client is not null)
                {
                    Libraries.Add(existing);
                    continue;
                }

                var remoteInfo = new ProjectResourceLibraryInfo
                {
                    Scope = "global",
                    Name = remote.Name,
                    CanWrite = false,
                    ReadOnlyReason = Localized.ResourcesPage_ReadOnlyExternalHint
                };
                var capturedRemote = remote;
                Libraries.Add(new(remoteInfo, clientFactory: async token =>
                {
                    var (remoteClient, owner) = await config.ConnectRemoteAsync(capturedRemote, token);
                    ownedDisposables.Add(owner);
                    return remoteClient;
                })
                {
                    IsProjectTarget = false,
                    ForceReadOnly = true,
                    CustomReadOnlyReason = Localized.ResourcesPage_ReadOnlyExternalHint,
                    CanLinkToProject = false,
                    SourceTag = tag,
                    CustomDisplayName = Localized.ResourcesPage_Library_Remote(remote.Name)
                });
            }

            SelectedLibrary = (!string.IsNullOrEmpty(previousTag)
                ? Libraries.FirstOrDefault(item => string.Equals(item.SourceTag, previousTag, StringComparison.Ordinal))
                : null) ?? projectLibrary ?? Libraries.FirstOrDefault();
            currentFolder = kind is null ? null : Folders.FirstOrDefault(item => item.Kind == kind);
            SelectedResource = null;
            OnPropertyChanged(nameof(ProjectLibrary));
            OnPropertyChanged(nameof(ShowAddToProjectAction));
            OnPropertyChanged(nameof(CanAddSelectedToProject));
            NotifyNavigationChanged();
        }
        finally { IsBusy = false; }
    }

    public async Task SelectLibraryAsync(ProjectResourceLibraryViewModel library)
    {
        SelectedLibrary = library;
        currentFolder = null;
        SelectedResource = null;
        Items.Clear();
        NotifyNavigationChanged();
        await ReloadAsync();
    }

    public async Task EnterFolderAsync(ProjectResourceFolderViewModel folder)
    {
        if (selectedLibrary is null || currentFolder == folder) return;
        currentFolder = folder;
        SelectedResource = null;
        NotifyNavigationChanged();
        await ReloadAsync();
    }

    public async Task GoRootAsync()
    {
        if (currentFolder is null) return;
        currentFolder = null;
        SelectedResource = null;
        Items.Clear();
        NotifyNavigationChanged();
        await ReloadAsync();
    }

    public async Task ReloadAsync()
    {
        if (SelectedLibrary is null) return;
        IsBusy = true;
        try
        {
            if (IsRootLevel) await LoadFolderCountsAsync();
            else await LoadItemsAsync();
        }
        finally { IsBusy = false; }
    }

    public async Task LoadFolderCountsAsync()
    {
        if (SelectedLibrary is not { } library) return;
        RebuildFolders();
        ProjectResourceClient libraryClient;
        try
        {
            libraryClient = await GetClientAsync(library);
        }
        catch (Exception ex)
        {
            Shared.Logger.Log(ex, $"Connect to resource library '{library.DisplayName}'");
            Status = Localized.ResourcesPage_Remote_ConnectFailed(library.DisplayName, ex.Message);
            return;
        }
        int totalCount = 0;
        int knownSum = 0;
        Exception? firstError = null;
        foreach (var folder in Folders)
        {
            try
            {
                var page = await libraryClient.QueryAsync(new() { Scope = library.Scope, Kind = folder.Kind, Limit = 1 });
                folder.Count = page.Total;
                if (string.IsNullOrEmpty(folder.Kind)) totalCount = page.Total;
                else knownSum += page.Total;
            }
            catch (Exception ex)
            {
                firstError ??= ex;
                Shared.Logger.Log(ex, $"Count project resources for '{folder.DisplayName}'");
            }
        }
        if (firstError is not null && totalCount == 0 && knownSum == 0)
        {
            Status = Localized.ResourcesPage_Remote_ConnectFailed(library.DisplayName, firstError.Message);
            return;
        }
        var unknownCount = Math.Max(0, totalCount - knownSum);
        if (unknownCount > 0)
        {
            Folders.Add(new()
            {
                Kind = UnknownKindsFilter,
                DisplayName = Localized.ResourcesPage_Kind_Unknown,
                Icon = "?",
                Description = Localized.ResourcesPage_Desc_Unknown,
                IsCustom = true,
                SourceBadge = Localized._Unknown,
                Count = unknownCount
            });
        }
        Status = Localized.ResourcesPage_LibraryStatus(library.DisplayName, totalCount);
    }

    public async Task LoadItemsAsync()
    {
        if (SelectedLibrary is not { } library) return;
        try
        {
            var libraryClient = await GetClientAsync(library);
            bool isUnknownFolder = currentFolder?.Kind == UnknownKindsFilter;
            var page = await libraryClient.QueryAsync(new()
            {
                Scope = library.Scope, Search = SearchText,
                Kind = isUnknownFolder ? "" : (currentFolder?.Kind ?? ""),
                Sort = SortIndex switch { 1 => "modified", 2 => "size", _ => "name" }, Limit = 200
            });
            Items.Clear();
            var filtered = isUnknownFolder
                ? page.Items.Where(item => !ProjectResourceKindDisplay.IsKnownKind(item.Kind)).ToList()
                : page.Items;
            foreach (var item in filtered) Items.Add(new(item));
            library.Info.Revision = page.Revision;
            var count = isUnknownFolder ? filtered.Count : page.Total;
            Status = count == 0
                ? Localized.ResourcesPage_Status_Empty
                : (!isUnknownFolder && page.HasMore
                    ? Localized.ResourcesPage_CountDisplayMore(count)
                    : Localized.ResourcesPage_CountDisplay(count));
            SelectedResource = null;
        }
        catch (Exception ex)
        {
            Items.Clear();
            SelectedResource = null;
            Status = library.IsProjectTarget
                ? ex.Message
                : Localized.ResourcesPage_Remote_ConnectFailed(library.DisplayName, ex.Message);
            throw;
        }
    }

    public async Task<ProjectResourceScanResult> ScanAsync()
    {
        if (SelectedLibrary is not { } library) throw new InvalidOperationException(Localized.ResourcesPage_Error_NoLibraryToScan);
        IsBusy = true;
        try
        {
            var libraryClient = await GetClientAsync(library);
            var result = await libraryClient.ScanAsync(library.Scope);
            Status = DescribeScan(result);
            return result;
        }
        finally { IsBusy = false; }
    }

    public async Task<ProjectResourceScanResult> RegisterDirectoryAsync(string path, string mode)
    {
        if (SelectedLibrary is not { } library) throw new InvalidOperationException(Localized.ResourcesPage_Error_NoLibraryToWrite);
        IsBusy = true;
        try
        {
            var libraryClient = await GetClientAsync(library);
            var result = await libraryClient.RegisterDirectoryAsync(library.Scope, path, mode);
            Status = DescribeScan(result);
            return result;
        }
        finally { IsBusy = false; }
    }

    private static string DescribeScan(ProjectResourceScanResult result) =>
        result.Errors.Count == 0
            ? Localized.ResourcesPage_Status_ScanSummary(result.Added, result.Updated, result.Removed)
            : Localized.ResourcesPage_Status_ScanSummaryWithErrors(result.Added, result.Updated, result.Removed, result.Errors.Count);

    public async Task LoadPreviewAsync(ProjectResourceItemViewModel item)
    {
        if (SelectedLibrary is not { } library || !item.Record.HasPreview || item.Preview is not null) return;
        try
        {
            var libraryClient = await GetClientAsync(library);
            var bytes = await libraryClient.GetPreviewAsync(library.Scope, item.Id);
            if (bytes is { Length: > 0 }) item.Preview = ImageSource.FromStream(() => new MemoryStream(bytes));
        }
        catch (Exception ex) { Shared.Logger.Log(ex, "Load project resource preview"); }
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var disposable in ownedDisposables)
        {
            try { await disposable.DisposeAsync(); }
            catch (Exception ex) { Shared.Logger.Log(ex, "Dispose remote resource client"); }
        }
        ownedDisposables.Clear();
    }

    private void NotifyNavigationChanged()
    {
        OnPropertyChanged(nameof(CurrentFolder));
        OnPropertyChanged(nameof(IsRootLevel));
        OnPropertyChanged(nameof(IsFolderLevel));
    }

    private void OnPropertyChanged([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new(name));
    public event PropertyChangedEventHandler? PropertyChanged;
}
