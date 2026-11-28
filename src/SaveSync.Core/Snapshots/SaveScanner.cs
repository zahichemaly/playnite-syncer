using SaveSync.Core.Model;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Threading;

namespace SaveSync.Core.Snapshots
{
    /// <summary>Upper bounds that catch a wrong save path (e.g. a whole install folder) before anything is uploaded.</summary>
    public sealed class ScanLimits
    {
        public int MaxFiles { get; set; } = 10000;

        public long MaxTotalBytes { get; set; } = 1L * 1024 * 1024 * 1024;

        public static ScanLimits Default { get; } = new ScanLimits();
    }

    public static class SaveScanner
    {
        /// <summary>Lists and hashes the save files. A save folder that doesn't exist yet counts as empty.</summary>
        public static SaveManifest Scan(IReadOnlyList<ResolvedRoot> roots, ScanLimits limits, CancellationToken cancel)
        {
            limits = limits ?? ScanLimits.Default;
            var entries = new List<ManifestEntry>();
            var count = 0;
            long total = 0;

            for (var index = 0; index < roots.Count; index++)
            {
                var root = roots[index];
                foreach (var file in EnumerateFiles(root))
                {
                    cancel.ThrowIfCancellationRequested();
                    var info = new FileInfo(file.FullPath);
                    count++;
                    total += info.Length;
                    if (count > limits.MaxFiles || total > limits.MaxTotalBytes)
                    {
                        throw new SaveRootTooLargeException(
                            $"The save folders hold more than {limits.MaxFiles} files or {limits.MaxTotalBytes / (1024 * 1024)} MB " +
                            $"(stopped at '{root.Directory}'). That's unusual for saves: check that the path points at the save folder, " +
                            "not the game's install folder.");
                    }

                    entries.Add(new ManifestEntry
                    {
                        Root = index,
                        Path = file.RelativePath,
                        Size = info.Length,
                        Sha256 = HashFile(file.FullPath),
                        LastWriteUtc = info.LastWriteTimeUtc,
                    });
                }
            }

            return SaveManifest.Create(entries);
        }

        internal static IEnumerable<RootFile> EnumerateFiles(ResolvedRoot root)
        {
            if (!Directory.Exists(root.Directory))
            {
                yield break;
            }

            var rootPath = Path.GetFullPath(root.Directory).TrimEnd('\\');
            foreach (var fullPath in Directory.EnumerateFiles(rootPath, "*", SearchOption.AllDirectories))
            {
                var relative = fullPath.Substring(rootPath.Length).TrimStart('\\').Replace('\\', '/');
                if (root.Filter.IsMatch(relative))
                {
                    yield return new RootFile(fullPath, relative);
                }
            }
        }

        internal static string HashFile(string path)
        {
            using (var stream = OpenForRead(path))
            using (var sha = SHA256.Create())
            {
                return SaveManifest.ToHex(sha.ComputeHash(stream));
            }
        }

        /// <summary>Opens without blocking other readers/writers, in case a launcher still holds a handle.</summary>
        internal static FileStream OpenForRead(string path)
        {
            return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 81920, FileOptions.SequentialScan);
        }

        internal struct RootFile
        {
            public RootFile(string fullPath, string relativePath)
            {
                FullPath = fullPath;
                RelativePath = relativePath;
            }

            public string FullPath { get; }

            public string RelativePath { get; }
        }
    }
}
