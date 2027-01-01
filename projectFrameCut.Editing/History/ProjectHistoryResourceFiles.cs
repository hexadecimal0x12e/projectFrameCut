using projectFrameCut.Shared;

namespace projectFrameCut.Editing;

internal static class ProjectHistoryResourceFiles
{
    private const string FilesDirectoryName = "files";

    internal static string FilesRoot(string historyRoot) => Path.Combine(historyRoot, FilesDirectoryName);

    internal static string BuildArchiveRelativePath(DateTime savedAtLocal, Guid versionId, string liveName)
    {
        var safe = SanitizeName(liveName);
        return $"{FilesDirectoryName}/{savedAtLocal:yyyy}/{savedAtLocal:MM}/{savedAtLocal:dd}/{savedAtLocal:HH}/{versionId:D}_{safe}";
    }

    internal static ResourceVersionRecord RegisterLiveDirectory(ProjectHistoryIndexDatabase db,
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

    internal static ResourceVersionRecord RegisterLivePreview(ProjectHistoryIndexDatabase db,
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
        ProjectHistoryIndexDatabase db, Guid resourceId, string kind, string contentHash, string liveRelPath,
        DateTime savedAtUtc, DateTime savedAtLocal, Guid existingVersionId = default)
    {
        var normalizedLive = liveRelPath.Replace('\\', '/');
        var existing = existingVersionId != Guid.Empty ? db.GetResourceVersion(existingVersionId) : null;
        var vid = existing?.VersionId ?? (existingVersionId != Guid.Empty ? existingVersionId : Guid.CreateVersion7(new DateTimeOffset(savedAtUtc, TimeSpan.Zero)));
        var archiveRel = existing?.ArchiveRelPath ?? BuildArchiveRelativePath(savedAtLocal, vid, Path.GetFileName(normalizedLive));

        var liveAbs = ResolveUnder(resourcesRoot, normalizedLive);
        var archiveAbs = ResolveUnder(historyRoot, archiveRel);

        if (Directory.Exists(liveAbs))
            MoveDirectoryCrossVolumeSafe(liveAbs, archiveAbs);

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
        ProjectHistoryIndexDatabase db, Guid resourceId, string kind, string contentHash, string livePreviewRelPath,
        DateTime savedAtUtc, DateTime savedAtLocal, Guid existingVersionId = default)
    {
        var normalizedLive = livePreviewRelPath.Replace('\\', '/');
        var existing = existingVersionId != Guid.Empty ? db.GetResourceVersion(existingVersionId) : null;
        var vid = existing?.VersionId ?? (existingVersionId != Guid.Empty ? existingVersionId : Guid.CreateVersion7(new DateTimeOffset(savedAtUtc, TimeSpan.Zero)));
        var archiveRel = existing?.ArchiveRelPath ?? BuildArchiveRelativePath(savedAtLocal, vid, "preview.png");

        var liveAbs = ResolveUnder(resourcesRoot, normalizedLive);
        var archiveAbs = ResolveUnder(historyRoot, archiveRel);

        if (File.Exists(liveAbs))
            MoveFileCrossVolumeSafe(liveAbs, archiveAbs);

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

    internal static void SwitchResourceStateTo(string resourcesRoot, string historyRoot, ProjectHistoryIndexDatabase db,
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
            // Phase 1: archive any live previews whose version is no longer desired first (so parent dirs are clean).
            foreach (var rec in currentlyLive
                .Where(r => r.EntryKind == ResourceVersionRecord.EntryPreviewFile && !targetAll.Contains(r.VersionId)))
            {
                var liveAbs = ResolveUnder(resourcesRoot, rec.LiveRelPath);
                var archAbs = ResolveUnder(historyRoot, rec.ArchiveRelPath);
                if (File.Exists(liveAbs))
                {
                    MoveFileCrossVolumeSafe(liveAbs, archAbs);
                    moved.Add((rec, liveAbs, archAbs, false, rec.LocationState));
                }
                db.UpdateResourceVersionLocation(rec.VersionId, ResourceVersionRecord.StateArchived);
            }

            // Phase 2: archive any live resource dirs whose version is no longer desired.
            foreach (var rec in currentlyLive
                .Where(r => r.EntryKind == ResourceVersionRecord.EntryResourceDir && !targetAll.Contains(r.VersionId)))
            {
                var liveAbs = ResolveUnder(resourcesRoot, rec.LiveRelPath);
                var archAbs = ResolveUnder(historyRoot, rec.ArchiveRelPath);
                if (Directory.Exists(liveAbs))
                {
                    MoveDirectoryCrossVolumeSafe(liveAbs, archAbs);
                    moved.Add((rec, liveAbs, archAbs, true, rec.LocationState));
                }
                db.UpdateResourceVersionLocation(rec.VersionId, ResourceVersionRecord.StateArchived);
            }

            // Phase 3: restore desired resource dirs that are currently archived.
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
                    MoveDirectoryCrossVolumeSafe(archAbs, liveAbs);
                    moved.Add((rec, archAbs, liveAbs, true, rec.LocationState));
                }
                db.UpdateResourceVersionLocation(rec.VersionId, ResourceVersionRecord.StateLive);
            }

            // Phase 4: restore desired preview files that are currently archived.
            foreach (var vid in targetPreviewVersions)
            {
                var rec = db.GetResourceVersion(vid);
                if (rec is null || rec.LocationState == ResourceVersionRecord.StateLive) continue;
                var archAbs = ResolveUnder(historyRoot, rec.ArchiveRelPath);
                var liveAbs = ResolveUnder(resourcesRoot, rec.LiveRelPath);
                if (File.Exists(archAbs))
                {
                    MoveFileCrossVolumeSafe(archAbs, liveAbs);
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
                    if (isDir && Directory.Exists(to)) MoveDirectoryCrossVolumeSafe(to, from);
                    else if (!isDir && File.Exists(to)) MoveFileCrossVolumeSafe(to, from);
                    db.UpdateResourceVersionLocation(rec.VersionId, prevState);
                }
                catch (Exception ex)
                {
                    Logger.Log(ex, $"Rollback resource file move for {rec.VersionId}");
                }
            }
            throw;
        }
    }

    internal static int CollectGarbage(string historyRoot, ProjectHistoryIndexDatabase db)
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
                Logger.Log(ex, $"GC archived resource version {rec.VersionId}");
            }
        }
        return removed;
    }

    internal static void MoveDirectoryCrossVolumeSafe(string source, string destination)
    {
        source = Path.GetFullPath(source);
        destination = Path.GetFullPath(destination);
        if (string.Equals(source, destination, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            return;
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        if (Directory.Exists(destination))
            Directory.Delete(destination, recursive: true);
        try
        {
            Directory.Move(source, destination);
        }
        catch (IOException) when (!SameRoot(source, destination))
        {
            CopyDirectoryVerified(source, destination);
            Directory.Delete(source, recursive: true);
        }
    }

    internal static void MoveFileCrossVolumeSafe(string source, string destination)
    {
        source = Path.GetFullPath(source);
        destination = Path.GetFullPath(destination);
        if (string.Equals(source, destination, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            return;
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        try
        {
            File.Move(source, destination, overwrite: true);
        }
        catch (IOException) when (!SameRoot(source, destination))
        {
            var expectedLen = new FileInfo(source).Length;
            File.Copy(source, destination, overwrite: true);
            if (new FileInfo(destination).Length != expectedLen)
                throw new IOException($"Cross-volume file copy verification failed for '{source}'.");
            File.Delete(source);
        }
    }

    internal static void CopyDirectoryVerified(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var dir in Directory.EnumerateDirectories(source, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(source, dir);
            Directory.CreateDirectory(Path.Combine(destination, rel));
        }
        long srcBytes = 0, dstBytes = 0;
        int srcCount = 0, dstCount = 0;
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(source, file);
            var target = Path.Combine(destination, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            var len = new FileInfo(file).Length;
            File.Copy(file, target, overwrite: true);
            var copiedLen = new FileInfo(target).Length;
            if (copiedLen != len)
                throw new IOException($"File copy size mismatch for '{rel}' (expected {len}, got {copiedLen}).");
            srcBytes += len;
            dstBytes += copiedLen;
            srcCount++;
            dstCount++;
        }
        if (srcCount != dstCount || srcBytes != dstBytes)
            throw new IOException($"Directory copy verification failed for '{source}'.");
    }

    private static bool SameRoot(string a, string b)
        => string.Equals(Path.GetPathRoot(a), Path.GetPathRoot(b),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private static string ResolveUnder(string root, string relativePath)
    {
        var baseDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)) + Path.DirectorySeparatorChar;
        var full = Path.GetFullPath(Path.Combine(baseDir, relativePath.Replace('/', Path.DirectorySeparatorChar)));
        if (!full.StartsWith(baseDir, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            throw new InvalidDataException($"Resource path escapes root: {relativePath}");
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

    private static string SanitizeName(string value)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var chars = value.Where(c => !invalid.Contains(c) && c is not ('/' or '\\')).Take(48).ToArray();
        var text = new string(chars).Trim().TrimEnd('.');
        return string.IsNullOrWhiteSpace(text) ? "item" : text;
    }
}
