using projectFrameCut.Render.RenderAPIBase.ClipAndTrack;
using projectFrameCut.Render.RenderAPIBase.Project;
using projectFrameCut.Shared;
using System.Text.Json.Serialization;

namespace projectFrameCut.Editing;

public sealed class ProjectAssetFile
{
    internal static readonly StringComparer PathComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    public required string Name { get; init; }
    public required string Path { get; init; }
    [JsonObjectCreationHandling(JsonObjectCreationHandling.Populate)] public HashSet<string> AssetIds { get; } = new(StringComparer.Ordinal);
    [JsonObjectCreationHandling(JsonObjectCreationHandling.Populate)] public HashSet<ClipMode> ClipTypes { get; } = [];
    [JsonInclude] public int ReferenceCount { get; private set; }
    [JsonInclude] public bool IsMissing { get; private init; }

    public static string ResolvePath(string path, string projectRoot)
    {
        if (string.IsNullOrWhiteSpace(path) || path.StartsWith('#') || path.StartsWith('$')) return path;
        try { return System.IO.Path.GetFullPath(System.IO.Path.Combine(projectRoot, path)); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or System.IO.PathTooLongException) { return path; }
    }

    public bool Matches(string? source, string projectRoot)
        => !string.IsNullOrWhiteSpace(source) && (source.StartsWith('$')
            ? AssetIds.Contains(source[1..])
            : PathComparer.Equals(Path, ResolvePath(source, projectRoot)));

    private static string? GetSource(string? path, Dictionary<string, object>? data)
        => path ?? data?.GetValueOrDefault("FilePath")?.ToString();

    public static HashSet<string> ReferencedAssetIds(DraftStructureJSON draft)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var clip in draft.Clips)
        {
            Add(clip.FilePath);
            Add(GetSource(null, clip.MetaData));
        }
        foreach (var track in draft.SoundTracks)
        {
            Add(track.FilePath);
            Add(GetSource(null, track.MetaData));
        }
        return ids;

        void Add(string? path)
        {
            if (path is { Length: > 1 } && path[0] == '$') ids.Add(path[1..]);
        }
    }

    public static List<ProjectAssetFile> Collect(DraftStructureJSON draft, IEnumerable<AssetItem> assets, string projectRoot, IReadOnlyDictionary<string, AssetItem>? globalAssets = null)
    {
        var local = assets.Where(a => !string.IsNullOrWhiteSpace(a.AssetId)).ToDictionary(a => a.AssetId!, StringComparer.Ordinal);
        var files = new Dictionary<string, ProjectAssetFile>(PathComparer);

        void Add(string? path, string name, string? assetId, ClipMode type, bool reference)
        {
            if (string.IsNullOrWhiteSpace(path) || path.StartsWith('#')) return;
            if (path.StartsWith('$'))
            {
                assetId = path[1..];
                if ((local.TryGetValue(assetId, out var asset) || globalAssets?.TryGetValue(assetId, out asset) == true)
                    && !string.IsNullOrWhiteSpace(asset.Path))
                {
                    path = asset.Path;
                    name = asset.Name;
                }
            }
            if (path.StartsWith('#')) return;
            path = ResolvePath(path, projectRoot);
            if (!files.TryGetValue(path, out var file))
                files[path] = file = new ProjectAssetFile { Path = path, Name = name, IsMissing = path.StartsWith('$') || !File.Exists(path) };
            if (!string.IsNullOrWhiteSpace(assetId)) file.AssetIds.Add(assetId);
            file.ClipTypes.Add(type);
            if (reference) file.ReferenceCount++;
        }

        foreach (var asset in assets)
            Add(string.IsNullOrWhiteSpace(asset.Path) && !string.IsNullOrWhiteSpace(asset.AssetId) ? $"${asset.AssetId}" : asset.Path,
                asset.Name, asset.AssetId, asset.GetClipMode(), false);
        foreach (var clip in draft.Clips ?? [])
            if (clip.ClipType != ClipMode.ProjectReferenceClip && ProjectReferencePart.Read(clip.MetaData) is null)
                Add(GetSource(clip.FilePath, clip.MetaData), clip.Name, null, clip.ClipType, true);
        foreach (var track in draft.SoundTracks ?? [])
            if (ProjectReferencePart.Read(track.MetaData) is null)
                Add(GetSource(track.FilePath, track.MetaData), track.Name, null, ClipMode.AudioClip, true);
        return files.Values.OrderByDescending(f => f.IsMissing)
            .ThenByDescending(f => f.IsMissing && f.ReferenceCount > 0).ThenBy(f => f.Name).ToList();
    }

    public void Remap(DraftStructureJSON draft, List<AssetItem> assets, AssetItem replacement, string projectRoot, IReadOnlyDictionary<string, AssetItem>? globalAssets = null)
    {
        foreach (string id in AssetIds)
        {
            int index = assets.FindIndex(a => a.AssetId == id);
            var original = index >= 0 ? assets[index] : globalAssets?.GetValueOrDefault(id);
            var updated = (original ?? replacement) with
            {
                AssetId = id, Path = replacement.Path, IsReference = true, SourceHash = null, RemoteSource = null,
                FilePayloadId = replacement.FilePayloadId, ThumbnailPath = replacement.ThumbnailPath, Duration = replacement.Duration,
                SecondPerFrame = replacement.SecondPerFrame, Width = replacement.Width, Height = replacement.Height
            };
            if (index >= 0) assets[index] = updated;
            else assets.Add(updated);
        }
        for (int i = 0; i < assets.Count; i++)
            if (Matches(assets[i].Path, projectRoot) && !AssetIds.Contains(assets[i].AssetId ?? string.Empty))
                assets[i] = assets[i] with { Path = replacement.Path, IsReference = true, SourceHash = null,
                    RemoteSource = null, FilePayloadId = replacement.FilePayloadId, ThumbnailPath = replacement.ThumbnailPath };
        foreach (var clip in draft.Clips ?? [])
            if (clip.ClipType != ClipMode.ProjectReferenceClip && ProjectReferencePart.Read(clip.MetaData) is null && Matches(GetSource(clip.FilePath, clip.MetaData), projectRoot))
            {
                clip.FilePath = GetSource(clip.FilePath, clip.MetaData)?.StartsWith('$') == true ? GetSource(clip.FilePath, clip.MetaData) : replacement.Path;
                if (clip.MetaData?.ContainsKey("FilePath") == true) clip.MetaData["FilePath"] = clip.FilePath!;
                ResetSourceState(clip.MetaData);
            }
        foreach (var track in draft.SoundTracks ?? [])
            if (ProjectReferencePart.Read(track.MetaData) is null && Matches(GetSource(track.FilePath, track.MetaData), projectRoot))
            {
                track.FilePath = GetSource(track.FilePath, track.MetaData)?.StartsWith('$') == true ? GetSource(track.FilePath, track.MetaData) : replacement.Path;
                if (track.MetaData?.ContainsKey("FilePath") == true) track.MetaData["FilePath"] = track.FilePath!;
                ResetSourceState(track.MetaData);
            }
    }

    public static void ResetSourceState(Dictionary<string, object>? data)
    {
        if (data is null) return;
        if (!data.ContainsKey(ClipInitializationMetadata.FailedEffectsKey) && !data.ContainsKey(ClipInitializationMetadata.FailedEffectProvidersKey)
            && data.GetValueOrDefault(ClipInitializationMetadata.StageKey)?.ToString() is "SourceNotFound" or "SourceReading" or "SourceNotMatch" or "Source or ResolveEffect")
            ClipInitializationMetadata.Clear(data);
        data.Remove("AudioProbeSource");
        data.Remove("AudioProbeHasStream");
    }
}
