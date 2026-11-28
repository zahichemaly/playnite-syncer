using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace SaveSync.GoogleDrive.Tests
{
    internal sealed class RecordedRequest
    {
        public string Method { get; set; }
        public Uri Uri { get; set; }
        public byte[] Body { get; set; }
        public string ContentRange { get; set; }
        public string Token { get; set; }
        public Dictionary<string, string> Headers { get; set; }
    }

    /// <summary>An HttpMessageHandler that answers from a function and records every request.</summary>
    internal sealed class FakeHttpHandler : HttpMessageHandler
    {
        private readonly Func<RecordedRequest, HttpResponseMessage> respond;

        public FakeHttpHandler(Func<RecordedRequest, HttpResponseMessage> respond)
        {
            this.respond = respond;
        }

        public List<RecordedRequest> Requests { get; } = new List<RecordedRequest>();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var recorded = new RecordedRequest
            {
                Method = request.Method.Method,
                Uri = request.RequestUri,
                Body = request.Content == null ? new byte[0] : await request.Content.ReadAsByteArrayAsync(),
                ContentRange = request.Content?.Headers.ContentRange?.ToString(),
                Token = request.Headers.Authorization?.Parameter,
                Headers = request.Headers.ToDictionary(h => h.Key, h => string.Join(",", h.Value), StringComparer.OrdinalIgnoreCase),
            };
            Requests.Add(recorded);
            return respond(recorded);
        }
    }

    internal sealed class FakeTokenSource : IAccessTokenSource
    {
        public int Invalidations { get; private set; }

        public Task<string> GetAccessTokenAsync(CancellationToken cancel) => Task.FromResult("token-" + Invalidations);

        public void InvalidateAccessToken() => Invalidations++;
    }

    internal static class Http
    {
        public static HttpResponseMessage Json(int status, object body)
        {
            return new HttpResponseMessage((HttpStatusCode)status)
            {
                Content = new StringContent(body is string s ? s : JsonConvert.SerializeObject(body), Encoding.UTF8, "application/json"),
            };
        }

        public static HttpResponseMessage Error(int status, string reason = null, string message = "simulated")
        {
            var errors = reason == null ? "[]" : "[{\"reason\":\"" + reason + "\"}]";
            return Json(status, "{\"error\":{\"code\":" + status + ",\"message\":\"" + message + "\",\"errors\":" + errors + "}}");
        }

        public static string Md5(byte[] bytes)
        {
            using (var md5 = MD5.Create())
            {
                return string.Concat(md5.ComputeHash(bytes).Select(b => b.ToString("x2", CultureInfo.InvariantCulture)));
            }
        }
    }

    /// <summary>Plays Google's side of a resumable upload: session start, chunks, 308 + Range, status queries.</summary>
    internal sealed class FakeUploadServer
    {
        public const string SessionUrl = "https://upload.example/session/1";

        private readonly MemoryStream received = new MemoryStream();

        public long Total { get; private set; }

        public byte[] Received => received.ToArray();

        /// <summary>Changes the MD5 Drive reports back, to simulate corruption in transit.</summary>
        public bool ReportWrongChecksum { get; set; }

        public HttpResponseMessage Handle(RecordedRequest request)
        {
            if (request.Uri.Query.Contains("uploadType=resumable"))
            {
                Total = long.Parse(request.Headers["X-Upload-Content-Length"], CultureInfo.InvariantCulture);
                var start = new HttpResponseMessage(HttpStatusCode.OK);
                start.Headers.Location = new Uri(SessionUrl);
                return start;
            }

            if (request.Uri.Query.Contains("uploadType=multipart"))
            {
                // Good enough for text content in tests: the file is the last part's bytes.
                var content = ExtractLastPart(request.Body);
                received.Write(content, 0, content.Length);
                return FileResponse(content.Length, Http.Md5(content));
            }

            if (request.Method == "PUT" && request.Uri.ToString() == SessionUrl)
            {
                // "bytes 0-262143/1049576" or "bytes */1049576"
                var range = request.ContentRange.Substring("bytes ".Length);
                if (range.StartsWith("*", StringComparison.Ordinal))
                {
                    return Status();
                }

                var from = long.Parse(range.Substring(0, range.IndexOf('-')), CultureInfo.InvariantCulture);
                if (from != received.Length)
                {
                    return Status();
                }

                received.Write(request.Body, 0, request.Body.Length);
                return received.Length == Total ? FileResponse(Total, Http.Md5(Received)) : Status();
            }

            throw new InvalidOperationException("Unexpected request: " + request.Method + " " + request.Uri);
        }

        private HttpResponseMessage FileResponse(long size, string md5)
        {
            return Http.Json(200, new
            {
                id = "file-1",
                name = "upload.zip",
                size = size.ToString(CultureInfo.InvariantCulture),
                md5Checksum = ReportWrongChecksum ? "00000000000000000000000000000000" : md5,
            });
        }

        private HttpResponseMessage Status()
        {
            var response = new HttpResponseMessage((HttpStatusCode)308);
            if (received.Length > 0)
            {
                response.Headers.TryAddWithoutValidation("Range", "bytes=0-" + (received.Length - 1).ToString(CultureInfo.InvariantCulture));
            }

            return response;
        }

        private static byte[] ExtractLastPart(byte[] multipart)
        {
            // The body after the last part's blank line, up to the closing boundary.
            var text = Encoding.GetEncoding(28591).GetString(multipart);
            var lastHeaderEnd = text.LastIndexOf("\r\n\r\n", StringComparison.Ordinal) + 4;
            var closing = text.LastIndexOf("\r\n--", StringComparison.Ordinal);
            return multipart.Skip(lastHeaderEnd).Take(closing - lastHeaderEnd).ToArray();
        }
    }

    /// <summary>A response body that fails partway through, like a dropped connection.</summary>
    internal sealed class FailingStream : MemoryStream
    {
        private readonly long failAt;

        public FailingStream(byte[] bytes, long failAt) : base(bytes)
        {
            this.failAt = failAt;
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (Position >= failAt)
            {
                throw new IOException("Connection reset (simulated).");
            }

            return base.Read(buffer, offset, (int)Math.Min(count, failAt - Position));
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            return Task.FromResult(Read(buffer, offset, count));
        }
    }
}
