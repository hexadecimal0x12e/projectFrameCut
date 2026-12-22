using projectFrameCut.Editing;
using projectFrameCut.Asset;
using projectFrameCut.ApplicationAPIBase.Workspace.Modules;
using projectFrameCut.Controls;
using projectFrameCut.DraftStuff;
using projectFrameCut.Render.RenderAPIBase.Project;
using projectFrameCut.Services;
using projectFrameCut.Shared;

namespace projectFrameCut;

public partial class DraftPage
{
    private readonly SemaphoreSlim _assetMutationGate = new(1, 1);
    private IReadOnlyDictionary<string, AssetItem> _remoteGlobalAssets = new Dictionary<string, AssetItem>(StringComparer.Ordinal);
    internal RemoteProjectSession? RemoteAssetsSession => _remoteProjectSession;
    internal IReadOnlyDictionary<string, AssetItem> GlobalAssetSnapshot
        => IsRemoteProject ? _remoteGlobalAssets : LocalAssetLibrary.Snapshot;

    internal async Task<IReadOnlyDictionary<string, AssetItem>> LoadGlobalAssetsAsync(CancellationToken ct = default)
    {
        if (_remoteProjectSession is not { } remote) return await LocalAssetLibrary.RefreshAsync(EditingClient, ct);
        var listed = await remote.GlobalAssetEndpoint.ListAsync(ct: ct);
        return _remoteGlobalAssets = LocalAssetLibrary.ToIndex(listed);
    }

    internal async Task<List<AssetItem>> LoadProjectAssetsAsync(CancellationToken ct = default)
    {
        await using var remote = _remoteProjectSession?.ProjectAssetEndpoint?.Connect();
        var editing = remote ?? EditingClient;
        return editing is null ? Assets.Values.ToList() : await LocalAssetLibrary.ListAsync(editing, project: true, ct);
    }

    internal async Task<AssetItem> MutateProjectAssetAsync(AssetLibraryRequest request, CancellationToken ct = default, Page? transferOwner = null)
    {
        await _assetMutationGate.WaitAsync(ct);
        try
        {
            await using var remote = _remoteProjectSession?.ProjectAssetEndpoint?.Connect();
            var editing = remote ?? EditingClient ?? throw new InvalidOperationException("Editing RPC is unavailable.");
            request.Project = true;
            request.Change ??= CaptureEditingChange(new()
            {
                Reason = projectFrameCut.ApplicationAPIBase.Project.ClipUpdateReason.PropertyChanged,
                DetailInfo = string.IsNullOrEmpty(request.Name) ? Assets.GetValueOrDefault(request.AssetId)?.Name : request.Name
            });
            AssetLibraryResponse response;
            using (BeginLocalEditingMutation())
            {
                if (IsRemoteProject && !(_remoteProjectSession?.IsLocalAssets ?? false) && request.Operation == AssetLibraryOperation.Import)
                {
                    var path = request.SourcePath;
                    response = transferOwner is null
                        ? await Task.Run(() => editing.UploadAssetAsync(path, request, ct), ct)
                        : await AssetTransferPage.RunAsync(transferOwner, Localized.AssetPage_Uploading, request.Name,
                            (progress, token) => editing.UploadAssetAsync(path, request, token, progress), ct);
                }
                else
                {
                    response = await LocalAssetLibrary.ManageAsync(editing, request, ct);
                }
                if (response.Version is { } revision) InitializeEditingVersion(revision);
            }
            var asset = LocalAssetLibrary.Decode(response);
            if (request.Operation != AssetLibraryOperation.SetProxy)
            {
                if (request.Operation == AssetLibraryOperation.Remove)
                {
                    Assets.TryRemove(asset.AssetId!, out _);
                }
                else
                {
                    Assets[asset.AssetId!] = asset;
                }
                await MainThread.InvokeOnMainThreadAsync(() => Workspace.GetModule<AssetModule>().Reset(Assets.Values));
                if (!IsReadonly && response.Version is { Changed: true } changed && request.Operation != AssetLibraryOperation.RefreshRemote
                    && EditingClient is { } projectEditing)
                    _ = RefreshHistoryAfterSaveAsync(projectEditing, changed, 600);
            }
            return asset;
        }
        finally { _assetMutationGate.Release(); }
    }

    internal async Task<AssetItem> AddRemoteAssetAsync(RemoteSource source, AssetItem asset, Page transferOwner, CancellationToken ct = default)
    {
        if (IsRemoteProject || IsReadonly) throw new InvalidOperationException(Localized.DraftPage_CannotSave_Readonly);
        var server = await RemoteSources.ConnectAsync(source, ct);
        var reference = new RemoteAssetReference(server.Manifest?.ServerId ?? source.Id, asset.AssetId!);
        if (Assets.Values.FirstOrDefault(a => a.RemoteSource is { } remote && remote.AssetId == reference.AssetId
            && (remote.SourceId == source.Id || remote.SourceId == reference.SourceId)) is { } existing)
            return await PrepareAssetForUseAsync(existing, project: true, ct: ct, transferOwner: transferOwner);
        var path = await DownloadReferencedAssetAsync(reference, asset.Name, transferOwner, ct);
        return await MutateProjectAssetAsync(new()
        {
            Operation = AssetLibraryOperation.Import, SourcePath = path, Name = asset.Name, AssetType = asset.AssetType,
            RemoteSourceId = reference.SourceId, RemoteAssetId = reference.AssetId
        }, ct);
    }

    internal async Task<AssetItem> PrepareAssetForUseAsync(AssetItem asset, bool project, bool localRead = false,
        CancellationToken ct = default, Page? transferOwner = null)
    {
        if (!project && !localRead && asset.AssetId is { } id && Assets.ContainsKey(id))
            return await MutateProjectAssetAsync(new()
            {
                Operation = AssetLibraryOperation.ImportShared, AssetId = id
            }, ct);
        if (localRead && asset.FilePayloadId is { Length: > 0 } payloadId)
        {
            var provider = EditingClient?.FilePayloadProvider ?? LocalAssetLibrary.Client.FilePayloadProvider;
            if (provider is not null)
            {
                var descriptor = (await provider.StatAsync(new() { Id = payloadId }, ct).ConfigureAwait(false)).File;
                var localPath = await AssetImportUi.MaterializePayloadToCacheAsync(provider, descriptor, ct).ConfigureAwait(false);
                return asset with { Path = localPath };
            }
        }
        if (_remoteProjectSession is { } session)
        {
            if (!localRead) return asset;
            var endpoint = project ? session.ProjectAssetEndpoint : session.GlobalAssetEndpoint;
            if (endpoint is null) throw new InvalidOperationException(Localized.HomePage_RemoteServerAddress);
            var localPath = transferOwner is null
                ? await Task.Run(() => endpoint.ResolveAsync(asset.AssetId!, ct: ct), ct)
                : await AssetTransferPage.RunAsync(transferOwner, Localized.AssetPage_Downloading, asset.Name,
                    (progress, token) => endpoint.ResolveAsync(asset.AssetId!, ct: token, progress: progress), ct);
            return asset with { Path = localPath };
        }
        if (!project || asset.RemoteSource is not { } source) return asset;
        var path = await DownloadReferencedAssetAsync(source, asset.Name, transferOwner, ct);
        return await AdoptRemoteAssetPathAsync(asset, source, path, ct);
    }

    private static Task<string> DownloadReferencedAssetAsync(RemoteAssetReference source, string name, Page? transferOwner, CancellationToken ct)
        => transferOwner is null ? Task.Run(() => RemoteAssetSources.ResolveAsync(source, ct), ct)
            : AssetTransferPage.RunAsync(transferOwner, Localized.AssetPage_Downloading, name,
                (progress, token) => RemoteAssetSources.ResolveAsync(source, token, progress), ct);

    private async Task<AssetItem> AdoptRemoteAssetPathAsync(AssetItem asset, RemoteAssetReference source, string path, CancellationToken ct)
    {
        if (string.Equals(path, asset.Path, StringComparison.Ordinal)) return asset;
        return await MutateProjectAssetAsync(new()
        {
            Operation = AssetLibraryOperation.RefreshRemote, AssetId = asset.AssetId!, SourcePath = path,
            RemoteSourceId = source.SourceId, RemoteAssetId = source.AssetId
        }, ct);
    }

    private async Task<bool> RefreshRemoteAssetsAsync(DraftStructureJSON draft, CancellationToken ct)
    {
        if (IsRemoteProject || !Assets.Values.Any(a => a.RemoteSource is not null)) return false;
        var used = ProjectAssetFile.ReferencedAssetIds(draft);
        var local = Assets.Values.Where(a => a.RemoteSource is not null && a.AssetId is { } id && used.Contains(id)).ToArray();
        var paths = await RemoteAssetSources.ResolveForAssetsAsync(local, ct);
        bool changed = false;
        foreach (var asset in local)
        {
            var resolved = await AdoptRemoteAssetPathAsync(asset, asset.RemoteSource!, paths[asset.RemoteSource!], ct);
            changed |= resolved.Path != asset.Path;
        }
        return changed;
    }

    internal async Task PrepareRemotePreviewAssetsAsync(CancellationToken ct)
    {
        if (IsRemoteProject || !Assets.Values.Any(a => a.RemoteSource is not null)) return;
        var draft = await MainThread.InvokeOnMainThreadAsync(() =>
            DraftImportAndExportHelper.ExportFromDraftPage(this, includeUiOnlyClips: false, rebuildEffects: false));
        if (!await RefreshRemoteAssetsAsync(draft, ct) || GetEditingVersion() is not { } revision) return;
        await SyncPreviewFromEditingAsync(revision, draft, ct);
        DynamicPreviewProvider.SetClips(previewer.Clips);
        ClearClipPreviews();
    }
}
