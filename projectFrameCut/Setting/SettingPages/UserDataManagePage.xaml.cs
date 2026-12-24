using LocalizedResources;
using projectFrameCut.Asset;
using projectFrameCut.DraftStuff;
using projectFrameCut.Editing;
using projectFrameCut.Render.RenderAPIBase.Resources;
using projectFrameCut.Services;
using projectFrameCut.Shared;
using projectFrameCut.Setting.SettingManager;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;

namespace projectFrameCut.Setting.SettingPages;

public partial class UserDataManagePage : ContentPage
{
    private enum StorageCategory
    {
        Projects,
        Assets,
        Templates,
        Plugins,
        Cache,
        Diagnostics,
        ConfigResources,
        SupportingFramework,
        RemoteCache,
        Unspecified,
        TextStyles,
        EffectGroups,
        VectorCompositions,
        AssemblySource
    }

    private sealed class ProjectSizeBuilder
    {
        public ProjectSizeBuilder(string name, string path)
        {
            Name = name;
            Path = path;
            CacheRoots = ProjectCachePaths.GetStorageRoots(path);
            CacheDirectories = CacheRoots.SelectMany(root => ProjectCachePaths.DirectoryNames.Where(n => n != "proxy").Select(n => System.IO.Path.Combine(root, n))).ToList();
            ProxyDirectories = CacheRoots.Select(root => System.IO.Path.Combine(root, "proxy")).ToList();
        }

        public string Name { get; }
        public string Path { get; }
        public IReadOnlyList<string> CacheRoots { get; }
        public List<string> CacheDirectories { get; }
        public List<string> ProxyDirectories { get; }
        public long CacheSize { get; set; }
        public long ProxySize { get; set; }
        public long AssetSize { get; set; }
        public long OtherSize { get; set; }

        public ProjectDataEntry Build() => new()
        {
            Name = Name,
            FullPath = Path,
            CacheDirectories = CacheDirectories,
            ProxyDirectories = ProxyDirectories,
            CacheSizeInBytes = CacheSize,
            ProxySizeInBytes = ProxySize,
            AssetSizeInBytes = AssetSize,
            OtherSizeInBytes = OtherSize
        };
    }

    private sealed class DiskSnapshot
    {
        public required string Key { get; init; }
        public required string Name { get; init; }
        public bool IsCombined { get; set; }
        public bool IsUserDataDisk { get; set; }
        public bool IsApplicationDisk { get; init; }
        public bool HasDiskInfo { get; init; }
        public long TotalSize { get; init; }
        public long FreeSize { get; init; }
        public Dictionary<StorageCategory, long> Categories { get; } = [];

        public long ManagedSize => Categories.Values.Sum();
    }

    private sealed class UserDataSnapshot
    {
        public List<ProjectDataEntry> DraftItems { get; init; } = [];
        public List<UserDataEntry> AssetItems { get; init; } = [];
        public List<UserDataEntry> TemplateItems { get; init; } = [];
        public List<UserDataEntry> PluginItems { get; init; } = [];
        public List<DiskSnapshot> Disks { get; init; } = [];
        public Dictionary<StorageCategory, long> CategorySizes { get; init; } = [];
    }

    private sealed record VolumeSnapshot(string Key, string Name, bool HasDiskInfo, long TotalSize, long FreeSize);
    private sealed record CleanupResult(long DeletedBytes, int FailedFiles);
    private sealed record CleanupProgress(int ProcessedFiles, int TotalFiles, long ProcessedBytes, long TotalBytes);

    public sealed class UserDataEntry
    {
        public string Name { get; init; } = string.Empty;
        public string FullPath { get; init; } = string.Empty;
        public long SizeInBytes { get; init; }
        public string SizeText => FormatSize(SizeInBytes);
        public string? AssetId { get; init; }
    }

    public sealed class ProjectDataEntry
    {
        public string Name { get; init; } = string.Empty;
        public string FullPath { get; init; } = string.Empty;
        public List<string> CacheDirectories { get; init; } = [];
        public List<string> ProxyDirectories { get; init; } = [];
        public long CacheSizeInBytes { get; init; }
        public long ProxySizeInBytes { get; init; }
        public long AssetSizeInBytes { get; init; }
        public long OtherSizeInBytes { get; init; }
        public long SizeInBytes => CacheSizeInBytes + ProxySizeInBytes + AssetSizeInBytes + OtherSizeInBytes;
        public string SizeText => FormatSize(SizeInBytes);
        public string CacheSizeText => FormatSize(CacheSizeInBytes);
        public string ProxySizeText => FormatSize(ProxySizeInBytes);
        public string AssetSizeText => FormatSize(AssetSizeInBytes);
        public string OtherSizeText => FormatSize(OtherSizeInBytes);
        public bool HasCache => CacheSizeInBytes > 0;
        public bool HasProxy => ProxySizeInBytes > 0;
    }

    public sealed class ChartLegendItem
    {
        public required string Name { get; init; }
        public required string ValueText { get; init; }
        public required Color Color { get; init; }
        public long Value { get; init; }
        public bool WithGrayBackground { get; init; }
    }

    public sealed class DiskChartItem
    {
        public required string Title { get; init; }
        public required string Summary { get; init; }
        public required IDrawable Drawable { get; init; }
        public List<ChartLegendItem> LegendItems { get; init; } = [];
    }

    private sealed class PieDrawable(IReadOnlyList<ChartLegendItem> slices) : IDrawable
    {
        public void Draw(ICanvas canvas, RectF dirtyRect)
        {
            long total = slices.Sum(x => x.Value);
            if (total <= 0) return;

            float size = Math.Max(1, Math.Min(dirtyRect.Width, dirtyRect.Height) - 16);
            float left = dirtyRect.X + (dirtyRect.Width - size) / 2;
            float top = dirtyRect.Y + (dirtyRect.Height - size) / 2;
            float start = -90;
            canvas.Antialias = true;

            if (slices.Count(x => x.Value > 0) == 1)
            {
                canvas.FillColor = slices.First(x => x.Value > 0).Color;
                canvas.FillEllipse(left, top, size, size);
                return;
            }

            foreach (var slice in slices.Where(x => x.Value > 0))
            {
                float sweep = 360f * slice.Value / total;
                var path = new PathF();
                path.MoveTo(left + size / 2, top + size / 2);
                path.AddArc(left, top, left + size, top + size, start, start + sweep, false);
                path.Close();
                canvas.FillColor = slice.Color;
                canvas.FillPath(path);
                start += sweep;
            }
        }
    }

    private readonly string _draftPath = Path.Combine(MauiProgram.DataPath, "My Drafts");
    private readonly string _assetPath = Path.Combine(MauiProgram.DataPath, "My Assets");
    private readonly string _templatePath = Path.Combine(MauiProgram.DataPath, "My Templates");
    private readonly string _pluginPath = Path.Combine(MauiProgram.BasicDataPath, "Plugins");
    private readonly StringComparison _pathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    private CancellationTokenSource? _refreshCts;
    private UserDataSnapshot? _lastSnapshot;
    private string[] _projectCacheDirectories = [];
    private bool _isLoading;
    private bool _operationRunning;
    private bool _themeSubscribed;

    public ObservableCollection<ProjectDataEntry> DraftItems { get; } = [];
    public ObservableCollection<UserDataEntry> AssetItems { get; } = [];
    public ObservableCollection<UserDataEntry> TemplateItems { get; } = [];
    public ObservableCollection<UserDataEntry> PluginItems { get; } = [];
    public ObservableCollection<DiskChartItem> DiskCharts { get; } = [];
    public UserDataManagePage()
    {
        InitializeComponent();
        BindingContext = this;
        StorageLocationsTitle.Text = SettingsManager.SettingLocalizedResources.General_UserData;
        SelectDataPathButton.Text = SettingsManager.SettingLocalizedResources.General_UserData_SelectPath;
        SelectProjectCacheButton.Text = SettingsManager.SettingLocalizedResources.General_ProjectCache_Select;
        ResetProjectCacheButton.Text = SettingsManager.SettingLocalizedResources.General_ProjectCache_Reset;
        OpenDataPathButton.Text = SettingsManager.SettingLocalizedResources.General_UserData_Open;
        OpenProjectCacheButton.Text = SettingsManager.SettingLocalizedResources.General_UserData_OpenCache;
        UpdateStorageLocationLabels();
        EnsureManagedDirectories();
    }

    private void UpdateStorageLocationLabels()
    {
        DataPathLabel.Text = $"{SettingsManager.SettingLocalizedResources.General_UserData_Path}: {MauiProgram.DataPath}";
        var cachePath = SettingsManager.GetSetting(ProjectCachePaths.SettingKey, string.Empty);
        ProjectCachePathLabel.Text = $"{SettingsManager.SettingLocalizedResources.General_ProjectCache_Path}: {(string.IsNullOrWhiteSpace(cachePath) ? SettingsManager.SettingLocalizedResources.General_ProjectCache_Default : cachePath)}";
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        SubscribeTheme();
        await RefreshStatsAsync();
    }

    private async void OnSelectUserDataPathClicked(object sender, EventArgs e)
        => await SelectUserDataPathAsync();

    private async Task SelectUserDataPathAsync()
    {
        var timeoutCT = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await LocalDaemonHost.ShutdownAsync(timeoutCT.Token);
#if WINDOWS
        var picker = new Windows.Storage.Pickers.FolderPicker();
        picker.FileTypeFilter.Add("*");

        var mauiWin = Application.Current?.Windows?.FirstOrDefault();
        if (mauiWin?.Handler?.PlatformView is Microsoft.UI.Xaml.Window window)
        {
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(window);
            WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);
        }
        picker.CommitButtonText = SettingsManager.SettingLocalizedResources.General_UserData_SelectFolder_ConfirmButton;
        var folder = await picker.PickSingleFolderAsync();
        if (folder == null)
        {
            var conf = await DisplayAlertAsync(Localized._Warn,
                SettingsManager.SettingLocalizedResources.General_UserData_SelectFolder_ConfirmReset,
                Localized._Confirm,
                Localized._Cancel);
            if (conf)
            {
                var overridePath = Path.Combine(MauiProgram.BasicDataPath, "OverrideUserDataPath.txt");
                if (File.Exists(overridePath))
                    File.Delete(overridePath);
                await FinishStorageChangeAsync(needReboot: true);
            }
            else
            {
                await FinishStorageChangeAsync();
            }
            return;
        }

        var fullPath = folder.Path;
        if (fullPath == null)
        {
            await FinishStorageChangeAsync();
            return;
        }

        var conf1 = await DisplayAlertAsync(Localized._Info,
            SettingsManager.SettingLocalizedResources.General_UserData_SelectFolder_Confirm(fullPath),
            Localized._Confirm,
            Localized._Cancel);
        if (!conf1) return;

        var conf2 = await DisplayAlertAsync(Localized._Info,
            SettingsManager.SettingLocalizedResources.General_UserData_SelectFolder_ConfirmMigrateData,
            Localized._Confirm,
            Localized._Cancel);
        if (conf2)
        {
            var cont = Content;
            var files = Directory.GetFiles(MauiProgram.DataPath, "*", SearchOption.AllDirectories);
            uint finished = 0;
            int duplicated = 0;
            Stopwatch cd = Stopwatch.StartNew();
            var procLabel = new Label
            {
                Text = Localized._Processing,
                FontSize = 20,
                HorizontalOptions = LayoutOptions.Center,
                VerticalOptions = LayoutOptions.Center,
            };
            var mover = Task.Run(async () =>
            {
                try
                {
                    foreach (var f in files)
                    {
                        var destFile = Path.Combine(fullPath, Path.GetRelativePath(MauiProgram.DataPath, f));
                        LogDiagnostic($"Clone {f} to {destFile}...");
                        try
                        {
                            Directory.CreateDirectory(Path.GetDirectoryName(destFile));
                            if (!File.Exists(destFile))
                            {
                                File.Copy(f, destFile);
                                await Task.Delay(1);
                                File.Delete(f);
                            }
                            else duplicated++;
                            finished++;
                            if (cd.Elapsed.Seconds > 2)
                            {
                                await Dispatcher.DispatchAsync(() =>
                                {
                                    procLabel.Text = Localized._ProcessingWithProg(finished / files.Length);
                                });
                                cd.Restart();
                            }
                        }
                        catch (Exception ex)
                        {
                            var contMigration = await Dispatcher.DispatchAsync(async () =>
                            {
                                return await DisplayAlertAsync(Localized._Warn,
                                    SettingsManager.SettingLocalizedResources.General_UserData_SelectFolder_MigrateError(Path.GetFileName(f), ex),
                                    SettingsManager.SettingLocalizedResources.General_UserData_SelectFolder_MigrateError_Skip,
                                    Localized._Cancel);
                            });
                            if (!contMigration)
                            {
                                await Dispatcher.DispatchAsync(() => Content = cont);
                                return;
                            }
                        }
                    }
                }
                catch { }
            });
            await Dispatcher.DispatchAsync(() =>
            {
                Content = new VerticalStackLayout
                {
                    Children =
                    {
                        new ActivityIndicator
                        {
                            IsRunning = true,
                            VerticalOptions = LayoutOptions.Center,
                            HorizontalOptions = LayoutOptions.Center
                        },
                        procLabel,
                        new Label
                        {
                            Text = SettingsManager.SettingLocalizedResources.Diag_MakingReport_Sub,
                            FontSize = 28,
                            TextColor = Colors.OrangeRed,
                            HorizontalOptions = LayoutOptions.Center,
                            VerticalOptions = LayoutOptions.Center
                        }
                    },
                    HorizontalOptions = LayoutOptions.Center,
                    VerticalOptions = LayoutOptions.Center
                };
            });
            await mover;

            Dispatcher.Dispatch(() => Content = cont);
            if (duplicated > 0)
            {
                await DisplayAlertAsync(Localized._Info,
                    SettingsManager.SettingLocalizedResources.General_UserData_SelectFolder_FinishedWithConflict(duplicated),
                    Localized._OK);
            }
            else
            {
                var del = await DisplayAlertAsync(Localized._Info,
                    SettingsManager.SettingLocalizedResources.General_UserData_SelectFolder_FinishedNoConflict(),
                    Localized._OK,
                    Localized._Cancel);
                if (del)
                {
                    await Task.Run(() =>
                    {
                        try
                        {
                            Directory.Delete(MauiProgram.DataPath, true);
                        }
                        catch { }
                    });
                }
            }
        }

        File.WriteAllText(Path.Combine(MauiProgram.BasicDataPath, "OverrideUserDataPath.txt"), fullPath);
        await FinishStorageChangeAsync(needReboot: true);
#else
        await Task.CompletedTask;
#endif
    }

    private async void OnSelectProjectCacheClicked(object sender, EventArgs e)
    {
        var cachePath = await FileSystemService.PickFolderAsync();
        if (string.IsNullOrWhiteSpace(cachePath)) return;
        cachePath = Path.GetFullPath(cachePath);
        await Task.Run(() => ProjectCachePaths.VerifyWritable(cachePath));
        SettingsManager.WriteSetting(ProjectCachePaths.SettingKey, cachePath);
        await FinishStorageChangeAsync(needReboot: true);
    }

    private async void OnResetProjectCacheClicked(object sender, EventArgs e)
    {
        SettingsManager.WriteSetting(ProjectCachePaths.SettingKey, string.Empty);
        await FinishStorageChangeAsync(needReboot: true);
    }

    private async void OnOpenUserDataAsync(object sender, EventArgs e)
    {
        await FileSystemService.OpenFolderAsync(MauiProgram.DataPath);
#if ANDROID
        await DisplayAlertAsync(Localized._Info, SettingsManager.SettingLocalizedResources.General_UserData_Open_Android(projectFrameCut.Platforms.Android.MainApplication.MainContext?.PackageName ?? "com.hexadecimal0x12e.projectframecut"), Localized._OK);
#elif iDevices
        await DisplayAlertAsync(Localized._Info, SettingsManager.SettingLocalizedResources.General_UserData_Open_iDevices(DeviceInfo.Idiom switch { var t when t == DeviceIdiom.Phone => "iPhone", var t when t == DeviceIdiom.Tablet => "iPad", _ => "Devices" }), Localized._OK);
#endif
    }
    private async void OnOpenProjectCacheClicked(object sender, EventArgs e)
    {
        await OpenDirectoryAsync(string.IsNullOrWhiteSpace(ProjectCachePaths.RedirectRoot)
            ? Path.Combine(MauiProgram.DataPath, "Caches")
            : ProjectCachePaths.RedirectRoot);
    }

    private async Task FinishStorageChangeAsync(bool needReboot = false)
    {
        if (needReboot)
            await MainSettingsPage.RebootApp(this);
        UpdateStorageLocationLabels();
        await RefreshStatsAsync();
    }

    protected override void OnDisappearing()
    {
        _refreshCts?.Cancel();
        if (_themeSubscribed && Application.Current is not null)
        {
            Application.Current.RequestedThemeChanged -= OnRequestedThemeChanged;
            _themeSubscribed = false;
        }
        base.OnDisappearing();
    }

    private void SubscribeTheme()
    {
        if (_themeSubscribed || Application.Current is null) return;
        Application.Current.RequestedThemeChanged += OnRequestedThemeChanged;
        _themeSubscribed = true;
    }

    private void OnRequestedThemeChanged(object? sender, AppThemeChangedEventArgs e)
    {
        if (_lastSnapshot is not null) ApplyDiskCharts(_lastSnapshot.Disks);
    }

    private void EnsureManagedDirectories()
    {
        Directory.CreateDirectory(_draftPath);
        Directory.CreateDirectory(_assetPath);
        Directory.CreateDirectory(Path.Combine(_assetPath, ".database"));
        Directory.CreateDirectory(Path.Combine(_assetPath, ".thumbnails"));
        Directory.CreateDirectory(Path.Combine(_assetPath, ".proxy"));
        Directory.CreateDirectory(_templatePath);
        Directory.CreateDirectory(_pluginPath);

        string dbPath = Path.Combine(_assetPath, ".database", "database.json");
        if (!File.Exists(dbPath)) File.WriteAllText(dbPath, "{}");
    }

    private async Task RefreshStatsAsync()
    {
        if (_isLoading) return;
        _isLoading = true;
        _refreshCts?.Cancel();
        _refreshCts?.Dispose();
        _refreshCts = new CancellationTokenSource();
        var cts = _refreshCts;
        SetBusy(true, Localized.LandingPage_Loading);

        try
        {
            var snapshot = await Task.Run(() => BuildSnapshotAsync(cts.Token), cts.Token);
            if (cts.IsCancellationRequested) return;
            _lastSnapshot = snapshot;
            ApplySnapshot(snapshot);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Log(ex, "Refresh user data statistics", this);
            await DisplayAlertAsync(Localized._Error, Localized._ExceptionTemplate(ex), Localized._OK);
        }
        finally
        {
            if (ReferenceEquals(_refreshCts, cts))
            {
                _isLoading = false;
                if (!_operationRunning) SetBusy(false);
            }
        }
    }

    private async Task<UserDataSnapshot> BuildSnapshotAsync(CancellationToken cancellationToken)
    {
        var projects = GetDirectoriesSafe(_draftPath).Select(p => new ProjectSizeBuilder(Path.GetFileName(p), p)).ToList();
        _projectCacheDirectories = projects.SelectMany(p => p.CacheRoots)
            .Concat(string.IsNullOrWhiteSpace(ProjectCachePaths.RedirectRoot) ? [] : GetDirectoriesSafe(ProjectCachePaths.RedirectRoot).Where(root => File.Exists(Path.Combine(root, ProjectCachePaths.MarkerFileName))))
            .SelectMany(root => ProjectCachePaths.DirectoryNames.Select(name => Path.Combine(root, name)))
            .Distinct(PathComparer()).ToArray();
        var disks = CreateDiskSnapshots();
        var categorySizes = Enum.GetValues<StorageCategory>().ToDictionary(x => x, _ => 0L);

        foreach (string root in GetNonOverlappingScanRoots())
        {
            ScanFiles(root, file =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                long size = GetFileSize(file);
                StorageCategory category = Classify(file);
                categorySizes[category] += size;

                DiskSnapshot disk = SelectDisk(disks, file);
                disk.Categories[category] = disk.Categories.GetValueOrDefault(category) + size;

                foreach (var project in projects.Where(p => p.CacheRoots.Any(root => IsUnder(file, root))))
                {
                    if (!ProjectCachePaths.IsProjectCover(file) && project.ProxyDirectories.Any(root => IsUnder(file, root))) project.ProxySize += size;
                    else if (!ProjectCachePaths.IsProjectCover(file) && project.CacheDirectories.Any(root => IsUnder(file, root))) project.CacheSize += size;
                    else if (IsUnder(file, Path.Combine(project.Path, "assets")) ||
                             string.Equals(Path.GetFileName(file), "assets.json", StringComparison.OrdinalIgnoreCase) &&
                             string.Equals(Path.GetDirectoryName(file), project.Path, _pathComparison)) project.AssetSize += size;
                    else project.OtherSize += size;
                }
            }, cancellationToken);
        }

        var assetItems = (await LocalAssetLibrary.RefreshAsync(ct: cancellationToken)).Values
            .Where(a => !string.IsNullOrWhiteSpace(a.Path) && File.Exists(a.Path))
            .Select(a => new UserDataEntry
            {
                Name = string.IsNullOrWhiteSpace(a.Name) ? Path.GetFileName(a.Path) ?? a.AssetId ?? "unknown asset" : a.Name,
                FullPath = a.Path!,
                SizeInBytes = GetFileSize(a.Path!),
                AssetId = a.AssetId
            })
            .OrderByDescending(x => x.SizeInBytes).ThenBy(x => x.Name).ToList();

        var templateItems = GetFilesSafe(_templatePath, "*.json", SearchOption.AllDirectories)
            .Select(file => new UserDataEntry
            {
                Name = Path.GetFileNameWithoutExtension(file),
                FullPath = file,
                SizeInBytes = GetFileSize(file)
            })
            .OrderByDescending(x => x.SizeInBytes).ThenBy(x => x.Name).ToList();

        var pluginItems = GetDirectoriesSafe(_pluginPath)
            .Select(dir => new UserDataEntry
            {
                Name = Path.GetFileName(dir),
                FullPath = dir,
                SizeInBytes = GetDirectorySize(dir, cancellationToken)
            })
            .OrderByDescending(x => x.SizeInBytes).ThenBy(x => x.Name).ToList();

        return new UserDataSnapshot
        {
            DraftItems = projects.Select(x => x.Build()).OrderByDescending(x => x.SizeInBytes).ThenBy(x => x.Name).ToList(),
            AssetItems = assetItems,
            TemplateItems = templateItems,
            PluginItems = pluginItems,
            Disks = disks,
            CategorySizes = categorySizes
        };
    }

    private List<DiskSnapshot> CreateDiskSnapshots()
    {
        VolumeSnapshot user = GetVolumeSnapshot(MauiProgram.DataPath);
        VolumeSnapshot app = GetVolumeSnapshot(MauiProgram.BasicDataPath);
        return new[] { MauiProgram.DataPath, MauiProgram.BasicDataPath, MauiProgram.CachePath, FileSystem.AppDataDirectory }
            .Concat(_projectCacheDirectories.Where(Directory.Exists))
            .Select(path => Path.GetPathRoot(Path.GetFullPath(path)) ?? path).Distinct(PathComparer())
            .Select(GetVolumeSnapshot).Select(volume => new DiskSnapshot
            {
                Key = volume.Key,
                Name = volume.Name,
                IsUserDataDisk = string.Equals(volume.Key, user.Key, _pathComparison),
                IsApplicationDisk = string.Equals(volume.Key, app.Key, _pathComparison),
                IsCombined = string.Equals(volume.Key, user.Key, _pathComparison) && string.Equals(volume.Key, app.Key, _pathComparison),
                HasDiskInfo = volume.HasDiskInfo,
                TotalSize = volume.TotalSize,
                FreeSize = volume.FreeSize
            }).ToList();
    }

    private DiskSnapshot SelectDisk(List<DiskSnapshot> disks, string file)
    {
        return disks.FirstOrDefault(disk => IsUnder(file, disk.Key)) ?? disks[0];
    }

    private VolumeSnapshot GetVolumeSnapshot(string path)
    {
        string root = path;
        try
        {
            root = Path.GetPathRoot(Path.GetFullPath(path)) ?? path;
            var drive = new DriveInfo(root);
            if (drive.IsReady)
            {
                return new VolumeSnapshot(root, drive.Name, true, drive.TotalSize, drive.AvailableFreeSpace);
            }

            return new VolumeSnapshot(root, drive.Name, false, 0, 0);
        }
        catch (Exception ex)
        {
            Log(ex, $"Read disk information for {path}", this);
            return new VolumeSnapshot(root, root, false, 0, 0);
        }
    }

    private StorageCategory Classify(string file)
    {
        if (ProjectCachePaths.IsProjectCover(file)) return StorageCategory.Projects;
        if (GetDiagnosticRoots().Any(root => IsUnder(file, root)) || IsCrashCachePath(file)) return StorageCategory.Diagnostics;
        if (IsUnder(file, _pluginPath)) return StorageCategory.Plugins;
        if (GetRemoteCacheRoots().Any(root => IsUnder(file, root))) return StorageCategory.RemoteCache;
        if (GetSupportingFrameworkRoots().Any(root => IsUnder(file, root))) return StorageCategory.SupportingFramework;
        if (GetCacheRoots().Any(root => IsUnder(file, root))) return StorageCategory.Cache;
        if (IsUnder(file, _draftPath)) return StorageCategory.Projects;
        if (IsUnder(file, _assetPath)) return StorageCategory.Assets;
        foreach (var category in ProjectResourceKinds.Categories)
            if (IsUnder(file, Path.Combine(MauiProgram.DataPath, category.Directory)))
                return GetResourceStorageCategory(category.Kind);
        if (IsUnder(file, MauiProgram.DataPath)) return StorageCategory.Unspecified;
        return StorageCategory.ConfigResources;
    }

    private static StorageCategory GetResourceStorageCategory(string kind) => kind switch
    {
        ProjectResourceKinds.Template => StorageCategory.Templates,
        ProjectResourceKinds.TextStyle => StorageCategory.TextStyles,
        ProjectResourceKinds.EffectGroup => StorageCategory.EffectGroups,
        ProjectResourceKinds.VectorComposition => StorageCategory.VectorCompositions,
        ProjectResourceKinds.AssemblySource => StorageCategory.AssemblySource,
        _ => StorageCategory.Unspecified
    };

    private bool IsCrashCachePath(string file)
    {
        if (!IsUnder(file, MauiProgram.CachePath)) return false;
        string relative = Path.GetRelativePath(MauiProgram.CachePath, file);
        string first = relative.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? string.Empty;
        return first.StartsWith("crash_", StringComparison.OrdinalIgnoreCase) || first.Equals("logging", StringComparison.OrdinalIgnoreCase);
    }

    private IEnumerable<string> GetCacheRoots()
    {
        yield return MauiProgram.CachePath;
        yield return Path.Combine(MauiProgram.DataPath, "RenderCache");
        foreach (string root in _projectCacheDirectories) yield return root;
    }

    private IEnumerable<string> GetRemoteCacheRoots()
    {
        yield return Path.Combine(MauiProgram.DataPath, "Remote Assets");
    }
    private IEnumerable<string> GetSupportingFrameworkRoots()
    {
        if (OperatingSystem.IsAndroid())
        {
            yield return Path.Combine(MauiProgram.DataPath, "files", "PluginWorkers");
            yield return Path.Combine(FileSystem.CacheDirectory, "AppPackageFiles");
            yield return Path.Combine(FileSystem.CacheDirectory, "file-payloads");
        }
        yield return Path.Combine(MauiProgram.BasicDataPath, "EBWebView");
        yield return Path.Combine(FileSystem.AppDataDirectory, "EBWebView");
        yield return Path.Combine(FileSystem.AppDataDirectory, "ffmpeg");
    }

    private IEnumerable<string> GetDiagnosticRoots()
    {
        foreach (string root in new[] { MauiProgram.DataPath, MauiProgram.BasicDataPath, FileSystem.AppDataDirectory })
        {
            yield return Path.Combine(root, "logging");
            yield return Path.Combine(root, "Logs");
            yield return Path.Combine(root, "Crashlogs");
            yield return Path.Combine(root, "diag");
            yield return Path.Combine(root, "RenderDiag");
            yield return Path.Combine(root, "RenderCheckpoint");
            yield return Path.Combine(root, "RenderJobs");
        }
    }

    private List<string> GetNonOverlappingScanRoots()
    {
        var roots = new[] { MauiProgram.DataPath, MauiProgram.BasicDataPath, MauiProgram.CachePath, FileSystem.AppDataDirectory, }
            .Concat(_projectCacheDirectories)
            .Where(x => !string.IsNullOrWhiteSpace(x) && Directory.Exists(x))
            .Select(NormalizePath)
            .Distinct(PathComparer())
            .OrderBy(x => x.Length)
            .ToList();
        return roots.Where(root => !roots.Any(other => !string.Equals(root, other, _pathComparison) && IsUnder(root, other))).ToList();
    }

    private void ApplySnapshot(UserDataSnapshot snapshot)
    {
        SetItems(DraftItems, snapshot.DraftItems);
        SetItems(AssetItems, snapshot.AssetItems);
        SetItems(TemplateItems, snapshot.TemplateItems);
        SetItems(PluginItems, snapshot.PluginItems);
        ApplyDiskCharts(snapshot.Disks);

        DraftStatLabel.Text = Localized.UserDataManagePage_DataState(DraftItems.Count, FormatSize(DraftItems.Sum(x => x.SizeInBytes)));
        AssetStatLabel.Text = Localized.UserDataManagePage_DataState(AssetItems.Count, FormatSize(AssetItems.Sum(x => x.SizeInBytes)));
        TemplateStatLabel.Text = Localized.UserDataManagePage_DataState(TemplateItems.Count, FormatSize(TemplateItems.Sum(x => x.SizeInBytes)));
        PluginStatLabel.Text = Localized.UserDataManagePage_DataState(PluginItems.Count, FormatSize(PluginItems.Sum(x => x.SizeInBytes)));
        CacheStatusLabel.Text = FormatSize(snapshot.CategorySizes[StorageCategory.Cache]);
        DiagnosticsStatusLabel.Text = FormatSize(snapshot.CategorySizes[StorageCategory.Diagnostics]);
        ConfigStatusLabel.Text = FormatSize(snapshot.CategorySizes[StorageCategory.ConfigResources]);
        SupportingFrameworkStatusLabel.Text = FormatSize(snapshot.CategorySizes[StorageCategory.SupportingFramework]);
        RemoteLocalCacheButtonStatusLabel.Text = FormatSize(snapshot.CategorySizes[StorageCategory.RemoteCache]);
        ClearCacheButton.IsEnabled = snapshot.CategorySizes[StorageCategory.Cache] > 0;
        ClearDiagnosticsButton.IsEnabled = snapshot.CategorySizes[StorageCategory.Diagnostics] > 0;
        ClearSupportingFrameworkButton.IsEnabled = snapshot.CategorySizes[StorageCategory.SupportingFramework] > 0;
        ClearRemoteLocalCacheButton.IsEnabled = snapshot.CategorySizes[StorageCategory.RemoteCache] > 0;
    }

    private void ApplyDiskCharts(IEnumerable<DiskSnapshot> disks)
    {
        DiskCharts.Clear();
        foreach (var disk in disks)
        {
            long otherUsed = disk.HasDiskInfo ? Math.Max(0, disk.TotalSize - disk.FreeSize - disk.ManagedSize) : 0;
            var values = new List<(string Name, long Value, Color Color)>
            {
                (Localized.UserDataManagePage_CategoryProjects, disk.Categories.GetValueOrDefault(StorageCategory.Projects), GetCategoryColor(StorageCategory.Projects)),
                (Localized.UserDataManagePage_CategoryAssets, disk.Categories.GetValueOrDefault(StorageCategory.Assets), GetCategoryColor(StorageCategory.Assets)),
                (Localized.UserDataManagePage_CategoryTemplates, disk.Categories.GetValueOrDefault(StorageCategory.Templates), GetCategoryColor(StorageCategory.Templates)),
                (Localized.UserDataManagePage_CategoryTextStyles, disk.Categories.GetValueOrDefault(StorageCategory.TextStyles), GetCategoryColor(StorageCategory.TextStyles)),
                (Localized.UserDataManagePage_CategoryEffectGroups, disk.Categories.GetValueOrDefault(StorageCategory.EffectGroups), GetCategoryColor(StorageCategory.EffectGroups)),
                (Localized.UserDataManagePage_CategoryVectorCompositions, disk.Categories.GetValueOrDefault(StorageCategory.VectorCompositions), GetCategoryColor(StorageCategory.VectorCompositions)),
                (Localized.UserDataManagePage_CategoryAssemblySource, disk.Categories.GetValueOrDefault(StorageCategory.AssemblySource), GetCategoryColor(StorageCategory.AssemblySource)),
                (Localized.UserDataManagePage_CategoryPlugins, disk.Categories.GetValueOrDefault(StorageCategory.Plugins), GetCategoryColor(StorageCategory.Plugins)),
                (Localized.UserDataManagePage_CategoryCache, disk.Categories.GetValueOrDefault(StorageCategory.Cache), GetCategoryColor(StorageCategory.Cache)),
                (Localized.UserDataManagePage_CategoryDiagnostics, disk.Categories.GetValueOrDefault(StorageCategory.Diagnostics), GetCategoryColor(StorageCategory.Diagnostics)),
                (Localized.UserDataManagePage_CategoryConfigResources, disk.Categories.GetValueOrDefault(StorageCategory.ConfigResources), GetCategoryColor(StorageCategory.ConfigResources)),
                (Localized.UserDataManagePage_CategorySupportingFramework, disk.Categories.GetValueOrDefault(StorageCategory.SupportingFramework), GetCategoryColor(StorageCategory.SupportingFramework)),
                (Localized.UserDataManagePage_CategoryRemoteLocalCache, disk.Categories.GetValueOrDefault(StorageCategory.RemoteCache), GetCategoryColor(StorageCategory.RemoteCache)),
                (Localized.UserDataManagePage_CategoryUnspecified, disk.Categories.GetValueOrDefault(StorageCategory.Unspecified), GetCategoryColor(StorageCategory.Unspecified)),

            };
            if (disk.HasDiskInfo)
            {
                values.Add((Localized.UserDataManagePage_CategoryOtherUsed, otherUsed, ResolveColor("Gray550", Colors.Gray)));
                values.Add((Localized.UserDataManagePage_CategoryFree, disk.FreeSize, ResolveColor("Gray200", Colors.LightGray)));
            }

            long denominator = disk.HasDiskInfo ? disk.TotalSize : Math.Max(1, disk.ManagedSize);
            var legends = values.Where(x => x.Value > 0).Index().Select(x => new ChartLegendItem
            {
                Name = x.Item.Name,
                Value = x.Item.Value,
                Color = x.Item.Color,
                ValueText = $"{FormatSize(x.Item.Value)} · {100d * x.Item.Value / denominator:0.##}%",
                WithGrayBackground = x.Index % 2 == 0
            }).ToList();
            string title = disk.IsCombined
                ? Localized.UserDataManagePage_DiskCombined
                : disk.IsUserDataDisk
                    ? Localized.UserDataManagePage_DiskUser
                    : disk.IsApplicationDisk ? Localized.UserDataManagePage_DiskApplication : Localized.UserDataManagePage_CategoryCache;
            DiskCharts.Add(new DiskChartItem
            {
                Title = string.IsNullOrWhiteSpace(disk.Name) ? title : $"{title} · {(disk.IsUserDataDisk ? MauiProgram.DataPath : disk.Name)}",
                Summary = disk.HasDiskInfo
                    ? $"{FormatSize(disk.TotalSize - disk.FreeSize)} / {FormatSize(disk.TotalSize)}"
                    : Localized.UserDataManagePage_DiskUnavailable,
                LegendItems = legends,
                Drawable = new PieDrawable(legends)
            });
        }
    }

    private Color GetCategoryColor(StorageCategory category)
    {
        return ClipElementUI.GetPaletteColor((int)category);
    }

    private static Color ResolveColor(string key, Color fallback)
    {
        return Application.Current?.Resources.TryGetValue(key, out object? value) == true && value is Color color ? color : fallback;
    }

    private static void SetItems<T>(ObservableCollection<T> target, IEnumerable<T> source)
    {
        target.Clear();
        foreach (var item in source) target.Add(item);
    }

    private void SetBusy(bool busy, string? text = null, bool showProgress = false)
    {
        BusyOverlay.IsVisible = busy;
        if (!string.IsNullOrWhiteSpace(text)) BusyLabel.Text = text;
        BusyProgressBar.IsVisible = showProgress;
        BusyProgressLabel.IsVisible = showProgress;
        if (showProgress)
        {
            BusyProgressBar.Progress = 0;
            BusyProgressLabel.Text = "0%";
        }
    }

    private void UpdateCleanupProgress(CleanupProgress progress)
    {
        double value = progress.TotalFiles == 0 ? 1 : (double)progress.ProcessedFiles / progress.TotalFiles;
        BusyProgressBar.Progress = value;
        BusyProgressLabel.Text = $"{progress.ProcessedFiles:N0} / {progress.TotalFiles:N0} · {FormatSize(progress.ProcessedBytes)} / {FormatSize(progress.TotalBytes)} · {value:P0}";
    }

    private async Task RunCleanupAsync(string name, long size, Func<CancellationToken, IProgress<CleanupProgress>, CleanupResult> cleanup)
    {
        if (_operationRunning || size <= 0) return;
        if (!(await DisplayAlertAsync(Localized._Warn, Localized.UserDataManagePage_ClearWarn(name, FormatSize(size)), Localized._Confirm, Localized._Cancel) && await DisplayAlertAsync(Localized._Warn, Localized.UserDataManagePage_ClearWarn2(name), Localized._Confirm, Localized._Cancel))) return;

        _operationRunning = true;
        SetBusy(true, $"{Localized._Processing} · {name}", true);
        try
        {
            var progress = new Progress<CleanupProgress>(UpdateCleanupProgress);
            var result = await Task.Run(() => cleanup(CancellationToken.None, progress));
            await DisplayAlertAsync(Localized._Info,
                result.FailedFiles == 0
                    ? Localized.HomePage_ProjectContextMenu_Delete_Deleted(name)
                    : Localized.HomePage_ProjectContextMenu_Delete_Fail(name, new InvalidOperationException($"{result.FailedFiles} failed to delete. {FormatSize(result.DeletedBytes)} are cleaned.")),
                Localized._OK);
            await RefreshStatsAsync();
        }
        catch (Exception ex)
        {
            Log(ex, $"Clean {name}", this);
            await DisplayAlertAsync(Localized._Error, Localized.HomePage_ProjectContextMenu_Delete_Fail(name, ex), Localized._OK);
        }
        finally
        {
            _operationRunning = false;
            if (!_isLoading) SetBusy(false);
        }
    }

    private CleanupResult DeleteCategoryFiles(StorageCategory category, CancellationToken cancellationToken, IProgress<CleanupProgress> progress)
    {
        var files = new List<(string Path, long Size)>();
        foreach (string root in GetNonOverlappingScanRoots())
        {
            ScanFiles(root, file =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (Classify(file) == category) files.Add((file, GetFileSize(file)));
            }, cancellationToken);
        }
        return DeleteFiles(files, cancellationToken, progress, $"Delete {category} file");
    }

    private CleanupResult DeleteFilesInDirectory(string path, CancellationToken cancellationToken, IProgress<CleanupProgress> progress, bool removeRoot = false)
    {
        var files = new List<(string Path, long Size)>();
        ScanFiles(path, file => files.Add((file, GetFileSize(file))), cancellationToken);
        var result = DeleteFiles(files, cancellationToken, progress, "Delete user data file");
        if (removeRoot && result.FailedFiles == 0 && Directory.Exists(path))
        {
            bool removed = RemoveEmptyDirectoryTree(path, cancellationToken);
            if (!removed) result = new CleanupResult(result.DeletedBytes, result.FailedFiles + 1);
        }
        return result;
    }

    private bool RemoveEmptyDirectoryTree(string path, CancellationToken cancellationToken)
    {
        if (!Directory.Exists(path)) return true;

        var directories = new List<string>();
        var pending = new Stack<string>();
        pending.Push(path);
        while (pending.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string directory = pending.Pop();
            try
            {
                foreach (string child in Directory.EnumerateDirectories(directory))
                {
                    if ((new DirectoryInfo(child).Attributes & FileAttributes.ReparsePoint) == 0)
                    {
                        directories.Add(child);
                        pending.Push(child);
                    }
                }
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                Log(ex, $"Inspect empty storage directory {directory}", this);
            }
        }

        foreach (string directory in directories.OrderByDescending(GetDirectoryDepth))
        {
            if (!TryDeleteEmptyDirectory(directory)) return false;
        }
        return TryDeleteEmptyDirectory(path);
    }

    private bool TryDeleteEmptyDirectory(string path)
    {
        if (!Directory.Exists(path)) return true;

        for (int attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                Directory.Delete(path, false);
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt == 4)
                {
                    Log(ex, $"Delete empty storage directory {path}", this);
                    return false;
                }
                Thread.Sleep(100 * (attempt + 1));
            }
        }
        return false;
    }

    private static int GetDirectoryDepth(string path)
        => path.Count(character => character == Path.DirectorySeparatorChar || character == Path.AltDirectorySeparatorChar);

    private CleanupResult DeleteProjectCache(IEnumerable<string> directories, CancellationToken cancellationToken, IProgress<CleanupProgress> progress)
    {
        var files = new Dictionary<string, long>(PathComparer());
        foreach (string directory in directories)
            ScanFiles(directory, file =>
            {
                if (!ProjectCachePaths.IsProjectCover(file)) files.TryAdd(file, GetFileSize(file));
            }, cancellationToken);
        return DeleteFiles(files.Select(file => (file.Key, file.Value)).ToList(), cancellationToken, progress, "Delete project cache");
    }

    private CleanupResult DeleteFiles(List<(string Path, long Size)> files, CancellationToken cancellationToken, IProgress<CleanupProgress> progress, string operation)
    {
        long deleted = 0;
        int failed = 0;
        long processed = 0;
        long total = files.Sum(x => x.Size);
        long lastReport = 0;
        progress.Report(new CleanupProgress(0, files.Count, 0, total));
        for (int i = 0; i < files.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                File.Delete(files[i].Path);
                deleted += files[i].Size;
            }
            catch (FileNotFoundException) { }
            catch (Exception ex)
            {
                failed++;
                Log(ex, $"{operation} {files[i].Path}", this);
            }
            processed += files[i].Size;
            if (i == files.Count - 1 || Environment.TickCount64 - lastReport >= 100)
            {
                progress.Report(new CleanupProgress(i + 1, files.Count, processed, total));
                lastReport = Environment.TickCount64;
            }
        }
        return new CleanupResult(deleted, failed);
    }

    private async void ClearCacheButton_Clicked(object sender, EventArgs e)
    {
        if (_lastSnapshot is null) return;
        await RunCleanupAsync(Localized.UserDataManagePage_CategoryCache,
            _lastSnapshot.CategorySizes.GetValueOrDefault(StorageCategory.Cache),
            (ct, progress) => DeleteCategoryFiles(StorageCategory.Cache, ct, progress));
    }

    private async void ClearDiagnosticsButton_Clicked(object sender, EventArgs e)
    {
        if (_lastSnapshot is null) return;
        await RunCleanupAsync(Localized.UserDataManagePage_CategoryDiagnostics,
            _lastSnapshot.CategorySizes.GetValueOrDefault(StorageCategory.Diagnostics),
            (ct, progress) => DeleteCategoryFiles(StorageCategory.Diagnostics, ct, progress));
    }

    private async void ClearSupportingFrameworkButton_Clicked(object sender, EventArgs e)
    {
        if (_lastSnapshot is null) return;
        await RunCleanupAsync(Localized.UserDataManagePage_CategorySupportingFramework,
            _lastSnapshot.CategorySizes.GetValueOrDefault(StorageCategory.SupportingFramework),
            (ct, progress) => DeleteCategoryFiles(StorageCategory.SupportingFramework, ct, progress));
    }

    private async void ClearRemoteLocalCacheButton_Clicked(object sender, EventArgs e)
    {
        if (_lastSnapshot is null) return;
        await RunCleanupAsync(Localized.UserDataManagePage_CategoryRemoteLocalCache,
            _lastSnapshot.CategorySizes.GetValueOrDefault(StorageCategory.RemoteCache),
            (ct, progress) => DeleteCategoryFiles(StorageCategory.RemoteCache, ct, progress));
    }

    private async void OnClearProjectCacheClicked(object sender, EventArgs e)
    {
        if (sender is not Button { BindingContext: ProjectDataEntry entry }) return;
        await RunCleanupAsync($"{entry.Name} · {Localized.UserDataManagePage_ProjectCache}", entry.CacheSizeInBytes,
            (ct, progress) => DeleteProjectCache(entry.CacheDirectories, ct, progress));
    }

    private async void OnClearProjectProxyClicked(object sender, EventArgs e)
    {
        if (sender is not Button { BindingContext: ProjectDataEntry entry }) return;
        await RunCleanupAsync($"{entry.Name} · {Localized.UserDataManagePage_ProjectProxy}", entry.ProxySizeInBytes,
            (ct, progress) => DeleteProjectCache(entry.ProxyDirectories, ct, progress));
    }

    private async Task OpenDirectoryAsync(string path)
    {
        Directory.CreateDirectory(path);
        if (!await FileSystemService.OpenFolderAsync(path))
            await DisplayAlertAsync(Localized._Error, Localized.UserDataManagePage_OpenActionNotSupported, Localized._OK);
    }

    private async Task<bool> ConfirmDeleteItemAsync(string name)
    {
        if (!await DisplayAlertAsync(Localized._Warn, Localized.HomePage_ProjectContextMenu_Delete_Confirm0(name), Localized._Confirm, Localized._Cancel)) return false;
        if (!await DisplayAlertAsync(Localized._Warn, Localized.HomePage_ProjectContextMenu_Delete_Confirm1(name), Localized._Confirm, Localized._Cancel)) return false;
        return await DisplayPromptAsync(Localized._Warn, Localized.HomePage_ProjectContextMenu_Delete_Confirm2Input(name), Localized._Confirm, Localized._Cancel, "no") == "yes";
    }

    private async void OnOpenItemClicked(object sender, EventArgs e)
    {
        if (sender is not Button { CommandParameter: string path } || string.IsNullOrWhiteSpace(path)) return;
        if (Directory.Exists(path))
        {
            await OpenDirectoryAsync(path);
            return;
        }
        if (File.Exists(path) && !await FileSystemService.ShowFileInFolderAsync(path))
            await DisplayAlertAsync(Localized._Error, Localized.UserDataManagePage_OpenActionNotSupported, Localized._OK);
    }

    private async void OnDeleteDraftItemClicked(object sender, EventArgs e)
    {
        if (sender is not Button { BindingContext: ProjectDataEntry entry } || !await ConfirmDeleteItemAsync(entry.Name)) return;
        await DeleteAndRefreshAsync(entry.Name,
            progress => DeleteFilesInDirectory(entry.FullPath, CancellationToken.None, progress, true));
    }

    private async void OnDeleteAssetItemClicked(object sender, EventArgs e)
    {
        if (sender is not Button { BindingContext: UserDataEntry entry } || !await ConfirmDeleteItemAsync(entry.Name)) return;
        await DeleteAndRefreshAsync(entry.Name, async progress =>
        {
            if (string.IsNullOrWhiteSpace(entry.AssetId)) throw new InvalidOperationException(Localized.AssetPage_Info);
            progress.Report(new CleanupProgress(0, 1, 0, entry.SizeInBytes));
            var client = LocalAssetLibrary.Client;
            await LocalAssetLibrary.ManageAsync(client, new()
            {
                Operation = projectFrameCut.Editing.AssetLibraryOperation.Remove, AssetId = entry.AssetId, DeleteFile = true
            });
            await LocalAssetLibrary.RefreshAsync(client);
            AssetsLibraryPage.RefreshAssets();
            progress.Report(new CleanupProgress(1, 1, entry.SizeInBytes, entry.SizeInBytes));
            return new CleanupResult(entry.SizeInBytes, 0);
        });
    }

    private async void OnDeleteTemplateItemClicked(object sender, EventArgs e)
    {
        if (sender is not Button { BindingContext: UserDataEntry entry } || !await ConfirmDeleteItemAsync(entry.Name)) return;
        await DeleteAndRefreshAsync(entry.Name, progress => RunTrackedAction(entry.SizeInBytes, progress,
            () => { if (File.Exists(entry.FullPath)) File.Delete(entry.FullPath); }));
    }

    private async void OnDeletePluginItemClicked(object sender, EventArgs e)
    {
        if (sender is not Button { BindingContext: UserDataEntry entry } || !await ConfirmDeleteItemAsync(entry.Name)) return;
        await DeleteAndRefreshAsync(entry.Name, progress =>
        {
            var result = DeleteFilesInDirectory(entry.FullPath, CancellationToken.None, progress, true);
            string path = Path.Combine(MauiProgram.BasicDataPath, "plugins.json");
            if (File.Exists(path))
            {
                var items = System.Text.Json.JsonSerializer.Deserialize<List<PluginService.PluginItem>>(File.ReadAllText(path)) ?? [];
                items = items.Where(x => x.Id != entry.Name).ToList();
                string json = System.Text.Json.JsonSerializer.Serialize(items);
                File.WriteAllText(path, json);
                File.WriteAllText(Path.Combine(MauiProgram.BasicDataPath, "Plugins.json"), json);
            }
            return result;
        });
    }

    private CleanupResult RunTrackedAction(long size, IProgress<CleanupProgress> progress, Action action)
    {
        progress.Report(new CleanupProgress(0, 1, 0, size));
        action();
        progress.Report(new CleanupProgress(1, 1, size, size));
        return new CleanupResult(size, 0);
    }

    private Task DeleteAndRefreshAsync(string name, Func<IProgress<CleanupProgress>, CleanupResult> action)
        => DeleteAndRefreshAsync(name, progress => Task.Run(() => action(progress)));

    private async Task DeleteAndRefreshAsync(string name, Func<IProgress<CleanupProgress>, Task<CleanupResult>> action)
    {
        if (_operationRunning) return;
        _operationRunning = true;
        SetBusy(true, $"{Localized._Processing} · {name}", true);
        try
        {
            var progress = new Progress<CleanupProgress>(UpdateCleanupProgress);
            await action(progress);
            await RefreshStatsAsync();
        }
        catch (Exception ex)
        {
            Log(ex, $"Delete {name}", this);
            await DisplayAlertAsync(Localized._Error, Localized._ExceptionTemplate(ex), Localized._OK);
        }
        finally
        {
            _operationRunning = false;
            if (!_isLoading) SetBusy(false);
        }
    }

    private void ScanFiles(string root, Action<string> action, CancellationToken cancellationToken)
    {
        if (!Directory.Exists(root)) return;
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string dir = pending.Pop();
            try
            {
                foreach (string file in Directory.EnumerateFiles(dir)) action(file);
                foreach (string child in Directory.EnumerateDirectories(dir))
                {
                    try
                    {
                        if ((new DirectoryInfo(child).Attributes & FileAttributes.ReparsePoint) == 0) pending.Push(child);
                    }
                    catch (Exception ex) { Log(ex, $"Inspect storage directory {child}", this); }
                }
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                Log(ex, $"Scan storage directory {dir}", this);
            }
        }
    }

    private long GetDirectorySize(string path, CancellationToken cancellationToken)
    {
        long size = 0;
        ScanFiles(path, file => size += GetFileSize(file), cancellationToken);
        return size;
    }

    private long GetFileSize(string path)
    {
        try { return File.Exists(path) ? new FileInfo(path).Length : 0; }
        catch (FileNotFoundException) { return 0; }
        catch (DirectoryNotFoundException) { return 0; }
        catch (Exception ex)
        {
            Log(ex, $"Read storage file {path}", this);
            return 0;
        }
    }

    private IEnumerable<string> GetDirectoriesSafe(string path)
    {
        try { return Directory.Exists(path) ? Directory.GetDirectories(path) : []; }
        catch (Exception ex)
        {
            Log(ex, $"Enumerate storage directories {path}", this);
            return [];
        }
    }

    private IEnumerable<string> GetFilesSafe(string path, string pattern, SearchOption option)
    {
        try { return Directory.Exists(path) ? Directory.GetFiles(path, pattern, option) : []; }
        catch (Exception ex)
        {
            Log(ex, $"Enumerate storage files {path}", this);
            return [];
        }
    }

    private string NormalizePath(string path)
    {
        string full = Path.GetFullPath(path);
        string root = Path.GetPathRoot(full) ?? string.Empty;
        return full.Length > root.Length ? full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) : full;
    }

    private bool IsUnder(string path, string root)
        => !string.IsNullOrWhiteSpace(path) && !string.IsNullOrWhiteSpace(root) && ProjectCachePaths.IsUnder(path, root);

    private StringComparer PathComparer() => OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private static string FormatSize(long bytes)
    {
        double value = Math.Max(0, bytes);
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        int idx = 0;
        while (value >= 1024 && idx < units.Length - 1)
        {
            value /= 1024;
            idx++;
        }
        return $"{value.ToString("0.##", CultureInfo.InvariantCulture)} {units[idx]}";
    }
}
