using Playnite.SDK;
using SaveSync.Common;
using SaveSync.Core.Cloud;
using SaveSync.OneDrive;
using SaveSync.Settings;
using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace SaveSync.Providers
{
    /// <summary>OneDrive: the Microsoft sign-in, a Graph client and the store in the app's own folder (Apps/Syncer).</summary>
    internal sealed class OneDriveProvider : CloudProvider
    {
        public const string ProviderId = "onedrive";

        // Declared before Http: static fields initialize in order.
        private static readonly ILogger logger = LogManager.GetLogger();
        private static readonly HttpClient Http = CreateHttpClient();

        private readonly object gate = new object();
        private readonly Func<SaveSyncSettings> settings;
        private readonly OneDriveAuth auth;
        private readonly GraphClient graph;
        private OneDriveStore store;

        public OneDriveProvider(string dataDirectory, Func<SaveSyncSettings> settings)
        {
            this.settings = settings;
            auth = new OneDriveAuth(OneDriveAuth.DefaultClientId, Path.Combine(dataDirectory, "onedrive-token.bin"), Http);
            graph = new GraphClient(auth, Http, line => logger.Debug(line));
        }

        public override string Id => ProviderId;

        public override string Name => "OneDrive";

        public override string ServiceName => "OneDrive";

        public override string SignInHow => "Your browser opens for it";

        public override string SignInReasons =>
            "This happens after signing out, removing Syncer's access in your Microsoft account, or not using Syncer for 90 days.";

        public override string SetupStatus => "Syncer can only see its own folder in your OneDrive: Apps/Syncer.";

        public override string FolderHint => "Saves are stored in this folder inside Apps/Syncer in your OneDrive. Use the same name on every PC.";

        public override bool HasStoredSignIn => auth.HasStoredToken;

        /// <summary>The store for the folder named in the settings (recreated if the name changes).</summary>
        public override ICloudStore Store
        {
            get
            {
                lock (gate)
                {
                    var root = settings().DriveRootFolderName;
                    root = string.IsNullOrWhiteSpace(root) ? OneDriveStore.DefaultRootFolderName : root.Trim();
                    if (store == null || store.RootFolderName != root)
                    {
                        store = new OneDriveStore(graph, root);
                    }

                    return store;
                }
            }
        }

        public override ProgressOutcome<string> SignIn(IPlayniteAPI api)
        {
            var outcome = Ui.Run(api, "Syncer: waiting for you to sign in to Microsoft in your browser… (Cancel to stop waiting)", true, async cancel =>
            {
                await auth.SignInAsync(cancel).ConfigureAwait(false);
                return await graph.GetAccountAsync(cancel).ConfigureAwait(false);
            });
            if (outcome.Value != null)
            {
                lock (gate)
                {
                    // Possibly another account: start with a store that has seen nothing.
                    store = null;
                }
            }

            return outcome;
        }

        public override Task<string> GetAccountAsync(CancellationToken cancel) => graph.GetAccountAsync(cancel);

        public override Task<string> SignOutAsync(CancellationToken cancel)
        {
            auth.SignOut();
            lock (gate)
            {
                store = null;
            }

            // Microsoft has no way for an app to give its access back for personal accounts.
            return Task.FromResult("To also remove Syncer's access from your Microsoft account, go to account.live.com/consent/Manage.");
        }

        public override string Describe(Exception error)
        {
            for (var current = error; current != null; current = current.InnerException)
            {
                if (current is OneDriveApiException api)
                {
                    switch (api.StatusCode)
                    {
                        case 507:
                            return "Your OneDrive is full. Free up space in OneDrive, or get more storage.";
                        case 503 when api.Code == "itemDisabledDueToPendingProvisioning":
                            return "OneDrive is still being set up for this Microsoft account. Try again in a minute.";
                        case 429:
                        case 503:
                            return "OneDrive is busy right now. Try again in a few minutes.";
                        case 403:
                            return "OneDrive refused Syncer access to its folder. Sign out of OneDrive in Syncer's settings and sign in again.";
                    }

                    break;
                }
            }

            return base.Describe(error);
        }

        protected override bool IsSignInRequired(Exception error) => error is OneDriveSignInRequiredException;

        private static HttpClient CreateHttpClient()
        {
            // Playnite targets .NET Framework 4.6.2; make sure TLS 1.2 is on.
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            var client = new HttpClient { Timeout = System.Threading.Timeout.InfiniteTimeSpan };

            // Skip the 100-continue round trip .NET Framework adds to every request with a body: it costs a request's
            // latency, about a second to OneDrive.
            client.DefaultRequestHeaders.ExpectContinue = false;
            return client;
        }
    }
}
