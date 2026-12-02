using System.Text.Json;
using projectFrameCut.Render.RenderAPIBase.Project;
using projectFrameCut.Shared;

namespace projectFrameCut.Editing;

/// <summary>
/// Holds the global asset library on the editing server. Project assets stay in the project timeline state.
/// </summary>
internal sealed class AssetLibraryService(string? userDataRoot)
{
    private static readonly JsonSerializerOptions Options = ProjectPersistenceService.Options;

    internal string? UserDataRoot { get; } = string.IsNullOrWhiteSpace(userDataRoot)
        ? null : Path.TrimEndingDirectorySeparator(Path.GetFullPath(userDataRoot));

    internal string? GlobalRoot => UserDataRoot is null ? null : Path.Combine(UserDataRoot, "My Assets");
    internal string? GlobalDatabasePath => GlobalRoot is null ? null : Path.Combine(GlobalRoot, ".database", "database.json");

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
            return ProjectPersistenceService.Decode<Dictionary<string, AssetItem>>(ReadGlobalJson()).Values.ToList();
        }
        catch (Exception ex)
        {
            Logger.Log(ex, "Decode global asset library");
            return [];
        }
    }

    internal async Task<AssetItem> ImportGlobalAsync(ImportGlobalAssetRequest request)
    {
        var root = GlobalRoot ?? throw new InvalidOperationException("The editing server does not have a global asset library root.");
        Directory.CreateDirectory(root);

        var extension = Path.GetExtension(request.SourcePath);
        if (string.IsNullOrWhiteSpace(extension)) extension = Path.GetExtension(request.Name);
        var assetId = Guid.NewGuid().ToString();
        var targetPath = Path.Combine(root, assetId + extension);

        if (!string.IsNullOrWhiteSpace(request.SourcePath) && File.Exists(request.SourcePath))
            File.Copy(request.SourcePath, targetPath, overwrite: true);
        else if (request.Content.Length > 0)
            await File.WriteAllBytesAsync(targetPath, request.Content).ConfigureAwait(false);
        else
            throw new ArgumentException("The asset content is empty.");

        var type = ResolveAssetType(request.AssetType, targetPath);
        var name = string.IsNullOrWhiteSpace(request.Name) ? Path.GetFileNameWithoutExtension(targetPath) : request.Name;
        var asset = new AssetItem
        {
            AssetId = assetId,
            Name = name,
            AssetType = type,
            CreatedAt = DateTime.Now,
            Path = targetPath,
            ThumbnailPath = type == AssetType.Image ? targetPath : null,
            Duration = 0,
            SecondPerFrame = -1,
            ClipType = type switch
            {
                AssetType.Subtitle => ClipMode.SubtitleClip,
                AssetType.VectorComposition => ClipMode.VectorComponentClip,
                _ => ClipMode.VideoClip
            }
        };

        try
        {
            await using var writeLock = await LockDatabaseAsync().ConfigureAwait(false);
            var assets = ReadGlobalAssets().ToDictionary(a => a.AssetId ?? Guid.NewGuid().ToString());
            assets[assetId] = asset;
            WriteDatabase(assets);
        }
        catch
        {
            DeleteFile(targetPath);
            throw;
        }
        return asset;
    }

    internal async Task DeleteGlobalAsync(DeleteGlobalAssetRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.AssetId)) return;
        await using var writeLock = await LockDatabaseAsync().ConfigureAwait(false);
        var assets = ReadGlobalAssets().ToDictionary(a => a.AssetId ?? Guid.NewGuid().ToString());
        if (assets.Remove(request.AssetId, out var removed)) WriteDatabase(assets);

        if (!request.DeleteFile || removed?.Path is not { } path) return;
        try
        {
            if (GlobalRoot is { } root && IsInside(root, path) && File.Exists(path)) File.Delete(path);
        }
        catch (Exception ex) { Logger.Log(ex, $"Delete global asset file {path}"); }
    }

    internal async Task<int> InstallPackagedAssetsAsync(IEnumerable<(string Id, AssetItem Asset, string Source)> items, CancellationToken ct)
    {
        var entries = items.ToArray();
        if (entries.Length == 0) return 0;
        string root = GlobalRoot ?? throw new InvalidOperationException("The editing server does not have a global asset library root.");
        Directory.CreateDirectory(root);
        await using var writeLock = await LockDatabaseAsync(ct).ConfigureAwait(false);
        var assets = ReadGlobalAssets().ToDictionary(a => a.AssetId ?? Guid.NewGuid().ToString());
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
                    AssetId = id, Path = path, CreatedAt = item.CreatedAt == default ? DateTime.Now : item.CreatedAt,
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
        File.WriteAllText(temp, JsonSerializer.Serialize(assets, Options));
        File.Move(temp, path, overwrite: true);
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
