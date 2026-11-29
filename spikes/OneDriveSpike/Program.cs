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

namespace OneDriveSpike
{
    /// <summary>
    /// Throwaway spike: can Syncer keep saves in OneDrive's App folder through Microsoft Graph, on Playnite's runtime?
    /// Commands: login (browser sign-in), probe (store operations), speed (transfers), logout (forget the token).
    /// Everything it creates goes in a "PlayniteSaveSync-spike-..." folder inside Apps/Syncer, deleted at the end.
    /// The log never contains tokens, codes or file contents.
    /// </summary>
    internal static class Program
    {
        private const string ClientId = "5227d84c-8f75-4f7b-8969-a89fd33ac857";
        private const string Authority = "https://login.microsoftonline.com/consumers/oauth2/v2.0";
        private const string Scopes = "Files.ReadWrite.AppFolder offline_access User.Read";
        private const string GameId = "steam-1245620";

        private static readonly string DataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SyncerOneDriveSpike");
        private static readonly string TokenFile = Path.Combine(DataDir, "token.bin");
        private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("SyncerOneDriveSpike");

        private static int Main(string[] args)
        {
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            Directory.CreateDirectory(DataDir);
            Log.Open(Path.Combine(DataDir, "spike.log"));
            var command = args.Length > 0 ? args[0] : "probe";
            Log.Section($"OneDrive spike: {command} ({DateTime.Now:yyyy-MM-dd HH:mm:ss})");
            try
            {
                switch (command)
                {
                    case "login": LoginAsync().GetAwaiter().GetResult(); break;
                    case "probe": ProbeAsync().GetAwaiter().GetResult(); break;
                    case "speed": SpeedAsync().GetAwaiter().GetResult(); break;
                    case "logout": File.Delete(TokenFile); Log.Line("Token deleted."); break;
                    default: Log.Line("Commands: login | probe | speed | logout"); return 2;
                }

                Log.Line($"Done. {Api.Requests} Graph requests, {Api.Throttled} throttled (429).");
                return 0;
            }
            catch (Exception e)
            {
                Log.Line("FAILED: " + e);
                return 1;
            }
        }

        // ---- Sign-in -----------------------------------------------------------------------------------------------

        private static async Task LoginAsync()
        {
            var verifier = RandomUrlSafe(32);
            var challenge = Base64Url(SHA256.Create().ComputeHash(Encoding.ASCII.GetBytes(verifier)));
            var state = RandomUrlSafe(16);
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            try
            {
                var redirectUri = $"http://localhost:{((IPEndPoint)listener.LocalEndpoint).Port}";
                var url = Authority + "/authorize?" + Query(new Dictionary<string, string>
                {
                    ["client_id"] = ClientId,
                    ["response_type"] = "code",
                    ["redirect_uri"] = redirectUri,
                    ["scope"] = Scopes,
                    ["code_challenge"] = challenge,
                    ["code_challenge_method"] = "S256",
                    ["state"] = state,
                    ["prompt"] = "select_account",
                });
                Log.Line($"Opening the browser to sign in (redirect {redirectUri}). Waiting up to 5 minutes…");
                Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });

                var watch = Stopwatch.StartNew();
                var redirect = await WaitForRedirectAsync(listener, TimeSpan.FromMinutes(5));
                Log.Line($"Browser came back after {watch.Elapsed.TotalSeconds:0} s with: {string.Join(", ", redirect.Keys)}");
                if (redirect.TryGetValue("error", out var error))
                {
                    throw new InvalidOperationException($"Sign-in failed: {error}: {(redirect.TryGetValue("error_description", out var d) ? d : "")}");
                }

                if (!redirect.TryGetValue("state", out var returned) || returned != state || !redirect.TryGetValue("code", out var code))
                {
                    throw new InvalidOperationException("The redirect had the wrong state or no code.");
                }

                var token = await TokenAsync(new Dictionary<string, string>
                {
                    ["client_id"] = ClientId,
                    ["grant_type"] = "authorization_code",
                    ["code"] = code,
                    ["redirect_uri"] = redirectUri,
                    ["code_verifier"] = verifier,
                    ["scope"] = Scopes,
                });
                Log.Line($"Token: scopes '{token.Value<string>("scope")}', access token for {token.Value<int>("expires_in")} s, refresh token {(token["refresh_token"] != null ? "received" : "MISSING")}.");
                SaveRefreshToken(token.Value<string>("refresh_token"));

                var api = await Api.CreateAsync("A");
                var me = await api.JsonAsync(HttpMethod.Get, "/me?$select=displayName", null);
                Log.Line($"Signed in; /me answered (display name {(string.IsNullOrEmpty(me.Value<string>("displayName")) ? "empty" : "present")}).");
            }
            finally
            {
                listener.Stop();
            }
        }

        public static async Task<string> AccessTokenAsync()
        {
            var refresh = LoadRefreshToken() ?? throw new InvalidOperationException("Not signed in: run 'login' first.");
            var watch = Stopwatch.StartNew();
            var token = await TokenAsync(new Dictionary<string, string>
            {
                ["client_id"] = ClientId,
                ["grant_type"] = "refresh_token",
                ["refresh_token"] = refresh,
                ["scope"] = Scopes,
            });
            var replaced = token.Value<string>("refresh_token");
            Log.Line($"Refreshed the access token in {watch.ElapsedMilliseconds} ms; new refresh token: {(replaced == null ? "none" : replaced == refresh ? "same" : "different")}.");
            if (replaced != null)
            {
                SaveRefreshToken(replaced);
            }

            return token.Value<string>("access_token");
        }

        private static async Task<JObject> TokenAsync(Dictionary<string, string> form)
        {
            using (var http = new HttpClient())
            using (var response = await http.PostAsync(Authority + "/token", new FormUrlEncodedContent(form)))
            {
                var body = await response.Content.ReadAsStringAsync();
                var json = JObject.Parse(body);
                if (!response.IsSuccessStatusCode)
                {
                    throw new InvalidOperationException($"Token endpoint answered {(int)response.StatusCode}: {json.Value<string>("error")}: {json.Value<string>("error_description")}");
                }

                return json;
            }
        }

        private static async Task<Dictionary<string, string>> WaitForRedirectAsync(TcpListener listener, TimeSpan timeout)
        {
            var deadline = DateTime.UtcNow + timeout;
            while (DateTime.UtcNow < deadline)
            {
                var accept = listener.AcceptTcpClientAsync();
                if (await Task.WhenAny(accept, Task.Delay(deadline - DateTime.UtcNow)) != accept)
                {
                    break;
                }

                using (var client = accept.Result)
                {
                    var stream = client.GetStream();
                    var readLine = new StreamReader(stream, Encoding.ASCII, false, 4096, true).ReadLineAsync();
                    if (await Task.WhenAny(readLine, Task.Delay(5000)) != readLine || readLine.Result == null)
                    {
                        continue;
                    }

                    var parts = readLine.Result.Split(' ');
                    var target = parts.Length > 1 ? parts[1] : "";
                    var query = target.StartsWith("/?", StringComparison.Ordinal) ? ParseQuery(target.Substring(2)) : new Dictionary<string, string>();
                    var done = query.ContainsKey("code") || query.ContainsKey("error");
                    var html = Encoding.UTF8.GetBytes("<!doctype html><meta charset=utf-8><body style='font-family:sans-serif;margin:3em'>" +
                                                      (done ? "Syncer spike: you can close this tab." : "Not found.") + "</body>");
                    var header = Encoding.ASCII.GetBytes($"HTTP/1.1 {(done ? "200 OK" : "404 Not Found")}\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: {html.Length}\r\nConnection: close\r\n\r\n");
                    await stream.WriteAsync(header, 0, header.Length);
                    await stream.WriteAsync(html, 0, html.Length);
                    if (done)
                    {
                        return query;
                    }
                }
            }

            throw new TimeoutException("No sign-in within 5 minutes.");
        }

        private static void SaveRefreshToken(string token) =>
            File.WriteAllBytes(TokenFile, ProtectedData.Protect(Encoding.UTF8.GetBytes(token), Entropy, DataProtectionScope.CurrentUser));

        private static string LoadRefreshToken() =>
            File.Exists(TokenFile) ? Encoding.UTF8.GetString(ProtectedData.Unprotect(File.ReadAllBytes(TokenFile), Entropy, DataProtectionScope.CurrentUser)) : null;

        // ---- Probe -------------------------------------------------------------------------------------------------

        private static async Task ProbeAsync()
        {
            var a = await Api.CreateAsync("A");
            var b = await Api.CreateAsync("B");
            var top = "PlayniteSaveSync-spike-" + DateTime.Now.ToString("yyyyMMdd-HHmmss");
            var game = top + "/" + GameId;

            Log.Section("1. The App folder");
            var approot = await a.JsonAsync(HttpMethod.Get, "/me/drive/special/approot", null);
            Log.Line($"approot: name '{approot.Value<string>("name")}', path '{approot["parentReference"]?.Value<string>("path")}', id {approot.Value<string>("id")}");
            var leftovers = (await a.JsonAsync(HttpMethod.Get, "/me/drive/special/approot/children?$select=name,id", null))["value"]
                .Cast<JObject>().Where(c => c.Value<string>("name").StartsWith("PlayniteSaveSync-", StringComparison.Ordinal)).ToList();
            foreach (var leftover in leftovers)
            {
                await a.SendAsync(HttpMethod.Delete, "/me/drive/items/" + leftover.Value<string>("id"), null);
            }

            Log.Line($"Deleted {leftovers.Count} test folder(s) left by earlier runs.");
            var quota = await a.JsonAsync(HttpMethod.Get, "/me/drive?$select=driveType,quota", null);
            Log.Line($"Drive type '{quota.Value<string>("driveType")}', {Size(quota["quota"]?.Value<long>("used") ?? 0)} used of {Size(quota["quota"]?.Value<long>("total") ?? 0)}.");

            Log.Section("2. Writing by path, with no folders made first");
            var s1 = await a.PutAsync(game + "/state.json", Json(1, "PC-A"), null);
            Log.Line($"PUT state.json r1: {s1.Status}, id {s1.Id}, eTag {s1.ETag}");
            var children = await a.ChildrenAsync(top);
            Log.Line($"Folders made on the way: {string.Join(", ", children.Select(c => c.Value<string>("name")))}");
            var readByB = await b.GetTextAsync(game + "/state.json");
            Log.Line($"B reads it at once: {(readByB?.Contains("\"r\":1") == true ? "yes, r1" : "NO: " + (readByB ?? "404"))}");

            Log.Section("3. Replacing in place, and If-Match");
            var s2 = await a.PutAsync(game + "/state.json", Json(2, "PC-A"), null);
            Log.Line($"PUT r2: {s2.Status}, id {(s2.Id == s1.Id ? "same" : "DIFFERENT " + s2.Id)}, eTag {s2.ETag}");
            var stale = await a.PutAsync(game + "/state.json", Json(3, "PC-A"), s1.ETag);
            Log.Line($"PUT r3 with If-Match = r1's eTag (stale): {stale.Status}");
            var fresh = await a.PutAsync(game + "/state.json", Json(3, "PC-A"), s2.ETag);
            Log.Line($"PUT r3 with If-Match = r2's eTag (current): {fresh.Status}, eTag {fresh.ETag}");
            readByB = await b.GetTextAsync(game + "/state.json");
            Log.Line($"B reads at once: {(readByB?.Contains("\"r\":3") == true ? "r3" : "NOT r3: " + readByB)}");
            var meta = await b.ItemAsync(game + "/state.json");
            Log.Line($"B's metadata: eTag {meta?.Value<string>("eTag")}, cTag {meta?.Value<string>("cTag")}, size {meta?.Value<long>("size")}");
            var created = await a.PutAsync(game + "/game.json", Encoding.UTF8.GetBytes("{\"syncId\":\"" + GameId + "\"}"), "*");
            Log.Line($"PUT game.json with If-Match '*' (file doesn't exist): {created.Status}");

            Log.Section("4. Markers: list, read, delete");
            await a.PutAsync(game + "/sessions/PC-A.json", Encoding.UTF8.GetBytes("{\"machine\":\"PC-A\"}"), null);
            var sessions = await b.ChildrenAsync(game + "/sessions");
            Log.Line($"B lists sessions at once: {string.Join(", ", sessions.Select(c => c.Value<string>("name")))}");
            var marker = await a.ItemAsync(game + "/sessions/PC-A.json");
            var deleted = await a.SendAsync(HttpMethod.Delete, "/me/drive/items/" + marker.Value<string>("id"), null);
            Log.Line($"DELETE PC-A.json: {(int)deleted.StatusCode}");
            sessions = await b.ChildrenAsync(game + "/sessions");
            Log.Line($"B lists sessions at once: [{string.Join(", ", sessions.Select(c => c.Value<string>("name")))}]; B reads the marker: {(await b.ItemAsync(game + "/sessions/PC-A.json") == null ? "404" : "STILL THERE")}");
            var gone = await a.SendAsync(HttpMethod.Delete, "/me/drive/items/" + marker.Value<string>("id"), null);
            Log.Line($"DELETE it again: {(int)gone.StatusCode}");

            var temp = await a.PutAsync(game + "/temp.json", Encoding.UTF8.GetBytes("{}"), null);
            var permanent = await a.SendAsync(HttpMethod.Post, "/me/drive/items/" + temp.Id + "/permanentDelete", null);
            Log.Line($"POST permanentDelete: {(int)permanent.StatusCode} {await Short(permanent)}");

            Log.Section("5. Unicode names");
            var unicode = top + "/custom-冥契のルペルカリア/state.json";
            await a.PutAsync(unicode, Json(1, "PC-A"), null);
            Log.Line($"Unicode path round trip: {((await b.GetTextAsync(unicode))?.Contains("\"r\":1") == true ? "ok" : "FAILED")}");

            Log.Section("6. Snapshots");
            var small = RandomBytes(1024 * 1024, 1);
            var watch = Stopwatch.StartNew();
            var smallItem = await a.PutAsync(game + "/snapshots/r000001_small.zip", small, null);
            Log.Line($"1 MB simple upload: {smallItem.Status} in {watch.ElapsedMilliseconds} ms ({Speed(small.Length, watch.Elapsed)})");
            watch.Restart();
            var back = await b.DownloadAsync(smallItem.Id);
            Log.Line($"1 MB download by id: {watch.ElapsedMilliseconds} ms ({Speed(back.Length, watch.Elapsed)}), {(back.SequenceEqual(small) ? "identical" : "DIFFERENT")}");

            var large = RandomBytes(25 * 1024 * 1024, 2);
            watch.Restart();
            var largeId = await a.UploadSessionAsync(game + "/snapshots/r000002_large.zip", large, 10 * 327680);
            Log.Line($"25 MB upload session (3.2 MB chunks): {watch.Elapsed.TotalSeconds:0.0} s ({Speed(large.Length, watch.Elapsed)})");
            watch.Restart();
            back = await b.DownloadAsync(largeId);
            Log.Line($"25 MB download: {watch.Elapsed.TotalSeconds:0.0} s ({Speed(back.Length, watch.Elapsed)}), {(back.SequenceEqual(large) ? "identical" : "DIFFERENT")}");
            var snapshots = await b.ChildrenAsync(game + "/snapshots");
            Log.Line($"Snapshots listed: {string.Join(", ", snapshots.Select(c => $"{c.Value<string>("name")} ({Size(c.Value<long>("size"))})"))}");

            Log.Section("7. Simulated syncs (300 KB save)");
            var etag = fresh.ETag;
            long revision = 3;
            for (var round = 1; round <= 4; round++)
            {
                var pc = round % 2 == 1 ? b : a;
                var before = Api.Requests;
                watch.Restart();
                var stateTask = pc.ItemWithTextAsync(game + "/state.json");
                var sessionTask = pc.ChildrenAsync(game + "/sessions");
                await Task.WhenAll(stateTask, sessionTask);
                Log.Line($"Round {round}, PC-{pc.Tag} launch: {watch.ElapsedMilliseconds} ms, {Api.Requests - before} requests (state r{Revision(stateTask.Result.Text)})");

                before = Api.Requests;
                watch.Restart();
                var current = await pc.ItemWithTextAsync(game + "/state.json");
                await pc.PutAsync($"{game}/snapshots/r{revision + 1:D6}_PC-{pc.Tag}.zip", RandomBytes(300 * 1024, round), null);
                var recheck = await pc.ItemAsync(game + "/state.json");
                if (recheck.Value<string>("eTag") != current.ETag)
                {
                    Log.Line("  state changed meanwhile (unexpected here)");
                }

                var put = await pc.PutAsync(game + "/state.json", Json(revision + 1, "PC-" + pc.Tag), current.ETag);
                revision++;
                etag = put.ETag;
                Log.Line($"Round {round}, PC-{pc.Tag} quit: {watch.ElapsedMilliseconds} ms, {Api.Requests - before} requests, state write {put.Status}");
            }

            Log.Section("8. Clean up");
            var topItem = await a.ItemAsync(top);
            var removed = await a.SendAsync(HttpMethod.Delete, "/me/drive/items/" + topItem.Value<string>("id"), null);
            Log.Line($"DELETE the test folder: {(int)removed.StatusCode} (to the OneDrive recycle bin)");
        }

        // ---- Speed -------------------------------------------------------------------------------------------------

        private static async Task SpeedAsync()
        {
            var a = await Api.CreateAsync("A");
            var b = await Api.CreateAsync("B");
            var top = "PlayniteSaveSync-speed-" + DateTime.Now.ToString("yyyyMMdd-HHmmss");
            var five = RandomBytes(5 * 1024 * 1024, 5);

            for (var i = 1; i <= 2; i++)
            {
                var watch = Stopwatch.StartNew();
                var item = await a.PutAsync($"{top}/simple-{i}.zip", five, null);
                Log.Line($"5 MB simple upload #{i}: {watch.Elapsed.TotalSeconds:0.0} s ({Speed(five.Length, watch.Elapsed)})");
                watch.Restart();
                var back = await b.DownloadAsync(item.Id);
                Log.Line($"5 MB download #{i}: {watch.Elapsed.TotalSeconds:0.0} s ({Speed(back.Length, watch.Elapsed)})");
            }

            var w = Stopwatch.StartNew();
            var sessionId = await a.UploadSessionAsync(top + "/session.zip", five, 16 * 327680);
            Log.Line($"5 MB upload session (5 MB chunk): {w.Elapsed.TotalSeconds:0.0} s ({Speed(five.Length, w.Elapsed)})");

            var x = await a.ItemAsync(top + "/simple-1.zip");
            var y = await a.ItemAsync(top + "/simple-2.zip");
            w.Restart();
            await Task.WhenAll(a.DownloadAsync(x.Value<string>("id")), b.DownloadAsync(y.Value<string>("id")));
            Log.Line($"Two 5 MB downloads at once: {w.Elapsed.TotalSeconds:0.0} s ({Speed(2 * five.Length, w.Elapsed)} together)");

            var topItem = await a.ItemAsync(top);
            await a.SendAsync(HttpMethod.Delete, "/me/drive/items/" + topItem.Value<string>("id"), null);
            Log.Line("Deleted the speed folder (to the recycle bin).");
        }

        // ---- Helpers -----------------------------------------------------------------------------------------------

        private static byte[] Json(long revision, string machine) => Encoding.UTF8.GetBytes($"{{\"r\":{revision},\"machine\":\"{machine}\"}}");

        private static long Revision(string text) => text == null ? 0 : (long?)JObject.Parse(text)["r"] ?? 0;

        private static async Task<string> Short(HttpResponseMessage response)
        {
            var body = await response.Content.ReadAsStringAsync();
            try
            {
                var error = JObject.Parse(body)["error"];
                return error == null ? "" : $"({error.Value<string>("code")}: {error.Value<string>("message")})";
            }
            catch (Exception)
            {
                return "";
            }
        }

        private static byte[] RandomBytes(int count, int seed)
        {
            var bytes = new byte[count];
            new Random(seed).NextBytes(bytes);
            return bytes;
        }

        public static string Size(long bytes) => bytes >= 1L << 30 ? $"{bytes / (double)(1L << 30):0.0} GB" : bytes >= 1 << 20 ? $"{bytes / (double)(1 << 20):0.0} MB" : $"{bytes / 1024.0:0.0} KB";

        private static string Speed(long bytes, TimeSpan time) => $"{bytes / (double)(1 << 20) / Math.Max(0.001, time.TotalSeconds):0.00} MB/s";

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

        private static string Query(Dictionary<string, string> values) => string.Join("&", values.Select(p => Uri.EscapeDataString(p.Key) + "=" + Uri.EscapeDataString(p.Value)));

        private static Dictionary<string, string> ParseQuery(string query) =>
            query.Split('&').Select(p => p.Split(new[] { '=' }, 2)).Where(p => p.Length == 2)
                .ToDictionary(p => Uri.UnescapeDataString(p[0]), p => Uri.UnescapeDataString(p[1].Replace('+', ' ')));
    }

    internal sealed class PutResult
    {
        public int Status;
        public string Id;
        public string ETag;
    }

    internal sealed class ItemText
    {
        public string ETag;
        public string Text;
    }

    /// <summary>One PC's connection to Graph. Logs method, path, status, time and size of every request.</summary>
    internal sealed class Api
    {
        private const string Graph = "https://graph.microsoft.com/v1.0";
        private static int requests;
        private static int throttled;
        private readonly HttpClient http;

        private Api(string tag, string accessToken)
        {
            Tag = tag;
            http = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        }

        public string Tag { get; }

        public static int Requests => requests;

        public static int Throttled => throttled;

        public static async Task<Api> CreateAsync(string tag) => new Api(tag, await Program.AccessTokenAsync());

        public async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, HttpContent content, string ifMatch = null)
        {
            var request = new HttpRequestMessage(method, path.StartsWith("http", StringComparison.Ordinal) ? path : Graph + path) { Content = content };
            if (ifMatch != null)
            {
                request.Headers.TryAddWithoutValidation("If-Match", ifMatch);
            }

            Interlocked.Increment(ref requests);
            var watch = Stopwatch.StartNew();
            var response = await http.SendAsync(request);
            if ((int)response.StatusCode == 429)
            {
                Interlocked.Increment(ref throttled);
            }

            var length = response.Content.Headers.ContentLength;
            Log.Line($"    {Tag} {method} {Trim(path)} → {(int)response.StatusCode} in {watch.ElapsedMilliseconds} ms{(length.HasValue ? $", {length} bytes" : "")}");
            return response;
        }

        public async Task<JObject> JsonAsync(HttpMethod method, string path, HttpContent content)
        {
            var response = await SendAsync(method, path, content);
            var body = await response.Content.ReadAsStringAsync();
            if (!response.IsSuccessStatusCode)
            {
                throw new InvalidOperationException($"{method} {path} answered {(int)response.StatusCode}: {body}");
            }

            return JObject.Parse(body);
        }

        /// <summary>PUT /content by path; If-Match when given. Returns the status, and the item's id and eTag on success.</summary>
        public async Task<PutResult> PutAsync(string path, byte[] bytes, string ifMatch)
        {
            var content = new ByteArrayContent(bytes);
            content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            var response = await SendAsync(HttpMethod.Put, ByPath(path) + ":/content", content, ifMatch);
            var result = new PutResult { Status = (int)response.StatusCode };
            if (response.IsSuccessStatusCode)
            {
                var item = JObject.Parse(await response.Content.ReadAsStringAsync());
                result.Id = item.Value<string>("id");
                result.ETag = item.Value<string>("eTag");
            }

            return result;
        }

        /// <summary>The item's metadata, or null on 404.</summary>
        public async Task<JObject> ItemAsync(string path)
        {
            var response = await SendAsync(HttpMethod.Get, ByPath(path), null);
            return response.StatusCode == HttpStatusCode.NotFound ? null : JObject.Parse(await response.Content.ReadAsStringAsync());
        }

        public async Task<string> GetTextAsync(string path)
        {
            var response = await SendAsync(HttpMethod.Get, ByPath(path) + ":/content", null);
            return response.StatusCode == HttpStatusCode.NotFound ? null : await response.Content.ReadAsStringAsync();
        }

        /// <summary>Metadata and contents together: GET the item, then its content.</summary>
        public async Task<ItemText> ItemWithTextAsync(string path)
        {
            var item = await ItemAsync(path);
            return item == null ? new ItemText() : new ItemText { ETag = item.Value<string>("eTag"), Text = await GetTextAsync(path) };
        }

        public async Task<IReadOnlyList<JObject>> ChildrenAsync(string path)
        {
            var response = await SendAsync(HttpMethod.Get, ByPath(path) + ":/children?$select=name,size,id,eTag", null);
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                return new JObject[0];
            }

            return JObject.Parse(await response.Content.ReadAsStringAsync())["value"].Cast<JObject>().ToList();
        }

        public async Task<byte[]> DownloadAsync(string id)
        {
            var response = await SendAsync(HttpMethod.Get, "/me/drive/items/" + id + "/content", null);
            response.EnsureSuccessStatusCode();
            return await response.Content.ReadAsByteArrayAsync();
        }

        /// <summary>Uploads through an upload session in chunks (a multiple of 320 KiB). Returns the item id.</summary>
        public async Task<string> UploadSessionAsync(string path, byte[] bytes, int chunk)
        {
            var session = await JsonAsync(HttpMethod.Post, ByPath(path) + ":/createUploadSession",
                new StringContent("{\"item\":{\"@microsoft.graph.conflictBehavior\":\"replace\"}}", Encoding.UTF8, "application/json"));
            var uploadUrl = session.Value<string>("uploadUrl");
            using (var anonymous = new HttpClient { Timeout = TimeSpan.FromMinutes(5) })
            {
                for (var offset = 0; offset < bytes.Length; offset += chunk)
                {
                    var count = Math.Min(chunk, bytes.Length - offset);
                    var content = new ByteArrayContent(bytes, offset, count);
                    content.Headers.ContentRange = new ContentRangeHeaderValue(offset, offset + count - 1, bytes.Length);
                    Interlocked.Increment(ref requests);
                    var watch = Stopwatch.StartNew();
                    var response = await anonymous.PutAsync(uploadUrl, content);
                    Log.Line($"    {Tag} PUT chunk {offset / chunk + 1} ({Program.Size(count)}) → {(int)response.StatusCode} in {watch.ElapsedMilliseconds} ms");
                    if ((int)response.StatusCode >= 400)
                    {
                        throw new InvalidOperationException("Chunk upload failed: " + await response.Content.ReadAsStringAsync());
                    }

                    if (offset + count == bytes.Length)
                    {
                        return JObject.Parse(await response.Content.ReadAsStringAsync()).Value<string>("id");
                    }
                }
            }

            throw new InvalidOperationException("The upload session ended without an item.");
        }

        private static string ByPath(string path) =>
            "/me/drive/special/approot:/" + string.Join("/", path.Split('/').Select(Uri.EscapeDataString));

        private static string Trim(string path)
        {
            if (path.StartsWith("http", StringComparison.Ordinal))
            {
                return new Uri(path).Host;
            }

            var query = path.IndexOf('?');
            var shown = Uri.UnescapeDataString(query >= 0 ? path.Substring(0, query) : path);
            return shown.Replace("/me/drive/special/approot:/", "approot:/");
        }
    }

    internal static class Log
    {
        private static readonly object Gate = new object();
        private static readonly Stopwatch Clock = Stopwatch.StartNew();
        private static StreamWriter file;

        public static void Open(string path) => file = new StreamWriter(path, true, Encoding.UTF8) { AutoFlush = true };

        public static void Section(string title) => Line(Environment.NewLine + "--- " + title);

        public static void Line(string text)
        {
            var line = $"[{Clock.ElapsedMilliseconds,7}] {text}";
            lock (Gate)
            {
                Console.WriteLine(line);
                file?.WriteLine(line);
            }
        }
    }
}
