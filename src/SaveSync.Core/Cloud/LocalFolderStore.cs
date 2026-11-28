using SaveSync.Core.IO;
using SaveSync.Core.Model;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace SaveSync.Core.Cloud
{
    /// <summary>
    /// <see cref="ICloudStore"/> on a plain folder: a network share (a NAS), a folder another app keeps in sync, or,
    /// in the tests, a folder standing in for the cloud of several PCs.
    /// </summary>
    public sealed class LocalFolderStore : ICloudStore
    {
        public static readonly TimeSpan DefaultReachTimeout = TimeSpan.FromSeconds(5);

        private const string ConfigFile = "game.json";
        private const string StateFile = "state.json";
        private const string SnapshotsFolder = "snapshots";
        private const string SessionsFolder = "sessions";

        private static readonly Regex SafeName = new Regex(@"^[\p{L}\p{N}][\p{L}\p{N}._-]{0,199}$", RegexOptions.CultureInvariant);

        private readonly string root;
        private readonly bool createRoot;
        private readonly TimeSpan reachTimeout;

        /// <param name="rootDirectory">The folder the games' folders go in.</param>
        /// <param name="createRoot">
        /// Create <paramref name="rootDirectory"/> if it's missing but the folder it goes in exists: a share that can be
        /// reached but has no Syncer folder yet. Otherwise a missing root folder is an error.
        /// </param>
        /// <param name="reachTimeout">
        /// How long to wait for the folder to answer before calling it unreachable (default 5 s). Checking a network
        /// share whose server is off can otherwise block for half a minute.
        /// </param>
        public LocalFolderStore(string rootDirectory, bool createRoot = false, TimeSpan? reachTimeout = null)
        {
            root = rootDirectory;
            this.createRoot = createRoot;
            this.reachTimeout = reachTimeout ?? DefaultReachTimeout;
        }

        public string RootDirectory => root;

        public Task<IReadOnlyList<string>> ListGameIdsAsync(CancellationToken cancel)
        {
            EnsureRoot();
            IReadOnlyList<string> ids = Directory.EnumerateDirectories(root)
                .Select(Path.GetFileName)
                .Where(SyncIds.IsValid)
                .OrderBy(id => id, StringComparer.Ordinal)
                .ToList();
            return Task.FromResult(ids);
        }

        public Task<GameSyncConfig> GetConfigAsync(string syncId, CancellationToken cancel)
        {
            return Task.FromResult(ReadJson<GameSyncConfig>(Path.Combine(GameDir(syncId), ConfigFile)));
        }

        public Task PutConfigAsync(GameSyncConfig config, CancellationToken cancel)
        {
            AtomicFile.WriteAllBytes(Path.Combine(GameDir(config.SyncId), ConfigFile), Json.ToBytes(config));
            return Task.FromResult(0);
        }

        public Task<CloudState> GetStateAsync(string syncId, CancellationToken cancel)
        {
            return Task.FromResult(ReadJson<CloudState>(Path.Combine(GameDir(syncId), StateFile)));
        }

        public Task PutStateAsync(string syncId, CloudState state, CancellationToken cancel)
        {
            AtomicFile.WriteAllBytes(Path.Combine(GameDir(syncId), StateFile), Json.ToBytes(state));
            return Task.FromResult(0);
        }

        public async Task<string> UploadSnapshotAsync(string syncId, string name, Stream content, CancellationToken cancel)
        {
            var path = Path.Combine(GameDir(syncId), SnapshotsFolder, CheckName(name));
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            var temp = path + ".partial";
            try
            {
                using (var target = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    await content.CopyToAsync(target, 81920, cancel).ConfigureAwait(false);
                }

                AtomicFile.Commit(temp, path);
            }
            finally
            {
                AtomicFile.TryDelete(temp);
            }

            // Files on disk are found by name instantly; no handle needed.
            return null;
        }

        public async Task DownloadSnapshotAsync(string syncId, string name, string reference, Stream destination, CancellationToken cancel)
        {
            var path = Path.Combine(GameDir(syncId), SnapshotsFolder, CheckName(name));
            using (var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                await source.CopyToAsync(destination, 81920, cancel).ConfigureAwait(false);
            }
        }

        public Task<IReadOnlyList<SnapshotInfo>> ListSnapshotsAsync(string syncId, CancellationToken cancel)
        {
            var folder = Path.Combine(GameDir(syncId), SnapshotsFolder);
            IReadOnlyList<SnapshotInfo> snapshots = Directory.Exists(folder)
                ? Directory.EnumerateFiles(folder, "*.zip").Select(f => new SnapshotInfo(Path.GetFileName(f), new FileInfo(f).Length)).ToList()
                : new List<SnapshotInfo>();
            return Task.FromResult(snapshots);
        }

        public Task DeleteSnapshotAsync(string syncId, string name, CancellationToken cancel)
        {
            AtomicFile.TryDelete(Path.Combine(GameDir(syncId), SnapshotsFolder, CheckName(name)));
            return Task.FromResult(0);
        }

        public Task PutSessionAsync(string syncId, SessionInfo session, CancellationToken cancel)
        {
            AtomicFile.WriteAllBytes(SessionPath(syncId, session.Machine), Json.ToBytes(session));
            return Task.FromResult(0);
        }

        public Task DeleteSessionAsync(string syncId, string machine, CancellationToken cancel)
        {
            AtomicFile.TryDelete(SessionPath(syncId, machine));
            return Task.FromResult(0);
        }

        public Task<IReadOnlyList<SessionInfo>> ListSessionsAsync(string syncId, CancellationToken cancel)
        {
            var folder = Path.Combine(GameDir(syncId), SessionsFolder);
            IReadOnlyList<SessionInfo> sessions = Directory.Exists(folder)
                ? Directory.EnumerateFiles(folder, "*.json").Select(ReadJson<SessionInfo>).Where(s => s != null).ToList()
                : new List<SessionInfo>();
            return Task.FromResult(sessions);
        }

        /// <summary>Nothing to look up: paths are known.</summary>
        public Task PrepareAsync(string syncId, CancellationToken cancel) => Task.FromResult(0);

        private string GameDir(string syncId)
        {
            SyncIds.Validate(syncId);
            EnsureRoot();
            return Path.Combine(root, syncId);
        }

        private string SessionPath(string syncId, string machine)
        {
            return Path.Combine(GameDir(syncId), SessionsFolder, CheckName(machine) + ".json");
        }

        private void EnsureRoot()
        {
            if (Exists(root))
            {
                return;
            }

            var parent = Path.GetDirectoryName(root);
            if (createRoot && !string.IsNullOrEmpty(parent) && Exists(parent))
            {
                Directory.CreateDirectory(root);
                return;
            }

            throw new DirectoryNotFoundException($"The folder '{(createRoot ? parent : root)}' doesn't exist or can't be reached.");
        }

        /// <summary>Directory.Exists, but an unreachable share counts as an error after <see cref="reachTimeout"/>.</summary>
        private bool Exists(string path)
        {
            var check = Task.Run(() => Directory.Exists(path));
            if (!check.Wait(reachTimeout))
            {
                throw new IOException($"The folder '{path}' didn't answer within {reachTimeout.TotalSeconds:0} seconds. If it's on another device, check that it's on and connected.");
            }

            return check.Result;
        }

        private static string CheckName(string name)
        {
            if (name == null || !SafeName.IsMatch(name))
            {
                throw new ArgumentException($"'{name}' isn't a safe file name.");
            }

            return name;
        }

        private static T ReadJson<T>(string path) where T : class
        {
            return File.Exists(path) ? Json.FromBytes<T>(File.ReadAllBytes(path)) : null;
        }
    }
}
