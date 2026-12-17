using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Google;
using Google.Apis.Auth.OAuth2;
using Google.Apis.Drive.v3;
using Google.Apis.Drive.v3.Data;
using Google.Apis.Http;
using Google.Apis.Services;
using Google.Apis.Upload;
using Google.Apis.Util.Store;
using DriveFile = Google.Apis.Drive.v3.Data.File;
using IoFile = System.IO.File;

namespace xBackup.GDrive
{
    public sealed class DriveAccountInfo
    {
        public bool IsAuthenticated { get; set; }
        public string DisplayName { get; set; } = string.Empty;
        public string EmailAddress { get; set; } = string.Empty;
        public long QuotaUsedBytes { get; set; }
        public long QuotaTotalBytes { get; set; }
        public string RootFolderId { get; set; } = "root";
    }

    public sealed class GoogleDriveApiClient : IDisposable
    {
        private static readonly string[] Scopes = [DriveService.Scope.Drive];
        private const string ApplicationName = "xBackup Offsite Engine";

        private readonly DriveQuotaTracker _quotaTracker;
        private readonly Action<string>? _onRateLimitWarning;
        private DriveService? _service;
        private string _myDriveRootId = string.Empty;

        public bool IsConnected => _service != null;
        public bool IsReadOnlyApiKey { get; private set; }
        public string MyDriveRootId => _myDriveRootId;
        public DriveQuotaTracker QuotaTracker => _quotaTracker;

        public GoogleDriveApiClient(DriveQuotaTracker? quotaTracker = null, Action<string>? onRateLimitWarning = null)
        {
            _quotaTracker = quotaTracker ?? new DriveQuotaTracker(new GDriveSettings());
            _onRateLimitWarning = onRateLimitWarning;
        }

        private DriveService CreateDriveService(IConfigurableHttpClientInitializer? httpClientInitializer, string? apiKey = null)
        {
            var initializer = new BaseClientService.Initializer
            {
                ApplicationName = ApplicationName,
                HttpClientFactory = new DriveQuotaHttpClientFactory(_quotaTracker, _onRateLimitWarning),
                DefaultExponentialBackOffPolicy = ExponentialBackOffPolicy.None
            };
            if (httpClientInitializer != null)
            {
                initializer.HttpClientInitializer = httpClientInitializer;
            }
            if (!string.IsNullOrEmpty(apiKey))
            {
                initializer.ApiKey = apiKey;
            }
            return new DriveService(initializer);
        }

        public async Task<(bool Success, string Message)> ConnectAsync(GDriveSettings settings, CancellationToken ct = default)
        {
            try
            {
                _service?.Dispose();
                _service = null;
                IsReadOnlyApiKey = false;
                _myDriveRootId = string.Empty;

                if (!string.IsNullOrWhiteSpace(settings.CredentialsJsonPath) && IoFile.Exists(settings.CredentialsJsonPath))
                {
                    using var stream = new FileStream(settings.CredentialsJsonPath, FileMode.Open, FileAccess.Read, FileShare.Read);
                    var secrets = (await GoogleClientSecrets.FromStreamAsync(stream, ct).ConfigureAwait(false)).Secrets;
                    var cred = await GoogleWebAuthorizationBroker.AuthorizeAsync(
                        secrets,
                        Scopes,
                        "user",
                        ct,
                        new FileDataStore(GDriveSettings.TokenStoreDir, fullPath: true)).ConfigureAwait(false);

                    _service = CreateDriveService(cred);
                    await ResolveRootIdAsync(ct).ConfigureAwait(false);
                    return (true, "Authenticated via Credentials JSON.");
                }

                if (!string.IsNullOrWhiteSpace(settings.ClientId) && !string.IsNullOrWhiteSpace(settings.ClientSecret))
                {
                    var secrets = new ClientSecrets
                    {
                        ClientId = settings.ClientId.Trim(),
                        ClientSecret = settings.ClientSecret.Trim()
                    };

                    var cred = await GoogleWebAuthorizationBroker.AuthorizeAsync(
                        secrets,
                        Scopes,
                        "user",
                        ct,
                        new FileDataStore(GDriveSettings.TokenStoreDir, fullPath: true)).ConfigureAwait(false);

                    _service = CreateDriveService(cred);
                    await ResolveRootIdAsync(ct).ConfigureAwait(false);
                    return (true, "Authenticated via OAuth Client Credentials.");
                }

                if (!string.IsNullOrWhiteSpace(settings.ApiKey))
                {
                    _service = CreateDriveService(null, settings.ApiKey.Trim());
                    IsReadOnlyApiKey = true;
                    return (true, "Initialized with API Key (read-only public access; OAuth recommended for private backup).");
                }

                return (false, "No Google Drive API credentials configured.");
            }
            catch (Exception ex)
            {
                _service?.Dispose();
                _service = null;
                return (false, $"Authentication failed: {ex.Message}");
            }
        }

        public void SignOut(GDriveIndexStore? store = null)
        {
            try
            {
                _service?.Dispose();
                _service = null;
                _myDriveRootId = string.Empty;
                IsReadOnlyApiKey = false;
                if (Directory.Exists(GDriveSettings.TokenStoreDir))
                {
                    Directory.Delete(GDriveSettings.TokenStoreDir, recursive: true);
                }
                store?.ClearAll();
            }
            catch (Exception ex)
            {
                AppLogger.Warn("GDRIVE", $"SignOut cleanup warning: {ex.Message}");
            }
        }

        private async Task ResolveRootIdAsync(CancellationToken ct)
        {
            if (_service == null) return;
            try
            {
                var req = _service.Files.Get("root");
                req.Fields = "id";
                var root = await req.ExecuteAsync(ct).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(root?.Id))
                {
                    _myDriveRootId = root.Id;
                }
            }
            catch (Exception ex)
            {
                AppLogger.Warn("GDRIVE", $"Could not resolve My Drive root ID: {ex.Message}");
            }
        }

        public async Task<DriveAccountInfo> GetAccountInfoAsync(CancellationToken ct = default)
        {
            if (_service == null) return new DriveAccountInfo { IsAuthenticated = false };

            try
            {
                var req = _service.About.Get();
                req.Fields = "user(displayName, emailAddress), storageQuota(limit, usage)";
                var about = await req.ExecuteAsync(ct).ConfigureAwait(false);

                if (string.IsNullOrEmpty(_myDriveRootId))
                    await ResolveRootIdAsync(ct).ConfigureAwait(false);

                return new DriveAccountInfo
                {
                    IsAuthenticated = true,
                    DisplayName = about.User?.DisplayName ?? "Google User",
                    EmailAddress = about.User?.EmailAddress ?? "Connected",
                    QuotaUsedBytes = about.StorageQuota?.Usage ?? 0,
                    QuotaTotalBytes = about.StorageQuota?.Limit ?? 0,
                    RootFolderId = string.IsNullOrEmpty(_myDriveRootId) ? "root" : _myDriveRootId
                };
            }
            catch (Exception ex)
            {
                AppLogger.Warn("GDRIVE", $"GetAccountInfoAsync failed: {ex.Message}");
                return new DriveAccountInfo { IsAuthenticated = false };
            }
        }

        public async Task<(int TotalItems, string StartPageToken)> BootstrapFullIndexAsync(
            GDriveIndexStore store,
            IProgress<string>? status = null,
            CancellationToken ct = default)
        {
            EnsureConnected();
            if (string.IsNullOrEmpty(_myDriveRootId))
                await ResolveRootIdAsync(ct).ConfigureAwait(false);

            status?.Report("Fetching Google Drive change token...");
            var tokenReq = _service!.Changes.GetStartPageToken();
            var tokenResp = await tokenReq.ExecuteAsync(ct).ConfigureAwait(false);
            string startToken = tokenResp.StartPageTokenValue ?? string.Empty;

            var allItems = new List<RemoteDriveItem>(4096);
            string? pageToken = null;
            int pageNum = 0;

            do
            {
                ct.ThrowIfCancellationRequested();
                pageNum++;
                var listReq = _service.Files.List();
                listReq.Q = "trashed = false";
                listReq.Spaces = "drive";
                listReq.PageSize = 1000;
                listReq.PageToken = pageToken;
                listReq.Fields = "nextPageToken, files(id, name, mimeType, size, md5Checksum, modifiedTime, parents, trashed)";

                var res = await listReq.ExecuteAsync(ct).ConfigureAwait(false);
                if (res.Files != null)
                {
                    foreach (var f in res.Files)
                    {
                        allItems.Add(ToRemoteItem(f));
                    }
                }

                status?.Report($"Indexing Google Drive metadata: {allItems.Count:N0} items (page {pageNum})...");
                pageToken = res.NextPageToken;
            } while (!string.IsNullOrEmpty(pageToken));

            store.ReplaceAllRemoteItems(allItems, startToken, _myDriveRootId);
            return (allItems.Count, startToken);
        }

        public async Task<(int DeltaCount, string NewPageToken)> ApplyDeltaChangesAsync(
            GDriveIndexStore store,
            IProgress<string>? status = null,
            CancellationToken ct = default)
        {
            EnsureConnected();
            string? savedToken = store.GetMeta("start_page_token");
            if (string.IsNullOrWhiteSpace(savedToken))
            {
                var boot = await BootstrapFullIndexAsync(store, status, ct).ConfigureAwait(false);
                return (boot.TotalItems, boot.StartPageToken);
            }

            if (string.IsNullOrEmpty(_myDriveRootId))
            {
                string? storedRoot = store.GetMeta("root_folder_id");
                if (!string.IsNullOrEmpty(storedRoot)) _myDriveRootId = storedRoot;
                else await ResolveRootIdAsync(ct).ConfigureAwait(false);
            }

            var deltas = new List<(string FileId, bool Removed, RemoteDriveItem? Item)>();
            string? pageToken = savedToken;
            string newStartToken = savedToken;

            try
            {
                do
                {
                    ct.ThrowIfCancellationRequested();
                    var req = _service!.Changes.List(pageToken);
                    req.PageSize = 1000;
                    req.IncludeRemoved = true;
                    req.Spaces = "drive";
                    req.Fields = "nextPageToken, newStartPageToken, changes(fileId, removed, file(id, name, mimeType, size, md5Checksum, modifiedTime, parents, trashed))";

                    var resp = await req.ExecuteAsync(ct).ConfigureAwait(false);
                    if (resp.Changes != null)
                    {
                        foreach (var ch in resp.Changes)
                        {
                            if (string.IsNullOrWhiteSpace(ch.FileId)) continue;
                            bool removed = ch.Removed == true || ch.File == null || ch.File.Trashed == true;
                            RemoteDriveItem? item = removed ? null : ToRemoteItem(ch.File!);
                            deltas.Add((ch.FileId, removed, item));
                        }
                    }

                    if (!string.IsNullOrEmpty(resp.NewStartPageToken))
                        newStartToken = resp.NewStartPageToken;

                    pageToken = resp.NextPageToken;
                } while (!string.IsNullOrEmpty(pageToken));
            }
            catch (GoogleApiException ex) when ((int)ex.HttpStatusCode is 400 or 410)
            {
                AppLogger.Warn("GDRIVE", $"Change token expired ({ex.HttpStatusCode}); running fast bulk re-index.");
                var boot = await BootstrapFullIndexAsync(store, status, ct).ConfigureAwait(false);
                return (boot.TotalItems, boot.StartPageToken);
            }

            if (deltas.Count > 0 || newStartToken != savedToken)
            {
                store.ApplyRemoteDeltas(deltas, newStartToken);
            }
            else
            {
                store.SetMeta("last_delta_utc", DateTime.UtcNow.ToString("O"));
            }

            return (deltas.Count, newStartToken);
        }

        public async Task<RemoteDriveItem?> GetSingleFileMetadataAsync(string fileId, CancellationToken ct = default)
        {
            EnsureConnected();
            try
            {
                var req = _service!.Files.Get(fileId);
                req.Fields = "id, name, mimeType, size, md5Checksum, modifiedTime, parents, trashed";
                var f = await req.ExecuteAsync(ct).ConfigureAwait(false);
                if (f == null || f.Trashed == true) return null;
                return ToRemoteItem(f);
            }
            catch (GoogleApiException ex) when ((int)ex.HttpStatusCode == 404)
            {
                return null;
            }
        }

        public async Task<List<RemoteDriveItem>> ListSubfoldersLiveAsync(
            string parentId,
            GDriveIndexStore store,
            CancellationToken ct = default)
        {
            EnsureConnected();
            if (string.IsNullOrEmpty(_myDriveRootId))
                await ResolveRootIdAsync(ct).ConfigureAwait(false);

            string queryParent = string.IsNullOrWhiteSpace(parentId) ? "root" : parentId;
            var results = new List<RemoteDriveItem>();
            string? pageToken = null;

            do
            {
                var req = _service!.Files.List();
                req.Q = $"'{EscapeQueryLiteral(queryParent)}' in parents and mimeType = 'application/vnd.google-apps.folder' and trashed = false";
                req.Spaces = "drive";
                req.PageSize = 1000;
                req.PageToken = pageToken;
                req.Fields = "nextPageToken, files(id, name, mimeType, modifiedTime, parents, trashed)";

                var resp = await req.ExecuteAsync(ct).ConfigureAwait(false);
                if (resp.Files != null)
                {
                    foreach (var f in resp.Files)
                    {
                        var item = ToRemoteItem(f);
                        item.ParentId = queryParent;
                        results.Add(item);
                        store.UpsertRemoteItem(item);
                    }
                }
                pageToken = resp.NextPageToken;
            } while (!string.IsNullOrEmpty(pageToken));

            return results;
        }

        public async Task<string> GetOrCreateFolderAsync(
            string folderName,
            string parentId,
            GDriveIndexStore store,
            CancellationToken ct = default)
        {
            EnsureConnected();
            string effectiveParent = string.IsNullOrWhiteSpace(parentId) ? "root" : parentId;

            var cached = store.FindChildByName(effectiveParent, folderName, isFolder: true);
            if (cached != null)
                return cached.Id;

            var listReq = _service!.Files.List();
            listReq.Q = $"'{EscapeQueryLiteral(effectiveParent)}' in parents and name = '{EscapeQueryLiteral(folderName)}' and mimeType = 'application/vnd.google-apps.folder' and trashed = false";
            listReq.Spaces = "drive";
            listReq.Fields = "files(id, name, mimeType, modifiedTime, parents, trashed)";
            var existing = await listReq.ExecuteAsync(ct).ConfigureAwait(false);

            if (existing.Files != null && existing.Files.Count > 0)
            {
                var item = ToRemoteItem(existing.Files[0]);
                item.ParentId = effectiveParent;
                store.UpsertRemoteItem(item);
                return item.Id;
            }

            var meta = new DriveFile
            {
                Name = folderName,
                MimeType = "application/vnd.google-apps.folder",
                Parents = [effectiveParent]
            };

            var createReq = _service.Files.Create(meta);
            createReq.Fields = "id, name, mimeType, modifiedTime, parents, trashed";
            var created = await createReq.ExecuteAsync(ct).ConfigureAwait(false);
            var createdItem = ToRemoteItem(created);
            createdItem.ParentId = effectiveParent;
            store.UpsertRemoteItem(createdItem);
            return createdItem.Id;
        }

        public async Task<RemoteDriveItem> UploadFileAsync(
            string localFilePath,
            string parentFolderId,
            string? existingFileId,
            GDriveIndexStore store,
            IProgress<double>? progress = null,
            CancellationToken ct = default)
        {
            EnsureConnected();
            if (!IoFile.Exists(localFilePath))
                throw new FileNotFoundException("Local file not found.", localFilePath);

            var fi = new FileInfo(localFilePath);
            string mimeType = GetMimeType(fi.Extension);
            long totalLength = fi.Length;
            string effectiveParent = string.IsNullOrWhiteSpace(parentFolderId) ? "root" : parentFolderId;

            using var stream = new FileStream(localFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

            DriveFile? responseFile;
            if (!string.IsNullOrWhiteSpace(existingFileId))
            {
                var updateMeta = new DriveFile
                {
                    Name = fi.Name,
                    ModifiedTimeDateTimeOffset = fi.LastWriteTimeUtc
                };

                var updateReq = _service!.Files.Update(updateMeta, existingFileId, stream, mimeType);
                updateReq.ChunkSize = ResumableUpload.MinimumChunkSize * 8; // 2 MB chunks
                updateReq.Fields = "id, name, mimeType, size, md5Checksum, modifiedTime, parents, trashed";
                updateReq.ProgressChanged += p =>
                {
                    if (totalLength > 0 && progress != null)
                        progress.Report(Math.Clamp(p.BytesSent * 100.0 / totalLength, 0, 100));
                };

                var result = await updateReq.UploadAsync(ct).ConfigureAwait(false);
                if (result.Status == UploadStatus.Failed)
                    throw result.Exception ?? new IOException("Google Drive file update failed.");

                responseFile = updateReq.ResponseBody;
            }
            else
            {
                var createMeta = new DriveFile
                {
                    Name = fi.Name,
                    Parents = [effectiveParent],
                    ModifiedTimeDateTimeOffset = fi.LastWriteTimeUtc
                };

                var createReq = _service!.Files.Create(createMeta, stream, mimeType);
                createReq.ChunkSize = ResumableUpload.MinimumChunkSize * 8;
                createReq.Fields = "id, name, mimeType, size, md5Checksum, modifiedTime, parents, trashed";
                createReq.ProgressChanged += p =>
                {
                    if (totalLength > 0 && progress != null)
                        progress.Report(Math.Clamp(p.BytesSent * 100.0 / totalLength, 0, 100));
                };

                var result = await createReq.UploadAsync(ct).ConfigureAwait(false);
                if (result.Status == UploadStatus.Failed)
                    throw result.Exception ?? new IOException("Google Drive file upload failed.");

                responseFile = createReq.ResponseBody;
            }

            if (responseFile == null)
                throw new IOException("Google Drive upload succeeded without returning metadata.");

            var remoteItem = ToRemoteItem(responseFile);
            if (string.IsNullOrWhiteSpace(remoteItem.ParentId))
                remoteItem.ParentId = effectiveParent;
            store.UpsertRemoteItem(remoteItem);
            return remoteItem;
        }

        public async Task<bool> TrashFileAsync(
            string fileId,
            GDriveIndexStore store,
            CancellationToken ct = default)
        {
            EnsureConnected();
            if (string.IsNullOrWhiteSpace(fileId)) return false;

            try
            {
                var req = _service!.Files.Update(new DriveFile { Trashed = true }, fileId);
                req.Fields = "id, trashed";
                await req.ExecuteAsync(ct).ConfigureAwait(false);
                store.RemoveRemoteItem(fileId);
                return true;
            }
            catch (GoogleApiException ex) when ((int)ex.HttpStatusCode == 404)
            {
                store.RemoveRemoteItem(fileId);
                return true;
            }
        }

        public async Task<RemoteDriveItem> RenameOrMoveFileAsync(
            string fileId,
            string newName,
            string? oldParentId,
            string? newParentId,
            GDriveIndexStore store,
            CancellationToken ct = default)
        {
            EnsureConnected();
            var meta = new DriveFile { Name = newName };
            var req = _service!.Files.Update(meta, fileId);
            if (!string.IsNullOrWhiteSpace(newParentId) &&
                !string.Equals(oldParentId, newParentId, StringComparison.Ordinal))
            {
                req.AddParents = newParentId;
                if (!string.IsNullOrWhiteSpace(oldParentId))
                    req.RemoveParents = oldParentId;
            }
            req.Fields = "id, name, mimeType, size, md5Checksum, modifiedTime, parents, trashed";

            var updated = await req.ExecuteAsync(ct).ConfigureAwait(false);
            var item = ToRemoteItem(updated);
            if (string.IsNullOrWhiteSpace(item.ParentId) && !string.IsNullOrWhiteSpace(newParentId))
                item.ParentId = newParentId;
            store.UpsertRemoteItem(item);
            return item;
        }

        public async Task<bool> IsFolderEmptyLiveAsync(string folderId, CancellationToken ct = default)
        {
            EnsureConnected();
            if (string.IsNullOrWhiteSpace(folderId) || folderId == "root") return false;

            var req = _service!.Files.List();
            req.Q = $"'{EscapeQueryLiteral(folderId)}' in parents and trashed = false";
            req.Spaces = "drive";
            req.PageSize = 1;
            req.Fields = "files(id)";
            var resp = await req.ExecuteAsync(ct).ConfigureAwait(false);
            return resp.Files == null || resp.Files.Count == 0;
        }

        public async Task DownloadFileAsync(
            string fileId,
            string destinationLocalPath,
            IProgress<double>? progress = null,
            CancellationToken ct = default)
        {
            EnsureConnected();
            string? dir = Path.GetDirectoryName(destinationLocalPath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                Directory.CreateDirectory(dir);

            var metaReq = _service!.Files.Get(fileId);
            metaReq.Fields = "id, name, size, modifiedTime";
            var meta = await metaReq.ExecuteAsync(ct).ConfigureAwait(false);
            long totalBytes = meta.Size ?? 0;

            string tmpPath = destinationLocalPath + ".xbtmp";
            try
            {
                using (var fs = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    var dlReq = _service.Files.Get(fileId);
                    dlReq.MediaDownloader.ProgressChanged += p =>
                    {
                        if (totalBytes > 0 && progress != null)
                            progress.Report(Math.Clamp(p.BytesDownloaded * 100.0 / totalBytes, 0, 100));
                    };
                    var dlProgress = await dlReq.DownloadAsync(fs, ct).ConfigureAwait(false);
                    if (dlProgress.Status == Google.Apis.Download.DownloadStatus.Failed)
                        throw dlProgress.Exception ?? new IOException("Download failed.");
                }

                IoFile.Move(tmpPath, destinationLocalPath, overwrite: true);
                if (meta.ModifiedTimeDateTimeOffset.HasValue)
                {
                    IoFile.SetLastWriteTimeUtc(destinationLocalPath, meta.ModifiedTimeDateTimeOffset.Value.UtcDateTime);
                }
            }
            catch
            {
                try { if (IoFile.Exists(tmpPath)) IoFile.Delete(tmpPath); } catch { }
                throw;
            }
        }

        public static async Task<string> ComputeLocalMd5Async(
            string filePath,
            long knownSize,
            long knownMtimeUtcTicks,
            GDriveIndexStore store,
            CancellationToken ct)
        {
            if (store.TryGetCachedLocalMd5(filePath, knownSize, knownMtimeUtcTicks, out string cached))
                return cached;

            using var md5 = MD5.Create();
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 81920, FileOptions.Asynchronous | FileOptions.SequentialScan);
            byte[] hash = await md5.ComputeHashAsync(fs, ct).ConfigureAwait(false);
            string hex = Convert.ToHexString(hash).ToLowerInvariant();
            store.UpsertLocalMd5(filePath, knownSize, knownMtimeUtcTicks, hex);
            return hex;
        }

        private RemoteDriveItem ToRemoteItem(DriveFile f)
        {
            string parent = (f.Parents != null && f.Parents.Count > 0) ? f.Parents[0] : "root";
            if (!string.IsNullOrEmpty(_myDriveRootId) && string.Equals(parent, _myDriveRootId, StringComparison.Ordinal))
            {
                parent = "root";
            }

            return new RemoteDriveItem
            {
                Id = f.Id ?? string.Empty,
                Name = f.Name ?? string.Empty,
                MimeType = f.MimeType ?? string.Empty,
                Size = f.Size ?? 0,
                Md5Checksum = (f.Md5Checksum ?? string.Empty).ToLowerInvariant(),
                ModifiedUtcTicks = f.ModifiedTimeDateTimeOffset?.UtcDateTime.Ticks ?? 0,
                ParentId = parent,
                Trashed = f.Trashed == true
            };
        }

        private void EnsureConnected()
        {
            if (_service == null)
                throw new InvalidOperationException("Google Drive API is not connected.");
        }

        private static string EscapeQueryLiteral(string literal) =>
            literal.Replace("\\", "\\\\").Replace("'", "\\'");

        private static string GetMimeType(string extension) => extension.ToLowerInvariant() switch
        {
            ".txt" => "text/plain",
            ".md" => "text/markdown",
            ".pdf" => "application/pdf",
            ".doc" or ".docx" => "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
            ".xls" or ".xlsx" => "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".zip" => "application/zip",
            ".json" => "application/json",
            ".html" or ".htm" => "text/html",
            _ => "application/octet-stream"
        };

        public void Dispose()
        {
            _service?.Dispose();
            _service = null;
        }
    }
}
