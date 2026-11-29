using Playnite.SDK;
using SaveSync.Common;
using SaveSync.Core.Cloud;
using SaveSync.Dropbox;
using SaveSync.Settings;
using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace SaveSync.Providers
{
    /// <summary>Dropbox: the Dropbox sign-in, a Dropbox client and the store in the app's own folder (Apps/Syncer for Playnite).</summary>
    internal sealed class DropboxProvider : CloudProvider
    {
        public const string ProviderId = "dropbox";

        // Declared before Http: static fields initialize in order.
        private static readonly ILogger logger = LogManager.GetLogger();
        private static readonly HttpClient Http = CreateHttpClient();

        private readonly object gate = new object();
        private readonly Func<SaveSyncSettings> settings;
        private readonly DropboxAuth auth;
        private readonly DropboxClient dropbox;
        private DropboxStore store;

        public DropboxProvider(string dataDirectory, Func<SaveSyncSettings> settings)
        {
            this.settings = settings;
            auth = new DropboxAuth(DropboxAuth.DefaultAppKey, Path.Combine(dataDirectory, "dropbox-token.bin"), Http);
            dropbox = new DropboxClient(auth, Http, line => logger.Debug(line));
        }

        public override string Id => ProviderId;

        public override string Name => "Dropbox";

        public override string ServiceName => "Dropbox";

        public override string SignInHow => "Your browser opens for it";

        public override string SignInReasons =>
            "This happens after signing out, or after removing Syncer's access in your Dropbox account settings.";

        public override string SetupStatus => "Syncer can only see its own folder in your Dropbox: Apps/Syncer for Playnite.";

        public override string FolderHint => "Saves are stored in this folder inside Apps/Syncer for Playnite in your Dropbox. Use the same name on every PC.";

        public override bool HasStoredSignIn => auth.HasStoredToken;

        /// <summary>The store for the folder named in the settings (recreated if the name changes).</summary>
        public override ICloudStore Store
        {
            get
            {
                lock (gate)
                {
                    var root = settings().DriveRootFolderName;
                    root = string.IsNullOrWhiteSpace(root) ? DropboxStore.DefaultRootFolderName : root.Trim();
                    if (store == null || store.RootFolderName != root)
                    {
                        store = new DropboxStore(dropbox, root);
                    }

                    return store;
                }
            }
        }

        public override ProgressOutcome<string> SignIn(IPlayniteAPI api)
        {
            var outcome = Ui.Run(api, "Syncer: waiting for you to sign in to Dropbox in your browser… (Cancel to stop waiting)", true, async cancel =>
            {
                await auth.SignInAsync(cancel).ConfigureAwait(false);
                return await dropbox.GetAccountAsync(cancel).ConfigureAwait(false);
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

        public override Task<string> GetAccountAsync(CancellationToken cancel) => dropbox.GetAccountAsync(cancel);

        /// <summary>Unlike Microsoft, Dropbox lets an app end its own access: the sign-in is revoked there too.</summary>
        public override async Task<string> SignOutAsync(CancellationToken cancel)
        {
            try
            {
                return await auth.SignOutAsync(cancel).ConfigureAwait(false);
            }
            finally
            {
                lock (gate)
                {
                    store = null;
                }
            }
        }

        public override string Describe(Exception error)
        {
            for (var current = error; current != null; current = current.InnerException)
            {
                if (current is DropboxApiException api)
                {
                    if (api.IsInsufficientSpace)
                    {
                        return "Your Dropbox is full. Free up space in Dropbox, or get more storage.";
                    }

                    switch (api.StatusCode)
                    {
                        case 429:
                        case 503:
                            return "Dropbox is busy right now. Try again in a few minutes.";
                        case 403:
                            return "Dropbox refused Syncer access to its folder. Sign out of Dropbox in Syncer's settings and sign in again.";
                    }

                    break;
                }
            }

            return base.Describe(error);
        }

        protected override bool IsSignInRequired(Exception error) => error is DropboxSignInRequiredException;

        private static HttpClient CreateHttpClient()
        {
            // Playnite targets .NET Framework 4.6.2; make sure TLS 1.2 is on.
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            var client = new HttpClient { Timeout = System.Threading.Timeout.InfiniteTimeSpan };

            // Skip the 100-continue round trip .NET Framework adds to every request with a body.
            client.DefaultRequestHeaders.ExpectContinue = false;
            return client;
        }
    }
}
