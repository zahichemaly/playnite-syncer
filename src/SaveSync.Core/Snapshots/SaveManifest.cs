using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace SaveSync.Core.Snapshots
{
    /// <summary>
    /// The list of save files with their hashes. <see cref="ContentHash"/> identifies the content exactly:
    /// same files with the same bytes give the same hash on every PC, whatever the timestamps.
    /// </summary>
    public sealed class SaveManifest
    {
        public static readonly string EmptyHash = ComputeContentHash(new ManifestEntry[0]);

        public int SchemaVersion { get; set; } = 1;

        public List<ManifestEntry> Files { get; set; } = new List<ManifestEntry>();

        public string ContentHash { get; set; }

        public bool IsEmpty => Files.Count == 0;

        public long TotalBytes => Files.Sum(f => f.Size);

        public static SaveManifest Create(IEnumerable<ManifestEntry> files)
        {
            var ordered = Order(files).ToList();
            return new SaveManifest { Files = ordered, ContentHash = ComputeContentHash(ordered) };
        }

        public static string ComputeContentHash(IEnumerable<ManifestEntry> files)
        {
            var text = new StringBuilder();
            foreach (var file in Order(files))
            {
                text.Append(file.Root.ToString(CultureInfo.InvariantCulture)).Append('\t')
                    .Append(file.Path).Append('\t')
                    .Append(file.Size.ToString(CultureInfo.InvariantCulture)).Append('\t')
                    .Append(file.Sha256).Append('\n');
            }

            using (var sha = SHA256.Create())
            {
                return ToHex(sha.ComputeHash(Encoding.UTF8.GetBytes(text.ToString())));
            }
        }

        internal static string ToHex(byte[] bytes)
        {
            var hex = new StringBuilder(bytes.Length * 2);
            foreach (var b in bytes)
            {
                hex.Append(b.ToString("x2", CultureInfo.InvariantCulture));
            }

            return hex.ToString();
        }

        private static IEnumerable<ManifestEntry> Order(IEnumerable<ManifestEntry> files)
        {
            // Ordinal ordering: the same on every PC, whatever its language settings.
            return files.OrderBy(f => f.Root).ThenBy(f => f.Path, StringComparer.Ordinal);
        }
    }

    public sealed class ManifestEntry
    {
        /// <summary>Index of the save folder in the game's configuration.</summary>
        public int Root { get; set; }

        /// <summary>Path relative to the save folder, with forward slashes.</summary>
        public string Path { get; set; }

        public long Size { get; set; }

        public string Sha256 { get; set; }

        /// <summary>Restored on download; not part of the content hash.</summary>
        public DateTime LastWriteUtc { get; set; }
    }
}
