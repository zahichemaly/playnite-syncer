using CG.Web.MegaApiClient;
using System;
using System.Net.Http;

namespace SaveSync.Mega
{
    /// <summary>Messages for the user about errors MEGA reported.</summary>
    public static class MegaErrors
    {
        /// <summary>A message if the error, anywhere in its chain, came from MEGA; null otherwise.</summary>
        public static string Describe(Exception error)
        {
            for (var current = error; current != null; current = current.InnerException)
            {
                var message = DescribeOne(current);
                if (message != null)
                {
                    return message;
                }

                if (current is AggregateException aggregate)
                {
                    foreach (var inner in aggregate.InnerExceptions)
                    {
                        message = Describe(inner);
                        if (message != null)
                        {
                            return message;
                        }
                    }
                }
            }

            return null;
        }

        private static string DescribeOne(Exception error)
        {
            switch (error)
            {
                case MegaSignInFailedException _:
                case MegaTwoFactorRequiredException _:
                case MegaSignInRequiredException _:
                    return error.Message;
                case ApiException api:
                    return Describe(api.ApiResultCode);
                case DownloadException _:
                    return "The download from MEGA arrived damaged (its check didn't match). Try again.";
                case UploadException _:
                    return "MEGA didn't accept the upload: " + error.Message;
                case HttpRequestException _ when error.Message.Contains("509"):
                    // Storage servers answer 509 when the account's transfer allowance is used up.
                    return "This MEGA account's transfer allowance is used up for now. MEGA resets it after a few hours; a paid plan raises it.";
                default:
                    return null;
            }
        }

        private static string Describe(ApiResultCode code)
        {
            switch (code)
            {
                case ApiResultCode.QuotaExceeded:
                    return "Your MEGA storage is full. Free up space in MEGA, or upgrade your plan.";
                case ApiResultCode.ResourceAdministrativelyBlocked:
                    return "MEGA has blocked this account or file. Sign in at mega.nz to see why.";
                case ApiResultCode.TooManyRequests:
                case ApiResultCode.ToManyRequestsForThisResource:
                case ApiResultCode.TooManyConnectionsOnThisResource:
                    return "MEGA is limiting requests right now. Try again in a few minutes.";
                case ApiResultCode.ResourceTemporarilyNotAvailable:
                case ApiResultCode.RequestFailedRetry:
                    return "MEGA is busy or temporarily unavailable. Try again in a few minutes.";
                case ApiResultCode.InvalidOrMissingApplicationKey:
                    return "MEGA turned down Syncer's app key. A Syncer update is needed.";
                case ApiResultCode.HashcashRequired:
                    return "MEGA asked for an extra check that Syncer can't do yet. Try again later.";
                case ApiResultCode.BadSessionId:
                    return "MEGA ended Syncer's session. Sign in to MEGA again.";
                default:
                    return $"MEGA answered with error {(int)code} ({code}).";
            }
        }
    }
}
