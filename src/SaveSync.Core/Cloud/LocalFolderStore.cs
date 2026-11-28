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
    /// <see cref="ICloudStore"/> on a plain folder (the folder must already exist). Used by the tests to simulate
    /// the cloud for several PCs; also works on a network share.
    /// </summary>
    public sealed class LocalFolderStore : ICloudStore
    {
        private const string ConfigFile = "game.json";
        private const string StateFile = "state.json";
        private const string SnapshotsFolder = "snapshots";
        private const string SessionsFolder = "sessions";

        private static readonly Regex SafeName = new Regex(@"^[\p{L}\p{N}][\p{L}\p{N}._-]{0,199}$", RegexOptions.CultureInvariant);

        private readonly string root;

        public LocalFolderStore(string rootDirectory)
        {
            root = rootDirectory;
        }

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
            if (!Directory.Exists(root))
            {
                throw new DirectoryNotFoundException($"The sync folder '{root}' doesn't exist or can't be reached.");
            }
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
