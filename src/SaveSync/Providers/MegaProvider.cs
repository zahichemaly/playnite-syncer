using Playnite.SDK;
using SaveSync.Common;
using SaveSync.Core.Cloud;
using SaveSync.Mega;
using SaveSync.Settings;
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace SaveSync.Providers
{
    /// <summary>MEGA: the session on this PC (see <see cref="MegaAccount"/>) and the MEGA store.</summary>
    internal sealed class MegaProvider : CloudProvider
    {
        public const string ProviderId = "mega";

        private static readonly ILogger logger = LogManager.GetLogger();

        private readonly object gate = new object();
        private readonly Func<SaveSyncSettings> settings;
        private readonly MegaAccount account;
        private MegaStore store;

        public MegaProvider(string dataDirectory, Func<SaveSyncSettings> settings, string version)
        {
            this.settings = settings;
            account = new MegaAccount(Path.Combine(dataDirectory, "mega-session.bin"), version, line => logger.Debug(line));
        }

        public override string Id => ProviderId;

        public override string Name => "MEGA";

        public override string ServiceName => "MEGA";

        public override string SignInHow => "Syncer asks for your MEGA email and password";

        public override string SignInReasons =>
            "This happens after signing out, or after Syncer's session was closed from your MEGA account.";

        public override string SetupStatus =>
            "MEGA can't give an app access to just one folder, so Syncer's session could open your whole MEGA account. " +
            "Syncer only reads and writes its own folder. The session is stored encrypted for your Windows account; your password isn't stored.";

        public override bool HasStoredSignIn => account.HasStoredSession;

        /// <summary>The store for the MEGA folder named in the settings (recreated if the name changes).</summary>
        public override ICloudStore Store
        {
            get
            {
                lock (gate)
                {
                    var root = settings().DriveRootFolderName;
                    root = string.IsNullOrWhiteSpace(root) ? MegaStore.DefaultRootFolderName : root.Trim();
                    if (store == null || store.RootFolderName != root)
                    {
                        store = new MegaStore(account, root) { Trace = line => logger.Debug(line) };
                    }

                    return store;
                }
            }
        }

        public override ProgressOutcome<string> SignIn(IPlayniteAPI api)
        {
            var outcome = MegaSignInWindow.Show(api, account, Describe);
            if (outcome.Value != null)
            {
                lock (gate)
                {
                    // Possibly another account: don't reuse what the old store listed.
                    store = null;
                }
            }

            return outcome;
        }

        public override async Task<string> GetAccountAsync(CancellationToken cancel)
        {
            var quota = await account.GetQuotaAsync(cancel).ConfigureAwait(false);
            return $"{account.Email ?? "your account"} ({Ui.Size(quota.UsedBytes)} of {Ui.Size(quota.TotalBytes)} used)";
        }

        public override Task<string> SignOutAsync(CancellationToken cancel) => account.SignOutAsync(cancel);

        public override string Describe(Exception error) => MegaErrors.Describe(error) ?? base.Describe(error);

        protected override bool IsSignInRequired(Exception error) => error is MegaSignInRequiredException;
    }
}
