using projectFrameCut.Render.RenderAPIBase.Project;
using projectFrameCut.Shared;

namespace projectFrameCut.Editing;

internal static class ProjectHistoryMigration
{
    internal static (bool Needed, int SlotCount) DetectLegacy(string projectRoot)
    {
        var slotsRoot = Path.Combine(projectRoot, "saveSlots");
        var mappingPath = Path.Combine(projectRoot, ProjectJSONStructure.SnapshotMappingFileName);
        var hasSlotsDir = Directory.Exists(slotsRoot);
        var slotDirs = hasSlotsDir ? Directory.GetDirectories(slotsRoot, "slot_*") : [];
        var hasCurrentRecords = hasSlotsDir && Directory.EnumerateFiles(slotsRoot, "current-*.json").Any();
        if (slotDirs.Length == 0 && !hasCurrentRecords && !File.Exists(mappingPath))
            return (false, 0);

        var historyRoot = Path.Combine(projectRoot, ProjectHistoryService.HistoryDirectoryName);
        if (ProjectHistoryIndexDatabase.Exists(historyRoot))
        {
            try
            {
                var db = new ProjectHistoryIndexDatabase(historyRoot, readOnly: true);
                if (db.VerifyIntegrity() && string.Equals(db.ReadMeta(ProjectHistoryIndexDatabase.MetaMigrationState), "migrated", StringComparison.OrdinalIgnoreCase))
                    return (false, 0);
            }
            catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or IOException or UnauthorizedAccessException)
            {
                Logger.Log(ex, $"Migration detection: history index unreadable at {historyRoot}, will recover from history files or legacy slots");
                if (ProjectHistoryIndexDatabase.HasHistoryJsonFiles(historyRoot))
                    return (false, 0);
            }
        }
        return (true, slotDirs.Length);
    }

    internal static async Task<HistoryMigrationStatus> MigrateAsync(
        string projectRoot,
        ProjectResourceService? resources = null,
        IProgress<HistoryMigrationStatus>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var root = Path.GetFullPath(projectRoot);
        var slotsRoot = Path.Combine(root, "saveSlots");
        var mappingPath = Path.Combine(root, ProjectJSONStructure.SnapshotMappingFileName);
        var historyRoot = Path.Combine(root, ProjectHistoryService.HistoryDirectoryName);
        var options = ProjectPersistenceService.Options;
        var status = new HistoryMigrationStatus { Phase = "scanning", IsRunning = true, Message = "Scanning legacy saveSlots..." };
        void Report() => progress?.Report(Clone(status));

        Report();
        cancellationToken.ThrowIfCancellationRequested();

        // Phase 1: Scan legacy slots and build topological order.
        var projectFile = File.Exists(Path.Combine(root, "project.pjfc"))
            ? Path.Combine(root, "project.pjfc") : Path.Combine(root, "project.json");
        var project = File.Exists(projectFile)
            ? ProjectPersistenceService.Read<ProjectJSONStructure>(projectFile)
            : new ProjectJSONStructure();

        var legacyMapping = new Dictionary<Guid, ProjectJSONStructure.SnapshotIDMappingStructure>();
        try { legacyMapping = ProjectJSONStructure.LoadSnapshotMapping(root, options); }
        catch (Exception ex) { Logger.Log(ex, "Migration: read legacy snapshot_mapping.json"); }

        var slotDirs = Directory.Exists(slotsRoot) ? Directory.GetDirectories(slotsRoot, "slot_*") : [];
        var discovered = new Dictionary<Guid, (string Path, SnapshotManifest Meta)>();
        int skippedCorrupt = 0;

        foreach (var dir in slotDirs)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var meta = ProjectSnapshotStore.TryReadMetadata(dir, options);
                if (meta is null || meta.SnapshotID == Guid.Empty)
                {
                    skippedCorrupt++;
                    continue;
                }
                discovered[meta.SnapshotID] = (dir, meta);
            }
            catch (Exception ex)
            {
                skippedCorrupt++;
                Logger.Log(ex, $"Migration: skip corrupt legacy slot {dir}");
            }
        }

        // Determine parent pointers using slot metadata first, falling back to mapping.
        var parentById = new Dictionary<Guid, Guid>();
        foreach (var (id, (_, meta)) in discovered)
        {
            var parent = meta.PreviousSnapshot;
            if (parent == Guid.Empty && legacyMapping.TryGetValue(id, out var mapped))
                parent = mapped.Previous;
            parentById[id] = parent != id && discovered.ContainsKey(parent) ? parent : Guid.Empty;
        }

        var orderedIds = TopologicalSort(discovered, parentById);
        var currentRecords = ProjectSnapshotStore.ReadCurrentRecords(root, options, out _);
        var currentId = currentRecords.FirstOrDefault(r => discovered.ContainsKey(r.SnapshotID))?.SnapshotID
            ?? (project.LastSnapshotID != Guid.Empty && discovered.ContainsKey(project.LastSnapshotID)
                ? project.LastSnapshotID : orderedIds.LastOrDefault());
        var currentDirty = currentRecords.FirstOrDefault()?.IsDirty ?? !project.NormallyExited;

        status.TotalSlots = orderedIds.Count;
        status.SkippedCorruptCount = skippedCorrupt;
        status.Phase = "migrating";
        status.Message = orderedIds.Count > 0 ? $"Migrating {orderedIds.Count} snapshots..." : "No legacy snapshots found, finalizing migration...";
        Report();

        Directory.CreateDirectory(historyRoot);
        var db = new ProjectHistoryIndexDatabase(historyRoot);
        var existingNodeIds = db.GetAllNodes().Select(n => n.Id).ToHashSet();

        // Prepare initial resource entries once if a project resource library exists.
        List<ResourceHistoryEntry> initialResources = [];
        long initialResourceRevision = 0;
        if (resources is not null)
        {
            try
            {
                var captured = await resources.CaptureProjectSnapshotAsync(cancellationToken).ConfigureAwait(false);
                initialResources = captured.Resources;
                initialResourceRevision = captured.Revision;
            }
            catch (Exception ex) { Logger.Log(ex, "Migration: capture initial project resources"); }
        }

        var migratedChecks = new List<(Guid Id, string RelPath, string Sha256)>();
        long sequence = Math.Max(1, db.GetNodeCount() + 1);
        Guid lastSnapId = Guid.Empty;
        DateTime lastSnapAtUtc = default;

        // Register initial live resource versions for current snapshot if any.
        if (initialResources.Count > 0)
        {
            var nowUtc = DateTime.UtcNow;
            var nowLocal = nowUtc.ToLocalTime();
            foreach (var entry in initialResources)
            {
                if (!entry.External && !string.IsNullOrEmpty(entry.Directory))
                {
                    var dirRec = ProjectHistoryResourceFiles.RegisterLiveDirectory(
                        db, entry.Id, entry.Kind, entry.ContentHash, entry.Directory, nowUtc, nowLocal);
                    entry.VersionId = dirRec.VersionId;
                }
                if (entry.HasPreview && !string.IsNullOrEmpty(entry.Directory))
                {
                    var previewRel = $"{entry.Directory.Replace('\\', '/')}/preview.png";
                    var pRec = ProjectHistoryResourceFiles.RegisterLivePreview(
                        db, entry.Id, entry.Kind, entry.ContentHash, previewRel, nowUtc, nowLocal);
                    entry.PreviewVersionId = pRec.VersionId;
                }
            }
        }

        // Phase 2: Migrate each valid slot to history/yyyy/MM/dd/HH/snapshot_<id>.json.
        for (int i = 0; i < orderedIds.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var id = orderedIds[i];
            var (slotPath, meta) = discovered[id];
            status.CurrentSnapshotId = id;
            status.Message = $"Migrating snapshot {i + 1}/{orderedIds.Count}";
            Report();

            if (existingNodeIds.Contains(id))
            {
                var existing = db.GetNode(id)!;
                migratedChecks.Add((id, existing.RelativePath, existing.Sha256));
                lastSnapId = id;
                lastSnapAtUtc = existing.SavedAtUtc;
                status.CompletedSlots = i + 1;
                status.Progress = orderedIds.Count == 0 ? 0.6 : 0.6 * (i + 1) / orderedIds.Count;
                Report();
                continue;
            }

            DraftStructureJSON draft;
            List<AssetItem> assets;
            try
            {
                (draft, assets) = ProjectSnapshotStore.ReadSlot(slotPath, id, options);
            }
            catch (Exception ex)
            {
                skippedCorrupt++;
                status.SkippedCorruptCount = skippedCorrupt;
                Logger.Log(ex, $"Migration: skip unreadable legacy slot {slotPath}");
                status.CompletedSlots = i + 1;
                status.Progress = 0.6 * (i + 1) / orderedIds.Count;
                Report();
                continue;
            }

            var savedAtLocal = draft.SavedAt == default
                ? File.GetLastWriteTime(slotPath)
                : draft.SavedAt.Kind == DateTimeKind.Utc ? draft.SavedAt.ToLocalTime() : draft.SavedAt;
            var savedAtUtc = draft.SavedAt == default
                ? File.GetLastWriteTimeUtc(slotPath)
                : draft.SavedAt.Kind == DateTimeKind.Utc ? draft.SavedAt : draft.SavedAt.ToUniversalTime();
            var parentId = parentById.GetValueOrDefault(id);
            var isCurrent = id == currentId;
            var resSnapshot = isCurrent ? initialResources.Select(r => r.Clone()).ToList() : [];
            var resRevision = isCurrent ? initialResourceRevision : 0;

            var projectMeta = HistoryProjectMetadata.Capture(project, draft);
            draft.ProjectSettings = HistoryProjectMetadata.CloneSettings(projectMeta.Settings);
            var snapshotDoc = new HistorySnapshotDocument
            {
                Id = id,
                ParentId = parentId,
                SavedAtUtc = savedAtUtc,
                SavedAtLocal = savedAtLocal,
                ChangeReason = draft.ChangeReason ?? meta.ChangeReason ?? string.Empty,
                DetailedChangeReason = draft.DetailedChangeReason ?? meta.DetailedChangeReason ?? string.Empty,
                Operator = draft.Operator,
                OperatorDetailName = draft.OperatorDetailName ?? meta.OperatorDetailName ?? string.Empty,
                ChangedByUser = draft.ChangedByUser,
                ChangedByUserDisplayName = draft.ChangedByUserDisplayName ?? meta.ChangedByUserDisplayName ?? string.Empty,
                RpcDomain = HistoryDomains.Migration,
                RpcOperation = "Migration.FromSaveSlot",
                SnapshotReason = HistorySnapshotReasons.Migration,
                Project = projectMeta,
                Timeline = draft,
                Assets = assets,
                Resources = resSnapshot,
                ResourceRevision = resRevision,
                ClipCount = draft.Clips?.Length ?? 0,
                SoundtrackCount = draft.SoundTracks?.Length ?? 0,
                AssetCount = assets.Count,
                ResourceCount = resSnapshot.Count,
                Duration = draft.Duration,
                AudioDuration = draft.AudioDuration
            };

            var relPath = ProjectHistoryPatchCodec.BuildRelativePath(savedAtLocal, HistoryNodeKinds.Snapshot, id);
            var absPath = ProjectHistoryPatchCodec.ResolveAbsolutePath(historyRoot, relPath);
            var (sha, size) = await ProjectHistoryPatchCodec.WriteJsonAtomicAsync(absPath, snapshotDoc, options).ConfigureAwait(false);

            var node = new HistoryIndexNode
            {
                Id = id,
                ParentId = parentId,
                Kind = HistoryNodeKinds.Snapshot,
                BaseSnapshotId = id,
                RelativePath = relPath,
                SavedAtUtc = savedAtUtc,
                SavedAtLocal = savedAtLocal,
                ChangeReason = snapshotDoc.ChangeReason,
                DetailedChangeReason = snapshotDoc.DetailedChangeReason,
                Operator = snapshotDoc.Operator,
                OperatorDetailName = snapshotDoc.OperatorDetailName,
                ChangedByUser = snapshotDoc.ChangedByUser,
                ChangedByUserName = snapshotDoc.ChangedByUserDisplayName,
                RpcDomain = HistoryDomains.Migration,
                RpcOperation = "Migration.FromSaveSlot",
                SnapshotReason = HistorySnapshotReasons.Migration,
                ClipCount = snapshotDoc.ClipCount,
                SoundtrackCount = snapshotDoc.SoundtrackCount,
                AssetCount = snapshotDoc.AssetCount,
                ResourceCount = snapshotDoc.ResourceCount,
                Duration = snapshotDoc.Duration,
                AudioDuration = snapshotDoc.AudioDuration,
                FileSizeBytes = size,
                Sha256 = sha,
                Sequence = sequence++
            };
            var refs = ProjectHistoryIndexDatabase.CollectResourceRefs(resSnapshot);
            db.InsertNodeRaw(node, refs);
            migratedChecks.Add((id, relPath, sha));
            lastSnapId = id;
            lastSnapAtUtc = savedAtUtc;

            status.CompletedSlots = i + 1;
            status.Progress = 0.6 * (i + 1) / orderedIds.Count;
            Report();
        }

        // If no legacy slot was readable, seed an initial snapshot from root timeline/assets if available.
        if (migratedChecks.Count == 0 && File.Exists(Path.Combine(root, "timeline.json")))
        {
            var (rootDraft, rootAssets) = ProjectSnapshotStore.ReadSlot(root, Guid.Empty, options);
            var id = rootDraft.SnapshotID == Guid.Empty ? Guid.CreateVersion7() : rootDraft.SnapshotID;
            rootDraft.SnapshotID = id;
            var savedAtUtc = DateTime.UtcNow;
            var savedAtLocal = savedAtUtc.ToLocalTime();
            var rootProjectMeta = HistoryProjectMetadata.Capture(project, rootDraft);
            rootDraft.ProjectSettings = HistoryProjectMetadata.CloneSettings(rootProjectMeta.Settings);
            var doc = new HistorySnapshotDocument
            {
                Id = id, ParentId = Guid.Empty, SavedAtUtc = savedAtUtc, SavedAtLocal = savedAtLocal,
                ChangeReason = rootDraft.ChangeReason ?? "Initial", RpcDomain = HistoryDomains.Migration,
                RpcOperation = "Migration.FromRootTimeline", SnapshotReason = HistorySnapshotReasons.Migration,
                Project = rootProjectMeta, Timeline = rootDraft,
                Assets = rootAssets, Resources = initialResources, ResourceRevision = initialResourceRevision,
                ClipCount = rootDraft.Clips?.Length ?? 0, SoundtrackCount = rootDraft.SoundTracks?.Length ?? 0,
                AssetCount = rootAssets.Count, ResourceCount = initialResources.Count,
                Duration = rootDraft.Duration, AudioDuration = rootDraft.AudioDuration
            };
            var rel = ProjectHistoryPatchCodec.BuildRelativePath(savedAtLocal, HistoryNodeKinds.Snapshot, id);
            var abs = ProjectHistoryPatchCodec.ResolveAbsolutePath(historyRoot, rel);
            var (sha, size) = await ProjectHistoryPatchCodec.WriteJsonAtomicAsync(abs, doc, options).ConfigureAwait(false);
            db.InsertNodeRaw(new HistoryIndexNode
            {
                Id = id, ParentId = Guid.Empty, Kind = HistoryNodeKinds.Snapshot, BaseSnapshotId = id,
                RelativePath = rel, SavedAtUtc = savedAtUtc, SavedAtLocal = savedAtLocal,
                ChangeReason = doc.ChangeReason, RpcDomain = HistoryDomains.Migration, RpcOperation = "Migration.FromRootTimeline",
                SnapshotReason = HistorySnapshotReasons.Migration, ClipCount = doc.ClipCount, SoundtrackCount = doc.SoundtrackCount,
                AssetCount = doc.AssetCount, ResourceCount = doc.ResourceCount, Duration = doc.Duration, AudioDuration = doc.AudioDuration,
                FileSizeBytes = size, Sha256 = sha, Sequence = sequence++
            }, ProjectHistoryIndexDatabase.CollectResourceRefs(initialResources));
            migratedChecks.Add((id, rel, sha));
            currentId = id;
            lastSnapId = id;
            lastSnapAtUtc = savedAtUtc;
        }

        // Phase 3: Verify every migrated file before touching saveSlots.
        status.Phase = "verifying";
        status.Message = $"Verifying {migratedChecks.Count} migrated snapshots...";
        Report();
        for (int i = 0; i < migratedChecks.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (id, relPath, expectedSha) = migratedChecks[i];
            var absPath = ProjectHistoryPatchCodec.ResolveAbsolutePath(historyRoot, relPath);
            var verified = ProjectHistoryPatchCodec.ReadJsonVerified<HistorySnapshotDocument>(absPath, expectedSha, options);
            if (verified.Id != id || verified.Timeline?.Clips is null || verified.Timeline.SoundTracks is null)
                throw new InvalidDataException($"Migrated snapshot verification failed for {id}. Legacy saveSlots were preserved.");
            status.VerifiedSlots = i + 1;
            status.Progress = 0.6 + 0.25 * (i + 1) / Math.Max(1, migratedChecks.Count);
            Report();
        }

        if (currentId != Guid.Empty && !migratedChecks.Any(c => c.Id == currentId))
            currentId = migratedChecks.LastOrDefault().Id;

        // Phase 4: Move legacy saveSlots and snapshot_mapping.json into the project's temp/cache directory.
        status.Phase = "archiving";
        status.Message = "Moving legacy saveSlots to project cache directory...";
        status.Progress = 0.9;
        Report();

        ProjectCachePaths.Initialize(root, project.ProjectName);
        var backupRel = $"cache/migrated-saveSlots/{DateTime.UtcNow:yyyyMMddHHmmss}_{Guid.NewGuid():N}";
        var backupDir = ProjectCachePaths.ResolvePath(root, backupRel);
        Directory.CreateDirectory(backupDir);

        if (Directory.Exists(slotsRoot))
        {
            var destSlots = Path.Combine(backupDir, "saveSlots");
            ProjectHistoryResourceFiles.MoveDirectoryCrossVolumeSafe(slotsRoot, destSlots);
        }
        if (File.Exists(mappingPath))
        {
            var destMapping = Path.Combine(backupDir, ProjectJSONStructure.SnapshotMappingFileName);
            ProjectHistoryResourceFiles.MoveFileCrossVolumeSafe(mappingPath, destMapping);
        }

        db.FinalizeMigrationMeta(currentId, lastSnapId, lastSnapAtUtc, currentDirty, sequence, backupDir);
        db.CheckpointWal();

        status.Phase = "completed";
        status.TempBackupPath = backupDir;
        status.Progress = 1.0;
        status.IsRunning = false;
        status.IsCompleted = true;
        status.Message = "History migration completed.";
        Report();
        return status;
    }

    private static List<Guid> TopologicalSort(
        Dictionary<Guid, (string Path, SnapshotManifest Meta)> discovered,
        Dictionary<Guid, Guid> parentById)
    {
        var remaining = discovered.OrderBy(x => x.Value.Meta.SavedAt).ThenBy(x => x.Key).Select(x => x.Key).ToList();
        var emitted = new HashSet<Guid>();
        var result = new List<Guid>(remaining.Count);
        while (remaining.Count > 0)
        {
            bool progressed = false;
            for (int i = 0; i < remaining.Count; i++)
            {
                var id = remaining[i];
                var parent = parentById.GetValueOrDefault(id);
                if (parent == Guid.Empty || emitted.Contains(parent))
                {
                    emitted.Add(id);
                    result.Add(id);
                    remaining.RemoveAt(i);
                    progressed = true;
                    break;
                }
            }
            if (!progressed)
            {
                // Cycle break: promote the oldest remaining node to a root.
                var id = remaining[0];
                parentById[id] = Guid.Empty;
                emitted.Add(id);
                result.Add(id);
                remaining.RemoveAt(0);
            }
        }
        return result;
    }

    private static HistoryMigrationStatus Clone(HistoryMigrationStatus s) => new()
    {
        Phase = s.Phase, TotalSlots = s.TotalSlots, CompletedSlots = s.CompletedSlots,
        VerifiedSlots = s.VerifiedSlots, SkippedCorruptCount = s.SkippedCorruptCount,
        CurrentSnapshotId = s.CurrentSnapshotId, Progress = s.Progress, Message = s.Message,
        TempBackupPath = s.TempBackupPath, ErrorMessage = s.ErrorMessage,
        IsRunning = s.IsRunning, IsCompleted = s.IsCompleted
    };
}
