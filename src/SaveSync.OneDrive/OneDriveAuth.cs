using Newtonsoft.Json.Linq;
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

namespace SaveSync.OneDrive
{
    /// <summary>Syncer needs a Microsoft sign-in: there's none on this PC, or Microsoft no longer accepts it.</summary>
    public class OneDriveSignInRequiredException : Exception
    {
        public OneDriveSignInRequiredException(string message, Exception inner = null) : base(message, inner) { }
    }

    /// <summary>
    /// The Microsoft sign-in for OneDrive: authorization code with PKCE in the browser, answered on a loopback port,
    /// for a public client (no secret). Only the refresh token is stored, encrypted for the Windows account; Microsoft
    /// replaces it on every refresh, so each new one is stored again.
    /// </summary>
    public sealed class OneDriveAuth
    {
        /// <summary>Syncer's app registration (personal accounts only). Not a secret.</summary>
        public const string DefaultClientId = "5227d84c-8f75-4f7b-8969-a89fd33ac857";

        /// <summary>The App folder only (Apps/Syncer), staying signed in, and the account's name.</summary>
        public const string Scopes = "Files.ReadWrite.AppFolder offline_access User.Read";

        public const string DefaultAuthority = "https://login.microsoftonline.com/consumers/oauth2/v2.0";

        private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("Syncer OneDrive token");
        private static readonly TimeSpan SignInTimeout = TimeSpan.FromMinutes(5);

        private readonly string clientId;
        private readonly string tokenPath;
        private readonly HttpClient http;
        private readonly string authority;
        private readonly SemaphoreSlim refreshLock = new SemaphoreSlim(1, 1);
        private string accessToken;
        private DateTime accessTokenExpiresUtc;

        public OneDriveAuth(string clientId, string tokenPath, HttpClient http, string authority = DefaultAuthority)
        {
            this.clientId = clientId;
            this.tokenPath = tokenPath;
            this.http = http;
            this.authority = authority;
        }

        public bool HasStoredToken => File.Exists(tokenPath);

        /// <summary>Opens the browser to sign in and waits for the answer (up to 5 minutes).</summary>
        public async Task SignInAsync(CancellationToken cancel)
        {
            var verifier = RandomUrlSafe(32);
            string challenge;
            using (var sha = SHA256.Create())
            {
                challenge = Base64Url(sha.ComputeHash(Encoding.ASCII.GetBytes(verifier)));
            }

            var state = RandomUrlSafe(16);
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            try
            {
                // Microsoft matches "http://localhost" whatever the port, which is picked fresh each time.
                var redirectUri = $"http://localhost:{((IPEndPoint)listener.LocalEndpoint).Port}";
                var url = authority + "/authorize?" + FormatQuery(new Dictionary<string, string>
                {
                    ["client_id"] = clientId,
                    ["response_type"] = "code",
                    ["redirect_uri"] = redirectUri,
                    ["scope"] = Scopes,
                    ["code_challenge"] = challenge,
                    ["code_challenge_method"] = "S256",
                    ["state"] = state,
                    ["prompt"] = "select_account",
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
                    var description = redirect.TryGetValue("error_description", out var d) ? d : error;
                    throw new InvalidOperationException(error == "access_denied"
                        ? "The sign-in was cancelled, or Syncer's access wasn't approved."
                        : "Microsoft sign-in didn't complete: " + description);
                }

                if (!redirect.TryGetValue("state", out var returned) || returned != state || !redirect.TryGetValue("code", out var code))
                {
                    throw new InvalidOperationException("Microsoft sign-in returned an unexpected answer. Try again.");
                }

                var token = await PostTokenAsync(new Dictionary<string, string>
                {
                    ["client_id"] = clientId,
                    ["grant_type"] = "authorization_code",
                    ["code"] = code,
                    ["redirect_uri"] = redirectUri,
                    ["code_verifier"] = verifier,
                    ["scope"] = Scopes,
                }, cancel).ConfigureAwait(false);

                var scopes = (token.Value<string>("scope") ?? string.Empty).Split(' ');
                if (!scopes.Contains("Files.ReadWrite.AppFolder", StringComparer.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException("OneDrive access wasn't granted. Sign in again and approve Syncer's access to its folder.");
                }

                Accept(token);
            }
            finally
            {
                listener.Stop();
            }
        }

        /// <summary>A valid access token, refreshed when it's about to expire. Throws <see cref="OneDriveSignInRequiredException"/>.</summary>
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

                var refreshToken = LoadRefreshToken() ?? throw new OneDriveSignInRequiredException("Syncer isn't signed in to OneDrive.");
                JObject token;
                try
                {
                    token = await PostTokenAsync(new Dictionary<string, string>
                    {
                        ["client_id"] = clientId,
                        ["grant_type"] = "refresh_token",
                        ["refresh_token"] = refreshToken,
                        ["scope"] = Scopes,
                    }, cancel).ConfigureAwait(false);
                }
                catch (TokenRejectedException e) when (e.Error == "invalid_grant" || e.Error == "interaction_required" || e.Error == "invalid_client")
                {
                    // Expired, revoked (the app was removed from the account) or the password changed.
                    DeleteToken();
                    throw new OneDriveSignInRequiredException("The OneDrive sign-in expired or was removed. Sign in again.", e);
                }

                Accept(token);
                return accessToken;
            }
            finally
            {
                refreshLock.Release();
            }
        }

        /// <summary>The next call refreshes the access token (after Graph answered 401).</summary>
        public void InvalidateAccessToken()
        {
            accessToken = null;
        }

        /// <summary>Forgets the sign-in on this PC. Microsoft has no revoke call for personal accounts.</summary>
        public void SignOut()
        {
            DeleteToken();
        }

        private void Accept(JObject token)
        {
            var refresh = token.Value<string>("refresh_token");
            if (!string.IsNullOrEmpty(refresh))
            {
                SaveRefreshToken(refresh);
            }
            else if (!HasStoredToken)
            {
                throw new InvalidOperationException("Microsoft didn't return a refresh token.");
            }

            accessToken = token.Value<string>("access_token");
            // Refresh a minute early so a token never expires mid-request.
            accessTokenExpiresUtc = DateTime.UtcNow.AddSeconds(Math.Max(0, (token.Value<int?>("expires_in") ?? 3600) - 60));
        }

        private async Task<JObject> PostTokenAsync(Dictionary<string, string> form, CancellationToken cancel)
        {
            using (var content = new FormUrlEncodedContent(form))
            using (var response = await http.PostAsync(authority + "/token", content, cancel).ConfigureAwait(false))
            {
                var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                JObject json;
                try
                {
                    json = JObject.Parse(body);
                }
                catch (Newtonsoft.Json.JsonException)
                {
                    throw new HttpRequestException($"Microsoft's sign-in service answered {(int)response.StatusCode}.");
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

        internal static Dictionary<string, string> ParseQuery(string query)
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
                : base("Microsoft's sign-in service refused: " + (description ?? error))
            {
                Error = error;
            }

            public string Error { get; }
        }
    }
}
