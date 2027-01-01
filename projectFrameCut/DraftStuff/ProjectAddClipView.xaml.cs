using projectFrameCut.ApplicationAPIBase.Helpers;
using projectFrameCut.Controls;
using projectFrameCut.ViewModels;
using projectFrameCut.Services;
using projectFrameCut.Render.Contracts;
using projectFrameCut.Render.RenderAPIBase.Text;
using projectFrameCut.Render.Text;

namespace projectFrameCut.DraftStuff;

public partial class ProjectAddClipView : ContentView
{
    public const string TabOrderSettingKey = "Edit_AddClipTabOrder";

    public static (string Tag, string Header)[] GetTabOrderOptions() =>
    [
        ("LocalAssets", Localized.DraftPage_AssetPanel_LocalAssets),
        ("SharedAssets", Localized.DraftPage_AssetPanel_SharedAssets),
        ("RpcSources", Localized.DraftPage_AssetPanel_NonFileSources),
        ("Scratch", Localized.DraftPage_AddClipView_CreateFromScratch),
        ("Templates", Localized.DraftPage_AssetPanel_Templates),
        ("Graphics", Localized.DraftPage_AddClipView_Graphics),
        ("Masks", Localized.Mask_Title),
        ("Text", Localized.DraftPage_AddClipView_AddText),
        ("Subtitles", Localized.Subtitle_Title),
        ("Tts", Localized.Subtitle_TTS),
        ("More", Localized.DraftPage_AddClipView_AddMore)
    ];

    public static string[] GetTabOrder()
    {
        var defaults = GetTabOrderOptions().Select(t => t.Tag).ToArray();
        return SettingsManager.GetSetting(TabOrderSettingKey)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(t => defaults.Contains(t))
            .Concat(defaults)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
    }

    private readonly ProjectAddClipViewModel _viewModel = null!;
    private readonly DraftPage _page = null!;

    private readonly int ItemSize = 180;
    private readonly int ItemSpacing = 8;
    private bool _isAddingAsset;
    private readonly int _rpcSourcesTabIndex;
    private IReadOnlyList<RemoteSource> _assetSources = [];
    private bool _updatingAssetSourcePicker;

    public ProjectAddClipView(ref DraftPage draftPage)
    {
        InitializeComponent();
        var order = GetTabOrder();
        MainTabView.TabItems = new(MainTabView.TabItems.OrderBy(t => Array.IndexOf(order, t.Tag)));
        _page = draftPage;
        _viewModel = new ProjectAddClipViewModel(ref draftPage);
        _ = _viewModel.LoadVectorComponentsAsync();
        _ = _viewModel.LoadMaskSources();
        _ = _viewModel.LoadTtsTimbresAsync();
        BindingContext = _viewModel;
        Loaded += (_, _) =>
        {
            Services.TextStyleStore.Changed += RefreshTextStyles;
            _ = Services.RenderCapabilityCatalogService.GetAsync(_page);
        };
        Unloaded += (_, _) => Services.TextStyleStore.Changed -= RefreshTextStyles;
        _rpcSourcesTabIndex = MainTabView.TabItems.IndexOf(RpcSourcesTab);
        UpdateExternalSourceAvailability();
        MainTabView.OnTabSwitched += MainTabView_OnTabSwitched;
        var orderOpt = SettingsManager.GetSetting("Edit_AddView_DefaultOrderOption", "date");
        OrderOptionPicker.SelectedIndex = orderOpt switch
        {
            "date" => 0,
            "name" => 1,
            _ => 0
        };
        CollapseHeaderControls();
#if WINDOWS
        TextToAddEditor.HandlerChanged += (_, _) => ApplyRoundedCorner(TextToAddEditor, 8);
        TextStyleFilterPicker.HandlerChanged += (_, _) => ApplyRoundedCorner(TextStyleFilterPicker, 6);
#endif
    }

#if WINDOWS
    private static void ApplyRoundedCorner(VisualElement view, float radius)
    {
        if (view.Handler?.PlatformView is Microsoft.UI.Xaml.Controls.Control control)
            control.CornerRadius = new Microsoft.UI.Xaml.CornerRadius(radius);
    }
#endif

    internal Task RefreshExternalSourcesAsync()
    {
        UpdateExternalSourceAvailability();
        return _viewModel.LoadRpcVideoSources();
    }
    internal Task RefreshAssetsAsync() => MainThread.InvokeOnMainThreadAsync(_viewModel.LoadAssets);

    private void RefreshTextStyles() => MainThread.BeginInvokeOnMainThread(() =>
        _ = Services.TextStyleServices.RunAsync(_page, _viewModel.InitializeTextStyles));

    internal async Task FocusAndHighlightTextStyleAsync(TextClipPreset preset)
    {
        MainTabView.SelectByTag("Text");
        if (_viewModel.TextStyleFilter != 0)
            _viewModel.TextStyleFilter = 0;
        await Services.TextStyleServices.RunAsync(_page, _viewModel.InitializeTextStyles);

        var match = _viewModel.FilteredAvailableTextStyleProviders
            .FirstOrDefault(p => p.Preset.Id == preset.Id)
            ?? _viewModel.FilteredAvailableTextStyleProviders
                .FirstOrDefault(p => string.Equals(p.Name, preset.Name, StringComparison.OrdinalIgnoreCase));

        if (match is null)
        {
            match = new TextStyleProviderItemViewModel(_viewModel, preset, isUserStyle: true, error: Services.TextStyleStore.GetError(preset));
            _viewModel.AvailableTextStyleProviders.Add(match);
            _viewModel.FilteredAvailableTextStyleProviders.Add(match);
        }

        foreach (var item in _viewModel.AvailableTextStyleProviders)
            item.IsHighlighted = ReferenceEquals(item, match);

        TextStyleProviderCollectionView.ScrollTo(match, position: ScrollToPosition.Center, animate: true);
        TextToAddEditor.Focus();
    }

    private void UpdateExternalSourceAvailability()
    {
        var allowed = _page.IsRemoteProject || Services.ProjectExternalSourceService.AllowRpcSources || Services.ProjectExternalSourceService.AllowAssemblySources
            || ProjectAddClipViewModel.HasVirtualSources;
        if (allowed == MainTabView.TabItems.Contains(RpcSourcesTab)) return;
        var selected = MainTabView.SelectedItem;
        if (!allowed && (selected == RpcSourcesTab || MainTabView.SelectedIndex >= MainTabView.TabItems.Count - 1))
            MainTabView.SelectedIndex = 0;
        if (allowed) MainTabView.TabItems.Insert(Math.Clamp(_rpcSourcesTabIndex, 0, MainTabView.TabItems.Count), RpcSourcesTab);
        else MainTabView.TabItems.Remove(RpcSourcesTab);
        if (selected is not null && selected != RpcSourcesTab && MainTabView.TabItems.Contains(selected))
            MainTabView.SelectedIndex = MainTabView.TabItems.IndexOf(selected);
    }

    private void MainTabView_OnTabSwitched(object? sender, ApplicationAPIBase.Views.TabbedView.TabbedViewItem e)
    {
        CollapseHeaderControls();

        OrderOptionContainer.IsVisible = e.Tag is "LocalAssets" or "SharedAssets" or "RpcSources" or "Templates";
        SearchContainer.IsEnabled = e.Tag is not ("Subtitles" or "More" or "Scratch");
        SharedAssetSourceContainer.IsVisible = MauiProgram.ShowRemoteSources && e.Tag == "SharedAssets" && !_page.IsRemoteProject;
        if (SharedAssetSourceContainer.IsVisible)
        {
            UpdateAssetSources();
            var index = SharedAssetSourcePicker.SelectedIndex;
            _ = _viewModel.SelectAssetSourceAsync(index > 0 ? _assetSources[index - 1] : null);
        }
        else if (e.Tag is "LocalAssets" or "SharedAssets") _ = _viewModel.LoadAssets();
        if (e.Tag == "RpcSources") _ = _viewModel.LoadRpcVideoSources();
        if (e.Tag == "Graphics") _ = _viewModel.LoadVectorComponentsAsync();
        if (e.Tag == "Masks") _ = _viewModel.LoadMaskSources();
        if (e.Tag == "Text") RefreshTextStyles();
        if (e.Tag == "Tts") _ = _viewModel.LoadTtsTimbresAsync();
    }

    private void UpdateAssetSources()
    {
        var sources = RemoteSources.Read();
        if (SharedAssetSourcePicker.ItemsSource is not null && sources.SequenceEqual(_assetSources)) return;
        _updatingAssetSourcePicker = true;
        int index = SharedAssetSourcePicker.SelectedIndex;
        Guid? selected = index > 0 ? _assetSources[index - 1].Id : null;
        _assetSources = sources;
        SharedAssetSourcePicker.ItemsSource = new[] { Environment.MachineName }.Concat(sources.Select(s => s.Name)).ToList();
        SharedAssetSourcePicker.SelectedIndex = sources.FindIndex(s => s.Id == selected) + 1;
        _updatingAssetSourcePicker = false;
    }

    private async void OnSharedAssetSourceChanged(object? sender, EventArgs e)
    {
        int index = SharedAssetSourcePicker.SelectedIndex;
        if (_updatingAssetSourcePicker || index < 0) return;
        CollapseSharedAssetSource();
        await _viewModel.SelectAssetSourceAsync(index == 0 ? null : _assetSources[index - 1]);
    }

    private async void OnAddAssetClicked(object? sender, EventArgs e)
    {
        var sourceType = sender switch
        {
            Button b => b.CommandParameter as string,
            Border { BindingContext: AddSourceCardViewModel source } => source.SourceType,
            _ => null
        };
        if (sourceType is null || !CanAddAsset(sourceType)) return;
        _isAddingAsset = true;
        var button = sender as Button;
        if (button is not null) button.IsEnabled = false;
        try
        {
            if (sourceType == "RpcSources")
            {
                await Services.ProjectExternalSourceService.AddAsync(_page);
                return;
            }
            var copyToProject = !_page.CanReferenceLocalAssets ? true : await Asset.AssetImportUi.PickImportModeAsync(_page);
            if (copyToProject is null) return;
            var payloadClient = sourceType == "SharedAssets" ? Services.LocalAssetLibrary.Client : _page.EditingClient;
            if (copyToProject == false && Asset.AssetImportUi.CanUseFilePayloads(payloadClient))
            {
                var payloads = await Asset.AssetImportUi.PickFilePayloadsAsync(payloadClient!, _page);
                foreach (var payload in payloads) await AddAssetPayloadAsync(payload, sourceType);
                return;
            }
            var file = await FilePicker.Default.PickAsync(new PickOptions
            {
                PickerTitle = Localized.AssetPage_AddAAsset
            });
            if (file is null) return;
            await AddAssetPathAsync(file.FullPath, sourceType, copyToProject.Value);
        }
        catch (AssetTransferCanceledException) { }
        catch (Exception ex)
        {
            Log(ex, "Add asset from clip panel", _page);
            await _page.DisplayAlertAsync(Localized._Error, Localized._ExceptionTemplate(ex), Localized._OK);
        }
        finally
        {
            await RefreshSourceAssetsAsync(sourceType);
            _page.SetStateOK();
            if (button is not null) button.IsEnabled = true;
            _isAddingAsset = false;
        }
    }

    private bool CanAddAsset(string sourceType) => !_isAddingAsset && (!_page.IsReadonly || sourceType == "SharedAssets")
        && (sourceType != "SharedAssets" || !_viewModel.BrowsingExternalAssetSource)
        && (sourceType != "RpcSources" || _page.IsRemoteProject || Services.ProjectExternalSourceService.AllowAssemblySources);

    private async Task AddAssetPathAsync(string path, string sourceType, bool copyToProject)
    {
        Log($"Importing '{path}' into {sourceType} from the clip panel.");
        if (sourceType == "RpcSources")
            await Services.ProjectExternalSourceService.AddAsync(_page, path, copyToProject);
        else if (sourceType == "SharedAssets")
            await Asset.AssetImportUi.ImportGlobalAsync(path, _page, copy: copyToProject, transferOwner: Window?.Page);
        else
            await _page.AddAsset(path, copyToProject: copyToProject, transferOwner: Window?.Page);
    }

    private async Task AddAssetPayloadAsync(FilePayloadDescriptor payload, string sourceType)
    {
        Log($"Referencing file payload '{payload.Name}' into {sourceType} from the clip panel.");
        if (sourceType == "SharedAssets")
            await Asset.AssetImportUi.ImportGlobalPayloadAsync(payload, _page, transferOwner: Window?.Page);
        else
            await _page.AddFilePayloadAsset(payload, copyToProject: false, transferOwner: Window?.Page);
    }

    private async Task RefreshSourceAssetsAsync(string sourceType)
    {
        try
        {
            if (sourceType == "RpcSources")
                await _viewModel.LoadRpcVideoSources();
            else
                await RefreshAssetsAsync();
        }
        catch (Exception ex)
        {
            Log(ex, $"Refresh {sourceType} after importing assets", _page);
        }
    }

    private void OnAddAssetDragOver(object? sender, DragEventArgs e)
    {
        if (sender is not DropGestureRecognizer { Parent: Border { BindingContext: AddSourceCardViewModel source } card }) return;
        var allowed = CanAddAsset(source.SourceType);
#if WINDOWS
        if (e.PlatformArgs?.DragEventArgs is { } args)
        {
            allowed &= args.DataView.Contains(Windows.ApplicationModel.DataTransfer.StandardDataFormats.StorageItems);
            args.AcceptedOperation = allowed ? Windows.ApplicationModel.DataTransfer.DataPackageOperation.Copy : Windows.ApplicationModel.DataTransfer.DataPackageOperation.None;
            args.Handled = true;
            if (allowed)
            {
                args.DragUIOverride.Caption = source.Name;
                args.DragUIOverride.IsCaptionVisible = true;
            }
        }
#endif
        e.AcceptedOperation = allowed ? DataPackageOperation.Copy : DataPackageOperation.None;
        card.Stroke = new SolidColorBrush(allowed ? Colors.CornflowerBlue : Colors.Gray);
        card.StrokeThickness = allowed ? 2 : 1;
    }

    private void OnAddAssetDragLeave(object? sender, DragEventArgs e)
    {
        if (sender is not DropGestureRecognizer { Parent: Border card }) return;
        card.Stroke = new SolidColorBrush(Colors.Gray);
        card.StrokeThickness = 1;
#if WINDOWS
        if (e.PlatformArgs?.DragEventArgs is { } args) args.Handled = true;
#endif
    }

    private async void OnAddAssetDrop(object? sender, DropEventArgs e)
    {
        if (sender is not DropGestureRecognizer { Parent: Border { BindingContext: AddSourceCardViewModel source } card }) return;
#if WINDOWS
        if (e.PlatformArgs?.DragEventArgs is { } args) args.Handled = true;
#endif
        card.Stroke = new SolidColorBrush(Colors.Gray);
        card.StrokeThickness = 1;
        if (!CanAddAsset(source.SourceType)) return;

        _isAddingAsset = true;
#if WINDOWS
        var deferral = e.PlatformArgs?.DragEventArgs?.GetDeferral();
#endif
        try
        {
#if WINDOWS
            await WinUI.App.BringToForeground(_page.Window);
#endif
            var paths = (await FileDropHelper.GetFilePathsFromDrop(e, source.SourceType == "RpcSources"))
                .Where(p => !string.IsNullOrWhiteSpace(p))
                .Distinct(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal)
                .ToList();
#if WINDOWS
            deferral?.Complete();
            deferral = null;
#endif
            if (paths.Count == 0) return;
            var copyToProject = !_page.CanReferenceLocalAssets ? true : await Asset.AssetImportUi.PickImportModeAsync(_page);
            if (copyToProject is null) return;
            var payloadClient = source.SourceType == "SharedAssets" ? Services.LocalAssetLibrary.Client : _page.EditingClient;
            if (copyToProject == false && Asset.AssetImportUi.CanUseFilePayloads(payloadClient)
                && payloadClient!.FilePayloadProvider!.Capability.SupportsDragDrop)
            {
                var imported = await payloadClient.ImportLocalFilePayloadsAsync(new() { Sources = paths });
                foreach (var payload in imported.Files) await AddAssetPayloadAsync(payload, source.SourceType);
                return;
            }
            foreach (var path in paths)
            {
                try
                {
                    await AddAssetPathAsync(path, source.SourceType, copyToProject.Value);
                }
                catch (AssetTransferCanceledException) { break; }
                catch (Exception ex)
                {
                    Log(ex, $"Drop asset '{path}' into {source.SourceType}", _page);
                    await _page.DisplayAlertAsync(Localized._Error, Localized._ExceptionTemplate(ex), Localized._OK);
                }
            }
        }
        catch (Exception ex)
        {
            Log(ex, "Read dropped assets from clip panel", _page);
            await _page.DisplayAlertAsync(Localized._Error, Localized._ExceptionTemplate(ex), Localized._OK);
        }
        finally
        {
            await RefreshSourceAssetsAsync(source.SourceType);
            _page.SetStateOK();
            _isAddingAsset = false;
#if WINDOWS
            deferral?.Complete();
#endif
        }
    }

    private void OnOrderOptionExpandButtonClicked(object? sender, EventArgs e)
    {
        CollapseSearch();
        CollapseSharedAssetSource();
        OrderOptionExpandButton.IsVisible = false;
        OrderOptionPicker.IsVisible = true;
        OrderOptionPicker.Focus();
    }

    private void OnOrderOptionPickerSelectedIndexChanged(object? sender, EventArgs e)
    {
        CollapseOrderOption();
    }

    private void OnSearchExpandButtonClicked(object? sender, EventArgs e)
    {
        CollapseOrderOption();
        CollapseSharedAssetSource();
        SearchExpandButton.IsVisible = false;
        SearchInputEntry.IsVisible = true;
        SearchInputEntry.Focus();
    }

    private void OnSharedAssetSourceExpandButtonClicked(object? sender, EventArgs e)
    {
        CollapseOrderOption();
        CollapseSearch();
        SharedAssetSourceExpandButton.IsVisible = false;
        SharedAssetSourcePicker.IsVisible = true;
        SharedAssetSourcePicker.Focus();
    }

    private void OnSearchInputSearchButtonPressed(object? sender, EventArgs e)
    {
        SearchInputEntry.Unfocus();
        CollapseSearch();
    }

    private void CollapseHeaderControls()
    {
        CollapseOrderOption();
        CollapseSearch();
        CollapseSharedAssetSource();
    }

    private void CollapseOrderOption()
    {
        OrderOptionPicker.IsVisible = false;
        OrderOptionExpandButton.IsVisible = true;
    }

    private void CollapseSearch()
    {
        SearchInputEntry.IsVisible = false;
        SearchExpandButton.IsVisible = true;
    }

    private void CollapseSharedAssetSource()
    {
        SharedAssetSourcePicker.IsVisible = false;
        SharedAssetSourceExpandButton.IsVisible = true;
    }

    public event EventHandler? ClipAdded
    {
        add => _viewModel.ClipAdded += value;
        remove => _viewModel.ClipAdded -= value;
    }

    private void OnCollectionViewSizeChanged(object sender, EventArgs e)
    {
        if (sender is CollectionView collectionView && collectionView.ItemsLayout is GridItemsLayout gridLayout)
        {
            var width = collectionView.Width;
            if (width > 0)
            {
                var span = Math.Max(1, (int)((width + ItemSpacing) / (ItemSize + ItemSpacing)));
                if (gridLayout.Span != span)
                {
                    gridLayout.Span = span;
                }
            }
        }
    }

}
