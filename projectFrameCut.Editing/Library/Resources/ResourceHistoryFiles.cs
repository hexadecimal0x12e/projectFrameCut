using projectFrameCut.Shared;

namespace projectFrameCut.Editing;

internal static class ResourceHistoryFiles
{
    private const string FilesDirectoryName = "files";

    internal static string FilesRoot(string historyRoot) => Path.Combine(historyRoot, FilesDirectoryName);

    internal static string BuildArchiveRelativePath(DateTime savedAtLocal, Guid versionId, string liveName)
        => ProjectHistoryResourceFiles.BuildArchiveRelativePath(savedAtLocal, versionId, liveName);

    internal static ResourceVersionRecord RegisterLiveDirectory(ResourceHistoryIndexDatabase db,
        Guid resourceId, string kind, string contentHash, string liveRelPath, DateTime savedAtUtc, DateTime savedAtLocal,
        Guid? versionIdOverride = null)
    {
        var vid = versionIdOverride is { } id && id != Guid.Empty ? id : Guid.CreateVersion7(new DateTimeOffset(savedAtUtc, TimeSpan.Zero));
        var normalizedLive = liveRelPath.Replace('\\', '/');
        var record = new ResourceVersionRecord
        {
            VersionId = vid,
            ResourceId = resourceId,
            Kind = kind,
            ContentHash = contentHash,
            EntryKind = ResourceVersionRecord.EntryResourceDir,
            LiveRelPath = normalizedLive,
            ArchiveRelPath = BuildArchiveRelativePath(savedAtLocal, vid, Path.GetFileName(normalizedLive)),
            LocationState = ResourceVersionRecord.StateLive,
            RefCount = 1,
            CreatedAtUtc = savedAtUtc
        };
        db.RegisterResourceVersion(record);
        return record;
    }

    internal static ResourceVersionRecord RegisterLivePreview(ResourceHistoryIndexDatabase db,
        Guid resourceId, string kind, string contentHash, string livePreviewRelPath, DateTime savedAtUtc, DateTime savedAtLocal,
        Guid? versionIdOverride = null)
    {
        var vid = versionIdOverride is { } id && id != Guid.Empty ? id : Guid.CreateVersion7(new DateTimeOffset(savedAtUtc, TimeSpan.Zero));
        var normalizedLive = livePreviewRelPath.Replace('\\', '/');
        var record = new ResourceVersionRecord
        {
            VersionId = vid,
            ResourceId = resourceId,
            Kind = kind,
            ContentHash = contentHash,
            EntryKind = ResourceVersionRecord.EntryPreviewFile,
            LiveRelPath = normalizedLive,
            ArchiveRelPath = BuildArchiveRelativePath(savedAtLocal, vid, "preview.png"),
            LocationState = ResourceVersionRecord.StateLive,
            RefCount = 1,
            CreatedAtUtc = savedAtUtc
        };
        db.RegisterResourceVersion(record);
        return record;
    }

    internal static ResourceVersionRecord ArchiveExistingDirectory(string resourcesRoot, string historyRoot,
        ResourceHistoryIndexDatabase db, Guid resourceId, string kind, string contentHash, string liveRelPath,
        DateTime savedAtUtc, DateTime savedAtLocal, Guid existingVersionId = default)
    {
        var normalizedLive = liveRelPath.Replace('\\', '/');
        var existing = existingVersionId != Guid.Empty ? db.GetResourceVersion(existingVersionId) : null;
        var vid = existing?.VersionId ?? (existingVersionId != Guid.Empty ? existingVersionId : Guid.CreateVersion7(new DateTimeOffset(savedAtUtc, TimeSpan.Zero)));
        var archiveRel = existing?.ArchiveRelPath ?? BuildArchiveRelativePath(savedAtLocal, vid, Path.GetFileName(normalizedLive));

        var liveAbs = ResolveUnder(resourcesRoot, normalizedLive);
        var archiveAbs = ResolveUnder(historyRoot, archiveRel);

        if (Directory.Exists(liveAbs))
            ProjectHistoryResourceFiles.MoveDirectoryCrossVolumeSafe(liveAbs, archiveAbs);

        var record = existing ?? new ResourceVersionRecord
        {
            VersionId = vid,
            ResourceId = resourceId,
            Kind = kind,
            ContentHash = contentHash,
            EntryKind = ResourceVersionRecord.EntryResourceDir,
            LiveRelPath = normalizedLive,
            ArchiveRelPath = archiveRel,
            CreatedAtUtc = savedAtUtc
        };
        record.ArchiveRelPath = archiveRel;
        record.LiveRelPath = normalizedLive;
        record.LocationState = ResourceVersionRecord.StateArchived;
        db.RegisterResourceVersion(record);
        return record;
    }

    internal static ResourceVersionRecord ArchiveExistingPreview(string resourcesRoot, string historyRoot,
        ResourceHistoryIndexDatabase db, Guid resourceId, string kind, string contentHash, string livePreviewRelPath,
        DateTime savedAtUtc, DateTime savedAtLocal, Guid existingVersionId = default)
    {
        var normalizedLive = livePreviewRelPath.Replace('\\', '/');
        var existing = existingVersionId != Guid.Empty ? db.GetResourceVersion(existingVersionId) : null;
        var vid = existing?.VersionId ?? (existingVersionId != Guid.Empty ? existingVersionId : Guid.CreateVersion7(new DateTimeOffset(savedAtUtc, TimeSpan.Zero)));
        var archiveRel = existing?.ArchiveRelPath ?? BuildArchiveRelativePath(savedAtLocal, vid, "preview.png");

        var liveAbs = ResolveUnder(resourcesRoot, normalizedLive);
        var archiveAbs = ResolveUnder(historyRoot, archiveRel);

        if (File.Exists(liveAbs))
            ProjectHistoryResourceFiles.MoveFileCrossVolumeSafe(liveAbs, archiveAbs);

        var record = existing ?? new ResourceVersionRecord
        {
            VersionId = vid,
            ResourceId = resourceId,
            Kind = kind,
            ContentHash = contentHash,
            EntryKind = ResourceVersionRecord.EntryPreviewFile,
            LiveRelPath = normalizedLive,
            ArchiveRelPath = archiveRel,
            CreatedAtUtc = savedAtUtc
        };
        record.ArchiveRelPath = archiveRel;
        record.LiveRelPath = normalizedLive;
        record.LocationState = ResourceVersionRecord.StateArchived;
        db.RegisterResourceVersion(record);
        return record;
    }

    internal static void SwitchResourceStateTo(string resourcesRoot, string historyRoot, ResourceHistoryIndexDatabase db,
        IReadOnlyCollection<ResourceHistoryEntry> targetResources)
    {
        var targetDirVersions = new HashSet<Guid>(targetResources.Where(r => !r.External && r.VersionId != Guid.Empty).Select(r => r.VersionId));
        var targetPreviewVersions = new HashSet<Guid>(targetResources.Where(r => r.HasPreview && r.PreviewVersionId != Guid.Empty).Select(r => r.PreviewVersionId));
        var targetAll = new HashSet<Guid>(targetDirVersions);
        targetAll.UnionWith(targetPreviewVersions);

        var currentlyLive = db.GetLiveResourceVersions();
        var moved = new List<(ResourceVersionRecord Record, string From, string To, bool IsDirectory, string PrevState)>();

        try
        {
            foreach (var rec in currentlyLive
                .Where(r => r.EntryKind == ResourceVersionRecord.EntryPreviewFile && !targetAll.Contains(r.VersionId)))
            {
                var liveAbs = ResolveUnder(resourcesRoot, rec.LiveRelPath);
                var archAbs = ResolveUnder(historyRoot, rec.ArchiveRelPath);
                if (File.Exists(liveAbs))
                {
                    ProjectHistoryResourceFiles.MoveFileCrossVolumeSafe(liveAbs, archAbs);
                    moved.Add((rec, liveAbs, archAbs, false, rec.LocationState));
                }
                db.UpdateResourceVersionLocation(rec.VersionId, ResourceVersionRecord.StateArchived);
            }

            foreach (var rec in currentlyLive
                .Where(r => r.EntryKind == ResourceVersionRecord.EntryResourceDir && !targetAll.Contains(r.VersionId)))
            {
                var liveAbs = ResolveUnder(resourcesRoot, rec.LiveRelPath);
                var archAbs = ResolveUnder(historyRoot, rec.ArchiveRelPath);
                if (Directory.Exists(liveAbs))
                {
                    ProjectHistoryResourceFiles.MoveDirectoryCrossVolumeSafe(liveAbs, archAbs);
                    moved.Add((rec, liveAbs, archAbs, true, rec.LocationState));
                }
                db.UpdateResourceVersionLocation(rec.VersionId, ResourceVersionRecord.StateArchived);
            }

            foreach (var vid in targetDirVersions)
            {
                var rec = db.GetResourceVersion(vid);
                if (rec is null || rec.LocationState == ResourceVersionRecord.StateLive) continue;
                var archAbs = ResolveUnder(historyRoot, rec.ArchiveRelPath);
                var liveAbs = ResolveUnder(resourcesRoot, rec.LiveRelPath);
                if (Directory.Exists(archAbs))
                {
                    if (Directory.Exists(liveAbs))
                        throw new IOException($"Cannot restore resource version {vid}: destination '{rec.LiveRelPath}' already exists.");
                    ProjectHistoryResourceFiles.MoveDirectoryCrossVolumeSafe(archAbs, liveAbs);
                    moved.Add((rec, archAbs, liveAbs, true, rec.LocationState));
                }
                db.UpdateResourceVersionLocation(rec.VersionId, ResourceVersionRecord.StateLive);
            }

            foreach (var vid in targetPreviewVersions)
            {
                var rec = db.GetResourceVersion(vid);
                if (rec is null || rec.LocationState == ResourceVersionRecord.StateLive) continue;
                var archAbs = ResolveUnder(historyRoot, rec.ArchiveRelPath);
                var liveAbs = ResolveUnder(resourcesRoot, rec.LiveRelPath);
                if (File.Exists(archAbs))
                {
                    ProjectHistoryResourceFiles.MoveFileCrossVolumeSafe(archAbs, liveAbs);
                    moved.Add((rec, archAbs, liveAbs, false, rec.LocationState));
                }
                db.UpdateResourceVersionLocation(rec.VersionId, ResourceVersionRecord.StateLive);
            }
        }
        catch
        {
            for (int i = moved.Count - 1; i >= 0; i--)
            {
                var (rec, from, to, isDir, prevState) = moved[i];
                try
                {
                    if (isDir && Directory.Exists(to)) ProjectHistoryResourceFiles.MoveDirectoryCrossVolumeSafe(to, from);
                    else if (!isDir && File.Exists(to)) ProjectHistoryResourceFiles.MoveFileCrossVolumeSafe(to, from);
                    db.UpdateResourceVersionLocation(rec.VersionId, prevState);
                }
                catch (Exception ex)
                {
                    Logger.Log(ex, $"Rollback resource history file move for {rec.VersionId}");
                }
            }
            throw;
        }
    }

    internal static int CollectGarbage(string historyRoot, ResourceHistoryIndexDatabase db)
    {
        int removed = 0;
        foreach (var rec in db.GetUnreferencedArchivedResourceVersions())
        {
            try
            {
                var archAbs = ResolveUnder(historyRoot, rec.ArchiveRelPath);
                if (rec.EntryKind == ResourceVersionRecord.EntryResourceDir)
                {
                    if (Directory.Exists(archAbs)) Directory.Delete(archAbs, recursive: true);
                }
                else
                {
                    if (File.Exists(archAbs)) File.Delete(archAbs);
                }
                PruneEmptyParents(Path.GetDirectoryName(archAbs), FilesRoot(historyRoot));
                db.DeleteResourceVersion(rec.VersionId);
                removed++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Logger.Log(ex, $"GC archived resource history version {rec.VersionId}");
            }
        }
        return removed;
    }

    private static string ResolveUnder(string root, string relativePath)
    {
        var baseDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)) + Path.DirectorySeparatorChar;
        var full = Path.GetFullPath(Path.Combine(baseDir, relativePath.Replace('/', Path.DirectorySeparatorChar)));
        if (!full.StartsWith(baseDir, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            throw new InvalidDataException($"Resource history path escapes root: {relativePath}");
        return full;
    }

    private static void PruneEmptyParents(string? directory, string stopAt)
    {
        var stop = Path.TrimEndingDirectorySeparator(Path.GetFullPath(stopAt));
        while (!string.IsNullOrEmpty(directory))
        {
            var current = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
            if (string.Equals(current, stop, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                break;
            if (!Directory.Exists(current) || Directory.EnumerateFileSystemEntries(current).Any())
                break;
            Directory.Delete(current);
            directory = Path.GetDirectoryName(current);
        }
    }
}
