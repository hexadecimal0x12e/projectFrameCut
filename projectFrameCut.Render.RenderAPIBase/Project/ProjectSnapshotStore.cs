using projectFrameCut.Shared;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace projectFrameCut.Render.RenderAPIBase.Project;

internal sealed class CurrentSnapshotRecord
{
    public long Sequence { get; set; }
    public DateTime UpdatedAtUtc { get; set; }
    public bool IsDirty { get; set; }
    public Guid SnapshotID { get; set; }
    public Guid PreviousSnapshot { get; set; }
    public string SlotName { get; set; } = string.Empty;
    public DateTime SavedAt { get; set; }
    public string ChangeReason { get; set; } = string.Empty;
    public string DetailedChangeReason { get; set; } = string.Empty;
    public Guid ChangedByUser { get; set; }
    public string ChangedByUserDisplayName { get; set; } = string.Empty;
    public ClipChangeOperatorKind Operator { get; set; }
    public string OperatorDetailName { get; set; } = string.Empty;

    public void CopyTo(DraftStructureJSON draft)
    {
        draft.SnapshotID = SnapshotID;
        draft.PreviousSnapshot = PreviousSnapshot;
        draft.SavedAt = SavedAt;
        draft.ChangeReason = ChangeReason;
        draft.DetailedChangeReason = DetailedChangeReason;
        draft.ChangedByUser = ChangedByUser;
        draft.ChangedByUserDisplayName = ChangedByUserDisplayName;
        draft.Operator = Operator;
        draft.OperatorDetailName = OperatorDetailName;
    }
}

internal sealed class SnapshotManifest
{
    public int FormatVersion { get; set; } = 1;
    public Guid SnapshotID { get; set; }
    public Guid PreviousSnapshot { get; set; }
    public DateTime SavedAt { get; set; }
    public string ChangeReason { get; set; } = string.Empty;
    public string DetailedChangeReason { get; set; } = string.Empty;
    public Guid ChangedByUser { get; set; }
    public string ChangedByUserDisplayName { get; set; } = string.Empty;
    public ClipChangeOperatorKind Operator { get; set; } = ClipChangeOperatorKind.User;
    public string OperatorDetailName { get; set; } = string.Empty;
    public uint Duration { get; set; }
    public uint AudioDuration { get; set; }
    public uint[] MutedTracks { get; set; } = [];
    public string? SettingsHash { get; set; }
    public string? ClipsListHash { get; set; }
    public string? SoundTracksListHash { get; set; }
    public string? AssetsListHash { get; set; }
    public int ClipCount { get; set; }
    public int SoundtrackCount { get; set; }
    public int AssetCount { get; set; }

    public CurrentSnapshotRecord ToRecord(string slotName, bool dirty) => new()
    {
        SnapshotID = SnapshotID, PreviousSnapshot = PreviousSnapshot, SlotName = slotName, IsDirty = dirty,
        SavedAt = SavedAt, ChangeReason = ChangeReason, DetailedChangeReason = DetailedChangeReason,
        ChangedByUser = ChangedByUser, ChangedByUserDisplayName = ChangedByUserDisplayName,
        Operator = Operator, OperatorDetailName = OperatorDetailName
    };
}

/// <summary>
/// Legacy read-only saveSlots reader and migration helper.
/// New history writes go through projectFrameCut.Editing's hybrid history store under history/.
/// </summary>
internal static class ProjectSnapshotStore
{
    internal const int CurrentSnapshotSlotCount = 3;
    internal const int CurrentManifestVersion = 1;
    internal const string ManifestFileName = "snapshot.json";
    internal const string ObjectsDirectoryName = "objects";

    private static readonly ConditionalWeakTable<JsonSerializerOptions, JsonSerializerOptions> CompactOptionsCache = new();

    private sealed class LegacySnapshotMetadata
    {
        public Guid SnapshotID { get; set; }
        public Guid PreviousSnapshot { get; set; }
        public DateTime SavedAt { get; set; }
        public string ChangeReason { get; set; } = string.Empty;
        public string DetailedChangeReason { get; set; } = string.Empty;
        public Guid ChangedByUser { get; set; }
        public string ChangedByUserDisplayName { get; set; } = string.Empty;
        public ClipChangeOperatorKind Operator { get; set; } = ClipChangeOperatorKind.User;
        public string OperatorDetailName { get; set; } = string.Empty;
        public uint Duration { get; set; }
        public uint AudioDuration { get; set; }
    }

    internal static CurrentSnapshotRecord CreateRecord(DraftStructureJSON draft, string slotName, bool dirty) => new()
    {
        SnapshotID = draft.SnapshotID, PreviousSnapshot = draft.PreviousSnapshot, SlotName = slotName, IsDirty = dirty,
        SavedAt = draft.SavedAt, ChangeReason = draft.ChangeReason, DetailedChangeReason = draft.DetailedChangeReason,
        ChangedByUser = draft.ChangedByUser, ChangedByUserDisplayName = draft.ChangedByUserDisplayName,
        Operator = draft.Operator, OperatorDetailName = draft.OperatorDetailName
    };

    private static JsonSerializerOptions GetCompactOptions(JsonSerializerOptions options)
        => !options.WriteIndented ? options
            : CompactOptionsCache.GetValue(options, static src => new JsonSerializerOptions(src) { WriteIndented = false });

    private static bool IsValidHash(string? hash)
    {
        if (hash is not { Length: 64 }) return false;
        foreach (var ch in hash)
            if (ch is not ((>= '0' and <= '9') or (>= 'a' and <= 'f'))) return false;
        return true;
    }

    private static string ObjectsRoot(string slotsRoot) => Path.Combine(slotsRoot, ObjectsDirectoryName);

    private static string ObjectPath(string slotsRoot, string hash)
    {
        if (!IsValidHash(hash)) throw new InvalidDataException($"Invalid snapshot object hash: '{hash}'.");
        return Path.Combine(ObjectsRoot(slotsRoot), hash[..2], hash + ".json");
    }

    private static async Task WriteFileAtomicAsync(string path, ReadOnlyMemory<byte> bytes)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            await using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None,
                4096, FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await stream.WriteAsync(bytes).ConfigureAwait(false);
                await stream.FlushAsync().ConfigureAwait(false);
                stream.Flush(true);
            }
            File.Move(temp, path, true);
        }
        catch
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch { }
            throw;
        }
    }

    private static void WriteFileAtomic(string path, ReadOnlySpan<byte> bytes)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None,
                4096, FileOptions.WriteThrough))
            {
                stream.Write(bytes);
                stream.Flush(true);
            }
            File.Move(temp, path, true);
        }
        catch
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch { }
            throw;
        }
    }

    private static async Task<string> WriteObjectAsync<T>(string slotsRoot, T value, JsonSerializerOptions options)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value, GetCompactOptions(options));
        var hash = Convert.ToHexStringLower(SHA256.HashData(bytes));
        var path = ObjectPath(slotsRoot, hash);
        if (!File.Exists(path))
            await WriteFileAtomicAsync(path, bytes).ConfigureAwait(false);
        return hash;
    }

    private static string WriteObjectBytes(string slotsRoot, byte[] bytes)
    {
        var hash = Convert.ToHexStringLower(SHA256.HashData(bytes));
        var path = ObjectPath(slotsRoot, hash);
        if (!File.Exists(path))
            WriteFileAtomic(path, bytes);
        return hash;
    }

    private static async Task<string?> WriteListAsync<T>(string slotsRoot, IReadOnlyCollection<T> items, JsonSerializerOptions options)
    {
        if (items.Count == 0) return null;
        var hashes = new List<string>(items.Count);
        foreach (var item in items)
            hashes.Add(await WriteObjectAsync(slotsRoot, item, options).ConfigureAwait(false));
        return await WriteObjectAsync(slotsRoot, hashes, options).ConfigureAwait(false);
    }

    private static T ReadObject<T>(string slotsRoot, string hash, JsonSerializerOptions options)
    {
        var path = ObjectPath(slotsRoot, hash);
        if (!File.Exists(path))
            throw new InvalidDataException($"Snapshot object '{hash}' is missing.");
        return JsonSerializer.Deserialize<T>(File.ReadAllBytes(path), options)
            ?? throw new InvalidDataException($"Snapshot object '{hash}' is invalid.");
    }

    private static List<T> ReadList<T>(string slotsRoot, string? listHash, JsonSerializerOptions options)
    {
        if (string.IsNullOrEmpty(listHash)) return [];
        var hashes = ReadObject<List<string>>(slotsRoot, listHash, options);
        var items = new List<T>(hashes.Count);
        foreach (var hash in hashes)
            items.Add(ReadObject<T>(slotsRoot, hash, options));
        return items;
    }

    private static string SlotsRootFromSlot(string slotPath)
        => Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(slotPath)))
            ?? throw new InvalidDataException($"Invalid snapshot slot path: '{slotPath}'.");

    internal static async Task<SnapshotManifest> WriteSlotAsync(string slotsRoot, string slotPath,
        DraftStructureJSON draft, List<AssetItem> assets, JsonSerializerOptions options)
    {
        if (draft.SnapshotID == Guid.Empty) throw new ArgumentException("SnapshotID is required.", nameof(draft));
        if (draft.Clips is null || draft.SoundTracks is null || assets is null)
            throw new InvalidDataException("Invalid snapshot collections.");

        var settingsHash = draft.ProjectSettings is null
            ? null
            : await WriteObjectAsync(slotsRoot, draft.ProjectSettings, options).ConfigureAwait(false);
        var clipsListHash = await WriteListAsync(slotsRoot, draft.Clips, options).ConfigureAwait(false);
        var soundTracksListHash = await WriteListAsync(slotsRoot, draft.SoundTracks, options).ConfigureAwait(false);
        var assetsListHash = await WriteListAsync(slotsRoot, assets, options).ConfigureAwait(false);

        var manifest = new SnapshotManifest
        {
            FormatVersion = CurrentManifestVersion,
            SnapshotID = draft.SnapshotID,
            PreviousSnapshot = draft.PreviousSnapshot,
            SavedAt = draft.SavedAt,
            ChangeReason = draft.ChangeReason ?? string.Empty,
            DetailedChangeReason = draft.DetailedChangeReason ?? string.Empty,
            ChangedByUser = draft.ChangedByUser,
            ChangedByUserDisplayName = draft.ChangedByUserDisplayName ?? string.Empty,
            Operator = draft.Operator,
            OperatorDetailName = draft.OperatorDetailName ?? string.Empty,
            Duration = draft.Duration,
            AudioDuration = draft.AudioDuration,
            MutedTracks = (draft.MutedTracks ?? []).Order().ToArray(),
            SettingsHash = settingsHash,
            ClipsListHash = clipsListHash,
            SoundTracksListHash = soundTracksListHash,
            AssetsListHash = assetsListHash,
            ClipCount = draft.Clips.Length,
            SoundtrackCount = draft.SoundTracks.Length,
            AssetCount = assets.Count
        };

        var manifestBytes = JsonSerializer.SerializeToUtf8Bytes(manifest, options);
        await WriteFileAtomicAsync(Path.Combine(slotPath, ManifestFileName), manifestBytes).ConfigureAwait(false);
        return manifest;
    }

    internal static SnapshotManifest ReadMetadata(string slotPath, JsonSerializerOptions options, bool includeCounts = false)
    {
        var manifestPath = Path.Combine(slotPath, ManifestFileName);
        if (File.Exists(manifestPath))
        {
            var manifest = JsonSerializer.Deserialize<SnapshotManifest>(File.ReadAllBytes(manifestPath), options)
                ?? throw new InvalidDataException($"Invalid snapshot manifest: {manifestPath}");
            if (manifest.FormatVersion != CurrentManifestVersion)
                throw new InvalidDataException($"Unsupported snapshot manifest version {manifest.FormatVersion}: {manifestPath}");
            return manifest;
        }

        var timelinePath = Path.Combine(slotPath, "timeline.json");
        if (includeCounts)
        {
            var draft = JsonSerializer.Deserialize<DraftStructureJSON>(File.ReadAllBytes(timelinePath), options)
                ?? throw new InvalidDataException($"Invalid snapshot timeline: {timelinePath}");
            return new()
            {
                SnapshotID = draft.SnapshotID, PreviousSnapshot = draft.PreviousSnapshot, SavedAt = draft.SavedAt,
                ChangeReason = draft.ChangeReason ?? string.Empty, DetailedChangeReason = draft.DetailedChangeReason ?? string.Empty,
                ChangedByUser = draft.ChangedByUser, ChangedByUserDisplayName = draft.ChangedByUserDisplayName ?? string.Empty,
                Operator = draft.Operator, OperatorDetailName = draft.OperatorDetailName ?? string.Empty,
                Duration = draft.Duration, AudioDuration = draft.AudioDuration,
                ClipCount = draft.Clips?.Length ?? 0, SoundtrackCount = draft.SoundTracks?.Length ?? 0
            };
        }

        var legacy = JsonSerializer.Deserialize<LegacySnapshotMetadata>(File.ReadAllBytes(timelinePath), options)
            ?? throw new InvalidDataException($"Invalid snapshot timeline: {timelinePath}");
        return new()
        {
            SnapshotID = legacy.SnapshotID, PreviousSnapshot = legacy.PreviousSnapshot, SavedAt = legacy.SavedAt,
            ChangeReason = legacy.ChangeReason ?? string.Empty, DetailedChangeReason = legacy.DetailedChangeReason ?? string.Empty,
            ChangedByUser = legacy.ChangedByUser, ChangedByUserDisplayName = legacy.ChangedByUserDisplayName ?? string.Empty,
            Operator = legacy.Operator, OperatorDetailName = legacy.OperatorDetailName ?? string.Empty,
            Duration = legacy.Duration, AudioDuration = legacy.AudioDuration
        };
    }

    internal static SnapshotManifest? TryReadMetadata(string slotPath, JsonSerializerOptions options, bool includeCounts = false)
    {
        if (!File.Exists(Path.Combine(slotPath, ManifestFileName)) && !File.Exists(Path.Combine(slotPath, "timeline.json")))
            return null;
        try { return ReadMetadata(slotPath, options, includeCounts); }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return null;
        }
    }

    internal static async Task<CurrentSnapshotRecord> UpdatePreviousSnapshotAsync(string slotPath, Guid previousSnapshot,
        JsonSerializerOptions options)
    {
        var manifestPath = Path.Combine(slotPath, ManifestFileName);
        if (File.Exists(manifestPath))
        {
            var manifest = ReadMetadata(slotPath, options);
            manifest.PreviousSnapshot = previousSnapshot;
            await WriteFileAtomicAsync(manifestPath, JsonSerializer.SerializeToUtf8Bytes(manifest, options)).ConfigureAwait(false);
            return manifest.ToRecord(Path.GetFileName(slotPath), true);
        }

        var timelinePath = Path.Combine(slotPath, "timeline.json");
        var draft = JsonSerializer.Deserialize<DraftStructureJSON>(await File.ReadAllBytesAsync(timelinePath).ConfigureAwait(false), options)
            ?? throw new InvalidDataException($"Invalid snapshot timeline: {timelinePath}");
        draft.PreviousSnapshot = previousSnapshot;
        await WriteFileAtomicAsync(timelinePath, JsonSerializer.SerializeToUtf8Bytes(draft, options)).ConfigureAwait(false);
        return CreateRecord(draft, Path.GetFileName(slotPath), true);
    }

    internal static async Task UpdateSettingsIfMissingAsync(string slotsRoot, string slotPath,
        ProjectSettingsSnapshot settings, JsonSerializerOptions options)
    {
        var manifestPath = Path.Combine(slotPath, ManifestFileName);
        if (File.Exists(manifestPath))
        {
            var manifest = ReadMetadata(slotPath, options);
            if (!string.IsNullOrEmpty(manifest.SettingsHash)) return;
            manifest.SettingsHash = await WriteObjectAsync(slotsRoot, settings, options).ConfigureAwait(false);
            await WriteFileAtomicAsync(manifestPath, JsonSerializer.SerializeToUtf8Bytes(manifest, options)).ConfigureAwait(false);
            return;
        }

        var timelinePath = Path.Combine(slotPath, "timeline.json");
        var draft = JsonSerializer.Deserialize<DraftStructureJSON>(await File.ReadAllBytesAsync(timelinePath).ConfigureAwait(false), options)
            ?? throw new InvalidDataException($"Invalid snapshot timeline: {timelinePath}");
        if (draft.ProjectSettings is not null) return;
        draft.ProjectSettings = settings;
        await WriteFileAtomicAsync(timelinePath, JsonSerializer.SerializeToUtf8Bytes(draft, options)).ConfigureAwait(false);
    }

    internal static void DeleteSlotFiles(string path)
    {
        if (!Directory.Exists(path)) return;
        foreach (var file in new[] { ManifestFileName, ManifestFileName + ".tmp", "timeline.json", "assets.json", "timeline.json.tmp", "assets.json.tmp" })
        {
            var full = Path.Combine(path, file);
            if (File.Exists(full)) File.Delete(full);
        }
        if (!Directory.EnumerateFileSystemEntries(path).Any()) Directory.Delete(path);
    }

    internal static int CollectGarbage(string slotsRoot, JsonSerializerOptions options)
    {
        var objectsRoot = ObjectsRoot(slotsRoot);
        if (!Directory.Exists(objectsRoot)) return 0;

        var reachable = new HashSet<string>(StringComparer.Ordinal);
        foreach (var slotDir in Directory.EnumerateDirectories(slotsRoot, "slot_*"))
        {
            var manifestPath = Path.Combine(slotDir, ManifestFileName);
            if (!File.Exists(manifestPath)) continue;
            try
            {
                var manifest = ReadMetadata(slotDir, options);
                if (!string.IsNullOrEmpty(manifest.SettingsHash))
                {
                    if (!IsValidHash(manifest.SettingsHash)) throw new InvalidDataException("Invalid settings hash.");
                    reachable.Add(manifest.SettingsHash);
                }
                foreach (var listHash in new[] { manifest.ClipsListHash, manifest.SoundTracksListHash, manifest.AssetsListHash })
                {
                    if (string.IsNullOrEmpty(listHash)) continue;
                    reachable.Add(listHash);
                    foreach (var itemHash in ReadObject<List<string>>(slotsRoot, listHash, options))
                    {
                        if (!IsValidHash(itemHash)) throw new InvalidDataException("Invalid item hash.");
                        reachable.Add(itemHash);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
            {
                Logger.Log(ex, $"Skip snapshot object garbage collection due to unreadable slot {slotDir}", nameof(ProjectSnapshotStore));
                return 0;
            }
        }

        var deleted = 0;
        foreach (var shard in Directory.EnumerateDirectories(objectsRoot))
        {
            foreach (var file in Directory.EnumerateFiles(shard, "*.json"))
            {
                var hash = Path.GetFileNameWithoutExtension(file);
                if (!IsValidHash(hash) || reachable.Contains(hash)) continue;
                try
                {
                    File.Delete(file);
                    deleted++;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Logger.Log(ex, $"Delete unreferenced snapshot object {file}", nameof(ProjectSnapshotStore));
                }
            }
            if (!Directory.EnumerateFileSystemEntries(shard).Any())
            {
                try { Directory.Delete(shard); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
        if (!Directory.EnumerateFileSystemEntries(objectsRoot).Any())
        {
            try { Directory.Delete(objectsRoot); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return deleted;
    }

    internal static List<(string ManifestPath, byte[] OriginalBytes)> RebaseSlots(string slotsRoot, JsonSerializerOptions options,
        Func<JsonNode, bool> rebase, out bool changedAny)
    {
        changedAny = false;
        var updatedManifests = new List<(string ManifestPath, byte[] OriginalBytes)>();
        if (!Directory.Exists(slotsRoot) || IsReparsePoint(slotsRoot)) return updatedManifests;
        var objectsRoot = ObjectsRoot(slotsRoot);
        if (!Directory.Exists(objectsRoot) || IsReparsePoint(objectsRoot)) return updatedManifests;

        var cache = new Dictionary<string, (string Hash, bool Changed)>(StringComparer.Ordinal);
        var compact = GetCompactOptions(options);

        string RebaseObject(string hash, out bool changed)
        {
            if (cache.TryGetValue(hash, out var cached))
            {
                changed = cached.Changed;
                return cached.Hash;
            }
            var path = ObjectPath(slotsRoot, hash);
            if (!File.Exists(path) || IsReparsePoint(path))
            {
                changed = false;
                return hash;
            }
            JsonNode? node;
            try { node = JsonSerializer.Deserialize<JsonNode>(File.ReadAllBytes(path), options); }
            catch (JsonException ex)
            {
                Logger.Log(ex, $"Read snapshot object {path}", nameof(ProjectSnapshotStore));
                changed = false;
                return hash;
            }
            if (node is null || !rebase(node))
            {
                cache[hash] = (hash, false);
                changed = false;
                return hash;
            }
            var newHash = WriteObjectBytes(slotsRoot, JsonSerializer.SerializeToUtf8Bytes(node, compact));
            cache[hash] = (newHash, true);
            changed = true;
            return newHash;
        }

        string? RebaseList(string? listHash, out bool changed)
        {
            changed = false;
            if (string.IsNullOrEmpty(listHash)) return listHash;
            var path = ObjectPath(slotsRoot, listHash);
            if (!File.Exists(path) || IsReparsePoint(path)) return listHash;
            List<string> hashes;
            try { hashes = ReadObject<List<string>>(slotsRoot, listHash, options); }
            catch (Exception ex) when (ex is JsonException or IOException or InvalidDataException)
            {
                Logger.Log(ex, $"Read snapshot list object {path}", nameof(ProjectSnapshotStore));
                return listHash;
            }
            var next = new List<string>(hashes.Count);
            foreach (var itemHash in hashes)
            {
                next.Add(RebaseObject(itemHash, out var itemChanged));
                changed |= itemChanged;
            }
            if (!changed) return listHash;
            return WriteObjectBytes(slotsRoot, JsonSerializer.SerializeToUtf8Bytes(next, compact));
        }

        foreach (var slotDir in Directory.EnumerateDirectories(slotsRoot, "slot_*"))
        {
            if (IsReparsePoint(slotDir)) continue;
            var manifestPath = Path.Combine(slotDir, ManifestFileName);
            if (!File.Exists(manifestPath) || IsReparsePoint(manifestPath)) continue;
            var original = File.ReadAllBytes(manifestPath);
            SnapshotManifest? manifest;
            try { manifest = JsonSerializer.Deserialize<SnapshotManifest>(original, options); }
            catch (JsonException ex)
            {
                Logger.Log(ex, $"Read snapshot manifest {manifestPath}", nameof(ProjectSnapshotStore));
                continue;
            }
            if (manifest is null || manifest.FormatVersion != CurrentManifestVersion) continue;

            var manifestChanged = false;
            if (!string.IsNullOrEmpty(manifest.SettingsHash))
            {
                manifest.SettingsHash = RebaseObject(manifest.SettingsHash, out var settingsChanged);
                manifestChanged |= settingsChanged;
            }
            manifest.ClipsListHash = RebaseList(manifest.ClipsListHash, out var clipsChanged);
            manifestChanged |= clipsChanged;
            manifest.SoundTracksListHash = RebaseList(manifest.SoundTracksListHash, out var tracksChanged);
            manifestChanged |= tracksChanged;
            manifest.AssetsListHash = RebaseList(manifest.AssetsListHash, out var assetsChanged);
            manifestChanged |= assetsChanged;

            if (!manifestChanged) continue;
            WriteFileAtomic(manifestPath, JsonSerializer.SerializeToUtf8Bytes(manifest, options));
            updatedManifests.Add((manifestPath, original));
            changedAny = true;
        }
        return updatedManifests;
    }

    private static bool IsReparsePoint(string path)
        => File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint);

    internal static List<CurrentSnapshotRecord> ReadCurrentRecords(string projectPath, JsonSerializerOptions options, out bool hasInvalidRecords)
    {
        hasInvalidRecords = false;
        List<CurrentSnapshotRecord> records = [];
        for (int i = 0; i < CurrentSnapshotSlotCount; i++)
        {
            var path = Path.Combine(projectPath, "saveSlots", $"current-{i}.json");
            if (!File.Exists(path)) continue;
            try
            {
                var record = JsonSerializer.Deserialize<CurrentSnapshotRecord>(File.ReadAllText(path), options);
                if (record is null || record.Sequence <= 0 || record.SnapshotID == Guid.Empty
                    || !record.SlotName.StartsWith("slot_", StringComparison.Ordinal)
                    || Path.GetFileName(record.SlotName) != record.SlotName)
                    throw new InvalidDataException($"Invalid current snapshot record: {path}");
                records.Add(record);
            }
            catch (Exception ex)
            {
                hasInvalidRecords = true;
                Logger.Log(ex, "read current snapshot record", nameof(ProjectSnapshotStore));
            }
        }
        return records.OrderByDescending(r => r.Sequence).ThenByDescending(r => r.UpdatedAtUtc).ToList();
    }

    internal static (DraftStructureJSON Timeline, List<AssetItem> Assets) ReadForRender(
        string projectPath, ProjectJSONStructure project, JsonSerializerOptions options, string source = "timeline")
    {
        if (string.Equals(source, "timeline", StringComparison.OrdinalIgnoreCase))
            return ReadTimeline(projectPath, options);

        if (source.StartsWith("snapshot:", StringComparison.OrdinalIgnoreCase))
        {
            if (!Guid.TryParse(source["snapshot:".Length..], out var snapshotId) || snapshotId == Guid.Empty)
                throw new ArgumentException("timelineSource requires a valid snapshot ID after 'snapshot:'.");
            return ReadSnapshot(projectPath, snapshotId, options);
        }

        if (!string.Equals(source, "latest", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("timelineSource must be 'timeline', 'latest', or 'snapshot:<id>'.");

        var records = ReadCurrentRecords(projectPath, options, out bool invalidRecords);
        if (invalidRecords)
            throw new InvalidDataException("Current project snapshot records are invalid. Open the project to recover it before rendering the latest state.");
        var current = records.FirstOrDefault();
        if (current is null)
        {
            var root = Path.Combine(projectPath, "saveSlots");
            if (!project.NormallyExited && Directory.Exists(root) && Directory.EnumerateDirectories(root, "slot_*").Any())
                throw new InvalidDataException("The current project snapshot is unknown. Open the project to recover it before rendering the latest state.");
            return ReadTimeline(projectPath, options);
        }
        var timelinePath = Path.Combine(projectPath, "timeline.json");
        var assetsPath = Path.Combine(projectPath, "assets.json");
        if (project.NormallyExited && !current.IsDirty
            || current.UpdatedAtUtc != default && File.Exists(timelinePath) && File.Exists(assetsPath)
                && File.GetLastWriteTimeUtc(timelinePath) > current.UpdatedAtUtc.ToUniversalTime()
                && File.GetLastWriteTimeUtc(assetsPath) > current.UpdatedAtUtc.ToUniversalTime())
            return ReadTimeline(projectPath, options);
        var path = Path.Combine(projectPath, "saveSlots", current.SlotName);
        var result = Read(path, current.SnapshotID, options);
        Logger.Log($"[Render] Using current project snapshot {current.SnapshotID} from '{path}'.");
        return result;
    }

    internal static (DraftStructureJSON Timeline, List<AssetItem> Assets) ReadSlot(
        string path, Guid snapshotId, JsonSerializerOptions options)
        => Read(path, snapshotId, options);

    private static (DraftStructureJSON Timeline, List<AssetItem> Assets) ReadTimeline(string projectPath, JsonSerializerOptions options)
    {
        var result = Read(projectPath, Guid.Empty, options);
        Logger.Log($"[Render] Using saved timeline from '{projectPath}'.");
        return result;
    }

    private static (DraftStructureJSON Timeline, List<AssetItem> Assets) ReadSnapshot(
        string projectPath, Guid snapshotId, JsonSerializerOptions options)
    {
        var root = Path.Combine(projectPath, "saveSlots");
        var path = Path.Combine(root, $"slot_{snapshotId}");
        if (!Directory.Exists(path) && Directory.Exists(root))
        {
            foreach (var candidate in Directory.GetDirectories(root, "slot_*"))
            {
                var metadata = TryReadMetadata(candidate, options);
                if (metadata?.SnapshotID != snapshotId) continue;
                path = candidate;
                break;
            }
        }
        if (!Directory.Exists(path)) throw new DirectoryNotFoundException($"Project snapshot '{snapshotId}' was not found.");
        var result = Read(path, snapshotId, options);
        Logger.Log($"[Render] Using project snapshot {snapshotId} from '{path}'.");
        return result;
    }

    private static (DraftStructureJSON Timeline, List<AssetItem> Assets) Read(string path, Guid snapshotId, JsonSerializerOptions options)
    {
        var manifestPath = Path.Combine(path, ManifestFileName);
        if (File.Exists(manifestPath))
        {
            var manifest = ReadMetadata(path, options);
            if (snapshotId != Guid.Empty && manifest.SnapshotID != snapshotId)
                throw new InvalidDataException("Project snapshot timeline is invalid.");
            var slotsRoot = SlotsRootFromSlot(path);
            var settings = string.IsNullOrEmpty(manifest.SettingsHash)
                ? null
                : ReadObject<ProjectSettingsSnapshot>(slotsRoot, manifest.SettingsHash, options);
            var clips = ReadList<ClipDraftDTO>(slotsRoot, manifest.ClipsListHash, options);
            var soundTracks = ReadList<SoundtrackDTO>(slotsRoot, manifest.SoundTracksListHash, options);
            var assets = ReadList<AssetItem>(slotsRoot, manifest.AssetsListHash, options);
            var draft = new DraftStructureJSON
            {
                ProjectSettings = settings,
                SnapshotID = manifest.SnapshotID,
                PreviousSnapshot = manifest.PreviousSnapshot,
                SavedAt = manifest.SavedAt,
                ChangeReason = manifest.ChangeReason,
                DetailedChangeReason = manifest.DetailedChangeReason,
                ChangedByUser = manifest.ChangedByUser,
                ChangedByUserDisplayName = manifest.ChangedByUserDisplayName,
                Operator = manifest.Operator,
                OperatorDetailName = manifest.OperatorDetailName,
                Duration = manifest.Duration,
                AudioDuration = manifest.AudioDuration,
                MutedTracks = manifest.MutedTracks is null ? [] : [.. manifest.MutedTracks],
                Clips = clips.ToArray(),
                SoundTracks = soundTracks.ToArray()
            };
            return (draft, assets);
        }

        var timeline = JsonSerializer.Deserialize<DraftStructureJSON>(File.ReadAllText(Path.Combine(path, "timeline.json")), options)
            ?? throw new InvalidDataException("Project timeline is invalid.");
        if (timeline.Clips is null || timeline.SoundTracks is null || snapshotId != Guid.Empty && timeline.SnapshotID != snapshotId)
            throw new InvalidDataException("Project snapshot timeline is invalid.");
        var assetPath = Path.Combine(path, "assets.json");
        var legacyAssets = File.Exists(assetPath)
            ? JsonSerializer.Deserialize<List<AssetItem>>(File.ReadAllText(assetPath), options) : null;
        if (legacyAssets is null && snapshotId != Guid.Empty) throw new InvalidDataException("Project assets are invalid.");
        return (timeline, legacyAssets ?? []);
    }
}
