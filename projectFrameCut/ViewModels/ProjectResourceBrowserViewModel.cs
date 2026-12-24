using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using projectFrameCut.Editing;
using projectFrameCut.Render.Plugin;
using projectFrameCut.Render.RenderAPIBase.Resources;

namespace projectFrameCut.ViewModels;

public sealed class ProjectResourceLibraryViewModel(ProjectResourceLibraryInfo info)
{
    public ProjectResourceLibraryInfo Info { get; } = info;
    public string Scope => Info.Scope;
    public string DisplayName => Info.Scope == "project" && !string.IsNullOrWhiteSpace(Info.ProjectName)
        ? $"项目 · {Info.ProjectName}" : "全局库";
    public override string ToString() => DisplayName;
}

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
    public string CountDisplay => $"{Count} 个资源";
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
    public static readonly (string Kind, string Name)[] Names =
    [
        (ProjectResourceKinds.Template, "模板"),
        (ProjectResourceKinds.VectorComposition, "矢量组合"),
        (ProjectResourceKinds.EffectGroup, "Effect 组"),
        (ProjectResourceKinds.TextStyle, "文本样式"),
        (ProjectResourceKinds.AssemblySource, "Assembly 源")
    ];

    public static bool IsKnownKind(string kind) =>
        ProjectResourceKinds.IsBuiltIn(kind) || ProjectResourceKindRegistry.Shared.TryGet(kind, out _);

    public static bool CanOpen(string kind)
    {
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
        return "未知类型";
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
            case ProjectResourceKinds.Template: return "双击用模板创建项目";
            case ProjectResourceKinds.VectorComposition: return "双击打开矢量组合预览";
            case ProjectResourceKinds.EffectGroup: return "双击查看效果绑定连接";
            case ProjectResourceKinds.TextStyle: return "双击打开可交互的文本预览";
            case ProjectResourceKinds.AssemblySource: return "外置程序集源（仅查看信息）";
        }
        if (ProjectResourceKindRegistry.Shared.TryGet(kind, out var descriptor) && descriptor is not null)
        {
            return string.IsNullOrWhiteSpace(descriptor.DescriptionKey)
                ? descriptor.Description
                : PluginManager.GetLocalizationItem(descriptor.DescriptionKey, descriptor.Description);
        }
        return "未加载对应插件的资源";
    }

    public static string ActionHint(string kind)
    {
        switch (kind)
        {
            case ProjectResourceKinds.Template: return "双击创建项目";
            case ProjectResourceKinds.EffectGroup: return "双击查看连接";
            case ProjectResourceKinds.TextStyle: return "双击自定义预览文本";
            case ProjectResourceKinds.VectorComposition: return "双击预览矢量组合";
            case ProjectResourceKinds.AssemblySource: return "双击查看详情";
        }
        if (ProjectResourceKindRegistry.Shared.TryGet(kind, out var descriptor) && descriptor is not null)
        {
            if (!descriptor.SupportsOpen) return "此类型不支持打开";
            return string.IsNullOrWhiteSpace(descriptor.ActionHint) ? "双击打开资源" : descriptor.ActionHint;
        }
        return "此类型不支持打开";
    }
}

public sealed class ProjectResourceBrowserViewModel : INotifyPropertyChanged
{
    public const string UnknownKindsFilter = "__unknown__";

    private readonly ProjectResourceClient client;
    private ProjectResourceLibraryViewModel? selectedLibrary;
    private ProjectResourceFolderViewModel? currentFolder;
    private ProjectResourceItemViewModel? selectedResource;
    private bool busy;
    private bool tileView = true;
    private string status = "正在读取资源库...";
    private string searchText = "";

    public ObservableCollection<ProjectResourceLibraryViewModel> Libraries { get; } = [];
    public ObservableCollection<ProjectResourceFolderViewModel> Folders { get; } = [];
    public ObservableCollection<ProjectResourceItemViewModel> Items { get; } = [];

    public ProjectResourceBrowserViewModel(ProjectResourceClient client)
    {
        this.client = client;
        RebuildFolders();
    }

    public void RebuildFolders(bool includeUnknown = false, int unknownCount = 0)
    {
        var previousKind = currentFolder?.Kind;
        Folders.Clear();
        Folders.Add(new()
        {
            Kind = "", DisplayName = "全部资源", Icon = "◈", Description = "浏览所有大类的资源"
        });
        foreach (var (kind, name) in ProjectResourceKindDisplay.Names)
        {
            Folders.Add(new()
            {
                Kind = kind, DisplayName = name,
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
                    : (string.IsNullOrEmpty(ownerId) ? "插件" : ownerId);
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
                DisplayName = "未知类型",
                Icon = "?",
                Description = "未加载对应插件的资源",
                IsCustom = true,
                SourceBadge = "未知",
                Count = unknownCount
            });
        }
        if (previousKind is not null)
        {
            currentFolder = Folders.FirstOrDefault(item => string.Equals(item.Kind, previousKind, StringComparison.OrdinalIgnoreCase));
        }
    }

    public int SortIndex { get; set; }
    public bool IsBusy { get => busy; set { if (busy == value) return; busy = value; OnPropertyChanged(); OnPropertyChanged(nameof(CanWrite)); } }
    public string Status { get => status; set { status = value; OnPropertyChanged(); } }
    public string SearchText { get => searchText; set { searchText = value ?? ""; OnPropertyChanged(); } }
    public ProjectResourceLibraryViewModel? SelectedLibrary
    {
        get => selectedLibrary;
        set { if (selectedLibrary == value) return; selectedLibrary = value; OnPropertyChanged(); OnPropertyChanged(nameof(CanWrite)); OnPropertyChanged(nameof(WriteHint)); }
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
            selectedResource = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasSelection));
            OnPropertyChanged(nameof(CanOpenSelectedResource));
        }
    }
    public bool HasSelection => selectedResource is not null;
    public bool CanOpenSelectedResource => selectedResource?.CanOpen == true;
    public bool CanWrite => selectedLibrary?.Info.CanWrite == true && !IsBusy;
    public string WriteHint => selectedLibrary is null ? "" : selectedLibrary.Info.CanWrite ? "" : selectedLibrary.Info.ReadOnlyReason;
    public string Revision => selectedLibrary?.Info.Revision.ToString() ?? "";

    public async Task InitializeAsync()
    {
        IsBusy = true;
        try
        {
            var kind = currentFolder?.Kind;
            RebuildFolders();
            var libraries = await client.ListLibrariesAsync();
            Libraries.Clear();
            foreach (var library in libraries) Libraries.Add(new(library));
            SelectedLibrary = Libraries.FirstOrDefault(item => item.Scope == "project") ?? Libraries.FirstOrDefault();
            currentFolder = kind is null ? null : Folders.FirstOrDefault(item => item.Kind == kind);
            SelectedResource = null;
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
        int totalCount = 0;
        int knownSum = 0;
        foreach (var folder in Folders)
        {
            try
            {
                var page = await client.QueryAsync(new() { Scope = library.Scope, Kind = folder.Kind, Limit = 1 });
                folder.Count = page.Total;
                if (string.IsNullOrEmpty(folder.Kind)) totalCount = page.Total;
                else knownSum += page.Total;
            }
            catch (Exception ex)
            {
                Shared.Logger.Log(ex, $"Count project resources for '{folder.DisplayName}'");
            }
        }
        var unknownCount = Math.Max(0, totalCount - knownSum);
        if (unknownCount > 0)
        {
            Folders.Add(new()
            {
                Kind = UnknownKindsFilter,
                DisplayName = "未知类型",
                Icon = "?",
                Description = "未加载对应插件的资源",
                IsCustom = true,
                SourceBadge = "未知",
                Count = unknownCount
            });
        }
        Status = $"{library.DisplayName} · {totalCount} 个资源";
    }

    public async Task LoadItemsAsync()
    {
        if (SelectedLibrary is not { } library) return;
        try
        {
            bool isUnknownFolder = currentFolder?.Kind == UnknownKindsFilter;
            var page = await client.QueryAsync(new()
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
            Status = count == 0 ? "这里还没有资源" : $"{count} 个资源" + (!isUnknownFolder && page.HasMore ? "（仅显示前 200 个）" : "");
            SelectedResource = null;
        }
        catch (Exception ex)
        {
            Status = ex.Message;
            throw;
        }
    }

    public async Task<ProjectResourceScanResult> ScanAsync()
    {
        if (SelectedLibrary is not { } library) throw new InvalidOperationException("没有可扫描的资源库。");
        IsBusy = true;
        try
        {
            var result = await client.ScanAsync(library.Scope);
            Status = DescribeScan(result);
            return result;
        }
        finally { IsBusy = false; }
    }

    public async Task<ProjectResourceScanResult> RegisterDirectoryAsync(string path, string mode)
    {
        if (SelectedLibrary is not { } library) throw new InvalidOperationException("没有可写入的资源库。");
        IsBusy = true;
        try
        {
            var result = await client.RegisterDirectoryAsync(library.Scope, path, mode);
            Status = DescribeScan(result);
            return result;
        }
        finally { IsBusy = false; }
    }

    private static string DescribeScan(ProjectResourceScanResult result)
    {
        var text = $"扫描完成：新增 {result.Added}，更新 {result.Updated}，移除 {result.Removed}";
        return result.Errors.Count == 0 ? text : $"{text}，{result.Errors.Count} 个问题";
    }

    public async Task LoadPreviewAsync(ProjectResourceItemViewModel item)
    {
        if (SelectedLibrary is not { } library || !item.Record.HasPreview || item.Preview is not null) return;
        try
        {
            var bytes = await client.GetPreviewAsync(library.Scope, item.Id);
            if (bytes is { Length: > 0 }) item.Preview = ImageSource.FromStream(() => new MemoryStream(bytes));
        }
        catch (Exception ex) { Shared.Logger.Log(ex, "Load project resource preview"); }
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
