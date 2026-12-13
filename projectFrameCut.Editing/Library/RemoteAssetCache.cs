using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using projectFrameCut.Render.Contracts;
using projectFrameCut.Render.RenderAPIBase.Project;
using projectFrameCut.Rpc;
using projectFrameCut.Shared;

namespace projectFrameCut.Editing;

public sealed class RemoteAssetCache(string userDataRoot)
{
    private const string IndexFileName = "index.json";
    private static readonly HttpClient Http = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        ConnectTimeout = TimeSpan.FromSeconds(3)
    })
    {
        Timeout = TimeSpan.FromSeconds(20)
    };
    private static readonly SemaphoreSlim[] AssetLocks = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private static readonly char[] InvalidFileNameChars = Path.GetInvalidFileNameChars();

    private sealed record CacheEntry(string FileName, string ETag, long Length);
    private sealed record CachedFile(string Path, CacheEntry Entry);

    private sealed class CacheIndex
    {
        public HashSet<Guid> SourceIds { get; init; } = [];
        public Dictionary<string, CacheEntry> Files { get; init; } = new(StringComparer.Ordinal);
    }

    private string CacheRoot { get; } = Path.GetFullPath(Path.Combine(userDataRoot, "Remote Assets"));

    public static Guid GetAddressId(Uri address)
        => new(SHA256.HashData(Encoding.UTF8.GetBytes(address.AbsoluteUri.TrimEnd('/'))).AsSpan(0, 16));

    public string? FindCompleted(RemoteAssetReference source)
    {
        if (string.IsNullOrWhiteSpace(source.AssetId)) return null;
        var key = AssetKey(source.AssetId, thumbnail: false, projectId: null);
        if (FindFile(ServerRoot(source.SourceId), key) is { } file) return file.Path;

        if (Directory.Exists(CacheRoot))
        {
            try
            {
                foreach (var root in Directory.EnumerateDirectories(CacheRoot))
                {
                    if (!Guid.TryParseExact(Path.GetFileName(root), "D", out var id) || id == source.SourceId) continue;
                    var index = ReadIndex(root);
                    if (!index.SourceIds.Contains(source.SourceId)) continue;
                    if (FindFile(root, key, index) is { } aliased) return aliased.Path;
                    if (FindLegacyFile([id.ToString("N")], source.AssetId, thumbnail: false) is { } legacy) return legacy.Path;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Logger.Log(ex, "Find remote asset cache source");
            }
        }

        var sourceKey = source.SourceId.ToString("N");
        var alias = Path.Combine(CacheRoot, Digest(sourceKey), "server-id");
        try
        {
            if (File.Exists(alias) && Guid.TryParse(File.ReadAllText(alias), out var id) && id != source.SourceId
                && FindCompleted(id, source.AssetId, legacySources: [id.ToString("N")]) is { } aliased)
                return aliased;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Logger.Log(ex, "Read legacy remote asset cache source");
        }
        return FindLegacyFile([sourceKey], source.AssetId, thumbnail: false)?.Path;
    }

    public string? FindCompleted(Guid serverId, string assetId, bool thumbnail = false, string? projectId = null,
        IEnumerable<string>? legacySources = null)
        => FindFile(ServerRoot(serverId), AssetKey(assetId, thumbnail, projectId))?.Path
            ?? FindLegacyFile(legacySources, assetId, thumbnail)?.Path;

    public string? FindProjectThumbnail(Guid serverId, string projectId, DateTime? lastChanged)
    {
        var path = ProjectThumbnailPath(serverId, projectId, lastChanged);
        try
        {
            var info = new FileInfo(path);
            return info.Exists && info.Length > 16 ? path : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public async Task<string> SaveProjectThumbnailAsync(Guid serverId, string projectId, DateTime? lastChanged,
        byte[] content, CancellationToken ct = default)
    {
        var path = ProjectThumbnailPath(serverId, projectId, lastChanged);
        if (File.Exists(path)) return path;
        var folder = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(folder);
        var temp = path + $".{Guid.NewGuid():N}.tmp";
        try
        {
            await File.WriteAllBytesAsync(temp, content, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            File.Move(temp, path, overwrite: true);
        }
        finally { if (File.Exists(temp)) DeleteTemporaryFile(temp); }
        CleanProjectThumbnails(folder, projectId, path);
        return path;
    }

    public async Task RememberServerAsync(Guid sourceId, Guid serverId, CancellationToken ct = default)
    {
        if (sourceId == serverId) return;
        var root = ServerRoot(serverId);
        if (ReadIndex(root).SourceIds.Contains(sourceId)) return;
        using var gate = await LockIndexAsync(root, ct).ConfigureAwait(false);
        var index = ReadIndex(root);
        if (index.SourceIds.Add(sourceId)) await WriteIndexAsync(root, index, ct).ConfigureAwait(false);
    }

    public async Task<string> DownloadAsync(Uri library, string token, Guid serverId, string assetId, bool thumbnail,
        CancellationToken ct, IProgress<AssetTransferProgress>? progress, string? projectId = null,
        IEnumerable<string>? legacySources = null, string? expectedETag = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(assetId);
        var root = ServerRoot(serverId);
        var key = AssetKey(assetId, thumbnail, projectId);
        var gate = AssetLocks[(HashCode.Combine(root, key) & int.MaxValue) % AssetLocks.Length];
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var current = FindFile(root, key);
            var legacy = current is null ? FindLegacyFile(legacySources, assetId, thumbnail) : null;
            var cached = current ?? legacy;
            if (expectedETag is not null && cached is { } file && file.Entry.ETag == expectedETag) return file.Path;
            var uri = new Uri(library.AbsoluteUri.TrimEnd('/') + "/" + Uri.EscapeDataString(assetId) + (thumbnail ? "?thumbnail=1" : ""));
            while (true)
            {
                using var response = await SendDownloadAsync(uri, token, cached?.Entry.ETag, ct).ConfigureAwait(false);
                if (expectedETag is not null)
                {
                    if (response.StatusCode != HttpStatusCode.NotModified) response.EnsureSuccessStatusCode();
                    var etag = response.StatusCode == HttpStatusCode.NotModified ? cached?.Entry.ETag : response.Headers.ETag?.ToString();
                    if (etag != expectedETag)
                        throw new RenderRpcException(new() { Code = RenderErrorCode.VersionConflict, Message = "Render media changed during download." });
                }
                if (response.StatusCode != HttpStatusCode.NotModified || cached is null)
                    return await StoreDownloadAsync(root, key, response, progress, ct).ConfigureAwait(false);
                if (HasLength(cached.Path, cached.Entry.Length))
                {
                    if (legacy is null) return cached.Path;
                    if (await PromoteLegacyAsync(root, key, legacy, ct).ConfigureAwait(false) is { } migrated) return migrated;
                }
                cached = null;
            }
        }
        finally { gate.Release(); }
    }

    public async Task<string?> ResolveTemplateAsync(EditingClient client, Guid serverId, Guid templateId, CancellationToken ct = default)
    {
        var root = ServerRoot(serverId);
        var key = $"templates/{templateId:D}/package";
        var request = new GetTemplateRequest { TemplateId = templateId, ETag = FindFile(root, key)?.Entry.ETag ?? "" };
        TemplatePackageResponse response;
        try
        {
            response = await client.GetTemplateAsync(request, ct).ConfigureAwait(false);
            if (response.NotModified)
            {
                if (FindFile(root, key) is { } cached && cached.Entry.ETag == request.ETag) return cached.Path;
                request.ETag = "";
                response = await client.GetTemplateAsync(request, ct).ConfigureAwait(false);
                if (response.NotModified) throw new InvalidDataException("The remote template package is missing from the cache.");
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && IsTransient(ex))
        {
            if (FindFile(root, key) is { } cached) return cached.Path;
            throw;
        }

        if (response.PackageContent.Length == 0)
        {
            if (!string.IsNullOrWhiteSpace(response.Error)) throw new FileNotFoundException(response.Error);
            return null;
        }

        var content = response.PackageContent;
        var etag = string.IsNullOrEmpty(response.ETag) ? Convert.ToHexString(SHA256.HashData(content)) : response.ETag;
        return await StoreAsync(root, key, ".pjfcTemplate", etag, content.LongLength,
            output => output.WriteAsync(content.AsMemory(), ct).AsTask(), ct).ConfigureAwait(false);
    }

    private static async Task<HttpResponseMessage> SendDownloadAsync(Uri uri, string token, string? etag, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (EntityTagHeaderValue.TryParse(etag, out var validator)) request.Headers.IfNoneMatch.Add(validator);
        return await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
    }

    private static Task<string> StoreDownloadAsync(string root, string key, HttpResponseMessage response,
        IProgress<AssetTransferProgress>? progress, CancellationToken ct)
    {
        response.EnsureSuccessStatusCode();
        var total = response.Content.Headers.ContentLength;
        var filename = response.Content.Headers.ContentDisposition?.FileNameStar
            ?? response.Content.Headers.ContentDisposition?.FileName?.Trim('"') ?? "";
        progress?.Report(new(0, total));
        return StoreAsync(root, key, GetExtension(filename), response.Headers.ETag?.ToString() ?? "", total,
            output => HttpRenderClientTransport.CopyResponseBodyAsync(response.Content, output, ct,
                progress is null ? null : length => progress.Report(new(length, total))), ct, progress);
    }

    private static async Task<string?> PromoteLegacyAsync(string root, string key, CachedFile legacy, CancellationToken ct)
    {
        try
        {
            return await StoreAsync(root, key, GetExtension(legacy.Path), legacy.Entry.ETag, legacy.Entry.Length, async output =>
            {
                await using var input = new FileStream(legacy.Path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 81920, useAsync: true);
                await input.CopyToAsync(output, ct).ConfigureAwait(false);
            }, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Logger.Log(ex, "Migrate remote asset cache file");
            return HasLength(legacy.Path, legacy.Entry.Length) ? legacy.Path : null;
        }
    }

    private static async Task<string> StoreAsync(string root, string key, string extension, string etag, long? expectedLength,
        Func<FileStream, Task> write, CancellationToken ct, IProgress<AssetTransferProgress>? progress = null)
    {
        var folder = GetFolder(root, key);
        var kind = key[(key.LastIndexOf('/') + 1)..];
        // Each revision has its own file so an opened project can keep reading the path it received.
        var filename = $"{kind}-{Guid.NewGuid():N}{extension}";
        var path = Path.Combine(folder, filename);
        var temp = path + ".tmp";
        Directory.CreateDirectory(folder);
        try
        {
            if (FindMatchingFile(root, key, etag, expectedLength) is { } existing) return existing.Path;

            long length;
            await using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                await write(output).ConfigureAwait(false);
                length = output.Length;
            }
            if (expectedLength is { } expected && length != expected)
                throw new EndOfStreamException("The remote asset cache file is incomplete.");
            progress?.Report(new(length, expectedLength ?? length, IsFinalizing: true));

            using var gate = await LockIndexAsync(root, ct).ConfigureAwait(false);
            var index = ReadIndex(root);
            if (FindMatchingFile(root, key, etag, length, index) is { } matching) return matching.Path;
            ct.ThrowIfCancellationRequested();
            File.Move(temp, path);
            try
            {
                index.Files[key] = new(filename, etag, length);
                await WriteIndexAsync(root, index, ct).ConfigureAwait(false);
            }
            catch
            {
                DeleteTemporaryFile(path);
                throw;
            }
            return path;
        }
        finally { if (File.Exists(temp)) DeleteTemporaryFile(temp); }
    }

    private string ServerRoot(Guid serverId) => Path.Combine(CacheRoot, serverId.ToString("D"));

    private string ProjectThumbnailPath(Guid serverId, string projectId, DateTime? lastChanged)
        => Path.Combine(ServerRoot(serverId), "projectThumbs",
            $"{PathSegment(projectId)}-{(lastChanged ?? DateTime.MinValue).Ticks}.png");

    private static void CleanProjectThumbnails(string folder, string projectId, string keep)
    {
        var prefix = PathSegment(projectId) + "-";
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        try
        {
            foreach (var file in Directory.EnumerateFiles(folder, prefix + "*.png"))
                if (!string.Equals(file, keep, comparison)) File.Delete(file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Logger.Log(ex, "Clean remote project thumbnail cache");
        }
    }

    private static string AssetKey(string assetId, bool thumbnail, string? projectId)
        => (projectId is null ? "globalAsset/" : $"projectAsset/{PathSegment(projectId)}/")
            + PathSegment(assetId) + (thumbnail ? "/thumbnail" : "/source");

    private static string GetFolder(string root, string key)
        => Path.Combine(root, key[..key.LastIndexOf('/')].Replace('/', Path.DirectorySeparatorChar));

    private static string GetExtension(string filename)
    {
        var extension = Path.GetExtension(filename);
        return extension.Length is > 1 and <= 20 && extension.Skip(1).All(char.IsAsciiLetterOrDigit) ? extension : "";
    }

    private static string PathSegment(string value)
    {
        if (value.Length is > 0 and <= 100 && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
        {
            var upper = value.ToUpperInvariant();
            if (upper is not ("CON" or "PRN" or "AUX" or "NUL") && !(upper.Length == 4 && char.IsAsciiDigit(upper[3])
                && (upper.StartsWith("COM", StringComparison.Ordinal) || upper.StartsWith("LPT", StringComparison.Ordinal))))
                return value;
        }
        return "~" + Digest(value);
    }

    private CachedFile? FindLegacyFile(IEnumerable<string>? sources, string assetId, bool thumbnail)
    {
        if (sources is null) return null;
        var key = Digest(assetId);
        foreach (var source in sources.Distinct(StringComparer.Ordinal))
        {
            var folder = Path.Combine(CacheRoot, Digest(source), key, thumbnail ? "thumbnail" : "source");
            if (FindFile(folder, ReadJson<CacheEntry>(Path.Combine(folder, "current.json"))) is { } cached) return cached;
        }
        return null;
    }

    private static CachedFile? FindMatchingFile(string root, string key, string etag, long? length, CacheIndex? index = null)
        => etag.Length > 0 && length is { } expected && FindFile(root, key, index) is { } file
            && file.Entry.ETag == etag && file.Entry.Length == expected ? file : null;

    private static CachedFile? FindFile(string root, string key, CacheIndex? index = null)
        => (index ?? ReadIndex(root)).Files.TryGetValue(key, out var entry) ? FindFile(GetFolder(root, key), entry) : null;

    private static CachedFile? FindFile(string folder, CacheEntry? entry)
    {
        if (entry?.FileName is not { Length: > 0 } name || name is "." or ".."
            || name.IndexOfAny(['/', '\\', ':']) >= 0 || name.IndexOfAny(InvalidFileNameChars) >= 0) return null;
        var path = Path.Combine(folder, name);
        return HasLength(path, entry.Length) ? new(path, entry) : null;
    }

    private static bool HasLength(string path, long length)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists && info.Length == length;
        }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

    private static CacheIndex ReadIndex(string root)
        => ReadJson<CacheIndex>(Path.Combine(root, IndexFileName)) is { SourceIds: not null, Files: not null } index ? index : new();

    private static T? ReadJson<T>(string path) where T : class
    {
        if (!File.Exists(path)) return null;
        try
        {
            using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return JsonSerializer.Deserialize<T>(input, JsonOptions);
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            Logger.Log(ex, "Read remote asset cache index");
            return null;
        }
    }

    private static async Task<FileStream> LockIndexAsync(string root, CancellationToken ct)
    {
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, IndexFileName + ".lock");
        for (int i = 0; ; i++)
        {
            ct.ThrowIfCancellationRequested();
            try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException ex) when (i < 100 && (ex.HResult & 0xffff) is 11 or 32 or 33 or 35)
            {
                await Task.Delay(50, ct).ConfigureAwait(false);
            }
        }
    }

    private static async Task WriteIndexAsync(string root, CacheIndex index, CancellationToken ct)
    {
        var path = Path.Combine(root, IndexFileName);
        var temp = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            await using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
                await JsonSerializer.SerializeAsync(output, index, JsonOptions, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            File.Move(temp, path, overwrite: true);
        }
        finally { if (File.Exists(temp)) DeleteTemporaryFile(temp); }
    }

    private static bool IsTransient(Exception ex) => ex switch
    {
        HttpRequestException http => http.StatusCode is null or HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests
            || (int)http.StatusCode.GetValueOrDefault() >= 500,
        OperationCanceledException or HttpIOException or EndOfStreamException => true,
        _ => false
    };

    private static string Digest(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    private static void DeleteTemporaryFile(string path)
    {
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Logger.Log(ex, "Clean incomplete remote asset cache write");
        }
    }
}
