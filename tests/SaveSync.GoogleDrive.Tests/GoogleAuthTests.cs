using System;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace SaveSync.GoogleDrive.Tests
{
    /// <summary>Refreshing the access token from the stored refresh token, and what happens when that's no longer possible.</summary>
    public class GoogleAuthTests : IDisposable
    {
        private readonly string directory = Path.Combine(Path.GetTempPath(), "SaveSyncAuthTests-" + Guid.NewGuid().ToString("N"));

        private string TokenPath => Path.Combine(directory, "google-token.bin");

        public void Dispose()
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }

        [Fact]
        public async Task NoStoredToken_RequiresSignIn_WithoutCallingGoogle()
        {
            var handler = new FakeHttpHandler(_ => throw new InvalidOperationException("No request expected."));

            await Assert.ThrowsAsync<GoogleSignInRequiredException>(() => Auth(handler).GetAccessTokenAsync(CancellationToken.None));

            Assert.Empty(handler.Requests);
        }

        [Fact]
        public async Task ExpiredOrRevokedToken_IsDeleted_AndRequiresSignIn()
        {
            var handler = new FakeHttpHandler(_ => Http.Json(400, "{\"error\":\"invalid_grant\",\"error_description\":\"Token has been expired or revoked.\"}"));
            var auth = Auth(handler);
            auth.SaveRefreshToken("refresh-1");

            var error = await Assert.ThrowsAsync<GoogleSignInRequiredException>(() => auth.GetAccessTokenAsync(CancellationToken.None));

            Assert.Contains("invalid_grant", error.Message);
            Assert.False(File.Exists(TokenPath));
            Assert.False(auth.HasStoredToken);
        }

        [Fact]
        public async Task OtherTokenErrors_KeepTheStoredToken()
        {
            var handler = new FakeHttpHandler(_ => Http.Json(500, "{\"error\":\"internal_failure\",\"error_description\":\"simulated\"}"));
            var auth = Auth(handler);
            auth.SaveRefreshToken("refresh-1");

            var error = await Assert.ThrowsAsync<GoogleAuthException>(() => auth.GetAccessTokenAsync(CancellationToken.None));

            Assert.IsNotType<GoogleSignInRequiredException>(error);
            Assert.True(File.Exists(TokenPath));
        }

        [Fact]
        public async Task StoredToken_IsRefreshed_AndTheAccessTokenReused()
        {
            var handler = new FakeHttpHandler(_ => Http.Json(200, "{\"access_token\":\"access-1\",\"expires_in\":3600}"));
            var auth = Auth(handler);
            auth.SaveRefreshToken("refresh-1");

            Assert.Equal("access-1", await auth.GetAccessTokenAsync(CancellationToken.None));
            Assert.Equal("access-1", await auth.GetAccessTokenAsync(CancellationToken.None));

            Assert.Single(handler.Requests);
            Assert.Contains("refresh_token=refresh-1", System.Text.Encoding.UTF8.GetString(handler.Requests[0].Body));
        }

        private GoogleAuth Auth(HttpMessageHandler handler)
        {
            return new GoogleAuth("client-id", "client-secret", TokenPath, new HttpClient(handler));
        }
    }
}
