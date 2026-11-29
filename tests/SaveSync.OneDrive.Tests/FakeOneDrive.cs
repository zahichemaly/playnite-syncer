using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace SaveSync.OneDrive.Tests
{
    /// <summary>
    /// Microsoft's token endpoint and the Graph calls the OneDrive store makes, in memory, behaving as the spike saw:
    /// writing by path creates the folders, a replaced file keeps its ID and gets a new eTag, a stale If-Match gets 412,
    /// upload sessions need chunks in multiples of 320 KiB and no token, deletes of what's gone answer 404, and every
    /// refresh returns a new refresh token. Faults (401, 429, refused refresh) can be injected.
    /// </summary>
    internal sealed class FakeOneDrive : HttpMessageHandler
    {
        public const string Authority = "https://login.fake/consumers/oauth2/v2.0";
        private const string UploadHost = "upload.fake";

        private readonly object gate = new object();
        private readonly Dictionary<string, Item> byPath = new Dictionary<string, Item>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, Item> byId = new Dictionary<string, Item>(StringComparer.Ordinal);
        private readonly Dictionary<string, UploadSession> sessions = new Dictionary<string, UploadSession>(StringComparer.Ordinal);
        private readonly HashSet<string> issuedAccess = new HashSet<string>(StringComparer.Ordinal);
        private readonly HashSet<string> issuedRefresh = new HashSet<string>(StringComparer.Ordinal) { "rt-0" };
        private int lastId;
        private int tokenGeneration;

        public string CurrentAccessToken { get; private set; } = "none";

        public string CurrentRefreshToken { get; private set; } = "rt-0";

        public List<string> Requests { get; } = new List<string>();

        public List<int> ChunkSizes { get; } = new List<int>();

        public int ChunksSentWithToken { get; private set; }

        public int PermanentDeletes { get; private set; }

        /// <summary>The token endpoint answers this OAuth error to refreshes (e.g. "invalid_grant").</summary>
        public string RefuseRefreshWith { get; set; }

        /// <summary>The next Graph request answers 401, as if its access token had expired.</summary>
        public bool ExpireTokenOnce { get; set; }

        /// <summary>The next this-many Graph requests answer this status (429, 503) with Retry-After: 0.</summary>
        public int FailNext { get; set; }

        public int FailStatus { get; set; } = 429;

        public string FailCode { get; set; } = "activityLimitReached";

        public byte[] Content(string path)
        {
            lock (gate)
            {
                return byPath.TryGetValue(path, out var item) ? item.Content : null;
            }
        }

        public IReadOnlyList<string> Names(string folder)
        {
            lock (gate)
            {
                return byPath.Values.Where(i => string.Equals(i.Parent, folder, StringComparison.OrdinalIgnoreCase)).Select(i => i.Name).OrderBy(n => n, StringComparer.Ordinal).ToList();
            }
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content == null ? new byte[0] : await request.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
            lock (gate)
            {
                Requests.Add($"{request.Method} {Uri.UnescapeDataString(request.RequestUri.AbsolutePath)}");
                var uri = request.RequestUri;
                if (uri.Host == "login.fake")
                {
                    return Token(Encoding.UTF8.GetString(body));
                }

                if (uri.Host == UploadHost)
                {
                    ChunksSentWithToken += request.Headers.Authorization != null ? 1 : 0;
                    return Chunk(uri.AbsolutePath.Trim('/'), request, body);
                }

                if (!issuedAccess.Contains(request.Headers.Authorization?.Parameter ?? string.Empty) || ExpireTokenOnce)
                {
                    ExpireTokenOnce = false;
                    return Error(HttpStatusCode.Unauthorized, "InvalidAuthenticationToken");
                }

                if (FailNext > 0)
                {
                    FailNext--;
                    var failed = Error((HttpStatusCode)FailStatus, FailCode);
                    failed.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.Zero);
                    return failed;
                }

                return Graph(request, Uri.UnescapeDataString(uri.AbsolutePath), body);
            }
        }

        private HttpResponseMessage Token(string form)
        {
            var values = form.Split('&').Select(p => p.Split('=')).ToDictionary(p => Uri.UnescapeDataString(p[0]), p => Uri.UnescapeDataString(p[1].Replace('+', ' ')));
            if (values["grant_type"] != "refresh_token")
            {
                return Json(HttpStatusCode.BadRequest, new JObject { ["error"] = "unsupported_grant_type" });
            }

            // As at Microsoft, an older refresh token still works: each PC (each test store) has its own.
            if (RefuseRefreshWith != null || !issuedRefresh.Contains(values["refresh_token"]))
            {
                return Json(HttpStatusCode.BadRequest, new JObject { ["error"] = RefuseRefreshWith ?? "invalid_grant", ["error_description"] = "refused (fake)" });
            }

            tokenGeneration++;
            CurrentAccessToken = "at-" + tokenGeneration;
            CurrentRefreshToken = "rt-" + tokenGeneration;
            issuedAccess.Add(CurrentAccessToken);
            issuedRefresh.Add(CurrentRefreshToken);
            return Json(HttpStatusCode.OK, new JObject
            {
                ["access_token"] = CurrentAccessToken,
                ["refresh_token"] = CurrentRefreshToken,
                ["expires_in"] = 3600,
                ["scope"] = "Files.ReadWrite.AppFolder User.Read",
            });
        }

        private HttpResponseMessage Graph(HttpRequestMessage request, string path, byte[] body)
        {
            const string approot = "/v1.0/me/drive/special/approot";
            const string items = "/v1.0/me/drive/items/";
            if (path == "/v1.0/me")
            {
                return Json(HttpStatusCode.OK, new JObject { ["displayName"] = "Test Player", ["userPrincipalName"] = "player@example.com" });
            }

            if (path.StartsWith(items, StringComparison.Ordinal))
            {
                var rest = path.Substring(items.Length).Split('/');
                byId.TryGetValue(rest[0], out var item);
                if (item == null)
                {
                    return Error(HttpStatusCode.NotFound, "itemNotFound");
                }

                if (rest.Length > 1 && rest[1] == "content" && request.Method == HttpMethod.Get)
                {
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(item.Content) };
                }

                if ((rest.Length > 1 && rest[1] == "permanentDelete" && request.Method == HttpMethod.Post) || (rest.Length == 1 && request.Method == HttpMethod.Delete))
                {
                    PermanentDeletes += rest.Length > 1 ? 1 : 0;
                    Remove(item);
                    return new HttpResponseMessage(HttpStatusCode.NoContent);
                }
            }

            if (path.StartsWith(approot + ":/", StringComparison.Ordinal))
            {
                var target = path.Substring(approot.Length + 2);
                var action = string.Empty;
                foreach (var suffix in new[] { ":/children", ":/content", ":/createUploadSession" })
                {
                    if (target.EndsWith(suffix, StringComparison.Ordinal))
                    {
                        action = suffix.Substring(2);
                        target = target.Substring(0, target.Length - suffix.Length);
                    }
                }

                byPath.TryGetValue(target, out var item);
                switch (action)
                {
                    case "children" when request.Method == HttpMethod.Get:
                        return item == null || !item.IsFolder
                            ? Error(HttpStatusCode.NotFound, "itemNotFound")
                            : Json(HttpStatusCode.OK, new JObject { ["value"] = new JArray(byPath.Values.Where(i => string.Equals(i.Parent, target, StringComparison.OrdinalIgnoreCase)).Select(Describe)) });
                    case "content" when request.Method == HttpMethod.Get:
                        return item == null ? Error(HttpStatusCode.NotFound, "itemNotFound") : new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(item.Content) };
                    case "content" when request.Method == HttpMethod.Put:
                        var ifMatch = request.Headers.IfMatch.Select(e => e.Tag).Concat(request.Headers.TryGetValues("If-Match", out var raw) ? raw : new string[0]).FirstOrDefault();
                        if (ifMatch != null && ifMatch != "*" && (item == null || item.ETag != ifMatch))
                        {
                            return Error(HttpStatusCode.PreconditionFailed, "resourceModified");
                        }

                        var created = item == null;
                        var written = Write(target, body);
                        return Json(created ? HttpStatusCode.Created : HttpStatusCode.OK, Describe(written));
                    case "createUploadSession" when request.Method == HttpMethod.Post:
                        var id = "s" + (++lastId);
                        sessions[id] = new UploadSession(target);
                        return Json(HttpStatusCode.OK, new JObject { ["uploadUrl"] = $"https://{UploadHost}/{id}" });
                    case "" when request.Method == HttpMethod.Get:
                        return item == null ? Error(HttpStatusCode.NotFound, "itemNotFound") : Json(HttpStatusCode.OK, Describe(item));
                }
            }

            return Error(HttpStatusCode.BadRequest, "invalidRequest");
        }

        private HttpResponseMessage Chunk(string sessionId, HttpRequestMessage request, byte[] body)
        {
            if (!sessions.TryGetValue(sessionId, out var session))
            {
                return Error(HttpStatusCode.NotFound, "itemNotFound");
            }

            var range = request.Content.Headers.ContentRange;
            var last = range.To.Value + 1 == range.Length.Value;
            if (range.From.Value != session.Received.Count || (!last && body.Length % 327680 != 0))
            {
                return Error(HttpStatusCode.BadRequest, "invalidRange");
            }

            ChunkSizes.Add(body.Length);
            session.Received.AddRange(body);
            if (!last)
            {
                return Json((HttpStatusCode)202, new JObject { ["nextExpectedRanges"] = new JArray($"{session.Received.Count}-") });
            }

            sessions.Remove(sessionId);
            return Json(HttpStatusCode.Created, Describe(Write(session.Path, session.Received.ToArray())));
        }

        private Item Write(string path, byte[] content)
        {
            var parts = path.Split('/');
            for (var i = 1; i < parts.Length; i++)
            {
                var folder = string.Join("/", parts.Take(i));
                if (!byPath.ContainsKey(folder))
                {
                    Add(folder, null);
                }
            }

            if (byPath.TryGetValue(path, out var existing))
            {
                existing.Content = content;
                existing.Version++;
                return existing;
            }

            return Add(path, content);
        }

        private Item Add(string path, byte[] content)
        {
            var item = new Item { Id = "ID" + (++lastId), Path = path, Content = content, Version = 1 };
            byPath[path] = item;
            byId[item.Id] = item;
            return item;
        }

        private void Remove(Item item)
        {
            foreach (var child in byPath.Values.Where(i => i.Path.StartsWith(item.Path + "/", StringComparison.OrdinalIgnoreCase)).ToList())
            {
                byPath.Remove(child.Path);
                byId.Remove(child.Id);
            }

            byPath.Remove(item.Path);
            byId.Remove(item.Id);
        }

        private static JObject Describe(Item item)
        {
            var json = new JObject { ["id"] = item.Id, ["name"] = item.Name, ["eTag"] = item.ETag, ["size"] = item.Content?.Length ?? 0 };
            json[item.IsFolder ? "folder" : "file"] = new JObject();
            return json;
        }

        private static HttpResponseMessage Json(HttpStatusCode status, JObject json) =>
            new HttpResponseMessage(status) { Content = new StringContent(json.ToString(), Encoding.UTF8, "application/json") };

        private static HttpResponseMessage Error(HttpStatusCode status, string code) =>
            Json(status, new JObject { ["error"] = new JObject { ["code"] = code, ["message"] = code + " (fake)" } });

        private sealed class Item
        {
            public string Id;
            public string Path;
            public byte[] Content;
            public int Version;

            public bool IsFolder => Content == null;

            public string Name => Path.Substring(Path.LastIndexOf('/') + 1);

            public string Parent => Path.Contains("/") ? Path.Substring(0, Path.LastIndexOf('/')) : string.Empty;

            public string ETag => $"\"{{{Id}}},{Version}\"";
        }

        private sealed class UploadSession
        {
            public UploadSession(string path)
            {
                Path = path;
            }

            public string Path { get; }

            public List<byte> Received { get; } = new List<byte>();
        }
    }
}
