using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Microsoft.Data.Sqlite;
using xBackup.Models;

namespace xBackup
{
    public class BackupCatalog : IDisposable
    {
        private readonly SqliteConnection _connection;

        public BackupCatalog(string dbPath, int openRetries = 30, int retryDelayMs = 1000)
        {
            var connectionString = new SqliteConnectionStringBuilder
            {
                DataSource = dbPath,
                Mode = SqliteOpenMode.ReadWriteCreate,
                ForeignKeys = true,
                DefaultTimeout = 60,
                Pooling = false // Disable pooling to ensure file locks are released immediately on Dispose
            }.ToString();

            _connection = new SqliteConnection(connectionString);

            // Robust connection opening with retries for VHDX/Removable drive edge cases
            // VHDX on ReFS can take 15-20 seconds to fully stabilize I/O after mount
            int retries = Math.Max(1, openRetries);
            while (retries > 0)
            {
                try
                {
                    if (_connection.State != System.Data.ConnectionState.Open)
                    {
                        _connection.Open();
                    }

                    using (var cmd = _connection.CreateCommand())
                    {
                        // Performance and reliability tweaks for ReFS Dev Drives
                        cmd.CommandText = "PRAGMA journal_mode = DELETE; PRAGMA synchronous = NORMAL; PRAGMA busy_timeout = 10000;";
                        cmd.ExecuteNonQuery();
                    }

                    InitializeSchema();
                    break;
                }
                catch (SqliteException ex) when (ex.SqliteErrorCode == 10 || ex.Message.Contains("disk I/O error"))
                {
                    retries--;
                    if (retries == 0) throw;
                    try { if (_connection.State == System.Data.ConnectionState.Open) _connection.Close(); } catch { }
                    if (retryDelayMs > 0) System.Threading.Thread.Sleep(retryDelayMs);
                }
            }
        }

        private void InitializeSchema()
        {
            string schema = @"
                CREATE TABLE IF NOT EXISTS Snapshots (
                    Id INTEGER PRIMARY KEY AUTOINCREMENT,
                    SnapshotDate TEXT NOT NULL,
                    StartedUtc TEXT NOT NULL,
                    CompletedUtc TEXT,
                    Status TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS Files (
                    Id INTEGER PRIMARY KEY AUTOINCREMENT,
                    SourcePath TEXT NOT NULL,
                    NormalizedPath TEXT NOT NULL UNIQUE
                );

                CREATE TABLE IF NOT EXISTS FileVersions (
                    Id INTEGER PRIMARY KEY AUTOINCREMENT,
                    FileId INTEGER NOT NULL,
                    SnapshotId INTEGER NOT NULL,
                    BackupPath TEXT,
                    Size INTEGER,
                    LastWriteUtc TEXT,
                    Hash TEXT,
                    ChangeType TEXT NOT NULL,
                    IsCorrupted INTEGER DEFAULT 0,
                    FOREIGN KEY (FileId) REFERENCES Files(Id),
                    FOREIGN KEY (SnapshotId) REFERENCES Snapshots(Id)
                );

                CREATE TABLE IF NOT EXISTS Metadata (
                    Key TEXT PRIMARY KEY,
                    Value TEXT
                );

                CREATE INDEX IF NOT EXISTS IDX_Files_NormalizedPath ON Files(NormalizedPath);
                CREATE INDEX IF NOT EXISTS IDX_FileVersions_FileId_SnapshotId ON FileVersions(FileId, SnapshotId);
                CREATE INDEX IF NOT EXISTS IDX_FileVersions_SnapshotId ON FileVersions(SnapshotId);
                CREATE INDEX IF NOT EXISTS IDX_FileVersions_BackupPath ON FileVersions(BackupPath);
            ";

            using (var command = _connection.CreateCommand())
            {
                command.CommandText = schema;
                command.ExecuteNonQuery();

                // Handle schema migrations (Add IsCorrupted if it doesn't exist)
                try
                {
                    command.CommandText = "ALTER TABLE FileVersions ADD COLUMN IsCorrupted INTEGER DEFAULT 0;";
                    command.ExecuteNonQuery();
                }
                catch { /* Column already exists */ }
            }
        }

        public Snapshot CreateSnapshot(DateTime date, DateTime? startedUtc = null)
        {
            DateTime effectiveStartedUtc = (startedUtc ?? DateTime.UtcNow).ToUniversalTime();
            using (var command = _connection.CreateCommand())
            {
                command.CommandText = @"
                    INSERT INTO Snapshots (SnapshotDate, StartedUtc, Status)
                    VALUES (@date, @started, @status);
                    SELECT last_insert_rowid();";

                command.Parameters.AddWithValue("@date", date.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
                command.Parameters.AddWithValue("@started", effectiveStartedUtc.ToString("O", CultureInfo.InvariantCulture));
                command.Parameters.AddWithValue("@status", SnapshotStatus.Running.ToString());

                int id = Convert.ToInt32(command.ExecuteScalar());
                return new Snapshot
                {
                    Id = id,
                    SnapshotDate = date,
                    StartedUtc = effectiveStartedUtc,
                    Status = SnapshotStatus.Running
                };
            }
        }

        public SqliteTransaction BeginTransaction()
        {
            if (_connection.State != System.Data.ConnectionState.Open)
            {
                _connection.Open();
            }
            return _connection.BeginTransaction();
        }

        public void UpdateSnapshotStatus(int id, SnapshotStatus status, DateTime? completedUtc = null, SqliteTransaction? transaction = null)
        {
            Action body = () =>
            {
                using (var command = _connection.CreateCommand())
                {
                    if (transaction != null) command.Transaction = transaction;
                    command.CommandText = @"
                        UPDATE Snapshots
                        SET Status = @status, CompletedUtc = @completed
                        WHERE Id = @id";

                    object completedValue = status == SnapshotStatus.Complete
                        ? (completedUtc ?? DateTime.UtcNow).ToUniversalTime().ToString("O", CultureInfo.InvariantCulture)
                        : DBNull.Value;

                    command.Parameters.AddWithValue("@status", status.ToString());
                    command.Parameters.AddWithValue("@completed", completedValue);
                    command.Parameters.AddWithValue("@id", id);
                    command.ExecuteNonQuery();
                }
            };

            if (transaction != null) body();
            else RunWithRetry<object?>(() => { body(); return null; });
        }

        public void DeleteSnapshot(int id)
        {
            RunWithRetry(() =>
            {
                using var tx = _connection.BeginTransaction();
                using (var command = _connection.CreateCommand())
                {
                    command.Transaction = tx;
                    command.CommandText = "DELETE FROM FileVersions WHERE SnapshotId = @id; DELETE FROM Snapshots WHERE Id = @id;";
                    command.Parameters.AddWithValue("@id", id);
                    command.ExecuteNonQuery();
                }
                tx.Commit();
                return true;
            });
        }

        public BackupFile GetOrCreateFile(string sourcePath, SqliteTransaction? transaction = null)
        {
            Func<BackupFile> body = () =>
            {
                string normalized = NormalizePath(sourcePath);

                using (var command = _connection.CreateCommand())
                {
                    if (transaction != null) command.Transaction = transaction;
                    command.CommandText = "SELECT Id, SourcePath FROM Files WHERE NormalizedPath = @norm";
                    command.Parameters.AddWithValue("@norm", normalized);

                    using (var reader = command.ExecuteReader())
                    {
                        if (reader.Read())
                        {
                            return new BackupFile
                            {
                                Id = reader.GetInt32(0),
                                SourcePath = reader.GetString(1),
                                NormalizedPath = normalized
                            };
                        }
                    }
                }

                using (var command = _connection.CreateCommand())
                {
                    if (transaction != null) command.Transaction = transaction;
                    command.CommandText = @"
                        INSERT INTO Files (SourcePath, NormalizedPath)
                        VALUES (@source, @norm);
                        SELECT last_insert_rowid();";
                    command.Parameters.AddWithValue("@source", sourcePath);
                    command.Parameters.AddWithValue("@norm", normalized);

                    int id = Convert.ToInt32(command.ExecuteScalar());
                    return new BackupFile
                    {
                        Id = id,
                        SourcePath = sourcePath,
                        NormalizedPath = normalized
                    };
                }
            };

            return transaction != null ? body() : RunWithRetry(body);
        }

        public FileVersion? GetLatestVersion(int fileId, int? maxSnapshotId = null)
        {
            return RunWithRetry(() =>
            {
                using (var command = _connection.CreateCommand())
                {
                    string sql = @"
                        SELECT fv.Id, fv.FileId, fv.SnapshotId, fv.BackupPath, fv.Size, fv.LastWriteUtc, fv.Hash, fv.ChangeType, fv.IsCorrupted
                        FROM FileVersions fv
                        JOIN Snapshots s ON fv.SnapshotId = s.Id
                        WHERE fv.FileId = @fileId AND s.Status = 'Complete'";

                    if (maxSnapshotId.HasValue)
                    {
                        sql += " AND fv.SnapshotId <= @maxSnap";
                    }

                    sql += " ORDER BY fv.SnapshotId DESC, fv.Id DESC LIMIT 1";

                    command.CommandText = sql;
                    command.Parameters.AddWithValue("@fileId", fileId);
                    if (maxSnapshotId.HasValue)
                    {
                        command.Parameters.AddWithValue("@maxSnap", maxSnapshotId.Value);
                    }

                    using (var reader = command.ExecuteReader())
                    {
                        if (reader.Read())
                        {
                            string dateStr = reader.GetString(5);
                            DateTime lastWrite;

                            // Robust parsing for round-trip ISO 8601
                            if (!DateTime.TryParse(dateStr, null, System.Globalization.DateTimeStyles.RoundtripKind, out lastWrite))
                            {
                                lastWrite = DateTime.Parse(dateStr);
                            }

                            return new FileVersion
                            {
                                Id = reader.GetInt32(0),
                                FileId = reader.GetInt32(1),
                                SnapshotId = reader.GetInt32(2),
                                BackupPath = reader.IsDBNull(3) ? null : reader.GetString(3),
                                Size = reader.GetInt64(4),
                                LastWriteUtc = lastWrite,
                                Hash = reader.IsDBNull(6) ? null : reader.GetString(6),
                                ChangeType = Enum.Parse<ChangeType>(reader.GetString(7)),
                                IsCorrupted = reader.GetInt32(8) == 1
                            };
                        }
                    }
                }
                return null;
            });
        }

        public void AddFileVersion(FileVersion version, SqliteTransaction? transaction = null)
        {
            Action body = () =>
            {
                using (var command = _connection.CreateCommand())
                {
                    if (transaction != null) command.Transaction = transaction;
                    command.CommandText = @"
                        INSERT INTO FileVersions (FileId, SnapshotId, BackupPath, Size, LastWriteUtc, Hash, ChangeType, IsCorrupted)
                        VALUES (@fileId, @snapId, @path, @size, @write, @hash, @type, @isCorrupted)";

                    command.Parameters.AddWithValue("@fileId", version.FileId);
                    command.Parameters.AddWithValue("@snapId", version.SnapshotId);
                    command.Parameters.AddWithValue("@path", (object?)version.BackupPath ?? DBNull.Value);
                    command.Parameters.AddWithValue("@size", version.Size);
                    command.Parameters.AddWithValue("@write", version.LastWriteUtc.ToString("O"));
                    command.Parameters.AddWithValue("@hash", (object?)version.Hash ?? DBNull.Value);
                    command.Parameters.AddWithValue("@type", version.ChangeType.ToString());
                    command.Parameters.AddWithValue("@isCorrupted", version.IsCorrupted ? 1 : 0);

                    command.ExecuteNonQuery();
                }
            };

            if (transaction != null) body();
            else RunWithRetry<object?>(() => { body(); return null; });
        }

        public List<Snapshot> GetSnapshots()
        {
            return RunWithRetry(() =>
            {
                return GetCompletedSnapshots();
            });
        }

        public List<Snapshot> GetCompletedSnapshots()
        {
            var list = new List<Snapshot>();
            using (var command = _connection.CreateCommand())
            {
                command.CommandText = "SELECT Id, SnapshotDate, StartedUtc, CompletedUtc, Status FROM Snapshots WHERE Status = 'Complete' ORDER BY SnapshotDate DESC";
                using (var reader = command.ExecuteReader())
                {
                    while (reader.Read())
                    {
                        list.Add(ReadSnapshotRow(reader));
                    }
                }
            }
            return list;
        }

        private static DateTime ParseUtc(string raw)
        {
            if (DateTime.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTime dt))
            {
                return dt.Kind == DateTimeKind.Utc ? dt : dt.ToUniversalTime();
            }
            return DateTime.Parse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);
        }

        private static Snapshot ReadSnapshotRow(SqliteDataReader reader) => new Snapshot
        {
            Id = reader.GetInt32(0),
            SnapshotDate = DateTime.Parse(reader.GetString(1), CultureInfo.InvariantCulture),
            StartedUtc = ParseUtc(reader.GetString(2)),
            CompletedUtc = reader.IsDBNull(3) ? null : ParseUtc(reader.GetString(3)),
            Status = Enum.Parse<SnapshotStatus>(reader.GetString(4))
        };

        public List<BackupFile> GetAllFiles()
        {
            return RunWithRetry(() =>
            {
                var list = new List<BackupFile>();
                using (var command = _connection.CreateCommand())
                {
                    command.CommandText = "SELECT Id, SourcePath, NormalizedPath FROM Files";
                    using (var reader = command.ExecuteReader())
                    {
                        while (reader.Read())
                        {
                            list.Add(new BackupFile
                            {
                                Id = reader.GetInt32(0),
                                SourcePath = reader.GetString(1),
                                NormalizedPath = reader.GetString(2)
                            });
                        }
                    }
                }
                return list;
            });
        }

        public List<(BackupFile file, FileVersion version)> GetFilesAtSnapshot(int snapshotId)
        {
            return RunWithRetry(() =>
            {
                var list = new List<(BackupFile file, FileVersion version)>();
                using (var command = _connection.CreateCommand())
                {
                    command.CommandText = @"
                        SELECT f.Id, f.SourcePath, f.NormalizedPath,
                               fv.Id, fv.FileId, fv.SnapshotId, fv.BackupPath, fv.Size, fv.LastWriteUtc, fv.Hash, fv.ChangeType
                        FROM Files f
                        JOIN FileVersions fv ON f.Id = fv.FileId
                        WHERE fv.Id = (
                            SELECT fv2.Id
                            FROM FileVersions fv2
                            JOIN Snapshots s2 ON fv2.SnapshotId = s2.Id
                            WHERE fv2.FileId = f.Id
                              AND fv2.SnapshotId <= @snapId
                              AND s2.Status = 'Complete'
                            ORDER BY fv2.SnapshotId DESC, fv2.Id DESC
                            LIMIT 1
                        )
                        AND fv.ChangeType != 'Deleted'";

                    command.Parameters.AddWithValue("@snapId", snapshotId);

                    using (var reader = command.ExecuteReader())
                    {
                        while (reader.Read())
                        {
                            var file = new BackupFile
                            {
                                Id = reader.GetInt32(0),
                                SourcePath = reader.GetString(1),
                                NormalizedPath = reader.GetString(2)
                            };

                            string dateStr = reader.GetString(8);
                            DateTime lastWrite;
                            if (!DateTime.TryParse(dateStr, null, System.Globalization.DateTimeStyles.RoundtripKind, out lastWrite))
                            {
                                lastWrite = DateTime.Parse(dateStr);
                            }

                            var version = new FileVersion
                            {
                                Id = reader.GetInt32(3),
                                FileId = reader.GetInt32(4),
                                SnapshotId = reader.GetInt32(5),
                                BackupPath = reader.IsDBNull(6) ? null : reader.GetString(6),
                                Size = reader.GetInt64(7),
                                LastWriteUtc = lastWrite,
                                Hash = reader.IsDBNull(9) ? null : reader.GetString(9),
                                ChangeType = Enum.Parse<ChangeType>(reader.GetString(10))
                            };

                            list.Add((file, version));
                        }
                    }
                }
                return list;
            });
        }

        public List<(BackupFile file, FileVersion version)> GetLatestFiles()
        {
            return RunWithRetry(() =>
            {
                var list = new List<(BackupFile file, FileVersion version)>();
                using (var command = _connection.CreateCommand())
                {
                    command.CommandText = @"
                        SELECT f.Id, f.SourcePath, f.NormalizedPath,
                               fv.Id, fv.FileId, fv.SnapshotId, fv.BackupPath, fv.Size, fv.LastWriteUtc, fv.Hash, fv.ChangeType
                        FROM Files f
                        JOIN FileVersions fv ON f.Id = fv.FileId
                        WHERE fv.Id = (
                            SELECT fv2.Id
                            FROM FileVersions fv2
                            JOIN Snapshots s2 ON fv2.SnapshotId = s2.Id
                            WHERE fv2.FileId = f.Id
                              AND s2.Status = 'Complete'
                            ORDER BY fv2.SnapshotId DESC, fv2.Id DESC
                            LIMIT 1
                        )
                        AND fv.ChangeType != 'Deleted'";

                    using (var reader = command.ExecuteReader())
                    {
                        while (reader.Read())
                        {
                            var file = new BackupFile
                            {
                                Id = reader.GetInt32(0),
                                SourcePath = reader.GetString(1),
                                NormalizedPath = reader.GetString(2)
                            };

                            string dateStr = reader.GetString(8);
                            DateTime lastWrite;
                            if (!DateTime.TryParse(dateStr, null, System.Globalization.DateTimeStyles.RoundtripKind, out lastWrite))
                            {
                                lastWrite = DateTime.Parse(dateStr);
                            }

                            var version = new FileVersion
                            {
                                Id = reader.GetInt32(3),
                                FileId = reader.GetInt32(4),
                                SnapshotId = reader.GetInt32(5),
                                BackupPath = reader.IsDBNull(6) ? null : reader.GetString(6),
                                Size = reader.GetInt64(7),
                                LastWriteUtc = lastWrite,
                                Hash = reader.IsDBNull(9) ? null : reader.GetString(9),
                                ChangeType = Enum.Parse<ChangeType>(reader.GetString(10))
                            };

                            list.Add((file, version));
                        }
                    }
                }
                return list;
            });
        }

        private T RunWithRetry<T>(Func<T> action)
        {
            int retries = 5;
            while (true)
            {
                try
                {
                    if (_connection.State != System.Data.ConnectionState.Open)
                    {
                        _connection.Open();
                    }
                    return action();
                }
                catch (SqliteException ex) when (ex.SqliteErrorCode == 10 || ex.Message.Contains("disk I/O error"))
                {
                    retries--;
                    if (retries <= 0) throw;

                    try { if (_connection.State == System.Data.ConnectionState.Open) _connection.Close(); } catch { }
                    System.Threading.Thread.Sleep(1000);
                }
            }
        }

        public string NormalizePath(string path)
        {
            if (string.IsNullOrEmpty(path)) return string.Empty;
            try
            {
                // Full path resolution, case-insensitive normalization
                string fullPath = Path.GetFullPath(path);
                return fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).ToUpperInvariant();
            }
            catch
            {
                return path.ToUpperInvariant();
            }
        }

        public Snapshot? GetSnapshotByFolderName(string folderName)
        {
            // folderName is Snapshot_yyyy-MM-dd_HHmmss (or legacy Snapshot_yyyy-MM-dd)
            if (folderName.Length < 19 || !folderName.StartsWith("Snapshot_", StringComparison.OrdinalIgnoreCase)) return null;

            string datePart = folderName.Substring(9);
            bool hasExactTime = DateTime.TryParseExact(datePart, "yyyy-MM-dd_HHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime date);
            if (!hasExactTime)
            {
                if (!DateTime.TryParseExact(datePart, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date))
                {
                    return null;
                }
            }

            using (var command = _connection.CreateCommand())
            {
                if (hasExactTime)
                {
                    command.CommandText = "SELECT Id, SnapshotDate, StartedUtc, CompletedUtc, Status FROM Snapshots WHERE SnapshotDate = @exactDate AND Status = 'Complete' LIMIT 1";
                    command.Parameters.AddWithValue("@exactDate", date.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
                }
                else
                {
                    command.CommandText = "SELECT Id, SnapshotDate, StartedUtc, CompletedUtc, Status FROM Snapshots WHERE SnapshotDate LIKE @datePat AND Status = 'Complete' LIMIT 1";
                    command.Parameters.AddWithValue("@datePat", date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + "%");
                }

                using (var reader = command.ExecuteReader())
                {
                    if (reader.Read())
                    {
                        return ReadSnapshotRow(reader);
                    }
                }
            }
            return null;
        }
        public List<FileVersion> GetFileVersionsForSnapshot(int snapshotId)
        {
            return RunWithRetry(() =>
            {
                var list = new List<FileVersion>();
                using (var command = _connection.CreateCommand())
                {
                    command.CommandText = "SELECT Id, FileId, SnapshotId, BackupPath, Size, LastWriteUtc, Hash, ChangeType, IsCorrupted FROM FileVersions WHERE SnapshotId = @id";
                    command.Parameters.AddWithValue("@id", snapshotId);
                    using (var reader = command.ExecuteReader())
                    {
                        while (reader.Read())
                        {
                            list.Add(new FileVersion
                            {
                                Id = reader.GetInt32(0),
                                FileId = reader.GetInt32(1),
                                SnapshotId = reader.GetInt32(2),
                                BackupPath = reader.IsDBNull(3) ? null : reader.GetString(3),
                                Size = reader.GetInt64(4),
                                LastWriteUtc = DateTime.Parse(reader.GetString(5)),
                                Hash = reader.IsDBNull(6) ? null : reader.GetString(6),
                                ChangeType = Enum.Parse<ChangeType>(reader.GetString(7)),
                                IsCorrupted = reader.GetInt32(8) == 1
                            });
                        }
                    }
                }
                return list;
            });
        }

        public List<(int Id, string BackupPath, string Hash)> GetFilesForIntegrityVerification()
        {
            return RunWithRetry(() =>
            {
                var list = new List<(int Id, string BackupPath, string Hash)>();
                using (var command = _connection.CreateCommand())
                {
                    command.CommandText = @"
                        SELECT MIN(fv.Id), fv.BackupPath, fv.Hash
                        FROM FileVersions fv
                        JOIN Snapshots s ON fv.SnapshotId = s.Id
                        WHERE s.Status = 'Complete'
                          AND fv.ChangeType != 'Deleted'
                          AND fv.IsCorrupted = 0
                          AND fv.BackupPath IS NOT NULL
                          AND fv.BackupPath != ''
                          AND fv.Hash IS NOT NULL
                          AND fv.Hash != ''
                        GROUP BY fv.BackupPath";
                    using (var reader = command.ExecuteReader())
                    {
                        while (reader.Read())
                        {
                            list.Add((reader.GetInt32(0), reader.GetString(1), reader.GetString(2)));
                        }
                    }
                }
                return list;
            });
        }

        public bool HasNewerVersion(int fileId, int snapshotId)
        {
            return RunWithRetry(() =>
            {
                using (var command = _connection.CreateCommand())
                {
                    command.CommandText = @"
                        SELECT COUNT(*)
                        FROM FileVersions fv
                        JOIN Snapshots s ON fv.SnapshotId = s.Id
                        WHERE fv.FileId = @fileId AND fv.SnapshotId > @snapId AND s.Status = 'Complete'";
                    command.Parameters.AddWithValue("@fileId", fileId);
                    command.Parameters.AddWithValue("@snapId", snapshotId);
                    return Convert.ToInt32(command.ExecuteScalar()) > 0;
                }
            });
        }

        public bool HasCompletedVersionBetween(int fileId, int afterSnapshotId, int upToSnapshotId)
        {
            return RunWithRetry(() =>
            {
                using (var command = _connection.CreateCommand())
                {
                    command.CommandText = @"
                        SELECT COUNT(*)
                        FROM FileVersions fv
                        JOIN Snapshots s ON fv.SnapshotId = s.Id
                        WHERE fv.FileId = @fileId
                          AND fv.SnapshotId > @afterSnap
                          AND fv.SnapshotId <= @upToSnap
                          AND s.Status = 'Complete'";
                    command.Parameters.AddWithValue("@fileId", fileId);
                    command.Parameters.AddWithValue("@afterSnap", afterSnapshotId);
                    command.Parameters.AddWithValue("@upToSnap", upToSnapshotId);
                    return Convert.ToInt32(command.ExecuteScalar()) > 0;
                }
            });
        }

        public HashSet<int> GetFileIdsWithCompletedVersionsBetween(int afterSnapshotId, int upToSnapshotId)
        {
            return RunWithRetry(() =>
            {
                var set = new HashSet<int>();
                using (var command = _connection.CreateCommand())
                {
                    command.CommandText = @"
                        SELECT DISTINCT fv.FileId
                        FROM FileVersions fv
                        JOIN Snapshots s ON fv.SnapshotId = s.Id
                        WHERE fv.SnapshotId > @afterSnap
                          AND fv.SnapshotId <= @upToSnap
                          AND s.Status = 'Complete'";
                    command.Parameters.AddWithValue("@afterSnap", afterSnapshotId);
                    command.Parameters.AddWithValue("@upToSnap", upToSnapshotId);
                    using (var reader = command.ExecuteReader())
                    {
                        while (reader.Read())
                        {
                            set.Add(reader.GetInt32(0));
                        }
                    }
                }
                return set;
            });
        }

        public void AdoptFileVersionToSnapshot(int fileId, int newSnapshotId, SqliteTransaction? tx = null)
        {
            Action body = () =>
            {
                using var command = _connection.CreateCommand();
                if (tx != null) command.Transaction = tx;
                command.CommandText = @"
                    UPDATE FileVersions
                    SET SnapshotId = @newSnap
                    WHERE FileId = @fileId
                      AND SnapshotId IN (SELECT Id FROM Snapshots WHERE Status = 'Failed' OR Status = 'Running')";
                command.Parameters.AddWithValue("@newSnap", newSnapshotId);
                command.Parameters.AddWithValue("@fileId", fileId);
                command.ExecuteNonQuery();
            };

            if (tx != null) body();
            else RunWithRetry<object?>(() => { body(); return null; });
        }

        public bool IsFolderReferencedByOtherSnapshots(string folderName, int excludedSnapshotId)
        {
            return RunWithRetry(() =>
            {
                using (var command = _connection.CreateCommand())
                {
                    command.CommandText = @"
                        SELECT COUNT(*)
                        FROM FileVersions
                        WHERE SnapshotId != @snapId
                          AND (BackupPath LIKE @prefixWin OR BackupPath LIKE @prefixUnix)";
                    command.Parameters.AddWithValue("@snapId", excludedSnapshotId);
                    command.Parameters.AddWithValue("@prefixWin", folderName + "\\%");
                    command.Parameters.AddWithValue("@prefixUnix", folderName + "/%");
                    return Convert.ToInt32(command.ExecuteScalar()) > 0;
                }
            });
        }

        public bool IsFolderReferencedByAnySnapshot(string folderName)
        {
            return RunWithRetry(() =>
            {
                using (var command = _connection.CreateCommand())
                {
                    command.CommandText = @"
                        SELECT COUNT(*)
                        FROM FileVersions
                        WHERE BackupPath LIKE @prefixWin OR BackupPath LIKE @prefixUnix";
                    command.Parameters.AddWithValue("@prefixWin", folderName + "\\%");
                    command.Parameters.AddWithValue("@prefixUnix", folderName + "/%");
                    return Convert.ToInt32(command.ExecuteScalar()) > 0;
                }
            });
        }

        public bool IsFolderReferencedByCompletedSnapshots(string folderName, int? excludedSnapshotId = null)
        {
            return RunWithRetry(() =>
            {
                using (var command = _connection.CreateCommand())
                {
                    string sql = @"
                        SELECT COUNT(*)
                        FROM FileVersions fv
                        JOIN Snapshots s ON fv.SnapshotId = s.Id
                        WHERE s.Status = 'Complete'
                          AND (fv.BackupPath LIKE @prefixWin OR fv.BackupPath LIKE @prefixUnix)";
                    if (excludedSnapshotId.HasValue)
                    {
                        sql += " AND fv.SnapshotId != @snapId";
                    }

                    command.CommandText = sql;
                    command.Parameters.AddWithValue("@prefixWin", folderName + "\\%");
                    command.Parameters.AddWithValue("@prefixUnix", folderName + "/%");
                    if (excludedSnapshotId.HasValue)
                    {
                        command.Parameters.AddWithValue("@snapId", excludedSnapshotId.Value);
                    }
                    return Convert.ToInt32(command.ExecuteScalar()) > 0;
                }
            });
        }

        public bool IsBackupPathReferenced(string backupPath, int? excludedVersionId = null)
        {
            if (string.IsNullOrWhiteSpace(backupPath)) return false;
            return RunWithRetry(() =>
            {
                using (var command = _connection.CreateCommand())
                {
                    string sql = "SELECT COUNT(*) FROM FileVersions WHERE LOWER(BackupPath) = LOWER(@path)";
                    if (excludedVersionId.HasValue)
                    {
                        sql += " AND Id != @id";
                    }
                    command.CommandText = sql;
                    command.Parameters.AddWithValue("@path", backupPath);
                    if (excludedVersionId.HasValue)
                    {
                        command.Parameters.AddWithValue("@id", excludedVersionId.Value);
                    }
                    return Convert.ToInt32(command.ExecuteScalar()) > 0;
                }
            });
        }

        public List<string> GetAllReferencedBackupPaths()
        {
            return RunWithRetry(() =>
            {
                var list = new List<string>();
                using (var command = _connection.CreateCommand())
                {
                    command.CommandText = @"
                        SELECT DISTINCT fv.BackupPath
                        FROM FileVersions fv
                        JOIN Snapshots s ON fv.SnapshotId = s.Id
                        WHERE s.Status = 'Complete'
                          AND fv.BackupPath IS NOT NULL
                          AND fv.BackupPath != ''";
                    using (var reader = command.ExecuteReader())
                    {
                        while (reader.Read())
                        {
                            list.Add(reader.GetString(0));
                        }
                    }
                }
                return list;
            });
        }

        public void UpdateVersionLocation(int versionId, int newSnapshotId, string newBackupPath)
        {
            RunWithRetry(() =>
            {
                using (var command = _connection.CreateCommand())
                {
                    command.CommandText = "UPDATE FileVersions SET SnapshotId = @snapId, BackupPath = @path WHERE Id = @id";
                    command.Parameters.AddWithValue("@snapId", newSnapshotId);
                    command.Parameters.AddWithValue("@path", newBackupPath);
                    command.Parameters.AddWithValue("@id", versionId);
                    command.ExecuteNonQuery();
                }
                return true;
            });
        }

        public void MarkVersionCorrupted(int versionId)
        {
            RunWithRetry(() =>
            {
                using (var command = _connection.CreateCommand())
                {
                    command.CommandText = "UPDATE FileVersions SET IsCorrupted = 1 WHERE Id = @id";
                    command.Parameters.AddWithValue("@id", versionId);
                    command.ExecuteNonQuery();
                }
                return true;
            });
        }

        public void MarkVersionsCorrupted(IEnumerable<int> versionIds)
        {
            var ids = versionIds.Distinct().ToList();
            if (ids.Count == 0) return;

            RunWithRetry(() =>
            {
                using var tx = _connection.BeginTransaction();
                using var command = _connection.CreateCommand();
                command.Transaction = tx;
                command.CommandText = "UPDATE FileVersions SET IsCorrupted = 1 WHERE Id = @id";
                var idParam = command.Parameters.Add("@id", SqliteType.Integer);
                foreach (int id in ids)
                {
                    idParam.Value = id;
                    command.ExecuteNonQuery();
                }
                tx.Commit();
                return true;
            });
        }

        public void MarkAbandonedSnapshotsFailed()
        {
            using (var command = _connection.CreateCommand())
            {
                command.CommandText = "UPDATE Snapshots SET Status = @failed WHERE Status = @running";
                command.Parameters.AddWithValue("@failed", SnapshotStatus.Failed.ToString());
                command.Parameters.AddWithValue("@running", SnapshotStatus.Running.ToString());
                command.ExecuteNonQuery();
            }
        }

        public List<Snapshot> GetFailedSnapshots(bool includeRunning = false)
        {
            return RunWithRetry(() =>
            {
                var list = new List<Snapshot>();
                using (var command = _connection.CreateCommand())
                {
                    command.CommandText = includeRunning
                        ? "SELECT Id, SnapshotDate, StartedUtc, CompletedUtc, Status FROM Snapshots WHERE Status IN ('Failed', 'Running') ORDER BY Id ASC"
                        : "SELECT Id, SnapshotDate, StartedUtc, CompletedUtc, Status FROM Snapshots WHERE Status = 'Failed' ORDER BY Id ASC";
                    using (var reader = command.ExecuteReader())
                    {
                        while (reader.Read())
                        {
                            list.Add(ReadSnapshotRow(reader));
                        }
                    }
                }
                return list;
            });
        }

        public string? GetMetadata(string key)
        {
            return RunWithRetry(() =>
            {
                using (var command = _connection.CreateCommand())
                {
                    command.CommandText = "SELECT Value FROM Metadata WHERE Key = @key";
                    command.Parameters.AddWithValue("@key", key);
                    var val = command.ExecuteScalar();
                    return val == null || val == DBNull.Value ? null : val.ToString();
                }
            });
        }

        public void SetMetadata(string key, string value)
        {
            RunWithRetry(() =>
            {
                using (var command = _connection.CreateCommand())
                {
                    command.CommandText = "INSERT OR REPLACE INTO Metadata (Key, Value) VALUES (@key, @value)";
                    command.Parameters.AddWithValue("@key", key);
                    command.Parameters.AddWithValue("@value", value);
                    command.ExecuteNonQuery();
                }
                return true;
            });
        }

        public void Dispose()
        {
            try
            {
                if (_connection.State == System.Data.ConnectionState.Open)
                {
                    _connection.Close();
                }
            }
            catch { }
            _connection.Dispose();
            SqliteConnection.ClearAllPools(); // Force release of all file handles
        }
    }
}
