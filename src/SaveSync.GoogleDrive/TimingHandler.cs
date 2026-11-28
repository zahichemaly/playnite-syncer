using System;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace SaveSync.GoogleDrive
{
    /// <summary>
    /// Logs every request to Google with how long it took until the answer's headers arrived, and whether it had to
    /// open a new connection (TCP and TLS handshakes). Never logs tokens, IDs or file contents.
    /// </summary>
    internal sealed class TimingHandler : DelegatingHandler
    {
        private static readonly Regex NameInQuery = new Regex(@"name = '((?:[^'\\]|\\.)*)'", RegexOptions.CultureInvariant);

        private readonly Action<string> trace;

        public TimingHandler(HttpMessageHandler inner, Action<string> trace) : base(inner)
        {
            this.trace = trace;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var label = Describe(request);
            var connection = OpenConnections(request.RequestUri) == 0 ? ", new connection" : string.Empty;
            var watch = Stopwatch.StartNew();
            try
            {
                var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
                Trace($"Google: {label} → {(int)response.StatusCode} in {Ms(watch)}{connection}");
                return response;
            }
            catch (Exception e)
            {
                Trace($"Google: {label} → {e.GetType().Name} after {Ms(watch)}{connection}");
                throw;
            }
        }

        /// <summary>A short, readable name for a request to Google, e.g. "find 'state.json'" or "download". Internal for tests.</summary>
        internal static string Describe(HttpRequestMessage request)
        {
            var uri = request.RequestUri;
            var method = request.Method.Method;
            var path = uri.AbsolutePath;

            if (uri.Host.StartsWith("oauth2.", StringComparison.OrdinalIgnoreCase))
            {
                return path.EndsWith("/revoke", StringComparison.Ordinal) ? "revoke sign-in" : "access token";
            }

            if (path.EndsWith("/about", StringComparison.Ordinal))
            {
                return "account info";
            }

            if (path.StartsWith("/upload/", StringComparison.Ordinal))
            {
                if (method == "PUT")
                {
                    return "upload chunk";
                }

                if (uri.Query.Contains("uploadType=resumable"))
                {
                    return "start resumable upload";
                }

                return method == "POST" ? "create file" : "replace file content";
            }

            if (path.EndsWith("/files", StringComparison.Ordinal))
            {
                if (method == "POST")
                {
                    return "create folder";
                }

                var match = NameInQuery.Match(QueryValue(uri, "q") ?? string.Empty);
                return match.Success ? $"find '{match.Groups[1].Value}'" : "list folder";
            }

            if (path.Contains("/files/"))
            {
                if (uri.Query.Contains("alt=media"))
                {
                    return "download";
                }

                return method == "DELETE" ? "delete" : method == "PATCH" ? "move to trash" : "file info";
            }

            return method + " " + path;
        }

        private static string QueryValue(Uri uri, string name)
        {
            foreach (var pair in uri.Query.TrimStart('?').Split('&'))
            {
                var equals = pair.IndexOf('=');
                if (equals > 0 && pair.Substring(0, equals) == name)
                {
                    return Uri.UnescapeDataString(pair.Substring(equals + 1).Replace('+', ' '));
                }
            }

            return null;
        }

        private static int OpenConnections(Uri uri)
        {
            try
            {
                return ServicePointManager.FindServicePoint(uri).CurrentConnections;
            }
            catch (Exception)
            {
                return -1;
            }
        }

        private static string Ms(Stopwatch watch) => watch.ElapsedMilliseconds.ToString(CultureInfo.InvariantCulture) + " ms";

        private void Trace(string message)
        {
            try
            {
                trace(message);
            }
            catch (Exception)
            {
                // Logging must never break a request.
            }
        }
    }
}
