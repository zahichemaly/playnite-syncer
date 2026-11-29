using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace SaveSync.OneDrive
{
    /// <summary>An error Microsoft Graph answered, with its HTTP status and Graph's error code.</summary>
    public class OneDriveApiException : Exception
    {
        public OneDriveApiException(int statusCode, string code, string message, Exception inner = null) : base(message, inner)
        {
            StatusCode = statusCode;
            Code = code;
        }

        public int StatusCode { get; }

        /// <summary>Graph's error code, such as "itemNotFound", or the inner one when there is one.</summary>
        public string Code { get; }
    }

    /// <summary>A file or folder in OneDrive.</summary>
    public sealed class GraphItem
    {
        public string Id { get; set; }

        public string Name { get; set; }

        public long Size { get; set; }

        /// <summary>Changes with every change to the item; sent back in If-Match for a conditional write.</summary>
        public string ETag { get; set; }

        public bool IsFolder { get; set; }

        /// <summary>A short-lived download link that needs no token. Never logged: it works for anyone who has it.</summary>
        public string DownloadUrl { get; set; }

        internal static GraphItem From(JObject json) => new GraphItem
        {
            Id = json.Value<string>("id"),
            Name = json.Value<string>("name"),
            Size = json.Value<long?>("size") ?? 0,
            ETag = json.Value<string>("eTag"),
            IsFolder = json["folder"] != null,
            DownloadUrl = json.Value<string>("@microsoft.graph.downloadUrl"),
        };
    }

    /// <summary>
    /// The Microsoft Graph calls the OneDrive store makes, all inside the app's own folder (Apps/Syncer), addressed by
    /// path. A 401 refreshes the token and tries once more; 429 and 503 wait as asked (a few seconds at most) and try
    /// again twice; anything else fails at once, so being offline is noticed quickly.
    /// </summary>
    public sealed class GraphClient
    {
        public const string DefaultBaseUrl = "https://graph.microsoft.com/v1.0";

        /// <summary>Above this, a file goes up through an upload session in chunks.</summary>
        public const int SimpleUploadLimit = 4 * 1024 * 1024;

        /// <summary>5 MiB: a multiple of 320 KiB, as upload sessions require, and in Microsoft's suggested range.</summary>
        public const int ChunkSize = 16 * 327680;

        private const string ItemFields = "id,name,size,eTag,folder,file";
        private static readonly TimeSpan ApiTimeout = TimeSpan.FromSeconds(30);
        private static readonly TimeSpan TransferTimeout = TimeSpan.FromMinutes(2);
        private static readonly TimeSpan MaxRetryWait = TimeSpan.FromSeconds(5);

        private readonly OneDriveAuth auth;
        private readonly HttpClient http;
        private readonly string baseUrl;
        private readonly Action<string> trace;

        public GraphClient(OneDriveAuth auth, HttpClient http, Action<string> trace = null, string baseUrl = DefaultBaseUrl)
        {
            this.auth = auth;
            this.http = http;
            this.trace = trace;
            this.baseUrl = baseUrl;
        }

        /// <summary>The signed-in account: "Name &lt;email&gt;".</summary>
        public async Task<string> GetAccountAsync(CancellationToken cancel)
        {
            var me = await JsonAsync(HttpMethod.Get, "/me?$select=displayName,userPrincipalName,mail", cancel).ConfigureAwait(false);
            var name = me.Value<string>("displayName");
            var email = me.Value<string>("mail") ?? me.Value<string>("userPrincipalName");
            return string.IsNullOrEmpty(name) ? email : $"{name} <{email}>";
        }

        /// <summary>Makes sure there's a fresh access token, so the next sync doesn't wait for one.</summary>
        public Task WarmUpAsync(CancellationToken cancel) => auth.GetAccessTokenAsync(cancel);

        /// <summary>The item at a path inside the app's folder, or null if there's none.</summary>
        public async Task<GraphItem> GetItemAsync(string path, CancellationToken cancel)
        {
            using (var response = await SendAsync(() => new HttpRequestMessage(HttpMethod.Get, ByPath(path) + "?$select=" + ItemFields + ",@microsoft.graph.downloadUrl"), cancel, ApiTimeout).ConfigureAwait(false))
            {
                if (response.StatusCode == HttpStatusCode.NotFound)
                {
                    return null;
                }

                return GraphItem.From(await ReadJsonAsync(response).ConfigureAwait(false));
            }
        }

        /// <summary>The items in a folder; empty if the folder doesn't exist.</summary>
        public async Task<IReadOnlyList<GraphItem>> ListChildrenAsync(string path, CancellationToken cancel)
        {
            var items = new List<GraphItem>();
            // The app folder itself is "approot/children"; a folder inside it is "approot:/path:/children".
            var next = (string.IsNullOrEmpty(path) ? ByPath(path) + "/children" : ByPath(path) + ":/children") + "?$top=500&$select=" + ItemFields;
            while (next != null)
            {
                var url = next;
                using (var response = await SendAsync(() => new HttpRequestMessage(HttpMethod.Get, url), cancel, ApiTimeout).ConfigureAwait(false))
                {
                    if (response.StatusCode == HttpStatusCode.NotFound)
                    {
                        return items;
                    }

                    var page = await ReadJsonAsync(response).ConfigureAwait(false);
                    items.AddRange(page["value"].Cast<JObject>().Select(GraphItem.From));
                    next = page.Value<string>("@odata.nextLink");
                }
            }

            return items;
        }

        /// <summary>Downloads a file by its ID into the stream. Throws <see cref="OneDriveApiException"/> (404) if it's gone.</summary>
        public async Task DownloadAsync(string id, Stream destination, CancellationToken cancel)
        {
            using (var response = await SendAsync(() => new HttpRequestMessage(HttpMethod.Get, "/me/drive/items/" + Uri.EscapeDataString(id) + "/content"), cancel, TransferTimeout, streamResponse: true).ConfigureAwait(false))
            {
                await EnsureSuccessAsync(response).ConfigureAwait(false);
                using (var source = await response.Content.ReadAsStreamAsync().ConfigureAwait(false))
                {
                    await source.CopyToAsync(destination, 81920, cancel).ConfigureAwait(false);
                }
            }
        }

        /// <summary>A small file's bytes, or null if there's no file at the path.</summary>
        public async Task<byte[]> DownloadBytesAsync(GraphItem item, CancellationToken cancel)
        {
            var buffer = new MemoryStream();
            try
            {
                await DownloadAsync(item.Id, buffer, cancel).ConfigureAwait(false);
            }
            catch (OneDriveApiException e) when (e.StatusCode == 404)
            {
                return null;
            }

            return buffer.ToArray();
        }

        /// <summary>
        /// Writes a file at a path, replacing one that's there (it keeps its ID). With <paramref name="ifMatch"/>, only
        /// if the file still has that eTag: otherwise <see cref="OneDriveApiException"/> with status 412.
        /// Big files go up through an upload session.
        /// </summary>
        public async Task<GraphItem> UploadAsync(string path, Stream content, string ifMatch, CancellationToken cancel)
        {
            var length = content.CanSeek ? content.Length - content.Position : -1;
            if (length < 0 || length > SimpleUploadLimit)
            {
                if (ifMatch != null)
                {
                    throw new ArgumentException("Conditional writes are for small files.", nameof(ifMatch));
                }

                return await UploadInChunksAsync(path, content, cancel).ConfigureAwait(false);
            }

            var start = content.Position;
            using (var response = await SendAsync(() =>
            {
                content.Position = start;
                var request = new HttpRequestMessage(HttpMethod.Put, ByPath(path) + ":/content") { Content = new StreamContent(new NonClosingStream(content), 81920) };
                request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
                if (ifMatch != null)
                {
                    request.Headers.TryAddWithoutValidation("If-Match", ifMatch);
                }

                return request;
            }, cancel, TransferTimeout).ConfigureAwait(false))
            {
                return GraphItem.From(await ReadJsonAsync(response).ConfigureAwait(false));
            }
        }

        /// <summary>Deletes for good (not to the recycle bin, which counts against the storage). Already gone is fine.</summary>
        public async Task DeleteAsync(string id, CancellationToken cancel)
        {
            var escaped = Uri.EscapeDataString(id);
            using (var response = await SendAsync(() => new HttpRequestMessage(HttpMethod.Post, "/me/drive/items/" + escaped + "/permanentDelete"), cancel, ApiTimeout).ConfigureAwait(false))
            {
                var status = (int)response.StatusCode;
                if (response.IsSuccessStatusCode || status == 404)
                {
                    return;
                }

                if (status != 400 && status != 403 && status != 405 && status != 501)
                {
                    await EnsureSuccessAsync(response).ConfigureAwait(false);
                }
            }

            // Accounts without permanent delete: the recycle bin, then.
            using (var response = await SendAsync(() => new HttpRequestMessage(HttpMethod.Delete, "/me/drive/items/" + escaped), cancel, ApiTimeout).ConfigureAwait(false))
            {
                if ((int)response.StatusCode != 404)
                {
                    await EnsureSuccessAsync(response).ConfigureAwait(false);
                }
            }
        }

        private async Task<GraphItem> UploadInChunksAsync(string path, Stream content, CancellationToken cancel)
        {
            if (!content.CanSeek)
            {
                var buffer = new MemoryStream();
                await content.CopyToAsync(buffer, 81920, cancel).ConfigureAwait(false);
                buffer.Position = 0;
                content = buffer;
            }

            var session = await JsonAsync(HttpMethod.Post, ByPath(path) + ":/createUploadSession", cancel,
                "{\"item\":{\"@microsoft.graph.conflictBehavior\":\"replace\"}}").ConfigureAwait(false);
            var uploadUrl = session.Value<string>("uploadUrl");
            var start = content.Position;
            var total = content.Length - start;
            var chunk = new byte[ChunkSize];
            for (long offset = 0; offset < total;)
            {
                content.Position = start + offset;
                var count = await ReadFullyAsync(content, chunk, (int)Math.Min(ChunkSize, total - offset), cancel).ConfigureAwait(false);
                var from = offset;
                // The upload URL carries its own authorization: no token on these requests.
                using (var response = await SendAsync(() =>
                {
                    var request = new HttpRequestMessage(HttpMethod.Put, uploadUrl) { Content = new ByteArrayContent(chunk, 0, count) };
                    request.Content.Headers.ContentRange = new ContentRangeHeaderValue(from, from + count - 1, total);
                    return request;
                }, cancel, TransferTimeout, authorize: false).ConfigureAwait(false))
                {
                    if (from + count == total)
                    {
                        return GraphItem.From(await ReadJsonAsync(response).ConfigureAwait(false));
                    }

                    await EnsureSuccessAsync(response).ConfigureAwait(false);
                }

                offset += count;
            }

            throw new OneDriveApiException(0, "uploadIncomplete", "The upload to OneDrive ended without the file.");
        }

        private async Task<JObject> JsonAsync(HttpMethod method, string url, CancellationToken cancel, string body = null)
        {
            using (var response = await SendAsync(() => new HttpRequestMessage(method, url)
            {
                Content = body == null ? null : new StringContent(body, Encoding.UTF8, "application/json"),
            }, cancel, ApiTimeout).ConfigureAwait(false))
            {
                return await ReadJsonAsync(response).ConfigureAwait(false);
            }
        }

        /// <summary>Sends a request (built afresh for each try), with the token, retries and a time limit.</summary>
        private async Task<HttpResponseMessage> SendAsync(Func<HttpRequestMessage> build, CancellationToken cancel, TimeSpan timeout, bool authorize = true, bool streamResponse = false)
        {
            var refreshed = false;
            for (var attempt = 1; ; attempt++)
            {
                var request = build();
                if (!request.RequestUri.IsAbsoluteUri)
                {
                    request.RequestUri = new Uri(baseUrl + request.RequestUri.OriginalString);
                }

                if (authorize)
                {
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await auth.GetAccessTokenAsync(cancel).ConfigureAwait(false));
                }

                HttpResponseMessage response;
                var watch = Stopwatch.StartNew();
                using (var limit = new CancellationTokenSource(timeout))
                using (var linked = CancellationTokenSource.CreateLinkedTokenSource(cancel, limit.Token))
                {
                    try
                    {
                        response = await http.SendAsync(request, streamResponse ? HttpCompletionOption.ResponseHeadersRead : HttpCompletionOption.ResponseContentRead, linked.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (limit.IsCancellationRequested && !cancel.IsCancellationRequested)
                    {
                        Trace(request, $"no answer within {timeout.TotalSeconds:0} s");
                        throw new HttpRequestException($"OneDrive didn't answer within {timeout.TotalSeconds:0} seconds.");
                    }
                    catch (HttpRequestException e)
                    {
                        Trace(request, $"{e.GetType().Name} after {watch.ElapsedMilliseconds} ms");
                        throw;
                    }
                }

                var status = (int)response.StatusCode;
                Trace(request, $"{status} in {watch.ElapsedMilliseconds} ms");
                if (status == 401 && authorize && !refreshed)
                {
                    response.Dispose();
                    auth.InvalidateAccessToken();
                    refreshed = true;
                    attempt--;
                    continue;
                }

                if ((status == 429 || status == 503) && attempt < 3)
                {
                    var wait = response.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(attempt);
                    if (wait <= MaxRetryWait)
                    {
                        response.Dispose();
                        await Task.Delay(wait, cancel).ConfigureAwait(false);
                        continue;
                    }
                }

                return response;
            }
        }

        private static async Task<JObject> ReadJsonAsync(HttpResponseMessage response)
        {
            await EnsureSuccessAsync(response).ConfigureAwait(false);
            return JObject.Parse(await response.Content.ReadAsStringAsync().ConfigureAwait(false));
        }

        private static async Task EnsureSuccessAsync(HttpResponseMessage response)
        {
            if (response.IsSuccessStatusCode)
            {
                return;
            }

            var status = (int)response.StatusCode;
            string code = null, message = null;
            try
            {
                var error = JObject.Parse(await response.Content.ReadAsStringAsync().ConfigureAwait(false))["error"];
                code = error?["innerError"]?.Value<string>("code") ?? error?.Value<string>("code");
                message = error?.Value<string>("message");
            }
            catch (Exception)
            {
                // Not JSON: the status is all there is.
            }

            throw new OneDriveApiException(status, code, $"OneDrive answered {status}{(message != null ? ": " + message : ".")}");
        }

        private static async Task<int> ReadFullyAsync(Stream stream, byte[] buffer, int count, CancellationToken cancel)
        {
            var total = 0;
            while (total < count)
            {
                var read = await stream.ReadAsync(buffer, total, count - total, cancel).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                total += read;
            }

            return total;
        }

        /// <summary>The app folder (empty path) or a path inside it, each part escaped.</summary>
        internal static string ByPath(string path)
        {
            return string.IsNullOrEmpty(path)
                ? "/me/drive/special/approot"
                : "/me/drive/special/approot:/" + string.Join("/", path.Split('/').Select(Uri.EscapeDataString));
        }

        /// <summary>One line per request: method, where (the app-folder path, or only the host for upload and download links) and result.</summary>
        private void Trace(HttpRequestMessage request, string result)
        {
            if (trace == null)
            {
                return;
            }

            var uri = request.RequestUri;
            string where;
            if (uri.Host.EndsWith("graph.microsoft.com", StringComparison.OrdinalIgnoreCase))
            {
                where = Uri.UnescapeDataString(uri.AbsolutePath).Replace("/v1.0/me/drive/special/approot:", "approot:").Replace("/v1.0", string.Empty);
            }
            else
            {
                where = uri.Host;
            }

            trace($"OneDrive: {request.Method} {where} → {result}");
        }

        /// <summary>StreamContent disposes its stream; the engine owns this one.</summary>
        private sealed class NonClosingStream : Stream
        {
            private readonly Stream inner;

            public NonClosingStream(Stream inner)
            {
                this.inner = inner;
            }

            public override bool CanRead => inner.CanRead;

            public override bool CanSeek => inner.CanSeek;

            public override bool CanWrite => false;

            public override long Length => inner.Length;

            public override long Position { get => inner.Position; set => inner.Position = value; }

            public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);

            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => inner.ReadAsync(buffer, offset, count, cancellationToken);

            public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);

            public override void Flush() { }

            public override void SetLength(long value) => throw new NotSupportedException();

            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }
    }
}
