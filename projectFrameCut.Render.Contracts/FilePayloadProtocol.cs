using ProtoBuf;

namespace projectFrameCut.Render.Contracts;

/// <summary>
/// Contract for the <c>FilePayloadProvider</c> RPC capability.
///
/// A client that owns access to user files (for example the main application on Android,
/// where access is granted through the Storage Access Framework) exposes this capability
/// to an editing server. The server stores only the opaque persistent <see cref="FilePayloadDescriptor.Id"/>;
/// it can later ask the same capability for a byte range and turn it into a <see cref="Stream"/>.
/// </summary>
public static class FilePayloadProtocol
{
    /// <summary>Prefix used by asset paths that are backed by a persistent file payload.</summary>
    public const string PathPrefix = "#FilePayload:";

    /// <summary>Maximum number of bytes returned by a single <see cref="FilePayloadReadRequest"/>.</summary>
    public const int MaximumChunkBytes = 4 * 1024 * 1024;
}

[ProtoContract]
public sealed class FilePayloadCapabilityInfo
{
    [ProtoMember(1)] public bool Available { get; set; }
    [ProtoMember(2)] public string ProviderName { get; set; } = string.Empty;
    [ProtoMember(3)] public bool SupportsMultiple { get; set; }
    [ProtoMember(4)] public bool SupportsDragDrop { get; set; }
    [ProtoMember(5)] public bool Persistent { get; set; }
    [ProtoMember(6)] public bool SupportsAnyFileType { get; set; }
    [ProtoMember(7)] public string ClientId { get; set; } = string.Empty;
}

/// <summary>
/// Describes one file that the provider has made permanent. The ID is opaque, persistent and
/// unique within the provider database; consumers must never interpret it as a path.
/// </summary>
[ProtoContract]
public sealed class FilePayloadDescriptor
{
    [ProtoMember(1)] public string Id { get; set; } = string.Empty;
    [ProtoMember(2)] public string Name { get; set; } = string.Empty;
    [ProtoMember(3)] public long Length { get; set; }
    [ProtoMember(4)] public string Extension { get; set; } = string.Empty;
    [ProtoMember(5)] public string MimeType { get; set; } = string.Empty;
    [ProtoMember(6)] public DateTime ModifiedAt { get; set; }
    /// <summary>Human readable location for diagnostics only. Never used for IO.</summary>
    [ProtoMember(7)] public string DisplayPath { get; set; } = string.Empty;
}

[ProtoContract]
public sealed class FilePayloadPickRequest
{
    [ProtoMember(1)] public string Title { get; set; } = string.Empty;
    [ProtoMember(2)] public bool AllowMultiple { get; set; }
    [ProtoMember(3)] public string MimeType { get; set; } = "*/*";
    [ProtoMember(4)] public List<string> Extensions { get; set; } = [];
}

[ProtoContract]
public sealed class FilePayloadPickResponse
{
    [ProtoMember(1)] public List<FilePayloadDescriptor> Files { get; set; } = [];
}

[ProtoContract]
public sealed class FilePayloadImportRequest
{
    /// <summary>Local paths or Android content URIs supplied by a drop operation.</summary>
    [ProtoMember(1)] public List<string> Sources { get; set; } = [];
}

[ProtoContract]
public sealed class FilePayloadImportResponse
{
    [ProtoMember(1)] public List<FilePayloadDescriptor> Files { get; set; } = [];
}

[ProtoContract]
public sealed class FilePayloadStatRequest
{
    [ProtoMember(1)] public string Id { get; set; } = string.Empty;
}

[ProtoContract]
public sealed class FilePayloadStatResponse
{
    [ProtoMember(1)] public FilePayloadDescriptor File { get; set; } = new();
}

[ProtoContract]
public sealed class FilePayloadReadRequest
{
    [ProtoMember(1)] public string Id { get; set; } = string.Empty;
    [ProtoMember(2)] public long Offset { get; set; }
    [ProtoMember(3)] public int Length { get; set; }
    [ProtoMember(4)] public string ETag { get; set; } = string.Empty;
}

[ProtoContract]
public sealed class FilePayloadReadResponse
{
    [ProtoMember(1)] public byte[] Content { get; set; } = [];
    [ProtoMember(2)] public long Length { get; set; }
    [ProtoMember(3)] public string ETag { get; set; } = string.Empty;
}

[ProtoContract]
public sealed class FilePayloadReleaseRequest
{
    [ProtoMember(1)] public string Id { get; set; } = string.Empty;
}

/// <summary>
/// Implemented by a client process that can persistently identify and reopen user files.
/// </summary>
/// <summary>
/// Raised when a persistent payload ID still exists but the underlying source (content URI,
/// file, or persisted permission) is gone. The stable marker lets UI layers recognize the
/// condition even after it has been wrapped in a remote RPC error.
/// </summary>
public sealed class FilePayloadSourceUnavailableException : Exception
{
    public const string Marker = "file-payload-source-unavailable";

    public FilePayloadSourceUnavailableException(string? detail = null)
        : base(string.IsNullOrWhiteSpace(detail) ? Marker : $"{Marker}: {detail}") { }
}

public interface IFilePayloadProvider
{
    FilePayloadCapabilityInfo Capability { get; }

    ValueTask<FilePayloadPickResponse> PickAsync(FilePayloadPickRequest request, CancellationToken cancellationToken = default);

    /// <summary>Converts dropped paths/content URIs into persistent payloads.</summary>
    ValueTask<FilePayloadImportResponse> ImportAsync(FilePayloadImportRequest request, CancellationToken cancellationToken = default);

    ValueTask<FilePayloadStatResponse> StatAsync(FilePayloadStatRequest request, CancellationToken cancellationToken = default);

    ValueTask<FilePayloadReadResponse> ReadAsync(FilePayloadReadRequest request, CancellationToken cancellationToken = default);

    /// <summary>Releases a payload (and any persisted URI permission) that is no longer referenced.</summary>
    ValueTask ReleaseAsync(FilePayloadReleaseRequest request, CancellationToken cancellationToken = default);
}

/// <summary>
/// Dispatches callback requests that the editing/render server sends to a connected
/// <see cref="IFilePayloadProvider"/>.
/// </summary>
public sealed class FilePayloadCallbackService(IFilePayloadProvider provider) : IRenderService
{
    public async ValueTask<RenderResponseEnvelope> DispatchAsync(RenderRequestEnvelope request, CancellationToken cancellationToken = default)
    {
        try
        {
            byte[] payload = request.Operation switch
            {
                RenderOperation.FilePayloadPick => RenderRpcSerializer.Serialize(
                    await provider.PickAsync(RenderRpcSerializer.Deserialize<FilePayloadPickRequest>(request.Payload), cancellationToken).ConfigureAwait(false)),
                RenderOperation.FilePayloadImport => RenderRpcSerializer.Serialize(
                    await provider.ImportAsync(RenderRpcSerializer.Deserialize<FilePayloadImportRequest>(request.Payload), cancellationToken).ConfigureAwait(false)),
                RenderOperation.FilePayloadStat => RenderRpcSerializer.Serialize(
                    await provider.StatAsync(RenderRpcSerializer.Deserialize<FilePayloadStatRequest>(request.Payload), cancellationToken).ConfigureAwait(false)),
                RenderOperation.FilePayloadRead => RenderRpcSerializer.Serialize(
                    await provider.ReadAsync(RenderRpcSerializer.Deserialize<FilePayloadReadRequest>(request.Payload), cancellationToken).ConfigureAwait(false)),
                RenderOperation.FilePayloadRelease => await ReleaseAsync(request, cancellationToken).ConfigureAwait(false),
                _ => throw new NotSupportedException($"File payload callback operation '{request.Operation}' is not supported."),
            };
            return new() { RequestId = request.RequestId, Payload = payload };
        }
        catch (OperationCanceledException ex)
        {
            return new() { RequestId = request.RequestId, Error = new(ex, RenderErrorCode.Canceled) };
        }
        catch (Exception ex)
        {
            return new() { RequestId = request.RequestId, Error = new(ex) };
        }
    }

    private async ValueTask<byte[]> ReleaseAsync(RenderRequestEnvelope request, CancellationToken cancellationToken)
    {
        await provider.ReleaseAsync(RenderRpcSerializer.Deserialize<FilePayloadReleaseRequest>(request.Payload), cancellationToken).ConfigureAwait(false);
        return RenderRpcSerializer.Serialize(new EmptyResponse());
    }
}

public static class FilePayloadReference
{
    public static string CreatePath(string id)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        return FilePayloadProtocol.PathPrefix + id;
    }

    public static bool IsPath(string? path)
        => path is { Length: > 0 } && path.StartsWith(FilePayloadProtocol.PathPrefix, StringComparison.Ordinal);

    public static bool TryGetId(string? path, out string id)
    {
        id = string.Empty;
        if (!IsPath(path)) return false;
        id = path![FilePayloadProtocol.PathPrefix.Length..];
        return id.Length > 0;
    }

    public static string GetId(string path)
        => TryGetId(path, out var id) ? id : throw new ArgumentException($"'{path}' is not a file payload path.", nameof(path));
}
