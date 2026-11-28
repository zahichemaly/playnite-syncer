using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace SaveSync.GoogleDrive.Tests
{
    /// <summary>Drive client behavior against a fake HTTP handler: retries, token refresh, resumable uploads, verification.</summary>
    public class DriveClientTests
    {
        private const string UserJson = "{\"user\":{\"displayName\":\"Test\",\"emailAddress\":\"test@example.com\"}}";

        private readonly List<TimeSpan> delays = new List<TimeSpan>();
        private readonly FakeTokenSource tokens = new FakeTokenSource();
        private bool networkAvailable = true;

        [Fact]
        public async Task ServerErrors_AreRetriedWithGrowingDelays()
        {
            var handler = Sequence(Http.Error(503), Http.Error(500), Http.Json(200, UserJson));

            var user = await Client(handler).GetUserAsync(CancellationToken.None);

            Assert.Equal("Test", user.DisplayName);
            Assert.Equal(3, handler.Requests.Count);
            Assert.Equal(2, delays.Count);
            Assert.True(delays[1] > delays[0]);
        }

        [Fact]
        public async Task RateLimit403_IsRetried()
        {
            var handler = Sequence(Http.Error(403, "userRateLimitExceeded"), Http.Json(200, UserJson));

            await Client(handler).GetUserAsync(CancellationToken.None);

            Assert.Equal(2, handler.Requests.Count);
        }

        [Fact]
        public async Task Other403_FailsImmediately()
        {
            var handler = Sequence(Http.Error(403, "insufficientFilePermissions"));

            var error = await Assert.ThrowsAsync<DriveApiException>(() => Client(handler).GetUserAsync(CancellationToken.None));

            Assert.Equal(403, error.StatusCode);
            Assert.Equal("insufficientFilePermissions", error.Reason);
            Assert.Single(handler.Requests);
        }

        [Fact]
        public async Task RetryAfter_IsHonored()
        {
            var limited = Http.Error(429);
            limited.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(7));
            var handler = Sequence(limited, Http.Json(200, UserJson));

            await Client(handler).GetUserAsync(CancellationToken.None);

            Assert.Equal(new[] { TimeSpan.FromSeconds(7) }, delays);
        }

        [Fact]
        public async Task NetworkFailures_AreRetried()
        {
            var calls = 0;
            var handler = new FakeHttpHandler(_ =>
            {
                if (calls++ == 0)
                {
                    throw new HttpRequestException("No such host (simulated).");
                }

                return Http.Json(200, UserJson);
            });

            await Client(handler).GetUserAsync(CancellationToken.None);

            Assert.Equal(2, handler.Requests.Count);
        }

        [Fact]
        public async Task NoAnswerAtAll_GivesUpAfterOneQuickRetry()
        {
            var handler = new FakeHttpHandler(_ => throw new HttpRequestException("The remote name could not be resolved (simulated)."));

            var error = await Assert.ThrowsAsync<DriveApiException>(() => Client(handler).GetUserAsync(CancellationToken.None));

            // Offline: two attempts one second apart, not the minute-long backoff used for rate limits.
            Assert.Equal(0, error.StatusCode);
            Assert.Equal(2, handler.Requests.Count);
            Assert.Equal(new[] { TimeSpan.FromSeconds(1) }, delays);
        }

        [Fact]
        public async Task NoNetworkConnection_GivesUpImmediately()
        {
            networkAvailable = false;
            var handler = new FakeHttpHandler(_ => throw new HttpRequestException("Network unreachable (simulated)."));

            await Assert.ThrowsAsync<DriveApiException>(() => Client(handler).GetUserAsync(CancellationToken.None));

            Assert.Single(handler.Requests);
            Assert.Empty(delays);
        }

        [Fact]
        public async Task GivesUp_AfterMaxRetries()
        {
            var handler = new FakeHttpHandler(_ => Http.Error(500));

            var error = await Assert.ThrowsAsync<DriveApiException>(() => Client(handler, maxRetries: 3).GetUserAsync(CancellationToken.None));

            Assert.Equal(500, error.StatusCode);
            Assert.Equal(4, handler.Requests.Count);
        }

        [Fact]
        public async Task Unauthorized_RefreshesTheTokenOnce()
        {
            var handler = Sequence(Http.Error(401), Http.Json(200, UserJson));

            await Client(handler).GetUserAsync(CancellationToken.None);

            Assert.Equal(1, tokens.Invalidations);
            Assert.Equal(new[] { "token-0", "token-1" }, handler.Requests.Select(r => r.Token));
            Assert.Empty(delays);
        }

        [Fact]
        public async Task Unauthorized_Twice_Fails()
        {
            var handler = new FakeHttpHandler(_ => Http.Error(401));

            var error = await Assert.ThrowsAsync<DriveApiException>(() => Client(handler).GetUserAsync(CancellationToken.None));

            Assert.Equal(401, error.StatusCode);
            Assert.Equal(2, handler.Requests.Count);
        }

        [Fact]
        public async Task NotFound_IsNotRetried_ButDeletingAMissingFileIsFine()
        {
            var handler = new FakeHttpHandler(_ => Http.Error(404));
            var client = Client(handler);

            await Assert.ThrowsAsync<DriveApiException>(() => client.GetAsync("gone", CancellationToken.None));
            await client.DeleteAsync("gone", CancellationToken.None);

            Assert.Equal(2, handler.Requests.Count);
        }

        [Fact]
        public async Task SmallUpload_IsOneMultipartRequest_AndVerified()
        {
            var server = new FakeUploadServer();
            var handler = new FakeHttpHandler(server.Handle);
            var content = Encoding.ASCII.GetBytes("small save file");

            var file = await Client(handler).CreateFileAsync("folder", "a.zip", new MemoryStream(content), "application/zip", null, CancellationToken.None);

            Assert.Equal("file-1", file.Id);
            Assert.Single(handler.Requests);
            Assert.Contains("\"parents\":[\"folder\"]", Encoding.UTF8.GetString(handler.Requests[0].Body));
            Assert.Equal(content, server.Received);
        }

        [Fact]
        public async Task LargeUpload_IsSentInChunks()
        {
            var server = new FakeUploadServer();
            var handler = new FakeHttpHandler(server.Handle);
            var content = RandomBytes(1024 * 1024 + 1000);

            await Chunked(Client(handler)).CreateFileAsync("folder", "big.zip", new MemoryStream(content), "application/zip", null, CancellationToken.None);

            Assert.Equal(content, server.Received);
            Assert.Equal(
                new[] { "bytes 0-262143/1049576", "bytes 262144-524287/1049576", "bytes 524288-786431/1049576", "bytes 786432-1048575/1049576", "bytes 1048576-1049575/1049576" },
                handler.Requests.Skip(1).Select(r => r.ContentRange));
        }

        [Fact]
        public async Task LargeUpload_ResumesWhereGoogleSaysAfterADroppedConnection()
        {
            var server = new FakeUploadServer();
            var putCount = 0;
            var handler = new FakeHttpHandler(request =>
            {
                var response = server.Handle(request);
                if (request.Method == "PUT" && ++putCount == 3)
                {
                    // Google stored the third chunk, but the answer never arrived.
                    throw new HttpRequestException("Connection reset (simulated).");
                }

                return response;
            });
            var content = RandomBytes(1024 * 1024 + 1000);

            await Chunked(Client(handler)).CreateFileAsync("folder", "big.zip", new MemoryStream(content), "application/zip", null, CancellationToken.None);

            Assert.Equal(content, server.Received);
            Assert.Equal(
                new[]
                {
                    "bytes 0-262143/1049576", "bytes 262144-524287/1049576", "bytes 524288-786431/1049576",
                    "bytes */1049576", // "How much do you have?" → Range: bytes=0-786431
                    "bytes 786432-1048575/1049576", "bytes 1048576-1049575/1049576",
                },
                handler.Requests.Skip(1).Select(r => r.ContentRange));
        }

        [Fact]
        public async Task LargeUpload_ResendsAChunkGoogleRejected()
        {
            var server = new FakeUploadServer();
            var putCount = 0;
            var handler = new FakeHttpHandler(request =>
            {
                if (request.Method == "PUT" && ++putCount == 2)
                {
                    return Http.Error(503);
                }

                return server.Handle(request);
            });
            var content = RandomBytes(600 * 1024);

            await Chunked(Client(handler)).CreateFileAsync("folder", "big.zip", new MemoryStream(content), "application/zip", null, CancellationToken.None);

            Assert.Equal(content, server.Received);
            Assert.Equal(
                new[] { "bytes 0-262143/614400", "bytes 262144-524287/614400", "bytes */614400", "bytes 262144-524287/614400", "bytes 524288-614399/614400" },
                handler.Requests.Skip(1).Select(r => r.ContentRange));
        }

        [Fact]
        public async Task Upload_ThatDriveStoredDifferently_Fails()
        {
            var server = new FakeUploadServer { ReportWrongChecksum = true };
            var handler = new FakeHttpHandler(server.Handle);

            var error = await Assert.ThrowsAsync<DriveApiException>(() =>
                Client(handler).CreateFileAsync("folder", "a.zip", new MemoryStream(Encoding.ASCII.GetBytes("abc")), "application/zip", null, CancellationToken.None));

            Assert.Contains("checksum", error.Message);
        }

        [Fact]
        public async Task InterruptedDownload_StartsOverCleanly()
        {
            var content = RandomBytes(200 * 1024);
            var calls = 0;
            var handler = new FakeHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(calls++ == 0 ? new FailingStream(content, 50 * 1024) : new MemoryStream(content)),
            });
            var destination = new MemoryStream();

            await Client(handler).DownloadAsync("file", destination, CancellationToken.None);

            Assert.Equal(content, destination.ToArray());
            Assert.Equal(2, handler.Requests.Count);
        }

        private DriveClient Client(FakeHttpHandler handler, int maxRetries = 5)
        {
            return new DriveClient(tokens, new HttpClient(handler), new DriveRetryPolicy
            {
                MaxRetries = maxRetries,
                IsNetworkAvailable = () => networkAvailable,
                Delay = (delay, _) =>
                {
                    delays.Add(delay);
                    return Task.FromResult(0);
                },
            });
        }

        private static DriveClient Chunked(DriveClient client)
        {
            client.ResumableThreshold = 512 * 1024;
            client.ChunkSize = 256 * 1024;
            return client;
        }

        private static FakeHttpHandler Sequence(params HttpResponseMessage[] responses)
        {
            var queue = new Queue<HttpResponseMessage>(responses);
            return new FakeHttpHandler(_ => queue.Dequeue());
        }

        private static byte[] RandomBytes(int count)
        {
            var bytes = new byte[count];
            new Random(42).NextBytes(bytes);
            return bytes;
        }
    }
}
