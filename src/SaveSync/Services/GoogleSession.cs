using Playnite.SDK;
using SaveSync.Core.Cloud;
using SaveSync.GoogleDrive;
using SaveSync.Settings;
using System;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace SaveSync.Services
{
    /// <summary>The Google sign-in, Drive client and Drive store for this Playnite session, created on first use.</summary>
    internal sealed class GoogleSession
    {
        // Declared before Http: static fields initialize in order, and Http's trace uses the logger.
        private static readonly ILogger logger = LogManager.GetLogger();
        private static readonly HttpClient Http = GoogleHttp.CreateClient(message => logger.Debug(message));

        private readonly object gate = new object();
        private readonly string tokenPath;
        private readonly Func<SaveSyncSettings> settings;
        private GoogleAuth auth;
        private DriveClient drive;
        private GoogleDriveStore store;

        public GoogleSession(string dataDirectory, Func<SaveSyncSettings> settings)
        {
            tokenPath = Path.Combine(dataDirectory, "google-token.bin");
            this.settings = settings;
        }

        public bool HasStoredSignIn => File.Exists(tokenPath);

        /// <summary>Throws <see cref="GoogleAuthException"/> if google-client.json is missing or invalid.</summary>
        public GoogleAuth Auth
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

        public DriveClient Drive
        {
            get
            {
                lock (gate)
                {
                    return drive ?? (drive = new DriveClient(Auth, Http));
                }
            }
        }

        /// <summary>The store for the Drive folder named in the settings (recreated if the name changes).</summary>
        public ICloudStore Store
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

        public async Task<DriveUser> SignInAsync(CancellationToken cancel)
        {
            await Auth.SignInAsync(cancel).ConfigureAwait(false);
            return await Drive.GetUserAsync(cancel).ConfigureAwait(false);
        }

        public Task<DriveUser> GetUserAsync(CancellationToken cancel) => Drive.GetUserAsync(cancel);

        public Task<string> SignOutAsync(CancellationToken cancel) => Auth.SignOutAsync(cancel);
    }
}
