using SaveSync.Core;
using SaveSync.Core.Model;
using SaveSync.Core.Sync;
using SaveSync.Core.Tests.Support;
using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace SaveSync.Mega.Tests
{
    public class MegaStoreTests
    {
        private const string Game = "steam-1245620";
        private const string Root = MegaStore.DefaultRootFolderName;
        private static readonly CancellationToken None = CancellationToken.None;
        private static readonly TimeSpan Long = TimeSpan.FromHours(1);

        [Theory]
        [MemberData(nameof(CloudStoreContract.Names), MemberType = typeof(CloudStoreContract))]
        public Task MeetsTheStoreContract(string check) => CloudStoreContract.RunAsync(check, new MegaStore(new FakeMega()));

        [Fact]
        public async Task ReplacingAFile_WritesTheNextNumber_AndDeletesTheOldOne()
        {
            var mega = new FakeMega();
            var store = new MegaStore(mega);

            await store.PutStateAsync(Game, State(1), None);
            await store.PutStateAsync(Game, State(2), None);
            await store.PutStateAsync(Game, State(3), None);
            await store.PutConfigAsync(new GameSyncConfig { SyncId = Game, DisplayName = "First" }, None);
            await store.PutConfigAsync(new GameSyncConfig { SyncId = Game, DisplayName = "Second" }, None);

            Assert.Equal(new[] { "game.000002.json", "state.000003.json" }, mega.FileNames(Root, Game));
            Assert.Equal(3, (await store.GetStateAsync(Game, None)).Revision);
            Assert.Equal("Second", (await store.GetConfigAsync(Game, None)).DisplayName);
        }

        [Fact]
        public async Task TheHighestNumberWins_NotTheCreationTime()
        {
            // The moment between uploading a new state and deleting the old one, as the spike saw it: both files
            // exist and were made in the same second. Also a clock that puts the newer file earlier.
            var mega = new FakeMega();
            await new MegaStore(mega).PutStateAsync(Game, State(1), None);
            var folder = mega.Folder(Root, Game);
            mega.AddFile(folder, "state.000002.json", Json.ToBytes(State(2)));
            Assert.Equal(2, (await new MegaStore(mega).GetStateAsync(Game, None)).Revision);

            mega.Now = mega.Now.AddMinutes(-5);
            mega.AddFile(folder, "state.000003.json", Json.ToBytes(State(3)));
            Assert.Equal(3, (await new MegaStore(mega).GetStateAsync(Game, None)).Revision);
        }

        [Fact]
        public async Task AWriteDeletesOnlyWhatItSaw_SoTwoPcsWritingAtOnceNeverLoseTheState()
        {
            var mega = new FakeMega();
            var a = new MegaStore(mega, listingReuse: Long);
            var b = new MegaStore(mega);
            await b.PutStateAsync(Game, State(1, "PC-B"), None);
            Assert.Equal(1, (await a.GetStateAsync(Game, None)).Revision);

            // B replaces the state; A, still working from its earlier listing, writes the same number.
            await b.PutStateAsync(Game, State(2, "PC-B"), None);
            await a.PutStateAsync(Game, State(2, "PC-A"), None);

            Assert.Equal(new[] { "state.000002.json", "state.000002.json" }, mega.FileNames(Root, Game));
            var seenByA = await new MegaStore(mega).GetStateAsync(Game, None);
            var seenByB = await new MegaStore(mega).GetStateAsync(Game, None);
            Assert.Equal(seenByA.Machine, seenByB.Machine);

            // The next write tidies up both.
            await b.PutStateAsync(Game, State(3, "PC-B"), None);
            Assert.Equal(new[] { "state.000003.json" }, mega.FileNames(Root, Game));
        }

        [Fact]
        public async Task CallsAtTheSameTime_ShareOneListing()
        {
            var mega = new FakeMega();
            var store = new MegaStore(mega, listingReuse: Long);
            await store.PutStateAsync(Game, State(1), None);
            await store.PutSessionAsync(Game, Session("PC-B", 10), None);
            var before = mega.Listings;

            // What a launch reads.
            await Task.WhenAll(store.GetStateAsync(Game, None), store.ListSessionsAsync(Game, None));

            Assert.Equal(before + 1, mega.Listings);
        }

        [Fact]
        public async Task AListingIsReusedOnlyUntilThisStoreWrites()
        {
            var mega = new FakeMega();
            var a = new MegaStore(mega, listingReuse: Long);
            var b = new MegaStore(mega);
            await b.PutStateAsync(Game, State(1, "PC-B"), None);
            Assert.Equal(1, (await a.GetStateAsync(Game, None)).Revision);

            // Another PC uploads. A's listing is still young, so A doesn't see it yet...
            await b.PutStateAsync(Game, State(2, "PC-B"), None);
            await a.ListGameIdsAsync(None);

            // ...but A's own upload drops the listing, so the re-check before writing the state sees it.
            await a.UploadSnapshotAsync(Game, "r000002_20261128-100000Z_PC-A.zip", new MemoryStream(new byte[10]), None);
            Assert.Equal(2, (await a.GetStateAsync(Game, None)).Revision);
        }

        [Fact]
        public async Task WithNoReuse_EveryCallLists()
        {
            var mega = new FakeMega();
            var store = new MegaStore(mega, listingReuse: TimeSpan.Zero);
            await store.PutStateAsync(Game, State(1), None);
            var before = mega.Listings;

            await store.GetStateAsync(Game, None);
            await store.GetStateAsync(Game, None);

            Assert.Equal(before + 2, mega.Listings);
        }

        [Fact]
        public async Task AFileReplacedSinceTheListing_IsReadFromANewListing()
        {
            var mega = new FakeMega();
            var a = new MegaStore(mega, listingReuse: Long);
            var b = new MegaStore(mega);
            await b.PutStateAsync(Game, State(1), None);
            await a.ListGameIdsAsync(None);
            await b.PutStateAsync(Game, State(2), None);

            // A's listing still has state.000001, which B deleted: the download fails, and A lists again.
            Assert.Equal(2, (await a.GetStateAsync(Game, None)).Revision);
        }

        [Fact]
        public async Task FoldersTwoPcsCreatedAtOnce_AreReadTogether_AndNewOnesGoInTheOldest()
        {
            var mega = new FakeMega();
            var older = mega.AddFolder(mega.CloudDrive, Root);
            mega.Now = mega.Now.AddSeconds(5);
            var newer = mega.AddFolder(mega.CloudDrive, Root);
            mega.AddFile(mega.AddFolder(newer, Game), "state.000001.json", Json.ToBytes(State(1)));
            var store = new MegaStore(mega);

            Assert.Equal(1, (await store.GetStateAsync(Game, None)).Revision);
            Assert.Equal(new[] { Game }, await store.ListGameIdsAsync(None));

            await store.PutConfigAsync(new GameSyncConfig { SyncId = "gog-1207658924" }, None);
            Assert.Equal(1, mega.CountFolders(older, "gog-1207658924"));
            Assert.Equal(0, mega.CountFolders(newer, "gog-1207658924"));
            Assert.Equal(2, mega.CountFolders(mega.CloudDrive, Root));
        }

        [Fact]
        public async Task OnlyTheCloudDriveCounts_NotTheRubbishBin()
        {
            var mega = new FakeMega();
            var bin = (await mega.GetAllAsync(None)).Single(n => n.Kind == MegaNodeKind.Other);
            mega.AddFile(mega.AddFolder(mega.AddFolder(bin, Root), Game), "state.000001.json", Json.ToBytes(State(1)));

            var store = new MegaStore(mega);

            Assert.Null(await store.GetStateAsync(Game, None));
            Assert.Empty(await store.ListGameIdsAsync(None));
        }

        [Fact]
        public async Task APcsMarker_IsListedOnceWhileBeingReplaced()
        {
            var mega = new FakeMega();
            var store = new MegaStore(mega);
            await store.PutSessionAsync(Game, Session("PC-A", 10), None);
            mega.AddFile(mega.Folder(Root, Game, "sessions"), "PC-A.000002.json", Json.ToBytes(Session("PC-A", 11)));

            var listed = await new MegaStore(mega).ListSessionsAsync(Game, None);

            var only = Assert.Single(listed);
            Assert.Equal(11, only.StartedUtc.Hour);
            await store.DeleteSessionAsync(Game, "PC-A", None);
            Assert.Empty(mega.FileNames(Root, Game, "sessions"));
        }

        [Fact]
        public async Task MachineNamesWithDots_Work()
        {
            var mega = new FakeMega();
            var store = new MegaStore(mega);
            await store.PutSessionAsync(Game, Session("pc.home", 10), None);
            await store.PutSessionAsync(Game, Session("pc.home.2", 11), None);
            await store.PutSessionAsync(Game, Session("pc.home", 12), None);

            var listed = (await store.ListSessionsAsync(Game, None)).OrderBy(s => s.Machine, StringComparer.Ordinal).ToList();

            Assert.Equal(new[] { "pc.home", "pc.home.2" }, listed.Select(s => s.Machine));
            Assert.Equal(12, listed[0].StartedUtc.Hour);
            await store.DeleteSessionAsync(Game, "pc.home", None);
            Assert.Equal(new[] { "pc.home.2.000001.json" }, mega.FileNames(Root, Game, "sessions"));
        }

        [Fact]
        public async Task TwoPcs_SyncThroughMega()
        {
            using (var temp = new TempDir())
            {
                var mega = new FakeMega();
                var clock = new FakeClock();
                var a = new TestPc("PC-A", temp, new MegaStore(mega), clock);
                var b = new TestPc("PC-B", temp, new MegaStore(mega), clock);

                a.WriteSave("slot1.sav", "A: chapter 1");
                Assert.Equal(ExitOutcome.Uploaded, (await a.PlayAsync("A: chapter 2")).Outcome);

                Assert.Equal(LaunchOutcome.Downloaded, (await b.LaunchAsync()).Outcome);
                Assert.Equal("A: chapter 2", b.ReadSave("slot1.sav"));
                b.WriteSave("slot1.sav", "B: chapter 3");
                var bExit = await b.ExitAsync();
                Assert.Equal(ExitOutcome.Uploaded, bExit.Outcome);
                Assert.Equal(2, bExit.Uploaded.Revision);
                Assert.NotNull(bExit.Uploaded.SnapshotRef);

                Assert.Equal(LaunchOutcome.Downloaded, (await a.LaunchAsync()).Outcome);
                Assert.Equal("B: chapter 3", a.ReadSave("slot1.sav"));
                Assert.Empty(a.Prompts.Asked);
                Assert.Empty(b.Prompts.Asked);

                await a.BackgroundWrites.WaitAllAsync(TimeSpan.FromSeconds(10));
                await b.BackgroundWrites.WaitAllAsync(TimeSpan.FromSeconds(10));
                Assert.Equal(new[] { "state.000002.json" }, mega.FileNames(Root, TestPc.GameSyncId));
                Assert.Equal(new[] { "PC-A.000001.json" }, mega.FileNames(Root, TestPc.GameSyncId, "sessions"));
            }
        }

        private static CloudState State(long revision, string machine = "PC-A")
        {
            return new CloudState
            {
                Revision = revision,
                Snapshot = $"r{revision:D6}_20261128-100000Z_{machine}.zip",
                ContentHash = "hash" + revision,
                UploadedUtc = new DateTime(2026, 11, 28, 10, 0, 0, DateTimeKind.Utc),
                Machine = machine,
            };
        }

        private static SessionInfo Session(string machine, int hour)
        {
            return new SessionInfo { Machine = machine, StartedUtc = new DateTime(2026, 11, 28, hour, 0, 0, DateTimeKind.Utc), GameName = "Game" };
        }
    }
}
