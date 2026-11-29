using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace SaveSync.Dropbox.Tests
{
    /// <summary>
    /// Dropbox's token endpoint and the calls the Dropbox store makes, in memory, behaving as the spike saw: paths are
    /// case-insensitive, writing creates the folders, a replaced file keeps its ID and gets a new rev, "add" on an
    /// existing file and "update" with an old rev answer 409 path/conflict, missing files answer 409 not_found, upload
    /// session chunks before the last must be multiples of 4 MiB, the Dropbox-API-Arg header must be ASCII, and a
    /// refresh never returns a new refresh token. Faults (401, 429, refused refresh) can be injected.
    /// </summary>
    internal sealed class FakeDropbox : HttpMessageHandler
    {
        public const string ApiBase = "https://api.fake";
        public const string ApiUrl = ApiBase + "/2/";
        public const string ContentUrl = "https://content.fake/2/";
        public const string RefreshToken = "rt-1";

        private const int FourMiB = 4 * 1024 * 1024;

        private readonly object gate = new object();
        private readonly Dictionary<string, Item> byPath = new Dictionary<string, Item>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, List<byte>> sessions = new Dictionary<string, List<byte>>(StringComparer.Ordinal);
        private readonly HashSet<string> issuedAccess = new HashSet<string>(StringComparer.Ordinal);
        private readonly HashSet<string> revokedRefresh = new HashSet<string>(StringComparer.Ordinal);
        private int lastId;
        private int lastRev;
        private int tokenGeneration;

        public List<string> Requests { get; } = new List<string>();

        public List<int> ChunkSizes { get; } = new List<int>();

        public int Refreshes { get; private set; }

        public int Revokes { get; private set; }

        /// <summary>list_folder returns at most this many entries per page.</summary>
        public int PageSize { get; set; } = 2000;

        /// <summary>The token endpoint answers this OAuth error to refreshes (e.g. "invalid_grant").</summary>
        public string RefuseRefreshWith { get; set; }

        /// <summary>The next API request answers 401, as if its access token had expired.</summary>
        public bool ExpireTokenOnce { get; set; }

        /// <summary>The next this-many API requests answer 429 with Retry-After: 0.</summary>
        public int FailNext { get; set; }

        public byte[] Content(string path)
        {
            lock (gate)
            {
                return byPath.TryGetValue(Normalize(path), out var item) ? item.Content : null;
            }
        }

        public IReadOnlyList<string> Names(string folder)
        {
            lock (gate)
            {
                return Children(Normalize(folder)).Select(i => i.Name).OrderBy(n => n, StringComparer.Ordinal).ToList();
            }
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content == null ? new byte[0] : await request.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
            lock (gate)
            {
                var uri = request.RequestUri.AbsoluteUri;
                Requests.Add(uri);
                if (uri == ApiBase + "/oauth2/token")
                {
                    return Token(Encoding.UTF8.GetString(body));
                }

                var bearer = request.Headers.Authorization?.Parameter ?? string.Empty;
                if (!issuedAccess.Contains(bearer) || ExpireTokenOnce)
                {
                    ExpireTokenOnce = false;
                    return Error(HttpStatusCode.Unauthorized, "expired_access_token/");
                }

                if (FailNext > 0)
                {
                    FailNext--;
                    var failed = Error((HttpStatusCode)429, "too_many_requests/");
                    failed.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.Zero);
                    return failed;
                }

                if (uri.StartsWith(ApiUrl, StringComparison.Ordinal))
                {
                    var args = body.Length == 0 ? null : JToken.Parse(Encoding.UTF8.GetString(body)) as JObject;
                    return Rpc(uri.Substring(ApiUrl.Length), args, bearer);
                }

                if (uri.StartsWith(ContentUrl, StringComparison.Ordinal))
                {
                    var header = request.Headers.TryGetValues("Dropbox-API-Arg", out var values) ? values.Single() : null;
                    if (header == null || header.Any(c => c > 127))
                    {
                        return Plain(HttpStatusCode.BadRequest, "Error in call to API function: Dropbox-API-Arg must be ASCII (fake).");
                    }

                    return ContentCall(uri.Substring(ContentUrl.Length), JObject.Parse(header), body);
                }

                return Plain(HttpStatusCode.NotFound, "Unknown endpoint (fake).");
            }
        }

        private HttpResponseMessage Token(string form)
        {
            var values = form.Split('&').Select(p => p.Split('=')).ToDictionary(p => Uri.UnescapeDataString(p[0]), p => Uri.UnescapeDataString(p[1].Replace('+', ' ')));
            if (values["grant_type"] != "refresh_token")
            {
                return Json(HttpStatusCode.BadRequest, new JObject { ["error"] = "unsupported_grant_type" });
            }

            if (RefuseRefreshWith != null || values["refresh_token"] != RefreshToken || revokedRefresh.Contains(values["refresh_token"]))
            {
                return Json(HttpStatusCode.BadRequest, new JObject { ["error"] = RefuseRefreshWith ?? "invalid_grant", ["error_description"] = "refused (fake)" });
            }

            Refreshes++;
            var access = "at-" + (++tokenGeneration);
            issuedAccess.Add(access);
            // As at Dropbox: no new refresh token; the one from the sign-in stays valid.
            return Json(HttpStatusCode.OK, new JObject { ["access_token"] = access, ["token_type"] = "bearer", ["expires_in"] = 14400 });
        }

        private HttpResponseMessage Rpc(string route, JObject args, string bearer)
        {
            switch (route)
            {
                case "users/get_current_account":
                    return Json(HttpStatusCode.OK, new JObject { ["name"] = new JObject { ["display_name"] = "Test Player" }, ["email"] = "player@example.com" });
                case "auth/token/revoke":
                    Revokes++;
                    issuedAccess.Remove(bearer);
                    revokedRefresh.Add(RefreshToken);
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("null", Encoding.UTF8, "application/json") };
                case "files/list_folder":
                {
                    var path = Normalize(args.Value<string>("path"));
                    if (path.Length > 0 && (!byPath.TryGetValue(path, out var folder) || !folder.IsFolder))
                    {
                        return Error((HttpStatusCode)409, "path/not_found/..");
                    }

                    return Page(Children(path).ToList(), 0);
                }

                case "files/list_folder/continue":
                {
                    var cursor = args.Value<string>("cursor").Split('|');
                    return Page(Children(cursor[0]).ToList(), int.Parse(cursor[1]));
                }

                case "files/delete_v2":
                {
                    var path = Normalize(args.Value<string>("path"));
                    if (!byPath.TryGetValue(path, out var item))
                    {
                        return Error((HttpStatusCode)409, "path_lookup/not_found/..");
                    }

                    foreach (var key in byPath.Keys.Where(k => k.StartsWith(path + "/", StringComparison.OrdinalIgnoreCase)).ToList())
                    {
                        byPath.Remove(key);
                    }

                    byPath.Remove(path);
                    return Json(HttpStatusCode.OK, new JObject { ["metadata"] = Describe(item) });
                }

                default:
                    return Plain(HttpStatusCode.BadRequest, "Unknown RPC route (fake): " + route);
            }
        }

        private HttpResponseMessage ContentCall(string route, JObject arg, byte[] body)
        {
            switch (route)
            {
                case "files/download":
                {
                    var target = arg.Value<string>("path");
                    var item = target.StartsWith("id:", StringComparison.Ordinal)
                        ? byPath.Values.FirstOrDefault(i => i.Id == target)
                        : byPath.TryGetValue(Normalize(target), out var found) ? found : null;
                    if (item == null || item.IsFolder)
                    {
                        return Error((HttpStatusCode)409, "path/not_found/..");
                    }

                    var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(item.Content) };
                    // As at Dropbox, the header is ASCII: anything else is escaped.
                    response.Headers.TryAddWithoutValidation("Dropbox-API-Result", Newtonsoft.Json.JsonConvert.SerializeObject(Describe(item),
                        new Newtonsoft.Json.JsonSerializerSettings { StringEscapeHandling = Newtonsoft.Json.StringEscapeHandling.EscapeNonAscii }));
                    return response;
                }

                case "files/upload":
                    return Commit(arg, body);
                case "files/upload_session/start":
                {
                    var id = "session-" + (++lastId);
                    sessions[id] = new List<byte>(body);
                    ChunkSizes.Add(body.Length);
                    return Json(HttpStatusCode.OK, new JObject { ["session_id"] = id });
                }

                case "files/upload_session/append_v2":
                case "files/upload_session/finish":
                {
                    var cursor = arg["cursor"];
                    if (!sessions.TryGetValue(cursor.Value<string>("session_id"), out var received))
                    {
                        return Error((HttpStatusCode)409, "lookup_failed/not_found/..");
                    }

                    // Every chunk before the last must be a multiple of 4 MiB; the offset must match what arrived.
                    if (received.Count % FourMiB != 0 || cursor.Value<long>("offset") != received.Count)
                    {
                        return Error((HttpStatusCode)409, "lookup_failed/incorrect_offset/..");
                    }

                    received.AddRange(body);
                    ChunkSizes.Add(body.Length);
                    if (route.EndsWith("append_v2", StringComparison.Ordinal))
                    {
                        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("null", Encoding.UTF8, "application/json") };
                    }

                    sessions.Remove(cursor.Value<string>("session_id"));
                    return Commit((JObject)arg["commit"], received.ToArray());
                }

                default:
                    return Plain(HttpStatusCode.BadRequest, "Unknown content route (fake): " + route);
            }
        }

        private HttpResponseMessage Commit(JObject commit, byte[] content)
        {
            var path = Normalize(commit.Value<string>("path"));
            var mode = commit["mode"];
            var tag = mode.Type == JTokenType.String ? mode.Value<string>() : mode.Value<string>(".tag");
            byPath.TryGetValue(path, out var existing);
            if (existing != null && existing.IsFolder)
            {
                return Error((HttpStatusCode)409, "path/conflict/folder/..");
            }

            if ((tag == "add" && existing != null) || (tag == "update" && (existing == null || existing.Rev != mode.Value<string>("update"))))
            {
                return Error((HttpStatusCode)409, "path/conflict/file/..");
            }

            var parts = commit.Value<string>("path").Trim('/').Split('/');
            for (var i = 1; i < parts.Length; i++)
            {
                var folder = Normalize(string.Join("/", parts.Take(i)));
                if (!byPath.ContainsKey(folder))
                {
                    byPath[folder] = new Item { Id = "id:" + (++lastId), Path = folder, DisplayName = parts[i - 1] };
                }
            }

            // Identical contents with "update" keep the rev, as Dropbox does.
            if (existing != null && existing.Content.SequenceEqual(content))
            {
                return Json(HttpStatusCode.OK, Describe(existing));
            }

            var item = existing ?? new Item { Id = "id:" + (++lastId), Path = path, DisplayName = parts.Last() };
            item.Content = content;
            item.Rev = (++lastRev).ToString("x9");
            byPath[path] = item;
            return Json(HttpStatusCode.OK, Describe(item));
        }

        private HttpResponseMessage Page(List<Item> all, int from)
        {
            var page = all.Skip(from).Take(PageSize).ToList();
            var more = from + page.Count < all.Count;
            var parent = all.Count > 0 ? all[0].Parent : string.Empty;
            return Json(HttpStatusCode.OK, new JObject
            {
                ["entries"] = new JArray(page.Select(Describe)),
                ["cursor"] = parent + "|" + (from + page.Count),
                ["has_more"] = more,
            });
        }

        private IEnumerable<Item> Children(string folder) =>
            byPath.Values.Where(i => string.Equals(i.Parent, folder, StringComparison.OrdinalIgnoreCase)).OrderBy(i => i.Path, StringComparer.OrdinalIgnoreCase);

        /// <summary>"/A/b" → "/a/b" style keys without the case; "" is the app folder.</summary>
        private static string Normalize(string path) => path.Length == 0 ? string.Empty : "/" + path.Trim('/');

        private static JObject Describe(Item item)
        {
            var json = new JObject { [".tag"] = item.IsFolder ? "folder" : "file", ["name"] = item.Name, ["id"] = item.Id, ["path_lower"] = item.Path.ToLowerInvariant() };
            if (!item.IsFolder)
            {
                json["rev"] = item.Rev;
                json["size"] = item.Content.Length;
            }

            return json;
        }

        private static HttpResponseMessage Json(HttpStatusCode status, JObject json) =>
            new HttpResponseMessage(status) { Content = new StringContent(json.ToString(), Encoding.UTF8, "application/json") };

        private static HttpResponseMessage Error(HttpStatusCode status, string summary) =>
            Json(status, new JObject { ["error_summary"] = summary, ["error"] = new JObject { [".tag"] = summary.Split('/')[0] } });

        private static HttpResponseMessage Plain(HttpStatusCode status, string text) =>
            new HttpResponseMessage(status) { Content = new StringContent(text, Encoding.UTF8, "text/plain") };

        private sealed class Item
        {
            public string Id;
            public string Path;
            public string DisplayName;
            public byte[] Content;
            public string Rev;

            public bool IsFolder => Content == null;

            public string Name => DisplayName;

            public string Parent => Path.LastIndexOf('/') <= 0 ? string.Empty : Path.Substring(0, Path.LastIndexOf('/'));
        }
    }
}
