using System;
using System.Net;
using System.Net.Http;

namespace SaveSync.GoogleDrive
{
    public static class GoogleHttp
    {
        /// <summary>The HttpClient for Google sign-in and Drive calls. Share one per process.</summary>
        public static HttpClient CreateClient()
        {
            // Playnite targets .NET Framework 4.6.2; make sure TLS 1.2 is on for Google's endpoints.
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;

            // No automatic redirects: resumable uploads answer "308 Resume Incomplete", which must reach DriveClient.
            var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
            {
                Timeout = TimeSpan.FromMinutes(5),
            };

            // Skip the 100-continue round trip .NET Framework adds to every request with a body.
            client.DefaultRequestHeaders.ExpectContinue = false;
            return client;
        }
    }
}
