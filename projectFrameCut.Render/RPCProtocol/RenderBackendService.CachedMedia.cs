using projectFrameCut.Editing;
using projectFrameCut.Render.RenderAPIBase.Project;
using projectFrameCut.Render.Sources;
using projectFrameCut.Shared;

namespace projectFrameCut.Render.RPCProtocol;

public sealed partial class RenderBackendService
{
    private static void ApplyCachedMedia(DraftStructureJSON draft, CachedRenderMedia media, string root)
    {
        foreach (var clip in draft.Clips) clip.FilePath = ApplyCachedSource(clip.FilePath, clip.MetaData, media, root);
        foreach (var track in draft.SoundTracks) track.FilePath = ApplyCachedSource(track.FilePath, track.MetaData, media, root);
    }

    private static string? ApplyCachedSource(string? source, Dictionary<string, object>? metadata, CachedRenderMedia media, string root)
    {
        if (metadata is not null)
        {
            if (metadata.TryGetValue("FilePath", out var oldPath))
                metadata["FilePath"] = Resolve(oldPath?.ToString()) ?? string.Empty;
            if (metadata.TryGetValue("FontPath", out var font))
                metadata["FontPath"] = media.Paths.GetValueOrDefault(font?.ToString() ?? "") ?? string.Empty;
            if (ProjectReference.Read(metadata) is { } reference)
            {
                reference.SnapshotPath = ResolveSnapshot(reference.SnapshotPath);
                metadata[ProjectReference.MetadataKey] = reference;
            }
            if (ProjectReferencePart.Read(metadata) is { } part)
            {
                part.Reference.SnapshotPath = ResolveSnapshot(part.Reference.SnapshotPath);
                metadata[ProjectReferencePart.MetadataKey] = part;
            }
        }
        return Resolve(source);

        string Missing(string value) => Path.Combine(root, ".unavailable-media", ComputeTextHash(value));

        string? Resolve(string? value) => string.IsNullOrWhiteSpace(value) || EmptyVideoSource.IsPath(value) ? value
            : media.Paths.GetValueOrDefault(value) ?? Missing(value);

        string ResolveSnapshot(string path)
        {
            var relative = path.Replace('\\', '/');
            if (media.SnapshotVersion.Length == 0 || !relative.StartsWith("references/", StringComparison.Ordinal)) return Missing(path);
            var snapshotRoot = string.IsNullOrEmpty(media.SnapshotRoot)
                ? ProjectCachePaths.ResolvePath(root, $"cache/references/{media.SnapshotVersion}/references")
                : media.SnapshotRoot;
            var full = Path.GetFullPath(Path.Combine(snapshotRoot, relative["references/".Length..]));
            return ProjectCachePaths.IsUnder(full, snapshotRoot) ? full : Missing(path);
        }
    }
}
