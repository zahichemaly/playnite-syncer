using System;
using System.Collections.Generic;
using System.Net;
using System.Net.NetworkInformation;
using System.Threading;
using System.Threading.Tasks;

namespace SaveSync.GoogleDrive
{
    public class DriveApiException : Exception
    {
        public DriveApiException(int statusCode, string message, string reason = null, Exception inner = null)
            : base(message, inner)
        {
            StatusCode = statusCode;
            Reason = reason;
        }

        /// <summary>The HTTP status, or 0 if no response arrived (network failure, timeout).</summary>
        public int StatusCode { get; }

        public HttpStatusCode Status => (HttpStatusCode)StatusCode;

        /// <summary>Google's machine-readable reason, e.g. "rateLimitExceeded", when it gave one.</summary>
        public string Reason { get; }
    }

    public sealed class DriveFile
    {
        public string Id { get; set; }
        public string Name { get; set; }
        public string MimeType { get; set; }
        public long? Size { get; set; }
        public string Md5Checksum { get; set; }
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

    /// <summary>
    /// Retries for rate limits (429, 403 rateLimitExceeded) and server errors (5xx): patient, with exponential
    /// backoff, because Google answered and asked us to wait. Requests that get no answer at all (no internet)
    /// give up quickly instead, so a launch or quit without internet doesn't sit in a progress dialog for a minute.
    /// </summary>
    public sealed class DriveRetryPolicy
    {
        public int MaxRetries { get; set; } = 5;

        public TimeSpan BaseDelay { get; set; } = TimeSpan.FromSeconds(1);

        public TimeSpan MaxDelay { get; set; } = TimeSpan.FromSeconds(32);

        /// <summary>Retries after a request got no answer at all (e.g. no internet, DNS failure).</summary>
        public int MaxNetworkRetries { get; set; } = 1;

        public TimeSpan NetworkRetryDelay { get; set; } = TimeSpan.FromSeconds(1);

        /// <summary>When Windows reports no network connection at all, don't retry. Replaceable for tests.</summary>
        public Func<bool> IsNetworkAvailable { get; set; } = NetworkInterface.GetIsNetworkAvailable;

        /// <summary>Replaceable so tests don't actually wait.</summary>
        public Func<TimeSpan, CancellationToken, Task> Delay { get; set; } = Task.Delay;
    }
}
