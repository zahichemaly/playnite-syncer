using SaveSync.Core;
using SaveSync.Core.Cloud;
using SaveSync.Core.Model;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace SaveSync.GoogleDrive
{
    /// <summary>
    /// <see cref="ICloudStore"/> on Google Drive, under a folder in My Drive (default "PlayniteSaveSync"):
    /// <code>
    /// PlayniteSaveSync/&lt;SyncId&gt;/game.json, state.json, snapshots/*.zip, sessions/&lt;pc&gt;.json
    /// </code>
    /// Drive identifies files by ID, not path, and its name search can lag a few seconds behind a new file.
    /// So the IDs this store finds or creates are cached: later reads and writes go straight to the ID, which is
    /// always up to date. If a cached ID turns out to be gone (deleted elsewhere), the cache is dropped and the
    /// operation retried once.
    /// </summary>
    public sealed class GoogleDriveStore : ICloudStore
    {
        public const string DefaultRootFolderName = "PlayniteSaveSync";

        private const string ConfigFile = "game.json";
        private const string StateFile = "state.json";
        private const string SnapshotsFolder = "snapshots";
        private const string SessionsFolder = "sessions";
        private const string JsonMime = "application/json";

        private static readonly Regex SafeName = new Regex(@"^[\p{L}\p{N}][\p{L}\p{N}._-]{0,199}$", RegexOptions.CultureInvariant);

        private readonly DriveClient drive;
        private readonly string rootParentId;
        private readonly ConcurrentDictionary<string, string> ids = new ConcurrentDictionary<string, string>(StringComparer.Ordinal);

        // Folder IDs seen in a listing. Used like the cache, but kept apart so listings never report them back
        // (a folder deleted elsewhere must disappear from the next listing).
        private readonly ConcurrentDictionary<string, string> listedIds = new ConcurrentDictionary<string, string>(StringComparer.Ordinal);

        // IDs this store deleted: Drive's search can still return them for a few seconds.
        private readonly ConcurrentDictionary<string, bool> deleted = new ConcurrentDictionary<string, bool>(StringComparer.Ordinal);
        private readonly SemaphoreSlim createLock = new SemaphoreSlim(1, 1);

        /// <param name="rootParentId">"root" is My Drive.</param>
        public GoogleDriveStore(DriveClient drive, string rootFolderName = DefaultRootFolderName, string rootParentId = "root")
        {
            this.drive = drive;
            RootFolderName = rootFolderName;
            this.rootParentId = rootParentId;
        }

        public string RootFolderName { get; }

        /// <summary>The root folder's ID, or null if it doesn't exist yet.</summary>
        public Task<string> FindRootFolderIdAsync(CancellationToken cancel) => FolderAsync(rootParentId, RootFolderName, false, cancel);

        public Task<IReadOnlyList<string>> ListGameIdsAsync(CancellationToken cancel)
        {
            return Fresh<IReadOnlyList<string>>(async () =>
            {
                var root = await FolderAsync(rootParentId, RootFolderName, false, cancel).ConfigureAwait(false);
                if (root == null)
                {
                    return new string[0];
                }

                var folders = (await ListLiveChildrenAsync(root, cancel).ConfigureAwait(false)).Where(f => f.IsFolder).ToList();

                // Remember each game folder's ID (the oldest if two PCs raced to create it, as FolderAsync picks),
                // so the next sync of that game doesn't have to search for it.
                foreach (var group in folders.GroupBy(f => f.Name, StringComparer.Ordinal))
                {
                    listedIds[Key(root, group.Key)] = Oldest(group).Id;
                }

                // Folders this process created moments ago may not be searchable yet; add them from the cache.
                return folders
                    .Select(f => f.Name)
                    .Concat(CachedNamesIn(root))
                    .Where(SyncIds.IsValid)
                    .Distinct(StringComparer.Ordinal)
                    .OrderBy(n => n, StringComparer.Ordinal)
                    .ToList();
            });
        }

        /// <summary>
        /// Looks up the IDs the next launch and quit syncs of this game need (state.json, the sessions and snapshots
        /// folders), so they don't have to.
        /// </summary>
        public Task PrepareAsync(string syncId, CancellationToken cancel)
        {
            return Fresh(async () =>
            {
                var game = await GameFolderAsync(syncId, false, cancel).ConfigureAwait(false);
                if (game != null)
                {
                    await Task.WhenAll(
                        FileIdAsync(game, StateFile, cancel),
                        FolderAsync(game, SessionsFolder, false, cancel),
                        FolderAsync(game, SnapshotsFolder, false, cancel)).ConfigureAwait(false);
                }

                return 0;
            });
        }

        public Task<GameSyncConfig> GetConfigAsync(string syncId, CancellationToken cancel)
        {
            return Fresh(async () => await ReadJsonAsync<GameSyncConfig>(await GameFolderAsync(syncId, false, cancel).ConfigureAwait(false), ConfigFile, cancel).ConfigureAwait(false));
        }

        public Task PutConfigAsync(GameSyncConfig config, CancellationToken cancel)
        {
            return Fresh(async () => await WriteJsonAsync(await GameFolderAsync(config.SyncId, true, cancel).ConfigureAwait(false), ConfigFile, config, cancel).ConfigureAwait(false));
        }

        public Task<CloudState> GetStateAsync(string syncId, CancellationToken cancel)
        {
            return Fresh(async () => await ReadJsonAsync<CloudState>(await GameFolderAsync(syncId, false, cancel).ConfigureAwait(false), StateFile, cancel).ConfigureAwait(false));
        }

        public Task PutStateAsync(string syncId, CloudState state, CancellationToken cancel)
        {
            return Fresh(async () => await WriteJsonAsync(await GameFolderAsync(syncId, true, cancel).ConfigureAwait(false), StateFile, state, cancel).ConfigureAwait(false));
        }

        /// <summary>Returns the new file's Drive ID, which the engine records in state.json.</summary>
        public async Task<string> UploadSnapshotAsync(string syncId, string name, Stream content, CancellationToken cancel)
        {
            CheckName(name);
            var source = content.CanSeek ? content : await BufferAsync(content, cancel).ConfigureAwait(false);
            var start = source.Position;
            return await Fresh(async () =>
            {
                source.Position = start;
                var folder = await SubfolderAsync(syncId, SnapshotsFolder, true, cancel).ConfigureAwait(false);
                var file = await drive.CreateFileAsync(folder, name, source, "application/zip", null, cancel).ConfigureAwait(false);
                ids[Key(folder, name)] = file.Id;
                return file.Id;
            }).ConfigureAwait(false);
        }

        /// <summary>Uses the file ID from state.json when there is one: a snapshot another PC just uploaded may not be searchable yet.</summary>
        public async Task DownloadSnapshotAsync(string syncId, string name, string reference, Stream destination, CancellationToken cancel)
        {
            CheckName(name);
            var start = destination.CanSeek ? destination.Position : -1;
            if (reference != null)
            {
                try
                {
                    await drive.DownloadAsync(reference, destination, cancel).ConfigureAwait(false);
                    return;
                }
                catch (DriveApiException e) when (e.StatusCode == 404)
                {
                    // Gone (or never existed); fall back to looking it up by name.
                }
            }

            await Fresh(async () =>
            {
                if (start >= 0)
                {
                    destination.Position = start;
                    destination.SetLength(start);
                }

                var folder = await SubfolderAsync(syncId, SnapshotsFolder, false, cancel).ConfigureAwait(false);
                var id = folder == null ? null : await FileIdAsync(folder, name, cancel).ConfigureAwait(false);
                if (id == null)
                {
                    throw new DriveApiException(404, $"The snapshot '{name}' isn't in Google Drive.");
                }

                await drive.DownloadAsync(id, destination, cancel).ConfigureAwait(false);
                return 0;
            }).ConfigureAwait(false);
        }

        public Task<IReadOnlyList<SnapshotInfo>> ListSnapshotsAsync(string syncId, CancellationToken cancel)
        {
            return Fresh<IReadOnlyList<SnapshotInfo>>(async () =>
            {
                var folder = await SubfolderAsync(syncId, SnapshotsFolder, false, cancel).ConfigureAwait(false);
                if (folder == null)
                {
                    return new SnapshotInfo[0];
                }

                var files = (await ListLiveChildrenAsync(folder, cancel).ConfigureAwait(false))
                    .Where(f => !f.IsFolder && f.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                    .ToList();

                // Snapshots uploaded by this process moments ago may not be searchable yet; add them from the cache.
                var listed = new HashSet<string>(files.Select(f => f.Name), StringComparer.Ordinal);
                var result = files.Select(f => new SnapshotInfo(f.Name, f.Size ?? 0)).ToList();
                foreach (var cached in CachedNamesIn(folder).Where(n => n.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) && !listed.Contains(n)))
                {
                    var file = await drive.GetAsync(ids[Key(folder, cached)], cancel).ConfigureAwait(false);
                    result.Add(new SnapshotInfo(file.Name, file.Size ?? 0));
                }

                return result;
            });
        }

        public Task DeleteSnapshotAsync(string syncId, string name, CancellationToken cancel)
        {
            CheckName(name);
            return Fresh(async () =>
            {
                var folder = await SubfolderAsync(syncId, SnapshotsFolder, false, cancel).ConfigureAwait(false);
                if (folder != null)
                {
                    await DeleteAllNamedAsync(folder, name, cancel).ConfigureAwait(false);
                }

                return 0;
            });
        }

        public Task PutSessionAsync(string syncId, SessionInfo session, CancellationToken cancel)
        {
            var fileName = CheckName(session.Machine) + ".json";
            return Fresh(async () => await WriteJsonAsync(await SubfolderAsync(syncId, SessionsFolder, true, cancel).ConfigureAwait(false), fileName, session, cancel).ConfigureAwait(false));
        }

        public Task DeleteSessionAsync(string syncId, string machine, CancellationToken cancel)
        {
            var fileName = CheckName(machine) + ".json";
            return Fresh(async () =>
            {
                var folder = await SubfolderAsync(syncId, SessionsFolder, false, cancel).ConfigureAwait(false);
                if (folder != null)
                {
                    await DeleteAllNamedAsync(folder, fileName, cancel).ConfigureAwait(false);
                }

                return 0;
            });
        }

        public Task<IReadOnlyList<SessionInfo>> ListSessionsAsync(string syncId, CancellationToken cancel)
        {
            return Fresh<IReadOnlyList<SessionInfo>>(async () =>
            {
                var folder = await SubfolderAsync(syncId, SessionsFolder, false, cancel).ConfigureAwait(false);
                if (folder == null)
                {
                    return new SessionInfo[0];
                }

                var fileIds = (await ListLiveChildrenAsync(folder, cancel).ConfigureAwait(false))
                    .Where(f => !f.IsFolder && f.Name.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                    .ToDictionary(f => f.Name, f => f.Id, StringComparer.Ordinal);
                foreach (var cached in CachedNamesIn(folder).Where(n => n.EndsWith(".json", StringComparison.OrdinalIgnoreCase)))
                {
                    fileIds[cached] = ids[Key(folder, cached)];
                }

                var sessions = new List<SessionInfo>();
                foreach (var id in fileIds.Values.Distinct(StringComparer.Ordinal))
                {
                    try
                    {
                        var session = Json.FromBytes<SessionInfo>(await drive.DownloadBytesAsync(id, cancel).ConfigureAwait(false));
                        if (session != null)
                        {
                            sessions.Add(session);
                        }
                    }
                    catch (DriveApiException e) when (e.StatusCode == 404)
                    {
                        // Deleted since it was listed.
                    }
                    catch (Newtonsoft.Json.JsonException)
                    {
                        // A corrupt marker is ignored; it only drives a warning.
                    }
                }

                return sessions;
            });
        }

        private async Task<string> GameFolderAsync(string syncId, bool create, CancellationToken cancel)
        {
            SyncIds.Validate(syncId);
            var root = await FolderAsync(rootParentId, RootFolderName, create, cancel).ConfigureAwait(false);
            return root == null ? null : await FolderAsync(root, syncId, create, cancel).ConfigureAwait(false);
        }

        private async Task<string> SubfolderAsync(string syncId, string name, bool create, CancellationToken cancel)
        {
            var game = await GameFolderAsync(syncId, create, cancel).ConfigureAwait(false);
            return game == null ? null : await FolderAsync(game, name, create, cancel).ConfigureAwait(false);
        }

        /// <summary>Finds (oldest wins, so PCs that raced to create it agree) or creates a folder; null if absent and not creating.</summary>
        private async Task<string> FolderAsync(string parentId, string name, bool create, CancellationToken cancel)
        {
            var key = Key(parentId, name);
            if (ids.TryGetValue(key, out var cached))
            {
                return cached;
            }

            if (listedIds.TryGetValue(key, out var listed))
            {
                ids[key] = listed;
                return listed;
            }

            var found = Oldest(await drive.FindFoldersAsync(name, parentId, cancel).ConfigureAwait(false));
            if (found == null && create)
            {
                await createLock.WaitAsync(cancel).ConfigureAwait(false);
                try
                {
                    if (ids.TryGetValue(key, out cached))
                    {
                        return cached;
                    }

                    found = Oldest(await drive.FindFoldersAsync(name, parentId, cancel).ConfigureAwait(false))
                            ?? await drive.CreateFolderAsync(name, parentId, cancel).ConfigureAwait(false);
                }
                finally
                {
                    createLock.Release();
                }
            }

            if (found == null)
            {
                return null;
            }

            ids[key] = found.Id;
            return found.Id;
        }

        /// <summary>The newest file with this name in the folder (duplicates can appear if two PCs create it at once).</summary>
        private async Task<string> FileIdAsync(string folderId, string name, CancellationToken cancel)
        {
            var key = Key(folderId, name);
            if (ids.TryGetValue(key, out var cached))
            {
                return cached;
            }

            var newest = (await drive.FindFilesAsync(name, folderId, cancel).ConfigureAwait(false))
                .Where(f => !deleted.ContainsKey(f.Id))
                .OrderByDescending(f => f.ModifiedTime ?? DateTime.MinValue)
                .FirstOrDefault();
            if (newest == null)
            {
                return null;
            }

            ids[key] = newest.Id;
            return newest.Id;
        }

        private async Task<T> ReadJsonAsync<T>(string folderId, string name, CancellationToken cancel) where T : class
        {
            if (folderId == null)
            {
                return null;
            }

            var id = await FileIdAsync(folderId, name, cancel).ConfigureAwait(false);
            return id == null ? null : Json.FromBytes<T>(await drive.DownloadBytesAsync(id, cancel).ConfigureAwait(false));
        }

        private async Task<int> WriteJsonAsync(string folderId, string name, object value, CancellationToken cancel)
        {
            var bytes = Json.ToBytes(value);
            var id = await FileIdAsync(folderId, name, cancel).ConfigureAwait(false);
            var file = id != null
                ? await drive.UpdateContentAsync(id, new MemoryStream(bytes, false), JsonMime, cancel).ConfigureAwait(false)
                : await drive.CreateFileAsync(folderId, name, new MemoryStream(bytes, false), JsonMime, null, cancel).ConfigureAwait(false);
            ids[Key(folderId, name)] = file.Id;
            return 0;
        }

        private async Task DeleteAllNamedAsync(string folderId, string name, CancellationToken cancel)
        {
            var key = Key(folderId, name);
            var targets = new HashSet<string>((await drive.FindFilesAsync(name, folderId, cancel).ConfigureAwait(false)).Select(f => f.Id), StringComparer.Ordinal);
            if (ids.TryRemove(key, out var cached))
            {
                targets.Add(cached);
            }

            foreach (var id in targets)
            {
                await drive.DeleteAsync(id, cancel).ConfigureAwait(false);
                deleted[id] = true;
            }
        }

        private async Task<IEnumerable<DriveFile>> ListLiveChildrenAsync(string folderId, CancellationToken cancel)
        {
            return (await drive.ListChildrenAsync(folderId, cancel).ConfigureAwait(false)).Where(f => !deleted.ContainsKey(f.Id));
        }

        private IEnumerable<string> CachedNamesIn(string folderId)
        {
            var prefix = folderId + "/";
            return ids.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).Select(k => k.Substring(prefix.Length)).ToList();
        }

        /// <summary>Runs an operation; if Drive says something is gone (404), forgets every cached ID and runs it once more.</summary>
        private async Task<T> Fresh<T>(Func<Task<T>> operation)
        {
            try
            {
                return await operation().ConfigureAwait(false);
            }
            catch (DriveApiException e) when (e.StatusCode == 404)
            {
                ids.Clear();
                listedIds.Clear();
                return await operation().ConfigureAwait(false);
            }
        }

        private static DriveFile Oldest(IEnumerable<DriveFile> files)
        {
            return files.OrderBy(f => f.CreatedTime ?? DateTime.MaxValue).ThenBy(f => f.Id, StringComparer.Ordinal).FirstOrDefault();
        }

        private static async Task<Stream> BufferAsync(Stream content, CancellationToken cancel)
        {
            var buffer = new MemoryStream();
            await content.CopyToAsync(buffer, 81920, cancel).ConfigureAwait(false);
            buffer.Position = 0;
            return buffer;
        }

        private static string Key(string parentId, string name) => parentId + "/" + name;

        private static string CheckName(string name)
        {
            if (name == null || !SafeName.IsMatch(name))
            {
                throw new ArgumentException($"'{name}' isn't a safe file name.");
            }

            return name;
        }
    }
}
