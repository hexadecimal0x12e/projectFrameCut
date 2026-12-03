using projectFrameCut.Editing;
using projectFrameCut.Render.Contracts;
using WatsonWebserver.Core;
using WatsonHttpMethod = WatsonWebserver.Core.HttpMethod;

namespace projectFrameCut.IntegratedAPIServer;

public sealed partial class IntegratedApiServer
{
    private EditingServerHost? _globalAssetHost;
    private IRpcDispatcher? GlobalAssetDispatcher => _globalAssetHost?.GuiDispatcher ?? _editingDispatcher;

    private Task HandleGlobalAssetsRpcAsync(HttpContextBase context)
        => GlobalAssetDispatcher is { } dispatcher
            ? HandleRpcAsync(context, (request, ct) => DispatchAssetHttpAsync(dispatcher, request, project: false, ct),
                ValidateBearerToken(context), context.Token)
            : SendNotFoundAsync(context);

    private async Task HandleGlobalAssetDownloadAsync(HttpContextBase context, string path)
    {
        if (GlobalAssetDispatcher is not { } dispatcher || path.Split('/') is not ["", "assets", var assetId])
        { await SendNotFoundAsync(context).ConfigureAwait(false); return; }
        if (!ValidateBearerToken(context))
        {
            context.Response.StatusCode = 401;
            await context.Response.Send(context.Token).ConfigureAwait(false);
            return;
        }
        await SendAssetAsync(context, dispatcher, assetId, project: false, context.Token).ConfigureAwait(false);
    }

    private async Task HandleSessionAssetsAsync(HttpContextBase context, ManagedProjectSessions sessions, Guid id, string token, string asset, bool renderMedia)
    {
        using var session = sessions.Acquire(id, token, out var error);
        if (!renderMedia && context.Request.Method == WatsonHttpMethod.POST && asset == "rpc")
        {
            await HandleRpcAsync(context, async (request, ct) =>
            {
                if (session is null) return ManagedProjectSessions.RouteError(request, error);
                using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct, session.CancellationToken);
                try { return await DispatchAssetHttpAsync(session.Workers.Editing, request, project: true, lifetime.Token).ConfigureAwait(false); }
                catch (Exception ex) { return ProjectManagementService.Failure(request, ex); }
            }, token.Length != 0, context.Token).ConfigureAwait(false);
            return;
        }
        if (context.Request.Method != WatsonHttpMethod.GET)
        { await SendNotFoundAsync(context).ConfigureAwait(false); return; }
        if (session is null)
        {
            context.Response.StatusCode = error == RenderErrorCode.Unauthorized ? 401 : 404;
            await context.Response.Send(context.Token).ConfigureAwait(false);
            return;
        }
        if (renderMedia && session.Workers.Rendering is not null)
        { await SendNotFoundAsync(context).ConfigureAwait(false); return; }
        using var downloadLifetime = CancellationTokenSource.CreateLinkedTokenSource(context.Token, session.CancellationToken);
        await SendAssetAsync(context, session.Workers.Editing, asset, project: true, downloadLifetime.Token, renderMedia: renderMedia).ConfigureAwait(false);
    }

    private async Task HandleEditingAssetSessionAsync(HttpContextBase context, IRpcDispatcher editing, Guid id, string asset)
    {
        if (context.Request.Method == WatsonHttpMethod.POST && asset == "rpc")
        {
            await HandleRpcAsync(context, (request, ct) => DispatchAssetHttpAsync(editing, request, project: true, ct, id),
                ValidateBearerToken(context), context.Token).ConfigureAwait(false);
            return;
        }
        if (context.Request.Method != WatsonHttpMethod.GET)
        { await SendNotFoundAsync(context).ConfigureAwait(false); return; }
        if (!ValidateBearerToken(context))
        {
            context.Response.StatusCode = 401;
            await context.Response.Send(context.Token).ConfigureAwait(false);
            return;
        }
        await SendAssetAsync(context, editing, asset, project: true, context.Token, id).ConfigureAwait(false);
    }

    private static ValueTask<RenderResponseEnvelope> DispatchEditingHttpAsync(IRpcDispatcher dispatcher, RenderRequestEnvelope request,
        CancellationToken ct, bool serverToken = false)
    {
        switch ((EditingOperation)request.OperationCode)
        {
            case EditingOperation.ManageAssets:
                return DispatchAssetHttpAsync(dispatcher, request, project: true, ct);
            case EditingOperation.ImportGlobalAsset:
                if (serverToken)
                {
                    try
                    {
                        if (string.IsNullOrEmpty(RenderRpcSerializer.Deserialize<ImportGlobalAssetRequest>(request.Payload).SourcePath))
                            return dispatcher.DispatchAsync(request, ct);
                    }
                    catch (Exception)
                    { return ValueTask.FromResult(ProjectManagementService.Error(request, RenderErrorCode.InvalidRequest, "Invalid asset import request.")); }
                }
                return ValueTask.FromResult(ProjectManagementService.Error(request, RenderErrorCode.Unsupported, "Use /assets/rpc to upload media."));
            case EditingOperation.DeleteGlobalAsset:
                return serverToken ? dispatcher.DispatchAsync(request, ct)
                    : ValueTask.FromResult(ProjectManagementService.Error(request, RenderErrorCode.Unsupported, "Use /assets/rpc to manage the global asset library."));
            default:
                return dispatcher.DispatchAsync(request, ct);
        }
    }

    private static async ValueTask<RenderResponseEnvelope> DispatchAssetHttpAsync(IRpcDispatcher dispatcher, RenderRequestEnvelope envelope,
        bool project, CancellationToken ct, Guid editingSessionId = default)
    {
        if (envelope.OperationCode != (int)EditingOperation.ManageAssets)
            return ProjectManagementService.Error(envelope, RenderErrorCode.Unsupported, "This endpoint accepts asset library operations.");
        AssetLibraryRequest request;
        try { request = RenderRpcSerializer.Deserialize<AssetLibraryRequest>(envelope.Payload); }
        catch (Exception)
        { return ProjectManagementService.Error(envelope, RenderErrorCode.InvalidRequest, "Invalid asset library request."); }
        if (!string.IsNullOrEmpty(request.SourcePath) || request.RemoteSourceId != Guid.Empty || !string.IsNullOrEmpty(request.ProjectAssetId)
            || request.Operation == AssetLibraryOperation.Import && request.UploadId == Guid.Empty)
            return ProjectManagementService.Error(envelope, RenderErrorCode.InvalidRequest, "Upload the asset content before importing it.");
        if (request.RenderMedia || request.Operation is AssetLibraryOperation.FileInfo or AssetLibraryOperation.ReadFile or AssetLibraryOperation.RefreshRemote or AssetLibraryOperation.BuildTimelineThumbnails
            || request.Operation == AssetLibraryOperation.ImportShared && !project)
            return ProjectManagementService.Error(envelope, RenderErrorCode.Unsupported, "This asset operation is unavailable on the RPC endpoint.");
        request.Project = project;
        request.Persist = project;
        request.EditingSessionId = editingSessionId;
        if (request.Operation == AssetLibraryOperation.Remove && !project) request.DeleteFile = true;
        envelope.Payload = RenderRpcSerializer.Serialize(request);
        try { return await dispatcher.DispatchAsync(envelope, ct).ConfigureAwait(false); }
        catch (Exception ex) { return ProjectManagementService.Failure(envelope, ex); }
    }

    private static async Task SendAssetAsync(HttpContextBase context, IRpcDispatcher dispatcher, string encodedId, bool project,
        CancellationToken ct, Guid editingSessionId = default, bool renderMedia = false)
    {
        string assetId = Uri.UnescapeDataString(encodedId);
        if (assetId.Length == 0 || assetId.Contains('/') || assetId.Contains('\\'))
        { await SendNotFoundAsync(context).ConfigureAwait(false); return; }
        bool thumbnail = context.Request.RetrieveQueryValue("thumbnail") == "1";
        AssetLibraryResponse info;
        try
        {
            info = await ReadAssetAsync(dispatcher, new()
            {
                Operation = AssetLibraryOperation.FileInfo, Project = project, AssetId = assetId, Thumbnail = thumbnail,
                EditingSessionId = editingSessionId, RenderMedia = renderMedia
            }, ct).ConfigureAwait(false);
        }
        catch (RenderRpcException ex) when (ex.Error.Code is RenderErrorCode.ArtifactNotFound or RenderErrorCode.SessionNotFound)
        { await SendNotFoundAsync(context).ConfigureAwait(false); return; }

        context.Response.Headers["ETag"] = info.ETag;
        context.Response.Headers["Cache-Control"] = "private, no-cache";
        if (context.Request.RetrieveHeaderValue("If-None-Match") is { } validators
            && validators.Split(',', StringSplitOptions.TrimEntries).Any(value =>
                value == "*" || value == info.ETag || value == "W/" + info.ETag))
        {
            context.Response.StatusCode = 304;
            await context.Response.Send(ct).ConfigureAwait(false);
            return;
        }

        long offset = 0, count = info.Length;
        context.Response.Headers["Accept-Ranges"] = "bytes";
        context.Response.ContentType = AssetContentType(info.FileName);
        context.Response.Headers["Content-Disposition"] = "attachment; filename*=UTF-8''" + Uri.EscapeDataString(info.FileName);
        if (context.Request.RetrieveHeaderValue("Range") is { Length: > 0 } range
            && (context.Request.RetrieveHeaderValue("If-Range") is not { Length: > 0 } validator || validator == info.ETag))
        {
            if (!TryParseRange(range, info.Length, out offset, out long end))
            {
                context.Response.StatusCode = 416;
                context.Response.Headers["Content-Range"] = $"bytes */{info.Length}";
                await context.Response.Send(ct).ConfigureAwait(false);
                return;
            }
            context.Response.StatusCode = 206;
            context.Response.Headers["Content-Range"] = $"bytes {offset}-{end}/{info.Length}";
            count = end - offset + 1;
        }
        if (count == 0) { await context.Response.Send(ct).ConfigureAwait(false); return; }
        await using var stream = new AssetDownloadStream(dispatcher, project, assetId, thumbnail, info.ETag, offset, count, editingSessionId, renderMedia, ct);
        await context.Response.Send(count, stream, ct).ConfigureAwait(false);
    }

    private static string AssetContentType(string fileName) => Path.GetExtension(fileName).ToLowerInvariant() switch
    {
        ".webp" => "image/webp", ".gif" => "image/gif", ".svg" => "image/svg+xml",
        ".webm" => "video/webm", ".mov" => "video/quicktime", ".mkv" => "video/x-matroska",
        ".mp3" => "audio/mpeg", ".flac" => "audio/flac", ".m4a" => "audio/mp4", ".ogg" => "audio/ogg",
        ".ttf" => "font/ttf", ".otf" => "font/otf", ".vtt" => "text/vtt",
        _ => ArtifactContentType(fileName)
    };

    private static async ValueTask<AssetLibraryResponse> ReadAssetAsync(IRpcDispatcher dispatcher, AssetLibraryRequest request, CancellationToken ct)
    {
        var response = await dispatcher.DispatchAsync(new()
        {
            ClientId = "integrated-assets", OperationCode = (int)EditingOperation.ManageAssets,
            Payload = RenderRpcSerializer.Serialize(request)
        }, ct).ConfigureAwait(false);
        ProjectManagementClient.ThrowIfError(response);
        return RenderRpcSerializer.Deserialize<AssetLibraryResponse>(response.Payload);
    }

    private sealed class AssetDownloadStream(IRpcDispatcher dispatcher, bool project, string id, bool thumbnail, string etag,
        long offset, long length, Guid editingSessionId, bool renderMedia, CancellationToken lifetime) : Stream
    {
        private long _offset = offset;
        private long _remaining = length;
        private ReadOnlyMemory<byte> _chunk;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => length;
        public override long Position { get => length - _remaining; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) =>
            ReadAsync(buffer.AsMemory(offset, count), lifetime).AsTask().GetAwaiter().GetResult();
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
            ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            if (_remaining == 0 || buffer.Length == 0) return 0;
            if (_chunk.IsEmpty)
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetime, ct);
                var count = Math.Min(_remaining, AssetLibraryRequest.ChunkBytes);
                var result = await ReadAssetAsync(dispatcher, new()
                {
                    Operation = AssetLibraryOperation.ReadFile, Project = project, AssetId = id, Thumbnail = thumbnail,
                    ETag = etag, Offset = _offset, Length = count, EditingSessionId = editingSessionId, RenderMedia = renderMedia
                }, linked.Token).ConfigureAwait(false);
                if (result.Content.Length != count) throw new IOException("The asset changed during transfer.");
                _chunk = result.Content;
            }
            int read = Math.Min(buffer.Length, _chunk.Length);
            _chunk[..read].CopyTo(buffer);
            _chunk = _chunk[read..];
            _offset += read;
            _remaining -= read;
            return read;
        }
    }
}
