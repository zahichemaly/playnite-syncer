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

namespace SaveSync.Dropbox
{
    /// <summary>
    /// <see cref="ICloudStore"/> on Dropbox, in the app's own folder (Apps/Syncer for Playnite), under a folder named
    /// in the settings (default "PlayniteSaveSync"):
    /// <code>
    /// Apps/Syncer for Playnite/PlayniteSaveSync/&lt;SyncId&gt;/game.json, state.json, snapshots/*.zip, sessions/&lt;pc&gt;.json
    /// </code>
    /// <para>
    /// Dropbox addresses files by path, creates missing folders on write, replaces a file in place, and shows another
    /// PC a change at once (all checked in the spike), so this store needs no ID cache and no numbered files.
    /// </para>
    /// <para>
    /// Reading the state gives its rev in the same request. The state is then written only if it still has that rev
    /// ("update"), or, if there was no state, only if there still is none ("add"). If another PC wrote it in between,
    /// Dropbox refuses and <see cref="CloudStateChangedException"/> tells the engine to decide again.
    /// </para>
    /// </summary>
    public sealed class DropboxStore : ICloudStore
    {
        public const string DefaultRootFolderName = "PlayniteSaveSync";

        private const string ConfigFile = "game.json";
        private const string StateFile = "state.json";
        private const string SnapshotsFolder = "snapshots";
        private const string SessionsFolder = "sessions";

        private static readonly Regex SafeName = new Regex(@"^[\p{L}\p{N}][\p{L}\p{N}._-]{0,199}$", RegexOptions.CultureInvariant);

        private readonly DropboxClient dropbox;

        // Each game's state as last read or written: its rev, or null when it was read and wasn't there.
        private readonly ConcurrentDictionary<string, StateSeen> seenStates = new ConcurrentDictionary<string, StateSeen>(StringComparer.Ordinal);

        public DropboxStore(DropboxClient dropbox, string rootFolderName = DefaultRootFolderName)
        {
            this.dropbox = dropbox;
            RootFolderName = rootFolderName;
        }

        public string RootFolderName { get; }

        public async Task<IReadOnlyList<string>> ListGameIdsAsync(CancellationToken cancel)
        {
            return (await dropbox.ListFolderAsync("/" + RootFolderName, cancel).ConfigureAwait(false))
                .Where(e => e.IsFolder && SyncIds.IsValid(e.Name))
                .Select(e => e.Name)
                .OrderBy(n => n, StringComparer.Ordinal)
                .ToList();
        }

        public async Task<GameSyncConfig> GetConfigAsync(string syncId, CancellationToken cancel)
        {
            var file = await dropbox.TryDownloadBytesAsync(GamePath(syncId, ConfigFile), cancel).ConfigureAwait(false);
            return file == null ? null : Json.FromBytes<GameSyncConfig>(file.Bytes);
        }

        public Task PutConfigAsync(GameSyncConfig config, CancellationToken cancel)
        {
            return dropbox.UploadAsync(GamePath(config.SyncId, ConfigFile), new MemoryStream(Json.ToBytes(config), false), WriteMode.Overwrite, cancel);
        }

        public async Task<CloudState> GetStateAsync(string syncId, CancellationToken cancel)
        {
            var file = await dropbox.TryDownloadBytesAsync(GamePath(syncId, StateFile), cancel).ConfigureAwait(false);
            seenStates[syncId] = new StateSeen(file?.Entry.Rev);
            return file == null ? null : Json.FromBytes<CloudState>(file.Bytes);
        }

        public async Task PutStateAsync(string syncId, CloudState state, CancellationToken cancel)
        {
            // Never read: replace. Read and absent: only if still absent. Read: only if still the same rev.
            var mode = !seenStates.TryGetValue(syncId, out var seen) ? WriteMode.Overwrite
                : seen.Rev == null ? WriteMode.Add
                : WriteMode.Update(seen.Rev);
            try
            {
                var written = await dropbox.UploadAsync(GamePath(syncId, StateFile), new MemoryStream(Json.ToBytes(state), false), mode, cancel).ConfigureAwait(false);
                seenStates[syncId] = new StateSeen(written.Rev);
            }
            catch (DropboxApiException e) when (e.IsConflict)
            {
                seenStates.TryRemove(syncId, out _);
                throw new CloudStateChangedException("Another PC uploaded saves for this game while this PC was uploading.", e);
            }
        }

        /// <summary>
        /// Returns the new file's Dropbox ID, which the engine records in the state. Replaces a file of the same name:
        /// names hold the revision and the PC, so that's only this PC's own earlier try.
        /// </summary>
        public async Task<string> UploadSnapshotAsync(string syncId, string name, Stream content, CancellationToken cancel)
        {
            var entry = await dropbox.UploadAsync(GamePath(syncId, SnapshotsFolder, CheckName(name)), content, WriteMode.Overwrite, cancel).ConfigureAwait(false);
            return entry.Id;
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
                    await dropbox.DownloadAsync(reference, destination, cancel).ConfigureAwait(false);
                    return;
                }
                catch (DropboxApiException e) when (e.IsNotFound)
                {
                    if (start >= 0)
                    {
                        destination.Position = start;
                        destination.SetLength(start);
                    }
                }
            }

            await dropbox.DownloadAsync(path, destination, cancel).ConfigureAwait(false);
        }

        public async Task<IReadOnlyList<SnapshotInfo>> ListSnapshotsAsync(string syncId, CancellationToken cancel)
        {
            return (await dropbox.ListFolderAsync(GamePath(syncId, SnapshotsFolder), cancel).ConfigureAwait(false))
                .Where(e => !e.IsFolder && e.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                .Select(e => new SnapshotInfo(e.Name, e.Size))
                .ToList();
        }

        public Task DeleteSnapshotAsync(string syncId, string name, CancellationToken cancel)
        {
            return dropbox.DeleteAsync(GamePath(syncId, SnapshotsFolder, CheckName(name)), cancel);
        }

        public Task PutSessionAsync(string syncId, SessionInfo session, CancellationToken cancel)
        {
            return dropbox.UploadAsync(GamePath(syncId, SessionsFolder, CheckName(session.Machine) + ".json"), new MemoryStream(Json.ToBytes(session), false), WriteMode.Overwrite, cancel);
        }

        public Task DeleteSessionAsync(string syncId, string machine, CancellationToken cancel)
        {
            return dropbox.DeleteAsync(GamePath(syncId, SessionsFolder, CheckName(machine) + ".json"), cancel);
        }

        /// <summary>The markers are read at the same time: each is a request.</summary>
        public async Task<IReadOnlyList<SessionInfo>> ListSessionsAsync(string syncId, CancellationToken cancel)
        {
            var files = (await dropbox.ListFolderAsync(GamePath(syncId, SessionsFolder), cancel).ConfigureAwait(false))
                .Where(e => !e.IsFolder && e.Name.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                .ToList();
            var reads = await Task.WhenAll(files.Select(f => dropbox.TryDownloadBytesAsync(f.Id, cancel))).ConfigureAwait(false);
            var sessions = new List<SessionInfo>();
            foreach (var read in reads.Where(r => r != null))
            {
                try
                {
                    var session = Json.FromBytes<SessionInfo>(read.Bytes);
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
        public Task PrepareAsync(string syncId, CancellationToken cancel) => dropbox.WarmUpAsync(cancel);

        private string GamePath(string syncId, params string[] parts)
        {
            SyncIds.Validate(syncId);
            return "/" + string.Join("/", new[] { RootFolderName, syncId }.Concat(parts));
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
            public StateSeen(string rev)
            {
                Rev = rev;
            }

            /// <summary>Null: the state was read and wasn't there.</summary>
            public string Rev { get; }
        }
    }
}
