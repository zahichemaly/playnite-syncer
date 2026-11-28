using SaveSync.Core;
using SaveSync.Core.Cloud;
using SaveSync.Core.Model;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace SaveSync.Mega
{
    /// <summary>
    /// <see cref="ICloudStore"/> on MEGA, under a folder in the Cloud Drive (default "PlayniteSaveSync"):
    /// <code>
    /// PlayniteSaveSync/&lt;SyncId&gt;/game.000001.json, state.000012.json, snapshots/*.zip, sessions/&lt;pc&gt;.000003.json
    /// </code>
    /// <para>
    /// MEGA can't replace a file. A file that changes (the setup, the state, a PC's "playing now" marker) is written as
    /// a new file with the next number in its name, and then the older ones are deleted. Readers take the highest
    /// number, so they read the new file even in the moment both exist. Creation times can't decide it: MEGA keeps
    /// whole seconds, and the spike saw an old and a new state.json made in the same second.
    /// </para>
    /// <para>
    /// MEGA can't list one folder either: every listing is the whole account. So the calls of one sync share a
    /// listing, reused for a moment (<see cref="DefaultListingReuse"/>). Any write from this store drops it, so a
    /// re-check after an upload always sees what other PCs did meanwhile.
    /// </para>
    /// <para>
    /// If two PCs create the same folder at once, MEGA keeps both. Reads take the files in all of them; writes go to
    /// the oldest, as every PC picks the same one.
    /// </para>
    /// </summary>
    public sealed class MegaStore : ICloudStore
    {
        public const string DefaultRootFolderName = "PlayniteSaveSync";

        public static readonly TimeSpan DefaultListingReuse = TimeSpan.FromSeconds(2);

        private const string ConfigName = "game";
        private const string StateName = "state";
        private const string SnapshotsFolder = "snapshots";
        private const string SessionsFolder = "sessions";

        private static readonly Regex SafeName = new Regex(@"^[\p{L}\p{N}][\p{L}\p{N}._-]{0,199}$", RegexOptions.CultureInvariant);

        // "<name>.<number>.json"; the name can contain dots (a PC called "pc.home"), so the number is the last part.
        private static readonly Regex NumberedName = new Regex(@"^(?<name>.+)\.(?<number>\d{1,18})\.json$", RegexOptions.CultureInvariant);

        private readonly IMegaNodes mega;
        private readonly TimeSpan listingReuse;
        private readonly object gate = new object();
        private readonly SemaphoreSlim createLock = new SemaphoreSlim(1, 1);
        private Task<Listing> listing;

        public MegaStore(IMegaNodes mega, string rootFolderName = DefaultRootFolderName, TimeSpan? listingReuse = null)
        {
            this.mega = mega;
            RootFolderName = rootFolderName;
            this.listingReuse = listingReuse ?? DefaultListingReuse;
        }

        public string RootFolderName { get; }

        /// <summary>Called with a line about each listing (count and time), for the log.</summary>
        public Action<string> Trace { get; set; }

        public Task<IReadOnlyList<string>> ListGameIdsAsync(CancellationToken cancel)
        {
            return Fresh<IReadOnlyList<string>>(async () =>
            {
                var all = await ListAsync(cancel).ConfigureAwait(false);
                return all.Children(RootFolders(all))
                    .Where(n => n.Kind == MegaNodeKind.Folder && SyncIds.IsValid(n.Name))
                    .Select(n => n.Name)
                    .Distinct(StringComparer.Ordinal)
                    .OrderBy(n => n, StringComparer.Ordinal)
                    .ToList();
            });
        }

        public Task<GameSyncConfig> GetConfigAsync(string syncId, CancellationToken cancel)
        {
            SyncIds.Validate(syncId);
            return Fresh(() => ReadNewestAsync<GameSyncConfig>(syncId, null, ConfigName, cancel));
        }

        public Task PutConfigAsync(GameSyncConfig config, CancellationToken cancel)
        {
            SyncIds.Validate(config.SyncId);
            return Fresh(() => WriteNumberedAsync(config.SyncId, null, ConfigName, Json.ToBytes(config), cancel));
        }

        public Task<CloudState> GetStateAsync(string syncId, CancellationToken cancel)
        {
            SyncIds.Validate(syncId);
            return Fresh(() => ReadNewestAsync<CloudState>(syncId, null, StateName, cancel));
        }

        public Task PutStateAsync(string syncId, CloudState state, CancellationToken cancel)
        {
            SyncIds.Validate(syncId);
            return Fresh(() => WriteNumberedAsync(syncId, null, StateName, Json.ToBytes(state), cancel));
        }

        /// <summary>Returns the new file's MEGA handle, which the engine records in the state.</summary>
        public async Task<string> UploadSnapshotAsync(string syncId, string name, Stream content, CancellationToken cancel)
        {
            SyncIds.Validate(syncId);
            CheckName(name);
            var source = content.CanSeek && content.Position == 0 ? content : await BufferAsync(content, cancel).ConfigureAwait(false);
            return await Fresh(async () =>
            {
                source.Position = 0;
                var place = await EnsureFolderAsync(syncId, SnapshotsFolder, cancel).ConfigureAwait(false);
                try
                {
                    var file = await mega.UploadAsync(place.Target, name, source, cancel).ConfigureAwait(false);
                    return file.Id;
                }
                finally
                {
                    Forget();
                }
            }).ConfigureAwait(false);
        }

        /// <summary>Uses the handle from the state when there is one; the name is the fallback.</summary>
        public Task DownloadSnapshotAsync(string syncId, string name, string reference, Stream destination, CancellationToken cancel)
        {
            SyncIds.Validate(syncId);
            CheckName(name);
            var start = destination.CanSeek ? destination.Position : -1;
            return Fresh(async () =>
            {
                if (start >= 0)
                {
                    destination.Position = start;
                    destination.SetLength(start);
                }

                var all = await ListAsync(cancel).ConfigureAwait(false);
                var file = reference == null ? null : all.Find(reference);
                if (file == null || file.Kind != MegaNodeKind.File || file.Name != name)
                {
                    file = all.Files(Folders(all, syncId, SnapshotsFolder))
                        .Where(f => f.Name == name)
                        .OrderByDescending(f => f.CreatedUtc ?? DateTime.MinValue)
                        .FirstOrDefault();
                }

                if (file == null)
                {
                    throw new MegaNotFoundException($"The snapshot '{name}' isn't in MEGA.");
                }

                await mega.DownloadAsync(file, destination, cancel).ConfigureAwait(false);
                return 0;
            });
        }

        public Task<IReadOnlyList<SnapshotInfo>> ListSnapshotsAsync(string syncId, CancellationToken cancel)
        {
            SyncIds.Validate(syncId);
            return Fresh<IReadOnlyList<SnapshotInfo>>(async () =>
            {
                var all = await ListAsync(cancel).ConfigureAwait(false);
                return all.Files(Folders(all, syncId, SnapshotsFolder))
                    .Where(f => f.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                    .GroupBy(f => f.Name, StringComparer.Ordinal)
                    .Select(g => new SnapshotInfo(g.Key, g.First().Size))
                    .ToList();
            });
        }

        public Task DeleteSnapshotAsync(string syncId, string name, CancellationToken cancel)
        {
            SyncIds.Validate(syncId);
            CheckName(name);
            return Fresh(async () =>
            {
                var all = await ListAsync(cancel).ConfigureAwait(false);
                await DeleteAsync(all.Files(Folders(all, syncId, SnapshotsFolder)).Where(f => f.Name == name), cancel).ConfigureAwait(false);
                return 0;
            });
        }

        public Task PutSessionAsync(string syncId, SessionInfo session, CancellationToken cancel)
        {
            SyncIds.Validate(syncId);
            var machine = CheckName(session.Machine);
            return Fresh(() => WriteNumberedAsync(syncId, SessionsFolder, machine, Json.ToBytes(session), cancel));
        }

        public Task DeleteSessionAsync(string syncId, string machine, CancellationToken cancel)
        {
            SyncIds.Validate(syncId);
            CheckName(machine);
            return Fresh(async () =>
            {
                var all = await ListAsync(cancel).ConfigureAwait(false);
                await DeleteAsync(Numbered(all.Files(Folders(all, syncId, SessionsFolder)), machine).Select(f => f.Node), cancel).ConfigureAwait(false);
                return 0;
            });
        }

        public Task<IReadOnlyList<SessionInfo>> ListSessionsAsync(string syncId, CancellationToken cancel)
        {
            SyncIds.Validate(syncId);
            return Fresh<IReadOnlyList<SessionInfo>>(async () =>
            {
                var all = await ListAsync(cancel).ConfigureAwait(false);
                var newestPerPc = Numbered(all.Files(Folders(all, syncId, SessionsFolder)), null)
                    .GroupBy(f => f.Name, StringComparer.Ordinal)
                    .Select(Newest)
                    .ToList();

                var sessions = new List<SessionInfo>();
                foreach (var file in newestPerPc)
                {
                    try
                    {
                        var session = Json.FromBytes<SessionInfo>(await DownloadBytesAsync(file.Node, cancel).ConfigureAwait(false));
                        if (session != null)
                        {
                            sessions.Add(session);
                        }
                    }
                    catch (MegaNotFoundException)
                    {
                        // Replaced or removed since the listing.
                    }
                    catch (Newtonsoft.Json.JsonException)
                    {
                        // A corrupt marker is ignored; it only drives a warning.
                    }
                }

                return sessions;
            });
        }

        /// <summary>Nothing to look up ahead of time: every sync lists the whole account anyway.</summary>
        public Task PrepareAsync(string syncId, CancellationToken cancel) => Task.FromResult(0);

        // ---- Reading and writing numbered files --------------------------------------------------------------------

        private async Task<T> ReadNewestAsync<T>(string syncId, string subfolder, string name, CancellationToken cancel) where T : class
        {
            var all = await ListAsync(cancel).ConfigureAwait(false);
            var files = Numbered(all.Files(Folders(all, syncId, subfolder)), name).ToList();
            return files.Count == 0 ? null : Json.FromBytes<T>(await DownloadBytesAsync(Newest(files).Node, cancel).ConfigureAwait(false));
        }

        /// <summary>Uploads "&lt;name&gt;.&lt;next number&gt;.json", then deletes the ones it replaces.</summary>
        private async Task<int> WriteNumberedAsync(string syncId, string subfolder, string name, byte[] bytes, CancellationToken cancel)
        {
            var place = await EnsureFolderAsync(syncId, subfolder, cancel).ConfigureAwait(false);
            var older = Numbered(place.Listing.Files(place.Folders), name).ToList();
            var next = older.Count == 0 ? 1 : older.Max(f => f.Number) + 1;
            try
            {
                await mega.UploadAsync(place.Target, name + "." + next.ToString("D6", CultureInfo.InvariantCulture) + ".json", new MemoryStream(bytes, false), cancel).ConfigureAwait(false);
            }
            finally
            {
                Forget();
            }

            // Only the files this write saw: a newer one another PC wrote meanwhile stays, and readers pick it.
            await DeleteAsync(older.Select(f => f.Node), cancel).ConfigureAwait(false);
            return 0;
        }

        private async Task DeleteAsync(IEnumerable<MegaNode> nodes, CancellationToken cancel)
        {
            var targets = nodes.ToList();
            if (targets.Count == 0)
            {
                return;
            }

            try
            {
                foreach (var node in targets)
                {
                    try
                    {
                        await mega.DeleteAsync(node, cancel).ConfigureAwait(false);
                    }
                    catch (MegaNotFoundException)
                    {
                        // Already gone.
                    }
                }
            }
            finally
            {
                Forget();
            }
        }

        private async Task<byte[]> DownloadBytesAsync(MegaNode file, CancellationToken cancel)
        {
            var buffer = new MemoryStream();
            await mega.DownloadAsync(file, buffer, cancel).ConfigureAwait(false);
            return buffer.ToArray();
        }

        /// <summary>The files named "&lt;name&gt;.&lt;number&gt;.json" (any name if <paramref name="name"/> is null).</summary>
        private static IEnumerable<NumberedFile> Numbered(IEnumerable<MegaNode> files, string name)
        {
            foreach (var file in files)
            {
                var match = NumberedName.Match(file.Name);
                if (match.Success && (name == null || match.Groups["name"].Value == name))
                {
                    yield return new NumberedFile(file, match.Groups["name"].Value, long.Parse(match.Groups["number"].Value, CultureInfo.InvariantCulture));
                }
            }
        }

        /// <summary>Highest number wins. Two PCs can only tie if they wrote at the same moment; every PC breaks the tie the same way.</summary>
        private static NumberedFile Newest(IEnumerable<NumberedFile> files)
        {
            return files
                .OrderByDescending(f => f.Number)
                .ThenByDescending(f => f.Node.CreatedUtc ?? DateTime.MinValue)
                .ThenByDescending(f => f.Node.Id, StringComparer.Ordinal)
                .First();
        }

        // ---- Folders -----------------------------------------------------------------------------------------------

        private IReadOnlyList<MegaNode> RootFolders(Listing all)
        {
            return all.CloudDrive == null ? new MegaNode[0] : all.Folders(new[] { all.CloudDrive }, RootFolderName);
        }

        /// <summary>The game's folders (or a subfolder's), oldest first; empty if there are none.</summary>
        private IReadOnlyList<MegaNode> Folders(Listing all, string syncId, string subfolder)
        {
            var game = all.Folders(RootFolders(all), syncId);
            return subfolder == null ? game : all.Folders(game, subfolder);
        }

        /// <summary>Finds the game's folder (or a subfolder), creating what's missing.</summary>
        private async Task<Place> EnsureFolderAsync(string syncId, string subfolder, CancellationToken cancel)
        {
            var all = await ListAsync(cancel).ConfigureAwait(false);
            var existing = Folders(all, syncId, subfolder);
            if (existing.Count > 0)
            {
                return new Place(all, existing);
            }

            await createLock.WaitAsync(cancel).ConfigureAwait(false);
            try
            {
                // Another call in this process may have created it meanwhile: look again in a new listing.
                Forget();
                all = await ListAsync(cancel).ConfigureAwait(false);
                if (all.CloudDrive == null)
                {
                    throw new InvalidOperationException("MEGA didn't list the account's Cloud Drive.");
                }

                var path = subfolder == null ? new[] { RootFolderName, syncId } : new[] { RootFolderName, syncId, subfolder };
                IReadOnlyList<MegaNode> current = new[] { all.CloudDrive };
                var created = false;
                foreach (var name in path)
                {
                    var found = all.Folders(current, name);
                    if (found.Count > 0)
                    {
                        current = found;
                        continue;
                    }

                    current = new[] { await mega.CreateFolderAsync(current[0], name, cancel).ConfigureAwait(false) };
                    created = true;
                }

                if (created)
                {
                    Forget();
                }

                return new Place(all, current);
            }
            finally
            {
                createLock.Release();
            }
        }

        // ---- Listings ----------------------------------------------------------------------------------------------

        /// <summary>A listing from at most <see cref="listingReuse"/> ago, or a new one. Calls at the same time share one.</summary>
        private async Task<Listing> ListAsync(CancellationToken cancel)
        {
            Task<Listing> current;
            lock (gate)
            {
                var reusable = listing != null
                               && !listing.IsFaulted
                               && !listing.IsCanceled
                               && (!listing.IsCompleted || listing.Result.Age.Elapsed <= listingReuse);
                if (!reusable)
                {
                    // Not tied to one caller's cancellation: other calls may be waiting for it too.
                    listing = Task.Run(FetchAsync);
                }

                current = listing;
            }

            var result = await current.ConfigureAwait(false);
            cancel.ThrowIfCancellationRequested();
            return result;
        }

        private async Task<Listing> FetchAsync()
        {
            var watch = Stopwatch.StartNew();
            var nodes = await mega.GetAllAsync(CancellationToken.None).ConfigureAwait(false);
            Trace?.Invoke($"MEGA: listed {nodes.Count} items in {watch.ElapsedMilliseconds} ms");
            return new Listing(nodes);
        }

        /// <summary>Drops the listing, so the next call lists again. Called after every write.</summary>
        private void Forget()
        {
            lock (gate)
            {
                listing = null;
            }
        }

        /// <summary>Runs an operation; if MEGA says a node is gone, lists again and runs it once more.</summary>
        private async Task<T> Fresh<T>(Func<Task<T>> operation)
        {
            try
            {
                return await operation().ConfigureAwait(false);
            }
            catch (MegaNotFoundException)
            {
                Forget();
                return await operation().ConfigureAwait(false);
            }
        }

        private static async Task<Stream> BufferAsync(Stream content, CancellationToken cancel)
        {
            var buffer = new MemoryStream();
            await content.CopyToAsync(buffer, 81920, cancel).ConfigureAwait(false);
            buffer.Position = 0;
            return buffer;
        }

        private static string CheckName(string name)
        {
            if (name == null || !SafeName.IsMatch(name))
            {
                throw new ArgumentException($"'{name}' isn't a safe file name.");
            }

            return name;
        }

        /// <summary>One listing of the whole account.</summary>
        private sealed class Listing
        {
            private readonly Dictionary<string, MegaNode> byId;
            private readonly ILookup<string, MegaNode> byParent;

            public Listing(IReadOnlyList<MegaNode> nodes)
            {
                byId = new Dictionary<string, MegaNode>(StringComparer.Ordinal);
                foreach (var node in nodes)
                {
                    byId[node.Id] = node;
                }

                byParent = nodes.Where(n => n.ParentId != null).ToLookup(n => n.ParentId, StringComparer.Ordinal);
                CloudDrive = nodes.FirstOrDefault(n => n.Kind == MegaNodeKind.CloudDrive);
                Age = Stopwatch.StartNew();
            }

            public MegaNode CloudDrive { get; }

            public Stopwatch Age { get; }

            public MegaNode Find(string id) => byId.TryGetValue(id, out var node) ? node : null;

            public IEnumerable<MegaNode> Children(IEnumerable<MegaNode> parents) => parents.SelectMany(p => byParent[p.Id]);

            public IEnumerable<MegaNode> Files(IEnumerable<MegaNode> folders) => Children(folders).Where(n => n.Kind == MegaNodeKind.File);

            /// <summary>The folders with this name in any of the parents, oldest first (the one every PC writes to).</summary>
            public IReadOnlyList<MegaNode> Folders(IEnumerable<MegaNode> parents, string name)
            {
                return Children(parents)
                    .Where(n => n.Kind == MegaNodeKind.Folder && n.Name == name)
                    .OrderBy(n => n.CreatedUtc ?? DateTime.MaxValue)
                    .ThenBy(n => n.Id, StringComparer.Ordinal)
                    .ToList();
            }
        }

        /// <summary>Where a write goes: the folders found (oldest first) and the listing they came from.</summary>
        private sealed class Place
        {
            public Place(Listing listing, IReadOnlyList<MegaNode> folders)
            {
                Listing = listing;
                Folders = folders;
            }

            public Listing Listing { get; }

            public IReadOnlyList<MegaNode> Folders { get; }

            public MegaNode Target => Folders[0];
        }

        private sealed class NumberedFile
        {
            public NumberedFile(MegaNode node, string name, long number)
            {
                Node = node;
                Name = name;
                Number = number;
            }

            public MegaNode Node { get; }

            public string Name { get; }

            public long Number { get; }
        }
    }
}
