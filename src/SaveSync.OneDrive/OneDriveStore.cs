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

namespace SaveSync.OneDrive
{
    /// <summary>
    /// <see cref="ICloudStore"/> on OneDrive, in the app's own folder (Apps/Syncer), under a folder named in the
    /// settings (default "PlayniteSaveSync"):
    /// <code>
    /// Apps/Syncer/PlayniteSaveSync/&lt;SyncId&gt;/game.json, state.json, snapshots/*.zip, sessions/&lt;pc&gt;.json
    /// </code>
    /// <para>
    /// OneDrive addresses files by path, creates missing folders on write, replaces a file in place, and shows
    /// another PC a change at once (all checked in the spike), so this store needs no ID cache and no numbered files.
    /// </para>
    /// <para>
    /// The state is written with If-Match: the eTag of the state this store last read for the game. If another PC
    /// wrote it since, OneDrive refuses (412) and <see cref="CloudStateChangedException"/> tells the engine to decide
    /// again. Even the moment between the engine's re-check and the write is covered.
    /// </para>
    /// </summary>
    public sealed class OneDriveStore : ICloudStore
    {
        public const string DefaultRootFolderName = "PlayniteSaveSync";

        private const string ConfigFile = "game.json";
        private const string StateFile = "state.json";
        private const string SnapshotsFolder = "snapshots";
        private const string SessionsFolder = "sessions";

        private static readonly Regex SafeName = new Regex(@"^[\p{L}\p{N}][\p{L}\p{N}._-]{0,199}$", RegexOptions.CultureInvariant);

        private readonly GraphClient graph;

        // The eTag of each game's state as last read (null: read and absent). Used for If-Match when writing it.
        private readonly ConcurrentDictionary<string, StateSeen> seenStates = new ConcurrentDictionary<string, StateSeen>(StringComparer.Ordinal);

        public OneDriveStore(GraphClient graph, string rootFolderName = DefaultRootFolderName)
        {
            this.graph = graph;
            RootFolderName = rootFolderName;
        }

        public string RootFolderName { get; }

        public async Task<IReadOnlyList<string>> ListGameIdsAsync(CancellationToken cancel)
        {
            return (await graph.ListChildrenAsync(RootFolderName, cancel).ConfigureAwait(false))
                .Where(i => i.IsFolder && SyncIds.IsValid(i.Name))
                .Select(i => i.Name)
                .OrderBy(n => n, StringComparer.Ordinal)
                .ToList();
        }

        public async Task<GameSyncConfig> GetConfigAsync(string syncId, CancellationToken cancel)
        {
            var item = await graph.GetItemAsync(GamePath(syncId, ConfigFile), cancel).ConfigureAwait(false);
            var bytes = item == null ? null : await graph.DownloadBytesAsync(item, cancel).ConfigureAwait(false);
            return bytes == null ? null : Json.FromBytes<GameSyncConfig>(bytes);
        }

        public Task PutConfigAsync(GameSyncConfig config, CancellationToken cancel)
        {
            return graph.UploadAsync(GamePath(config.SyncId, ConfigFile), new MemoryStream(Json.ToBytes(config), false), null, cancel);
        }

        /// <summary>The metadata first, then the contents: so the eTag kept for If-Match is never newer than what was read.</summary>
        public async Task<CloudState> GetStateAsync(string syncId, CancellationToken cancel)
        {
            var item = await graph.GetItemAsync(GamePath(syncId, StateFile), cancel).ConfigureAwait(false);
            var bytes = item == null ? null : await graph.DownloadBytesAsync(item, cancel).ConfigureAwait(false);
            seenStates[syncId] = new StateSeen(bytes == null ? null : item.ETag);
            return bytes == null ? null : Json.FromBytes<CloudState>(bytes);
        }

        public async Task PutStateAsync(string syncId, CloudState state, CancellationToken cancel)
        {
            // If-Match only works on a file that exists. A first write (nothing seen) has nothing to compare with.
            var ifMatch = seenStates.TryGetValue(syncId, out var seen) ? seen.ETag : null;
            try
            {
                var written = await graph.UploadAsync(GamePath(syncId, StateFile), new MemoryStream(Json.ToBytes(state), false), ifMatch, cancel).ConfigureAwait(false);
                seenStates[syncId] = new StateSeen(written.ETag);
            }
            catch (OneDriveApiException e) when (e.StatusCode == 412)
            {
                seenStates.TryRemove(syncId, out _);
                throw new CloudStateChangedException("Another PC uploaded saves for this game while this PC was uploading.", e);
            }
        }

        /// <summary>Returns the new file's OneDrive ID, which the engine records in the state.</summary>
        public async Task<string> UploadSnapshotAsync(string syncId, string name, Stream content, CancellationToken cancel)
        {
            var item = await graph.UploadAsync(GamePath(syncId, SnapshotsFolder, CheckName(name)), content, null, cancel).ConfigureAwait(false);
            return item.Id;
        }

        /// <summary>By the ID from the state when there is one; by name if that's gone.</summary>
        public async Task DownloadSnapshotAsync(string syncId, string name, string reference, Stream destination, CancellationToken cancel)
        {
            var path = GamePath(syncId, SnapshotsFolder, CheckName(name));
            var start = destination.CanSeek ? destination.Position : -1;
            if (reference != null)
            {
                try
                {
                    await graph.DownloadAsync(reference, destination, cancel).ConfigureAwait(false);
                    return;
                }
                catch (OneDriveApiException e) when (e.StatusCode == 404)
                {
                    if (start >= 0)
                    {
                        destination.Position = start;
                        destination.SetLength(start);
                    }
                }
            }

            var item = await graph.GetItemAsync(path, cancel).ConfigureAwait(false)
                       ?? throw new OneDriveApiException(404, "itemNotFound", $"The snapshot '{name}' isn't in OneDrive.");
            await graph.DownloadAsync(item.Id, destination, cancel).ConfigureAwait(false);
        }

        public async Task<IReadOnlyList<SnapshotInfo>> ListSnapshotsAsync(string syncId, CancellationToken cancel)
        {
            return (await graph.ListChildrenAsync(GamePath(syncId, SnapshotsFolder), cancel).ConfigureAwait(false))
                .Where(i => !i.IsFolder && i.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                .Select(i => new SnapshotInfo(i.Name, i.Size))
                .ToList();
        }

        public Task DeleteSnapshotAsync(string syncId, string name, CancellationToken cancel)
        {
            return DeleteAtAsync(GamePath(syncId, SnapshotsFolder, CheckName(name)), cancel);
        }

        public Task PutSessionAsync(string syncId, SessionInfo session, CancellationToken cancel)
        {
            return graph.UploadAsync(GamePath(syncId, SessionsFolder, CheckName(session.Machine) + ".json"), new MemoryStream(Json.ToBytes(session), false), null, cancel);
        }

        public Task DeleteSessionAsync(string syncId, string machine, CancellationToken cancel)
        {
            return DeleteAtAsync(GamePath(syncId, SessionsFolder, CheckName(machine) + ".json"), cancel);
        }

        /// <summary>The markers are read at the same time: each is a request, and requests take about a second.</summary>
        public async Task<IReadOnlyList<SessionInfo>> ListSessionsAsync(string syncId, CancellationToken cancel)
        {
            var files = (await graph.ListChildrenAsync(GamePath(syncId, SessionsFolder), cancel).ConfigureAwait(false))
                .Where(i => !i.IsFolder && i.Name.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                .ToList();
            var reads = await Task.WhenAll(files.Select(f => graph.DownloadBytesAsync(f, cancel))).ConfigureAwait(false);
            var sessions = new List<SessionInfo>();
            foreach (var bytes in reads.Where(b => b != null))
            {
                try
                {
                    var session = Json.FromBytes<SessionInfo>(bytes);
                    if (session != null)
                    {
                        sessions.Add(session);
                    }
                }
                catch (Newtonsoft.Json.JsonException)
                {
                    // A corrupt marker is ignored; it only drives a warning.
                }
            }

            return sessions;
        }

        /// <summary>Paths need no looking up; just make sure the next sync won't wait for a new access token.</summary>
        public Task PrepareAsync(string syncId, CancellationToken cancel) => graph.WarmUpAsync(cancel);

        private async Task DeleteAtAsync(string path, CancellationToken cancel)
        {
            var item = await graph.GetItemAsync(path, cancel).ConfigureAwait(false);
            if (item != null)
            {
                await graph.DeleteAsync(item.Id, cancel).ConfigureAwait(false);
            }
        }

        private string GamePath(string syncId, params string[] parts)
        {
            SyncIds.Validate(syncId);
            return string.Join("/", new[] { RootFolderName, syncId }.Concat(parts));
        }

        private static string CheckName(string name)
        {
            if (name == null || !SafeName.IsMatch(name))
            {
                throw new ArgumentException($"'{name}' isn't a safe file name.");
            }

            return name;
        }

        private sealed class StateSeen
        {
            public StateSeen(string eTag)
            {
                ETag = eTag;
            }

            public string ETag { get; }
        }
    }
}
