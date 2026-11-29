using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace SaveSync.Dropbox
{
    /// <summary>An error Dropbox answered: the HTTP status and Dropbox's error summary, such as "path/not_found/..".</summary>
    public class DropboxApiException : Exception
    {
        public DropboxApiException(int statusCode, string summary, string message, Exception inner = null) : base(message, inner)
        {
            StatusCode = statusCode;
            Summary = summary;
        }

        public int StatusCode { get; }

        /// <summary>Dropbox's error_summary, or null when the answer had none.</summary>
        public string Summary { get; }

        /// <summary>There's no file or folder there (409 path/not_found or path_lookup/not_found).</summary>
        public bool IsNotFound => StatusCode == 409 && Summary != null && Summary.Contains("not_found");

        /// <summary>A write was refused because of what's there now: a newer rev for "update", a file for "add".</summary>
        public bool IsConflict => StatusCode == 409 && Summary != null && Summary.Contains("/conflict");

        /// <summary>The Dropbox storage is full.</summary>
        public bool IsInsufficientSpace => Summary != null && Summary.Contains("insufficient_space");
    }

    /// <summary>How a write treats a file that's already at the path.</summary>
    public sealed class WriteMode
    {
        /// <summary>Only if there's no file there; otherwise a conflict.</summary>
        public static readonly WriteMode Add = new WriteMode("add", null);

        /// <summary>Replace whatever is there. The file keeps its ID.</summary>
        public static readonly WriteMode Overwrite = new WriteMode("overwrite", null);

        private readonly string tag;
        private readonly string rev;

        private WriteMode(string tag, string rev)
        {
            this.tag = tag;
            this.rev = rev;
        }

        /// <summary>Only if the file there still has this rev; otherwise a conflict.</summary>
        public static WriteMode Update(string rev) => new WriteMode("update", rev ?? throw new ArgumentNullException(nameof(rev)));

        public override string ToString() => tag;

        internal JObject ToJson() => rev == null ? new JObject { [".tag"] = tag } : new JObject { [".tag"] = tag, ["update"] = rev };
    }

    /// <summary>A file or folder in Dropbox.</summary>
    public sealed class DropboxEntry
    {
        /// <summary>"id:…"; stays the same when the file is replaced.</summary>
        public string Id { get; set; }

        public string Name { get; set; }

        /// <summary>Changes with every change to the file; sent back for a conditional write.</summary>
        public string Rev { get; set; }

        public long Size { get; set; }

        public bool IsFolder { get; set; }

        internal static DropboxEntry From(JObject json) => new DropboxEntry
        {
            Id = json.Value<string>("id"),
            Name = json.Value<string>("name"),
            Rev = json.Value<string>("rev"),
            Size = json.Value<long?>("size") ?? 0,
            IsFolder = json.Value<string>(".tag") == "folder",
        };
    }

    /// <summary>
    /// The Dropbox calls the store makes, inside the app's own folder (Apps/Syncer for Playnite), by path ("/a/b")
    /// or by ID ("id:…"). A 401 refreshes the token and tries once more; 429 and 503 wait as asked (a few seconds at
    /// most) and try again twice; anything else fails at once, so being offline is noticed quickly.
    /// </summary>
    public sealed class DropboxClient
    {
        public const string DefaultApiUrl = "https://api.dropboxapi.com/2/";
        public const string DefaultContentUrl = "https://content.dropboxapi.com/2/";

        /// <summary>Up to this, a file goes up in one request; above it, through an upload session.</summary>
        public const int SimpleUploadLimit = ChunkSize;

        /// <summary>8 MiB: upload sessions take chunks in multiples of 4 MiB, and 8 MiB was the fastest in the spike.</summary>
        public const int ChunkSize = 8 * 1024 * 1024;

        private static readonly TimeSpan ApiTimeout = TimeSpan.FromSeconds(30);
        private static readonly TimeSpan TransferTimeout = TimeSpan.FromMinutes(2);
        private static readonly TimeSpan MaxRetryWait = TimeSpan.FromSeconds(5);

        // Header values must be ASCII: Dropbox wants anything else as \uXXXX in the JSON.
        private static readonly JsonSerializerSettings ArgSettings = new JsonSerializerSettings { StringEscapeHandling = StringEscapeHandling.EscapeNonAscii };

        private readonly DropboxAuth auth;
        private readonly HttpClient http;
        private readonly Action<string> trace;
        private readonly string apiUrl;
        private readonly string contentUrl;

        public DropboxClient(DropboxAuth auth, HttpClient http, Action<string> trace = null, string apiUrl = DefaultApiUrl, string contentUrl = DefaultContentUrl)
        {
            this.auth = auth;
            this.http = http;
            this.trace = trace;
            this.apiUrl = apiUrl;
            this.contentUrl = contentUrl;
        }

        /// <summary>The signed-in account: "Name &lt;email&gt;".</summary>
        public async Task<string> GetAccountAsync(CancellationToken cancel)
        {
            var me = await RpcAsync("users/get_current_account", null, cancel).ConfigureAwait(false);
            var name = me["name"]?.Value<string>("display_name");
            var email = me.Value<string>("email");
            return string.IsNullOrEmpty(name) ? email : $"{name} <{email}>";
        }

        /// <summary>Makes sure there's a fresh access token, so the next sync doesn't wait for one.</summary>
        public Task WarmUpAsync(CancellationToken cancel) => auth.GetAccessTokenAsync(cancel);

        /// <summary>The entries in a folder ("" for the app folder itself); empty if the folder doesn't exist.</summary>
        public async Task<IReadOnlyList<DropboxEntry>> ListFolderAsync(string path, CancellationToken cancel)
        {
            var entries = new List<DropboxEntry>();
            JObject page;
            try
            {
                page = await RpcAsync("files/list_folder", new JObject { ["path"] = path, ["limit"] = 2000 }, cancel).ConfigureAwait(false);
            }
            catch (DropboxApiException e) when (e.IsNotFound)
            {
                return entries;
            }

            while (true)
            {
                entries.AddRange(page["entries"].Cast<JObject>().Where(e => e.Value<string>(".tag") != "deleted").Select(DropboxEntry.From));
                if (page.Value<bool?>("has_more") != true)
                {
                    return entries;
                }

                page = await RpcAsync("files/list_folder/continue", new JObject { ["cursor"] = page.Value<string>("cursor") }, cancel).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Downloads a file (by path or ID) into the stream and returns what it is, rev included: one request for both.
        /// Throws <see cref="DropboxApiException"/> (<see cref="DropboxApiException.IsNotFound"/>) if it isn't there.
        /// </summary>
        public async Task<DropboxEntry> DownloadAsync(string pathOrId, Stream destination, CancellationToken cancel)
        {
            var arg = Arg(new JObject { ["path"] = pathOrId });
            using (var response = await SendAsync(() => Content("files/download", arg, null), "files/download " + pathOrId, cancel, TransferTimeout, streamResponse: true).ConfigureAwait(false))
            {
                await EnsureSuccessAsync(response).ConfigureAwait(false);
                var entry = response.Headers.TryGetValues("Dropbox-API-Result", out var values)
                    ? DropboxEntry.From(JObject.Parse(values.First()))
                    : new DropboxEntry();
                using (var source = await response.Content.ReadAsStreamAsync().ConfigureAwait(false))
                {
                    await source.CopyToAsync(destination, 81920, cancel).ConfigureAwait(false);
                }

                return entry;
            }
        }

        /// <summary>A small file's entry and bytes, or null if there's no file there.</summary>
        public async Task<Downloaded> TryDownloadBytesAsync(string pathOrId, CancellationToken cancel)
        {
            var buffer = new MemoryStream();
            try
            {
                var entry = await DownloadAsync(pathOrId, buffer, cancel).ConfigureAwait(false);
                return new Downloaded(entry, buffer.ToArray());
            }
            catch (DropboxApiException e) when (e.IsNotFound)
            {
                return null;
            }
        }

        /// <summary>
        /// Writes a file at a path; missing folders are created. A refused <see cref="WriteMode.Add"/> or
        /// <see cref="WriteMode.Update"/> throws <see cref="DropboxApiException"/> (<see cref="DropboxApiException.IsConflict"/>).
        /// Big files go up through an upload session in chunks.
        /// </summary>
        public async Task<DropboxEntry> UploadAsync(string path, Stream content, WriteMode mode, CancellationToken cancel)
        {
            var commit = new JObject { ["path"] = path, ["mode"] = mode.ToJson(), ["autorename"] = false, ["mute"] = true };
            var length = content.CanSeek ? content.Length - content.Position : -1;
            if (length < 0 || length > SimpleUploadLimit)
            {
                return await UploadInChunksAsync(path, content, mode, commit, cancel).ConfigureAwait(false);
            }

            var start = content.Position;
            var arg = Arg(commit);
            using (var response = await SendAsync(() =>
            {
                content.Position = start;
                return Content("files/upload", arg, new StreamContent(new NonClosingStream(content), 81920));
            }, $"files/upload {path} ({mode})", cancel, TransferTimeout).ConfigureAwait(false))
            {
                return DropboxEntry.From(await ReadJsonAsync(response).ConfigureAwait(false));
            }
        }

        /// <summary>
        /// Deletes a file or folder. Deleted files stop counting against the storage at once (seen in the spike), so
        /// there's no need for a permanent delete, which Dropbox only offers to teams. Already gone is fine.
        /// </summary>
        public async Task DeleteAsync(string path, CancellationToken cancel)
        {
            try
            {
                await RpcAsync("files/delete_v2", new JObject { ["path"] = path }, cancel).ConfigureAwait(false);
            }
            catch (DropboxApiException e) when (e.IsNotFound)
            {
                // Already gone.
            }
        }

        private async Task<DropboxEntry> UploadInChunksAsync(string path, Stream content, WriteMode mode, JObject commit, CancellationToken cancel)
        {
            if (!content.CanSeek)
            {
                var copy = new MemoryStream();
                await content.CopyToAsync(copy, 81920, cancel).ConfigureAwait(false);
                copy.Position = 0;
                content = copy;
            }

            var total = content.Length - content.Position;
            var chunk = new byte[ChunkSize];
            var count = await ReadFullyAsync(content, chunk, (int)Math.Min(ChunkSize, total), cancel).ConfigureAwait(false);
            string sessionId;
            var startArg = Arg(new JObject { ["close"] = false });
            using (var response = await SendAsync(() => Content("files/upload_session/start", startArg, Bytes(chunk, count)),
                       $"files/upload_session/start {path} ({count} bytes)", cancel, TransferTimeout).ConfigureAwait(false))
            {
                sessionId = (await ReadJsonAsync(response).ConfigureAwait(false)).Value<string>("session_id");
            }

            long offset = count;
            while (total - offset > ChunkSize)
            {
                count = await ReadFullyAsync(content, chunk, ChunkSize, cancel).ConfigureAwait(false);
                var appendArg = Arg(new JObject { ["cursor"] = Cursor(sessionId, offset), ["close"] = false });
                using (var response = await SendAsync(() => Content("files/upload_session/append_v2", appendArg, Bytes(chunk, count)),
                           $"files/upload_session/append_v2 {path} (at {offset})", cancel, TransferTimeout).ConfigureAwait(false))
                {
                    await EnsureSuccessAsync(response).ConfigureAwait(false);
                }

                offset += count;
            }

            count = await ReadFullyAsync(content, chunk, (int)(total - offset), cancel).ConfigureAwait(false);
            var finishArg = Arg(new JObject { ["cursor"] = Cursor(sessionId, offset), ["commit"] = commit });
            using (var response = await SendAsync(() => Content("files/upload_session/finish", finishArg, Bytes(chunk, count)),
                       $"files/upload_session/finish {path} ({mode}, {offset + count} bytes)", cancel, TransferTimeout).ConfigureAwait(false))
            {
                return DropboxEntry.From(await ReadJsonAsync(response).ConfigureAwait(false));
            }
        }

        private async Task<JObject> RpcAsync(string route, JObject args, CancellationToken cancel)
        {
            var body = args == null ? "null" : args.ToString(Formatting.None);
            var label = route + (args?["path"] != null ? " " + args.Value<string>("path") : string.Empty);
            using (var response = await SendAsync(() => new HttpRequestMessage(HttpMethod.Post, apiUrl + route)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            }, label, cancel, ApiTimeout).ConfigureAwait(false))
            {
                return await ReadJsonAsync(response).ConfigureAwait(false);
            }
        }

        /// <summary>A content call: the arguments go in the Dropbox-API-Arg header, the file (if any) in the body.</summary>
        private HttpRequestMessage Content(string route, string arg, HttpContent body)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, contentUrl + route) { Content = body };
            request.Headers.TryAddWithoutValidation("Dropbox-API-Arg", arg);
            if (body != null)
            {
                body.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            }

            return request;
        }

        /// <summary>Sends a request (built afresh for each try), with the token, retries and a time limit.</summary>
        private async Task<HttpResponseMessage> SendAsync(Func<HttpRequestMessage> build, string label, CancellationToken cancel, TimeSpan timeout, bool streamResponse = false)
        {
            var refreshed = false;
            for (var attempt = 1; ; attempt++)
            {
                var request = build();
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await auth.GetAccessTokenAsync(cancel).ConfigureAwait(false));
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
                        Trace(label, $"no answer within {timeout.TotalSeconds:0} s");
                        throw new HttpRequestException($"Dropbox didn't answer within {timeout.TotalSeconds:0} seconds.");
                    }
                    catch (HttpRequestException e)
                    {
                        Trace(label, $"{e.GetType().Name} after {watch.ElapsedMilliseconds} ms");
                        throw;
                    }
                }

                var status = (int)response.StatusCode;
                Trace(label, $"{status} in {watch.ElapsedMilliseconds} ms");
                if (status == 401 && !refreshed)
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
            var body = response.Content == null ? string.Empty : await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            string summary = null;
            try
            {
                summary = JObject.Parse(body).Value<string>("error_summary");
            }
            catch (Exception)
            {
                // Not JSON (Dropbox answers bad requests in plain text): the status is all there is.
            }

            throw new DropboxApiException(status, summary, $"Dropbox answered {status}{(summary != null ? ": " + summary : ".")}");
        }

        private static string Arg(JObject arg) => JsonConvert.SerializeObject(arg, ArgSettings);

        private static JObject Cursor(string sessionId, long offset) => new JObject { ["session_id"] = sessionId, ["offset"] = offset };

        private static HttpContent Bytes(byte[] buffer, int count) => new ByteArrayContent(buffer, 0, count);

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

        /// <summary>One line per request: the route, the path or ID, and the result. Never tokens or contents.</summary>
        private void Trace(string label, string result)
        {
            trace?.Invoke($"Dropbox: {label} → {result}");
        }

        /// <summary>A file's entry and bytes.</summary>
        public sealed class Downloaded
        {
            public Downloaded(DropboxEntry entry, byte[] bytes)
            {
                Entry = entry;
                Bytes = bytes;
            }

            public DropboxEntry Entry { get; }

            public byte[] Bytes { get; }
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
