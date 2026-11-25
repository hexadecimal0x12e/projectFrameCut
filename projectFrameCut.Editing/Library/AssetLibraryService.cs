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
    private readonly SemaphoreSlim _gate = new(1, 1);

    internal string? UserDataRoot { get; } = string.IsNullOrWhiteSpace(userDataRoot)
        ? null : Path.TrimEndingDirectorySeparator(Path.GetFullPath(userDataRoot));

    internal string? GlobalRoot => UserDataRoot is null ? null : Path.Combine(UserDataRoot, "My Assets");
    internal string? GlobalDatabasePath => GlobalRoot is null ? null : Path.Combine(GlobalRoot, ".database", "database.json");

    internal string ReadGlobalJson()
    {
        var path = GlobalDatabasePath;
        if (path is null || !File.Exists(path)) return "{}";
        try { return File.ReadAllText(path); }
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

        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var assets = ReadGlobalAssets().ToDictionary(a => a.AssetId ?? Guid.NewGuid().ToString());
            assets[assetId] = asset;
            WriteDatabase(assets);
        }
        finally { _gate.Release(); }
        return asset;
    }

    internal async Task DeleteGlobalAsync(DeleteGlobalAssetRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.AssetId)) return;
        AssetItem? removed = null;
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var assets = ReadGlobalAssets().ToDictionary(a => a.AssetId ?? Guid.NewGuid().ToString());
            if (assets.Remove(request.AssetId, out removed)) WriteDatabase(assets);
        }
        finally { _gate.Release(); }

        if (!request.DeleteFile || removed?.Path is not { } path) return;
        try
        {
            if (GlobalRoot is { } root && IsInside(root, path) && File.Exists(path)) File.Delete(path);
        }
        catch (Exception ex) { Logger.Log(ex, $"Delete global asset file {path}"); }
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
