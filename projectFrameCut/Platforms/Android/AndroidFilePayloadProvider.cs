using Android.App;
using Android.Content;
using Android.Database;
using Android.OS;
using projectFrameCut.Render.Contracts;
using projectFrameCut.Services;
using projectFrameCut.Shared;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace projectFrameCut.Platforms.Android;

/// <summary>
/// Android implementation of the <c>FilePayloadProvider</c> RPC capability.
///
/// Files are opened through the Storage Access Framework and their read permission is made
/// persistent with <see cref="ContentResolver.TakePersistableUriPermission"/>. The mapping
/// <c>payload ID -&gt; content URI</c> is stored in the provider's own JSON database, so the
/// editing server only has to keep the opaque ID and no second copy of the file is created.
/// </summary>
internal sealed class AndroidFilePayloadProvider : IFilePayloadProvider
{
    internal const int PickRequestCode = 0x4650;

    private static readonly object PickGate = new();
    private static TaskCompletionSource<FilePayloadPickResponse>? _pendingPick;

    private readonly Context _context = global::Android.App.Application.Context
        ?? throw new InvalidOperationException("The Android application context is unavailable.");
    private readonly FilePayloadDatabase _database;

    public AndroidFilePayloadProvider()
    {
        var directory = _context.FilesDir?.AbsolutePath
            ?? throw new IOException("The Android private files directory is unavailable.");
        _database = new FilePayloadDatabase(Path.Combine(directory, "file-payloads.json"));
    }

    public FilePayloadCapabilityInfo Capability => new()
    {
        Available = true,
        ProviderName = "Android Storage Access Framework",
        SupportsMultiple = true,
        SupportsDragDrop = true,
        Persistent = true,
        SupportsAnyFileType = true,
    };

    public async ValueTask<FilePayloadPickResponse> PickAsync(FilePayloadPickRequest request, CancellationToken cancellationToken = default)
    {
        var activity = Microsoft.Maui.ApplicationModel.Platform.CurrentActivity
            ?? throw new InvalidOperationException("The current Android activity is unavailable.");
        var completion = new TaskCompletionSource<FilePayloadPickResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (PickGate)
        {
            if (_pendingPick is not null)
                throw new InvalidOperationException("Another file picker is already open.");
            _pendingPick = completion;
        }
        try
        {
            await Microsoft.Maui.ApplicationModel.MainThread.InvokeOnMainThreadAsync(() =>
            {
                using var intent = BuildPickIntent(request);
                activity.StartActivityForResult(intent, PickRequestCode);
            }).ConfigureAwait(false);
            using var registration = cancellationToken.Register(() => completion.TrySetCanceled(cancellationToken));
            return await completion.Task.ConfigureAwait(false);
        }
        finally
        {
            lock (PickGate) _pendingPick = null;
        }
    }

    public ValueTask<FilePayloadImportResponse> ImportAsync(FilePayloadImportRequest request, CancellationToken cancellationToken = default)
    {
        var files = new List<FilePayloadDescriptor>();
        foreach (var source in request.Sources.Distinct(StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                files.Add(source.StartsWith("content://", StringComparison.OrdinalIgnoreCase)
                    ? RegisterUri(global::Android.Net.Uri.Parse(source)!)
                    : RegisterPath(source));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Java.Lang.SecurityException or Java.IO.IOException)
            {
                Log(ex, $"Import dropped file '{source}'");
            }
        }
        return ValueTask.FromResult(new FilePayloadImportResponse { Files = files });
    }

    public ValueTask<FilePayloadStatResponse> StatAsync(FilePayloadStatRequest request, CancellationToken cancellationToken = default)
    {
        var entry = _database.Find(request.Id) ?? throw new FilePayloadSourceUnavailableException(request.Id);
        using var descriptor = OpenDescriptor(entry);
        long length = descriptor is { StatSize: > 0 } ? descriptor.StatSize : entry.Length;
        return ValueTask.FromResult(new FilePayloadStatResponse { File = entry.ToDescriptor(length) });
    }

    public ValueTask<FilePayloadReadResponse> ReadAsync(FilePayloadReadRequest request, CancellationToken cancellationToken = default)
    {
        if (request.Length is < 1 or > FilePayloadProtocol.MaximumChunkBytes)
            throw new ArgumentException("Invalid file payload read length.");
        var entry = _database.Find(request.Id) ?? throw new FilePayloadSourceUnavailableException(request.Id);
        using var descriptor = OpenDescriptor(entry);
        long total = descriptor.StatSize > 0 ? descriptor.StatSize : entry.Length;
        string etag = entry.MakeETag(total);
        if (!string.IsNullOrEmpty(request.ETag) && !string.Equals(request.ETag, etag, StringComparison.Ordinal))
            throw new IOException("The file payload has changed since it was added.");
        if (request.Offset >= total) return ValueTask.FromResult(new FilePayloadReadResponse { Content = [], Length = total, ETag = etag });

        int length = (int)Math.Min(request.Length, total - request.Offset);
        byte[] content;
        try
        {
            using var input = new Java.IO.FileInputStream(descriptor.FileDescriptor);
            try { input.Channel.Position(request.Offset); }
            catch (Java.IO.IOException)
            {
                // Some document providers are not seekable; reopen and skip instead of buffering the file.
                if (request.Offset > 0) input.Skip(request.Offset);
            }
            content = new byte[length];
            int read = 0;
            while (read < length)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int count = input.Read(content, read, length - read);
                if (count <= 0) break;
                read += count;
            }
            if (read != length) content = content[..read];
        }
        catch (Exception ex) when (ex is Java.IO.IOException or Java.Lang.SecurityException)
        {
            throw new FilePayloadSourceUnavailableException(entry.Name);
        }
        return ValueTask.FromResult(new FilePayloadReadResponse { Content = content, Length = total, ETag = etag });
    }

    public ValueTask ReleaseAsync(FilePayloadReleaseRequest request, CancellationToken cancellationToken = default)
    {
        var entry = _database.Remove(request.Id);
        if (entry is not null && entry.IsContentUri)
        {
            try
            {
                _context.ContentResolver!.ReleasePersistableUriPermission(global::Android.Net.Uri.Parse(entry.Source)!,
                    ActivityFlags.GrantReadUriPermission);
            }
            catch (Exception ex) when (ex is Java.Lang.SecurityException or Java.IO.IOException) { }
        }
        return ValueTask.CompletedTask;
    }

    internal static bool HandleActivityResult(int requestCode, Result resultCode, Intent? data)
    {
        if (requestCode != PickRequestCode) return false;
        TaskCompletionSource<FilePayloadPickResponse>? pending;
        lock (PickGate)
        {
            pending = _pendingPick;
            _pendingPick = null;
        }
        if (pending is null) return true;
        if (resultCode != Result.Ok || data is null)
        {
            pending.TrySetResult(new FilePayloadPickResponse());
            return true;
        }
        try
        {
            var provider = FilePayloadProviderService.Provider as AndroidFilePayloadProvider;
            if (provider is null) throw new InvalidOperationException("The Android file payload provider is unavailable.");
            var uris = CollectUris(data);
            var response = new FilePayloadPickResponse { Files = uris.Select(provider.RegisterUri).ToList() };
            pending.TrySetResult(response);
        }
        catch (Exception ex)
        {
            pending.TrySetException(ex);
        }
        return true;
    }

    private static List<global::Android.Net.Uri> CollectUris(Intent data)
    {
        var result = new List<global::Android.Net.Uri>();
        if (data.ClipData is { } clip)
        {
            for (int i = 0; i < clip.ItemCount; i++)
                if (clip.GetItemAt(i)?.Uri is { } uri) result.Add(uri);
        }
        if (data.Data is { } single && !result.Contains(single)) result.Add(single);
        return result;
    }

    private static Intent BuildPickIntent(FilePayloadPickRequest request)
    {
        var intent = new Intent(Intent.ActionOpenDocument);
        intent.AddCategory(Intent.CategoryOpenable);
        intent.AddFlags(ActivityFlags.GrantReadUriPermission | ActivityFlags.GrantPersistableUriPermission);
        intent.PutExtra(Intent.ExtraAllowMultiple, request.AllowMultiple);
        var mimeTypes = request.Extensions.Select(MimeForExtension).Where(m => m is { Length: > 0 }).Distinct().ToArray();
        if (mimeTypes.Length > 0) intent.PutExtra(Intent.ExtraMimeTypes, mimeTypes);
        intent.SetType(string.IsNullOrWhiteSpace(request.MimeType) ? "*/*" : request.MimeType);
        return intent;
    }

    private static string MimeForExtension(string extension) => extension.ToLowerInvariant() switch
    {
        ".mp4" or ".mov" or ".avi" or ".mkv" or ".webm" or ".m4v" => "video/*",
        ".mp3" or ".wav" or ".aac" or ".flac" or ".ogg" or ".m4a" => "audio/*",
        ".jpg" or ".jpeg" or ".png" or ".bmp" or ".gif" or ".webp" or ".heic" or ".tif" or ".tiff" => "image/*",
        ".ttf" or ".otf" or ".ttc" => "font/*",
        ".srt" or ".vtt" or ".ass" or ".ssa" => "text/*",
        ".json" or ".svg" or ".pjfcvec" => "application/*",
        _ => "*/*",
    };

    private FilePayloadDescriptor RegisterUri(global::Android.Net.Uri uri)
    {
        var resolver = _context.ContentResolver ?? throw new IOException("The Android content resolver is unavailable.");
        try
        {
            // Persist the grant so the provider can reopen this exact document after a restart.
            resolver.TakePersistableUriPermission(uri, ActivityFlags.GrantReadUriPermission);
        }
        catch (Exception ex) when (ex is Java.Lang.SecurityException or Java.IO.IOException)
        {
            // Some providers ignore persistable grants; the payload still works while the
            // content permission remains valid.
            Log(ex, $"Take persistable URI permission for {uri}");
        }

        string name = QueryDisplayName(resolver, uri) ?? uri.LastPathSegment ?? ("file-" + Guid.NewGuid().ToString("N"));
        long length = QuerySize(resolver, uri);
        string mime = SafeMimeType(resolver, uri);
        if (_database.FindBySource(uri.ToString()) is { } existing)
            return existing.ToDescriptor(length);
        var entry = new FilePayloadEntry
        {
            Id = Guid.NewGuid().ToString("N"),
            Source = uri.ToString(),
            IsContentUri = true,
            Name = name,
            Extension = Path.GetExtension(name),
            MimeType = mime,
            Length = length,
            ModifiedAt = DateTime.UtcNow,
        };
        _database.Upsert(entry);
        return entry.ToDescriptor(length);
    }

    private FilePayloadDescriptor RegisterPath(string path)
    {
        var info = new FileInfo(path);
        if (!info.Exists) throw new FileNotFoundException("The dropped file was not found.", path);
        if (_database.FindBySource(info.FullName) is { } existing)
            return existing.ToDescriptor(info.Length);
        var entry = new FilePayloadEntry
        {
            Id = Guid.NewGuid().ToString("N"),
            Source = info.FullName,
            IsContentUri = false,
            Name = info.Name,
            Extension = info.Extension,
            MimeType = MimeForExtension(info.Extension),
            Length = info.Length,
            ModifiedAt = info.LastWriteTimeUtc,
        };
        _database.Upsert(entry);
        return entry.ToDescriptor(info.Length);
    }

    private ParcelFileDescriptor OpenDescriptor(FilePayloadEntry entry)
    {
        try
        {
            ParcelFileDescriptor? descriptor = entry.IsContentUri
                ? _context.ContentResolver?.OpenFileDescriptor(global::Android.Net.Uri.Parse(entry.Source)!, "r")
                : ParcelFileDescriptor.Open(new Java.IO.File(entry.Source), ParcelFileMode.ReadOnly);
            return descriptor ?? throw new FilePayloadSourceUnavailableException(entry.Name);
        }
        catch (Exception ex) when (ex is Java.Lang.SecurityException or Java.IO.IOException or FileNotFoundException)
        {
            // The document may have been deleted, revoked, or the persisted grant may no longer
            // cover it. Surface a stable marker instead of a raw provider SecurityException.
            throw new FilePayloadSourceUnavailableException(entry.Name);
        }
    }

    private static string? QueryDisplayName(ContentResolver resolver, global::Android.Net.Uri uri)
        => QueryString(resolver, uri, "_display_name");

    private static long QuerySize(ContentResolver resolver, global::Android.Net.Uri uri)
    {
        if (TryQueryLong(resolver, uri, "_size", out var size)) return size;
        try
        {
            using var descriptor = resolver.OpenFileDescriptor(uri, "r");
            return descriptor?.StatSize ?? 0;
        }
        catch (Exception ex) when (ex is Java.IO.IOException or Java.Lang.SecurityException) { return 0; }
    }

    private static string SafeMimeType(ContentResolver resolver, global::Android.Net.Uri uri)
    {
        try { return resolver.GetType(uri) ?? "application/octet-stream"; }
        catch (Exception ex) when (ex is Java.IO.IOException or Java.Lang.SecurityException) { return "application/octet-stream"; }
    }

    private static string? QueryString(ContentResolver resolver, global::Android.Net.Uri uri, string column)
    {
        try
        {
            using ICursor? cursor = resolver.Query(uri, [column], null, null, null);
            if (cursor is null || !cursor.MoveToFirst()) return null;
            int index = cursor.GetColumnIndex(column);
            return index < 0 || cursor.IsNull(index) ? null : cursor.GetString(index);
        }
        catch (Exception ex) when (ex is Java.IO.IOException or Java.Lang.SecurityException or ArgumentException) { return null; }
    }

    private static bool TryQueryLong(ContentResolver resolver, global::Android.Net.Uri uri, string column, out long value)
    {
        value = 0;
        try
        {
            using ICursor? cursor = resolver.Query(uri, [column], null, null, null);
            if (cursor is null || !cursor.MoveToFirst()) return false;
            int index = cursor.GetColumnIndex(column);
            if (index < 0 || cursor.IsNull(index)) return false;
            value = cursor.GetLong(index);
            return true;
        }
        catch (Exception ex) when (ex is Java.IO.IOException or Java.Lang.SecurityException or ArgumentException) { return false; }
    }
}

internal sealed class FilePayloadDatabase
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly object _gate = new();
    private readonly string _path;
    private Dictionary<string, FilePayloadEntry> _entries;

    public FilePayloadDatabase(string path)
    {
        _path = path;
        _entries = Load(path);
    }

    public FilePayloadEntry? Find(string id)
    {
        lock (_gate) return _entries.GetValueOrDefault(id);
    }

    public FilePayloadEntry? FindBySource(string source)
    {
        lock (_gate) return _entries.Values.FirstOrDefault(entry => string.Equals(entry.Source, source, StringComparison.Ordinal));
    }

    public void Upsert(FilePayloadEntry entry)
    {
        lock (_gate)
        {
            _entries[entry.Id] = entry;
            Save();
        }
    }

    public FilePayloadEntry? Remove(string id)
    {
        lock (_gate)
        {
            if (!_entries.Remove(id, out var entry)) return null;
            Save();
            return entry;
        }
    }

    private void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            var temp = _path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(_entries, Options));
            File.Move(temp, _path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Log(ex, "Save file payload database"); }
    }

    private static Dictionary<string, FilePayloadEntry> Load(string path)
    {
        try
        {
            if (!File.Exists(path)) return new(StringComparer.Ordinal);
            var entries = JsonSerializer.Deserialize<Dictionary<string, FilePayloadEntry>>(File.ReadAllText(path), Options);
            return entries is null ? new(StringComparer.Ordinal) : new(entries, StringComparer.Ordinal);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            Log(ex, "Load file payload database");
            return new(StringComparer.Ordinal);
        }
    }
}

internal sealed class FilePayloadEntry
{
    public string Id { get; set; } = "";
    public string Source { get; set; } = "";
    public bool IsContentUri { get; set; }
    public string Name { get; set; } = "";
    public string Extension { get; set; } = "";
    public string MimeType { get; set; } = "";
    public long Length { get; set; }
    public DateTime ModifiedAt { get; set; }

    public FilePayloadDescriptor ToDescriptor(long? length = null) => new()
    {
        Id = Id,
        Name = Name,
        Length = length ?? Length,
        Extension = Extension,
        MimeType = MimeType,
        ModifiedAt = ModifiedAt,
        DisplayPath = IsContentUri ? Source : Source,
    };

    public string MakeETag(long length) => $"\"{length:x}-{(ModifiedAt == default ? 0 : ModifiedAt.Ticks):x}\"";
}
