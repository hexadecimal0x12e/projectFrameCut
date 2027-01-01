using projectFrameCut.Editing;
using projectFrameCut.Render.Plugin;
using projectFrameCut.Render.RenderAPIBase.EffectAndMixture;
using projectFrameCut.Render.RenderAPIBase.Resources;
using projectFrameCut.Services;
using projectFrameCut.Template;
using projectFrameCut.ViewModels;
using System.Diagnostics;
using System.Text;
using Path = System.IO.Path;

namespace projectFrameCut;

public partial class ResourcesPage : ContentPage
{
    private const int FolderItemWidth = 260;
    private const int TileItemWidth = 180;
    private const int GridItemSpacing = 8;
    private const double CompactDetailsThreshold = 700;

    private ProjectResourceBrowserViewModel? _viewModel;
    private ProjectResourceClient? _client;
    private readonly DraftPage? _hostDraftPage;
    private bool _embeddedInitialized;
    private bool _suppressLibraryChanged;
    private bool _loading;
    private int _folderSpan = 3;
    private bool _folderGridRebuildScheduled;
    private bool? _isDetailsCompact;
    private readonly BackButtonBehavior _folderBackBehavior;
    private CancellationTokenSource? _searchDebounce;
    private Guid? _lastTappedResourceId;

    private bool IsEmbedded => _hostDraftPage is not null;
    private Page HostPage => (Page?)_hostDraftPage ?? this;
    private INavigation HostNavigation => _hostDraftPage?.Navigation ?? Navigation;

    public ResourcesPage()
    {
        InitializeComponent();
        _folderBackBehavior = new BackButtonBehavior
        {
            Command = new Command(async () => await HandleShellBackAsync())
        };
        if (DeviceInfo.Idiom != DeviceIdiom.Desktop)
        {
            ToolbarItems.Remove(AddDirectoryToolbarItem);
            EmbeddedAddDirectoryButton.IsVisible = false;
        }
    }

    internal ResourcesPage(DraftPage hostDraftPage) : this()
    {
        _hostDraftPage = hostDraftPage ?? throw new ArgumentNullException(nameof(hostDraftPage));
    }

    internal View ExtractEmbeddedContent()
    {
        var content = RootLayout;
        if (ReferenceEquals(Content, content)) Content = null;
        return content;
    }

    internal async Task EnsureEmbeddedInitializedAsync()
    {
        if (!IsEmbedded || _hostDraftPage is null || _embeddedInitialized || _loading) return;
        var editing = _hostDraftPage.EditingClient;
        if (editing is null) return;
        _loading = true;
        try
        {
            await ProjectResourceMigration.EnsureAsync(_hostDraftPage);
            _client = new(editing);
            if (!_hostDraftPage.IsReadonly)
            {
                try
                {
                    await _client.SetHistoryEnabledAsync("project", enabled: true);
                }
                catch (Exception ex)
                {
                    Shared.Logger.Log(ex, "Enable project resource library history");
                }
            }
            _viewModel = new(_client, isEmbedded: true);
            _viewModel.Folders.CollectionChanged += (_, _) => ScheduleRebuildFolderGrid();
            _viewModel.PropertyChanged += OnViewModelPropertyChanged;
            BindingContext = _viewModel;
            RootLayout.BindingContext = _viewModel;
            UpdateFolderSpan();
            RebuildFolderGrid();
            await _viewModel.InitializeEmbeddedAsync(BuildEmbeddedSourcesConfig(_client));
            SyncLibraryPickerSelection();
            await _viewModel.ReloadAsync();
            ScheduleRebuildFolderGrid();
            _embeddedInitialized = true;
        }
        catch (Exception ex)
        {
            Shared.Logger.Log(ex, "Initialize embedded project resource view");
            if (_viewModel is not null) _viewModel.Status = ex.Message;
            await HostPage.DisplayAlertAsync(Localized._Error, ex.Message, Localized._OK);
        }
        finally { _loading = false; }
    }

    internal async ValueTask DisposeEmbeddedAsync()
    {
        _searchDebounce?.Cancel();
        if (_viewModel is not null)
        {
            await _viewModel.DisposeAsync();
        }
    }

    private EmbeddedResourceSourcesConfig BuildEmbeddedSourcesConfig(ProjectResourceClient projectClient)
    {
        var draft = _hostDraftPage!;
        var localGlobalClient = draft.IsRemoteProject && !draft.CanReferenceLocalAssets
            ? new ProjectResourceClient(LocalProjectResources.Editing)
            : null;
        var remoteSources = MauiProgram.ShowRemoteSources ? RemoteSources.Read() : [];
        return new EmbeddedResourceSourcesConfig(
            ProjectClient: projectClient,
            IsProjectReadOnly: draft.IsReadonly,
            IsRemoteProject: draft.IsRemoteProject,
            CanReferenceLocalAssets: draft.CanReferenceLocalAssets,
            RemoteServerId: draft.RemoteSession?.ServerId,
            RemoteCacheServerId: draft.RemoteSession?.CacheServerId,
            RemoteServerName: draft.RemoteSession?.ServerName,
            LocalGlobalClient: localGlobalClient,
            RemoteSources: remoteSources,
            ConnectRemoteAsync: ConnectRemoteResourcesAsync);
    }

    private static async Task<(ProjectResourceClient Client, IAsyncDisposable Owner)> ConnectRemoteResourcesAsync(
        RemoteSource source, CancellationToken ct)
    {
        var connection = await RemoteSources.ConnectAsync(source, ct).ConfigureAwait(false);
        var clientId = $"resources-{Guid.NewGuid():N}";
        var editing = new EditingClient(connection.Connect("editing", clientId), clientId);
        return (new ProjectResourceClient(editing), editing);
    }

    private void SyncLibraryPickerSelection()
    {
        if (_viewModel is null) return;
        _suppressLibraryChanged = true;
        try
        {
            LibraryPicker.SelectedIndex = _viewModel.SelectedLibrary is null
                ? -1
                : Math.Max(0, _viewModel.Libraries.IndexOf(_viewModel.SelectedLibrary));
        }
        finally { _suppressLibraryChanged = false; }
    }

    private void NotifyEmbeddedProjectResourcesChanged(ProjectResourceLibraryViewModel? library)
    {
        if (IsEmbedded && library?.IsProjectTarget == true)
            _hostDraftPage?.OnEmbeddedProjectResourcesChanged();
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        if (IsEmbedded || _viewModel is not null) return;
        _loading = true;
        try
        {
            var draft = Shell.Current?.Navigation?.NavigationStack?.OfType<DraftPage>().LastOrDefault();
            EditingClient? editing = draft?.EditingClient;
            if (editing is not null) await ProjectResourceMigration.EnsureAsync(draft!);
            if (editing is null)
            {
                try { editing = EditingRpcBootstrap.Client; }
                catch (InvalidOperationException) { }
            }
            editing ??= LocalProjectResources.Editing;
            if (draft is null) await ProjectResourceMigration.EnsureAsync(editing);
            _client = new(editing);
            _viewModel = new(_client);
            _viewModel.Folders.CollectionChanged += (_, _) => ScheduleRebuildFolderGrid();
            _viewModel.PropertyChanged += OnViewModelPropertyChanged;
            BindingContext = _viewModel;
            UpdateBackButtonBehavior();
            UpdateFolderSpan();
            RebuildFolderGrid();
            await _viewModel.InitializeAsync();
            SyncLibraryPickerSelection();
            await _viewModel.ReloadAsync();
            ScheduleRebuildFolderGrid();
        }
        catch (Exception ex)
        {
            Shared.Logger.Log(ex, "Initialize project resource page");
            await HostPage.DisplayAlertAsync(Localized._Error, ex.Message, Localized._OK);
        }
        finally { _loading = false; }
    }

    protected override void OnDisappearing()
    {
        _searchDebounce?.Cancel();
        base.OnDisappearing();
    }

    protected override bool OnBackButtonPressed()
    {
        if (_viewModel?.IsFolderLevel == true)
        {
            _ = RunAsync(async () => await _viewModel.GoRootAsync());
            return true;
        }
        return base.OnBackButtonPressed();
    }

    private void OnViewModelPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ProjectResourceBrowserViewModel.IsFolderLevel) or nameof(ProjectResourceBrowserViewModel.IsRootLevel))
        {
            Dispatcher.Dispatch(UpdateBackButtonBehavior);
        }
        else if (e.PropertyName is nameof(ProjectResourceBrowserViewModel.CanOpenSelectedResource)
            or nameof(ProjectResourceBrowserViewModel.ShowAddToProjectAction)
            or nameof(ProjectResourceBrowserViewModel.HasSelection))
        {
            Dispatcher.Dispatch(() => ApplyDetailsPanelLayout(force: true));
        }
    }

    private void OnDetailsPanelSizeChanged(object? sender, EventArgs e) => ApplyDetailsPanelLayout(force: false);

    private void ApplyDetailsPanelLayout(bool force)
    {
        var width = DetailsPanelBorder.Width > 0 ? DetailsPanelBorder.Width : Width;
        var isCompact = DeviceInfo.Current.Idiom == DeviceIdiom.Phone || (width > 0 && width < CompactDetailsThreshold);
        if (!force && _isDetailsCompact == isCompact) return;
        _isDetailsCompact = isCompact;

        if (isCompact)
        {
            DetailsPanelBorder.Padding = new Thickness(12);
            DetailsPanelBorder.MaximumHeightRequest = 340;
            DetailsLayoutGrid.ColumnSpacing = 0;
            DetailsPreviewBox.IsVisible = false;

            Grid.SetRow(DetailsMetadataScroll, 0);
            Grid.SetColumn(DetailsMetadataScroll, 0);
            Grid.SetColumnSpan(DetailsMetadataScroll, 3);

            // Spread metadata horizontally: Type+Size on Row 0, Modified on Row 1, Id on Row 2
            Grid.SetRow(MetaModifiedLabel, 1);
            Grid.SetColumn(MetaModifiedLabel, 0);
            Grid.SetRow(MetaModifiedValue, 1);
            Grid.SetColumn(MetaModifiedValue, 1);
            Grid.SetColumnSpan(MetaModifiedValue, 3);

            Grid.SetRow(MetaIdLabel, 2);
            Grid.SetColumn(MetaIdLabel, 0);
            Grid.SetRow(MetaIdValue, 2);
            Grid.SetColumn(MetaIdValue, 1);
            Grid.SetColumnSpan(MetaIdValue, 3);

            // Move action buttons to bottom as a 2-column horizontal grid
            Grid.SetRow(DetailsActionsGrid, 1);
            Grid.SetColumn(DetailsActionsGrid, 0);
            Grid.SetColumnSpan(DetailsActionsGrid, 3);
            DetailsActionsGrid.HorizontalOptions = LayoutOptions.Fill;
            DetailsActionsGrid.ColumnDefinitions = [new ColumnDefinition(GridLength.Star), new ColumnDefinition(GridLength.Star)];

            AddToProjectButton.MinimumWidthRequest = 0;
            OpenResourceButton.MinimumWidthRequest = 0;
            var visibleButtons = new List<Button>();
            if (_viewModel?.ShowAddToProjectAction == true) visibleButtons.Add(AddToProjectButton);
            if (_viewModel?.CanOpenSelectedResource == true) visibleButtons.Add(OpenResourceButton);
            visibleButtons.Add(RenameResourceButton);
            visibleButtons.Add(ExportResourceButton);
            visibleButtons.Add(MoreActionsButton);

            var actionRows = (visibleButtons.Count + 1) / 2;
            DetailsActionsGrid.RowDefinitions = new RowDefinitionCollection(
                Enumerable.Range(0, actionRows).Select(_ => new RowDefinition(GridLength.Auto)).ToArray());
            for (int i = 0; i < visibleButtons.Count; i++)
            {
                bool isLastOdd = i == visibleButtons.Count - 1 && visibleButtons.Count % 2 == 1;
                Grid.SetRow(visibleButtons[i], i / 2);
                Grid.SetColumn(visibleButtons[i], i % 2);
                Grid.SetColumnSpan(visibleButtons[i], isLastOdd ? 2 : 1);
            }
        }
        else
        {
            DetailsPanelBorder.Padding = new Thickness(16);
            DetailsPanelBorder.MaximumHeightRequest = 260;
            DetailsLayoutGrid.ColumnSpacing = 16;
            DetailsPreviewBox.IsVisible = true;

            Grid.SetRow(DetailsMetadataScroll, 0);
            Grid.SetColumn(DetailsMetadataScroll, 1);
            Grid.SetColumnSpan(DetailsMetadataScroll, 1);

            Grid.SetRow(MetaModifiedLabel, 1);
            Grid.SetColumn(MetaModifiedLabel, 0);
            Grid.SetRow(MetaModifiedValue, 1);
            Grid.SetColumn(MetaModifiedValue, 1);
            Grid.SetColumnSpan(MetaModifiedValue, 1);

            Grid.SetRow(MetaIdLabel, 1);
            Grid.SetColumn(MetaIdLabel, 2);
            Grid.SetRow(MetaIdValue, 1);
            Grid.SetColumn(MetaIdValue, 3);
            Grid.SetColumnSpan(MetaIdValue, 1);

            Grid.SetRow(DetailsActionsGrid, 0);
            Grid.SetColumn(DetailsActionsGrid, 2);
            Grid.SetColumnSpan(DetailsActionsGrid, 1);
            DetailsActionsGrid.HorizontalOptions = LayoutOptions.End;
            DetailsActionsGrid.ColumnDefinitions = [new ColumnDefinition(GridLength.Star)];
            DetailsActionsGrid.RowDefinitions = [new RowDefinition(GridLength.Auto), new RowDefinition(GridLength.Auto), new RowDefinition(GridLength.Auto), new RowDefinition(GridLength.Auto), new RowDefinition(GridLength.Auto)];

            AddToProjectButton.MinimumWidthRequest = 150;
            OpenResourceButton.MinimumWidthRequest = 150;
            Grid.SetRow(AddToProjectButton, 0); Grid.SetColumn(AddToProjectButton, 0); Grid.SetColumnSpan(AddToProjectButton, 1);
            Grid.SetRow(OpenResourceButton, 1); Grid.SetColumn(OpenResourceButton, 0); Grid.SetColumnSpan(OpenResourceButton, 1);
            Grid.SetRow(RenameResourceButton, 2); Grid.SetColumn(RenameResourceButton, 0); Grid.SetColumnSpan(RenameResourceButton, 1);
            Grid.SetRow(ExportResourceButton, 3); Grid.SetColumn(ExportResourceButton, 0); Grid.SetColumnSpan(ExportResourceButton, 1);
            Grid.SetRow(MoreActionsButton, 4); Grid.SetColumn(MoreActionsButton, 0); Grid.SetColumnSpan(MoreActionsButton, 1);
        }
    }

    private void UpdateBackButtonBehavior()
    {
        if (IsEmbedded) return;
        Shell.SetBackButtonBehavior(this, _viewModel?.IsFolderLevel == true ? _folderBackBehavior : null);
    }

    private async Task HandleShellBackAsync()
    {
        if (_viewModel?.IsFolderLevel == true)
        {
            await RunAsync(async () => await _viewModel.GoRootAsync());
            return;
        }
        if (IsEmbedded) return;
        if (Navigation.NavigationStack.Count > 1)
            await Navigation.PopAsync();
        else if (Shell.Current is not null)
            await Shell.Current.GoToAsync("..");
    }

    private async Task RunAsync(Func<Task> action)
    {
        if (_loading || _client is null || _viewModel is null) return;
        _loading = true;
        try { await action(); }
        catch (Exception ex)
        {
            Shared.Logger.Log(ex, "Project resource operation");
            if (_viewModel is not null) _viewModel.Status = ex.Message;
            await HostPage.DisplayAlertAsync(Localized._Error, ex.Message, Localized._OK);
        }
        finally { _loading = false; }
    }

    private void OnFolderListSizeChanged(object? sender, EventArgs e)
    {
        if (UpdateFolderSpan()) ScheduleRebuildFolderGrid();
    }

    private void ScheduleRebuildFolderGrid()
    {
        if (_folderGridRebuildScheduled) return;
        _folderGridRebuildScheduled = true;
        Dispatcher.Dispatch(() =>
        {
            _folderGridRebuildScheduled = false;
            RebuildFolderGrid();
        });
    }

    private bool UpdateFolderSpan()
    {
        if (FolderScrollView.Width <= 0) return false;
        var span = Math.Max(1, (int)((FolderScrollView.Width + GridItemSpacing) / (FolderItemWidth + GridItemSpacing)));
        if (_folderSpan == span) return false;
        _folderSpan = span;
        return true;
    }

    private void RebuildFolderGrid()
    {
        if (_viewModel is null) return;
        if (!Resources.TryGetValue("FolderCardTemplate", out var resource) || resource is not DataTemplate template) return;

        FolderGrid.Children.Clear();
        FolderGrid.RowDefinitions.Clear();
        FolderGrid.ColumnDefinitions.Clear();

        var folders = _viewModel.Folders;
        if (folders.Count == 0) return;

        var span = Math.Max(1, _folderSpan);
        for (int c = 0; c < span; c++)
            FolderGrid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));

        var rows = (folders.Count + span - 1) / span;
        for (int r = 0; r < rows; r++)
            FolderGrid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));

        for (int i = 0; i < folders.Count; i++)
        {
            if (template.CreateContent() is not View card) continue;
            card.BindingContext = folders[i];
            FolderGrid.Add(card, i % span, i / span);
        }
    }

    private void OnTileListSizeChanged(object? sender, EventArgs e)
    {
        if (ResourceTileList.Width <= 0) return;
        var span = Math.Max(2, (int)((ResourceTileList.Width + GridItemSpacing) / (TileItemWidth + GridItemSpacing)));
        if (ResourceTileGridLayout.Span != span) ResourceTileGridLayout.Span = span;
    }

    private void ResourceItem_Loaded(object? sender, EventArgs e)
    {
        if (sender is not Border border) return;
        if (border.BindingContext is not ProjectResourceItemViewModel currentItem) return;

#if WINDOWS || MACCATALYST
        var existingTaps = border.GestureRecognizers.OfType<TapGestureRecognizer>().ToList();
        foreach (var gesture in existingTaps) border.GestureRecognizers.Remove(gesture);

        var rightClick = new TapGestureRecognizer { NumberOfTapsRequired = 1, Buttons = ButtonsMask.Secondary };
        rightClick.Tapped += async (_, _) =>
        {
            if (border.BindingContext is ProjectResourceItemViewModel item)
            {
                await ShowItemContextMenuAsync(item);
            }
        };

        var doubleClick = new TapGestureRecognizer { NumberOfTapsRequired = 2, Buttons = ButtonsMask.Primary };
        doubleClick.Tapped += async (_, _) =>
        {
            if (border.BindingContext is ProjectResourceItemViewModel item && (IsEmbedded || item.CanOpen))
            {
                await RunAsync(async () =>
                {
                    if (_viewModel is null) return;
                    _viewModel.SelectedResource = item;
                    await _viewModel.LoadPreviewAsync(item);
                    if (IsEmbedded) await AddEmbeddedResourceToProjectOnDoubleClickAsync(item);
                    else await OpenResourceAsync(item);
                });
            }
        };

        border.GestureRecognizers.Add(rightClick);
        border.GestureRecognizers.Add(doubleClick);
#elif ANDROID || IOS
        var existingPointers = border.GestureRecognizers.OfType<PointerGestureRecognizer>().ToList();
        foreach (var gesture in existingPointers) border.GestureRecognizers.Remove(gesture);

        var pointerGesture = new PointerGestureRecognizer();
        DateTime pointerDownTime = DateTime.MinValue;
        pointerGesture.PointerPressed += (_, _) => pointerDownTime = DateTime.Now;
        pointerGesture.PointerReleased += async (_, _) =>
        {
            var duration = (DateTime.Now - pointerDownTime).TotalMilliseconds;
            if (border.BindingContext is not ProjectResourceItemViewModel item) return;

            if (duration >= 500)
            {
                await ShowItemContextMenuAsync(item);
                return;
            }

            if (_lastTappedResourceId == item.Id && (IsEmbedded || item.CanOpen))
            {
                await RunAsync(async () =>
                {
                    if (_viewModel is null) return;
                    _viewModel.SelectedResource = item;
                    await _viewModel.LoadPreviewAsync(item);
                    if (IsEmbedded) await AddEmbeddedResourceToProjectOnDoubleClickAsync(item);
                    else await OpenResourceAsync(item);
                });
            }
            else
            {
                _lastTappedResourceId = item.Id;
                if (_viewModel is not null) _viewModel.SelectedResource = item;
            }
        };
        border.GestureRecognizers.Add(pointerGesture);
#endif

        ToolTipProperties.SetText(border, currentItem.CanOpen ? currentItem.ActionHint : null);
    }

    private async Task ShowItemContextMenuAsync(ProjectResourceItemViewModel item)
    {
        if (_viewModel is null) return;
        _viewModel.SelectedResource = item;
        await _viewModel.LoadPreviewAsync(item);
        await ShowResourceActionsMenuAsync(item, includePrimary: true);
    }

    private async void OnMoreActionsClicked(object? sender, EventArgs e)
    {
        if (_viewModel?.SelectedResource is not { } item) return;
        await ShowResourceActionsMenuAsync(item, includePrimary: false);
    }

    private async Task ShowResourceActionsMenuAsync(ProjectResourceItemViewModel item, bool includePrimary)
    {
        if (_viewModel is null) return;

        var actions = new List<string>();
        if (includePrimary && _viewModel.CanAddSelectedToProject) actions.Add(Localized.ResourcesPage_AddToProject);
        if (includePrimary && item.CanOpen) actions.Add(Localized.ResourcesPage_OpenSelected);
        if (includePrimary && _viewModel.CanWrite) actions.Add(Localized.ResourcesPage_Rename);
        if (_viewModel.CanWrite)
        {
            actions.Add(Localized.ResourcesPage_Duplicate);
            actions.Add(Localized.ResourcesPage_UpdateContent);
            if (!includePrimary) actions.Add(Localized.ResourcesPage_Delete);
        }
        bool hasTransferTargets = _viewModel.SelectedLibrary is { } current
            && _viewModel.Libraries.Any(library => !ReferenceEquals(library, current) && library.EffectiveCanWrite);
        if (hasTransferTargets && !_viewModel.ShowAddToProjectAction)
            actions.Add(Localized.ResourcesPage_Transfer);
        if (includePrimary) actions.Add(Localized.ResourcesPage_Export);

        string? destructive = includePrimary && _viewModel.CanWrite
            ? Localized.ResourcesPage_Delete
            : null;

        var choice = await HostPage.DisplayActionSheetAsync(item.Name, Localized._Cancel, destructive, actions.ToArray());
        if (string.IsNullOrEmpty(choice) || choice == Localized._Cancel) return;

        if (choice == Localized.ResourcesPage_AddToProject)
            await RunAsync(() => AddResourceToProjectAsync(item));
        else if (choice == Localized.ResourcesPage_OpenSelected)
            await RunAsync(() => OpenResourceAsync(item));
        else if (choice == Localized.ResourcesPage_Rename)
            await RunAsync(() => RenameResourceAsync(item));
        else if (choice == Localized.ResourcesPage_Duplicate)
            await RunAsync(() => DuplicateResourceAsync(item));
        else if (choice == Localized.ResourcesPage_UpdateContent)
            await RunAsync(() => UpdateContentAsync(item));
        else if (choice == Localized.ResourcesPage_Transfer)
            await RunAsync(() => TransferResourceAsync(item));
        else if (choice == Localized.ResourcesPage_Export)
            await RunAsync(() => ExportResourceAsync(item));
        else if (choice == Localized.ResourcesPage_Delete)
            await RunAsync(() => DeleteResourceAsync(item));
    }

    private async void OnAddToProjectClicked(object? sender, EventArgs e) => await RunAsync(async () =>
    {
        if (_viewModel?.SelectedResource is not { } item) return;
        await AddResourceToProjectAsync(item);
    });

    private async Task AddResourceToProjectAsync(ProjectResourceItemViewModel item)
    {
        if (_viewModel?.SelectedLibrary is not { } source || _viewModel.ProjectLibrary is not { } target) return;
        if (source.IsProjectTarget || !target.EffectiveCanWrite) return;

        if (await TryAddDirectSourceResourceAsync(item))
            return;

        var sourceClient = await _viewModel.GetClientAsync(source);
        var projectClient = await _viewModel.GetClientAsync(target);
        var targetRevision = (await projectClient.ListLibrariesAsync())
            .FirstOrDefault(library => string.Equals(library.Scope, target.Scope, StringComparison.OrdinalIgnoreCase))?.Revision
            ?? target.Info.Revision;

        bool linked = false;
        if (source.CanLinkToProject)
        {
            try
            {
                var updated = await projectClient.LinkFromGlobalAsync(item.Id, targetRevision);
                target.Info.Revision = updated.Revision;
                linked = true;
            }
            catch (Exception ex)
            {
                Shared.Logger.Log(ex, $"Link resource '{item.Name}' from '{source.DisplayName}' failed; falling back to copy");
            }
        }

        if (!linked)
        {
            var bytes = await sourceClient.DownloadPackageAsync(source.Scope, item.Id, item.Record.ContentHash);
            var latestRevision = (await projectClient.ListLibrariesAsync())
                .FirstOrDefault(library => string.Equals(library.Scope, target.Scope, StringComparison.OrdinalIgnoreCase))?.Revision
                ?? targetRevision;
            await projectClient.UploadAsync(new()
            {
                Scope = target.Scope,
                Kind = item.Kind,
                Name = item.Name,
                Description = item.Record.Description,
                ExpectedRevision = latestRevision,
                Origin = $"copy:{source.SourceTag}"
            }, bytes);
        }

        _viewModel.Status = linked
            ? Localized.ResourcesPage_AddToProject_Linked(item.Name)
            : Localized.ResourcesPage_AddToProject_Copied(item.Name);
        NotifyEmbeddedProjectResourcesChanged(target);
    }

    private async void OnLibraryChanged(object? sender, EventArgs e)
    {
        if (_suppressLibraryChanged) return;
        await RunAsync(async () =>
        {
            if (_viewModel is null || LibraryPicker.SelectedIndex < 0 || LibraryPicker.SelectedIndex >= _viewModel.Libraries.Count) return;
            await _viewModel.SelectLibraryAsync(_viewModel.Libraries[LibraryPicker.SelectedIndex]);
        });
    }

    private async void OnRefreshClicked(object? sender, EventArgs e) => await RunAsync(async () =>
    {
        if (_viewModel is null || _client is null) return;
        if (IsEmbedded)
        {
            await _viewModel.InitializeEmbeddedAsync(BuildEmbeddedSourcesConfig(_client));
            SyncLibraryPickerSelection();
            if (_viewModel.CanWrite)
            {
                var result = await _viewModel.ScanAsync();
                if (result.Errors.Count > 0)
                    await HostPage.DisplayAlertAsync(Localized.ResourcesPage_ScanLibrary, string.Join(Environment.NewLine, result.Errors), Localized._OK);
                NotifyEmbeddedProjectResourcesChanged(_viewModel.SelectedLibrary);
            }
        }
        else if (_viewModel.CanWrite)
        {
            await _viewModel.InitializeAsync();
            var result = await _viewModel.ScanAsync();
            if (result.Errors.Count > 0)
                await HostPage.DisplayAlertAsync(Localized.ResourcesPage_ScanLibrary, string.Join(Environment.NewLine, result.Errors), Localized._OK);
            SyncLibraryPickerSelection();
        }
        await _viewModel.ReloadAsync();
    });

    private async void OnAddDirectoryClicked(object? sender, EventArgs e) => await RunAsync(async () =>
    {
        if (_viewModel is null || !_viewModel.CanWrite) return;
        var copyLabel = Localized.ResourcesPage_AddDirectory_Copy;
        var linkLabel = Localized.ResourcesPage_AddDirectory_Link;
        var mode = await HostPage.DisplayActionSheetAsync(Localized.ResourcesPage_AddDirectory_Title, Localized._Cancel, null, copyLabel, linkLabel);
        if (mode != copyLabel && mode != linkLabel) return;
        var path = await FileSystemService.PickFolderAsync();
        if (string.IsNullOrWhiteSpace(path)) return;
        var result = await _viewModel.RegisterDirectoryAsync(path, mode == copyLabel ? "copy" : "link");
        await _viewModel.ReloadAsync();
        NotifyEmbeddedProjectResourcesChanged(_viewModel.SelectedLibrary);
        if (result.Errors.Count > 0)
            await HostPage.DisplayAlertAsync(Localized.ResourcesPage_AddDirectory_Title, string.Join(Environment.NewLine, result.Errors.Take(10)), Localized._OK);
    });

    private async void OnFolderCardTapped(object? sender, TappedEventArgs e)
    {
        if (_viewModel is null || _loading) return;
        if ((sender as BindableObject)?.BindingContext is not ProjectResourceFolderViewModel folder) return;
        await RunAsync(async () => await _viewModel.EnterFolderAsync(folder));
    }

    private async void OnBackClicked(object? sender, EventArgs e) => await RunAsync(async () =>
    {
        if (_viewModel is not null) await _viewModel.GoRootAsync();
    });

    private async void OnRootClicked(object? sender, EventArgs e) => await RunAsync(async () =>
    {
        if (_viewModel is not null) await _viewModel.GoRootAsync();
    });

    private void OnTileViewClicked(object? sender, EventArgs e)
    {
        if (_viewModel is not null) _viewModel.IsTileView = true;
    }

    private void OnDetailViewClicked(object? sender, EventArgs e)
    {
        if (_viewModel is not null) _viewModel.IsTileView = false;
    }

    private async void OnSearchTextChanged(object? sender, TextChangedEventArgs e)
    {
        if (_viewModel is null || !_viewModel.IsFolderLevel) return;
        _searchDebounce?.Cancel();
        var cts = new CancellationTokenSource();
        _searchDebounce = cts;
        try
        {
            await Task.Delay(250, cts.Token);
            if (!cts.IsCancellationRequested)
                await RunAsync(async () => await _viewModel.LoadItemsAsync());
        }
        catch (TaskCanceledException) { }
    }

    private async void OnSearchPressed(object? sender, EventArgs e)
    {
        _searchDebounce?.Cancel();
        await RunAsync(async () =>
        {
            if (_viewModel is not null) await _viewModel.LoadItemsAsync();
        });
    }

    private async void OnFilterChanged(object? sender, EventArgs e) => await RunAsync(async () =>
    {
        if (_viewModel is null) return;
        _viewModel.SortIndex = SortPicker.SelectedIndex;
        await _viewModel.LoadItemsAsync();
    });

    private async void OnResourceSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_viewModel is null) return;
        _viewModel.SelectedResource = e.CurrentSelection.FirstOrDefault() as ProjectResourceItemViewModel;
        if (_viewModel.SelectedResource is not { } item) return;
        await _viewModel.LoadPreviewAsync(item);
    }

    private async void OnPreviewDoubleTapped(object? sender, TappedEventArgs e) => await RunAsync(async () =>
    {
        if (_viewModel?.SelectedResource is not { } item) return;
        if (IsEmbedded) await AddEmbeddedResourceToProjectOnDoubleClickAsync(item);
        else if (item.CanOpen) await OpenResourceAsync(item);
    });

    private async Task AddEmbeddedResourceToProjectOnDoubleClickAsync(ProjectResourceItemViewModel item)
    {
        if (_hostDraftPage is null) return;

        switch (item.Kind)
        {
            case ProjectResourceKinds.TextStyle:
            {
                if (_hostDraftPage.IsReadonly) return;
                var package = await DownloadResourceAsync(item);
                if (!package.Files.TryGetValue(ProjectResourceKinds.TextStylePayload, out var style))
                    throw new InvalidDataException(Localized.ResourcesPage_Error_MissingTextStylePayload);
                var preset = TextStyleStore.Parse(style);
                await _hostDraftPage.ShowAddTextStylePopupAsync(preset);
                break;
            }
            case ProjectResourceKinds.EffectGroup:
            {
                var bindView = _hostDraftPage.GetFocusedEffectBindingView();
                if (bindView is null) return;
                var package = await DownloadResourceAsync(item);
                if (!package.Files.TryGetValue(ProjectResourceKinds.EffectGroupPayload, out var content))
                    throw new InvalidDataException(Localized.ResourcesPage_Error_MissingEffectGroupPayload);
                var template = await Task.Run(() => EffectGroupStore.Parse(content));
                bindView.TryAddGroupTemplate(template);
                break;
            }
            case ProjectResourceKinds.Template:
            {
                if (_hostDraftPage.IsReadonly) return;
                if (_hostDraftPage.AddClipView?.BindingContext is not ProjectAddClipViewModel addClipVm) return;
                var package = await DownloadResourceAsync(item);
                await addClipVm.AddTemplatePackageAsync(item.Name, package);
                break;
            }
            case ProjectResourceKinds.VectorComposition:
            {
                if (_hostDraftPage.IsReadonly) return;
                if (_hostDraftPage.AddClipView?.BindingContext is not ProjectAddClipViewModel addClipVm) return;
                var package = await DownloadResourceAsync(item);
                if (!package.Files.TryGetValue(ProjectResourceKinds.VectorCompositionPayload, out var content))
                    throw new InvalidDataException(Localized.ResourcesPage_Error_MissingVectorPayload);
                var component = VectorClipServices.ImportFromJson(Encoding.UTF8.GetString(content), item.Name);
                addClipVm.AddVectorComponent(component);
                break;
            }
            default:
                await TryAddDirectSourceResourceAsync(item);
                break;
        }
    }

    private async Task<bool> TryAddDirectSourceResourceAsync(ProjectResourceItemViewModel item)
    {
        if (_hostDraftPage is null || _viewModel?.SelectedLibrary is not { } source) return false;

        if (string.Equals(item.Kind, ProjectResourceKinds.AssemblySource, StringComparison.OrdinalIgnoreCase))
        {
            if (_hostDraftPage.IsReadonly) return true;
            var sourceClient = await _viewModel.GetClientAsync(source);
            var imported = await ProjectExternalSourceService.ImportLibrarySourceAsync(_hostDraftPage, sourceClient, source.Scope, item.Record);
            if (imported is not null)
            {
                if (_hostDraftPage.AddClipView is not null)
                    await _hostDraftPage.AddClipView.RefreshExternalSourcesAsync();
                _viewModel.Status = Localized._Done;
            }
            return true;
        }

        if (ProjectAddClipViewModel.FindResourceBoundVirtualSources(item.Kind).Count == 0)
            return false;

        if (_hostDraftPage.IsReadonly) return true;
        if (_hostDraftPage.AddClipView?.BindingContext is not ProjectAddClipViewModel addClipVm) return true;

        var bindScope = source.Scope;
        var bindRecord = item.Record;
        if (!source.IsProjectTarget && !source.CanLinkToProject)
        {
            if (_viewModel.ProjectLibrary is not { EffectiveCanWrite: true } target) return true;
            var sourceClient = await _viewModel.GetClientAsync(source);
            var projectClient = await _viewModel.GetClientAsync(target);
            var bytes = await sourceClient.DownloadPackageAsync(source.Scope, item.Id, item.Record.ContentHash);
            var latestRevision = (await projectClient.ListLibrariesAsync())
                .FirstOrDefault(library => string.Equals(library.Scope, target.Scope, StringComparison.OrdinalIgnoreCase))?.Revision
                ?? target.Info.Revision;
            bindRecord = await projectClient.UploadAsync(new()
            {
                Scope = target.Scope,
                Kind = item.Kind,
                Name = item.Name,
                Description = item.Record.Description,
                ExpectedRevision = latestRevision,
                Origin = $"copy:{source.SourceTag}"
            }, bytes);
            bindScope = target.Scope;
            NotifyEmbeddedProjectResourcesChanged(target);
        }

        await addClipVm.TryPlaceResourceBoundVirtualSourceAsync(bindScope, bindRecord);
        return true;
    }

    private async void OnOpenResourceClicked(object? sender, EventArgs e) => await RunAsync(async () =>
    {
        if (_viewModel?.SelectedResource is not { } item || !item.CanOpen) return;
        await OpenResourceAsync(item);
    });

    private Task OpenResourceAsync(ProjectResourceItemViewModel item) => item.Kind switch
    {
        ProjectResourceKinds.Template => OpenTemplateResourceAsync(item),
        ProjectResourceKinds.TextStyle => ShowTextStylePreviewAsync(item),
        ProjectResourceKinds.VectorComposition => ShowVectorCompositionPreviewAsync(item),
        ProjectResourceKinds.EffectGroup => ShowEffectGroupGraphAsync(item),
        ProjectResourceKinds.AssemblySource => Task.CompletedTask,
        _ => OpenCustomPluginResourceAsync(item)
    };

    private async Task OpenCustomPluginResourceAsync(ProjectResourceItemViewModel item)
    {
        if (_viewModel?.SelectedLibrary is not { } library) return;
        if (!ProjectResourceKindRegistry.Shared.TryGetEntry(item.Kind, out var pluginId, out var descriptor)
            || descriptor?.OpenHandler is null)
            return;

        var package = await DownloadResourceAsync(item);
        var extractDir = Path.Combine(MauiProgram.CachePath, "resource-open", $"{item.Id:N}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(extractDir);
        var fullExtractRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(extractDir)) + Path.DirectorySeparatorChar;
        foreach (var (relativePath, content) in package.Files)
        {
            var destination = Path.GetFullPath(Path.Combine(extractDir, relativePath.Replace('/', Path.DirectorySeparatorChar)));
            if (!destination.StartsWith(fullExtractRoot, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException(Localized.ResourcesPage_Error_InvalidPackagePath(relativePath));
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            await File.WriteAllBytesAsync(destination, content);
        }

        var action = descriptor.OpenHandler(new ProjectResourceOpenContext(library.Scope, item.Record, extractDir));
        if (action is null) return;

        var packageRoot = PluginService.TryGetPluginPackageRoot(pluginId);
        if (string.IsNullOrWhiteSpace(packageRoot) || !Directory.Exists(packageRoot))
            throw new InvalidOperationException(Localized.ResourcesPage_Error_PluginDirNotFound);

        var fullPackageRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(packageRoot)) + Path.DirectorySeparatorChar;
        if (string.IsNullOrWhiteSpace(action.ExecutableRelativePath) || Path.IsPathRooted(action.ExecutableRelativePath))
            throw new InvalidOperationException(Localized.ResourcesPage_Error_InvalidPluginExe);

        var fullExe = Path.GetFullPath(Path.Combine(packageRoot, action.ExecutableRelativePath));
        if (!fullExe.StartsWith(fullPackageRoot, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(Localized.ResourcesPage_Error_PluginExeOutOfRoot);
        if (!File.Exists(fullExe))
            throw new FileNotFoundException(Localized.ResourcesPage_Error_PluginExeNotFound(action.ExecutableRelativePath));

        var workingDir = Path.GetDirectoryName(fullExe) ?? packageRoot;
        if (!string.IsNullOrWhiteSpace(action.WorkingDirectoryRelativePath))
        {
            if (Path.IsPathRooted(action.WorkingDirectoryRelativePath))
                throw new InvalidOperationException(Localized.ResourcesPage_Error_InvalidPluginWorkDir);
            var candidateDir = Path.GetFullPath(Path.Combine(packageRoot, action.WorkingDirectoryRelativePath));
            if (!candidateDir.StartsWith(fullPackageRoot, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException(Localized.ResourcesPage_Error_PluginWorkDirOutOfRoot);
            if (Directory.Exists(candidateDir)) workingDir = candidateDir;
        }

        var pluginName = PluginManager.LoadedPlugins.TryGetValue(pluginId, out var plugin) && !string.IsNullOrWhiteSpace(plugin.Name)
            ? plugin.Name
            : pluginId;
        var args = action.Arguments ?? [];
        var argsDisplay = args.Count == 0 ? Localized.ResourcesPage_Plugin_NoArgs : string.Join(" ", args);
        var messageLines = new List<string>
        {
            Localized.ResourcesPage_Plugin_ConfirmHeader(pluginName, item.Name),
            "",
            Localized.ResourcesPage_Plugin_Program(action.ExecutableRelativePath),
            Localized.ResourcesPage_Plugin_Args(argsDisplay)
        };
        if (!string.IsNullOrWhiteSpace(action.Description))
            messageLines.Add(Localized.ResourcesPage_Plugin_Desc(action.Description));

        var confirmed = await HostPage.DisplayAlertAsync(
            Localized.ResourcesPage_Plugin_ConfirmTitle,
            string.Join(Environment.NewLine, messageLines),
            Localized.ResourcesPage_Plugin_AllowLaunch,
            Localized._Cancel);
        if (!confirmed) return;

        var startInfo = new ProcessStartInfo
        {
            FileName = fullExe,
            WorkingDirectory = workingDir,
            UseShellExecute = false
        };
        foreach (var arg in args)
            startInfo.ArgumentList.Add(arg);
        Process.Start(startInfo);
    }

    private async Task<ProjectResourcePackageContent> DownloadResourceAsync(ProjectResourceItemViewModel item)
    {
        if (_viewModel?.SelectedLibrary is not { } library)
            throw new InvalidOperationException(Localized.ResourcesPage_Error_NoLibraryAvailable);
        var libraryClient = await _viewModel.GetClientAsync(library);
        var bytes = await libraryClient.DownloadPackageAsync(library.Scope, item.Id, item.Record.ContentHash);
        return ProjectResourceClient.ReadPackage(bytes);
    }

    private async Task OpenTemplateResourceAsync(ProjectResourceItemViewModel item)
    {
        var package = await DownloadResourceAsync(item);
        if (!package.Files.TryGetValue(ProjectResourceKinds.TemplatePayload, out var templatePackage))
            throw new InvalidDataException(Localized.ResourcesPage_Error_MissingTemplatePayload);
        var (template, extractDir) = await TemplatePackageIO.ExtractTemplatePackageAsync(templatePackage, DraftPage.DraftJSONOption);
        try
        {
            var view = new TemplateCreatePage(template);
            view.ConfigureForProjectCreationMode();
            var page = new ContentPage { Title = Localized.ResourcesPage_TemplatePageTitle(item.Name), Content = view };
            view.CloseRequested += async () =>
            {
                await HostNavigation.PopAsync();
                TemplatePackageIO.TryCleanupExtractDir(extractDir);
            };
            page.NavigatedFrom += (_, _) =>
            {
                if (!HostNavigation.NavigationStack.Contains(page)) TemplatePackageIO.TryCleanupExtractDir(extractDir);
            };
            await HostNavigation.PushAsync(page);
        }
        catch
        {
            TemplatePackageIO.TryCleanupExtractDir(extractDir);
            throw;
        }
    }

    private async Task ShowTextStylePreviewAsync(ProjectResourceItemViewModel item)
    {
        var package = await DownloadResourceAsync(item);
        if (!package.Files.TryGetValue(ProjectResourceKinds.TextStylePayload, out var style))
            throw new InvalidDataException(Localized.ResourcesPage_Error_MissingTextStylePayload);
        var preset = TextStyleStore.Parse(style);
        await HostNavigation.PushAsync(new TextStylePreviewPage(
            preset, item.Name, item.Record.Description,
            Localized.ResourcesPage_PreviewMeta(item.SizeDisplay, item.ModifiedDisplay)));
    }

    private async Task ShowVectorCompositionPreviewAsync(ProjectResourceItemViewModel item)
    {
        var package = await DownloadResourceAsync(item);
        if (!package.Files.TryGetValue(ProjectResourceKinds.VectorCompositionPayload, out var content))
            throw new InvalidDataException(Localized.ResourcesPage_Error_MissingVectorPayload);
        await HostNavigation.PushAsync(new VectorCompositionPreviewPage(
            Encoding.UTF8.GetString(content), item.Name, item.Record.Description,
            Localized.ResourcesPage_PreviewMeta(item.SizeDisplay, item.ModifiedDisplay)));
    }

    private async Task ShowEffectGroupGraphAsync(ProjectResourceItemViewModel item)
    {
        var package = await DownloadResourceAsync(item);
        if (!package.Files.TryGetValue(ProjectResourceKinds.EffectGroupPayload, out var content))
            throw new InvalidDataException(Localized.ResourcesPage_Error_MissingEffectGroupPayload);
        var template = await Task.Run(() => EffectGroupStore.Parse(content));
        var providers = template.Providers.ToDictionary(provider => provider.Id);
        string ProviderName(Guid id) => providers.TryGetValue(id, out var provider)
            ? string.IsNullOrWhiteSpace(provider.Name) ? provider.TypeName : provider.Name
            : id.ToString()[..8];
        string SourceName(string source)
        {
            if (ValueProviderFrameContext.IsBuiltInSource(source)) return source;
            if (EffectProviderOutputExtensions.TryParseOutputSourceId(source, out var id, out var output) && providers.ContainsKey(id))
                return output is null ? ProviderName(id) : $"{ProviderName(id)} → {output}";
            return source;
        }

        var stack = new VerticalStackLayout { Padding = 16, Spacing = 6 };
        stack.Children.Add(new Label { Text = item.Name, FontAttributes = FontAttributes.Bold, FontSize = 20 });
        stack.Children.Add(new Label
        {
            Text = Localized.ResourcesPage_EffectGroupStats(template.Providers.Length, template.Groups.Count, item.SizeDisplay),
            FontSize = 12,
            Opacity = 0.7
        });
        foreach (var group in template.Groups)
        {
            stack.Children.Add(new Label
            {
                Text = group.Name,
                FontAttributes = FontAttributes.Bold,
                FontSize = 15,
                Margin = new Thickness(0, 12, 0, 0)
            });
            foreach (var providerId in group.ProviderIds)
            {
                if (!providers.TryGetValue(providerId, out var provider)) continue;
                stack.Children.Add(new Label
                {
                    Text = string.IsNullOrWhiteSpace(provider.TypeName)
                        ? ProviderName(providerId) : $"{ProviderName(providerId)} · {provider.TypeName}",
                    FontSize = 13
                });
                foreach (var (field, source) in provider.AnchorsBindingState
                             .Where(pair => pair.Value != IEffectProvider.NoConnectionGUID.ToString())
                             .OrderBy(pair => pair.Key, StringComparer.Ordinal))
                {
                    stack.Children.Add(new Label
                    {
                        Text = $"{field} ← {SourceName(source)}",
                        FontSize = 12,
                        Opacity = 0.8,
                        Margin = new Thickness(16, 0, 0, 0)
                    });
                }
            }
        }
        if (template.Providers.All(provider => provider.AnchorsBindingState.Values
                .All(source => source == IEffectProvider.NoConnectionGUID.ToString())))
            stack.Children.Add(new Label { Text = Localized.ResourcesPage_EffectGroupNoConnections, FontSize = 12, Opacity = 0.7 });
        await HostNavigation.PushAsync(new ContentPage
        {
            Title = Localized.ResourcesPage_EffectGroupPageTitle(item.Name),
            Content = new ScrollView { Content = stack }
        });
    }

    private async void OnRenameResourceClicked(object? sender, EventArgs e) => await RunAsync(async () =>
    {
        if (_viewModel?.SelectedResource is not { } item) return;
        await RenameResourceAsync(item);
    });

    private async Task RenameResourceAsync(ProjectResourceItemViewModel item)
    {
        if (_viewModel?.SelectedLibrary is not { } library) return;
        var name = await HostPage.DisplayPromptAsync(
            Localized.ResourcesPage_Rename_Title,
            Localized.ResourcesPage_Rename_Prompt,
            accept: Localized._Save,
            cancel: Localized._Cancel,
            initialValue: item.Name);
        if (string.IsNullOrWhiteSpace(name)) return;
        var libraryClient = await _viewModel.GetClientAsync(library);
        await libraryClient.MutateAsync(library.Scope, new()
        {
            Action = "renameResource",
            Id = item.Id,
            Name = name,
            Description = item.Record.Description,
            ExpectedRevision = library.Info.Revision
        });
        await _viewModel.ReloadAsync();
        NotifyEmbeddedProjectResourcesChanged(library);
    }

    private async Task DuplicateResourceAsync(ProjectResourceItemViewModel item)
    {
        if (_viewModel?.SelectedLibrary is not { } library) return;
        var libraryClient = await _viewModel.GetClientAsync(library);
        await libraryClient.MutateAsync(library.Scope, new()
        {
            Action = "duplicateResource",
            Id = item.Id,
            Name = item.Name + Localized.ResourcesPage_Duplicate_Suffix,
            ExpectedRevision = library.Info.Revision
        });
        await _viewModel.ReloadAsync();
        NotifyEmbeddedProjectResourcesChanged(library);
    }

    private async void OnDeleteResourceClicked(object? sender, EventArgs e) => await RunAsync(async () =>
    {
        if (_viewModel?.SelectedResource is not { } item) return;
        await DeleteResourceAsync(item);
    });

    private async Task DeleteResourceAsync(ProjectResourceItemViewModel item)
    {
        if (_viewModel?.SelectedLibrary is not { } library) return;
        if (!await HostPage.DisplayAlertAsync(
            Localized.ResourcesPage_Delete,
            Localized.ResourcesPage_Delete_Confirm(item.Name),
            Localized.HomePage_ProjectContextMenu_Delete,
            Localized._Cancel))
            return;
        var libraryClient = await _viewModel.GetClientAsync(library);
        await libraryClient.MutateAsync(library.Scope, new()
        {
            Action = "deleteResource",
            Id = item.Id,
            ExpectedRevision = library.Info.Revision
        });
        await _viewModel.ReloadAsync();
        NotifyEmbeddedProjectResourcesChanged(library);
    }

    private sealed record PickedPackage(byte[] Bytes, ProjectResourcePackageContent Content);

    private static (string Kind, string Label, string PayloadPath, string Description)[] GetJsonImportKinds() =>
    [
        (ProjectResourceKinds.TextStyle, Localized.ResourcesPage_Kind_TextStyle, ProjectResourceKinds.TextStylePayload, Localized.ResourcesPage_Import_TextStyleDesc),
        (ProjectResourceKinds.VectorComposition, Localized.ResourcesPage_Kind_VectorComposition, ProjectResourceKinds.VectorCompositionPayload, Localized.ResourcesPage_Import_VectorDesc)
    ];

    private async Task<string?> AskJsonKindAsync()
    {
        var kinds = GetJsonImportKinds();
        var choice = await HostPage.DisplayActionSheetAsync(
            Localized.ResourcesPage_Import_AskJsonKind,
            Localized._Cancel,
            null,
            kinds.Select(item => item.Label).ToArray());
        foreach (var kind in kinds)
            if (kind.Label == choice) return kind.Kind;
        return null;
    }

    private async Task<PickedPackage?> PickPackageAsync(string? expectedKind)
    {
        var file = await FilePicker.Default.PickAsync(new PickOptions { PickerTitle = Localized.ResourcesPage_Import_PickerTitle });
        if (file is null) return null;
        var bytes = await File.ReadAllBytesAsync(file.FullPath);
        var extension = Path.GetExtension(file.FullPath).ToLowerInvariant();
        if (extension == ".pjfcr") return new(bytes, ProjectResourceClient.ReadPackage(bytes));
        if (extension == ".json")
        {
            var jsonKinds = GetJsonImportKinds();
            var kind = jsonKinds.Any(item => item.Kind == expectedKind)
                ? expectedKind!
                : await AskJsonKindAsync();
            if (kind is null) return null;
            var target = jsonKinds.First(item => item.Kind == kind);
            var package = ProjectResourceClient.BuildPackage(target.Kind, 1,
                Path.GetFileNameWithoutExtension(file.FullPath), target.Description,
                new Dictionary<string, byte[]> { [target.PayloadPath] = bytes });
            return new(package, ProjectResourceClient.ReadPackage(package));
        }
        if (extension == ".pjfcebg")
        {
            var package = ProjectResourceClient.BuildPackage(ProjectResourceKinds.EffectGroup, 1,
                Path.GetFileNameWithoutExtension(file.FullPath), Localized.ResourcesPage_Import_EffectGroupDesc,
                new Dictionary<string, byte[]> { [ProjectResourceKinds.EffectGroupPayload] = bytes });
            return new(package, ProjectResourceClient.ReadPackage(package));
        }
        var customMatches = ProjectResourceKindRegistry.Shared.GetAll()
            .Where(descriptor => descriptor.ImportExtensions is not null
                && descriptor.ImportExtensions.Any(ext =>
                    string.Equals(ext.StartsWith('.') ? ext : "." + ext, extension, StringComparison.OrdinalIgnoreCase)))
            .Where(descriptor => expectedKind is null || string.Equals(descriptor.Kind, expectedKind, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (customMatches.Count > 0)
        {
            ProjectResourceKindDescriptor? target = customMatches.Count == 1 ? customMatches[0] : null;
            if (target is null)
            {
                var labels = customMatches.Select(d => ProjectResourceKindDisplay.DisplayName(d.Kind)).ToArray();
                var chosen = await HostPage.DisplayActionSheetAsync(Localized.ResourcesPage_Import_AskCustomKind, Localized._Cancel, null, labels);
                var chosenIndex = Array.IndexOf(labels, chosen);
                if (chosenIndex >= 0) target = customMatches[chosenIndex];
            }
            if (target is null) return null;
            var payloadPath = string.IsNullOrWhiteSpace(target.CanonicalPayloadPath)
                ? Path.GetFileName(file.FullPath)
                : target.CanonicalPayloadPath;
            var package = ProjectResourcePackageIO.BuildPackage(target.Kind, target.PayloadSchema,
                Path.GetFileNameWithoutExtension(file.FullPath), target.Description,
                new Dictionary<string, byte[]> { [payloadPath] = bytes });
            return new(package, ProjectResourcePackageIO.ReadPackage(package));
        }
        throw new InvalidDataException(Localized.ResourcesPage_Import_UnsupportedFile);
    }

    private async Task RefreshCurrentAsync()
    {
        if (_viewModel is null || _client is null) return;
        if (IsEmbedded) await _viewModel.InitializeEmbeddedAsync(BuildEmbeddedSourcesConfig(_client));
        else await _viewModel.InitializeAsync();
        SyncLibraryPickerSelection();
        await _viewModel.ReloadAsync();
    }

    private async void OnImportClicked(object? sender, EventArgs e) => await RunAsync(async () =>
    {
        if (_viewModel?.SelectedLibrary is not { } library || !_viewModel.CanWrite) return;
        var picked = await PickPackageAsync(null);
        if (picked is null) return;
        var manifest = picked.Content.Manifest;
        var libraryClient = await _viewModel.GetClientAsync(library);
        await libraryClient.UploadAsync(new()
        {
            Scope = library.Scope,
            Kind = manifest.Kind,
            Name = string.IsNullOrWhiteSpace(manifest.Name) ? Localized.ResourcesPage_Import_DefaultName : manifest.Name,
            Description = manifest.Description,
            ExpectedRevision = library.Info.Revision,
            Origin = "import"
        }, picked.Bytes);
        await _viewModel.ReloadAsync();
        NotifyEmbeddedProjectResourcesChanged(library);
    });

    private async Task UpdateContentAsync(ProjectResourceItemViewModel item)
    {
        if (_viewModel?.SelectedLibrary is not { } library) return;
        var picked = await PickPackageAsync(item.Kind);
        if (picked is null) return;
        if (!string.Equals(picked.Content.Manifest.Kind, item.Kind, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(Localized.ResourcesPage_Update_KindMismatch);
        var libraryClient = await _viewModel.GetClientAsync(library);
        await libraryClient.UploadAsync(new()
        {
            Scope = library.Scope,
            Kind = item.Kind,
            Name = item.Name,
            Description = item.Record.Description,
            ReplaceId = item.Id,
            ExpectedRevision = library.Info.Revision,
            Origin = item.Record.Origin
        }, picked.Bytes);
        await _viewModel.ReloadAsync();
        NotifyEmbeddedProjectResourcesChanged(library);
    }

    private async void OnExportClicked(object? sender, EventArgs e) => await RunAsync(async () =>
    {
        if (_viewModel?.SelectedResource is not { } item) return;
        await ExportResourceAsync(item);
    });

    private async Task ExportResourceAsync(ProjectResourceItemViewModel item)
    {
        if (_viewModel?.SelectedLibrary is not { } library) return;
        var libraryClient = await _viewModel.GetClientAsync(library);
        var bytes = await libraryClient.DownloadPackageAsync(library.Scope, item.Id, item.Record.ContentHash);
        await FileSystemService.SaveAFile(item.Name + ".pjfcr", new MemoryStream(bytes));
    }

    private async Task TransferResourceAsync(ProjectResourceItemViewModel item)
    {
        if (_viewModel?.SelectedLibrary is not { } source) return;
        var targets = _viewModel.Libraries.Where(library => !ReferenceEquals(library, source) && library.EffectiveCanWrite).ToArray();
        if (targets.Length == 0) throw new InvalidOperationException(Localized.ResourcesPage_Transfer_NoTarget);

        var copyLabel = Localized.ResourcesPage_Transfer_CopyTo;
        var moveLabel = Localized.ResourcesPage_Transfer_MoveTo;
        var transferOptions = source.EffectiveCanWrite ? new[] { copyLabel, moveLabel } : new[] { copyLabel };
        var action = await HostPage.DisplayActionSheetAsync(Localized.ResourcesPage_Transfer_Title, Localized._Cancel, null, transferOptions);
        if (action != copyLabel && action != moveLabel) return;

        ProjectResourceLibraryViewModel? target = targets.Length == 1 ? targets[0] : null;
        if (target is null)
        {
            var targetName = await HostPage.DisplayActionSheetAsync(
                Localized.ResourcesPage_Transfer_TargetTitle,
                Localized._Cancel,
                null,
                targets.Select(library => library.DisplayName).ToArray());
            target = targets.FirstOrDefault(library => library.DisplayName == targetName);
        }
        if (target is null) return;
        var sourceClient = await _viewModel.GetClientAsync(source);
        var targetClient = await _viewModel.GetClientAsync(target);
        var bytes = await sourceClient.DownloadPackageAsync(source.Scope, item.Id, item.Record.ContentHash);
        var targetRevision = (await targetClient.ListLibrariesAsync()).First(library => library.Scope == target.Scope).Revision;
        await targetClient.UploadAsync(new()
        {
            Scope = target.Scope,
            Kind = item.Kind,
            Name = item.Name,
            Description = item.Record.Description,
            ExpectedRevision = targetRevision,
            Origin = $"copy:{source.Scope}"
        }, bytes);
        if (action == moveLabel)
        {
            await sourceClient.MutateAsync(source.Scope, new()
            {
                Action = "deleteResource",
                Id = item.Id,
                ExpectedRevision = source.Info.Revision
            });
        }
        NotifyEmbeddedProjectResourcesChanged(target);
        NotifyEmbeddedProjectResourcesChanged(source);
        await RefreshCurrentAsync();
    }
}
