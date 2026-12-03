using projectFrameCut.Render.Contracts;
using projectFrameCut.Render.RenderAPIBase.Project;
using projectFrameCut.Shared;

namespace projectFrameCut.Editing;

internal sealed partial class ProjectStateService
{
    private sealed record RenderMediaSource(string Path, bool RequireProjectPath);
    private Dictionary<string, RenderMediaSource> _renderMedia = new(StringComparer.Ordinal);

    private List<RenderMediaFile> BuildRenderMedia(DraftStructureJSON draft, List<AssetPathEntry> assets, CancellationToken ct)
    {
        var root = _storage!.Root;
        var byId = assets.ToDictionary(a => "$" + a.AssetId, a => ProjectAssetFile.ResolvePath(a.Path, root), StringComparer.Ordinal);
        var registered = byId.Values.ToHashSet(ProjectAssetFile.PathComparer);
        var files = new Dictionary<string, RenderMediaSource>(StringComparer.Ordinal);
        var stamps = new Dictionary<string, (string Id, string ETag)>(ProjectAssetFile.PathComparer);
        var media = new List<RenderMediaFile>();
        var sources = new HashSet<string>(StringComparer.Ordinal);
        var snapshots = new HashSet<string>(ProjectAssetFile.PathComparer);

        foreach (var clip in draft.Clips)
        {
            ct.ThrowIfCancellationRequested();
            if (clip.ClipType == ClipMode.MarkingClip) continue;
            AddSource(clip.FilePath);
            AddSource(clip.MetaData?.GetValueOrDefault("FilePath")?.ToString());
            AddSource(clip.MetaData?.GetValueOrDefault("FontPath")?.ToString());
            AddSnapshot(ProjectReference.Read(clip.MetaData));
            AddSnapshot(ProjectReferencePart.Read(clip.MetaData)?.Reference);
        }
        foreach (var track in draft.SoundTracks)
        {
            ct.ThrowIfCancellationRequested();
            if (draft.IsTrackMuted(track.LayerIndex)) continue;
            AddSource(track.FilePath);
            AddSource(track.MetaData?.GetValueOrDefault("FilePath")?.ToString());
            AddSnapshot(ProjectReferencePart.Read(track.MetaData)?.Reference);
        }

        _renderMedia = files;
        return media;

        void AddSource(string? source)
        {
            if (string.IsNullOrWhiteSpace(source) || source[0] == '#' || !sources.Add(source)) return;
            var path = source[0] == '$' ? byId.GetValueOrDefault(source) : ProjectAssetFile.ResolvePath(source, root);
            if (path is null || !Path.IsPathFullyQualified(path)) return;
            if (registered.TryGetValue(path, out var assetPath)) AddFile(assetPath, source, "", requireProjectPath: false);
            else if (IsProjectMediaPath(path, root) && (AssetItem.GetAssetType(path) != AssetType.Other ||
                     Path.GetExtension(path).ToLowerInvariant() is ".m4a" or ".webp" or ".heic" or ".tif" or ".tiff"))
                AddFile(path, source, "", requireProjectPath: true);
        }

        void AddSnapshot(ProjectReference? reference)
        {
            if (reference is not { SnapshotPath.Length: > 0 }) return;
            var directory = ProjectAssetFile.ResolvePath(reference.SnapshotPath.Replace('\\', '/'), root);
            var references = Path.Combine(root, "references");
            if (ProjectAssetFile.PathComparer.Equals(directory, references) || !ProjectCachePaths.IsUnder(directory, references) ||
                !Directory.Exists(directory) || !IsProjectMediaPath(directory, root) || !snapshots.Add(directory)) return;

            foreach (var name in new[] { "project.pjfc", "timeline.json" })
                AddSnapshotFile(Path.Combine(directory, name));
            foreach (var name in new[] { "asset", "references" })
            {
                var folder = Path.Combine(directory, name);
                if (!Directory.Exists(folder) || !IsProjectMediaPath(folder, root)) continue;
                foreach (var path in Directory.EnumerateFiles(folder, "*", new EnumerationOptions
                {
                    RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint
                }))
                    AddSnapshotFile(path);
            }
        }

        void AddSnapshotFile(string path) => AddFile(path, "", Path.GetRelativePath(root, path).Replace('\\', '/'), requireProjectPath: true);

        void AddFile(string path, string source, string relativePath, bool requireProjectPath)
        {
            ct.ThrowIfCancellationRequested();
            if (!stamps.TryGetValue(path, out var stamp))
            {
                if (!File.Exists(path) || requireProjectPath && !IsProjectMediaPath(path, root)) return;
                try
                {
                    using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    stamp = (AssetLibraryService.FileKey(path), AssetLibraryService.FileETag(path, file.Length, File.GetLastWriteTimeUtc(file.SafeFileHandle)));
                }
                catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return; }
                stamps.Add(path, stamp);
                files.Add(stamp.Id, new(path, requireProjectPath));
            }
            media.Add(new() { Id = stamp.Id, ETag = stamp.ETag, Source = source, ProjectRelativePath = relativePath });
        }
    }

    private Task<AssetLibraryResponse> ReadRenderMediaAsync(AssetLibraryRequest request, CancellationToken ct)
    {
        if (request.Operation is not (AssetLibraryOperation.FileInfo or AssetLibraryOperation.ReadFile) || request.Thumbnail)
            throw new ArgumentException("Only render media reads are supported.");
        if (!_renderMedia.TryGetValue(request.AssetId, out var file) ||
            file.RequireProjectPath && !IsProjectMediaPath(file.Path, _storage!.Root))
            throw AssetLibraryService.MissingAsset(request.AssetId);
        return AssetLibraryService.ReadAssetAsync(new AssetItem { Path = file.Path }, request, root: null, ct);
    }

    private static bool IsProjectMediaPath(string path, string root)
    {
        if (!ProjectCachePaths.IsUnder(path, root)) return false;
        try
        {
            for (string? current = path; current is not null && !ProjectAssetFile.PathComparer.Equals(current, root); current = Path.GetDirectoryName(current))
                if (File.GetAttributes(current).HasFlag(FileAttributes.ReparsePoint)) return false;
            return true;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or UnauthorizedAccessException) { return false; }
    }
}
