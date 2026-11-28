using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace SaveSync.GoogleDrive.Tests
{
    /// <summary>The per-request timing log: readable names, the status, and no secrets.</summary>
    public class TimingHandlerTests
    {
        [Theory]
        [InlineData("POST", "https://oauth2.googleapis.com/token", "access token")]
        [InlineData("POST", "https://oauth2.googleapis.com/revoke", "revoke sign-in")]
        [InlineData("GET", "https://www.googleapis.com/drive/v3/about?fields=user", "account info")]
        [InlineData("GET", "https://www.googleapis.com/drive/v3/files?spaces=drive&q=name%20%3D%20%27state.json%27%20and%20%27abc%27%20in%20parents&fields=x", "find 'state.json'")]
        [InlineData("GET", "https://www.googleapis.com/drive/v3/files?spaces=drive&q=%27abc%27%20in%20parents%20and%20trashed%20%3D%20false", "list folder")]
        [InlineData("POST", "https://www.googleapis.com/drive/v3/files?fields=id", "create folder")]
        [InlineData("GET", "https://www.googleapis.com/drive/v3/files/abc?alt=media", "download")]
        [InlineData("GET", "https://www.googleapis.com/drive/v3/files/abc?fields=id", "file info")]
        [InlineData("DELETE", "https://www.googleapis.com/drive/v3/files/abc", "delete")]
        [InlineData("POST", "https://www.googleapis.com/upload/drive/v3/files?uploadType=multipart&fields=id", "create file")]
        [InlineData("PATCH", "https://www.googleapis.com/upload/drive/v3/files/abc?uploadType=media&fields=id", "replace file content")]
        [InlineData("POST", "https://www.googleapis.com/upload/drive/v3/files?uploadType=resumable&fields=id", "start resumable upload")]
        [InlineData("PUT", "https://www.googleapis.com/upload/drive/v3/files?uploadType=resumable&upload_id=xyz", "upload chunk")]
        public void Describe_NamesTheRequest(string method, string url, string expected)
        {
            Assert.Equal(expected, TimingHandler.Describe(new HttpRequestMessage(new HttpMethod(method), url)));
        }

        [Fact]
        public async Task Requests_AreLoggedWithStatusAndTime()
        {
            var lines = new List<string>();
            var client = new HttpClient(new TimingHandler(new FakeHttpHandler(_ => Http.Json(200, "{}")), lines.Add));

            await client.GetAsync("https://www.googleapis.com/drive/v3/files/abc?alt=media", CancellationToken.None);

            Assert.Single(lines);
            Assert.StartsWith("Google: download → 200 in ", lines[0]);
            Assert.DoesNotContain("abc", lines[0]);
        }

        [Fact]
        public async Task AFailingLogger_DoesNotBreakTheRequest()
        {
            var client = new HttpClient(new TimingHandler(new FakeHttpHandler(_ => Http.Json(200, "{}")), _ => throw new InvalidOperationException("log failed")));

            var response = await client.GetAsync("https://www.googleapis.com/drive/v3/about", CancellationToken.None);

            Assert.True(response.IsSuccessStatusCode);
        }
    }
}
