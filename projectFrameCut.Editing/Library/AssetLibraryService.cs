using System.Text.Json;
using projectFrameCut.Render.Contracts;
using projectFrameCut.Render.RenderAPIBase.Project;
using projectFrameCut.Shared;

namespace projectFrameCut.Editing;

/// <summary>
/// Holds the global asset library on the editing server. Project assets stay in the project timeline state.
/// </summary>
internal sealed partial class AssetLibraryService(string? userDataRoot, IAssetMediaRuntime? media = null,
    string? databasePath = null, FilePayloadProviderRegistry? filePayloads = null)
{
    private static readonly JsonSerializerOptions Options = ProjectPersistenceService.Options;

    internal FilePayloadProviderRegistry? FilePayloads => filePayloads;
    internal bool HasFilePayloadProvider => filePayloads?.HasProvider == true;

    internal string? UserDataRoot { get; } = string.IsNullOrWhiteSpace(userDataRoot)
        ? null : ProjectOpenLock.Canonicalize(userDataRoot);

    internal string? GlobalRoot => databasePath is not null
        ? Path.GetDirectoryName(Path.GetDirectoryName(Path.GetFullPath(databasePath)))
        : UserDataRoot is null ? null : Path.Combine(UserDataRoot, "My Assets");
    internal string? GlobalDatabasePath => databasePath ?? (GlobalRoot is null ? null : Path.Combine(GlobalRoot, ".database", "database.json"));

    internal string ReadGlobalJson()
    {
        var path = GlobalDatabasePath;
        if (path is null || !File.Exists(path)) return "{}";
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }
        catch (Exception ex)
        {
            Logger.Log(ex, "Read global asset library");
            return "{}";
        }
    }

    internal List<AssetItem> ReadGlobalAssets()
    {
        try
        {
            return ReadDatabase().Values.ToList();
        }
        catch (Exception ex)
        {
            Logger.Log(ex, "Decode global asset library");
            return [];
        }
    }

    private Dictionary<string, AssetItem> ReadDatabase()
    {
        if (GlobalDatabasePath is not { } path || !File.Exists(path)) return new(StringComparer.Ordinal);
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var items = JsonSerializer.Deserialize<Dictionary<string, AssetItem>>(stream, Options)
            ?? throw new InvalidDataException("Invalid asset database.");
        foreach (var (id, asset) in items)
        {
            asset.AssetId = id;
            if (string.IsNullOrWhiteSpace(asset.Path) && !string.IsNullOrWhiteSpace(asset.FilePayloadId))
                asset.Path = FilePayloadReference.CreatePath(asset.FilePayloadId!);
            if (GlobalRoot is not { } root) continue;
            if (asset.Path is { Length: > 0 } file) asset.Path = ProjectAssetFile.ResolvePath(file, root);
            if (asset.ThumbnailPath is { Length: > 0 } thumbnail) asset.ThumbnailPath = ProjectAssetFile.ResolvePath(thumbnail, root);
        }
        return items;
    }

    internal async Task<AssetItem> ImportGlobalAsync(ImportGlobalAssetRequest request, CancellationToken ct)
    {
        var import = new AssetLibraryRequest
        {
            Operation = AssetLibraryOperation.Import, Name = request.Name, SourcePath = request.SourcePath,
            AssetType = ResolveAssetType(request.AssetType, request.SourcePath), Copy = true
        };
        string? staged = null;
        try
        {
            if (request.Content.Length > 0 && !File.Exists(import.SourcePath))
            {
                var root = RequireGlobalRoot();
                Directory.CreateDirectory(root);
                staged = Path.Combine(root, Guid.NewGuid().ToString("N") + SafeExtension(request.Name));
                await File.WriteAllBytesAsync(staged, request.Content, ct).ConfigureAwait(false);
                import.SourcePath = staged;
            }
            return ProjectPersistenceService.Decode<AssetItem>((await ManageGlobalAsync(import, ct, null).ConfigureAwait(false)).Json);
        }
        finally { if (staged is not null) DeleteFile(staged); }
    }

    internal Task<AssetLibraryResponse> DeleteGlobalAsync(DeleteGlobalAssetRequest request, CancellationToken ct)
        => ManageGlobalAsync(new()
        {
            Operation = AssetLibraryOperation.Remove, AssetId = request.AssetId, DeleteFile = request.DeleteFile
        }, ct, null);

    internal async Task<int> InstallPackagedAssetsAsync(IEnumerable<(string Id, AssetItem Asset, string Source)> items, CancellationToken ct)
    {
        var entries = items.ToArray();
        if (entries.Length == 0) return 0;
        string root = GlobalRoot ?? throw new InvalidOperationException("The editing server does not have a global asset library root.");
        Directory.CreateDirectory(root);
        await using var writeLock = await LockDatabaseAsync(ct).ConfigureAwait(false);
        var assets = ReadDatabase();
        var installed = new List<(string Path, string? Backup)>();
        try
        {
            foreach (var (id, item, source) in entries)
            {
                ct.ThrowIfCancellationRequested();
                string extension = Path.GetExtension(source);
                string path = Path.Combine(root, id + (extension.Length == 0 ? ".bin" : extension));
                if (!IsInside(root, path) || Path.GetFileName(path) != id + (extension.Length == 0 ? ".bin" : extension))
                    throw new InvalidDataException("Invalid packaged asset ID.");
                string temp = Path.Combine(root, Guid.NewGuid().ToString("N") + ".tmp");
                string? backup = File.Exists(path) ? temp + ".bak" : null;
                try
                {
                    File.Copy(source, temp);
                    if (backup is null) File.Move(temp, path);
                    else File.Replace(temp, path, backup);
                    installed.Add((path, backup));
                }
                finally { DeleteFile(temp); }
                assets[id] = item with
                {
                    AssetId = id, Path = path, IsReference = false, RemoteSource = null, FilePayloadId = null,
                    ThumbnailPath = item.AssetType == AssetType.Image ? path : null,
                    CreatedAt = item.CreatedAt == default ? DateTime.Now : item.CreatedAt,
                    Name = string.IsNullOrWhiteSpace(item.Name) ? $"TemplateAsset-{id[..Math.Min(id.Length, 8)]}" : item.Name
                };
            }
            WriteDatabase(assets);
        }
        catch
        {
            foreach (var (path, backup) in installed.AsEnumerable().Reverse())
            {
                try
                {
                    if (backup is null) File.Delete(path);
                    else File.Move(backup, path, overwrite: true);
                }
                catch (Exception ex) { Logger.Log(ex, $"Restore packaged asset {path}"); }
            }
            throw;
        }
        foreach (var (_, backup) in installed)
            if (backup is not null) DeleteFile(backup);
        return entries.Length;
    }

    private async Task<FileStream> LockDatabaseAsync(CancellationToken ct = default)
    {
        string path = GlobalDatabasePath ?? throw new InvalidOperationException("The editing server does not have a global asset library root.");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        for (int i = 0; ; i++)
        {
            ct.ThrowIfCancellationRequested();
            try { return new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException ex) when (i < 100 && (ex.HResult & 0xffff) is 11 or 32 or 33)
            {
                await Task.Delay(50, ct).ConfigureAwait(false);
            }
        }
    }

    private static void DeleteFile(string path)
    {
        try { File.Delete(path); }
        catch (Exception ex) { Logger.Log(ex, $"Delete asset library file {path}"); }
    }

    private void WriteDatabase(Dictionary<string, AssetItem> assets)
    {
        var path = GlobalDatabasePath ?? throw new InvalidOperationException("The editing server does not have a global asset library root.");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + ".tmp";
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(assets, Options));
            File.Move(temp, path, overwrite: true);
        }
        finally { if (File.Exists(temp)) DeleteFile(temp); }
    }

    private static AssetType ResolveAssetType(string requested, string path)
    {
        if (Enum.TryParse<AssetType>(requested, ignoreCase: true, out var parsed) && parsed != AssetType.Other)
            return parsed;
        return AssetItem.GetAssetType(path);
    }

    private static bool IsInside(string root, string path)
    {
        var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)) + Path.DirectorySeparatorChar;
        var fullPath = Path.GetFullPath(path);
        return fullPath.StartsWith(fullRoot, OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    }
}
