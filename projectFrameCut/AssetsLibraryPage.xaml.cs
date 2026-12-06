using CommunityToolkit.Maui;
using CommunityToolkit.Maui.Core;
using CommunityToolkit.Maui.Extensions;
using CommunityToolkit.Maui.Views;
using Microsoft.Maui.Controls;
using projectFrameCut.ApplicationAPIBase.Helpers;
using projectFrameCut.Asset;
using projectFrameCut.Controls;
using projectFrameCut.Editing;
using projectFrameCut.Render.Contracts;
using projectFrameCut.Render.RenderAPIBase.Project;
using projectFrameCut.Services;
using projectFrameCut.Setting.SettingPages;
using projectFrameCut.Shared;
using projectFrameCut.ViewModels;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;


#if WINDOWS
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
#endif

#if iDevices
using Foundation;
using UIKit;
#endif

namespace projectFrameCut;

public partial class AssetsLibraryPage : ContentPage
{
    private static AssetsLibraryPage? instance = null;

    private readonly int ItemSize = 200;
    private readonly int ItemSpacing = 5;
    private bool _isAddingAsset;

    private RemoteSource? Source => SourcePicker.Source;
    private CancellationTokenSource? _loadCancellation;
    private AssetViewModel ViewModel => (AssetViewModel)BindingContext;

    public AssetsLibraryPage()
    {
        InitializeComponent();
        SourceSelector.IsVisible = MauiProgram.ShowRemoteSources;

        instance = this;
        SourcePicker.SourceChanged += async (_, _) =>
        {
            ClearSelection();
            await LoadAssetsAsync();
        };

        var orderOpt = SettingsManager.GetSetting("Edit_AddView_DefaultOrderOption", "date");
        OrderOptionPicker.SelectedIndex = orderOpt switch
        {
            "date" => 0,
            "name" => 1,
            _ => 0
        };
    }

    internal static void RefreshAssets()
    {
        if (instance is { Source: null } page) page.Dispatcher.Dispatch(() => _ = page.LoadAssetsAsync());
    }

    private void ClearSelection()
    {
        lastClick = "";
        ViewModel.SelectedAsset = null;
        ViewModel.Assets.Clear();
        ViewModel.SetAssets([]);
    }

    private async Task LoadAssetsAsync()
    {
        _loadCancellation?.Cancel();
        using var lifetime = new CancellationTokenSource();
        _loadCancellation = lifetime;
        var source = Source;
        try
        {
            if (source is null)
            {
                var assets = await LocalAssetLibrary.RefreshAsync(ct: lifetime.Token);
                if (!lifetime.IsCancellationRequested) ViewModel.SetAssets(assets.Values);
                return;
            }
            var remote = await RemoteAssetSources.ConnectAsync(source, lifetime.Token);
            var listed = await remote.ListAsync(ct: lifetime.Token);
            if (lifetime.IsCancellationRequested) return;
            var items = listed.Select(a => a with { ThumbnailPath = null }).ToArray();
            ViewModel.SetAssets(items);
            await Parallel.ForEachAsync(Enumerable.Range(0, items.Length),
                new ParallelOptions { CancellationToken = lifetime.Token, MaxDegreeOfParallelism = 4 },
                async (i, ct) =>
                {
                    if (string.IsNullOrWhiteSpace(listed[i].ThumbnailPath) || items[i].AssetId is not { } id) return;
                    try { items[i] = items[i] with { ThumbnailPath = await remote.ResolveAsync(id, thumbnail: true, ct) }; }
                    catch (HttpRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound) { }
                    catch (Exception ex) when (ex is not OperationCanceledException) { Log(ex, $"Load remote thumbnail for {id}"); }
                });
            if (!lifetime.IsCancellationRequested) ViewModel.SetAssets(items);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Log(ex, "Load asset library", this);
            if (!lifetime.IsCancellationRequested)
                await DisplayAlertAsync(Localized._Error, Localized._ExceptionTemplate(ex), Localized._OK);
        }
        finally { if (ReferenceEquals(_loadCancellation, lifetime)) _loadCancellation = null; }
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

    public async void OnDrop(object sender, DropEventArgs e)
    {
        if (_isAddingAsset) return;
        _isAddingAsset = true;
        SourcePicker.IsEnabled = false;
#if WINDOWS
        if (e.PlatformArgs?.DragEventArgs is { } args) args.Handled = true;
        var deferral = e.PlatformArgs?.DragEventArgs?.GetDeferral();
#endif
        try
        {
#if WINDOWS
            await WinUI.App.BringToForeground(Window);
#endif
            var paths = (await FileDropHelper.GetFilePathsFromDrop(e)).Where(p => !string.IsNullOrWhiteSpace(p))
                .Distinct(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal).ToList();
#if WINDOWS
            deferral?.Complete();
            deferral = null;
#endif
            if (paths.Count == 0) return;
            var copyToLibrary = Source is null ? await AssetImportUi.PickImportModeAsync(this) : true;
            if (copyToLibrary is null) return;
            var client = LocalAssetLibrary.Client;
            if (copyToLibrary == false && Source is null && AssetImportUi.CanUseFilePayloads(client)
                && client.FilePayloadProvider!.Capability.SupportsDragDrop)
            {
                var imported = await client.ImportLocalFilePayloadsAsync(new() { Sources = paths });
                foreach (var payload in imported.Files) await AddFilePayloadAsset(payload);
                return;
            }
            foreach (var path in paths) await AddAsset(path, copyToLibrary.Value);
        }
        catch (AssetTransferCanceledException) { }
        catch (Exception ex)
        {
            Log(ex, "Import dropped shared assets", this);
            await DisplayAlertAsync(Localized._Error, Localized._ExceptionTemplate(ex), Localized._OK);
        }
        finally
        {
            _isAddingAsset = false;
            SourcePicker.IsEnabled = true;
#if WINDOWS
            deferral?.Complete();
#endif
        }
    }

    private async void AddAAsset_Clicked(object sender, EventArgs e)
    {
        if (_isAddingAsset) return;
        _isAddingAsset = true;
        SourcePicker.IsEnabled = false;
        try
        {
            bool? copyToLibrary = Source is null ? await AssetImportUi.PickImportModeAsync(this) : true;
            if (copyToLibrary is null) return;
            if (copyToLibrary == false && Source is null && AssetImportUi.CanUseFilePayloads(LocalAssetLibrary.Client))
            {
                var payloads = await AssetImportUi.PickFilePayloadsAsync(LocalAssetLibrary.Client, this);
                foreach (var payload in payloads) await AddFilePayloadAsset(payload);
                return;
            }
            var result = await FilePicker.Default.PickAsync();
            if (result != null)
            {
                await AddAsset(result.FullPath, copyToLibrary);
            }
        }
        catch (AssetTransferCanceledException) { }
        catch (Exception ex)
        {
            Log(ex, "Add a asset", this);
            await DisplayAlertAsync(Localized._Error, Localized._ExceptionTemplate(ex), Localized._OK);
        }
        finally
        {
            _isAddingAsset = false;
            SourcePicker.IsEnabled = true;
        }
    }

    public async Task AddAsset(string path, bool? copyToLibrary = null)
    {
        var source = Source;
        var asset = await AssetImportUi.ImportGlobalAsync(path, this, copyToLibrary,
            source is null ? null : await RemoteAssetSources.ConnectAsync(source));
        if (asset?.AssetType == AssetType.Font && source is null)
            await MainSettingsPage.RebootApp(this);
        if (asset is not null && source == Source) await LoadAssetsAsync();
    }

    public async Task AddFilePayloadAsset(FilePayloadDescriptor payload, bool? copyToLibrary = null)
    {
        var source = Source;
        var asset = await AssetImportUi.ImportGlobalPayloadAsync(payload, this,
            source is null ? null : await RemoteAssetSources.ConnectAsync(source));
        if (asset?.AssetType == AssetType.Font && source is null)
            await MainSettingsPage.RebootApp(this);
        if (asset is not null && source == Source) await LoadAssetsAsync();
    }

    DateTime pointerDownTime = DateTime.MinValue;
    string lastClick = "";

    private void Border_Loaded(object sender, EventArgs e)
    {
        if (sender is Microsoft.Maui.Controls.Border border && BindingContext is AssetViewModel vm)
        {
            if (border.BindingContext is not AssetItem currentAsset) return;
#if WINDOWS || MACCATALYST
            // Windows: Right-click to show context menu
            var tap = new TapGestureRecognizer { NumberOfTapsRequired = 1, Buttons = ButtonsMask.Secondary };
            tap.Tapped += async (_, _) =>
            {
                if (border.BindingContext is AssetItem currentAsset)
                {
                    await ShowContextMenu(currentAsset);
                }
            };

            var play = new TapGestureRecognizer { NumberOfTapsRequired = 2, Buttons = ButtonsMask.Primary };
            play.Tapped += async (s, e) =>
            {
                if (border.BindingContext is AssetItem currentAsset)
                {
                    ShowPreview(currentAsset);
                }
            };

            // remove existing tap to avoid duplicates
            var existing = border.GestureRecognizers.OfType<TapGestureRecognizer>().ToList();
            foreach (var gesture in existing)
            {
                border.GestureRecognizers.Remove(gesture);
            }
            border.GestureRecognizers.Add(tap);
            border.GestureRecognizers.Add(play);
#elif ANDROID || IOS
            var pointerGesture = new PointerGestureRecognizer();
            DateTime pointerDownTime = DateTime.MinValue;

            pointerGesture.PointerPressed += (s, e) =>
            {
                pointerDownTime = DateTime.Now;
            };

            pointerGesture.PointerReleased += async (s, e) =>
            {
                var duration = (DateTime.Now - pointerDownTime).TotalMilliseconds;
                if (border.BindingContext is not AssetItem currentAsset) return;

                if (duration >= 500)
                {
                    Dispatcher.Dispatch(async () =>
                    {
                        try
                        {
                            if (Vibration.Default.IsSupported)
                                Vibration.Default.Vibrate(TimeSpan.FromMilliseconds(500));
                            await ShowContextMenu(currentAsset);
                        }
                        catch { }
                    });
                }
                else if (duration > 0)
                {
                    if (lastClick == currentAsset.AssetId)
                    {
                        ShowPreview(currentAsset);
                    }
                    else
                    {
                        lastClick = currentAsset.AssetId;
                        AssetsCollectionView.SelectedItem = currentAsset;

                    }
                }
            };

            var existingPointer = border.GestureRecognizers.OfType<PointerGestureRecognizer>().FirstOrDefault();
            if (existingPointer is not null) border.GestureRecognizers.Remove(existingPointer);

            border.GestureRecognizers.Add(pointerGesture);
#endif
            ToolTipProperties.SetText(border, Localized.AssetPage_DoubleClickToPreview);
            SemanticProperties.SetDescription(border, $"{currentAsset.Name} {currentAsset.DurationDisplay}");
        }
    }

    private async void ShowPreview(AssetItem currentAsset)
    {
        var source = Source;
        try
        {
            var path = await ResolveFileAsync(currentAsset, source);
            if (source != Source) return;
            if (currentAsset.AssetType is AssetType.Font or AssetType.Other)
                await FileSystemService.OpenFileAsync(path);
            else
                await Navigation.PushAsync(new AssetPlaybackPage(currentAsset with { Path = path }));
        }
        catch (AssetTransferCanceledException) { }
        catch (Exception ex)
        {
            Log(ex, "Show asset preview", this);
            if (AssetImportUi.IsSourceUnavailable(ex))
            {
                await AssetImportUi.ShowSourceUnavailableAsync(this, currentAsset.Name);
                return;
            }
            await DisplayAlertAsync(Localized._Error, Localized._ExceptionTemplate(ex), Localized._OK);
        }
    }

    private async Task<string> ResolveFileAsync(AssetItem asset, RemoteSource? source)
    {
        if (source is not null && asset.AssetId is { } id)
            return await AssetTransferPage.RunAsync(this, Localized.AssetPage_Downloading, asset.Name, async (progress, ct) =>
                await (await RemoteAssetSources.ConnectAsync(source, ct)).ResolveAsync(id, ct: ct, progress: progress));
        if (asset.FilePayloadId is { Length: > 0 })
        {
            var provider = LocalAssetLibrary.Client.FilePayloadProvider;
            if (await AssetImportUi.TryMaterializeLocalPathAsync(provider, asset) is { } payloadPath) return payloadPath;
        }
        if (asset.Path is { } path && File.Exists(path)) return path;
        throw new FileNotFoundException(asset.Name, asset.Path);
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        try { AssetPlaybackPage.StopMedia(); }
        catch (Exception ex) { Log(ex, "Stop asset playback", this); }
        if (SourcePicker.Refresh(Environment.MachineName)) ClearSelection();
        await LoadAssetsAsync();
    }

    protected override void OnDisappearing()
    {
        _loadCancellation?.Cancel();
        base.OnDisappearing();
    }

    private async Task EditAssetAsync(AssetLibraryRequest request, RemoteSource? source)
    {
        await using var remote = source is null ? null : (await RemoteAssetSources.ConnectAsync(source)).Connect();
        var client = remote ?? LocalAssetLibrary.Client;
        await LocalAssetLibrary.ManageAsync(client, request);
        if (source is null) await LocalAssetLibrary.RefreshAsync(client);
        if (Source == source) await LoadAssetsAsync();
    }

    private async Task ShowContextMenu(AssetItem asset)
    {
        if (asset.AssetId is not { } id) return;
        var source = Source;
        var verbs = new[] { Localized.AssetPage_ShowPreview, Localized.AssetPage_OpenInSystem,
            Localized.HomePage_ProjectContextMenu_Rename, Localized.HomePage_ProjectContextMenu_Delete };
        try
        {
            var action = await DisplayActionSheetAsync(asset.Name, Localized._Cancel, null, verbs);
            switch (Array.IndexOf(verbs, action))
            {
                case 0:
                    if (Source == source) ShowPreview(asset);
                    break;
                case 1:
                    await FileSystemService.OpenFileAsync(await ResolveFileAsync(asset, source));
                    break;
                case 2:
                    var name = await DisplayPromptAsync(Localized._Info, Localized.AssetPage_InputNewName, initialValue: asset.Name);
                    if (!string.IsNullOrWhiteSpace(name) && name != asset.Name)
                        await EditAssetAsync(new() { Operation = AssetLibraryOperation.Rename, AssetId = id, Name = name }, source);
                    break;
                case 3:
                    if (!await DisplayAlertAsync(Localized._Warn, Localized.HomePage_ProjectContextMenu_Delete_Confirm0(asset.Name), Localized._Confirm, Localized._Cancel)) return;
                    if (!await DisplayAlertAsync(Localized._Warn, Localized.HomePage_ProjectContextMenu_Delete_Confirm1(asset.Name), Localized._Confirm, Localized._Cancel)) return;
                    if (await DisplayPromptAsync(Localized._Warn, Localized.HomePage_ProjectContextMenu_Delete_Confirm2Input(asset.Name),
                        Localized.HomePage_ProjectContextMenu_Delete_Confirm3(asset.Name), Localized._Cancel, "no") != "yes") return;
                    await EditAssetAsync(new() { Operation = AssetLibraryOperation.Remove, AssetId = id, DeleteFile = true }, source);
                    await DisplayAlertAsync(Localized._Info, Localized.HomePage_ProjectContextMenu_Delete_Deleted(asset.Name), Localized._OK);
                    break;
            }
        }
        catch (AssetTransferCanceledException) { }
        catch (Exception ex)
        {
            Log(ex, $"Manage asset {asset.Name}", this);
            if (AssetImportUi.IsSourceUnavailable(ex))
            {
                await AssetImportUi.ShowSourceUnavailableAsync(this, asset.Name);
                return;
            }
            await DisplayAlertAsync(Localized._Error, Localized._ExceptionTemplate(ex), Localized._OK);
        }
    }

    private void OnAssetPreviewDoubleClicked(object sender, TappedEventArgs e)
    {
        if (sender is Image i)
        {
            if (i.BindingContext is AssetItem a)
            {
                ShowPreview(a);
            }
        }
    }

    private void AssetSearchBar_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (BindingContext is AssetViewModel vm)
        {
            vm.SearchText = e.NewTextValue ?? string.Empty;
        }
    }

    private async void ManageSources_Clicked(object sender, EventArgs e)
        => await Navigation.PushAsync(new RemoteSourcesSettingPage());
}
