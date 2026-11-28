using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace SaveSync.GoogleDrive
{
    /// <summary>
    /// Minimal Google Drive v3 REST client over HttpClient (no Google.Apis packages: they need a newer Newtonsoft
    /// than Playnite ships). Retries rate limits, server errors and network failures with exponential backoff.
    /// Uploads above <see cref="ResumableThreshold"/> use resumable, chunked uploads. Every upload is checked
    /// against the size and MD5 that Drive reports back.
    /// </summary>
    public sealed class DriveClient
    {
        public const string FolderMimeType = "application/vnd.google-apps.folder";

        internal const string FileFields = "id,name,mimeType,size,md5Checksum,createdTime,modifiedTime,appProperties,parents";

        private const string ApiBase = "https://www.googleapis.com/drive/v3";
        private const string UploadBase = "https://www.googleapis.com/upload/drive/v3";
        private const int ChunkGranularity = 256 * 1024;

        private static readonly Random Jitter = new Random();

        private readonly IAccessTokenSource auth;
        private readonly HttpClient http;
        private readonly DriveRetryPolicy retry;
        private int chunkSize = 8 * 1024 * 1024;
        private int rangeHeadersSeen;

        public DriveClient(IAccessTokenSource auth, HttpClient http, DriveRetryPolicy retry = null)
        {
            this.auth = auth;
            this.http = http;
            this.retry = retry ?? new DriveRetryPolicy();
        }

        /// <summary>Uploads larger than this many bytes are resumable and sent in chunks.</summary>
        public long ResumableThreshold { get; set; } = 5 * 1024 * 1024;

        /// <summary>Resumable chunk size; Google requires a multiple of 256 KiB.</summary>
        public int ChunkSize
        {
            get => chunkSize;
            set
            {
                if (value <= 0 || value % ChunkGranularity != 0)
                {
                    throw new ArgumentOutOfRangeException(nameof(value), "The chunk size must be a positive multiple of 256 KiB.");
                }

                chunkSize = value;
            }
        }

        /// <summary>How many resumable responses carried a Range header (diagnostics for the live tests).</summary>
        internal int RangeHeadersSeen => rangeHeadersSeen;

        public async Task<DriveUser> GetUserAsync(CancellationToken cancel)
        {
            var about = await GetJsonAsync<AboutResponse>(ApiBase + "/about?fields=" + Uri.EscapeDataString("user(displayName,emailAddress)"), cancel)
                .ConfigureAwait(false);
            return about.User;
        }

        public Task<DriveFile> GetAsync(string fileId, CancellationToken cancel)
        {
            return GetJsonAsync<DriveFile>(FileUrl(fileId) + "?fields=" + Uri.EscapeDataString(FileFields), cancel);
        }

        /// <summary>Folders with this name directly under <paramref name="parentId"/> ("root" = My Drive) that this app can see.</summary>
        public Task<List<DriveFile>> FindFoldersAsync(string name, string parentId, CancellationToken cancel)
        {
            return ListAsync(
                $"name = '{EscapeQuery(name)}' and mimeType = '{FolderMimeType}' and '{EscapeQuery(parentId)}' in parents and trashed = false",
                cancel);
        }

        /// <summary>Non-folder files with this name directly under <paramref name="parentId"/>.</summary>
        public Task<List<DriveFile>> FindFilesAsync(string name, string parentId, CancellationToken cancel)
        {
            return ListAsync(
                $"name = '{EscapeQuery(name)}' and mimeType != '{FolderMimeType}' and '{EscapeQuery(parentId)}' in parents and trashed = false",
                cancel);
        }

        public Task<List<DriveFile>> ListChildrenAsync(string folderId, CancellationToken cancel)
        {
            return ListAsync($"'{EscapeQuery(folderId)}' in parents and trashed = false", cancel);
        }

        public async Task<List<DriveFile>> ListAsync(string query, CancellationToken cancel)
        {
            var files = new List<DriveFile>();
            string pageToken = null;
            do
            {
                var url = ApiBase + "/files?spaces=drive&pageSize=1000" +
                          "&q=" + Uri.EscapeDataString(query) +
                          "&fields=" + Uri.EscapeDataString("nextPageToken,files(" + FileFields + ")") +
                          (pageToken == null ? string.Empty : "&pageToken=" + Uri.EscapeDataString(pageToken));

                var page = await GetJsonAsync<FileList>(url, cancel).ConfigureAwait(false);
                if (page.Files != null)
                {
                    files.AddRange(page.Files);
                }

                pageToken = page.NextPageToken;
            }
            while (!string.IsNullOrEmpty(pageToken));

            return files;
        }

        public Task<DriveFile> CreateFolderAsync(string name, string parentId, CancellationToken cancel)
        {
            var metadata = JsonConvert.SerializeObject(new Dictionary<string, object>
            {
                ["name"] = name,
                ["mimeType"] = FolderMimeType,
                ["parents"] = new[] { parentId },
            });

            return SendJsonAsync<DriveFile>(() => new HttpRequestMessage(HttpMethod.Post, ApiBase + "/files?fields=" + Uri.EscapeDataString(FileFields))
            {
                Content = new StringContent(metadata, Encoding.UTF8, "application/json"),
            }, cancel);
        }

        /// <summary>Returns the oldest matching folder (so PCs that raced to create it agree on one), or creates it.</summary>
        public async Task<DriveFile> GetOrCreateFolderAsync(string name, string parentId, CancellationToken cancel)
        {
            var existing = Oldest(await FindFoldersAsync(name, parentId, cancel).ConfigureAwait(false));
            return existing ?? await CreateFolderAsync(name, parentId, cancel).ConfigureAwait(false);
        }

        /// <summary>Creates a file from the stream's current position to its end. The stream must be seekable.</summary>
        public async Task<DriveFile> CreateFileAsync(
            string parentId,
            string name,
            Stream content,
            string mimeType,
            IDictionary<string, string> appProperties,
            CancellationToken cancel)
        {
            var metadata = new Dictionary<string, object>
            {
                ["name"] = name,
                ["parents"] = new[] { parentId },
            };
            if (appProperties != null)
            {
                metadata["appProperties"] = appProperties;
            }

            var metadataJson = JsonConvert.SerializeObject(metadata);
            var start = content.Position;
            var length = content.Length - start;
            var md5 = ComputeMd5(content, start);

            DriveFile file;
            if (length <= ResumableThreshold)
            {
                var bytes = ReadRange(content, start, length);
                file = await SendJsonAsync<DriveFile>(() =>
                {
                    var multipart = new MultipartContent("related", "savesync-" + Guid.NewGuid().ToString("N"));
                    multipart.Add(new StringContent(metadataJson, Encoding.UTF8, "application/json"));
                    var body = new ByteArrayContent(bytes);
                    body.Headers.ContentType = new MediaTypeHeaderValue(mimeType);
                    multipart.Add(body);
                    return new HttpRequestMessage(HttpMethod.Post, UploadBase + "/files?uploadType=multipart&fields=" + Uri.EscapeDataString(FileFields))
                    {
                        Content = multipart,
                    };
                }, cancel).ConfigureAwait(false);
            }
            else
            {
                file = await ResumableUploadAsync(
                    HttpMethod.Post,
                    UploadBase + "/files?uploadType=resumable&fields=" + Uri.EscapeDataString(FileFields),
                    metadataJson,
                    content,
                    start,
                    length,
                    mimeType,
                    cancel).ConfigureAwait(false);
            }

            Verify(file, name, length, md5);
            return file;
        }

        /// <summary>Byte-array convenience for small files.</summary>
        public Task<DriveFile> UploadAsync(
            string parentId,
            string name,
            byte[] content,
            string mimeType,
            IDictionary<string, string> appProperties,
            CancellationToken cancel)
        {
            return CreateFileAsync(parentId, name, new MemoryStream(content, false), mimeType, appProperties, cancel);
        }

        /// <summary>Replaces a file's content (keeps its ID, name and parents).</summary>
        public async Task<DriveFile> UpdateContentAsync(string fileId, Stream content, string mimeType, CancellationToken cancel)
        {
            var start = content.Position;
            var length = content.Length - start;
            var md5 = ComputeMd5(content, start);

            DriveFile file;
            if (length <= ResumableThreshold)
            {
                var bytes = ReadRange(content, start, length);
                file = await SendJsonAsync<DriveFile>(() =>
                {
                    var body = new ByteArrayContent(bytes);
                    body.Headers.ContentType = new MediaTypeHeaderValue(mimeType);
                    return new HttpRequestMessage(
                        new HttpMethod("PATCH"),
                        UploadBase + "/files/" + Uri.EscapeDataString(fileId) + "?uploadType=media&fields=" + Uri.EscapeDataString(FileFields))
                    {
                        Content = body,
                    };
                }, cancel).ConfigureAwait(false);
            }
            else
            {
                file = await ResumableUploadAsync(
                    new HttpMethod("PATCH"),
                    UploadBase + "/files/" + Uri.EscapeDataString(fileId) + "?uploadType=resumable&fields=" + Uri.EscapeDataString(FileFields),
                    "{}",
                    content,
                    start,
                    length,
                    mimeType,
                    cancel).ConfigureAwait(false);
            }

            Verify(file, fileId, length, md5);
            return file;
        }

        /// <summary>Streams a file's content into <paramref name="destination"/>. Retries restart from the beginning if the stream is seekable.</summary>
        public async Task DownloadAsync(string fileId, Stream destination, CancellationToken cancel)
        {
            var url = FileUrl(fileId) + "?alt=media";
            var start = destination.CanSeek ? destination.Position : -1;

            for (var attempt = 0; ; attempt++)
            {
                using (var response = await SendAsync(() => new HttpRequestMessage(HttpMethod.Get, url), cancel, HttpCompletionOption.ResponseHeadersRead)
                           .ConfigureAwait(false))
                {
                    try
                    {
                        using (var body = await response.Content.ReadAsStreamAsync().ConfigureAwait(false))
                        {
                            await body.CopyToAsync(destination, 81920, cancel).ConfigureAwait(false);
                        }

                        return;
                    }
                    catch (Exception e) when (e is IOException || e is HttpRequestException || e is WebException)
                    {
                        if (start < 0 || attempt >= retry.MaxRetries)
                        {
                            throw new DriveApiException(0, "The download from Google Drive was interrupted: " + e.Message, null, e);
                        }

                        destination.Position = start;
                        destination.SetLength(start);
                    }
                }

                await retry.Delay(Backoff(attempt, null), cancel).ConfigureAwait(false);
            }
        }

        public async Task<byte[]> DownloadBytesAsync(string fileId, CancellationToken cancel)
        {
            using (var buffer = new MemoryStream())
            {
                await DownloadAsync(fileId, buffer, cancel).ConfigureAwait(false);
                return buffer.ToArray();
            }
        }

        /// <summary>Permanently deletes a file the app created. Already gone counts as success.</summary>
        public async Task DeleteAsync(string fileId, CancellationToken cancel)
        {
            using (await SendAsync(() => new HttpRequestMessage(HttpMethod.Delete, FileUrl(fileId)), cancel, allowNotFound: true).ConfigureAwait(false))
            {
            }
        }

        /// <summary>Moves a file or folder (with its contents) to the Drive trash, where Google keeps it for 30 days.</summary>
        public async Task TrashAsync(string fileId, CancellationToken cancel)
        {
            using (await SendAsync(() => new HttpRequestMessage(new HttpMethod("PATCH"), FileUrl(fileId))
            {
                Content = new StringContent("{\"trashed\":true}", Encoding.UTF8, "application/json"),
            }, cancel, allowNotFound: true).ConfigureAwait(false))
            {
            }
        }

        /// <summary>
        /// Resumable upload: start a session, send the content in chunks, and after a failure ask Google how much it
        /// has (the Range header of a 308 answer) and continue from there.
        /// </summary>
        private async Task<DriveFile> ResumableUploadAsync(
            HttpMethod method,
            string url,
            string metadataJson,
            Stream content,
            long start,
            long length,
            string mimeType,
            CancellationToken cancel)
        {
            Uri session;
            using (var init = await SendAsync(() =>
                   {
                       var request = new HttpRequestMessage(method, url)
                       {
                           Content = new StringContent(metadataJson, Encoding.UTF8, "application/json"),
                       };
                       request.Headers.TryAddWithoutValidation("X-Upload-Content-Type", mimeType);
                       request.Headers.TryAddWithoutValidation("X-Upload-Content-Length", length.ToString(CultureInfo.InvariantCulture));
                       return request;
                   }, cancel).ConfigureAwait(false))
            {
                session = init.Headers.Location ?? throw new DriveApiException((int)init.StatusCode, "Google Drive didn't start an upload session.");
            }

            var buffer = new byte[Math.Min(ChunkSize, length)];
            long offset = 0;
            var failures = 0;
            var requests = 0;
            var maxRequests = (length / ChunkSize + 2) * (retry.MaxRetries + 2);

            while (true)
            {
                cancel.ThrowIfCancellationRequested();
                if (++requests > maxRequests)
                {
                    throw new DriveApiException(0, "The upload to Google Drive stopped making progress.");
                }

                var count = (int)Math.Min(ChunkSize, length - offset);
                content.Position = start + offset;
                ReadExactly(content, buffer, count);

                var outcome = await SendChunkAsync(session, buffer, count, offset, length, cancel).ConfigureAwait(false);
                if (outcome.File != null)
                {
                    return outcome.File;
                }

                if (outcome.NextOffset.HasValue)
                {
                    offset = outcome.NextOffset.Value;
                    failures = 0;
                    continue;
                }

                if (++failures > retry.MaxRetries)
                {
                    throw outcome.Error;
                }

                await retry.Delay(Backoff(failures - 1, null), cancel).ConfigureAwait(false);

                var status = await QueryUploadStatusAsync(session, length, cancel).ConfigureAwait(false);
                if (status.File != null)
                {
                    return status.File;
                }

                if (status.NextOffset.HasValue)
                {
                    offset = status.NextOffset.Value;
                }
            }
        }

        private async Task<ChunkOutcome> SendChunkAsync(Uri session, byte[] buffer, int count, long offset, long length, CancellationToken cancel)
        {
            var body = new ByteArrayContent(buffer, 0, count);
            body.Headers.ContentRange = new ContentRangeHeaderValue(offset, offset + count - 1, length);
            return await SendUploadRequestAsync(session, body, offset + count, cancel).ConfigureAwait(false);
        }

        /// <summary>An empty PUT with "Content-Range: bytes */length" asks Google how much of the upload it has.</summary>
        private async Task<ChunkOutcome> QueryUploadStatusAsync(Uri session, long length, CancellationToken cancel)
        {
            var body = new ByteArrayContent(new byte[0]);
            body.Headers.ContentRange = new ContentRangeHeaderValue(length);
            var outcome = await SendUploadRequestAsync(session, body, null, cancel).ConfigureAwait(false);

            // A 308 without a Range header means Google has nothing yet.
            return outcome.Error == null && outcome.File == null && outcome.NextOffset == null
                ? new ChunkOutcome { NextOffset = 0 }
                : outcome;
        }

        /// <param name="offsetIfNoRange">Where to continue after a 308 that carries no Range header.</param>
        private async Task<ChunkOutcome> SendUploadRequestAsync(Uri session, HttpContent body, long? offsetIfNoRange, CancellationToken cancel)
        {
            HttpResponseMessage response;
            try
            {
                var token = await auth.GetAccessTokenAsync(cancel).ConfigureAwait(false);
                using (var request = new HttpRequestMessage(HttpMethod.Put, session) { Content = body })
                {
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                    response = await http.SendAsync(request, cancel).ConfigureAwait(false);
                }
            }
            catch (Exception e) when (IsTransient(e, cancel))
            {
                return new ChunkOutcome { Error = new DriveApiException(0, "Couldn't reach Google Drive: " + e.Message, null, e) };
            }

            using (response)
            {
                var status = (int)response.StatusCode;
                if (status == 200 || status == 201)
                {
                    return new ChunkOutcome { File = JsonConvert.DeserializeObject<DriveFile>(await response.Content.ReadAsStringAsync().ConfigureAwait(false)) };
                }

                if (status == 308)
                {
                    var rangeEnd = ReadRangeEnd(response);
                    return new ChunkOutcome { NextOffset = rangeEnd.HasValue ? rangeEnd.Value + 1 : offsetIfNoRange };
                }

                var error = await ToExceptionAsync(response).ConfigureAwait(false);
                if (status == 401)
                {
                    auth.InvalidateAccessToken();
                    return new ChunkOutcome { Error = error };
                }

                if (!IsRetryable(status, error.Reason))
                {
                    // 404/410: the upload session expired; anything else is a real error.
                    throw error;
                }

                return new ChunkOutcome { Error = error };
            }
        }

        private long? ReadRangeEnd(HttpResponseMessage response)
        {
            // "Range: bytes=0-262143" → 262143.
            if (!response.Headers.TryGetValues("Range", out var values))
            {
                return null;
            }

            Interlocked.Increment(ref rangeHeadersSeen);
            var value = values.FirstOrDefault() ?? string.Empty;
            var dash = value.LastIndexOf('-');
            return dash >= 0 && long.TryParse(value.Substring(dash + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var end)
                ? end
                : (long?)null;
        }

        private async Task<T> GetJsonAsync<T>(string url, CancellationToken cancel)
        {
            return await SendJsonAsync<T>(() => new HttpRequestMessage(HttpMethod.Get, url), cancel).ConfigureAwait(false);
        }

        private async Task<T> SendJsonAsync<T>(Func<HttpRequestMessage> createRequest, CancellationToken cancel)
        {
            using (var response = await SendAsync(createRequest, cancel).ConfigureAwait(false))
            {
                return JsonConvert.DeserializeObject<T>(await response.Content.ReadAsStringAsync().ConfigureAwait(false));
            }
        }

        /// <summary>
        /// Sends with a bearer token. A 401 refreshes the token once; rate limits, 5xx and network failures are retried
        /// with exponential backoff (honoring Retry-After). Anything else throws <see cref="DriveApiException"/>.
        /// </summary>
        internal async Task<HttpResponseMessage> SendAsync(
            Func<HttpRequestMessage> createRequest,
            CancellationToken cancel,
            HttpCompletionOption completion = HttpCompletionOption.ResponseContentRead,
            bool allowNotFound = false)
        {
            var refreshedToken = false;
            var networkFailures = 0;
            for (var attempt = 0; ; attempt++)
            {
                DriveApiException failure = null;
                TimeSpan? retryAfter = null;

                var token = await auth.GetAccessTokenAsync(cancel).ConfigureAwait(false);
                HttpResponseMessage response = null;
                try
                {
                    using (var request = createRequest())
                    {
                        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                        response = await http.SendAsync(request, completion, cancel).ConfigureAwait(false);
                    }
                }
                catch (Exception e) when (IsTransient(e, cancel))
                {
                    failure = new DriveApiException(0, "Couldn't reach Google Drive: " + e.Message, null, e);
                }

                if (response != null)
                {
                    if (response.IsSuccessStatusCode || (allowNotFound && response.StatusCode == HttpStatusCode.NotFound))
                    {
                        return response;
                    }

                    retryAfter = response.Headers.RetryAfter?.Delta;
                    failure = await ToExceptionAsync(response).ConfigureAwait(false);
                    response.Dispose();

                    if (failure.StatusCode == 401 && !refreshedToken)
                    {
                        // The access token expired or was revoked: get a fresh one and try again (doesn't count as a retry).
                        auth.InvalidateAccessToken();
                        refreshedToken = true;
                        attempt--;
                        continue;
                    }

                    if (!IsRetryable(failure.StatusCode, failure.Reason))
                    {
                        throw failure;
                    }
                }
                else
                {
                    // No answer at all: most likely no internet. Give up quickly; the caller offers to play
                    // offline or retries later. One short retry covers a momentary blip.
                    networkFailures++;
                    if (networkFailures > retry.MaxNetworkRetries || !retry.IsNetworkAvailable())
                    {
                        throw failure;
                    }

                    await retry.Delay(retry.NetworkRetryDelay, cancel).ConfigureAwait(false);
                    continue;
                }

                if (attempt >= retry.MaxRetries)
                {
                    throw failure;
                }

                await retry.Delay(Backoff(attempt, retryAfter), cancel).ConfigureAwait(false);
            }
        }

        private static bool IsTransient(Exception e, CancellationToken cancel)
        {
            // HttpClient reports its own timeout as a TaskCanceledException that isn't ours.
            return e is HttpRequestException || e is IOException || e is WebException
                   || (e is TaskCanceledException && !cancel.IsCancellationRequested);
        }

        internal static bool IsRetryable(int status, string reason)
        {
            return status == 429 || status == 500 || status == 502 || status == 503 || status == 504
                   || (status == 403 && (reason == "rateLimitExceeded" || reason == "userRateLimitExceeded"));
        }

        private TimeSpan Backoff(int attempt, TimeSpan? retryAfter)
        {
            if (retryAfter.HasValue && retryAfter.Value > TimeSpan.Zero)
            {
                return retryAfter.Value;
            }

            var exponential = TimeSpan.FromTicks(Math.Min(retry.MaxDelay.Ticks, retry.BaseDelay.Ticks * (1L << Math.Min(attempt, 20))));
            int jitterMs;
            lock (Jitter)
            {
                jitterMs = Jitter.Next(0, 250);
            }

            return exponential + TimeSpan.FromMilliseconds(jitterMs);
        }

        private static async Task<DriveApiException> ToExceptionAsync(HttpResponseMessage response)
        {
            var status = (int)response.StatusCode;
            var body = response.Content == null ? string.Empty : await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            string message = null;
            string reason = null;
            try
            {
                var error = JObject.Parse(body)["error"];
                message = (string)error?["message"];
                reason = (string)error?["errors"]?.FirstOrDefault()?["reason"];
            }
            catch (JsonException)
            {
            }

            if (string.IsNullOrEmpty(message))
            {
                message = body.Length > 300 ? body.Substring(0, 300) + "…" : body;
            }

            return new DriveApiException(status, $"Google Drive answered {status} {response.ReasonPhrase}: {message}", reason);
        }

        private static void Verify(DriveFile file, string what, long length, string md5)
        {
            if (file == null || (file.Size.HasValue && file.Size.Value != length) ||
                (file.Md5Checksum != null && !string.Equals(file.Md5Checksum, md5, StringComparison.OrdinalIgnoreCase)))
            {
                throw new DriveApiException(0, $"The upload of '{what}' doesn't match what Google Drive stored (size or checksum).");
            }
        }

        private static string ComputeMd5(Stream content, long start)
        {
            content.Position = start;
            using (var md5 = MD5.Create())
            {
                var hash = md5.ComputeHash(content);
                content.Position = start;
                var hex = new StringBuilder(hash.Length * 2);
                foreach (var b in hash)
                {
                    hex.Append(b.ToString("x2", CultureInfo.InvariantCulture));
                }

                return hex.ToString();
            }
        }

        private static byte[] ReadRange(Stream content, long start, long length)
        {
            var bytes = new byte[length];
            content.Position = start;
            ReadExactly(content, bytes, (int)length);
            return bytes;
        }

        private static void ReadExactly(Stream stream, byte[] buffer, int count)
        {
            var read = 0;
            while (read < count)
            {
                var n = stream.Read(buffer, read, count - read);
                if (n == 0)
                {
                    throw new EndOfStreamException("The content stream ended early.");
                }

                read += n;
            }
        }

        private static DriveFile Oldest(IEnumerable<DriveFile> files)
        {
            return files.OrderBy(f => f.CreatedTime ?? DateTime.MaxValue).ThenBy(f => f.Id, StringComparer.Ordinal).FirstOrDefault();
        }

        private static string FileUrl(string fileId) => ApiBase + "/files/" + Uri.EscapeDataString(fileId);

        /// <summary>Escapes a value for use inside single quotes in a Drive query.</summary>
        private static string EscapeQuery(string value)
        {
            return value.Replace("\\", "\\\\").Replace("'", "\\'");
        }

        private sealed class ChunkOutcome
        {
            public DriveFile File { get; set; }

            public long? NextOffset { get; set; }

            public DriveApiException Error { get; set; }
        }

        private sealed class FileList
        {
            public string NextPageToken { get; set; }

            public List<DriveFile> Files { get; set; }
        }

        private sealed class AboutResponse
        {
            public DriveUser User { get; set; }
        }
    }
}
