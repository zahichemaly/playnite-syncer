using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace SaveSync.Cloud
{
    public class DriveApiException : Exception
    {
        public DriveApiException(HttpStatusCode status, string message) : base(message)
        {
            Status = status;
        }

        public HttpStatusCode Status { get; }
    }

    public sealed class DriveFile
    {
        public string Id { get; set; }
        public string Name { get; set; }
        public string MimeType { get; set; }
        public long? Size { get; set; }
        public DateTime? CreatedTime { get; set; }
        public DateTime? ModifiedTime { get; set; }
        public Dictionary<string, string> AppProperties { get; set; }
        public List<string> Parents { get; set; }

        public bool IsFolder => MimeType == DriveClient.FolderMimeType;
    }

    public sealed class DriveUser
    {
        public string DisplayName { get; set; }
        public string EmailAddress { get; set; }

        public override string ToString() => $"{DisplayName} <{EmailAddress}>";
    }

    /// <summary>Minimal Google Drive v3 REST client over HttpClient (no Google.Apis packages: they need a newer Newtonsoft than Playnite ships).</summary>
    public sealed class DriveClient
    {
        public const string FolderMimeType = "application/vnd.google-apps.folder";

        private const string ApiBase = "https://www.googleapis.com/drive/v3";
        private const string UploadBase = "https://www.googleapis.com/upload/drive/v3";
        private const string FileFields = "id,name,mimeType,size,createdTime,modifiedTime,appProperties,parents";

        private readonly GoogleAuth auth;
        private readonly HttpClient http;

        public DriveClient(GoogleAuth auth, HttpClient http)
        {
            this.auth = auth;
            this.http = http;
        }

        public async Task<DriveUser> GetUserAsync(CancellationToken cancel)
        {
            var about = await GetJsonAsync<AboutResponse>(ApiBase + "/about?fields=" + Uri.EscapeDataString("user(displayName,emailAddress)"), cancel)
                .ConfigureAwait(false);
            return about.User;
        }

        /// <summary>Folders with this name directly under <paramref name="parentId"/> ("root" = My Drive) that this app can see.</summary>
        public Task<List<DriveFile>> FindFoldersAsync(string name, string parentId, CancellationToken cancel)
        {
            return ListAsync(
                $"name = '{EscapeQuery(name)}' and mimeType = '{FolderMimeType}' and '{EscapeQuery(parentId)}' in parents and trashed = false",
                cancel);
        }

        public Task<List<DriveFile>> ListChildrenAsync(string folderId, CancellationToken cancel)
        {
            return ListAsync($"'{EscapeQuery(folderId)}' in parents and trashed = false", cancel);
        }

        public async Task<DriveFile> GetOrCreateFolderAsync(string name, string parentId, CancellationToken cancel)
        {
            var existing = await FindFoldersAsync(name, parentId, cancel).ConfigureAwait(false);
            if (existing.Count > 0)
            {
                return existing[0];
            }

            var metadata = new Dictionary<string, object>
            {
                ["name"] = name,
                ["mimeType"] = FolderMimeType,
                ["parents"] = new[] { parentId },
            };

            return await SendJsonAsync<DriveFile>(() =>
            {
                var request = new HttpRequestMessage(HttpMethod.Post, ApiBase + "/files?fields=" + Uri.EscapeDataString(FileFields));
                request.Content = new StringContent(JsonConvert.SerializeObject(metadata), Encoding.UTF8, "application/json");
                return request;
            }, cancel).ConfigureAwait(false);
        }

        /// <summary>Single-request multipart upload. Fine up to ~5 MB; Phase 2 adds resumable upload for larger snapshots.</summary>
        public Task<DriveFile> UploadAsync(
            string parentId,
            string name,
            byte[] content,
            string mimeType,
            Dictionary<string, string> appProperties,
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

            return SendJsonAsync<DriveFile>(() =>
            {
                var multipart = new MultipartContent("related", "savesync-" + Guid.NewGuid().ToString("N"));
                multipart.Add(new StringContent(JsonConvert.SerializeObject(metadata), Encoding.UTF8, "application/json"));
                var body = new ByteArrayContent(content);
                body.Headers.ContentType = new MediaTypeHeaderValue(mimeType);
                multipart.Add(body);

                var request = new HttpRequestMessage(
                    HttpMethod.Post,
                    UploadBase + "/files?uploadType=multipart&fields=" + Uri.EscapeDataString(FileFields));
                request.Content = multipart;
                return request;
            }, cancel);
        }

        public async Task<byte[]> DownloadAsync(string fileId, CancellationToken cancel)
        {
            using (var response = await SendAsync(
                () => new HttpRequestMessage(HttpMethod.Get, ApiBase + "/files/" + Uri.EscapeDataString(fileId) + "?alt=media"),
                cancel).ConfigureAwait(false))
            {
                return await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
            }
        }

        private async Task<List<DriveFile>> ListAsync(string query, CancellationToken cancel)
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

        private Task<T> GetJsonAsync<T>(string url, CancellationToken cancel)
        {
            return SendJsonAsync<T>(() => new HttpRequestMessage(HttpMethod.Get, url), cancel);
        }

        private async Task<T> SendJsonAsync<T>(Func<HttpRequestMessage> createRequest, CancellationToken cancel)
        {
            using (var response = await SendAsync(createRequest, cancel).ConfigureAwait(false))
            {
                var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                return JsonConvert.DeserializeObject<T>(body);
            }
        }

        /// <summary>Sends with a bearer token; on 401 refreshes the token once and retries. Throws on any other failure.</summary>
        private async Task<HttpResponseMessage> SendAsync(Func<HttpRequestMessage> createRequest, CancellationToken cancel)
        {
            for (var attempt = 0; ; attempt++)
            {
                var token = await auth.GetAccessTokenAsync(cancel).ConfigureAwait(false);
                var request = createRequest();
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

                var response = await http.SendAsync(request, cancel).ConfigureAwait(false);
                if (response.IsSuccessStatusCode)
                {
                    return response;
                }

                var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                var status = response.StatusCode;
                response.Dispose();

                if (status == HttpStatusCode.Unauthorized && attempt == 0)
                {
                    auth.InvalidateAccessToken();
                    continue;
                }

                throw new DriveApiException(status, $"Google Drive answered {(int)status} {status}: {ExtractError(body)}");
            }
        }

        private static string ExtractError(string body)
        {
            try
            {
                var error = JsonConvert.DeserializeObject<ErrorResponse>(body);
                if (!string.IsNullOrEmpty(error?.Error?.Message))
                {
                    return error.Error.Message;
                }
            }
            catch (JsonException)
            {
            }

            return body != null && body.Length > 300 ? body.Substring(0, 300) + "…" : body;
        }

        /// <summary>Escapes a value for use inside single quotes in a Drive query.</summary>
        private static string EscapeQuery(string value)
        {
            return value.Replace("\\", "\\\\").Replace("'", "\\'");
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

        private sealed class ErrorResponse
        {
            public ErrorBody Error { get; set; }
        }

        private sealed class ErrorBody
        {
            public string Message { get; set; }
        }
    }
}
