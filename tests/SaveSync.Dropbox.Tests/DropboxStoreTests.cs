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

namespace SaveSync.Dropbox.Tests
{
    public sealed class DropboxStoreTests : IDisposable
    {
        private const string Game = "steam-1245620";
        private static readonly CancellationToken None = CancellationToken.None;
        private readonly TempDir temp = new TempDir();
        private readonly FakeDropbox fake = new FakeDropbox();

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

            // A read revision 1 and B has written since: Dropbox refuses A's write, and B's state stays.
            await Assert.ThrowsAsync<CloudStateChangedException>(() => a.PutStateAsync(Game, State(2, "PC-A"), None));
            Assert.Equal("PC-B", (await b.GetStateAsync(Game, None)).Machine);

            // After reading again, A can write, and again after its own write.
            Assert.Equal(2, (await a.GetStateAsync(Game, None)).Revision);
            await a.PutStateAsync(Game, State(3, "PC-A"), None);
            await a.PutStateAsync(Game, State(4, "PC-A"), None);
            Assert.Equal(4, (await b.GetStateAsync(Game, None)).Revision);
        }

        [Fact]
        public async Task AFirstState_DoesNotReplaceOneAnotherPcWroteMeanwhile()
        {
            var a = NewStore("PC-A");
            var b = NewStore("PC-B");
            Assert.Null(await a.GetStateAsync(Game, None));
            Assert.Null(await b.GetStateAsync(Game, None));

            await b.PutStateAsync(Game, State(1, "PC-B"), None);

            // A saw no state, so it writes only if there still is none.
            await Assert.ThrowsAsync<CloudStateChangedException>(() => a.PutStateAsync(Game, State(1, "PC-A"), None));
            Assert.Equal("PC-B", (await a.GetStateAsync(Game, None)).Machine);
        }

        [Fact]
        public async Task BigSnapshots_GoUpThroughAnUploadSession_In8MiBChunks()
        {
            var store = NewStore("PC-A");
            var bytes = new byte[17 * 1024 * 1024 + 77];
            new Random(9).NextBytes(bytes);

            var reference = await store.UploadSnapshotAsync(Game, "r000001_20261129-100000Z_PC-A.zip", new MemoryStream(bytes), None);
            var back = new MemoryStream();
            await store.DownloadSnapshotAsync(Game, "r000001_20261129-100000Z_PC-A.zip", reference, back, None);

            Assert.Equal(new[] { DropboxClient.ChunkSize, DropboxClient.ChunkSize, bytes.Length - 2 * DropboxClient.ChunkSize }, fake.ChunkSizes);
            Assert.StartsWith("id:", reference);
            Assert.True(bytes.SequenceEqual(back.ToArray()));
        }

        [Fact]
        public async Task SmallSnapshots_GoUpInOneRequest()
        {
            var store = NewStore("PC-A");
            await store.UploadSnapshotAsync(Game, "r000001_20261129-100000Z_PC-A.zip", new MemoryStream(new byte[300 * 1024]), None);

            Assert.Empty(fake.ChunkSizes);
            Assert.Equal(300 * 1024, fake.Content($"/PlayniteSaveSync/{Game}/snapshots/r000001_20261129-100000Z_PC-A.zip").Length);
        }

        [Fact]
        public async Task ASnapshotWhoseIdIsGone_IsDownloadedByName()
        {
            var store = NewStore("PC-A");
            await store.UploadSnapshotAsync(Game, "r000001_20261129-100000Z_PC-A.zip", new MemoryStream(new byte[] { 1, 2, 3 }), None);

            var back = new MemoryStream();
            await store.DownloadSnapshotAsync(Game, "r000001_20261129-100000Z_PC-A.zip", "id:gone", back, None);

            Assert.Equal(new byte[] { 1, 2, 3 }, back.ToArray());
        }

        [Fact]
        public async Task NamesOutsideAscii_WorkInTheFolderName()
        {
            var store = NewStore("PC-A", "Spielstände 冥契");
            await store.PutStateAsync(Game, State(1, "PC-A"), None);

            Assert.Equal(1, (await store.GetStateAsync(Game, None)).Revision);
            Assert.Equal(new[] { Game }, await store.ListGameIdsAsync(None));
        }

        [Fact]
        public async Task LongListings_AreReadPageByPage()
        {
            var store = NewStore("PC-A");
            fake.PageSize = 2;
            var games = Enumerable.Range(1, 5).Select(i => "steam-10" + i).ToList();
            foreach (var game in games)
            {
                await store.PutConfigAsync(new GameSyncConfig { SyncId = game }, None);
            }

            Assert.Equal(games, await store.ListGameIdsAsync(None));
        }

        [Fact]
        public async Task AnExpiredAccessToken_IsRefreshedAndTheRequestRetried()
        {
            var store = NewStore("PC-A");
            await store.ListGameIdsAsync(None);
            fake.ExpireTokenOnce = true;

            await store.PutConfigAsync(new GameSyncConfig { SyncId = Game }, None);

            Assert.NotNull(fake.Content($"/PlayniteSaveSync/{Game}/game.json"));
            Assert.Equal(2, fake.Refreshes);
        }

        [Fact]
        public async Task TheAccessTokenIsReused_UntilItExpires()
        {
            var store = NewStore("PC-A");
            await store.ListGameIdsAsync(None);
            await store.PutConfigAsync(new GameSyncConfig { SyncId = Game }, None);
            await store.GetConfigAsync(Game, None);

            Assert.Equal(1, fake.Refreshes);
        }

        [Fact]
        public async Task TheStoredRefreshToken_KeepsWorkingAfterRefreshes()
        {
            var tokenPath = Path.Combine(temp.Root, "token.bin");
            var auth = NewAuth(tokenPath);
            var client = new DropboxClient(auth, new HttpClient(fake), null, FakeDropbox.ApiUrl, FakeDropbox.ContentUrl);
            await client.GetAccountAsync(None);
            auth.InvalidateAccessToken();
            await client.GetAccountAsync(None);

            // A fresh process with the stored token can still refresh: Dropbox doesn't replace it.
            var later = new DropboxClient(new DropboxAuth(DropboxAuth.DefaultAppKey, tokenPath, new HttpClient(fake), FakeDropbox.ApiBase), new HttpClient(fake), null, FakeDropbox.ApiUrl, FakeDropbox.ContentUrl);
            Assert.Equal("Test Player <player@example.com>", await later.GetAccountAsync(None));
        }

        [Fact]
        public async Task ARefusedRefresh_MeansSignInAgain_AndForgetsTheToken()
        {
            var tokenPath = Path.Combine(temp.Root, "token.bin");
            var auth = NewAuth(tokenPath);
            fake.RefuseRefreshWith = "invalid_grant";

            await Assert.ThrowsAsync<DropboxSignInRequiredException>(() => NewClient(auth).GetAccountAsync(None));
            Assert.False(File.Exists(tokenPath));
            Assert.False(auth.HasStoredToken);
        }

        [Fact]
        public async Task NoStoredToken_MeansSignIn()
        {
            var auth = new DropboxAuth(DropboxAuth.DefaultAppKey, Path.Combine(temp.Root, "none.bin"), new HttpClient(fake), FakeDropbox.ApiBase);

            await Assert.ThrowsAsync<DropboxSignInRequiredException>(() => new DropboxStore(NewClient(auth)).ListGameIdsAsync(None));
        }

        [Fact]
        public async Task SigningOut_EndsTheAccessAtDropbox_AndForgetsTheToken()
        {
            var tokenPath = Path.Combine(temp.Root, "token.bin");
            var auth = NewAuth(tokenPath);
            await NewClient(auth).GetAccountAsync(None);

            Assert.Null(await auth.SignOutAsync(None));

            Assert.Equal(1, fake.Revokes);
            Assert.False(File.Exists(tokenPath));
            await Assert.ThrowsAsync<DropboxSignInRequiredException>(() => NewClient(auth).GetAccountAsync(None));

            // The revoked token no longer works anywhere, as if another PC had it.
            var other = NewAuth(Path.Combine(temp.Root, "other.bin"));
            await Assert.ThrowsAsync<DropboxSignInRequiredException>(() => NewClient(other).GetAccountAsync(None));
        }

        [Fact]
        public async Task ThrottlingIsWaitedOut_ButOnlyBriefly()
        {
            var store = NewStore("PC-A");
            await store.ListGameIdsAsync(None);

            fake.FailNext = 2;
            Assert.Empty(await store.ListGameIdsAsync(None));

            fake.FailNext = 10;
            var error = await Assert.ThrowsAsync<DropboxApiException>(() => store.ListGameIdsAsync(None));
            Assert.Equal(429, error.StatusCode);
        }

        [Fact]
        public async Task DeletedSnapshots_AreGone()
        {
            var store = NewStore("PC-A");
            await store.UploadSnapshotAsync(Game, "r000001_20261129-100000Z_PC-A.zip", new MemoryStream(new byte[10]), None);
            await store.UploadSnapshotAsync(Game, "r000002_20261129-100000Z_PC-A.zip", new MemoryStream(new byte[10]), None);

            await store.DeleteSnapshotAsync(Game, "r000001_20261129-100000Z_PC-A.zip", None);

            Assert.Equal(new[] { "r000002_20261129-100000Z_PC-A.zip" }, fake.Names($"/PlayniteSaveSync/{Game}/snapshots"));
        }

        [Fact]
        public async Task TwoPcs_SyncThroughDropbox()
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

        private DropboxStore NewStore(string pc, string rootFolder = DropboxStore.DefaultRootFolderName)
        {
            return new DropboxStore(NewClient(NewAuth(Path.Combine(temp.Root, pc + "-token.bin"))), rootFolder);
        }

        private DropboxClient NewClient(DropboxAuth auth) => new DropboxClient(auth, new HttpClient(fake), null, FakeDropbox.ApiUrl, FakeDropbox.ContentUrl);

        /// <summary>An auth that holds the fake's refresh token, as if it had signed in.</summary>
        private DropboxAuth NewAuth(string tokenPath)
        {
            var auth = new DropboxAuth(DropboxAuth.DefaultAppKey, tokenPath, new HttpClient(fake), FakeDropbox.ApiBase);
            auth.SaveRefreshToken(FakeDropbox.RefreshToken);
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
