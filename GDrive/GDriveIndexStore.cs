using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Data.Sqlite;

namespace xBackup.GDrive
{
    public sealed class RemoteDriveItem
    {
        public string Id { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string MimeType { get; set; } = string.Empty;
        public long Size { get; set; }
        public string Md5Checksum { get; set; } = string.Empty;
        public long ModifiedUtcTicks { get; set; }
        public string ParentId { get; set; } = "root";
        public bool Trashed { get; set; }

        public bool IsFolder => string.Equals(MimeType, "application/vnd.google-apps.folder", StringComparison.OrdinalIgnoreCase);
        public DateTime ModifiedUtc => ModifiedUtcTicks > 0 ? new DateTime(ModifiedUtcTicks, DateTimeKind.Utc) : DateTime.MinValue;
    }

    public sealed class SyncBaselineEntry
    {
        public string MappingKey { get; set; } = string.Empty;
        public string RelPath { get; set; } = string.Empty;
        public string RemoteId { get; set; } = string.Empty;
        public string Md5 { get; set; } = string.Empty;
        public long Size { get; set; }
        public long LocalMtimeUtcTicks { get; set; }
        public long RemoteMtimeUtcTicks { get; set; }
        public long SyncedUtcTicks { get; set; }
    }

    /// <summary>
    /// Persistent SQLite index for Google Drive remote metadata, Change API page tokens,
    /// and local file MD5 hash caching to eliminate redundant remote scans and uploads.
    /// </summary>
    public sealed class GDriveIndexStore : IDisposable
    {
        private readonly SqliteConnection _conn;
        private readonly object _lock = new();

        public GDriveIndexStore(string? dbPath = null)
        {
            string path = dbPath ?? GDriveSettings.IndexDbPath;
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                Directory.CreateDirectory(dir);

            _conn = new SqliteConnection($"Data Source={path}");
            _conn.Open();
            InitializeSchema();
        }

        private void InitializeSchema()
        {
            lock (_lock)
            {
                using var cmd = _conn.CreateCommand();
                cmd.CommandText = @"
PRAGMA journal_mode = WAL;
PRAGMA synchronous = NORMAL;

CREATE TABLE IF NOT EXISTS meta (
    key   TEXT PRIMARY KEY,
    value TEXT NOT NULL
);

CREATE TABLE IF NOT EXISTS remote_items (
    id                TEXT PRIMARY KEY,
    name              TEXT NOT NULL,
    mime_type         TEXT NOT NULL,
    size              INTEGER NOT NULL,
    md5               TEXT NOT NULL,
    modified_utc      INTEGER NOT NULL,
    parent_id         TEXT NOT NULL,
    trashed           INTEGER NOT NULL
);

CREATE INDEX IF NOT EXISTS idx_remote_parent ON remote_items(parent_id, trashed);
CREATE INDEX IF NOT EXISTS idx_remote_name ON remote_items(parent_id, name);

CREATE TABLE IF NOT EXISTS local_hash_cache (
    path              TEXT PRIMARY KEY,
    size              INTEGER NOT NULL,
    mtime_utc         INTEGER NOT NULL,
    md5               TEXT NOT NULL
);

CREATE TABLE IF NOT EXISTS sync_baseline (
    mapping_key       TEXT NOT NULL,
    rel_path          TEXT NOT NULL,
    remote_id         TEXT NOT NULL,
    md5               TEXT NOT NULL,
    size              INTEGER NOT NULL,
    local_mtime_utc   INTEGER NOT NULL,
    remote_mtime_utc  INTEGER NOT NULL,
    synced_utc        INTEGER NOT NULL,
    PRIMARY KEY (mapping_key, rel_path)
);

CREATE INDEX IF NOT EXISTS idx_baseline_mapping ON sync_baseline(mapping_key);";
                cmd.ExecuteNonQuery();
            }
        }

        public string? GetMeta(string key)
        {
            lock (_lock)
            {
                using var cmd = _conn.CreateCommand();
                cmd.CommandText = "SELECT value FROM meta WHERE key = $k LIMIT 1;";
                cmd.Parameters.AddWithValue("$k", key);
                var val = cmd.ExecuteScalar();
                return val == null || val == DBNull.Value ? null : val.ToString();
            }
        }

        public void SetMeta(string key, string value)
        {
            lock (_lock)
            {
                using var cmd = _conn.CreateCommand();
                cmd.CommandText = "INSERT INTO meta(key, value) VALUES($k, $v) ON CONFLICT(key) DO UPDATE SET value = excluded.value;";
                cmd.Parameters.AddWithValue("$k", key);
                cmd.Parameters.AddWithValue("$v", value);
                cmd.ExecuteNonQuery();
            }
        }

        public int GetRemoteItemCount()
        {
            lock (_lock)
            {
                using var cmd = _conn.CreateCommand();
                cmd.CommandText = "SELECT COUNT(*) FROM remote_items WHERE trashed = 0;";
                return Convert.ToInt32(cmd.ExecuteScalar());
            }
        }

        public void ReplaceAllRemoteItems(IEnumerable<RemoteDriveItem> items, string startPageToken, string rootFolderId)
        {
            lock (_lock)
            {
                using var tx = _conn.BeginTransaction();
                using (var del = _conn.CreateCommand())
                {
                    del.Transaction = tx;
                    del.CommandText = "DELETE FROM remote_items;";
                    del.ExecuteNonQuery();
                }

                using var ins = _conn.CreateCommand();
                ins.Transaction = tx;
                ins.CommandText = @"
INSERT INTO remote_items(id, name, mime_type, size, md5, modified_utc, parent_id, trashed)
VALUES($id, $name, $mime, $size, $md5, $mod, $parent, $trashed)
ON CONFLICT(id) DO UPDATE SET
    name = excluded.name,
    mime_type = excluded.mime_type,
    size = excluded.size,
    md5 = excluded.md5,
    modified_utc = excluded.modified_utc,
    parent_id = excluded.parent_id,
    trashed = excluded.trashed;";

                var pId = ins.Parameters.Add("$id", SqliteType.Text);
                var pName = ins.Parameters.Add("$name", SqliteType.Text);
                var pMime = ins.Parameters.Add("$mime", SqliteType.Text);
                var pSize = ins.Parameters.Add("$size", SqliteType.Integer);
                var pMd5 = ins.Parameters.Add("$md5", SqliteType.Text);
                var pMod = ins.Parameters.Add("$mod", SqliteType.Integer);
                var pParent = ins.Parameters.Add("$parent", SqliteType.Text);
                var pTrashed = ins.Parameters.Add("$trashed", SqliteType.Integer);

                foreach (var item in items)
                {
                    pId.Value = item.Id;
                    pName.Value = item.Name;
                    pMime.Value = item.MimeType;
                    pSize.Value = item.Size;
                    pMd5.Value = item.Md5Checksum;
                    pMod.Value = item.ModifiedUtcTicks;
                    pParent.Value = item.ParentId;
                    pTrashed.Value = item.Trashed ? 1 : 0;
                    ins.ExecuteNonQuery();
                }

                UpsertMetaInternal(tx, "start_page_token", startPageToken);
                UpsertMetaInternal(tx, "root_folder_id", rootFolderId);
                UpsertMetaInternal(tx, "last_full_scan_utc", DateTime.UtcNow.ToString("O"));
                tx.Commit();
            }
        }

        public void ApplyRemoteDeltas(IEnumerable<(string FileId, bool Removed, RemoteDriveItem? Item)> deltas, string newPageToken)
        {
            lock (_lock)
            {
                using var tx = _conn.BeginTransaction();

                using var del = _conn.CreateCommand();
                del.Transaction = tx;
                del.CommandText = "DELETE FROM remote_items WHERE id = $id;";
                var pDelId = del.Parameters.Add("$id", SqliteType.Text);

                using var ins = _conn.CreateCommand();
                ins.Transaction = tx;
                ins.CommandText = @"
INSERT INTO remote_items(id, name, mime_type, size, md5, modified_utc, parent_id, trashed)
VALUES($id, $name, $mime, $size, $md5, $mod, $parent, $trashed)
ON CONFLICT(id) DO UPDATE SET
    name = excluded.name,
    mime_type = excluded.mime_type,
    size = excluded.size,
    md5 = excluded.md5,
    modified_utc = excluded.modified_utc,
    parent_id = excluded.parent_id,
    trashed = excluded.trashed;";

                var pId = ins.Parameters.Add("$id", SqliteType.Text);
                var pName = ins.Parameters.Add("$name", SqliteType.Text);
                var pMime = ins.Parameters.Add("$mime", SqliteType.Text);
                var pSize = ins.Parameters.Add("$size", SqliteType.Integer);
                var pMd5 = ins.Parameters.Add("$md5", SqliteType.Text);
                var pMod = ins.Parameters.Add("$mod", SqliteType.Integer);
                var pParent = ins.Parameters.Add("$parent", SqliteType.Text);
                var pTrashed = ins.Parameters.Add("$trashed", SqliteType.Integer);

                foreach (var (fileId, removed, item) in deltas)
                {
                    if (removed || item == null || item.Trashed)
                    {
                        pDelId.Value = fileId;
                        del.ExecuteNonQuery();
                    }
                    else
                    {
                        pId.Value = item.Id;
                        pName.Value = item.Name;
                        pMime.Value = item.MimeType;
                        pSize.Value = item.Size;
                        pMd5.Value = item.Md5Checksum;
                        pMod.Value = item.ModifiedUtcTicks;
                        pParent.Value = item.ParentId;
                        pTrashed.Value = item.Trashed ? 1 : 0;
                        ins.ExecuteNonQuery();
                    }
                }

                if (!string.IsNullOrWhiteSpace(newPageToken))
                    UpsertMetaInternal(tx, "start_page_token", newPageToken);
                UpsertMetaInternal(tx, "last_delta_utc", DateTime.UtcNow.ToString("O"));
                tx.Commit();
            }
        }

        public void UpsertRemoteItem(RemoteDriveItem item)
        {
            lock (_lock)
            {
                using var cmd = _conn.CreateCommand();
                cmd.CommandText = @"
INSERT INTO remote_items(id, name, mime_type, size, md5, modified_utc, parent_id, trashed)
VALUES($id, $name, $mime, $size, $md5, $mod, $parent, $trashed)
ON CONFLICT(id) DO UPDATE SET
    name = excluded.name,
    mime_type = excluded.mime_type,
    size = excluded.size,
    md5 = excluded.md5,
    modified_utc = excluded.modified_utc,
    parent_id = excluded.parent_id,
    trashed = excluded.trashed;";
                cmd.Parameters.AddWithValue("$id", item.Id);
                cmd.Parameters.AddWithValue("$name", item.Name);
                cmd.Parameters.AddWithValue("$mime", item.MimeType);
                cmd.Parameters.AddWithValue("$size", item.Size);
                cmd.Parameters.AddWithValue("$md5", item.Md5Checksum);
                cmd.Parameters.AddWithValue("$mod", item.ModifiedUtcTicks);
                cmd.Parameters.AddWithValue("$parent", item.ParentId);
                cmd.Parameters.AddWithValue("$trashed", item.Trashed ? 1 : 0);
                cmd.ExecuteNonQuery();
            }
        }

        public void RemoveRemoteItem(string id)
        {
            lock (_lock)
            {
                using var cmd = _conn.CreateCommand();
                cmd.CommandText = "DELETE FROM remote_items WHERE id = $id;";
                cmd.Parameters.AddWithValue("$id", id);
                cmd.ExecuteNonQuery();
            }
        }

        public RemoteDriveItem? GetRemoteItemById(string id)
        {
            lock (_lock)
            {
                using var cmd = _conn.CreateCommand();
                cmd.CommandText = "SELECT id, name, mime_type, size, md5, modified_utc, parent_id, trashed FROM remote_items WHERE id = $id LIMIT 1;";
                cmd.Parameters.AddWithValue("$id", id);
                using var r = cmd.ExecuteReader();
                return r.Read() ? ReadItem(r) : null;
            }
        }

        public RemoteDriveItem? FindChildByName(string parentId, string name, bool? isFolder = null)
        {
            lock (_lock)
            {
                using var cmd = _conn.CreateCommand();
                string folderClause = isFolder switch
                {
                    true => "AND mime_type = 'application/vnd.google-apps.folder'",
                    false => "AND mime_type != 'application/vnd.google-apps.folder'",
                    null => ""
                };
                cmd.CommandText = $@"
SELECT id, name, mime_type, size, md5, modified_utc, parent_id, trashed
FROM remote_items
WHERE parent_id = $parent AND trashed = 0 AND lower(name) = lower($name) {folderClause}
LIMIT 1;";
                cmd.Parameters.AddWithValue("$parent", parentId);
                cmd.Parameters.AddWithValue("$name", name);
                using var r = cmd.ExecuteReader();
                return r.Read() ? ReadItem(r) : null;
            }
        }

        public List<RemoteDriveItem> GetChildFolders(string parentId)
        {
            lock (_lock)
            {
                var list = new List<RemoteDriveItem>();
                using var cmd = _conn.CreateCommand();
                cmd.CommandText = @"
SELECT id, name, mime_type, size, md5, modified_utc, parent_id, trashed
FROM remote_items
WHERE parent_id = $parent AND trashed = 0 AND mime_type = 'application/vnd.google-apps.folder';";
                cmd.Parameters.AddWithValue("$parent", parentId);
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    list.Add(ReadItem(r));
                }
                return list;
            }
        }

        public string GetFolderDisplayPath(string folderId)
        {
            if (string.IsNullOrWhiteSpace(folderId) || folderId == "root")
                return "My Drive";

            lock (_lock)
            {
                var segments = new List<string>();
                var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                string current = folderId;

                while (!string.IsNullOrWhiteSpace(current) && current != "root" && visited.Add(current))
                {
                    using var cmd = _conn.CreateCommand();
                    cmd.CommandText = "SELECT name, parent_id FROM remote_items WHERE id = $id LIMIT 1;";
                    cmd.Parameters.AddWithValue("$id", current);
                    using var r = cmd.ExecuteReader();
                    if (!r.Read())
                    {
                        if (segments.Count == 0)
                            return $"Folder ({folderId[..Math.Min(8, folderId.Length)]}...)";
                        break;
                    }

                    segments.Add(r.GetString(0));
                    current = r.GetString(1);
                }

                segments.Reverse();
                return segments.Count == 0 ? "My Drive" : "My Drive / " + string.Join(" / ", segments);
            }
        }

        public (Dictionary<string, RemoteDriveItem> Files, Dictionary<string, string> Folders) BuildSubtreeIndex(string rootFolderId)
        {
            var files = new Dictionary<string, RemoteDriveItem>(StringComparer.OrdinalIgnoreCase);
            var folders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                [string.Empty] = rootFolderId
            };

            List<RemoteDriveItem> allItems;
            lock (_lock)
            {
                allItems = [];
                using var cmd = _conn.CreateCommand();
                cmd.CommandText = "SELECT id, name, mime_type, size, md5, modified_utc, parent_id, trashed FROM remote_items WHERE trashed = 0;";
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    allItems.Add(ReadItem(r));
                }
            }

            var byParent = allItems.GroupBy(i => i.ParentId, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);

            var queue = new Queue<(string FolderId, string Prefix)>();
            var visitedFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { rootFolderId };
            queue.Enqueue((rootFolderId, string.Empty));

            while (queue.Count > 0)
            {
                var (fid, prefix) = queue.Dequeue();
                if (!byParent.TryGetValue(fid, out var children)) continue;

                foreach (var child in children)
                {
                    string rel = string.IsNullOrEmpty(prefix) ? child.Name : $"{prefix}/{child.Name}";
                    if (child.IsFolder)
                    {
                        folders[rel] = child.Id;
                        if (visitedFolders.Add(child.Id))
                            queue.Enqueue((child.Id, rel));
                    }
                    else
                    {
                        if (!files.TryGetValue(rel, out var existing) || child.ModifiedUtcTicks > existing.ModifiedUtcTicks)
                            files[rel] = child;
                    }
                }
            }

            return (files, folders);
        }

        public bool TryGetCachedLocalMd5(string fullPath, long size, long mtimeUtcTicks, out string md5)
        {
            md5 = string.Empty;
            string norm = fullPath.ToLowerInvariant();
            lock (_lock)
            {
                using var cmd = _conn.CreateCommand();
                cmd.CommandText = "SELECT md5 FROM local_hash_cache WHERE path = $p AND size = $s AND mtime_utc = $m LIMIT 1;";
                cmd.Parameters.AddWithValue("$p", norm);
                cmd.Parameters.AddWithValue("$s", size);
                cmd.Parameters.AddWithValue("$m", mtimeUtcTicks);
                var val = cmd.ExecuteScalar();
                if (val != null && val != DBNull.Value)
                {
                    md5 = val.ToString() ?? string.Empty;
                    return !string.IsNullOrEmpty(md5);
                }
                return false;
            }
        }

        public void UpsertLocalMd5(string fullPath, long size, long mtimeUtcTicks, string md5)
        {
            string norm = fullPath.ToLowerInvariant();
            lock (_lock)
            {
                using var cmd = _conn.CreateCommand();
                cmd.CommandText = @"
INSERT INTO local_hash_cache(path, size, mtime_utc, md5) VALUES($p, $s, $m, $md5)
ON CONFLICT(path) DO UPDATE SET size = excluded.size, mtime_utc = excluded.mtime_utc, md5 = excluded.md5;";
                cmd.Parameters.AddWithValue("$p", norm);
                cmd.Parameters.AddWithValue("$s", size);
                cmd.Parameters.AddWithValue("$m", mtimeUtcTicks);
                cmd.Parameters.AddWithValue("$md5", md5);
                cmd.ExecuteNonQuery();
            }
        }

        public void ClearAll()
        {
            lock (_lock)
            {
                using var tx = _conn.BeginTransaction();
                using var cmd = _conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = "DELETE FROM remote_items; DELETE FROM meta; DELETE FROM local_hash_cache; DELETE FROM sync_baseline;";
                cmd.ExecuteNonQuery();
                tx.Commit();
            }
        }

        private static string NormalizeRelPath(string relPath) =>
            relPath.Replace('\\', '/').Trim('/').ToLowerInvariant();

        public Dictionary<string, SyncBaselineEntry> GetBaselineForMapping(string mappingKey)
        {
            var dict = new Dictionary<string, SyncBaselineEntry>(StringComparer.OrdinalIgnoreCase);
            lock (_lock)
            {
                using var cmd = _conn.CreateCommand();
                cmd.CommandText = @"
SELECT mapping_key, rel_path, remote_id, md5, size, local_mtime_utc, remote_mtime_utc, synced_utc
FROM sync_baseline
WHERE mapping_key = $mk;";
                cmd.Parameters.AddWithValue("$mk", mappingKey);
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    var entry = ReadBaseline(r);
                    dict[entry.RelPath] = entry;
                }
            }
            return dict;
        }

        public SyncBaselineEntry? GetBaselineEntry(string mappingKey, string relPath)
        {
            string norm = NormalizeRelPath(relPath);
            lock (_lock)
            {
                using var cmd = _conn.CreateCommand();
                cmd.CommandText = @"
SELECT mapping_key, rel_path, remote_id, md5, size, local_mtime_utc, remote_mtime_utc, synced_utc
FROM sync_baseline
WHERE mapping_key = $mk AND rel_path = $rp
LIMIT 1;";
                cmd.Parameters.AddWithValue("$mk", mappingKey);
                cmd.Parameters.AddWithValue("$rp", norm);
                using var r = cmd.ExecuteReader();
                return r.Read() ? ReadBaseline(r) : null;
            }
        }

        public List<SyncBaselineEntry> GetBaselineEntriesByPrefix(string mappingKey, string relDirPrefix)
        {
            string normPrefix = NormalizeRelPath(relDirPrefix);
            var list = new List<SyncBaselineEntry>();
            if (string.IsNullOrEmpty(normPrefix)) return list;

            lock (_lock)
            {
                using var cmd = _conn.CreateCommand();
                cmd.CommandText = @"
SELECT mapping_key, rel_path, remote_id, md5, size, local_mtime_utc, remote_mtime_utc, synced_utc
FROM sync_baseline
WHERE mapping_key = $mk AND (rel_path = $exact OR rel_path LIKE $likePrefix ESCAPE '\');";
                string escaped = normPrefix.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");
                cmd.Parameters.AddWithValue("$mk", mappingKey);
                cmd.Parameters.AddWithValue("$exact", normPrefix);
                cmd.Parameters.AddWithValue("$likePrefix", escaped + "/%");
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    list.Add(ReadBaseline(r));
                }
            }
            return list;
        }

        public void UpsertBaseline(
            string mappingKey,
            string relPath,
            string remoteId,
            string md5,
            long size,
            long localMtimeUtcTicks,
            long remoteMtimeUtcTicks)
        {
            string norm = NormalizeRelPath(relPath);
            long nowTicks = DateTime.UtcNow.Ticks;
            lock (_lock)
            {
                using var cmd = _conn.CreateCommand();
                cmd.CommandText = @"
INSERT INTO sync_baseline(mapping_key, rel_path, remote_id, md5, size, local_mtime_utc, remote_mtime_utc, synced_utc)
VALUES($mk, $rp, $rid, $md5, $sz, $lm, $rm, $su)
ON CONFLICT(mapping_key, rel_path) DO UPDATE SET
    remote_id = excluded.remote_id,
    md5 = excluded.md5,
    size = excluded.size,
    local_mtime_utc = excluded.local_mtime_utc,
    remote_mtime_utc = excluded.remote_mtime_utc,
    synced_utc = excluded.synced_utc;";
                cmd.Parameters.AddWithValue("$mk", mappingKey);
                cmd.Parameters.AddWithValue("$rp", norm);
                cmd.Parameters.AddWithValue("$rid", remoteId);
                cmd.Parameters.AddWithValue("$md5", md5.ToLowerInvariant());
                cmd.Parameters.AddWithValue("$sz", size);
                cmd.Parameters.AddWithValue("$lm", localMtimeUtcTicks);
                cmd.Parameters.AddWithValue("$rm", remoteMtimeUtcTicks);
                cmd.Parameters.AddWithValue("$su", nowTicks);
                cmd.ExecuteNonQuery();
            }
        }

        public void RemoveBaseline(string mappingKey, string relPath)
        {
            string norm = NormalizeRelPath(relPath);
            lock (_lock)
            {
                using var cmd = _conn.CreateCommand();
                cmd.CommandText = "DELETE FROM sync_baseline WHERE mapping_key = $mk AND rel_path = $rp;";
                cmd.Parameters.AddWithValue("$mk", mappingKey);
                cmd.Parameters.AddWithValue("$rp", norm);
                cmd.ExecuteNonQuery();
            }
        }

        public void RenameBaseline(string mappingKey, string oldRelPath, string newRelPath, string? newRemoteId = null)
        {
            string normOld = NormalizeRelPath(oldRelPath);
            string normNew = NormalizeRelPath(newRelPath);
            if (string.IsNullOrEmpty(normOld) || string.IsNullOrEmpty(normNew)) return;
            if (string.Equals(normOld, normNew, StringComparison.Ordinal)) return;

            lock (_lock)
            {
                using var tx = _conn.BeginTransaction();
                using (var del = _conn.CreateCommand())
                {
                    del.Transaction = tx;
                    del.CommandText = "DELETE FROM sync_baseline WHERE mapping_key = $mk AND rel_path = $newRp;";
                    del.Parameters.AddWithValue("$mk", mappingKey);
                    del.Parameters.AddWithValue("$newRp", normNew);
                    del.ExecuteNonQuery();
                }

                using (var upd = _conn.CreateCommand())
                {
                    upd.Transaction = tx;
                    upd.CommandText = string.IsNullOrEmpty(newRemoteId)
                        ? "UPDATE sync_baseline SET rel_path = $newRp, synced_utc = $su WHERE mapping_key = $mk AND rel_path = $oldRp;"
                        : "UPDATE sync_baseline SET rel_path = $newRp, remote_id = $rid, synced_utc = $su WHERE mapping_key = $mk AND rel_path = $oldRp;";
                    upd.Parameters.AddWithValue("$mk", mappingKey);
                    upd.Parameters.AddWithValue("$oldRp", normOld);
                    upd.Parameters.AddWithValue("$newRp", normNew);
                    upd.Parameters.AddWithValue("$su", DateTime.UtcNow.Ticks);
                    if (!string.IsNullOrEmpty(newRemoteId))
                        upd.Parameters.AddWithValue("$rid", newRemoteId);
                    upd.ExecuteNonQuery();
                }

                tx.Commit();
            }
        }

        private static SyncBaselineEntry ReadBaseline(SqliteDataReader r) => new()
        {
            MappingKey = r.GetString(0),
            RelPath = r.GetString(1),
            RemoteId = r.GetString(2),
            Md5 = r.GetString(3),
            Size = r.GetInt64(4),
            LocalMtimeUtcTicks = r.GetInt64(5),
            RemoteMtimeUtcTicks = r.GetInt64(6),
            SyncedUtcTicks = r.GetInt64(7)
        };

        private static void UpsertMetaInternal(SqliteTransaction tx, string key, string value)
        {
            using var cmd = tx.Connection!.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "INSERT INTO meta(key, value) VALUES($k, $v) ON CONFLICT(key) DO UPDATE SET value = excluded.value;";
            cmd.Parameters.AddWithValue("$k", key);
            cmd.Parameters.AddWithValue("$v", value);
            cmd.ExecuteNonQuery();
        }

        private static RemoteDriveItem ReadItem(SqliteDataReader r) => new()
        {
            Id = r.GetString(0),
            Name = r.GetString(1),
            MimeType = r.GetString(2),
            Size = r.GetInt64(3),
            Md5Checksum = r.GetString(4),
            ModifiedUtcTicks = r.GetInt64(5),
            ParentId = r.GetString(6),
            Trashed = r.GetInt32(7) != 0
        };

        public void Dispose()
        {
            lock (_lock)
            {
                _conn.Dispose();
            }
        }
    }
}
