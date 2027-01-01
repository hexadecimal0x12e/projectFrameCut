using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using projectFrameCut.Shared;

namespace projectFrameCut.Editing;

internal sealed class ProjectHistoryIndexDatabase : IDisposable
{
    internal const string FileName = "index.sqlite";
    internal const string SchemaVersion = "2";
    internal const string MetaSchemaVersion = "schema_version";
    internal const string MetaCurrentNodeId = "current_node_id";
    internal const string MetaLastSnapshotId = "last_snapshot_id";
    internal const string MetaLastSnapshotAtUtc = "last_snapshot_at_utc";
    internal const string MetaPatchesSinceSnapshot = "patches_since_snapshot";
    internal const string MetaNextSequence = "next_sequence";
    internal const string MetaMigrationState = "migration_state";
    internal const string MetaMigrationTempPath = "migration_temp_path";
    internal const string MetaMigrationCompletedAtUtc = "migration_completed_at_utc";

    private const string SchemaSql = """
        CREATE TABLE IF NOT EXISTS meta (
            key   TEXT PRIMARY KEY,
            value TEXT NOT NULL
        );

        CREATE TABLE IF NOT EXISTS nodes (
            id                      TEXT PRIMARY KEY,
            parent_id               TEXT,
            kind                    TEXT NOT NULL CHECK (kind IN ('snapshot', 'patch', 'mapping')),
            base_snapshot_id        TEXT NOT NULL,
            project_node_id         TEXT NOT NULL DEFAULT '',
            resource_node_id        TEXT NOT NULL DEFAULT '',
            relative_path           TEXT NOT NULL,
            saved_at_utc            TEXT NOT NULL,
            saved_at_local          TEXT NOT NULL,
            change_reason           TEXT NOT NULL DEFAULT '',
            detailed_change_reason  TEXT NOT NULL DEFAULT '',
            operator                INTEGER NOT NULL DEFAULT 0,
            operator_detail_name    TEXT NOT NULL DEFAULT '',
            changed_by_user         TEXT NOT NULL DEFAULT '',
            changed_by_user_name    TEXT NOT NULL DEFAULT '',
            rpc_domain              TEXT NOT NULL DEFAULT '',
            rpc_operation           TEXT NOT NULL DEFAULT '',
            snapshot_reason         TEXT NOT NULL DEFAULT '',
            clip_count              INTEGER NOT NULL DEFAULT 0,
            soundtrack_count        INTEGER NOT NULL DEFAULT 0,
            asset_count             INTEGER NOT NULL DEFAULT 0,
            resource_count          INTEGER NOT NULL DEFAULT 0,
            duration                INTEGER NOT NULL DEFAULT 0,
            audio_duration          INTEGER NOT NULL DEFAULT 0,
            file_size_bytes         INTEGER NOT NULL DEFAULT 0,
            sha256                  TEXT NOT NULL DEFAULT '',
            sequence                INTEGER NOT NULL
        );

        CREATE INDEX IF NOT EXISTS idx_nodes_parent ON nodes(parent_id);
        CREATE INDEX IF NOT EXISTS idx_nodes_saved_at ON nodes(saved_at_utc DESC, id DESC);
        CREATE INDEX IF NOT EXISTS idx_nodes_kind ON nodes(kind);
        CREATE INDEX IF NOT EXISTS idx_nodes_base_snapshot ON nodes(base_snapshot_id);

        CREATE TABLE IF NOT EXISTS pointers (
            sequence        INTEGER PRIMARY KEY AUTOINCREMENT,
            node_id         TEXT NOT NULL,
            is_dirty        INTEGER NOT NULL,
            updated_at_utc  TEXT NOT NULL
        );

        CREATE TABLE IF NOT EXISTS resource_versions (
            version_id        TEXT PRIMARY KEY,
            resource_id       TEXT NOT NULL,
            kind              TEXT NOT NULL,
            content_hash      TEXT NOT NULL,
            entry_kind        TEXT NOT NULL CHECK (entry_kind IN ('resource_dir', 'preview_file')),
            live_rel_path     TEXT NOT NULL,
            archive_rel_path  TEXT NOT NULL,
            location_state    TEXT NOT NULL CHECK (location_state IN ('live', 'archived')),
            ref_count         INTEGER NOT NULL DEFAULT 1,
            created_at_utc    TEXT NOT NULL
        );

        CREATE INDEX IF NOT EXISTS idx_resource_versions_resource ON resource_versions(resource_id, entry_kind);

        CREATE TABLE IF NOT EXISTS node_resource_refs (
            node_id     TEXT NOT NULL,
            version_id  TEXT NOT NULL,
            PRIMARY KEY (node_id, version_id)
        );

        CREATE INDEX IF NOT EXISTS idx_node_resource_refs_version ON node_resource_refs(version_id);
        """;

    private readonly string _connectionString;
    private readonly bool _readOnly;
    private readonly SqliteConnection? _memoryKeepAlive;

    internal string HistoryRoot { get; }
    internal string DatabasePath { get; }
    internal bool IsInMemory { get; }

    internal ProjectHistoryIndexDatabase(string historyRoot, bool readOnly = false)
        : this(historyRoot, readOnly, inMemory: false)
    {
    }

    private ProjectHistoryIndexDatabase(string historyRoot, bool readOnly, bool inMemory)
    {
        HistoryRoot = Path.GetFullPath(historyRoot);
        DatabasePath = Path.Combine(HistoryRoot, FileName);
        _readOnly = readOnly;
        IsInMemory = inMemory;
        if (inMemory)
        {
            var builder = new SqliteConnectionStringBuilder
            {
                DataSource = $"pjfc_hist_{Guid.NewGuid():N}",
                Mode = SqliteOpenMode.Memory,
                Cache = SqliteCacheMode.Shared,
                Pooling = false,
                DefaultTimeout = 5,
            };
            _connectionString = builder.ToString();
            _memoryKeepAlive = new SqliteConnection(_connectionString);
            _memoryKeepAlive.Open();
            using var command = Command(_memoryKeepAlive, $"PRAGMA foreign_keys=ON; {SchemaSql}");
            command.ExecuteNonQuery();
            EnsureMeta(_memoryKeepAlive, MetaSchemaVersion, SchemaVersion);
            return;
        }
        var fileBuilder = new SqliteConnectionStringBuilder
        {
            DataSource = DatabasePath,
            Mode = readOnly ? SqliteOpenMode.ReadOnly : SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
            DefaultTimeout = 5,
        };
        if (OperatingSystem.IsWindows() && DatabasePath.Length + "-journal".Length >= 260)
        {
            fileBuilder.Vfs = "win32-longpath";
            if (!DatabasePath.StartsWith(@"\\?\", StringComparison.Ordinal) && !DatabasePath.StartsWith(@"\\.\", StringComparison.Ordinal))
                fileBuilder.DataSource = DatabasePath.StartsWith(@"\\", StringComparison.Ordinal)
                    ? @"\\?\UNC\" + DatabasePath[2..]
                    : @"\\?\" + DatabasePath;
        }
        _connectionString = fileBuilder.ToString();
        if (!readOnly)
        {
            Directory.CreateDirectory(HistoryRoot);
            using var connection = Open();
            using var command = Command(connection, $"PRAGMA journal_mode=WAL; PRAGMA foreign_keys=ON; {SchemaSql}");
            command.ExecuteNonQuery();
            EnsureMeta(connection, MetaSchemaVersion, SchemaVersion);
            MigrateSchemaIfNeeded(connection);
        }
    }

    private static void MigrateSchemaIfNeeded(SqliteConnection connection)
    {
        var version = GetMeta(connection, null, MetaSchemaVersion);
        if (string.Equals(version, SchemaVersion, StringComparison.Ordinal))
            return;

        // Check whether nodes already has the new columns (e.g., partial upgrade).
        bool hasProjectNodeId = false;
        bool hasResourceNodeId = false;
        bool allowsMappingKind = false;
        using (var info = Command(connection, "PRAGMA table_info(nodes);"))
        using (var reader = info.ExecuteReader())
        {
            while (reader.Read())
            {
                var name = reader.GetString(1);
                if (string.Equals(name, "project_node_id", StringComparison.OrdinalIgnoreCase)) hasProjectNodeId = true;
                if (string.Equals(name, "resource_node_id", StringComparison.OrdinalIgnoreCase)) hasResourceNodeId = true;
            }
        }
        using (var sqlCmd = Command(connection, "SELECT sql FROM sqlite_master WHERE type = 'table' AND name = 'nodes';"))
        {
            var tableSql = sqlCmd.ExecuteScalar() as string ?? string.Empty;
            allowsMappingKind = tableSql.Contains("'mapping'", StringComparison.OrdinalIgnoreCase);
        }

        if (!allowsMappingKind || !hasProjectNodeId || !hasResourceNodeId)
        {
            using var tx = connection.BeginTransaction();
            var selectProjectNode = hasProjectNodeId ? "project_node_id" : "''";
            var selectResourceNode = hasResourceNodeId ? "resource_node_id" : "''";
            using (var recreate = Command(connection, tx, $"""
                CREATE TABLE nodes_v2 (
                    id                      TEXT PRIMARY KEY,
                    parent_id               TEXT,
                    kind                    TEXT NOT NULL CHECK (kind IN ('snapshot', 'patch', 'mapping')),
                    base_snapshot_id        TEXT NOT NULL,
                    project_node_id         TEXT NOT NULL DEFAULT '',
                    resource_node_id        TEXT NOT NULL DEFAULT '',
                    relative_path           TEXT NOT NULL,
                    saved_at_utc            TEXT NOT NULL,
                    saved_at_local          TEXT NOT NULL,
                    change_reason           TEXT NOT NULL DEFAULT '',
                    detailed_change_reason  TEXT NOT NULL DEFAULT '',
                    operator                INTEGER NOT NULL DEFAULT 0,
                    operator_detail_name    TEXT NOT NULL DEFAULT '',
                    changed_by_user         TEXT NOT NULL DEFAULT '',
                    changed_by_user_name    TEXT NOT NULL DEFAULT '',
                    rpc_domain              TEXT NOT NULL DEFAULT '',
                    rpc_operation           TEXT NOT NULL DEFAULT '',
                    snapshot_reason         TEXT NOT NULL DEFAULT '',
                    clip_count              INTEGER NOT NULL DEFAULT 0,
                    soundtrack_count        INTEGER NOT NULL DEFAULT 0,
                    asset_count             INTEGER NOT NULL DEFAULT 0,
                    resource_count          INTEGER NOT NULL DEFAULT 0,
                    duration                INTEGER NOT NULL DEFAULT 0,
                    audio_duration          INTEGER NOT NULL DEFAULT 0,
                    file_size_bytes         INTEGER NOT NULL DEFAULT 0,
                    sha256                  TEXT NOT NULL DEFAULT '',
                    sequence                INTEGER NOT NULL
                );
                INSERT INTO nodes_v2 (
                    id, parent_id, kind, base_snapshot_id, project_node_id, resource_node_id, relative_path,
                    saved_at_utc, saved_at_local, change_reason, detailed_change_reason,
                    operator, operator_detail_name, changed_by_user, changed_by_user_name,
                    rpc_domain, rpc_operation, snapshot_reason,
                    clip_count, soundtrack_count, asset_count, resource_count,
                    duration, audio_duration, file_size_bytes, sha256, sequence
                )
                SELECT
                    id, parent_id, kind, base_snapshot_id, {selectProjectNode}, {selectResourceNode}, relative_path,
                    saved_at_utc, saved_at_local, change_reason, detailed_change_reason,
                    operator, operator_detail_name, changed_by_user, changed_by_user_name,
                    rpc_domain, rpc_operation, snapshot_reason,
                    clip_count, soundtrack_count, asset_count, resource_count,
                    duration, audio_duration, file_size_bytes, sha256, sequence
                FROM nodes;
                DROP TABLE nodes;
                ALTER TABLE nodes_v2 RENAME TO nodes;
                CREATE INDEX IF NOT EXISTS idx_nodes_parent ON nodes(parent_id);
                CREATE INDEX IF NOT EXISTS idx_nodes_saved_at ON nodes(saved_at_utc DESC, id DESC);
                CREATE INDEX IF NOT EXISTS idx_nodes_kind ON nodes(kind);
                CREATE INDEX IF NOT EXISTS idx_nodes_base_snapshot ON nodes(base_snapshot_id);
                """))
            {
                recreate.ExecuteNonQuery();
            }
            UpsertMeta(connection, tx, MetaSchemaVersion, SchemaVersion);
            tx.Commit();
        }
        else
        {
            UpsertMeta(connection, null, MetaSchemaVersion, SchemaVersion);
        }
    }

    public void Dispose()
    {
        _memoryKeepAlive?.Dispose();
    }

    internal static bool Exists(string historyRoot) => File.Exists(Path.Combine(historyRoot, FileName));

    internal static bool HasHistoryJsonFiles(string historyRoot)
    {
        if (!Directory.Exists(historyRoot)) return false;
        try
        {
            foreach (var file in Directory.EnumerateFiles(historyRoot, "*.json", SearchOption.AllDirectories))
            {
                if (IsUnderFilesDirectory(historyRoot, file)) continue;
                var name = Path.GetFileName(file);
                if (name.StartsWith("snapshot_", StringComparison.OrdinalIgnoreCase)
                    || name.StartsWith("patch_", StringComparison.OrdinalIgnoreCase)
                    || name.StartsWith("mapping_", StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Logger.Log(ex, $"Scan history directory {historyRoot}");
        }
        return false;
    }

    internal bool VerifyIntegrity()
    {
        try
        {
            using var connection = Open();
            using (var check = Command(connection, "PRAGMA quick_check;"))
            {
                var result = check.ExecuteScalar() as string;
                if (!string.Equals(result, "ok", StringComparison.OrdinalIgnoreCase))
                    return false;
            }
            using var count = Command(connection, "SELECT COUNT(1) FROM nodes;");
            _ = count.ExecuteScalar();
            return true;
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            Logger.Log(ex, $"History index integrity check failed for {DatabasePath}");
            return false;
        }
    }

    internal static ProjectHistoryIndexDatabase? TryOpenOrRecover(string historyRoot, bool readOnly, Guid preferredCurrentId, out bool recovered)
    {
        recovered = false;
        var hasFiles = HasHistoryJsonFiles(historyRoot);
        var hasDbFile = Exists(historyRoot);

        if (readOnly)
        {
            if (hasDbFile)
            {
                try
                {
                    var db = new ProjectHistoryIndexDatabase(historyRoot, readOnly: true);
                    if (db.VerifyIntegrity() && (db.GetNodeCount() > 0 || !hasFiles))
                        return db;
                    db.Dispose();
                }
                catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
                {
                    Logger.Log(ex, $"Read-only open of history index failed at {historyRoot}");
                }
            }
            if (!hasFiles) return null;
            var memDb = new ProjectHistoryIndexDatabase(historyRoot, readOnly: false, inMemory: true);
            var count = memDb.RebuildFromFiles(preferredCurrentId);
            if (count > 0)
            {
                Logger.Log($"[History] Rebuilt in-memory read-only index ({count} nodes) from accessible history files under '{historyRoot}'.", "warn");
                recovered = true;
                return memDb;
            }
            memDb.Dispose();
            return null;
        }

        // Read-write mode
        Directory.CreateDirectory(historyRoot);
        if (hasDbFile)
        {
            try
            {
                var db = new ProjectHistoryIndexDatabase(historyRoot, readOnly: false);
                if (db.VerifyIntegrity())
                {
                    if (db.GetNodeCount() == 0 && hasFiles)
                    {
                        var rebuilt = db.RebuildFromFiles(preferredCurrentId);
                        if (rebuilt > 0)
                        {
                            MarkMigratedIfNoLegacySlots(historyRoot, db);
                            Logger.Log($"[History] Index was empty; rebuilt {rebuilt} nodes from accessible history files under '{historyRoot}'.", "warn");
                            recovered = true;
                        }
                    }
                    return db;
                }
                db.Dispose();
            }
            catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
            {
                Logger.Log(ex, $"History index corrupted or inaccessible at {historyRoot}; attempting automatic rebuild");
            }

            if (hasFiles)
            {
                BackupOrDeleteCorruptIndex(historyRoot);
                var rebuiltDb = new ProjectHistoryIndexDatabase(historyRoot, readOnly: false);
                var count = rebuiltDb.RebuildFromFiles(preferredCurrentId);
                MarkMigratedIfNoLegacySlots(historyRoot, rebuiltDb);
                Logger.Log($"[History] Automatically rebuilt corrupted index ({count} nodes) from accessible history files under '{historyRoot}'.", "warn");
                recovered = true;
                return rebuiltDb;
            }

            // No JSON files exist either; quarantine corrupt file and initialize a fresh empty index.
            BackupOrDeleteCorruptIndex(historyRoot);
            return new ProjectHistoryIndexDatabase(historyRoot, readOnly: false);
        }

        var freshDb = new ProjectHistoryIndexDatabase(historyRoot, readOnly: false);
        if (hasFiles)
        {
            var count = freshDb.RebuildFromFiles(preferredCurrentId);
            if (count > 0)
            {
                MarkMigratedIfNoLegacySlots(historyRoot, freshDb);
                Logger.Log($"[History] History index was missing; rebuilt {count} nodes from accessible history files under '{historyRoot}'.", "warn");
                recovered = true;
            }
        }
        return freshDb;
    }

    private static void MarkMigratedIfNoLegacySlots(string historyRoot, ProjectHistoryIndexDatabase db)
    {
        var projectRoot = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(historyRoot)));
        if (projectRoot is null) return;
        var slotsRoot = Path.Combine(projectRoot, "saveSlots");
        if (!Directory.Exists(slotsRoot) || !Directory.EnumerateDirectories(slotsRoot, "slot_*").Any())
        {
            db.SetMeta(MetaMigrationState, "migrated");
            db.SetMeta(MetaMigrationCompletedAtUtc, FormatUtc(DateTime.UtcNow));
        }
    }

    private static void BackupOrDeleteCorruptIndex(string historyRoot)
    {
        var stamp = DateTime.UtcNow.ToString("yyyyMMddHHmmss");
        foreach (var suffix in new[] { "", "-wal", "-shm", "-journal" })
        {
            var src = Path.Combine(historyRoot, FileName + suffix);
            if (!File.Exists(src)) continue;
            var backup = Path.Combine(historyRoot, $"{FileName}.corrupt.{stamp}{suffix}");
            try
            {
                File.Move(src, backup, overwrite: true);
            }
            catch (Exception moveEx)
            {
                Logger.Log(moveEx, $"Backup corrupt history index file {src}; attempting delete");
                try { File.Delete(src); }
                catch (Exception delEx) { Logger.Log(delEx, $"Delete corrupt history index file {src}"); }
            }
        }
    }

    internal static bool IsIndexFile(string path)
    {
        var name = Path.GetFileName(path);
        return string.Equals(name, FileName, StringComparison.OrdinalIgnoreCase)
            || name.StartsWith(FileName + "-", StringComparison.OrdinalIgnoreCase);
    }

    internal SqliteConnection Open()
    {
        var connection = new SqliteConnection(_connectionString);
        try
        {
            connection.Open();
            if (!_readOnly)
            {
                using var command = Command(connection, "PRAGMA synchronous=NORMAL; PRAGMA foreign_keys=ON;");
                command.ExecuteNonQuery();
            }
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    internal void CheckpointWal()
    {
        if (_readOnly || IsInMemory || !File.Exists(DatabasePath)) return;
        using var connection = Open();
        using var command = Command(connection, "PRAGMA wal_checkpoint(TRUNCATE);");
        command.ExecuteNonQuery();
    }

    private static SqliteCommand Command(SqliteConnection connection, string sql, params (string Name, object? Value)[] parameters)
        => Command(connection, null, sql, parameters);

    private static SqliteCommand Command(SqliteConnection connection, SqliteTransaction? tx, string sql, params (string Name, object? Value)[] parameters)
    {
        var command = connection.CreateCommand();
        command.Transaction = tx;
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return command;
    }

    private static void EnsureMeta(SqliteConnection connection, string key, string value)
    {
        using var cmd = Command(connection, "INSERT OR IGNORE INTO meta (key, value) VALUES ($k, $v);", ("$k", key), ("$v", value));
        cmd.ExecuteNonQuery();
    }

    private static void UpsertMeta(SqliteConnection connection, SqliteTransaction? tx, string key, string value)
    {
        using var cmd = Command(connection, tx,
            "INSERT INTO meta (key, value) VALUES ($k, $v) ON CONFLICT(key) DO UPDATE SET value = excluded.value;",
            ("$k", key), ("$v", value));
        cmd.ExecuteNonQuery();
    }

    private static string? GetMeta(SqliteConnection connection, SqliteTransaction? tx, string key)
    {
        using var cmd = Command(connection, tx, "SELECT value FROM meta WHERE key = $k;", ("$k", key));
        return cmd.ExecuteScalar() as string;
    }

    internal string? ReadMeta(string key)
    {
        using var connection = Open();
        return GetMeta(connection, null, key);
    }

    internal void SetMeta(string key, string value)
    {
        using var connection = Open();
        UpsertMeta(connection, null, key, value);
    }

    internal (Guid CurrentNodeId, Guid LastSnapshotId, DateTime LastSnapshotAtUtc, int PatchesSinceSnapshot, long NextSequence) ReadStateMeta()
    {
        using var connection = Open();
        var current = ParseGuid(GetMeta(connection, null, MetaCurrentNodeId));
        var lastSnap = ParseGuid(GetMeta(connection, null, MetaLastSnapshotId));
        var lastSnapAt = ParseUtc(GetMeta(connection, null, MetaLastSnapshotAtUtc));
        var patches = int.TryParse(GetMeta(connection, null, MetaPatchesSinceSnapshot), out var p) ? p : 0;
        var nextSeq = long.TryParse(GetMeta(connection, null, MetaNextSequence), out var s) && s > 0 ? s : 1L;
        return (current, lastSnap, lastSnapAt, patches, nextSeq);
    }

    internal void InsertNodeAndAdvanceMeta(HistoryIndexNode node, IReadOnlyCollection<Guid>? referencedVersionIds, bool isDirty,
        bool resetSnapshotCounters, bool updateCurrentPointer = true)
    {
        using var connection = Open();
        using var tx = connection.BeginTransaction();
        var seqText = GetMeta(connection, tx, MetaNextSequence);
        var sequence = long.TryParse(seqText, out var parsedSeq) && parsedSeq > 0 ? parsedSeq : 1L;
        node.Sequence = sequence;
        InsertNodeInternal(connection, tx, node);
        if (referencedVersionIds is not null)
        {
            foreach (var versionId in referencedVersionIds.Where(v => v != Guid.Empty).Distinct())
            {
                using var refCmd = Command(connection, tx,
                    "INSERT OR IGNORE INTO node_resource_refs (node_id, version_id) VALUES ($n, $v);",
                    ("$n", node.Id.ToString("D")), ("$v", versionId.ToString("D")));
                refCmd.ExecuteNonQuery();
            }
        }
        UpsertMeta(connection, tx, MetaNextSequence, (sequence + 1).ToString(CultureInfo.InvariantCulture));
        if (updateCurrentPointer)
        {
            UpsertMeta(connection, tx, MetaCurrentNodeId, node.Id.ToString("D"));
            InsertPointerInternal(connection, tx, node.Id, isDirty, DateTime.UtcNow);
        }
        if (resetSnapshotCounters || node.Kind == HistoryNodeKinds.Snapshot)
        {
            UpsertMeta(connection, tx, MetaLastSnapshotId, node.Id.ToString("D"));
            UpsertMeta(connection, tx, MetaLastSnapshotAtUtc, FormatUtc(node.SavedAtUtc));
            UpsertMeta(connection, tx, MetaPatchesSinceSnapshot, "0");
        }
        else
        {
            var currentPatches = int.TryParse(GetMeta(connection, tx, MetaPatchesSinceSnapshot), out var p) ? p : 0;
            UpsertMeta(connection, tx, MetaPatchesSinceSnapshot, (currentPatches + 1).ToString(CultureInfo.InvariantCulture));
        }
        tx.Commit();
    }

    internal void InsertNodeRaw(HistoryIndexNode node, IReadOnlyCollection<Guid>? referencedVersionIds = null)
    {
        using var connection = Open();
        using var tx = connection.BeginTransaction();
        InsertNodeInternal(connection, tx, node);
        if (referencedVersionIds is not null)
        {
            foreach (var versionId in referencedVersionIds.Where(v => v != Guid.Empty).Distinct())
            {
                using var refCmd = Command(connection, tx,
                    "INSERT OR IGNORE INTO node_resource_refs (node_id, version_id) VALUES ($n, $v);",
                    ("$n", node.Id.ToString("D")), ("$v", versionId.ToString("D")));
                refCmd.ExecuteNonQuery();
            }
        }
        tx.Commit();
    }

    internal void UpdateNodeFileHash(Guid id, long fileSizeBytes, string sha256)
    {
        using var connection = Open();
        using var cmd = Command(connection,
            "UPDATE nodes SET file_size_bytes = $size, sha256 = $hash WHERE id = $id;",
            ("$size", fileSizeBytes), ("$hash", sha256), ("$id", id.ToString("D")));
        cmd.ExecuteNonQuery();
    }

    internal void FinalizeMigrationMeta(Guid currentNodeId, Guid lastSnapshotId, DateTime lastSnapshotAtUtc,
        bool isDirty, long nextSequence, string tempBackupPath)
    {
        using var connection = Open();
        using var tx = connection.BeginTransaction();
        UpsertMeta(connection, tx, MetaCurrentNodeId, currentNodeId == Guid.Empty ? "" : currentNodeId.ToString("D"));
        UpsertMeta(connection, tx, MetaLastSnapshotId, lastSnapshotId == Guid.Empty ? "" : lastSnapshotId.ToString("D"));
        UpsertMeta(connection, tx, MetaLastSnapshotAtUtc, lastSnapshotAtUtc == default ? "" : FormatUtc(lastSnapshotAtUtc));
        UpsertMeta(connection, tx, MetaPatchesSinceSnapshot, "0");
        UpsertMeta(connection, tx, MetaNextSequence, Math.Max(1, nextSequence).ToString(CultureInfo.InvariantCulture));
        UpsertMeta(connection, tx, MetaMigrationState, "migrated");
        UpsertMeta(connection, tx, MetaMigrationTempPath, tempBackupPath);
        UpsertMeta(connection, tx, MetaMigrationCompletedAtUtc, FormatUtc(DateTime.UtcNow));
        if (currentNodeId != Guid.Empty)
            InsertPointerInternal(connection, tx, currentNodeId, isDirty, DateTime.UtcNow);
        tx.Commit();
    }

    internal HistoryPointerRecord RecordPointer(Guid nodeId, bool isDirty)
    {
        var now = DateTime.UtcNow;
        using var connection = Open();
        using var tx = connection.BeginTransaction();
        var seq = InsertPointerInternal(connection, tx, nodeId, isDirty, now);
        UpsertMeta(connection, tx, MetaCurrentNodeId, nodeId == Guid.Empty ? "" : nodeId.ToString("D"));
        tx.Commit();
        return new HistoryPointerRecord { Sequence = seq, NodeId = nodeId, IsDirty = isDirty, UpdatedAtUtc = now };
    }

    private static long InsertPointerInternal(SqliteConnection connection, SqliteTransaction tx, Guid nodeId, bool isDirty, DateTime utcNow)
    {
        using var cmd = Command(connection, tx,
            "INSERT INTO pointers (node_id, is_dirty, updated_at_utc) VALUES ($n, $d, $t); SELECT last_insert_rowid();",
            ("$n", nodeId.ToString("D")), ("$d", isDirty ? 1 : 0), ("$t", FormatUtc(utcNow)));
        var seq = Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
        using var prune = Command(connection, tx,
            "DELETE FROM pointers WHERE sequence < (SELECT MAX(sequence) - 16 FROM pointers);");
        prune.ExecuteNonQuery();
        return seq;
    }

    internal List<HistoryPointerRecord> ReadPointers(int limit = 16)
    {
        using var connection = Open();
        using var cmd = Command(connection,
            "SELECT sequence, node_id, is_dirty, updated_at_utc FROM pointers ORDER BY sequence DESC LIMIT $lim;",
            ("$lim", limit));
        var list = new List<HistoryPointerRecord>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var raw = reader.IsDBNull(1) ? null : reader.GetString(1);
            if (!Guid.TryParse(raw, out var id)) continue;
            list.Add(new HistoryPointerRecord
            {
                Sequence = reader.GetInt64(0),
                NodeId = id,
                IsDirty = reader.GetInt64(2) != 0,
                UpdatedAtUtc = ParseUtc(reader.GetString(3))
            });
        }
        return list;
    }

    internal HistoryIndexNode? GetNode(Guid id)
    {
        if (id == Guid.Empty) return null;
        using var connection = Open();
        using var cmd = Command(connection, "SELECT * FROM nodes WHERE id = $id;", ("$id", id.ToString("D")));
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? ReadNode(reader) : null;
    }

    internal List<HistoryIndexNode> GetAllNodes()
    {
        using var connection = Open();
        using var cmd = Command(connection, "SELECT * FROM nodes ORDER BY saved_at_utc DESC, id DESC;");
        var result = new List<HistoryIndexNode>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) result.Add(ReadNode(reader));
        return result;
    }

    internal List<HistoryIndexNode> GetChildren(Guid parentId)
    {
        using var connection = Open();
        using var cmd = Command(connection,
            parentId == Guid.Empty
                ? "SELECT * FROM nodes WHERE parent_id IS NULL OR parent_id = '' OR parent_id = '00000000-0000-0000-0000-000000000000' OR NOT EXISTS (SELECT 1 FROM nodes p WHERE p.id = nodes.parent_id) ORDER BY saved_at_utc DESC, id DESC;"
                : "SELECT * FROM nodes WHERE parent_id = $p ORDER BY saved_at_utc DESC, id DESC;",
            ("$p", parentId.ToString("D")));
        var result = new List<HistoryIndexNode>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) result.Add(ReadNode(reader));
        return result;
    }

    internal int GetChildrenCount(Guid parentId)
    {
        if (parentId == Guid.Empty) return 0;
        using var connection = Open();
        using var cmd = Command(connection, "SELECT COUNT(1) FROM nodes WHERE parent_id = $p;", ("$p", parentId.ToString("D")));
        return Convert.ToInt32(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    internal int GetNodeCount()
    {
        using var connection = Open();
        using var cmd = Command(connection, "SELECT COUNT(1) FROM nodes;");
        return Convert.ToInt32(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    internal Guid? GetPrevious(Guid id)
    {
        if (id == Guid.Empty) return null;
        var node = GetNode(id);
        if (node is null) return null;
        if (node.ParentId == Guid.Empty) return Guid.Empty;
        return GetNode(node.ParentId) is null ? Guid.Empty : node.ParentId;
    }

    internal Guid GetNext(Guid id)
    {
        var children = GetChildren(id);
        return children.Count > 0 ? children[0].Id : Guid.Empty;
    }

    internal void RegisterResourceVersion(ResourceVersionRecord record)
    {
        using var connection = Open();
        using var cmd = Command(connection, """
            INSERT INTO resource_versions
                (version_id, resource_id, kind, content_hash, entry_kind, live_rel_path, archive_rel_path, location_state, ref_count, created_at_utc)
            VALUES ($vid, $rid, $kind, $hash, $ek, $live, $arch, $state, $ref, $at)
            ON CONFLICT(version_id) DO UPDATE SET
                live_rel_path = excluded.live_rel_path,
                archive_rel_path = excluded.archive_rel_path,
                location_state = excluded.location_state;
            """,
            ("$vid", record.VersionId.ToString("D")),
            ("$rid", record.ResourceId.ToString("D")),
            ("$kind", record.Kind),
            ("$hash", record.ContentHash),
            ("$ek", record.EntryKind),
            ("$live", record.LiveRelPath),
            ("$arch", record.ArchiveRelPath),
            ("$state", record.LocationState),
            ("$ref", record.RefCount),
            ("$at", FormatUtc(record.CreatedAtUtc)));
        cmd.ExecuteNonQuery();
    }

    internal void UpdateResourceVersionLocation(Guid versionId, string locationState, string? archiveRelPath = null, string? liveRelPath = null)
    {
        using var connection = Open();
        using var cmd = Command(connection, """
            UPDATE resource_versions
            SET location_state = $state,
                archive_rel_path = COALESCE($arch, archive_rel_path),
                live_rel_path = COALESCE($live, live_rel_path)
            WHERE version_id = $vid;
            """,
            ("$state", locationState),
            ("$arch", archiveRelPath),
            ("$live", liveRelPath),
            ("$vid", versionId.ToString("D")));
        cmd.ExecuteNonQuery();
    }

    internal ResourceVersionRecord? GetResourceVersion(Guid versionId)
    {
        if (versionId == Guid.Empty) return null;
        using var connection = Open();
        using var cmd = Command(connection, "SELECT * FROM resource_versions WHERE version_id = $vid;", ("$vid", versionId.ToString("D")));
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? ReadResourceVersion(reader) : null;
    }

    internal List<ResourceVersionRecord> GetLiveResourceVersions()
    {
        using var connection = Open();
        using var cmd = Command(connection, "SELECT * FROM resource_versions WHERE location_state = 'live';");
        var list = new List<ResourceVersionRecord>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) list.Add(ReadResourceVersion(reader));
        return list;
    }

    internal List<ResourceVersionRecord> GetUnreferencedArchivedResourceVersions()
    {
        using var connection = Open();
        using var cmd = Command(connection, """
            SELECT rv.* FROM resource_versions rv
            LEFT JOIN node_resource_refs nrr ON nrr.version_id = rv.version_id
            WHERE rv.location_state = 'archived' AND nrr.version_id IS NULL;
            """);
        var list = new List<ResourceVersionRecord>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) list.Add(ReadResourceVersion(reader));
        return list;
    }

    internal void DeleteResourceVersion(Guid versionId)
    {
        using var connection = Open();
        using var cmd = Command(connection, "DELETE FROM resource_versions WHERE version_id = $vid;", ("$vid", versionId.ToString("D")));
        cmd.ExecuteNonQuery();
    }

    internal void ReplaceNodeWithSnapshot(HistoryIndexNode updatedSnapshotNode, IReadOnlyCollection<Guid>? referencedVersionIds = null)
    {
        using var connection = Open();
        using var tx = connection.BeginTransaction();
        using var cmd = Command(connection, tx, """
            UPDATE nodes SET
                kind = 'snapshot',
                base_snapshot_id = $id,
                relative_path = $path,
                snapshot_reason = $reason,
                file_size_bytes = $size,
                sha256 = $hash
            WHERE id = $id;
            """,
            ("$id", updatedSnapshotNode.Id.ToString("D")),
            ("$path", updatedSnapshotNode.RelativePath),
            ("$reason", updatedSnapshotNode.SnapshotReason),
            ("$size", updatedSnapshotNode.FileSizeBytes),
            ("$hash", updatedSnapshotNode.Sha256));
        cmd.ExecuteNonQuery();
        if (referencedVersionIds is not null)
        {
            using var del = Command(connection, tx, "DELETE FROM node_resource_refs WHERE node_id = $n;", ("$n", updatedSnapshotNode.Id.ToString("D")));
            del.ExecuteNonQuery();
            foreach (var vid in referencedVersionIds.Where(v => v != Guid.Empty).Distinct())
            {
                using var ins = Command(connection, tx,
                    "INSERT OR IGNORE INTO node_resource_refs (node_id, version_id) VALUES ($n, $v);",
                    ("$n", updatedSnapshotNode.Id.ToString("D")), ("$v", vid.ToString("D")));
                ins.ExecuteNonQuery();
            }
        }
        tx.Commit();
    }

    internal void ReparentAndRebase(Guid nodeId, Guid newParentId, Guid newBaseSnapshotId)
    {
        using var connection = Open();
        using var cmd = Command(connection,
            "UPDATE nodes SET parent_id = $p, base_snapshot_id = $b WHERE id = $id;",
            ("$p", newParentId == Guid.Empty ? null : newParentId.ToString("D")),
            ("$b", newBaseSnapshotId.ToString("D")),
            ("$id", nodeId.ToString("D")));
        cmd.ExecuteNonQuery();
    }

    internal void UpdateMappedProjectNode(Guid nodeId, Guid newProjectNodeId, Guid newBaseSnapshotId)
    {
        using var connection = Open();
        using var cmd = Command(connection,
            "UPDATE nodes SET project_node_id = $proj, base_snapshot_id = $b WHERE id = $id;",
            ("$proj", newProjectNodeId == Guid.Empty ? string.Empty : newProjectNodeId.ToString("D")),
            ("$b", newBaseSnapshotId.ToString("D")),
            ("$id", nodeId.ToString("D")));
        cmd.ExecuteNonQuery();
    }

    internal void UpdateBaseSnapshot(Guid nodeId, Guid newBaseSnapshotId)
    {
        using var connection = Open();
        using var cmd = Command(connection,
            "UPDATE nodes SET base_snapshot_id = $b WHERE id = $id;",
            ("$b", newBaseSnapshotId.ToString("D")),
            ("$id", nodeId.ToString("D")));
        cmd.ExecuteNonQuery();
    }

    internal void DeleteNodeRecord(Guid id)
    {
        using var connection = Open();
        using var tx = connection.BeginTransaction();
        using (var refs = Command(connection, tx, "DELETE FROM node_resource_refs WHERE node_id = $id;", ("$id", id.ToString("D"))))
            refs.ExecuteNonQuery();
        using (var node = Command(connection, tx, "DELETE FROM nodes WHERE id = $id;", ("$id", id.ToString("D"))))
            node.ExecuteNonQuery();
        tx.Commit();
    }

    internal int RebuildFromFiles(Guid preferredCurrentId)
    {
        // Restore live resource_versions entries for resources discovered in accessible snapshots when files exist on disk.
        var projectRoot = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(HistoryRoot)));
        var files = new List<string>();
        if (Directory.Exists(HistoryRoot))
        {
            foreach (var f in EnumerateAccessibleJsonFiles(HistoryRoot))
                files.Add(f);
            files.Sort(StringComparer.OrdinalIgnoreCase);
        }

        var discovered = new Dictionary<Guid, (HistoryIndexNode Node, List<Guid> ResourceRefs, List<ResourceHistoryEntry>? SnapshotResources)>();
        foreach (var file in files)
        {
            var name = Path.GetFileName(file);
            if (!name.StartsWith("snapshot_", StringComparison.OrdinalIgnoreCase)
                && !name.StartsWith("patch_", StringComparison.OrdinalIgnoreCase)
                && !name.StartsWith("mapping_", StringComparison.OrdinalIgnoreCase))
                continue;
            try
            {
                var bytes = File.ReadAllBytes(file);
                var sha = ProjectHistoryPatchCodec.ComputeSha256(bytes);
                var rel = Path.GetRelativePath(HistoryRoot, file).Replace('\\', '/');
                using var doc = JsonDocument.Parse(bytes);
                var root = doc.RootElement;
                var kind = root.TryGetProperty("Kind", out var kindProp) ? kindProp.GetString() ?? "" : "";
                if (kind == HistoryNodeKinds.Snapshot)
                {
                    var snap = JsonSerializer.Deserialize<HistorySnapshotDocument>(bytes, ProjectPersistenceService.Options);
                    if (snap is null || snap.Id == Guid.Empty) continue;
                    var refs = CollectResourceRefs(snap.Resources);
                    discovered[snap.Id] = (new HistoryIndexNode
                    {
                        Id = snap.Id, ParentId = snap.ParentId, Kind = HistoryNodeKinds.Snapshot, BaseSnapshotId = snap.Id,
                        RelativePath = rel, SavedAtUtc = EnsureUtc(snap.SavedAtUtc), SavedAtLocal = snap.SavedAtLocal,
                        ChangeReason = snap.ChangeReason, DetailedChangeReason = snap.DetailedChangeReason,
                        Operator = snap.Operator, OperatorDetailName = snap.OperatorDetailName,
                        ChangedByUser = snap.ChangedByUser, ChangedByUserName = snap.ChangedByUserDisplayName,
                        RpcDomain = snap.RpcDomain, RpcOperation = snap.RpcOperation, SnapshotReason = snap.SnapshotReason,
                        ClipCount = snap.ClipCount, SoundtrackCount = snap.SoundtrackCount,
                        AssetCount = snap.AssetCount, ResourceCount = snap.ResourceCount,
                        Duration = snap.Duration, AudioDuration = snap.AudioDuration,
                        FileSizeBytes = bytes.Length, Sha256 = sha
                    }, refs, snap.Resources);
                }
                else if (kind == HistoryNodeKinds.Patch)
                {
                    var patch = JsonSerializer.Deserialize<HistoryPatchDocument>(bytes, ProjectPersistenceService.Options);
                    if (patch is null || patch.Id == Guid.Empty) continue;
                    var refs = ProjectHistoryPatchCodec.CollectResourceRefs(patch.Forward, patch.BeforeValues);
                    discovered[patch.Id] = (new HistoryIndexNode
                    {
                        Id = patch.Id, ParentId = patch.ParentId, Kind = HistoryNodeKinds.Patch, BaseSnapshotId = patch.BaseSnapshotId,
                        RelativePath = rel, SavedAtUtc = EnsureUtc(patch.SavedAtUtc), SavedAtLocal = patch.SavedAtLocal,
                        ChangeReason = patch.ChangeReason, DetailedChangeReason = patch.DetailedChangeReason,
                        Operator = patch.Operator, OperatorDetailName = patch.OperatorDetailName,
                        ChangedByUser = patch.ChangedByUser, ChangedByUserName = patch.ChangedByUserDisplayName,
                        RpcDomain = patch.RpcDomain, RpcOperation = patch.RpcOperation,
                        ClipCount = patch.ClipCount, SoundtrackCount = patch.SoundtrackCount,
                        AssetCount = patch.AssetCount, ResourceCount = patch.ResourceCount,
                        Duration = patch.Duration, AudioDuration = patch.AudioDuration,
                        FileSizeBytes = bytes.Length, Sha256 = sha
                    }, refs, null);
                }
                else if (kind == HistoryNodeKinds.Mapping)
                {
                    var mapping = JsonSerializer.Deserialize<HistoryMappingSnapshotDocument>(bytes, ProjectPersistenceService.Options);
                    if (mapping is null || mapping.Id == Guid.Empty) continue;
                    discovered[mapping.Id] = (new HistoryIndexNode
                    {
                        Id = mapping.Id, ParentId = mapping.ParentId, Kind = HistoryNodeKinds.Mapping,
                        BaseSnapshotId = mapping.BaseSnapshotId,
                        ProjectNodeId = mapping.ProjectNodeId,
                        ResourceHistoryNodeId = mapping.ResourceHistoryNodeId,
                        RelativePath = rel, SavedAtUtc = EnsureUtc(mapping.SavedAtUtc), SavedAtLocal = mapping.SavedAtLocal,
                        ChangeReason = mapping.ChangeReason, DetailedChangeReason = mapping.DetailedChangeReason,
                        Operator = mapping.Operator, OperatorDetailName = mapping.OperatorDetailName,
                        ChangedByUser = mapping.ChangedByUser, ChangedByUserName = mapping.ChangedByUserDisplayName,
                        RpcDomain = mapping.RpcDomain, RpcOperation = mapping.RpcOperation,
                        ClipCount = mapping.ClipCount, SoundtrackCount = mapping.SoundtrackCount,
                        AssetCount = mapping.AssetCount, ResourceCount = mapping.ResourceCount,
                        Duration = mapping.Duration, AudioDuration = mapping.AudioDuration,
                        FileSizeBytes = bytes.Length, Sha256 = sha
                    }, [], null);
                }
            }
            catch (Exception ex)
            {
                Logger.Log(ex, $"Rebuild history skipped invalid file {file}");
            }
        }

        // Order oldest-first and repair base snapshot pointers where possible.
        var ordered = discovered.Values.OrderBy(x => x.Node.SavedAtUtc).ThenBy(x => x.Node.Id).ToList();
        using var connection = Open();
        using var tx = connection.BeginTransaction();
        using (var clearRefs = Command(connection, tx, "DELETE FROM node_resource_refs;")) clearRefs.ExecuteNonQuery();
        using (var clearNodes = Command(connection, tx, "DELETE FROM nodes;")) clearNodes.ExecuteNonQuery();

        long seq = 1;
        HistoryIndexNode? lastSnap = null;
        HistoryIndexNode? latestNode = null;
        foreach (var (node, refs, _) in ordered)
        {
            if (node.Kind == HistoryNodeKinds.Snapshot)
            {
                node.BaseSnapshotId = node.Id;
                lastSnap = node;
            }
            else if (node.BaseSnapshotId == Guid.Empty || !discovered.ContainsKey(node.BaseSnapshotId))
            {
                var cursor = node.ParentId;
                var visited = new HashSet<Guid>();
                while (cursor != Guid.Empty && visited.Add(cursor) && discovered.TryGetValue(cursor, out var parent))
                {
                    if (parent.Node.Kind == HistoryNodeKinds.Snapshot)
                    {
                        node.BaseSnapshotId = parent.Node.Id;
                        break;
                    }
                    cursor = parent.Node.ParentId;
                }
            }
            node.Sequence = seq++;
            InsertNodeInternal(connection, tx, node);
            foreach (var vid in refs)
            {
                using var refCmd = Command(connection, tx,
                    "INSERT OR IGNORE INTO node_resource_refs (node_id, version_id) VALUES ($n, $v);",
                    ("$n", node.Id.ToString("D")), ("$v", vid.ToString("D")));
                refCmd.ExecuteNonQuery();
            }
            latestNode = node;
        }

        var currentId = preferredCurrentId != Guid.Empty && discovered.ContainsKey(preferredCurrentId)
            ? preferredCurrentId : latestNode?.Id ?? Guid.Empty;
        UpsertMeta(connection, tx, MetaNextSequence, seq.ToString(CultureInfo.InvariantCulture));
        if (currentId != Guid.Empty)
        {
            UpsertMeta(connection, tx, MetaCurrentNodeId, currentId.ToString("D"));
            InsertPointerInternal(connection, tx, currentId, false, DateTime.UtcNow);
        }
        if (lastSnap is not null)
        {
            UpsertMeta(connection, tx, MetaLastSnapshotId, lastSnap.Id.ToString("D"));
            UpsertMeta(connection, tx, MetaLastSnapshotAtUtc, FormatUtc(lastSnap.SavedAtUtc));
            int patchCount = 0;
            var cursor = currentId;
            var seen = new HashSet<Guid>();
            while (cursor != Guid.Empty && seen.Add(cursor) && discovered.TryGetValue(cursor, out var entry)
                && entry.Node.Kind == HistoryNodeKinds.Patch)
            {
                patchCount++;
                cursor = entry.Node.ParentId;
            }
            UpsertMeta(connection, tx, MetaPatchesSinceSnapshot, patchCount.ToString(CultureInfo.InvariantCulture));
        }
        tx.Commit();

        // Best-effort re-registration of live resource_versions referenced by the current/latest snapshot.
        if (projectRoot is not null && currentId != Guid.Empty && discovered.TryGetValue(currentId, out var curDisc)
            && curDisc.SnapshotResources is { Count: > 0 } resList)
        {
            var resourcesRoot = ProjectResourceService.GetProjectResourcesRoot(projectRoot);
            var nowUtc = DateTime.UtcNow;
            var nowLocal = nowUtc.ToLocalTime();
            foreach (var entry in resList)
            {
                if (entry.External || string.IsNullOrEmpty(entry.Directory)) continue;
                var liveDir = Path.Combine(resourcesRoot, entry.Directory.Replace('/', Path.DirectorySeparatorChar));
                if (entry.VersionId != Guid.Empty && Directory.Exists(liveDir) && GetResourceVersion(entry.VersionId) is null)
                {
                    ProjectHistoryResourceFiles.RegisterLiveDirectory(this, entry.Id, entry.Kind, entry.ContentHash,
                        entry.Directory, nowUtc, nowLocal, entry.VersionId);
                }
                var livePrev = Path.Combine(liveDir, "preview.png");
                if (entry.HasPreview && entry.PreviewVersionId != Guid.Empty && File.Exists(livePrev) && GetResourceVersion(entry.PreviewVersionId) is null)
                {
                    ProjectHistoryResourceFiles.RegisterLivePreview(this, entry.Id, entry.Kind, entry.ContentHash,
                        $"{entry.Directory.Replace('\\', '/')}/preview.png", nowUtc, nowLocal, entry.PreviewVersionId);
                }
            }
        }
        return ordered.Count;
    }

    private static IEnumerable<string> EnumerateAccessibleJsonFiles(string root)
    {
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            var current = pending.Pop();
            if (IsUnderFilesDirectory(root, current + Path.DirectorySeparatorChar)) continue;
            IEnumerable<string> subDirs;
            try { subDirs = Directory.EnumerateDirectories(current).ToList(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Logger.Log(ex, $"Rebuild history skipped inaccessible directory {current}");
                continue;
            }
            foreach (var sub in subDirs)
            {
                if (!string.Equals(Path.GetFileName(sub), "files", StringComparison.OrdinalIgnoreCase)
                    || !string.Equals(Path.GetFullPath(current), Path.GetFullPath(root),
                        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                    pending.Push(sub);
            }
            IEnumerable<string> files;
            try { files = Directory.EnumerateFiles(current, "*.json").ToList(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Logger.Log(ex, $"Rebuild history skipped inaccessible directory files {current}");
                continue;
            }
            foreach (var file in files)
                yield return file;
        }
    }

    internal static bool IsUnderFilesDirectory(string historyRoot, string path)
    {
        var filesRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(historyRoot, "files"))) + Path.DirectorySeparatorChar;
        var full = Path.GetFullPath(path);
        return full.StartsWith(filesRoot, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    }

    internal static List<Guid> CollectResourceRefs(IEnumerable<ResourceHistoryEntry>? entries)
        => entries is null
            ? []
            : entries.SelectMany(r => new[] { r.VersionId, r.PreviewVersionId }).Where(v => v != Guid.Empty).Distinct().ToList();

    private static void InsertNodeInternal(SqliteConnection connection, SqliteTransaction tx, HistoryIndexNode node)
    {
        using var cmd = Command(connection, tx, """
            INSERT INTO nodes (
                id, parent_id, kind, base_snapshot_id, project_node_id, resource_node_id, relative_path, saved_at_utc, saved_at_local,
                change_reason, detailed_change_reason, operator, operator_detail_name,
                changed_by_user, changed_by_user_name, rpc_domain, rpc_operation, snapshot_reason,
                clip_count, soundtrack_count, asset_count, resource_count, duration, audio_duration,
                file_size_bytes, sha256, sequence
            ) VALUES (
                $id, $parent, $kind, $base, $projNode, $resNode, $path, $utc, $local,
                $reason, $detail, $op, $opName,
                $uid, $uname, $dom, $rpcOp, $snapReason,
                $cc, $sc, $ac, $rc, $dur, $adur,
                $size, $hash, $seq
            );
            """,
            ("$id", node.Id.ToString("D")),
            ("$parent", node.ParentId == Guid.Empty ? null : node.ParentId.ToString("D")),
            ("$kind", node.Kind),
            ("$base", node.BaseSnapshotId.ToString("D")),
            ("$projNode", node.ProjectNodeId == Guid.Empty ? string.Empty : node.ProjectNodeId.ToString("D")),
            ("$resNode", node.ResourceHistoryNodeId == Guid.Empty ? string.Empty : node.ResourceHistoryNodeId.ToString("D")),
            ("$path", node.RelativePath),
            ("$utc", FormatUtc(node.SavedAtUtc)),
            ("$local", FormatLocal(node.SavedAtLocal)),
            ("$reason", node.ChangeReason ?? string.Empty),
            ("$detail", node.DetailedChangeReason ?? string.Empty),
            ("$op", (int)node.Operator),
            ("$opName", node.OperatorDetailName ?? string.Empty),
            ("$uid", node.ChangedByUser == Guid.Empty ? string.Empty : node.ChangedByUser.ToString("D")),
            ("$uname", node.ChangedByUserName ?? string.Empty),
            ("$dom", node.RpcDomain ?? string.Empty),
            ("$rpcOp", node.RpcOperation ?? string.Empty),
            ("$snapReason", node.SnapshotReason ?? string.Empty),
            ("$cc", node.ClipCount),
            ("$sc", node.SoundtrackCount),
            ("$ac", node.AssetCount),
            ("$rc", node.ResourceCount),
            ("$dur", (long)node.Duration),
            ("$adur", (long)node.AudioDuration),
            ("$size", node.FileSizeBytes),
            ("$hash", node.Sha256 ?? string.Empty),
            ("$seq", node.Sequence));
        cmd.ExecuteNonQuery();
    }

    private static HistoryIndexNode ReadNode(SqliteDataReader r) => new()
    {
        Id = ParseGuid(r.GetString(0)),
        ParentId = r.IsDBNull(1) ? Guid.Empty : ParseGuid(r.GetString(1)),
        Kind = r.GetString(2),
        BaseSnapshotId = ParseGuid(r.GetString(3)),
        ProjectNodeId = r.IsDBNull(4) ? Guid.Empty : ParseGuid(r.GetString(4)),
        ResourceHistoryNodeId = r.IsDBNull(5) ? Guid.Empty : ParseGuid(r.GetString(5)),
        RelativePath = r.GetString(6),
        SavedAtUtc = ParseUtc(r.GetString(7)),
        SavedAtLocal = ParseLocal(r.GetString(8)),
        ChangeReason = r.GetString(9),
        DetailedChangeReason = r.GetString(10),
        Operator = (ClipChangeOperatorKind)r.GetInt32(11),
        OperatorDetailName = r.GetString(12),
        ChangedByUser = ParseGuid(r.GetString(13)),
        ChangedByUserName = r.GetString(14),
        RpcDomain = r.GetString(15),
        RpcOperation = r.GetString(16),
        SnapshotReason = r.GetString(17),
        ClipCount = r.GetInt32(18),
        SoundtrackCount = r.GetInt32(19),
        AssetCount = r.GetInt32(20),
        ResourceCount = r.GetInt32(21),
        Duration = (uint)Math.Max(0, r.GetInt64(22)),
        AudioDuration = (uint)Math.Max(0, r.GetInt64(23)),
        FileSizeBytes = r.GetInt64(24),
        Sha256 = r.GetString(25),
        Sequence = r.GetInt64(26)
    };

    private static ResourceVersionRecord ReadResourceVersion(SqliteDataReader r) => new()
    {
        VersionId = ParseGuid(r.GetString(0)),
        ResourceId = ParseGuid(r.GetString(1)),
        Kind = r.GetString(2),
        ContentHash = r.GetString(3),
        EntryKind = r.GetString(4),
        LiveRelPath = r.GetString(5),
        ArchiveRelPath = r.GetString(6),
        LocationState = r.GetString(7),
        RefCount = r.GetInt32(8),
        CreatedAtUtc = ParseUtc(r.GetString(9))
    };

    private static DateTime EnsureUtc(DateTime value)
        => value == default ? DateTime.UnixEpoch
            : value.Kind == DateTimeKind.Utc ? value
            : value.Kind == DateTimeKind.Local ? value.ToUniversalTime()
            : DateTime.SpecifyKind(value, DateTimeKind.Utc);

    internal static string FormatUtc(DateTime value) => EnsureUtc(value).ToString("O", CultureInfo.InvariantCulture);
    internal static string FormatLocal(DateTime value) => value == default ? "" : value.ToString("O", CultureInfo.InvariantCulture);

    internal static DateTime ParseUtc(string? text)
        => !string.IsNullOrWhiteSpace(text) && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dto)
            ? dto.UtcDateTime : default;

    internal static DateTime ParseLocal(string? text)
        => !string.IsNullOrWhiteSpace(text) && DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dt)
            ? dt : default;

    internal static Guid ParseGuid(string? text)
        => Guid.TryParse(text, out var id) ? id : Guid.Empty;
}
