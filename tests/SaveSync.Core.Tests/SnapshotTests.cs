using SaveSync.Core.Model;
using SaveSync.Core.Paths;
using SaveSync.Core.Snapshots;
using SaveSync.Core.Tests.Support;
using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading;
using Xunit;

namespace SaveSync.Core.Tests
{
    public class SnapshotTests : IDisposable
    {
        private readonly TempDir temp = new TempDir();

        public void Dispose() => temp.Dispose();

        [Fact]
        public void Scan_SameBytesDifferentTimestamps_SameHash()
        {
            var a = temp.Sub("a");
            var b = temp.Sub("b");
            Files.Write(Path.Combine(a, "slot1.sav"), "progress");
            Files.Write(Path.Combine(b, "slot1.sav"), "progress");
            File.SetLastWriteTimeUtc(Path.Combine(b, "slot1.sav"), new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));

            Assert.Equal(Scan(a).ContentHash, Scan(b).ContentHash);
        }

        [Fact]
        public void Scan_DetectsContentChangesAndRenames()
        {
            var dir = temp.Sub("saves");
            Files.Write(Path.Combine(dir, "slot1.sav"), "v1");
            var original = Scan(dir).ContentHash;

            Files.Write(Path.Combine(dir, "slot1.sav"), "v2");
            var changed = Scan(dir).ContentHash;

            File.Move(Path.Combine(dir, "slot1.sav"), Path.Combine(dir, "slot2.sav"));
            var renamed = Scan(dir).ContentHash;

            Assert.Equal(3, new[] { original, changed, renamed }.Distinct().Count());
        }

        [Fact]
        public void Scan_MissingFolder_IsEmpty()
        {
            var manifest = Scan(temp.Sub("does-not-exist"));
            Assert.True(manifest.IsEmpty);
            Assert.Equal(SaveManifest.EmptyHash, manifest.ContentHash);
        }

        [Fact]
        public void Scan_AppliesTheFilter()
        {
            var dir = temp.Sub("saves");
            Files.Write(Path.Combine(dir, "slot1.sav"), "x");
            Files.Write(Path.Combine(dir, "debug.log"), "noise");
            var roots = new[] { new ResolvedRoot(dir, new PathFilter(null, new[] { "*.log" })) };

            var manifest = SaveScanner.Scan(roots, null, CancellationToken.None);

            Assert.Equal(new[] { "slot1.sav" }, manifest.Files.Select(f => f.Path));
        }

        [Fact]
        public void Scan_TooManyFiles_Throws()
        {
            var dir = temp.Sub("install");
            for (var i = 0; i < 3; i++)
            {
                Files.Write(Path.Combine(dir, $"file{i}.bin"), "x");
            }

            Assert.Throws<SaveRootTooLargeException>(() =>
                SaveScanner.Scan(new[] { new ResolvedRoot(dir) }, new ScanLimits { MaxFiles = 2 }, CancellationToken.None));
        }

        [Fact]
        public void CreateAndRestore_RoundTripsFoldersUnicodeNamesAndTimestamps()
        {
            var source0 = temp.Sub("src0");
            var source1 = temp.Sub("src1");
            Files.Write(Path.Combine(source0, "slot1.sav"), "one");
            Files.Write(Path.Combine(source0, "セーブ", "データ1.sav"), "二");
            Files.Write(Path.Combine(source1, "config", "settings.ini"), "[video]\nvsync=1");
            var stamp = new DateTime(2025, 6, 1, 12, 30, 0, DateTimeKind.Utc);
            File.SetLastWriteTimeUtc(Path.Combine(source0, "slot1.sav"), stamp);

            var zip = new MemoryStream();
            var created = SnapshotArchive.Create(new[] { new ResolvedRoot(source0), new ResolvedRoot(source1) }, null, zip, CancellationToken.None);
            Assert.Equal(Scan(source0, source1).ContentHash, created.ContentHash);

            var target0 = temp.Sub("dst0");
            var target1 = temp.Sub("dst1");
            zip.Position = 0;
            SnapshotArchive.Restore(zip, new[] { new ResolvedRoot(target0), new ResolvedRoot(target1) }, created.ContentHash, temp.Sub("staging"), CancellationToken.None);

            Assert.Equal("二", Files.Read(Path.Combine(target0, "セーブ", "データ1.sav")));
            Assert.Equal("[video]\nvsync=1", Files.Read(Path.Combine(target1, "config", "settings.ini")));
            Assert.Equal(stamp, File.GetLastWriteTimeUtc(Path.Combine(target0, "slot1.sav")));
            Assert.Equal(created.ContentHash, Scan(target0, target1).ContentHash);
        }

        [Fact]
        public void Restore_DeletesFilesNotInSnapshot_ButOnlyThoseMatchingTheFilter()
        {
            var source = temp.Sub("src");
            Files.Write(Path.Combine(source, "slot1.sav"), "cloud");
            var zip = new MemoryStream();
            var created = SnapshotArchive.Create(new[] { new ResolvedRoot(source) }, null, zip, CancellationToken.None);

            var target = temp.Sub("dst");
            Files.Write(Path.Combine(target, "slot1.sav"), "local");
            Files.Write(Path.Combine(target, "old", "slot9.sav"), "stale");
            Files.Write(Path.Combine(target, "debug.log"), "keep me");
            var filter = new PathFilter(null, new[] { "*.log" });

            zip.Position = 0;
            SnapshotArchive.Restore(zip, new[] { new ResolvedRoot(target, filter) }, created.ContentHash, temp.Sub("staging"), CancellationToken.None);

            Assert.Equal("cloud", Files.Read(Path.Combine(target, "slot1.sav")));
            Assert.False(File.Exists(Path.Combine(target, "old", "slot9.sav")));
            Assert.Equal("keep me", Files.Read(Path.Combine(target, "debug.log")));
        }

        [Fact]
        public void Restore_WrongExpectedHash_ThrowsAndChangesNothing()
        {
            var source = temp.Sub("src");
            Files.Write(Path.Combine(source, "slot1.sav"), "cloud");
            var zip = new MemoryStream();
            SnapshotArchive.Create(new[] { new ResolvedRoot(source) }, null, zip, CancellationToken.None);

            var target = temp.Sub("dst");
            Files.Write(Path.Combine(target, "slot1.sav"), "local");

            zip.Position = 0;
            Assert.Throws<SnapshotIntegrityException>(() =>
                SnapshotArchive.Restore(zip, new[] { new ResolvedRoot(target) }, "not-the-hash", temp.Sub("staging"), CancellationToken.None));
            Assert.Equal("local", Files.Read(Path.Combine(target, "slot1.sav")));
        }

        [Fact]
        public void Restore_CorruptFile_ThrowsAndChangesNothing()
        {
            var zip = HandMadeZip("slot1.sav", actualContent: "tampered", manifestContent: "original");
            var target = temp.Sub("dst");
            Files.Write(Path.Combine(target, "slot1.sav"), "local");

            Assert.Throws<SnapshotIntegrityException>(() =>
                SnapshotArchive.Restore(zip, new[] { new ResolvedRoot(target) }, null, temp.Sub("staging"), CancellationToken.None));
            Assert.Equal("local", Files.Read(Path.Combine(target, "slot1.sav")));
        }

        [Theory]
        [InlineData("../evil.txt")]
        [InlineData("a/../../evil.txt")]
        [InlineData("/abs.txt")]
        [InlineData("C:/x.txt")]
        public void Restore_UnsafePath_Throws(string path)
        {
            var zip = HandMadeZip(path, actualContent: "x", manifestContent: "x");
            Assert.Throws<SnapshotIntegrityException>(() =>
                SnapshotArchive.Restore(zip, new[] { new ResolvedRoot(temp.Sub("dst")) }, null, temp.Sub("staging"), CancellationToken.None));
            Assert.False(File.Exists(temp.Sub("evil.txt")));
        }

        [Fact]
        public void Backup_SkipsEmptySavesAndKeepsOnlyTheNewest()
        {
            var store = new BackupStore(temp.Sub("backups"), keep: 2);
            var saves = temp.Sub("saves");
            var roots = new[] { new ResolvedRoot(saves) };
            var now = new DateTime(2026, 11, 28, 10, 0, 0, DateTimeKind.Utc);

            Assert.Null(store.Backup("steam-1", roots, "before-download", now, null, CancellationToken.None));

            Files.Write(Path.Combine(saves, "slot1.sav"), "x");
            for (var i = 0; i < 4; i++)
            {
                Assert.NotNull(store.Backup("steam-1", roots, "before-download", now.AddMinutes(i), null, CancellationToken.None));
            }

            var kept = store.List("steam-1");
            Assert.Equal(2, kept.Count);
            Assert.StartsWith("20261128-100300", Path.GetFileName(kept[0]));
        }

        private SaveManifest Scan(params string[] directories)
        {
            return SaveScanner.Scan(directories.Select(d => new ResolvedRoot(d)).ToList(), null, CancellationToken.None);
        }

        /// <summary>A zip whose manifest is self-consistent but describes <paramref name="manifestContent"/>.</summary>
        private static MemoryStream HandMadeZip(string path, string actualContent, string manifestContent)
        {
            var manifestBytes = Encoding.UTF8.GetBytes(manifestContent);
            string sha;
            using (var hasher = System.Security.Cryptography.SHA256.Create())
            {
                sha = SaveManifest.ToHex(hasher.ComputeHash(manifestBytes));
            }

            var manifest = SaveManifest.Create(new[] { new ManifestEntry { Root = 0, Path = path, Size = manifestBytes.Length, Sha256 = sha } });
            var stream = new MemoryStream();
            using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, true, Encoding.UTF8))
            {
                using (var entry = new StreamWriter(zip.CreateEntry("root0/" + path).Open(), new UTF8Encoding(false)))
                {
                    entry.Write(actualContent);
                }

                using (var entry = zip.CreateEntry(SnapshotArchive.ManifestEntryName).Open())
                {
                    var bytes = Json.ToBytes(manifest);
                    entry.Write(bytes, 0, bytes.Length);
                }
            }

            stream.Position = 0;
            return stream;
        }
    }
}
