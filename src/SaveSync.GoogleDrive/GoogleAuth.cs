using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace SaveSync.GoogleDrive
{
    public class GoogleAuthException : Exception
    {
        public GoogleAuthException(string message) : base(message) { }
    }

    /// <summary>
    /// There's no usable Google sign-in on this PC: never signed in, signed out, access removed in the Google
    /// account, or expired (unused for 6 months). Signing in again fixes it, so callers can offer exactly that.
    /// </summary>
    public class GoogleSignInRequiredException : GoogleAuthException
    {
        public GoogleSignInRequiredException(string message) : base(message) { }
    }

    /// <summary>Supplies bearer tokens to <see cref="DriveClient"/>. Implemented by <see cref="GoogleAuth"/>; tests use a fake.</summary>
    public interface IAccessTokenSource
    {
        Task<string> GetAccessTokenAsync(CancellationToken cancel);

        /// <summary>Called after a 401: the next <see cref="GetAccessTokenAsync"/> must fetch a fresh token.</summary>
        void InvalidateAccessToken();
    }

    /// <summary>
    /// Google OAuth for an installed app: system browser, loopback redirect on 127.0.0.1, PKCE.
    /// The refresh token is stored encrypted with DPAPI for the current Windows user.
    /// </summary>
    public sealed class GoogleAuth : IAccessTokenSource
    {
        public const string DriveFileScope = "https://www.googleapis.com/auth/drive.file";

        private const string AuthorizeUrl = "https://accounts.google.com/o/oauth2/v2/auth";
        private const string TokenUrl = "https://oauth2.googleapis.com/token";
        private const string RevokeUrl = "https://oauth2.googleapis.com/revoke";

        private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("PlayniteSaveSync.GoogleRefreshToken.v1");
        private static readonly TimeSpan SignInTimeout = TimeSpan.FromMinutes(5);

        private readonly string clientId;
        private readonly string clientSecret;
        private readonly string tokenPath;
        private readonly HttpClient http;
        private readonly SemaphoreSlim refreshLock = new SemaphoreSlim(1, 1);

        private string accessToken;
        private DateTime accessTokenExpiresUtc;

        public GoogleAuth(string clientId, string clientSecret, string tokenPath, HttpClient http)
        {
            if (string.IsNullOrWhiteSpace(clientId) || string.IsNullOrWhiteSpace(clientSecret))
            {
                throw new GoogleAuthException("The Google OAuth client ID or secret is empty.");
            }

            this.clientId = clientId.Trim();
            this.clientSecret = clientSecret.Trim();
            this.tokenPath = tokenPath;
            this.http = http;
        }

        public bool HasStoredToken => File.Exists(tokenPath);

        /// <summary>Space-separated scopes from the most recent token response.</summary>
        public string GrantedScopes { get; private set; }

        public async Task SignInAsync(CancellationToken cancel)
        {
            var verifier = RandomUrlSafe(32);
            var challenge = Base64Url(Sha256(Encoding.ASCII.GetBytes(verifier)));
            var state = RandomUrlSafe(16);

            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            try
            {
                var port = ((IPEndPoint)listener.LocalEndpoint).Port;
                var redirectUri = $"http://127.0.0.1:{port}/";

                var url = AuthorizeUrl + "?" + FormatQuery(new Dictionary<string, string>
                {
                    ["client_id"] = clientId,
                    ["redirect_uri"] = redirectUri,
                    ["response_type"] = "code",
                    ["scope"] = DriveFileScope,
                    ["code_challenge"] = challenge,
                    ["code_challenge_method"] = "S256",
                    ["state"] = state,
                    ["access_type"] = "offline",
                    ["prompt"] = "consent",
                });

                Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });

                Dictionary<string, string> redirect;
                using (var timeout = new CancellationTokenSource(SignInTimeout))
                using (var linked = CancellationTokenSource.CreateLinkedTokenSource(cancel, timeout.Token))
                {
                    try
                    {
                        redirect = await WaitForRedirectAsync(listener, linked.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (timeout.IsCancellationRequested && !cancel.IsCancellationRequested)
                    {
                        throw new TimeoutException("No answer from the browser within 5 minutes.");
                    }
                }

                if (redirect.TryGetValue("error", out var error))
                {
                    throw new GoogleAuthException("Google sign-in didn't complete: " + error);
                }

                if (!redirect.TryGetValue("state", out var returnedState) || returnedState != state)
                {
                    throw new GoogleAuthException("Google sign-in returned an unexpected state value. Try again.");
                }

                if (!redirect.TryGetValue("code", out var code))
                {
                    throw new GoogleAuthException("Google sign-in didn't return an authorization code.");
                }

                var token = await PostTokenAsync(new Dictionary<string, string>
                {
                    ["code"] = code,
                    ["client_id"] = clientId,
                    ["client_secret"] = clientSecret,
                    ["redirect_uri"] = redirectUri,
                    ["grant_type"] = "authorization_code",
                    ["code_verifier"] = verifier,
                }, cancel).ConfigureAwait(false);

                if (string.IsNullOrEmpty(token.RefreshToken))
                {
                    throw new GoogleAuthException("Google didn't return a refresh token.");
                }

                if (!HasScope(token.Scope, DriveFileScope))
                {
                    throw new GoogleAuthException(
                        "Google Drive access wasn't granted. Sign in again and leave the Google Drive permission ticked.");
                }

                SaveRefreshToken(token.RefreshToken);
                SetAccessToken(token);
            }
            finally
            {
                listener.Stop();
            }
        }

        public async Task<string> GetAccessTokenAsync(CancellationToken cancel)
        {
            await refreshLock.WaitAsync(cancel).ConfigureAwait(false);
            try
            {
                if (accessToken != null && DateTime.UtcNow < accessTokenExpiresUtc)
                {
                    return accessToken;
                }

                var refreshToken = LoadRefreshToken();
                if (refreshToken == null)
                {
                    throw new GoogleSignInRequiredException("Syncer isn't signed in to Google.");
                }

                TokenResponse token;
                try
                {
                    token = await PostTokenAsync(new Dictionary<string, string>
                    {
                        ["client_id"] = clientId,
                        ["client_secret"] = clientSecret,
                        ["refresh_token"] = refreshToken,
                        ["grant_type"] = "refresh_token",
                    }, cancel).ConfigureAwait(false);
                }
                catch (GoogleAuthException e) when (e.Message.StartsWith("invalid_grant", StringComparison.Ordinal))
                {
                    // Revoked, expired (7-day limit while the Cloud project is in "Testing"), or unused for 6 months.
                    DeleteRefreshToken();
                    throw new GoogleSignInRequiredException("Syncer's Google sign-in expired or was removed. (" + e.Message + ")");
                }

                SetAccessToken(token);
                return accessToken;
            }
            finally
            {
                refreshLock.Release();
            }
        }

        /// <summary>Forces the next call to <see cref="GetAccessTokenAsync"/> to refresh.</summary>
        public void InvalidateAccessToken()
        {
            accessToken = null;
        }

        /// <summary>Revokes the grant at Google (best effort) and deletes the stored token.</summary>
        public async Task<string> SignOutAsync(CancellationToken cancel)
        {
            var refreshToken = LoadRefreshToken();
            string revokeResult = "No stored token.";
            if (refreshToken != null)
            {
                try
                {
                    using (var content = new FormUrlEncodedContent(new Dictionary<string, string> { ["token"] = refreshToken }))
                    using (var response = await http.PostAsync(RevokeUrl, content, cancel).ConfigureAwait(false))
                    {
                        revokeResult = response.IsSuccessStatusCode
                            ? "Access revoked at Google."
                            : $"Google answered {(int)response.StatusCode} to the revoke request.";
                    }
                }
                catch (HttpRequestException e)
                {
                    revokeResult = "Couldn't reach Google to revoke access: " + e.Message;
                }
            }

            DeleteRefreshToken();
            accessToken = null;
            return revokeResult;
        }

        private void SetAccessToken(TokenResponse token)
        {
            accessToken = token.AccessToken;
            // Refresh a minute early so a token never expires mid-request.
            accessTokenExpiresUtc = DateTime.UtcNow.AddSeconds(Math.Max(0, token.ExpiresIn - 60));
            if (!string.IsNullOrEmpty(token.Scope))
            {
                GrantedScopes = token.Scope;
            }
        }

        private async Task<TokenResponse> PostTokenAsync(Dictionary<string, string> form, CancellationToken cancel)
        {
            using (var content = new FormUrlEncodedContent(form))
            using (var response = await http.PostAsync(TokenUrl, content, cancel).ConfigureAwait(false))
            {
                var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                TokenResponse token = null;
                try
                {
                    token = JsonConvert.DeserializeObject<TokenResponse>(body);
                }
                catch (JsonException)
                {
                    // Reported below with the status code.
                }

                if (!response.IsSuccessStatusCode || token == null || string.IsNullOrEmpty(token.AccessToken))
                {
                    if (token?.Error != null)
                    {
                        throw new GoogleAuthException(token.Error + ": " + token.ErrorDescription);
                    }

                    throw new GoogleAuthException($"Google token endpoint answered {(int)response.StatusCode}: {Truncate(body, 300)}");
                }

                return token;
            }
        }

        private static async Task<Dictionary<string, string>> WaitForRedirectAsync(TcpListener listener, CancellationToken cancel)
        {
            using (cancel.Register(() => listener.Stop()))
            {
                while (true)
                {
                    cancel.ThrowIfCancellationRequested();

                    TcpClient client;
                    try
                    {
                        client = await listener.AcceptTcpClientAsync().ConfigureAwait(false);
                    }
                    catch (Exception) when (cancel.IsCancellationRequested)
                    {
                        throw new OperationCanceledException(cancel);
                    }

                    using (client)
                    {
                        var stream = client.GetStream();

                        // Browsers open speculative connections that never send a request. Don't wait on them forever.
                        var readLine = ReadRequestLineAsync(stream);
                        var finished = await Task.WhenAny(readLine, Task.Delay(TimeSpan.FromSeconds(5), cancel)).ConfigureAwait(false);
                        if (finished != readLine || readLine.Status != TaskStatus.RanToCompletion)
                        {
                            continue;
                        }

                        // Request line looks like: GET /?state=...&code=...&scope=... HTTP/1.1
                        var parts = (readLine.Result ?? string.Empty).Split(' ');
                        var target = parts.Length >= 2 ? parts[1] : string.Empty;
                        var query = target.StartsWith("/?", StringComparison.Ordinal)
                            ? ParseQuery(target.Substring(2))
                            : new Dictionary<string, string>();

                        if (!query.ContainsKey("code") && !query.ContainsKey("error"))
                        {
                            await WriteResponseAsync(stream, "404 Not Found", "Not found.").ConfigureAwait(false);
                            continue;
                        }

                        await WriteResponseAsync(
                            stream,
                            "200 OK",
                            query.ContainsKey("code")
                                ? "Signed in. You can close this tab and go back to Playnite."
                                : "Sign-in didn't complete. You can close this tab and go back to Playnite.").ConfigureAwait(false);
                        return query;
                    }
                }
            }
        }

        private static async Task<string> ReadRequestLineAsync(NetworkStream stream)
        {
            var reader = new StreamReader(stream, Encoding.ASCII, false, 4096, leaveOpen: true);
            return await reader.ReadLineAsync().ConfigureAwait(false);
        }

        private static async Task WriteResponseAsync(NetworkStream stream, string status, string message)
        {
            var html = "<!doctype html><html><head><meta charset=\"utf-8\"><title>Syncer</title></head>" +
                       "<body style=\"font-family:sans-serif;margin:3em\"><p>" + WebUtility.HtmlEncode(message) + "</p></body></html>";
            var body = Encoding.UTF8.GetBytes(html);
            var header = Encoding.ASCII.GetBytes(
                $"HTTP/1.1 {status}\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
            await stream.WriteAsync(header, 0, header.Length).ConfigureAwait(false);
            await stream.WriteAsync(body, 0, body.Length).ConfigureAwait(false);
            await stream.FlushAsync().ConfigureAwait(false);
        }

        /// <summary>Stores the refresh token, encrypted for the current Windows user. Internal for tests.</summary>
        internal void SaveRefreshToken(string refreshToken)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(tokenPath));
            var protectedBytes = ProtectedData.Protect(Encoding.UTF8.GetBytes(refreshToken), Entropy, DataProtectionScope.CurrentUser);
            File.WriteAllBytes(tokenPath, protectedBytes);
        }

        private string LoadRefreshToken()
        {
            if (!File.Exists(tokenPath))
            {
                return null;
            }

            try
            {
                var bytes = ProtectedData.Unprotect(File.ReadAllBytes(tokenPath), Entropy, DataProtectionScope.CurrentUser);
                return Encoding.UTF8.GetString(bytes);
            }
            catch (CryptographicException)
            {
                // Written by another Windows user or machine; treat as signed out.
                return null;
            }
        }

        private void DeleteRefreshToken()
        {
            if (File.Exists(tokenPath))
            {
                File.Delete(tokenPath);
            }
        }

        private static bool HasScope(string scopes, string scope)
        {
            return (scopes ?? string.Empty).Split(' ').Contains(scope);
        }

        private static string FormatQuery(Dictionary<string, string> values)
        {
            return string.Join("&", values.Select(kv => Uri.EscapeDataString(kv.Key) + "=" + Uri.EscapeDataString(kv.Value)));
        }

        private static Dictionary<string, string> ParseQuery(string query)
        {
            var result = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var pair in query.Split(new[] { '&' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var index = pair.IndexOf('=');
                var key = index < 0 ? pair : pair.Substring(0, index);
                var value = index < 0 ? string.Empty : pair.Substring(index + 1);
                result[Unescape(key)] = Unescape(value);
            }

            return result;
        }

        private static string Unescape(string value)
        {
            return Uri.UnescapeDataString(value.Replace('+', ' '));
        }

        private static string RandomUrlSafe(int byteCount)
        {
            var bytes = new byte[byteCount];
            using (var rng = RandomNumberGenerator.Create())
            {
                rng.GetBytes(bytes);
            }

            return Base64Url(bytes);
        }

        private static byte[] Sha256(byte[] data)
        {
            using (var sha = SHA256.Create())
            {
                return sha.ComputeHash(data);
            }
        }

        private static string Base64Url(byte[] data)
        {
            return Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        }

        private static string Truncate(string value, int max)
        {
            return value == null || value.Length <= max ? value : value.Substring(0, max) + "…";
        }

        private sealed class TokenResponse
        {
            [JsonProperty("access_token")] public string AccessToken { get; set; }
            [JsonProperty("expires_in")] public int ExpiresIn { get; set; }
            [JsonProperty("refresh_token")] public string RefreshToken { get; set; }
            [JsonProperty("scope")] public string Scope { get; set; }
            [JsonProperty("token_type")] public string TokenType { get; set; }
            [JsonProperty("error")] public string Error { get; set; }
            [JsonProperty("error_description")] public string ErrorDescription { get; set; }
        }
    }
}
