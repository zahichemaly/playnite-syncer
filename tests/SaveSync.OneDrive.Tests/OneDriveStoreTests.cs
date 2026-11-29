using SaveSync.Core;
using SaveSync.Core.Model;
using SaveSync.Core.Sync;
using SaveSync.Core.Tests.Support;
using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace SaveSync.OneDrive.Tests
{
    public sealed class OneDriveStoreTests : IDisposable
    {
        private const string Game = "steam-1245620";
        private static readonly CancellationToken None = CancellationToken.None;
        private readonly TempDir temp = new TempDir();
        private readonly FakeOneDrive fake = new FakeOneDrive();

        public void Dispose() => temp.Dispose();

        [Theory]
        [MemberData(nameof(CloudStoreContract.Names), MemberType = typeof(CloudStoreContract))]
        public Task MeetsTheStoreContract(string check) => CloudStoreContract.RunAsync(check, NewStore("PC-A"));

        [Fact]
        public async Task TheStateIsWrittenOnlyIfNoOtherPcWroteItSinceItWasRead()
        {
            var a = NewStore("PC-A");
            var b = NewStore("PC-B");
            await a.PutStateAsync(Game, State(1, "PC-A"), None);

            Assert.Equal(1, (await a.GetStateAsync(Game, None)).Revision);
            Assert.Equal(1, (await b.GetStateAsync(Game, None)).Revision);
            await b.PutStateAsync(Game, State(2, "PC-B"), None);

            // A read revision 1 and B has written since: OneDrive refuses A's write, and B's state stays.
            await Assert.ThrowsAsync<CloudStateChangedException>(() => a.PutStateAsync(Game, State(2, "PC-A"), None));
            Assert.Equal("PC-B", (await b.GetStateAsync(Game, None)).Machine);

            // After reading again, A can write.
            Assert.Equal(2, (await a.GetStateAsync(Game, None)).Revision);
            await a.PutStateAsync(Game, State(3, "PC-A"), None);
            Assert.Equal(3, (await b.GetStateAsync(Game, None)).Revision);
        }

        [Fact]
        public async Task BigSnapshots_GoUpInChunksOf320KiBMultiples_WithoutTheToken()
        {
            var store = NewStore("PC-A");
            var bytes = new byte[9 * 1024 * 1024 + 77];
            new Random(9).NextBytes(bytes);

            var reference = await store.UploadSnapshotAsync(Game, "r000001_20261129-100000Z_PC-A.zip", new MemoryStream(bytes), None);
            var back = new MemoryStream();
            await store.DownloadSnapshotAsync(Game, "r000001_20261129-100000Z_PC-A.zip", reference, back, None);

            Assert.Equal(new[] { GraphClient.ChunkSize, bytes.Length - GraphClient.ChunkSize }, fake.ChunkSizes);
            Assert.Equal(0, fake.ChunksSentWithToken);
            Assert.True(bytes.SequenceEqual(back.ToArray()));
        }

        [Fact]
        public async Task SmallSnapshots_GoUpInOneRequest()
        {
            var store = NewStore("PC-A");
            await store.UploadSnapshotAsync(Game, "r000001_20261129-100000Z_PC-A.zip", new MemoryStream(new byte[300 * 1024]), None);

            Assert.Empty(fake.ChunkSizes);
        }

        [Fact]
        public async Task DeletesAreForGood()
        {
            var store = NewStore("PC-A");
            await store.UploadSnapshotAsync(Game, "r000001_20261129-100000Z_PC-A.zip", new MemoryStream(new byte[10]), None);

            await store.DeleteSnapshotAsync(Game, "r000001_20261129-100000Z_PC-A.zip", None);

            Assert.Equal(1, fake.PermanentDeletes);
            Assert.Empty(fake.Names($"PlayniteSaveSync/{Game}/snapshots"));
        }

        [Fact]
        public async Task AnExpiredAccessToken_IsRefreshedAndTheRequestRetried()
        {
            var store = NewStore("PC-A");
            await store.ListGameIdsAsync(None);
            fake.ExpireTokenOnce = true;

            await store.PutConfigAsync(new GameSyncConfig { SyncId = Game }, None);

            Assert.NotNull(fake.Content($"PlayniteSaveSync/{Game}/game.json"));
        }

        [Fact]
        public async Task EveryNewRefreshToken_IsStored()
        {
            var tokenPath = Path.Combine(temp.Root, "token.bin");
            var auth = NewAuth(tokenPath);
            var graph = new GraphClient(auth, new HttpClient(fake));
            await graph.GetAccountAsync(None);
            auth.InvalidateAccessToken();
            await graph.GetAccountAsync(None);

            // A fresh process with the stored token can still refresh: it holds the latest refresh token.
            var later = new GraphClient(new OneDriveAuth(OneDriveAuth.DefaultClientId, tokenPath, new HttpClient(fake), FakeOneDrive.Authority), new HttpClient(fake));
            Assert.Equal("Test Player <player@example.com>", await later.GetAccountAsync(None));
        }

        [Fact]
        public async Task ARefusedRefresh_MeansSignInAgain_AndForgetsTheToken()
        {
            var tokenPath = Path.Combine(temp.Root, "token.bin");
            var auth = NewAuth(tokenPath);
            fake.RefuseRefreshWith = "invalid_grant";

            await Assert.ThrowsAsync<OneDriveSignInRequiredException>(() => new GraphClient(auth, new HttpClient(fake)).GetAccountAsync(None));
            Assert.False(File.Exists(tokenPath));
            Assert.False(auth.HasStoredToken);
        }

        [Fact]
        public async Task NoStoredToken_MeansSignIn()
        {
            var auth = new OneDriveAuth(OneDriveAuth.DefaultClientId, Path.Combine(temp.Root, "none.bin"), new HttpClient(fake), FakeOneDrive.Authority);

            await Assert.ThrowsAsync<OneDriveSignInRequiredException>(() => new OneDriveStore(new GraphClient(auth, new HttpClient(fake))).ListGameIdsAsync(None));
        }

        [Fact]
        public async Task ThrottlingIsWaitedOut_ButOnlyBriefly()
        {
            var store = NewStore("PC-A");
            await store.ListGameIdsAsync(None);

            fake.FailNext = 2;
            Assert.Empty(await store.ListGameIdsAsync(None));

            fake.FailNext = 10;
            fake.FailStatus = 503;
            fake.FailCode = "itemDisabledDueToPendingProvisioning";
            var error = await Assert.ThrowsAsync<OneDriveApiException>(() => store.ListGameIdsAsync(None));
            Assert.Equal(503, error.StatusCode);
            Assert.Equal("itemDisabledDueToPendingProvisioning", error.Code);
        }

        [Fact]
        public async Task TwoPcs_SyncThroughOneDrive()
        {
            var clock = new FakeClock();
            var a = new TestPc("PC-A", temp, NewStore("PC-A"), clock);
            var b = new TestPc("PC-B", temp, NewStore("PC-B"), clock);

            a.WriteSave("slot1.sav", "A: chapter 1");
            Assert.Equal(ExitOutcome.Uploaded, (await a.PlayAsync("A: chapter 2")).Outcome);

            Assert.Equal(LaunchOutcome.Downloaded, (await b.LaunchAsync()).Outcome);
            Assert.Equal("A: chapter 2", b.ReadSave("slot1.sav"));
            b.WriteSave("slot1.sav", "B: chapter 3");
            var bExit = await b.ExitAsync();
            Assert.Equal(ExitOutcome.Uploaded, bExit.Outcome);
            Assert.NotNull(bExit.Uploaded.SnapshotRef);

            Assert.Equal(LaunchOutcome.Downloaded, (await a.LaunchAsync()).Outcome);
            Assert.Equal("B: chapter 3", a.ReadSave("slot1.sav"));
            Assert.Empty(a.Prompts.Asked);
            Assert.Empty(b.Prompts.Asked);
        }

        private OneDriveStore NewStore(string pc)
        {
            var auth = NewAuth(Path.Combine(temp.Root, pc + "-token.bin"));
            return new OneDriveStore(new GraphClient(auth, new HttpClient(fake)));
        }

        /// <summary>An auth that holds the fake's current refresh token, as if it had signed in.</summary>
        private OneDriveAuth NewAuth(string tokenPath)
        {
            var auth = new OneDriveAuth(OneDriveAuth.DefaultClientId, tokenPath, new HttpClient(fake), FakeOneDrive.Authority);
            auth.SaveRefreshToken(fake.CurrentRefreshToken);
            return auth;
        }

        private static CloudState State(long revision, string machine) => new CloudState
        {
            Revision = revision,
            Snapshot = $"r{revision:D6}_20261129-100000Z_{machine}.zip",
            ContentHash = "hash" + revision,
            UploadedUtc = new DateTime(2026, 11, 29, 10, 0, 0, DateTimeKind.Utc),
            Machine = machine,
        };
    }
}
