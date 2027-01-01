using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using projectFrameCut.Shared;

namespace projectFrameCut.Editing;

internal sealed class ResourceHistoryIndexDatabase : IDisposable
{
    internal const string FileName = "index.sqlite";
    internal const string SchemaVersion = "1";
    internal const string MetaSchemaVersion = "schema_version";
    internal const string MetaEnabled = "enabled";
    internal const string MetaCurrentNodeId = "current_node_id";
    internal const string MetaNextSequence = "next_sequence";

    private const string SchemaSql = """
        CREATE TABLE IF NOT EXISTS meta (
            key   TEXT PRIMARY KEY,
            value TEXT NOT NULL
        );

        CREATE TABLE IF NOT EXISTS nodes (
            id                      TEXT PRIMARY KEY,
            parent_id               TEXT,
            kind                    TEXT NOT NULL CHECK (kind IN ('snapshot', 'patch')),
            relative_path           TEXT NOT NULL,
            saved_at_utc            TEXT NOT NULL,
            saved_at_local          TEXT NOT NULL,
            change_reason           TEXT NOT NULL DEFAULT '',
            detailed_change_reason  TEXT NOT NULL DEFAULT '',
            rpc_operation           TEXT NOT NULL DEFAULT '',
            rpc_parameters_summary  TEXT NOT NULL DEFAULT '',
            revision                INTEGER NOT NULL DEFAULT 0,
            resource_count          INTEGER NOT NULL DEFAULT 0,
            file_size_bytes         INTEGER NOT NULL DEFAULT 0,
            sha256                  TEXT NOT NULL DEFAULT '',
            sequence                INTEGER NOT NULL
        );

        CREATE INDEX IF NOT EXISTS idx_res_nodes_parent ON nodes(parent_id);
        CREATE INDEX IF NOT EXISTS idx_res_nodes_saved_at ON nodes(saved_at_utc DESC, id DESC);

        CREATE TABLE IF NOT EXISTS pointers (
            sequence        INTEGER PRIMARY KEY AUTOINCREMENT,
            node_id         TEXT NOT NULL,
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

        CREATE INDEX IF NOT EXISTS idx_res_versions_resource ON resource_versions(resource_id, entry_kind);

        CREATE TABLE IF NOT EXISTS node_resource_refs (
            node_id     TEXT NOT NULL,
            version_id  TEXT NOT NULL,
            PRIMARY KEY (node_id, version_id)
        );

        CREATE INDEX IF NOT EXISTS idx_res_node_refs_version ON node_resource_refs(version_id);
        """;

    private readonly string _connectionString;
    private readonly bool _readOnly;

    internal string HistoryRoot { get; }
    internal string DatabasePath { get; }

    internal ResourceHistoryIndexDatabase(string historyRoot, bool readOnly = false)
    {
        HistoryRoot = Path.GetFullPath(historyRoot);
        DatabasePath = Path.Combine(HistoryRoot, FileName);
        _readOnly = readOnly;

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
        }
    }

    public void Dispose()
    {
    }

    internal static bool Exists(string historyRoot) => File.Exists(Path.Combine(historyRoot, FileName));

    internal static bool IsEnabledOnDisk(string historyRoot)
    {
        if (!Exists(historyRoot)) return false;
        try
        {
            using var db = new ResourceHistoryIndexDatabase(historyRoot, readOnly: true);
            if (!db.VerifyIntegrity()) return false;
            return string.Equals(db.ReadMeta(MetaEnabled), "true", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
        {
            Logger.Log(ex, $"Check resource history enabled flag at {historyRoot}");
            return false;
        }
    }

    internal bool VerifyIntegrity()
    {
        try
        {
            using var connection = Open();
            using var check = Command(connection, "PRAGMA quick_check;");
            return string.Equals(check.ExecuteScalar() as string, "ok", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            Logger.Log(ex, $"Resource history index integrity check failed for {DatabasePath}");
            return false;
        }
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
        if (_readOnly || !File.Exists(DatabasePath)) return;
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

    internal Guid ReadCurrentNodeId()
    {
        using var connection = Open();
        return ProjectHistoryIndexDatabase.ParseGuid(GetMeta(connection, null, MetaCurrentNodeId));
    }

    internal void InsertNodeAndAdvanceMeta(ResourceHistoryIndexNode node, IReadOnlyCollection<Guid>? referencedVersionIds, bool updateCurrentPointer = true)
    {
        using var connection = Open();
        using var tx = connection.BeginTransaction();
        var seqText = GetMeta(connection, tx, MetaNextSequence);
        var sequence = long.TryParse(seqText, out var parsedSeq) && parsedSeq > 0 ? parsedSeq : 1L;
        node.Sequence = sequence;
        InsertNodeInternal(connection, tx, node);
        if (referencedVersionIds is not null)
        {
            foreach (var vid in referencedVersionIds.Where(v => v != Guid.Empty).Distinct())
            {
                using var refCmd = Command(connection, tx,
                    "INSERT OR IGNORE INTO node_resource_refs (node_id, version_id) VALUES ($n, $v);",
                    ("$n", node.Id.ToString("D")), ("$v", vid.ToString("D")));
                refCmd.ExecuteNonQuery();
            }
        }
        UpsertMeta(connection, tx, MetaNextSequence, (sequence + 1).ToString(CultureInfo.InvariantCulture));
        if (updateCurrentPointer)
        {
            UpsertMeta(connection, tx, MetaCurrentNodeId, node.Id.ToString("D"));
            InsertPointerInternal(connection, tx, node.Id, DateTime.UtcNow);
        }
        tx.Commit();
    }

    internal ResourceHistoryPointerRecord RecordPointer(Guid nodeId)
    {
        var now = DateTime.UtcNow;
        using var connection = Open();
        using var tx = connection.BeginTransaction();
        var seq = InsertPointerInternal(connection, tx, nodeId, now);
        UpsertMeta(connection, tx, MetaCurrentNodeId, nodeId == Guid.Empty ? "" : nodeId.ToString("D"));
        tx.Commit();
        return new ResourceHistoryPointerRecord { Sequence = seq, NodeId = nodeId, UpdatedAtUtc = now };
    }

    private static long InsertPointerInternal(SqliteConnection connection, SqliteTransaction tx, Guid nodeId, DateTime utcNow)
    {
        using var cmd = Command(connection, tx,
            "INSERT INTO pointers (node_id, updated_at_utc) VALUES ($n, $t); SELECT last_insert_rowid();",
            ("$n", nodeId.ToString("D")), ("$t", ProjectHistoryIndexDatabase.FormatUtc(utcNow)));
        var seq = Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
        using var prune = Command(connection, tx,
            "DELETE FROM pointers WHERE sequence < (SELECT MAX(sequence) - 16 FROM pointers);");
        prune.ExecuteNonQuery();
        return seq;
    }

    internal ResourceHistoryIndexNode? GetNode(Guid id)
    {
        if (id == Guid.Empty) return null;
        using var connection = Open();
        using var cmd = Command(connection, "SELECT * FROM nodes WHERE id = $id;", ("$id", id.ToString("D")));
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? ReadNode(reader) : null;
    }

    internal List<ResourceHistoryIndexNode> GetAllNodes()
    {
        using var connection = Open();
        using var cmd = Command(connection, "SELECT * FROM nodes ORDER BY saved_at_utc DESC, id DESC;");
        var result = new List<ResourceHistoryIndexNode>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) result.Add(ReadNode(reader));
        return result;
    }

    internal List<ResourceHistoryIndexNode> GetChildren(Guid parentId)
    {
        using var connection = Open();
        using var cmd = Command(connection,
            parentId == Guid.Empty
                ? "SELECT * FROM nodes WHERE parent_id IS NULL OR parent_id = '' OR parent_id = '00000000-0000-0000-0000-000000000000' OR NOT EXISTS (SELECT 1 FROM nodes p WHERE p.id = nodes.parent_id) ORDER BY saved_at_utc DESC, id DESC;"
                : "SELECT * FROM nodes WHERE parent_id = $p ORDER BY saved_at_utc DESC, id DESC;",
            ("$p", parentId.ToString("D")));
        var result = new List<ResourceHistoryIndexNode>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) result.Add(ReadNode(reader));
        return result;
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

    internal void ReparentNode(Guid nodeId, Guid newParentId)
    {
        using var connection = Open();
        using var cmd = Command(connection,
            "UPDATE nodes SET parent_id = $p WHERE id = $id;",
            ("$p", newParentId == Guid.Empty ? null : newParentId.ToString("D")),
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
            ("$at", ProjectHistoryIndexDatabase.FormatUtc(record.CreatedAtUtc)));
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

    internal int RebuildFromFiles(Guid preferredCurrentId)
    {
        if (!Directory.Exists(HistoryRoot)) return 0;
        var files = new List<string>();
        foreach (var file in Directory.EnumerateFiles(HistoryRoot, "snapshot_*.json", SearchOption.AllDirectories))
        {
            if (ProjectHistoryIndexDatabase.IsUnderFilesDirectory(HistoryRoot, file)) continue;
            files.Add(file);
        }
        files.Sort(StringComparer.OrdinalIgnoreCase);

        var discovered = new List<(ResourceHistoryIndexNode Node, List<Guid> Refs)>();
        foreach (var file in files)
        {
            try
            {
                var bytes = File.ReadAllBytes(file);
                var snap = JsonSerializer.Deserialize<ResourceHistorySnapshotDocument>(bytes, ProjectPersistenceService.Options);
                if (snap is null || snap.Id == Guid.Empty) continue;
                var rel = Path.GetRelativePath(HistoryRoot, file).Replace('\\', '/');
                var sha = ProjectHistoryPatchCodec.ComputeSha256(bytes);
                var refs = ProjectHistoryIndexDatabase.CollectResourceRefs(snap.Resources);
                discovered.Add((new ResourceHistoryIndexNode
                {
                    Id = snap.Id,
                    ParentId = snap.ParentId,
                    Kind = ResourceHistoryNodeKinds.Snapshot,
                    RelativePath = rel,
                    SavedAtUtc = snap.SavedAtUtc,
                    SavedAtLocal = snap.SavedAtLocal,
                    ChangeReason = snap.ChangeReason,
                    DetailedChangeReason = snap.DetailedChangeReason,
                    RpcOperation = snap.RpcOperation,
                    RpcParametersSummary = snap.RpcParametersSummary,
                    Revision = snap.Revision,
                    ResourceCount = snap.ResourceCount,
                    FileSizeBytes = bytes.LongLength,
                    Sha256 = sha
                }, refs));
            }
            catch (Exception ex)
            {
                Logger.Log(ex, $"Rebuild resource history skipped invalid file {file}");
            }
        }

        discovered.Sort((a, b) =>
        {
            var cmp = a.Node.SavedAtUtc.CompareTo(b.Node.SavedAtUtc);
            return cmp != 0 ? cmp : a.Node.Id.CompareTo(b.Node.Id);
        });

        using var connection = Open();
        using var tx = connection.BeginTransaction();
        using (var clearRefs = Command(connection, tx, "DELETE FROM node_resource_refs;")) clearRefs.ExecuteNonQuery();
        using (var clearNodes = Command(connection, tx, "DELETE FROM nodes;")) clearNodes.ExecuteNonQuery();

        long seq = 1;
        Guid lastId = Guid.Empty;
        foreach (var (node, refs) in discovered)
        {
            node.Sequence = seq++;
            InsertNodeInternal(connection, tx, node);
            foreach (var vid in refs)
            {
                using var refCmd = Command(connection, tx,
                    "INSERT OR IGNORE INTO node_resource_refs (node_id, version_id) VALUES ($n, $v);",
                    ("$n", node.Id.ToString("D")), ("$v", vid.ToString("D")));
                refCmd.ExecuteNonQuery();
            }
            lastId = node.Id;
        }
        var currentId = preferredCurrentId != Guid.Empty && discovered.Any(d => d.Node.Id == preferredCurrentId)
            ? preferredCurrentId : lastId;
        UpsertMeta(connection, tx, MetaNextSequence, seq.ToString(CultureInfo.InvariantCulture));
        if (currentId != Guid.Empty)
        {
            UpsertMeta(connection, tx, MetaCurrentNodeId, currentId.ToString("D"));
            InsertPointerInternal(connection, tx, currentId, DateTime.UtcNow);
        }
        tx.Commit();
        return discovered.Count;
    }

    private static void InsertNodeInternal(SqliteConnection connection, SqliteTransaction tx, ResourceHistoryIndexNode node)
    {
        using var cmd = Command(connection, tx, """
            INSERT INTO nodes (
                id, parent_id, kind, relative_path, saved_at_utc, saved_at_local,
                change_reason, detailed_change_reason, rpc_operation, rpc_parameters_summary,
                revision, resource_count, file_size_bytes, sha256, sequence
            ) VALUES (
                $id, $parent, $kind, $path, $utc, $local,
                $reason, $detail, $rpcOp, $rpcSummary,
                $rev, $rc, $size, $hash, $seq
            );
            """,
            ("$id", node.Id.ToString("D")),
            ("$parent", node.ParentId == Guid.Empty ? null : node.ParentId.ToString("D")),
            ("$kind", node.Kind),
            ("$path", node.RelativePath),
            ("$utc", ProjectHistoryIndexDatabase.FormatUtc(node.SavedAtUtc)),
            ("$local", ProjectHistoryIndexDatabase.FormatLocal(node.SavedAtLocal)),
            ("$reason", node.ChangeReason ?? string.Empty),
            ("$detail", node.DetailedChangeReason ?? string.Empty),
            ("$rpcOp", node.RpcOperation ?? string.Empty),
            ("$rpcSummary", node.RpcParametersSummary ?? string.Empty),
            ("$rev", node.Revision),
            ("$rc", node.ResourceCount),
            ("$size", node.FileSizeBytes),
            ("$hash", node.Sha256 ?? string.Empty),
            ("$seq", node.Sequence));
        cmd.ExecuteNonQuery();
    }

    private static ResourceHistoryIndexNode ReadNode(SqliteDataReader r) => new()
    {
        Id = ProjectHistoryIndexDatabase.ParseGuid(r.GetString(0)),
        ParentId = r.IsDBNull(1) ? Guid.Empty : ProjectHistoryIndexDatabase.ParseGuid(r.GetString(1)),
        Kind = r.GetString(2),
        RelativePath = r.GetString(3),
        SavedAtUtc = ProjectHistoryIndexDatabase.ParseUtc(r.GetString(4)),
        SavedAtLocal = ProjectHistoryIndexDatabase.ParseLocal(r.GetString(5)),
        ChangeReason = r.GetString(6),
        DetailedChangeReason = r.GetString(7),
        RpcOperation = r.GetString(8),
        RpcParametersSummary = r.GetString(9),
        Revision = r.GetInt64(10),
        ResourceCount = r.GetInt32(11),
        FileSizeBytes = r.GetInt64(12),
        Sha256 = r.GetString(13),
        Sequence = r.GetInt64(14)
    };

    private static ResourceVersionRecord ReadResourceVersion(SqliteDataReader r) => new()
    {
        VersionId = ProjectHistoryIndexDatabase.ParseGuid(r.GetString(0)),
        ResourceId = ProjectHistoryIndexDatabase.ParseGuid(r.GetString(1)),
        Kind = r.GetString(2),
        ContentHash = r.GetString(3),
        EntryKind = r.GetString(4),
        LiveRelPath = r.GetString(5),
        ArchiveRelPath = r.GetString(6),
        LocationState = r.GetString(7),
        RefCount = r.GetInt32(8),
        CreatedAtUtc = ProjectHistoryIndexDatabase.ParseUtc(r.GetString(9))
    };
}
