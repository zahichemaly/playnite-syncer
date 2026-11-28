using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace SaveSync.GoogleDrive.Tests
{
    /// <summary>How many requests the store needs, against a small fake Drive: IDs learned ahead of time aren't searched for again.</summary>
    public class GoogleDriveStoreTests
    {
        private const string Folder = DriveClient.FolderMimeType;

        // PlayniteSaveSync/game-a (twice: two PCs raced to create it; the older one wins), PlayniteSaveSync/game-b.
        private readonly Dictionary<string, object[]> queries = new Dictionary<string, object[]>
        {
            ["name = 'PlayniteSaveSync'"] = new object[] { new { id = "root-folder", name = "PlayniteSaveSync", mimeType = Folder } },
            ["'root-folder' in parents and trashed = false"] = new object[]
            {
                new { id = "game-a-newer", name = "game-a", mimeType = Folder, createdTime = "2026-11-02T00:00:00Z" },
                new { id = "game-a-older", name = "game-a", mimeType = Folder, createdTime = "2026-11-01T00:00:00Z" },
                new { id = "game-b", name = "game-b", mimeType = Folder, createdTime = "2026-11-01T00:00:00Z" },
            },
            ["name = 'game-a'"] = new object[] { new { id = "game-a-older", name = "game-a", mimeType = Folder, createdTime = "2026-11-01T00:00:00Z" } },
            ["name = 'state.json'"] = new object[] { new { id = "state-a", name = "state.json", mimeType = "application/json", modifiedTime = "2026-11-28T10:00:00Z" } },
            ["name = 'sessions'"] = new object[] { new { id = "sessions-a", name = "sessions", mimeType = Folder } },
            ["name = 'snapshots'"] = new object[] { new { id = "snapshots-a", name = "snapshots", mimeType = Folder } },
            ["'sessions-a' in parents and trashed = false"] = new object[0],
        };

        private readonly FakeHttpHandler handler;
        private readonly GoogleDriveStore store;

        public GoogleDriveStoreTests()
        {
            handler = new FakeHttpHandler(Answer);
            store = new GoogleDriveStore(new DriveClient(new FakeTokenSource(), new HttpClient(handler)));
        }

        [Fact]
        public async Task Listing_RemembersTheGameFolders_SoAStateReadDoesNotSearchForTheFolder()
        {
            await store.ListGameIdsAsync(CancellationToken.None);
            handler.Requests.Clear();

            await store.GetStateAsync("game-a", CancellationToken.None);

            Assert.DoesNotContain(Queries(), q => q.Contains("name = 'game-a'"));
            // The older of the two "game-a" folders, as a search would have picked.
            Assert.Contains(Queries(), q => q.Contains("name = 'state.json'") && q.Contains("'game-a-older' in parents"));
        }

        [Fact]
        public async Task AfterPreparing_ALaunchSyncNeedsOneRequestPerRead()
        {
            await store.ListGameIdsAsync(CancellationToken.None);
            await store.PrepareAsync("game-a", CancellationToken.None);
            handler.Requests.Clear();

            await store.GetStateAsync("game-a", CancellationToken.None);
            await store.ListSessionsAsync("game-a", CancellationToken.None);

            Assert.Equal(new[] { "download", "list folder" }, handler.Requests.Select(r => TimingHandler.Describe(new HttpRequestMessage(new HttpMethod(r.Method), r.Uri))));
        }

        [Fact]
        public async Task Listing_StillOnlyReportsTheFoldersDriveHas()
        {
            var ids = await store.ListGameIdsAsync(CancellationToken.None);
            Assert.Equal(new[] { "game-a", "game-b" }, ids);

            // game-b was deleted in Drive since: the next listing must not report it from memory.
            queries["'root-folder' in parents and trashed = false"] = queries["'root-folder' in parents and trashed = false"].Take(2).ToArray();

            Assert.Equal(new[] { "game-a" }, await store.ListGameIdsAsync(CancellationToken.None));
        }

        private IEnumerable<string> Queries()
        {
            return handler.Requests.Select(r => Query(r.Uri)).Where(q => q != null);
        }

        private static string Query(Uri uri)
        {
            var pair = uri.Query.TrimStart('?').Split('&').FirstOrDefault(p => p.StartsWith("q=", StringComparison.Ordinal));
            return pair == null ? null : Uri.UnescapeDataString(pair.Substring(2));
        }

        private HttpResponseMessage Answer(RecordedRequest request)
        {
            if (request.Uri.AbsolutePath.EndsWith("/files/state-a", StringComparison.Ordinal) && request.Uri.Query.Contains("alt=media"))
            {
                return Http.Json(200, "{\"Revision\":3}");
            }

            var q = Query(request.Uri);
            var match = q == null ? null : queries.Keys.FirstOrDefault(key => q.Contains(key));
            if (match == null)
            {
                throw new InvalidOperationException("Unexpected request: " + request.Method + " " + request.Uri);
            }

            return Http.Json(200, new { files = queries[match] });
        }
    }
}
