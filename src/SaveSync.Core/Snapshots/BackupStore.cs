using SaveSync.Core.IO;
using SaveSync.Core.Model;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;

namespace SaveSync.Core.Snapshots
{
    /// <summary>
    /// Local safety copies (backups/&lt;SyncId&gt;/*.zip in the plugin data folder), taken before anything
    /// overwrites the local saves. Only the newest few are kept.
    /// </summary>
    public sealed class BackupStore
    {
        private static readonly Regex UnsafeReasonChars = new Regex("[^a-z0-9-]", RegexOptions.CultureInvariant);

        private readonly string directory;
        private readonly int keep;

        public BackupStore(string directory, int keep = 5)
        {
            this.directory = directory;
            this.keep = Math.Max(1, keep);
        }

        /// <summary>Zips the current local saves. Returns the backup's path, or null if there were no save files.</summary>
        public string Backup(string syncId, IReadOnlyList<ResolvedRoot> roots, string reason, DateTime utcNow, ScanLimits limits, CancellationToken cancel)
        {
            SyncIds.Validate(syncId);
            var gameDirectory = Path.Combine(directory, syncId);
            Directory.CreateDirectory(gameDirectory);

            var safeReason = UnsafeReasonChars.Replace((reason ?? "backup").ToLowerInvariant(), "-");
            var path = Path.Combine(gameDirectory, utcNow.ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture) + "_" + safeReason + ".zip");
            var temp = path + ".partial";

            SaveManifest manifest;
            try
            {
                using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    manifest = SnapshotArchive.Create(roots, limits, stream, cancel);
                }
            }
            catch
            {
                AtomicFile.TryDelete(temp);
                throw;
            }

            if (manifest.IsEmpty)
            {
                AtomicFile.TryDelete(temp);
                return null;
            }

            AtomicFile.Commit(temp, path);
            Prune(gameDirectory);
            return path;
        }

        /// <summary>Newest first.</summary>
        public IReadOnlyList<string> List(string syncId)
        {
            SyncIds.Validate(syncId);
            var gameDirectory = Path.Combine(directory, syncId);
            return Directory.Exists(gameDirectory)
                ? Directory.EnumerateFiles(gameDirectory, "*.zip").OrderByDescending(Path.GetFileName, StringComparer.Ordinal).ToList()
                : new List<string>();
        }

        private void Prune(string gameDirectory)
        {
            foreach (var old in Directory.EnumerateFiles(gameDirectory, "*.zip")
                         .OrderByDescending(Path.GetFileName, StringComparer.Ordinal)
                         .Skip(keep)
                         .ToList())
            {
                AtomicFile.TryDelete(old);
            }
        }
    }
}
