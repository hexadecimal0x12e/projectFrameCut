#if !HEADLESS
using projectFrameCut.Controls;
using projectFrameCut.Editing;
using projectFrameCut.Render.RenderAPIBase.Project;
using projectFrameCut.Services;
using projectFrameCut.Shared;

namespace projectFrameCut.Asset;

internal static class AssetImportUi
{
    internal const string ImportModeSetting = "Edit_AssetImportMode";

    internal static async Task<bool?> PickImportModeAsync(Page page)
    {
        switch (SettingsManager.GetSetting(ImportModeSetting, "ask"))
        {
            case "copy": return true;
            case "reference": return false;
        }
        var mode = await UIServices.DisplayActionSheetAsync(page, Localized.DraftPage_AssetPanel_ImportMode, Localized._Cancel, null,
            Localized.DraftPage_AssetPanel_ImportCopy, Localized.DraftPage_AssetPanel_ImportReference);
        if (mode == Localized.DraftPage_AssetPanel_ImportCopy) return true;
        if (mode == Localized.DraftPage_AssetPanel_ImportReference) return false;
        return null;
    }

    internal static async Task<(bool Proceed, string ReplaceId)> CheckDuplicateAsync(Page page, string name, IEnumerable<AssetItem> items)
    {
        var existing = items.FirstOrDefault(asset => asset.Name == name);
        if (existing is null) return (true, "");
        var choice = await UIServices.DisplayActionSheetAsync(page, Localized.DraftPage_DuplicatedAsset(name, existing.Name),
            Localized._Cancel, null, Localized.DraftPage_DuplicatedAsset_Relpace, Localized.DraftPage_DuplicatedAsset_Skip,
            Localized.DraftPage_DuplicatedAsset_Together);
        if (choice == Localized.DraftPage_DuplicatedAsset_Relpace) return (true, existing.AssetId ?? "");
        return (choice == Localized.DraftPage_DuplicatedAsset_Together, "");
    }

    internal static async Task<AssetItem?> ImportGlobalAsync(string path, Page page, bool? copy = null, RemoteAssetEndpoint? remote = null,
        Page? transferOwner = null)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        if (remote is null && page is DraftPage draft) remote = draft.RemoteAssetsSession?.GlobalAssetEndpoint;
        copy = remote is not null ? true : copy ?? await PickImportModeAsync(page);
        if (copy is null) return null;
        path = Path.GetFullPath(path);
        string name = Path.GetFileNameWithoutExtension(path);
        var entered = await page.DisplayPromptAsync(Localized.AssetPage_AddAAsset_InputName, Path.GetFileName(path), Localized._OK,
            Localized._Cancel, initialValue: name);
        if (entered is null) return null;
        if (!string.IsNullOrWhiteSpace(entered)) name = entered.Trim();
        var type = AssetItem.GetAssetType(path);
        if (type == AssetType.Other)
        {
            var types = new Dictionary<string, AssetType>
            {
                [Localized.AssetPage_AssetType_Video] = AssetType.Video,
                [Localized.AssetPage_AssetType_Audio] = AssetType.Audio,
                [Localized.AssetPage_AssetType_Image] = AssetType.Image,
                [Localized.AssetPage_AssetType_Font] = AssetType.Font,
                [Localized.AssetPage_AssetType_VectorComposition] = AssetType.VectorComposition,
                [Localized.Subtitle_Title] = AssetType.Subtitle
            };
            var choice = await UIServices.DisplayActionSheetAsync(page, Localized.AssetPage_AssetType_Unknown(name),
                Localized._Cancel, null, types.Keys.ToArray());
            if (choice is null || !types.TryGetValue(choice, out type)) return null;
        }
        await using var remoteClient = remote?.Connect();
        var client = remoteClient ?? (page as DraftPage)?.EditingClient ?? LocalAssetLibrary.Client;
        var (proceed, replace) = await CheckDuplicateAsync(page, name, await LocalAssetLibrary.ListAsync(client, project: false));
        if (!proceed) return null;
        var proxy = SettingsManager.GetSetting("Edit_ProxyOption", "none");
        bool makeProxy = type == AssetType.Video && proxy != "never" && (proxy == "always" ||
            await page.DisplayAlertAsync(Localized.DraftPage_CreateProxy(name), Localized.DraftPage_CreateProxy_Info, Localized._Confirm, Localized._Cancel));
        var request = new AssetLibraryRequest
        {
            Operation = AssetLibraryOperation.Import, Name = name, ReplaceId = replace, SourcePath = path, AssetType = type, Copy = copy.Value
        };
        async Task<AssetItem> ImportAsync(IProgress<AssetTransferProgress>? progress, CancellationToken ct)
        {
            var imported = LocalAssetLibrary.Decode(remoteClient is not null
                ? await remoteClient.UploadAssetAsync(path, request, ct, progress)
                : await LocalAssetLibrary.ManageAsync(client, request, ct));
            if (makeProxy)
            {
                try
                {
                    await LocalAssetLibrary.ManageAsync(client, new()
                    {
                        Operation = AssetLibraryOperation.SetProxy, AssetId = imported.AssetId!, Proxy = true
                    }, ct);
                }
                catch (Exception ex) { Log(ex, $"Create proxy for {imported.Name}"); }
            }
            return imported;
        }

        var item = remoteClient is null ? await ImportAsync(null, CancellationToken.None)
            : await AssetTransferPage.RunAsync(transferOwner ?? page, Localized.AssetPage_Uploading, name, ImportAsync);
        if (remote is null)
        {
            await LocalAssetLibrary.RefreshAsync(client);
            if (type == AssetType.Font) TextServices.LoadFonts();
            if (type == AssetType.Video) _ = LocalAssetLibrary.BuildTimelineThumbnailsAsync(item);
        }
        return item;
    }

    internal static Task UploadReplacementAsync(Page owner, EditingClient editing, FileResult file, Func<Guid, CancellationToken, Task> apply)
        => AssetTransferPage.RunAsync(owner, Localized.AssetPage_Uploading, file.FileName, async (progress, ct) =>
        {
            await ApplyUploadedProjectFileAsync(editing, file, apply, ct, progress);
            return true;
        });

    internal static async Task ApplyUploadedProjectFileAsync(EditingClient editing, FileResult file, Func<Guid, CancellationToken, Task> apply,
        CancellationToken ct, IProgress<AssetTransferProgress>? progress = null)
    {
        string? localCopy = null;
        try
        {
            await using var source = await file.OpenReadAsync();
            if (!source.CanSeek)
            {
                localCopy = Path.Combine(MauiProgram.CachePath, $"project-upload-{Guid.NewGuid():N}");
                await using var cache = new FileStream(localCopy, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, useAsync: true);
                await source.CopyToAsync(cache, ct);
            }
            await using var buffered = localCopy is null ? null : new FileStream(localCopy, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, useAsync: true);
            await editing.ApplyUploadedProjectFileAsync(buffered ?? source, file.FileName,
                (id, token) => MainThread.InvokeOnMainThreadAsync(() => apply(id, token)), ct, progress);
        }
        finally
        {
            if (localCopy is not null)
            {
                try { File.Delete(localCopy); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Log(ex, "Clean temporary project upload"); }
            }
        }
    }
}
#endif
