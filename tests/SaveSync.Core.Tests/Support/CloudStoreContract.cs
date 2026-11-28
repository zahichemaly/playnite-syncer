using SaveSync.Core.Cloud;
using SaveSync.Core.Model;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace SaveSync.Core.Tests.Support
{
    /// <summary>
    /// The behavior every <see cref="ICloudStore"/> must have. Runs against LocalFolderStore (always) and
    /// GoogleDriveStore (live tests, opt-in). Each check uses its own sync ID, so checks can share a store.
    /// </summary>
    public static class CloudStoreContract
    {
        private static readonly CancellationToken None = CancellationToken.None;

        private static readonly Dictionary<string, Func<ICloudStore, Task>> Checks = new Dictionary<string, Func<ICloudStore, Task>>
        {
            ["missing game reads as empty"] = MissingGameReadsAsEmpty,
            ["config round trip"] = ConfigRoundTrip,
            ["state is overwritten in place"] = StateIsOverwritten,
            ["snapshot upload, list, download, delete"] = SnapshotLifecycle,
            ["large snapshot round trip"] = LargeSnapshotRoundTrip,
            ["sessions put, list, delete"] = Sessions,
            ["game ids are listed"] = GameIdsAreListed,
        };

        public static IEnumerable<object[]> Names => Checks.Keys.Select(name => new object[] { name });

        public static Task RunAsync(string name, ICloudStore store) => Checks[name](store);

        private static async Task MissingGameReadsAsEmpty(ICloudStore store)
        {
            var id = NewId("missing");
            Assert.Null(await store.GetStateAsync(id, None));
            Assert.Null(await store.GetConfigAsync(id, None));
            Assert.Empty(await store.ListSnapshotsAsync(id, None));
            Assert.Empty(await store.ListSessionsAsync(id, None));

            // Deleting what isn't there is fine; downloading it isn't.
            await store.DeleteSnapshotAsync(id, "r000001_20261128-100000Z_PC-A.zip", None);
            await store.DeleteSessionAsync(id, "PC-A", None);
            await Assert.ThrowsAnyAsync<Exception>(() => store.DownloadSnapshotAsync(id, "r000001_20261128-100000Z_PC-A.zip", null, new MemoryStream(), None));
        }

        private static async Task ConfigRoundTrip(ICloudStore store)
        {
            var id = NewId("config");
            await store.PutConfigAsync(new GameSyncConfig
            {
                SyncId = id,
                DisplayName = "冥契のルペルカリア",
                Roots =
                {
                    new SaveRootConfig { Path = @"%APPDATA%\Studio\Game", Include = new List<string> { "*.sav" }, Exclude = new List<string> { "*.log" } },
                    new SaveRootConfig { Path = @"{InstallDir}\savedata" },
                },
            }, None);

            var read = await store.GetConfigAsync(id, None);

            Assert.Equal("冥契のルペルカリア", read.DisplayName);
            Assert.Equal(2, read.Roots.Count);
            Assert.Equal(new[] { "*.sav" }, read.Roots[0].Include);
            Assert.Equal(new[] { "*.log" }, read.Roots[0].Exclude);
            Assert.Equal(new[] { "**" }, read.Roots[1].Include);
        }

        private static async Task StateIsOverwritten(ICloudStore store)
        {
            var id = NewId("state");
            await store.PutStateAsync(id, State(1, "r000001_20261128-100000Z_PC-A.zip"), None);
            Assert.Equal(1, (await store.GetStateAsync(id, None)).Revision);

            await store.PutStateAsync(id, State(2, "r000002_20261128-101000Z_PC-B.zip"), None);
            var read = await store.GetStateAsync(id, None);

            Assert.Equal(2, read.Revision);
            Assert.Equal("r000002_20261128-101000Z_PC-B.zip", read.Snapshot);
            Assert.Equal("PC-B", read.Machine);
        }

        private static async Task SnapshotLifecycle(ICloudStore store)
        {
            var id = NewId("snapshots");
            const string first = "r000001_20261128-100000Z_PC-A.zip";
            const string second = "r000002_20261128-101000Z_PC-B.zip";
            var firstBytes = RandomBytes(1000, 1);
            var secondBytes = RandomBytes(10, 2);

            var firstRef = await store.UploadSnapshotAsync(id, first, new MemoryStream(firstBytes), None);
            var secondRef = await store.UploadSnapshotAsync(id, second, new MemoryStream(secondBytes), None);

            var listed = (await store.ListSnapshotsAsync(id, None)).OrderBy(s => s.Name, StringComparer.Ordinal).ToList();
            Assert.Equal(new[] { first, second }, listed.Select(s => s.Name));
            Assert.Equal(new long[] { 1000, 10 }, listed.Select(s => s.SizeBytes));

            // By name, and by the store's reference (what another PC reads from state.json).
            var byName = new MemoryStream();
            await store.DownloadSnapshotAsync(id, first, null, byName, None);
            Assert.Equal(firstBytes, byName.ToArray());
            var byReference = new MemoryStream();
            await store.DownloadSnapshotAsync(id, second, secondRef, byReference, None);
            Assert.Equal(secondBytes, byReference.ToArray());

            await store.DeleteSnapshotAsync(id, first, None);
            Assert.Equal(new[] { second }, (await store.ListSnapshotsAsync(id, None)).Select(s => s.Name));
            await Assert.ThrowsAnyAsync<Exception>(() => store.DownloadSnapshotAsync(id, first, firstRef, new MemoryStream(), None));
        }

        private static async Task LargeSnapshotRoundTrip(ICloudStore store)
        {
            var id = NewId("large");
            const string name = "r000001_20261128-100000Z_PC-A.zip";
            var bytes = RandomBytes(3 * 1024 * 1024 + 123, 3);

            var reference = await store.UploadSnapshotAsync(id, name, new MemoryStream(bytes), None);
            var downloaded = new MemoryStream();
            await store.DownloadSnapshotAsync(id, name, reference, downloaded, None);

            Assert.Equal(bytes.Length, downloaded.Length);
            Assert.True(bytes.SequenceEqual(downloaded.ToArray()), "Downloaded bytes differ from the upload.");
        }

        private static async Task Sessions(ICloudStore store)
        {
            var id = NewId("sessions");
            var later = new DateTime(2026, 11, 28, 12, 0, 0, DateTimeKind.Utc);
            await store.PutSessionAsync(id, new SessionInfo { Machine = "PC-A", StartedUtc = later.AddHours(-1), GameName = "Game" }, None);
            await store.PutSessionAsync(id, new SessionInfo { Machine = "PC-B", StartedUtc = later, GameName = "Game" }, None);
            await store.PutSessionAsync(id, new SessionInfo { Machine = "PC-A", StartedUtc = later, GameName = "Game" }, None);

            var sessions = (await store.ListSessionsAsync(id, None)).OrderBy(s => s.Machine, StringComparer.Ordinal).ToList();
            Assert.Equal(new[] { "PC-A", "PC-B" }, sessions.Select(s => s.Machine));
            Assert.Equal(later, sessions[0].StartedUtc);

            await store.DeleteSessionAsync(id, "PC-A", None);
            Assert.Equal(new[] { "PC-B" }, (await store.ListSessionsAsync(id, None)).Select(s => s.Machine));
        }

        private static async Task GameIdsAreListed(ICloudStore store)
        {
            var first = NewId("ids");
            var second = NewId("ids");
            await store.PutConfigAsync(new GameSyncConfig { SyncId = first }, None);
            await store.PutStateAsync(second, State(1, "r000001_20261128-100000Z_PC-A.zip"), None);

            var ids = await store.ListGameIdsAsync(None);

            Assert.Contains(first, ids);
            Assert.Contains(second, ids);
        }

        private static CloudState State(long revision, string snapshot)
        {
            return new CloudState
            {
                Revision = revision,
                Snapshot = snapshot,
                ContentHash = "hash" + revision,
                FileCount = 1,
                TotalBytes = 10,
                UploadedUtc = new DateTime(2026, 11, 28, 10, 0, 0, DateTimeKind.Utc),
                Machine = snapshot.Substring(snapshot.LastIndexOf('_') + 1).Replace(".zip", string.Empty),
            };
        }

        private static string NewId(string kind) => "contract-" + kind + "-" + Guid.NewGuid().ToString("N").Substring(0, 8);

        private static byte[] RandomBytes(int count, int seed)
        {
            var bytes = new byte[count];
            new Random(seed).NextBytes(bytes);
            return bytes;
        }
    }
}
