using System.Security.Cryptography;
using System.Text;
using projectFrameCut.Editing;
using projectFrameCut.Render.Contracts;
using projectFrameCut.Render.Plugin;
using projectFrameCut.Shared;

namespace projectFrameCut.Render.EncodeAndDecode;

/// <summary>
/// Resolves assets that are stored as persistent identifiers of the client's
/// <c>FilePayloadProvider</c>. The editing server is the only process allowed to talk to the
/// provider, so the render backend streams the bytes through the editing RPC endpoint.
/// </summary>
public static class FilePayloadSourceRuntime
{
    private static EditingClient? _client;

    public static bool IsAvailable => Volatile.Read(ref _client) is not null;

    public static void Attach(EditingClient client) => Volatile.Write(ref _client, client);

    public static void Detach(EditingClient client)
    {
        if (ReferenceEquals(Volatile.Read(ref _client), client)) Volatile.Write(ref _client, null);
    }

    public static string GetExtension(string path)
    {
        var id = FilePayloadReference.GetId(path);
        try
        {
            var stat = Client.StatFilePayloadAsync(id).AsTask().GetAwaiter().GetResult();
            return stat.File.Extension;
        }
        catch (Exception ex)
        {
            Log(ex, $"Read file payload descriptor {id}");
            return string.Empty;
        }
    }

    public static Stream OpenStream(string path)
    {
        var id = FilePayloadReference.GetId(path);
        var stat = Client.StatFilePayloadAsync(id).AsTask().GetAwaiter().GetResult();
        return new RemotePayloadStream(Client, id, stat.File.Length,
            $"\"{stat.File.Length:x}-{(stat.File.ModifiedAt == default ? 0 : stat.File.ModifiedAt.Ticks):x}\"");
    }

    public static long GetLength(string path)
    {
        using var stream = OpenStream(path);
        return stream.Length;
    }

    /// <summary>
    /// Some legacy plugins accept only a file path. Copy such payloads into a temporary cache
    /// file (never into the asset library) and return the path.
    /// </summary>
    public static string MaterializeToCache(string path, CancellationToken ct = default)
        => MaterializeToCacheAsync(path, ct).AsTask().GetAwaiter().GetResult();

    /// <summary>
    /// The drawing library only loads PNG/VFD directly. Decode payload images through FFmpeg
    /// and cache the result as PNG so photo clips also work for JPEG/HEIC inputs.
    /// </summary>
    public static async ValueTask<string> MaterializeImageAsPngAsync(string path, CancellationToken ct = default)
    {
        var id = FilePayloadReference.GetId(path);
        var descriptor = (await Client.StatFilePayloadAsync(id, ct).ConfigureAwait(false)).File;
        var etag = $"{descriptor.Length:x}-{(descriptor.ModifiedAt == default ? 0 : descriptor.ModifiedAt.Ticks):x}";
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("png\n" + id + "\n" + etag))).ToLowerInvariant();
        var directory = Path.Combine(Path.GetTempPath(), "projectFrameCut", "file-payloads");
        var destination = Path.Combine(directory, key + ".png");
        if (File.Exists(destination) && new FileInfo(destination).Length > 0) return destination;
        Directory.CreateDirectory(directory);
        var temp = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using var stream = OpenStream(path);
            using var video = PluginManager.CreateVideoSourceFromStream(stream, stream.Length,
                string.IsNullOrWhiteSpace(descriptor.Extension) ? Path.GetExtension(descriptor.Name) : descriptor.Extension);
            video.Initialize();
            using var frame = video.GetFrame(0U);
            frame.SaveToPng(temp);
            ct.ThrowIfCancellationRequested();
            File.Move(temp, destination, overwrite: true);
            return destination;
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }

    public static async ValueTask<string> MaterializeToCacheAsync(string path, CancellationToken ct = default)
    {
        var id = FilePayloadReference.GetId(path);
        var descriptor = (await Client.StatFilePayloadAsync(id, ct).ConfigureAwait(false)).File;
        var extension = SafeExtension(descriptor.Extension, descriptor.Name);
        var etag = $"{descriptor.Length:x}-{(descriptor.ModifiedAt == default ? 0 : descriptor.ModifiedAt.Ticks):x}";
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(id + "\n" + etag))).ToLowerInvariant();
        var directory = Path.Combine(Path.GetTempPath(), "projectFrameCut", "file-payloads");
        var destination = Path.Combine(directory, key + extension);
        if (File.Exists(destination) && new FileInfo(destination).Length == descriptor.Length) return destination;
        Directory.CreateDirectory(directory);
        var temp = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, useAsync: true))
            {
                long offset = 0;
                while (offset < descriptor.Length)
                {
                    ct.ThrowIfCancellationRequested();
                    int length = (int)Math.Min(FilePayloadProtocol.MaximumChunkBytes, descriptor.Length - offset);
                    var response = await Client.ReadFilePayloadAsync(new()
                    {
                        Id = id, Offset = offset, Length = length, ETag = etag
                    }, ct).ConfigureAwait(false);
                    if (response.Content.Length == 0) throw new EndOfStreamException("The file payload stream ended unexpectedly.");
                    await output.WriteAsync(response.Content, ct).ConfigureAwait(false);
                    offset += response.Content.Length;
                }
            }
            if (new FileInfo(temp).Length != descriptor.Length)
                throw new EndOfStreamException("The file payload was not fully materialized.");
            File.Move(temp, destination, overwrite: true);
            return destination;
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }

    private static EditingClient Client => Volatile.Read(ref _client)
        ?? throw new InvalidOperationException("No editing endpoint is attached to the render backend.");

    private static string SafeExtension(string extension, string name)
    {
        var candidate = string.IsNullOrWhiteSpace(extension) ? Path.GetExtension(name) : extension;
        if (candidate.Length is < 1 or > 20 || !candidate.StartsWith('.')) return string.Empty;
        return candidate.Skip(1).All(char.IsAsciiLetterOrDigit) ? candidate : string.Empty;
    }

    /// <summary>Seekable stream over the editing RPC asset/file payload endpoint.</summary>
    private sealed class RemotePayloadStream : Stream
    {
        private const int PageSize = 256 * 1024;
        private const int MaximumCachedPages = 8;

        private readonly EditingClient _client;
        private readonly string _id;
        private readonly long _length;
        private readonly string _etag;
        private readonly object _gate = new();
        private readonly Dictionary<long, byte[]> _pages = [];
        private readonly LinkedList<long> _pageOrder = [];
        private long _position;

        public RemotePayloadStream(EditingClient client, string id, long length, string etag)
        {
            _client = client;
            _id = id;
            _length = Math.Max(0, length);
            _etag = etag;
        }

        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => _length;
        public override long Position { get => Interlocked.Read(ref _position); set => Seek(value, SeekOrigin.Begin); }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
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
            var response = _client.ReadFilePayloadAsync(new()
            {
                Id = _id, Offset = offset, Length = length, ETag = _etag
            }).AsTask().GetAwaiter().GetResult();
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
    }
}
