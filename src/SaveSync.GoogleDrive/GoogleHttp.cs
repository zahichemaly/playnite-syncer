using System;
using System.Net;
using System.Net.Http;

namespace SaveSync.GoogleDrive
{
    public static class GoogleHttp
    {
        /// <summary>The HttpClient for Google sign-in and Drive calls. Share one per process.</summary>
        /// <param name="trace">If given, receives one line per request with how long it took.</param>
        public static HttpClient CreateClient(Action<string> trace = null)
        {
            // Playnite targets .NET Framework 4.6.2; make sure TLS 1.2 is on for Google's endpoints.
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;

            // No automatic redirects: resumable uploads answer "308 Resume Incomplete", which must reach DriveClient.
            HttpMessageHandler handler = new HttpClientHandler { AllowAutoRedirect = false };
            if (trace != null)
            {
                handler = new TimingHandler(handler, trace);
            }

            var client = new HttpClient(handler)
            {
                Timeout = TimeSpan.FromMinutes(5),
            };

            // Skip the 100-continue round trip .NET Framework adds to every request with a body.
            client.DefaultRequestHeaders.ExpectContinue = false;
            return client;
        }
    }
}
