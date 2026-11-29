using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace SaveSync.Dropbox
{
    /// <summary>Syncer needs a Dropbox sign-in: there's none on this PC, or Dropbox no longer accepts it.</summary>
    public class DropboxSignInRequiredException : Exception
    {
        public DropboxSignInRequiredException(string message, Exception inner = null) : base(message, inner) { }
    }

    /// <summary>
    /// The Dropbox sign-in: authorization code with PKCE in the browser, answered on one of the loopback ports
    /// registered for the app (Dropbox matches the port exactly), for a public client: the app key only, no secret.
    /// Only the refresh token is stored, encrypted for the Windows account; Dropbox keeps it the same on refresh.
    /// </summary>
    public sealed class DropboxAuth
    {
        /// <summary>The "Syncer for Playnite" app (App folder access). Not a secret.</summary>
        public const string DefaultAppKey = "fl5m81jwipovk5u";

        public const string DefaultApiBase = "https://api.dropboxapi.com";

        public const string DefaultAuthorizeUrl = "https://www.dropbox.com/oauth2/authorize";

        /// <summary>The redirect URIs registered for the app: http://localhost on these ports, tried in order.</summary>
        public static readonly IReadOnlyList<int> RedirectPorts = new[] { 53682, 53683, 53684 };

        private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("Syncer Dropbox token");
        private static readonly TimeSpan SignInTimeout = TimeSpan.FromMinutes(5);

        private readonly string appKey;
        private readonly string tokenPath;
        private readonly HttpClient http;
        private readonly string apiBase;
        private readonly string authorizeUrl;
        private readonly SemaphoreSlim refreshLock = new SemaphoreSlim(1, 1);
        private string accessToken;
        private DateTime accessTokenExpiresUtc;

        public DropboxAuth(string appKey, string tokenPath, HttpClient http, string apiBase = DefaultApiBase, string authorizeUrl = DefaultAuthorizeUrl)
        {
            this.appKey = appKey;
            this.tokenPath = tokenPath;
            this.http = http;
            this.apiBase = apiBase;
            this.authorizeUrl = authorizeUrl;
        }

        public bool HasStoredToken => File.Exists(tokenPath);

        /// <summary>Opens the browser to sign in and waits for the answer (up to 5 minutes).</summary>
        public async Task SignInAsync(CancellationToken cancel)
        {
            var listener = ListenOnRegisteredPort(out var port);
            try
            {
                var verifier = RandomUrlSafe(48);
                string challenge;
                using (var sha = SHA256.Create())
                {
                    challenge = Base64Url(sha.ComputeHash(Encoding.ASCII.GetBytes(verifier)));
                }

                var state = RandomUrlSafe(16);
                var redirectUri = $"http://localhost:{port}";
                var url = authorizeUrl + "?" + FormatQuery(new Dictionary<string, string>
                {
                    ["client_id"] = appKey,
                    ["response_type"] = "code",
                    ["redirect_uri"] = redirectUri,
                    ["code_challenge"] = challenge,
                    ["code_challenge_method"] = "S256",
                    ["token_access_type"] = "offline",
                    ["state"] = state,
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
                    throw new InvalidOperationException(error == "access_denied"
                        ? "The sign-in was cancelled, or Syncer's access wasn't allowed."
                        : "Dropbox sign-in didn't complete: " + (redirect.TryGetValue("error_description", out var d) ? d : error));
                }

                if (!redirect.TryGetValue("state", out var returned) || returned != state || !redirect.TryGetValue("code", out var code))
                {
                    throw new InvalidOperationException("Dropbox sign-in returned an unexpected answer. Try again.");
                }

                var token = await PostTokenAsync(new Dictionary<string, string>
                {
                    ["client_id"] = appKey,
                    ["grant_type"] = "authorization_code",
                    ["code"] = code,
                    ["redirect_uri"] = redirectUri,
                    ["code_verifier"] = verifier,
                }, cancel).ConfigureAwait(false);

                var scopes = (token.Value<string>("scope") ?? string.Empty).Split(' ');
                if (!scopes.Contains("files.content.write", StringComparer.Ordinal))
                {
                    throw new InvalidOperationException("Dropbox access wasn't granted. Sign in again and allow Syncer's access to its folder.");
                }

                var refresh = token.Value<string>("refresh_token");
                if (string.IsNullOrEmpty(refresh))
                {
                    throw new InvalidOperationException("Dropbox didn't return a refresh token.");
                }

                SaveRefreshToken(refresh);
                Accept(token);
            }
            finally
            {
                listener.Stop();
            }
        }

        /// <summary>A valid access token, refreshed when it's about to expire. Throws <see cref="DropboxSignInRequiredException"/>.</summary>
        public async Task<string> GetAccessTokenAsync(CancellationToken cancel)
        {
            var current = accessToken;
            if (current != null && DateTime.UtcNow < accessTokenExpiresUtc)
            {
                return current;
            }

            await refreshLock.WaitAsync(cancel).ConfigureAwait(false);
            try
            {
                if (accessToken != null && DateTime.UtcNow < accessTokenExpiresUtc)
                {
                    return accessToken;
                }

                var refreshToken = LoadRefreshToken() ?? throw new DropboxSignInRequiredException("Syncer isn't signed in to Dropbox.");
                JObject token;
                try
                {
                    token = await PostTokenAsync(new Dictionary<string, string>
                    {
                        ["client_id"] = appKey,
                        ["grant_type"] = "refresh_token",
                        ["refresh_token"] = refreshToken,
                    }, cancel).ConfigureAwait(false);
                }
                catch (TokenRejectedException e) when (e.Error == "invalid_grant" || e.Error == "invalid_client")
                {
                    // Revoked (the app was removed from the account) or the app key changed.
                    DeleteToken();
                    throw new DropboxSignInRequiredException("The Dropbox sign-in expired or was removed. Sign in again.", e);
                }

                Accept(token);
                return accessToken;
            }
            finally
            {
                refreshLock.Release();
            }
        }

        /// <summary>The next call refreshes the access token (after Dropbox answered 401).</summary>
        public void InvalidateAccessToken()
        {
            accessToken = null;
        }

        /// <summary>
        /// Revokes the sign-in at Dropbox (best effort) and deletes it from this PC. Returns a problem for the user if
        /// Dropbox couldn't be told, or null.
        /// </summary>
        public async Task<string> SignOutAsync(CancellationToken cancel)
        {
            try
            {
                if (!HasStoredToken)
                {
                    return null;
                }

                var token = await GetAccessTokenAsync(cancel).ConfigureAwait(false);
                using (var request = new HttpRequestMessage(HttpMethod.Post, apiBase + "/2/auth/token/revoke"))
                {
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                    using (var response = await http.SendAsync(request, cancel).ConfigureAwait(false))
                    {
                        return response.IsSuccessStatusCode || response.StatusCode == HttpStatusCode.Unauthorized
                            ? null
                            : $"Dropbox answered {(int)response.StatusCode} when asked to end Syncer's access; remove it at dropbox.com/account/connected_apps.";
                    }
                }
            }
            catch (DropboxSignInRequiredException)
            {
                return null;
            }
            catch (Exception e) when (!(e is OperationCanceledException))
            {
                return "Dropbox couldn't be reached to end Syncer's access there; remove it at dropbox.com/account/connected_apps. (" + e.Message + ")";
            }
            finally
            {
                DeleteToken();
            }
        }

        internal void SaveRefreshToken(string token)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(tokenPath));
            var temp = tokenPath + ".tmp";
            File.WriteAllBytes(temp, ProtectedData.Protect(Encoding.UTF8.GetBytes(token), Entropy, DataProtectionScope.CurrentUser));
            if (File.Exists(tokenPath))
            {
                File.Replace(temp, tokenPath, null);
            }
            else
            {
                File.Move(temp, tokenPath);
            }
        }

        private void Accept(JObject token)
        {
            accessToken = token.Value<string>("access_token");
            // Refresh a minute early so a token never expires mid-request.
            accessTokenExpiresUtc = DateTime.UtcNow.AddSeconds(Math.Max(0, (token.Value<int?>("expires_in") ?? 14400) - 60));
        }

        private async Task<JObject> PostTokenAsync(Dictionary<string, string> form, CancellationToken cancel)
        {
            using (var content = new FormUrlEncodedContent(form))
            using (var response = await http.PostAsync(apiBase + "/oauth2/token", content, cancel).ConfigureAwait(false))
            {
                var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                JObject json;
                try
                {
                    json = JObject.Parse(body);
                }
                catch (Newtonsoft.Json.JsonException)
                {
                    throw new HttpRequestException($"Dropbox's sign-in service answered {(int)response.StatusCode}.");
                }

                if (!response.IsSuccessStatusCode)
                {
                    throw new TokenRejectedException(json.Value<string>("error"), json.Value<string>("error_description"));
                }

                return json;
            }
        }

        private string LoadRefreshToken()
        {
            try
            {
                return File.Exists(tokenPath)
                    ? Encoding.UTF8.GetString(ProtectedData.Unprotect(File.ReadAllBytes(tokenPath), Entropy, DataProtectionScope.CurrentUser))
                    : null;
            }
            catch (CryptographicException)
            {
                // Written by another Windows account, or damaged: treat as signed out.
                return null;
            }
        }

        private void DeleteToken()
        {
            accessToken = null;
            try
            {
                File.Delete(tokenPath);
            }
            catch (IOException)
            {
                // Best effort.
            }
        }

        private static TcpListener ListenOnRegisteredPort(out int port)
        {
            foreach (var candidate in RedirectPorts)
            {
                var listener = new TcpListener(IPAddress.Loopback, candidate);
                try
                {
                    listener.Start();
                    port = candidate;
                    return listener;
                }
                catch (SocketException)
                {
                    // In use by another program: try the next registered one.
                }
            }

            throw new InvalidOperationException(
                $"Ports {string.Join(", ", RedirectPorts)} are all in use by other programs, and Dropbox's sign-in needs one of them. Close the program using them, or try again later.");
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
                        // Browsers open speculative connections that never send a request: don't wait on them.
                        var readLine = new StreamReader(stream, Encoding.ASCII, false, 4096, true).ReadLineAsync();
                        if (await Task.WhenAny(readLine, Task.Delay(TimeSpan.FromSeconds(5), cancel)).ConfigureAwait(false) != readLine
                            || readLine.Status != TaskStatus.RanToCompletion)
                        {
                            continue;
                        }

                        var parts = (readLine.Result ?? string.Empty).Split(' ');
                        var target = parts.Length > 1 ? parts[1] : string.Empty;
                        var query = target.StartsWith("/?", StringComparison.Ordinal) ? ParseQuery(target.Substring(2)) : new Dictionary<string, string>();
                        var done = query.ContainsKey("code") || query.ContainsKey("error");
                        await WriteResponseAsync(stream, done ? "200 OK" : "404 Not Found",
                            !done ? "Not found."
                            : query.ContainsKey("code") ? "Signed in. You can close this tab and go back to Playnite."
                            : "Sign-in didn't complete. You can close this tab and go back to Playnite.").ConfigureAwait(false);
                        if (done)
                        {
                            return query;
                        }
                    }
                }
            }
        }

        private static async Task WriteResponseAsync(NetworkStream stream, string status, string message)
        {
            var body = Encoding.UTF8.GetBytes("<!doctype html><html><head><meta charset=\"utf-8\"><title>Syncer</title></head>" +
                                              "<body style=\"font-family:sans-serif;margin:3em\"><p>" + WebUtility.HtmlEncode(message) + "</p></body></html>");
            var header = Encoding.ASCII.GetBytes($"HTTP/1.1 {status}\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
            await stream.WriteAsync(header, 0, header.Length).ConfigureAwait(false);
            await stream.WriteAsync(body, 0, body.Length).ConfigureAwait(false);
            await stream.FlushAsync().ConfigureAwait(false);
        }

        private static string RandomUrlSafe(int bytes)
        {
            var data = new byte[bytes];
            using (var rng = RandomNumberGenerator.Create())
            {
                rng.GetBytes(data);
            }

            return Base64Url(data);
        }

        private static string Base64Url(byte[] data) => Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');

        private static string FormatQuery(Dictionary<string, string> values) =>
            string.Join("&", values.Select(p => Uri.EscapeDataString(p.Key) + "=" + Uri.EscapeDataString(p.Value)));

        private static Dictionary<string, string> ParseQuery(string query)
        {
            var result = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var pair in query.Split('&'))
            {
                var parts = pair.Split(new[] { '=' }, 2);
                if (parts.Length == 2)
                {
                    result[Uri.UnescapeDataString(parts[0])] = Uri.UnescapeDataString(parts[1].Replace('+', ' '));
                }
            }

            return result;
        }

        /// <summary>The token endpoint said no (with an OAuth error code).</summary>
        internal sealed class TokenRejectedException : Exception
        {
            public TokenRejectedException(string error, string description)
                : base("Dropbox's sign-in service refused: " + (description ?? error))
            {
                Error = error;
            }

            public string Error { get; }
        }
    }
}
