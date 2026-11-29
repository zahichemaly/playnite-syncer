using Playnite.SDK;
using SaveSync.Common;
using SaveSync.Core.Cloud;
using SaveSync.GoogleDrive;
using SaveSync.Settings;
using System;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace SaveSync.Providers
{
    /// <summary>Google Drive: the Google sign-in, Drive client and Drive store for this Playnite session, created on first use.</summary>
    internal sealed class GoogleDriveProvider : CloudProvider
    {
        public const string ProviderId = "google-drive";

        // Declared before Http: static fields initialize in order, and Http's trace uses the logger.
        private static readonly ILogger logger = LogManager.GetLogger();
        private static readonly HttpClient Http = GoogleHttp.CreateClient(message => logger.Debug(message));

        private readonly object gate = new object();
        private readonly string tokenPath;
        private readonly Func<SaveSyncSettings> settings;
        private GoogleAuth auth;
        private DriveClient drive;
        private GoogleDriveStore store;

        public GoogleDriveProvider(string dataDirectory, Func<SaveSyncSettings> settings)
        {
            tokenPath = Path.Combine(dataDirectory, "google-token.bin");
            this.settings = settings;
        }

        public override string Id => ProviderId;

        public override string Name => "Google Drive";

        public override string ServiceName => "Google";

        public override string SignInHow => "Your browser opens for it";

        public override string SignInReasons =>
            "This happens after signing out, removing Syncer's access in your Google account, or not using Syncer for 6 months.";

        public override string SetupStatus => GoogleClientConfig.Describe(GoogleClientConfig.DefaultPath);

        /// <summary>Where the state was kept when Google Drive was the only provider; kept there so existing PCs carry on.</summary>
        public override string LocalStateFolder => "state";

        public override bool HasStoredSignIn => File.Exists(tokenPath);

        /// <summary>The store for the Drive folder named in the settings (recreated if the name changes).</summary>
        public override ICloudStore Store
        {
            get
            {
                lock (gate)
                {
                    var root = settings().DriveRootFolderName;
                    root = string.IsNullOrWhiteSpace(root) ? GoogleDriveStore.DefaultRootFolderName : root.Trim();
                    if (store == null || store.RootFolderName != root)
                    {
                        store = new GoogleDriveStore(Drive, root);
                    }

                    return store;
                }
            }
        }

        /// <summary>Throws <see cref="GoogleAuthException"/> if google-client.json is missing or invalid.</summary>
        private GoogleAuth Auth
        {
            get
            {
                lock (gate)
                {
                    if (auth == null)
                    {
                        var client = GoogleClientConfig.Load(GoogleClientConfig.DefaultPath);
                        auth = new GoogleAuth(client.ClientId, client.ClientSecret, tokenPath, Http);
                    }

                    return auth;
                }
            }
        }

        private DriveClient Drive
        {
            get
            {
                lock (gate)
                {
                    return drive ?? (drive = new DriveClient(Auth, Http));
                }
            }
        }

        public override ProgressOutcome<string> SignIn(IPlayniteAPI api)
        {
            return Ui.Run(api, "Syncer: waiting for you to sign in to Google in your browser… (Cancel to stop waiting)", true, async cancel =>
            {
                await Auth.SignInAsync(cancel).ConfigureAwait(false);
                return await GetAccountAsync(cancel).ConfigureAwait(false);
            });
        }

        public override async Task<string> GetAccountAsync(CancellationToken cancel)
        {
            var user = await Drive.GetUserAsync(cancel).ConfigureAwait(false);
            return user.ToString();
        }

        public override async Task<string> SignOutAsync(CancellationToken cancel)
        {
            // Revoking at Google is best effort and only logged, as before: the token is deleted either way.
            var revoke = await Auth.SignOutAsync(cancel).ConfigureAwait(false);
            logger.Info("Signed out of Google. " + revoke);
            return null;
        }

        protected override bool IsSignInRequired(Exception error) => error is GoogleSignInRequiredException;
    }
}
