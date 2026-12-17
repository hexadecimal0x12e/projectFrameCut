#if !HEADLESS
using projectFrameCut.Controls;
using projectFrameCut.Editing;
using projectFrameCut.Render.Contracts;
using System.Security.Cryptography;
using System.Text;
using projectFrameCut.Render.RenderAPIBase.Project;
using projectFrameCut.Services;
using projectFrameCut.Shared;
using LocalizedResources;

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

    internal static bool CanUseFilePayloads(EditingClient? client)
        => client is { FilePayloadCapabilityAvailable: true } && client.FilePayloadProvider is { Capability.Available: true };

    /// <summary>Recognizes deleted/revoked payload sources through local and remote wrappers.</summary>
    internal static bool IsSourceUnavailable(Exception ex)
    {
        for (Exception? current = ex; current is not null; current = current.InnerException)
        {
            if (current is FileNotFoundException or FilePayloadSourceUnavailableException) return true;
            if (current is RenderRpcException rpc)
            {
                var text = rpc.Error.Message + "\n" + rpc.Error.Details;
                if (rpc.Error.Code == RenderErrorCode.ArtifactNotFound
                    || text.Contains(FilePayloadSourceUnavailableException.Marker, StringComparison.OrdinalIgnoreCase)
                    || text.Contains("Permission Denial", StringComparison.OrdinalIgnoreCase)
                    || text.Contains("SecurityException", StringComparison.OrdinalIgnoreCase)
                    || text.Contains("FileNotFoundException", StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }
        return false;
    }

    internal static Task ShowSourceUnavailableAsync(Page page, string name)
        => page.DisplayAlertAsync(Localized._Error, SimpleLocalizerBaseGeneratedHelper_PropertyPanel.PPLocalizedResources.ClipFallback_SourceMayDeleted_WithFileName(name), Localized._OK);

    internal static async Task<List<FilePayloadDescriptor>> PickFilePayloadsAsync(EditingClient client, Page page,
        CancellationToken ct = default)
    {
        var response = await client.PickFilePayloadsAsync(new()
        {
            Title = Localized.AssetPage_AddAAsset,
            AllowMultiple = true,
            MimeType = "*/*",
        }, ct).ConfigureAwait(false);
        return response.Files;
    }

    internal static async Task<AssetItem?> ImportGlobalPayloadAsync(FilePayloadDescriptor payload, Page page,
        RemoteAssetEndpoint? remote = null, Page? transferOwner = null, CancellationToken ct = default)
    {
        if (remote is not null)
        {
            // The remote asset library is owned by another server. Materialize the payload into
            // a temporary upload file instead of storing a reference that the server cannot read.
            var localClient = (page as DraftPage)?.EditingClient ?? LocalAssetLibrary.Client;
            var temporary = await MaterializePayloadAsync(localClient, payload, ct);
            try
            {
                return await ImportGlobalAsync(temporary, page, copy: true, remote, transferOwner, payload.Name);
            }
            finally
            {
                try { File.Delete(temporary); } catch (Exception ex) { Log(ex, "Delete temporary payload upload"); }
            }
        }
        if (string.IsNullOrWhiteSpace(payload.Id)) return null;
        string name = Path.GetFileNameWithoutExtension(payload.Name);
        var entered = await page.DisplayPromptAsync(Localized.AssetPage_AddAAsset_InputName, payload.Name, Localized._OK,
            Localized._Cancel, initialValue: name);
        if (entered is null) return null;
        if (!string.IsNullOrWhiteSpace(entered)) name = entered.Trim();
        var type = AssetItem.GetAssetType(payload.Name);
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
        var client = (page as DraftPage)?.EditingClient ?? LocalAssetLibrary.Client;
        var (proceed, replace) = await CheckDuplicateAsync(page, name, await LocalAssetLibrary.ListAsync(client, project: false));
        if (!proceed) return null;
        AssetItem imported;
        try
        {
            imported = LocalAssetLibrary.Decode(await LocalAssetLibrary.ManageAsync(client, new()
            {
                Operation = AssetLibraryOperation.Import,
                Name = name,
                ReplaceId = replace,
                AssetType = type,
                FilePayloadId = payload.Id,
                Copy = false,
            }, ct));
        }
        catch (Exception ex) when (IsSourceUnavailable(ex))
        {
            await ShowSourceUnavailableAsync(page, payload.Name);
            return null;
        }
        await LocalAssetLibrary.RefreshAsync(client);
        if (type == AssetType.Font) TextServices.LoadFonts();
        if (type == AssetType.Video) _ = LocalAssetLibrary.BuildTimelineThumbnailsAsync(imported);
        return imported;
    }

    private static Task<string> MaterializePayloadAsync(EditingClient client, FilePayloadDescriptor payload,
        CancellationToken ct)
        => MaterializePayloadToCacheAsync(client.FilePayloadProvider ?? throw new FilePayloadUnavailableException(),
            payload, ct);

    /// <summary>
    /// Returns a readable local path for a payload-backed asset, or null when the asset is not
    /// a payload reference. The result lives in the app cache and is not stored in the library.
    /// </summary>
    internal static async Task<string?> TryMaterializeLocalPathAsync(IFilePayloadProvider? provider, AssetItem asset,
        CancellationToken ct = default)
    {
        if (provider is null || asset.FilePayloadId is not { Length: > 0 } payloadId) return null;
        var descriptor = (await provider.StatAsync(new() { Id = payloadId }, ct)).File;
        return await MaterializePayloadToCacheAsync(provider, descriptor, ct);
    }

    internal static async Task<string> MaterializePayloadToCacheAsync(IFilePayloadProvider provider,
        FilePayloadDescriptor payload, CancellationToken ct)
    {
        var extension = string.IsNullOrWhiteSpace(payload.Extension) ? Path.GetExtension(payload.Name) : payload.Extension;
        if (extension.Length is < 2 or > 21 || extension.Skip(1).Any(c => !char.IsAsciiLetterOrDigit(c))) extension = "";
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            $"{payload.Id}\n{payload.Length}\n{payload.ModifiedAt.Ticks}"))).ToLowerInvariant();
        var directory = Path.Combine(MauiProgram.CachePath, "file-payloads");
        var path = Path.Combine(directory, key + extension);
        if (File.Exists(path) && new FileInfo(path).Length == payload.Length) return path;
        Directory.CreateDirectory(directory);
        try
        {
            await using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, useAsync: true);
            long offset = 0;
            while (offset < payload.Length)
            {
                ct.ThrowIfCancellationRequested();
                var response = await provider.ReadAsync(new()
                {
                    Id = payload.Id,
                    Offset = offset,
                    Length = (int)Math.Min(FilePayloadProtocol.MaximumChunkBytes, payload.Length - offset)
                }, ct).ConfigureAwait(false);
                if (response.Content.Length == 0) break;
                await output.WriteAsync(response.Content, ct).ConfigureAwait(false);
                offset += response.Content.Length;
            }
            if (offset != payload.Length)
                throw new EndOfStreamException("The file payload was not fully downloaded.");
            return path;
        }
        catch
        {
            try { File.Delete(path); } catch { }
            throw;
        }
    }

    internal static async Task<AssetItem?> ImportGlobalAsync(string path, Page page, bool? copy = null, RemoteAssetEndpoint? remote = null,
        Page? transferOwner = null, string? displayName = null)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        if (remote is null && page is DraftPage draft) remote = draft.RemoteAssetsSession?.GlobalAssetEndpoint;
        copy = remote is not null && !remote.UsesLocalSources ? true : copy ?? await PickImportModeAsync(page);
        if (copy is null) return null;
        path = Path.GetFullPath(path);
        string? filePayloadId = null;
        if (copy == false && remote is null)
        {
            var candidate = (page as DraftPage)?.EditingClient ?? LocalAssetLibrary.Client;
            if (CanUseFilePayloads(candidate))
            {
                try
                {
                    var payloads = await candidate!.ImportLocalFilePayloadsAsync(new() { Sources = [path] });
                    if (payloads.Files.Count == 1) filePayloadId = payloads.Files[0].Id;
                }
                catch (Exception ex) { Log(ex, $"Convert reference asset '{path}' to a file payload"); }
            }
        }
        string name = Path.GetFileNameWithoutExtension(displayName ?? path);
        var entered = await page.DisplayPromptAsync(Localized.AssetPage_AddAAsset_InputName, Path.GetFileName(displayName ?? path),
            Localized._OK, Localized._Cancel, initialValue: name);
        if (entered is null) return null;
        if (!string.IsNullOrWhiteSpace(entered)) name = entered.Trim();
        var type = AssetItem.GetAssetType(displayName ?? path);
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
        bool makeProxy = filePayloadId is null && type == AssetType.Video && proxy != "never" && (proxy == "always" ||
            await page.DisplayAlertAsync(Localized.DraftPage_CreateProxy(name), Localized.DraftPage_CreateProxy_Info, Localized._Confirm, Localized._Cancel));
        var request = new AssetLibraryRequest
        {
            Operation = AssetLibraryOperation.Import,
            Name = name,
            ReplaceId = replace,
            SourcePath = filePayloadId is null ? path : "",
            FilePayloadId = filePayloadId ?? "",
            AssetType = type,
            Copy = copy.Value
        };
        async Task<AssetItem> ImportAsync(IProgress<AssetTransferProgress>? progress, CancellationToken ct)
        {
            var imported = LocalAssetLibrary.Decode(remoteClient is not null && !(remote?.UsesLocalSources ?? false)
                ? await remoteClient.UploadAssetAsync(path, request, ct, progress)
                : await LocalAssetLibrary.ManageAsync(client, request, ct));
            if (makeProxy)
            {
                try
                {
                    await LocalAssetLibrary.ManageAsync(client, new()
                    {
                        Operation = AssetLibraryOperation.SetProxy,
                        AssetId = imported.AssetId!,
                        Proxy = true
                    }, ct);
                }
                catch (Exception ex) { Log(ex, $"Create proxy for {imported.Name}"); }
            }
            return imported;
        }

        bool upload = remoteClient is not null && !(remote?.UsesLocalSources ?? false);
        var item = upload ? await AssetTransferPage.RunAsync(transferOwner ?? page, Localized.AssetPage_Uploading, name, ImportAsync)
            : await ImportAsync(null, CancellationToken.None);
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
