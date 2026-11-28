using SaveSync.Core.Model;
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace SaveSync.Core.Snapshots
{
    /// <summary>
    /// A snapshot is a zip: save files under <c>root{N}/relative/path</c> plus <c>savesync-manifest.json</c>
    /// listing every file with its SHA-256.
    /// </summary>
    public static class SnapshotArchive
    {
        internal const string ManifestEntryName = "savesync-manifest.json";

        private const int BufferSize = 81920;

        private static readonly char[] InvalidNameChars = Path.GetInvalidFileNameChars();

        /// <summary>
        /// Zips the save files into <paramref name="output"/>, hashing the bytes as they're written.
        /// Returns the manifest of what was actually zipped (files may have changed since an earlier scan).
        /// </summary>
        public static SaveManifest Create(IReadOnlyList<ResolvedRoot> roots, ScanLimits limits, Stream output, CancellationToken cancel)
        {
            limits = limits ?? ScanLimits.Default;
            var entries = new List<ManifestEntry>();
            var count = 0;
            long total = 0;
            SaveManifest manifest;

            using (var zip = new ZipArchive(output, ZipArchiveMode.Create, true, Encoding.UTF8))
            {
                for (var index = 0; index < roots.Count; index++)
                {
                    foreach (var file in SaveScanner.EnumerateFiles(roots[index]))
                    {
                        cancel.ThrowIfCancellationRequested();
                        var info = new FileInfo(file.FullPath);
                        count++;
                        total += info.Length;
                        if (count > limits.MaxFiles || total > limits.MaxTotalBytes)
                        {
                            throw new SaveRootTooLargeException(
                                $"The save folders hold more than {limits.MaxFiles} files or {limits.MaxTotalBytes / (1024 * 1024)} MB. " +
                                "Check that the path points at the save folder, not the game's install folder.");
                        }

                        var entry = zip.CreateEntry("root" + index + "/" + file.RelativePath, CompressionLevel.Optimal);
                        entry.LastWriteTime = ToZipTime(info.LastWriteTimeUtc);

                        long size;
                        string sha;
                        using (var source = SaveScanner.OpenForRead(file.FullPath))
                        using (var target = entry.Open())
                        {
                            sha = CopyAndHash(source, target, out size);
                        }

                        entries.Add(new ManifestEntry
                        {
                            Root = index,
                            Path = file.RelativePath,
                            Size = size,
                            Sha256 = sha,
                            LastWriteUtc = info.LastWriteTimeUtc,
                        });
                    }
                }

                manifest = SaveManifest.Create(entries);
                var manifestEntry = zip.CreateEntry(ManifestEntryName, CompressionLevel.Optimal);
                using (var stream = manifestEntry.Open())
                {
                    var bytes = Json.ToBytes(manifest);
                    stream.Write(bytes, 0, bytes.Length);
                }
            }

            return manifest;
        }

        public static SaveManifest ReadManifest(Stream zipStream)
        {
            using (var zip = new ZipArchive(zipStream, ZipArchiveMode.Read, true, Encoding.UTF8))
            {
                return ReadManifest(zip);
            }
        }

        /// <summary>
        /// Makes the save folders match the snapshot. Every file is first extracted to <paramref name="stagingDirectory"/>
        /// and checked against its hash; save folders are only touched once all of that succeeded. Files in a save
        /// folder that match its filter but aren't in the snapshot are deleted. Take a backup before calling this.
        /// </summary>
        public static SaveManifest Restore(
            Stream zipStream,
            IReadOnlyList<ResolvedRoot> roots,
            string expectedContentHash,
            string stagingDirectory,
            CancellationToken cancel)
        {
            using (var zip = new ZipArchive(zipStream, ZipArchiveMode.Read, true, Encoding.UTF8))
            {
                var manifest = ReadManifest(zip);
                if (expectedContentHash != null && !string.Equals(manifest.ContentHash, expectedContentHash, StringComparison.OrdinalIgnoreCase))
                {
                    throw new SnapshotIntegrityException(
                        "The snapshot's content doesn't match the cloud state that points to it. Nothing was changed on this PC.");
                }

                foreach (var file in manifest.Files)
                {
                    if (file.Root < 0 || file.Root >= roots.Count)
                    {
                        throw new SnapshotIntegrityException(
                            $"The snapshot has files for save folder #{file.Root + 1}, but this game has {roots.Count} save folder(s) configured.");
                    }

                    ValidateRelativePath(file.Path);
                }

                var staging = Path.Combine(stagingDirectory, "restore-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(staging);
                try
                {
                    // 1. Extract everything and verify it before touching any save folder.
                    foreach (var file in manifest.Files)
                    {
                        cancel.ThrowIfCancellationRequested();
                        var entry = zip.GetEntry("root" + file.Root + "/" + file.Path)
                                    ?? throw new SnapshotIntegrityException($"The snapshot is missing '{file.Path}'.");
                        var stagedPath = StagedPath(staging, file);
                        Directory.CreateDirectory(Path.GetDirectoryName(stagedPath));

                        long size;
                        string sha;
                        using (var source = entry.Open())
                        using (var target = new FileStream(stagedPath, FileMode.Create, FileAccess.Write, FileShare.None))
                        {
                            sha = CopyAndHash(source, target, out size);
                        }

                        if (size != file.Size || !string.Equals(sha, file.Sha256, StringComparison.OrdinalIgnoreCase))
                        {
                            throw new SnapshotIntegrityException($"'{file.Path}' in the snapshot is corrupt (hash mismatch).");
                        }
                    }

                    // 2. Remove local files the snapshot doesn't have (only those matching each folder's filter).
                    for (var index = 0; index < roots.Count; index++)
                    {
                        var wanted = new HashSet<string>(
                            manifest.Files.Where(f => f.Root == index).Select(f => f.Path),
                            StringComparer.Ordinal);

                        foreach (var existing in SaveScanner.EnumerateFiles(roots[index]).ToList())
                        {
                            if (!wanted.Contains(existing.RelativePath))
                            {
                                ClearReadOnly(existing.FullPath);
                                File.Delete(existing.FullPath);
                            }
                        }
                    }

                    // 3. Copy the snapshot's files into place. No cancellation from step 2 on: stopping halfway
                    //    would leave a mix of old and new save files.
                    foreach (var file in manifest.Files)
                    {
                        var target = Path.Combine(roots[file.Root].Directory, file.Path.Replace('/', '\\'));
                        Directory.CreateDirectory(Path.GetDirectoryName(target));
                        if (File.Exists(target))
                        {
                            ClearReadOnly(target);
                        }

                        File.Copy(StagedPath(staging, file), target, true);
                        File.SetLastWriteTimeUtc(target, file.LastWriteUtc);
                    }
                }
                finally
                {
                    try
                    {
                        Directory.Delete(staging, true);
                    }
                    catch (IOException)
                    {
                    }
                    catch (UnauthorizedAccessException)
                    {
                    }
                }

                return manifest;
            }
        }

        private static SaveManifest ReadManifest(ZipArchive zip)
        {
            var entry = zip.GetEntry(ManifestEntryName) ?? throw new SnapshotIntegrityException("The snapshot has no manifest.");
            SaveManifest manifest;
            using (var stream = entry.Open())
            using (var buffer = new MemoryStream())
            {
                stream.CopyTo(buffer);
                manifest = Json.FromBytes<SaveManifest>(buffer.ToArray());
            }

            if (manifest?.Files == null || !string.Equals(manifest.ContentHash, SaveManifest.ComputeContentHash(manifest.Files), StringComparison.OrdinalIgnoreCase))
            {
                throw new SnapshotIntegrityException("The snapshot's manifest is corrupt.");
            }

            return manifest;
        }

        /// <summary>Rejects anything that could escape the save folder: rooted paths, "..", drive letters, invalid names.</summary>
        internal static void ValidateRelativePath(string path)
        {
            if (string.IsNullOrEmpty(path) || path.StartsWith("/", StringComparison.Ordinal) || path.IndexOf('\\') >= 0 || path.IndexOf(':') >= 0)
            {
                throw new SnapshotIntegrityException($"The snapshot contains an unsafe path: '{path}'.");
            }

            foreach (var segment in path.Split('/'))
            {
                if (segment.Length == 0 || segment == "." || segment == ".." || segment.IndexOfAny(InvalidNameChars) >= 0)
                {
                    throw new SnapshotIntegrityException($"The snapshot contains an unsafe path: '{path}'.");
                }
            }
        }

        private static string StagedPath(string staging, ManifestEntry file)
        {
            return Path.Combine(staging, "root" + file.Root, file.Path.Replace('/', '\\'));
        }

        private static string CopyAndHash(Stream source, Stream target, out long size)
        {
            var buffer = new byte[BufferSize];
            size = 0;
            using (var sha = SHA256.Create())
            {
                int read;
                while ((read = source.Read(buffer, 0, buffer.Length)) > 0)
                {
                    sha.TransformBlock(buffer, 0, read, null, 0);
                    target.Write(buffer, 0, read);
                    size += read;
                }

                sha.TransformFinalBlock(buffer, 0, 0);
                return SaveManifest.ToHex(sha.Hash);
            }
        }

        private static void ClearReadOnly(string path)
        {
            var attributes = File.GetAttributes(path);
            if ((attributes & FileAttributes.ReadOnly) != 0)
            {
                File.SetAttributes(path, attributes & ~FileAttributes.ReadOnly);
            }
        }

        /// <summary>Zip timestamps only cover 1980–2107.</summary>
        private static DateTimeOffset ToZipTime(DateTime utc)
        {
            var local = utc.ToLocalTime();
            var min = new DateTime(1980, 1, 2, 0, 0, 0, DateTimeKind.Local);
            var max = new DateTime(2107, 12, 30, 0, 0, 0, DateTimeKind.Local);
            return new DateTimeOffset(local < min ? min : local > max ? max : local);
        }
    }
}
