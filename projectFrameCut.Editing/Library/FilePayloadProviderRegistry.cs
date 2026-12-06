using System.Collections.Concurrent;
using projectFrameCut.Render.Contracts;

namespace projectFrameCut.Editing;

/// <summary>
/// Keeps the client-provided <c>FilePayloadProvider</c> RPC capabilities that are connected
/// to this editing server. The registry only stores opaque provider handles; the persistent
/// IDs themselves live in the asset database and in the provider's own database.
/// </summary>
public sealed class FilePayloadProviderRegistry
{
    private sealed class Entry
    {
        public FilePayloadCapabilityInfo Capability = new();
        public Func<RenderRequestEnvelope, CancellationToken, ValueTask<RenderResponseEnvelope>>? Callback;
        public long ConnectionToken;
    }

    private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _owners = new(StringComparer.Ordinal);
    private long _nextToken;

    /// <summary>Registers the duplex callback for a connected client. Dispose when the connection closes.</summary>
    public IDisposable Connect(string clientId, Func<RenderRequestEnvelope, CancellationToken, ValueTask<RenderResponseEnvelope>> callback)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(clientId);
        ArgumentNullException.ThrowIfNull(callback);
        var token = Interlocked.Increment(ref _nextToken);
        _entries.AddOrUpdate(clientId,
            _ => new Entry { Callback = callback, ConnectionToken = token },
            (_, existing) =>
            {
                existing.Callback = callback;
                existing.ConnectionToken = token;
                return existing;
            });
        return new Registration(this, clientId, token);
    }

    public FilePayloadCapabilityInfo Register(string clientId, FilePayloadCapabilityInfo capability)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(clientId);
        ArgumentNullException.ThrowIfNull(capability);
        var info = new FilePayloadCapabilityInfo
        {
            Available = capability.Available,
            ProviderName = capability.ProviderName,
            SupportsMultiple = capability.SupportsMultiple,
            SupportsDragDrop = capability.SupportsDragDrop,
            Persistent = capability.Persistent,
            SupportsAnyFileType = capability.SupportsAnyFileType,
            ClientId = clientId,
        };
        _entries.AddOrUpdate(clientId,
            _ => new Entry { Capability = info },
            (_, existing) =>
            {
                existing.Capability = info;
                return existing;
            });
        return info;
    }

    public void Unregister(string clientId) => _entries.TryRemove(clientId, out _);

    public bool HasProvider => _entries.Values.Any(entry => entry.Capability.Available && entry.Callback is not null);

    public FilePayloadCapabilityInfo? GetCapability(string? preferredClientId = null)
    {
        if (!string.IsNullOrWhiteSpace(preferredClientId) && _entries.TryGetValue(preferredClientId, out var preferred)
            && preference(preferred) is { } exact)
            return exact;
        Entry? best = null;
        foreach (var entry in _entries.Values)
            if (preference(entry) is not null) best = entry;
        return best?.Capability;

        static FilePayloadCapabilityInfo? preference(Entry entry)
            => entry.Capability.Available && entry.Callback is not null ? entry.Capability : null;
    }

    public async ValueTask<TResponse> InvokeAsync<TRequest, TResponse>(RenderOperation operation, TRequest payload,
        string? preferredClientId, CancellationToken cancellationToken, string? payloadId = null)
        where TResponse : class, new()
        => (await InvokeEntryAsync<TRequest, TResponse>(operation, payload, preferredClientId, cancellationToken, payloadId)
            .ConfigureAwait(false)).Response;

    private async ValueTask<(TResponse Response, string ClientId)> InvokeEntryAsync<TRequest, TResponse>(
        RenderOperation operation, TRequest payload, string? preferredClientId, CancellationToken cancellationToken,
        string? payloadId)
        where TResponse : class, new()
    {
        var entry = FindProvider(preferredClientId, payloadId) ?? throw new FilePayloadUnavailableException();
        var request = new RenderRequestEnvelope
        {
            RequestId = Guid.NewGuid(),
            ClientId = entry.ClientId,
            Operation = operation,
            Payload = RenderRpcSerializer.Serialize(payload),
        };
        var response = await entry.Callback!(request, cancellationToken).ConfigureAwait(false);
        if (response.Error is { } error) throw new RenderRpcException(error);
        return (RenderRpcSerializer.Deserialize<TResponse>(response.Payload), entry.ClientId);
    }

    public async ValueTask<FilePayloadPickResponse> PickAsync(FilePayloadPickRequest request, string? preferredClientId,
        CancellationToken cancellationToken)
    {
        var (response, clientId) = await InvokeEntryAsync<FilePayloadPickRequest, FilePayloadPickResponse>(
            RenderOperation.FilePayloadPick, request, preferredClientId, cancellationToken, null).ConfigureAwait(false);
        Remember(response.Files, clientId);
        return response;
    }

    public async ValueTask<FilePayloadImportResponse> ImportAsync(FilePayloadImportRequest request, string? preferredClientId,
        CancellationToken cancellationToken)
    {
        var (response, clientId) = await InvokeEntryAsync<FilePayloadImportRequest, FilePayloadImportResponse>(
            RenderOperation.FilePayloadImport, request, preferredClientId, cancellationToken, null).ConfigureAwait(false);
        Remember(response.Files, clientId);
        return response;
    }

    public async ValueTask<FilePayloadDescriptor> StatAsync(string id, string? preferredClientId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        var (response, clientId) = await InvokeEntryAsync<FilePayloadStatRequest, FilePayloadStatResponse>(
            RenderOperation.FilePayloadStat, new() { Id = id }, preferredClientId, cancellationToken, id).ConfigureAwait(false);
        _owners[id] = clientId;
        return response.File;
    }

    public async ValueTask<FilePayloadReadResponse> ReadAsync(FilePayloadReadRequest request, string? preferredClientId,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Id);
        if (request.Length is < 1 or > FilePayloadProtocol.MaximumChunkBytes)
            throw new ArgumentException("Invalid file payload read length.");
        if (request.Offset < 0) throw new ArgumentException("Invalid file payload read offset.");
        var response = await InvokeAsync<FilePayloadReadRequest, FilePayloadReadResponse>(RenderOperation.FilePayloadRead,
            request, preferredClientId, cancellationToken, request.Id).ConfigureAwait(false);
        if (response.Content.Length > request.Length) throw new InvalidDataException("The file payload provider returned too many bytes.");
        return response;
    }

    public async ValueTask ReleaseAsync(string id, string? preferredClientId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        _ = await InvokeAsync<FilePayloadReleaseRequest, EmptyResponse>(RenderOperation.FilePayloadRelease,
            new() { Id = id }, preferredClientId, cancellationToken, id).ConfigureAwait(false);
        _owners.TryRemove(id, out _);
    }

    /// <summary>Opens a seekable stream over a persistent payload. Reads are fetched lazily by byte range.</summary>
    public async ValueTask<FilePayloadStream> OpenReadAsync(string id, string? preferredClientId, CancellationToken cancellationToken)
    {
        var descriptor = await StatAsync(id, preferredClientId, cancellationToken).ConfigureAwait(false);
        return new FilePayloadStream(this, id, preferredClientId, descriptor.Length, FilePayloadStream.MakeETag(descriptor));
    }

    public static string MakeETag(FilePayloadDescriptor descriptor)
        => $"\"{descriptor.Length:x}-{(descriptor.ModifiedAt == default ? 0 : descriptor.ModifiedAt.Ticks):x}\"";

    private void Remember(IEnumerable<FilePayloadDescriptor> files, string clientId)
    {
        foreach (var file in files)
            if (!string.IsNullOrWhiteSpace(file.Id)) _owners[file.Id] = clientId;
    }

    private ProviderEntry? FindProvider(string? preferredClientId, string? payloadId = null)
    {
        if (!string.IsNullOrWhiteSpace(payloadId) && _owners.TryGetValue(payloadId, out var owner)
            && _entries.TryGetValue(owner, out var owned) && owned.Capability.Available && owned.Callback is not null)
            return new ProviderEntry(owner, owned.Callback);
        if (!string.IsNullOrWhiteSpace(preferredClientId) && _entries.TryGetValue(preferredClientId, out var preferred)
            && preferred.Capability.Available && preferred.Callback is not null)
            return new ProviderEntry(preferredClientId, preferred.Callback);
        ProviderEntry? best = null;
        foreach (var pair in _entries)
            if (pair.Value.Capability.Available && pair.Value.Callback is not null)
                best = new ProviderEntry(pair.Key, pair.Value.Callback);
        return best;
    }

    private sealed record ProviderEntry(string ClientId,
        Func<RenderRequestEnvelope, CancellationToken, ValueTask<RenderResponseEnvelope>> Callback);

    private sealed class Registration(FilePayloadProviderRegistry owner, string clientId, long token) : IDisposable
    {
        private int _disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            if (owner._entries.TryGetValue(clientId, out var entry) && entry.ConnectionToken == token)
            {
                owner._entries.TryRemove(clientId, out _);
                foreach (var pair in owner._owners)
                    if (pair.Value == clientId) owner._owners.TryRemove(pair.Key, out _);
            }
        }
    }
}

public sealed class FilePayloadUnavailableException()
    : InvalidOperationException("The connected file payload provider is not available.");

/// <summary>
/// Seekable, lazily fetched stream over a persistent file payload. It is used by the editing
/// server for asset probing/thumbnail generation and by the render backend as the decoder input.
/// </summary>
public sealed class FilePayloadStream : Stream
{
    private const int PageSize = 256 * 1024;
    private const int MaximumCachedPages = 8;

    private readonly FilePayloadProviderRegistry _registry;
    private readonly string _id;
    private readonly string? _preferredClientId;
    private readonly long _length;
    private readonly string _etag;
    private readonly object _gate = new();
    private readonly Dictionary<long, byte[]> _pages = [];
    private readonly LinkedList<long> _pageOrder = [];
    private long _position;
    private int _disposed;

    internal FilePayloadStream(FilePayloadProviderRegistry registry, string id, string? preferredClientId, long length, string etag)
    {
        _registry = registry;
        _id = id;
        _preferredClientId = preferredClientId;
        _length = Math.Max(0, length);
        _etag = etag;
    }

    public override bool CanRead => Volatile.Read(ref _disposed) == 0;
    public override bool CanSeek => CanRead;
    public override bool CanWrite => false;
    public override long Length => _length;
    public override long Position { get => Interlocked.Read(ref _position); set => Seek(value, SeekOrigin.Begin); }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        long position = Interlocked.Read(ref _position);
        if (position >= _length || buffer.Length == 0) return 0;
        int total = 0;
        while (total < buffer.Length && position < _length)
        {
            long pageIndex = position / PageSize;
            int pageOffset = (int)(position % PageSize);
            var page = GetPage(pageIndex);
            int count = Math.Min(buffer.Length - total, page.Length - pageOffset);
            if (count <= 0) break;
            page.AsSpan(pageOffset, count).CopyTo(buffer[total..]);
            total += count;
            position += count;
        }
        Interlocked.Exchange(ref _position, position);
        return total;
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        long position = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => checked(Interlocked.Read(ref _position) + offset),
            SeekOrigin.End => checked(_length + offset),
            _ => throw new ArgumentOutOfRangeException(nameof(origin)),
        };
        if (position < 0) throw new IOException("Cannot seek before the start of a file payload.");
        Interlocked.Exchange(ref _position, position);
        return position;
    }

    public override void Flush() { }
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    private byte[] GetPage(long pageIndex)
    {
        lock (_gate)
        {
            if (_pages.TryGetValue(pageIndex, out var cached))
            {
                _pageOrder.Remove(pageIndex);
                _pageOrder.AddFirst(pageIndex);
                return cached;
            }
        }

        long offset = pageIndex * PageSize;
        int length = (int)Math.Min(PageSize, _length - offset);
        var response = _registry.ReadAsync(new()
        {
            Id = _id,
            Offset = offset,
            Length = length,
            ETag = _etag,
        }, _preferredClientId, CancellationToken.None).AsTask().GetAwaiter().GetResult();
        if (response.Content.Length != length && length > 0)
            throw new EndOfStreamException("The file payload provider returned an incomplete range.");

        lock (_gate)
        {
            if (_pages.TryGetValue(pageIndex, out var cached)) return cached;
            _pages[pageIndex] = response.Content;
            _pageOrder.AddFirst(pageIndex);
            while (_pageOrder.Count > MaximumCachedPages)
            {
                var last = _pageOrder.Last!.Value;
                _pageOrder.RemoveLast();
                _pages.Remove(last);
            }
            return response.Content;
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) Interlocked.Exchange(ref _disposed, 1);
        lock (_gate)
        {
            _pages.Clear();
            _pageOrder.Clear();
        }
        base.Dispose(disposing);
    }

    internal static string MakeETag(FilePayloadDescriptor descriptor)
        => FilePayloadProviderRegistry.MakeETag(descriptor);
}
